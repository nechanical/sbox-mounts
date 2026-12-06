using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace UnrealEngine2.Unreal;

public readonly record struct UnrealNameEntry( string Name, uint Flags );

public sealed class UnrealImport
{
	public int Index { get; init; }
	public string ClassPackage { get; init; }
	public string ClassName { get; set; }
	public int PackageIndex { get; init; }
	public string ObjectName { get; init; }
}

public sealed class UnrealExport
{
	public int Index { get; init; }
	public int ClassIndex { get; init; }
	public int SuperIndex { get; init; }
	public int PackageIndex { get; init; }
	public string ObjectName { get; init; }
	public string ClassName { get; set; }
	public uint ObjectFlags { get; init; }
	public int SerialSize { get; init; }
	public int SerialOffset { get; init; }
	public string FullName { get; set; }
}

/// <summary>
/// Parses Unreal Engine 2 / 2.5 package containers (.utx, .uax, .usx, .ukx, .rom, .u).
/// Supports header-only indexing with on-demand bounded export reads (avoiding pinning large packages in RAM)
/// as well as full in-memory buffers.
/// </summary>
public sealed class UnrealPackage
{
	const int MaxSerializedNameBytes = 2048;

	public const uint StandardSignature = 0x9E2A83C1;
	public const uint TripwireSignature = 0x9E2A83C2;

	public const uint RF_HasStack = 0x02000000;

	public string PackageName { get; }
	public string RelativePath { get; }
	public uint Signature { get; private set; }
	public ushort Version { get; private set; }
	public ushort LicenseeVersion { get; private set; }
	public uint PackageFlags { get; private set; }

	public UnrealNameEntry[] Names { get; private set; } = Array.Empty<UnrealNameEntry>();
	public UnrealImport[] Imports { get; private set; } = Array.Empty<UnrealImport>();
	public UnrealExport[] Exports { get; private set; } = Array.Empty<UnrealExport>();

	readonly byte[] _data;
	readonly Func<int, int, byte[]> _rangeReader;
	// Stores UnrealExport directly on unique names and promotes to List<UnrealExport> on collision.
	readonly Dictionary<string, object> _exportsByFullName = new( StringComparer.OrdinalIgnoreCase );
	readonly Dictionary<string, object> _exportsByObjectName = new( StringComparer.OrdinalIgnoreCase );

	public bool HasInMemoryBuffer => _data != null && _data.Length > 0;
	public bool IsTripwire => Signature == TripwireSignature || LicenseeVersion == 29;

	UnrealPackage( string packageName, string relativePath, byte[] data, Func<int, int, byte[]> rangeReader )
	{
		PackageName = packageName;
		RelativePath = relativePath;
		_data = data;
		_rangeReader = rangeReader;
	}

	public static UnrealPackage Read( string packageName, byte[] data, string relativePath = null )
	{
		var pkg = new UnrealPackage( packageName, relativePath, data, null );
		using var stream = new MemoryStream( data, writable: false );
		using var br = new BinaryReader( stream, Encoding.Latin1 );
		pkg.ParseFromStream( stream, br );
		return pkg;
	}

	/// <summary>
	/// Lightweight header+tables parse from a seekable stream without retaining asset payloads in memory.
	/// Provide <paramref name="rangeReader"/> to allow on-demand export reading without loading the entire file.
	/// </summary>
	public static UnrealPackage ReadHeaderOnly( string packageName, Stream stream, string relativePath = null, Func<int, int, byte[]> rangeReader = null )
	{
		using var br = new BinaryReader( stream, Encoding.Latin1, leaveOpen: true );
		var pkg = new UnrealPackage( packageName, relativePath, null, rangeReader );
		pkg.ParseFromStream( stream, br );
		return pkg;
	}

	void ParseFromStream( Stream stream, BinaryReader br )
	{
		stream.Position = 0;
		Signature = br.ReadUInt32();
		if ( Signature != StandardSignature && Signature != TripwireSignature )
			throw new InvalidDataException( $"Invalid Unreal package signature: 0x{Signature:X8} in {PackageName}" );

		Version = br.ReadUInt16();
		LicenseeVersion = br.ReadUInt16();
		PackageFlags = br.ReadUInt32();

		var names = (Count: br.ReadInt32(), Offset: br.ReadInt32());
		var exports = (Count: br.ReadInt32(), Offset: br.ReadInt32());
		var imports = (Count: br.ReadInt32(), Offset: br.ReadInt32());

		long headerEnd = stream.Position;
		long TableEnd( string label, (int Count, int Offset) table, int minEntrySize, (int Count, int Offset) otherA, (int Count, int Offset) otherB )
		{
			long end = stream.Length;
			if ( otherA.Count > 0 && otherA.Offset >= table.Offset ) end = Math.Min( end, otherA.Offset );
			if ( otherB.Count > 0 && otherB.Offset >= table.Offset ) end = Math.Min( end, otherB.Offset );
			if ( table.Count < 0 || table.Count > 2_000_000 || table.Offset < 0 || table.Offset > end ||
				(table.Count > 0 && table.Offset < headerEnd) || (long)table.Count * minEntrySize > end - table.Offset )
				throw new InvalidDataException( $"Invalid {label} table in {PackageName} (count={table.Count}, range={table.Offset}..{end})." );
			return end;
		}

		long namesEnd = TableEnd( "name", names, 5, exports, imports );
		long exportsEnd = TableEnd( "export", exports, 12, names, imports );
		long importsEnd = TableEnd( "import", imports, 7, names, exports );

		static int ReadCompactIndex( BinaryReader r )
		{
			byte b0 = r.ReadByte();
			bool neg = (b0 & 0x80) != 0;
			int val = b0 & 0x3F;
			if ( (b0 & 0x40) != 0 )
			{
				byte b1 = r.ReadByte();
				val |= (b1 & 0x7F) << 6;
				if ( (b1 & 0x80) != 0 )
				{
					byte b2 = r.ReadByte();
					val |= (b2 & 0x7F) << 13;
					if ( (b2 & 0x80) != 0 )
					{
						byte b3 = r.ReadByte();
						val |= (b3 & 0x7F) << 20;
						if ( (b3 & 0x80) != 0 )
							val |= r.ReadByte() << 27;
					}
				}
			}
			return neg ? -val : val;
		}

		string ReadName()
		{
			int len = ReadCompactIndex( br );
			long byteCount = len < 0 ? -2L * len : len;
			if ( byteCount > MaxSerializedNameBytes )
				throw new InvalidDataException( $"Name exceeds {MaxSerializedNameBytes} bytes in {PackageName}." );
			if ( byteCount > namesEnd - stream.Position - sizeof(uint) )
				throw new InvalidDataException( $"Name exceeds name table in {PackageName}." );
			if ( len == 0 ) return string.Empty;
			var bytes = br.ReadBytes( (int)byteCount );
			if ( bytes.Length != byteCount ) throw new EndOfStreamException();
			if ( len > 0 )
			{
				int end = Array.IndexOf( bytes, (byte)0 );
				return Encoding.Latin1.GetString( bytes, 0, end < 0 ? bytes.Length : end );
			}
			var str = Encoding.Unicode.GetString( bytes );
			int nullIdx = str.IndexOf( '\0' );
			return nullIdx >= 0 ? str[..nullIdx] : str;
		}

		stream.Position = names.Offset;
		Names = new UnrealNameEntry[names.Count];
		for ( int i = 0; i < names.Count; i++ )
			Names[i] = new UnrealNameEntry( ReadName(), br.ReadUInt32() );

		stream.Position = imports.Offset;
		Imports = new UnrealImport[imports.Count];
		for ( int i = 0; i < imports.Count; i++ )
		{
			int classPkg = ReadCompactIndex( br );
			int className = ReadCompactIndex( br );
			int pkgIdx = br.ReadInt32();
			int objName = ReadCompactIndex( br );
			if ( stream.Position > importsEnd ) throw new InvalidDataException( $"Import exceeds import table in {PackageName}." );

			Imports[i] = new UnrealImport
			{
				Index = i,
				ClassPackage = GetName( classPkg ),
				ClassName = GetName( className ),
				PackageIndex = pkgIdx,
				ObjectName = GetName( objName )
			};
		}

		stream.Position = exports.Offset;
		Exports = new UnrealExport[exports.Count];
		for ( int i = 0; i < exports.Count; i++ )
		{
			int classIdx = ReadCompactIndex( br );
			int superIdx = ReadCompactIndex( br );
			int pkgIdx = br.ReadInt32();
			int objName = ReadCompactIndex( br );
			uint objFlags = br.ReadUInt32();
			int serialSize = ReadCompactIndex( br );
			int serialOffset = serialSize > 0 ? ReadCompactIndex( br ) : 0;
			if ( stream.Position > exportsEnd ) throw new InvalidDataException( $"Export exceeds export table in {PackageName}." );

			Exports[i] = new UnrealExport
			{
				Index = i,
				ClassIndex = classIdx,
				SuperIndex = superIdx,
				PackageIndex = pkgIdx,
				ObjectName = GetName( objName ),
				ObjectFlags = objFlags,
				SerialSize = serialSize,
				SerialOffset = serialOffset
			};
		}

		FinalizeExports();
	}

	void FinalizeExports()
	{
		for ( int i = 0; i < Exports.Length; i++ )
		{
			var export = Exports[i];
			export.ClassName = ResolveObjectName( export.ClassIndex ) ?? "Class";
			export.FullName = GetObjectPath( i + 1 );
			AddToIndex( _exportsByFullName, export.FullName, export );
			AddToIndex( _exportsByObjectName, export.ObjectName, export );
		}

		static void AddToIndex( Dictionary<string, object> index, string name, UnrealExport export )
		{
			if ( !index.TryGetValue( name, out var existing ) )
			{
				index[name] = export;
			}
			else if ( existing is UnrealExport first )
			{
				index[name] = new List<UnrealExport>( 2 ) { first, export };
			}
			else
			{
				((List<UnrealExport>)existing).Add( export );
			}
		}
	}

	public string GetName( int index )
	{
		if ( index < 0 || index >= Names.Length )
			return string.Empty;
		return Names[index].Name;
	}

	public string ResolveObjectName( int objRef )
	{
		if ( objRef == 0 ) return null;
		if ( objRef > 0 )
		{
			int idx = objRef - 1;
			return idx < Exports.Length ? Exports[idx].ObjectName : null;
		}
		else
		{
			int idx = -objRef - 1;
			return idx < Imports.Length ? Imports[idx].ObjectName : null;
		}
	}

	public string GetObjectPath( int objRef )
	{
		if ( objRef == 0 ) return null;

		var parts = new List<string>( 4 );
		int cur = objRef;
		int guard = 0;

		while ( cur != 0 && guard++ < 16 )
		{
			if ( cur > 0 )
			{
				int idx = cur - 1;
				if ( idx >= Exports.Length ) break;
				parts.Add( Exports[idx].ObjectName );
				cur = Exports[idx].PackageIndex;
			}
			else
			{
				int idx = -cur - 1;
				if ( idx >= Imports.Length ) break;
				parts.Add( Imports[idx].ObjectName );
				cur = Imports[idx].PackageIndex;
			}
		}

		parts.Reverse();
		return string.Join( '.', parts );
	}

	public UnrealObjectRef ResolveRef( int objRef )
	{
		if ( objRef == 0 ) return default;

		if ( objRef > 0 )
		{
			int idx = objRef - 1;
			if ( idx >= Exports.Length ) return default;
			var exp = Exports[idx];
			return new UnrealObjectRef( PackageName, exp.FullName, exp.ObjectName, exp.ClassName, true, exp, this );
		}
		else
		{
			int idx = -objRef - 1;
			if ( idx >= Imports.Length ) return default;
			var imp = Imports[idx];

			var parts = new List<string>( 4 );
			int cur = objRef;
			int guard = 0;
			while ( cur < 0 && guard++ < 16 )
			{
				int i = -cur - 1;
				if ( i >= Imports.Length ) break;
				parts.Add( Imports[i].ObjectName );
				cur = Imports[i].PackageIndex;
			}

			parts.Reverse();
			string rootPkg = parts.Count > 1 ? parts[0] : PackageName;
			string objPath = parts.Count > 1 ? string.Join( '.', parts.GetRange( 1, parts.Count - 1 ) ) : imp.ObjectName;
			return new UnrealObjectRef( rootPkg, objPath, imp.ObjectName, imp.ClassName, false, null, null );
		}
	}

	public UnrealExport FindExport( string nameOrPath, string expectedClass = null, Func<string, bool> classPredicate = null )
	{
		if ( nameOrPath == null ) return null;

		bool MatchesClass( UnrealExport e )
		{
			if ( expectedClass != null && !string.Equals( e.ClassName, expectedClass, StringComparison.OrdinalIgnoreCase ) )
				return false;
			if ( classPredicate != null && !classPredicate( e.ClassName ) )
				return false;
			return true;
		}

		// Exact paths take precedence, and each bucket preserves export order.
		if ( _exportsByFullName.TryGetValue( nameOrPath, out var fullEntry ) )
		{
			if ( fullEntry is UnrealExport single )
			{
				if ( MatchesClass( single ) ) return single;
			}
			else if ( fullEntry is List<UnrealExport> fullMatches )
			{
				foreach ( var export in fullMatches )
					if ( MatchesClass( export ) ) return export;
			}
		}

		// A short name must be unique among compatible exports.
		if ( !_exportsByObjectName.TryGetValue( nameOrPath, out var shortEntry ) ) return null;
		if ( shortEntry is UnrealExport singleShort )
			return MatchesClass( singleShort ) ? singleShort : null;

		UnrealExport unique = null;
		foreach ( var export in (List<UnrealExport>)shortEntry )
		{
			if ( !MatchesClass( export ) ) continue;
			if ( unique != null ) return null;
			unique = export;
		}

		return unique;
	}

	/// <summary>
	/// Creates a strictly bounded reader for a single export.
	/// When the package was indexed header-only, reads only that export's byte range on demand.
	/// </summary>
	public UnrealReader CreateExportReader( UnrealExport export, int maxBytes = -1 )
	{
		int readSize = export.SerialSize;
		if ( maxBytes > 0 && maxBytes < readSize )
			readSize = maxBytes;

		if ( _data != null && _data.Length > 0 )
		{
			if ( readSize < 0 || export.SerialOffset < 0 || readSize > _data.Length - export.SerialOffset )
				throw new EndOfStreamException( $"Export {export.FullName} [{export.SerialOffset}..{(long)export.SerialOffset + readSize}] exceeds package length {_data.Length}." );

			return new UnrealReader( _data, export.SerialOffset, readSize, fileOffsetDelta: 0 );
		}

		if ( _rangeReader != null )
		{
			var slice = _rangeReader( export.SerialOffset, readSize );
			if ( slice == null || slice.Length != readSize ) throw new EndOfStreamException( $"Incomplete export {export.FullName} in {PackageName}." );
			return new UnrealReader( slice, 0, readSize, fileOffsetDelta: export.SerialOffset );
		}

		throw new InvalidOperationException( $"Package {PackageName} has neither an in-memory buffer nor an on-demand range reader." );
	}

	/// <summary>
	/// Skips the optional UObject state frame (if RF_HasStack is set) and reads all serialized properties.
	/// Leaves the reader positioned right after the terminating "None" name, ready for class-specific binary data.
	/// </summary>
	public List<UnrealProperty> ReadObjectHeader( UnrealReader r, UnrealExport export )
	{
		if ( (export.ObjectFlags & RF_HasStack) != 0 )
		{
			int node = r.ReadCompactIndex();
			_ = r.ReadCompactIndex(); // StateNode
			_ = r.ReadUInt64();       // ProbeMask
			_ = r.ReadUInt32();       // LatentAction
			if ( node != 0 )
				_ = r.ReadCompactIndex(); // Offset
		}

		return UnrealProperties.ReadProperties( r, this, r.End );
	}
}

public readonly record struct UnrealObjectRef(
	string PackageName,
	string ObjectPath,
	string ObjectName,
	string ClassName,
	bool IsLocal,
	UnrealExport LocalExport,
	UnrealPackage OwnerPackage = null )
{
	public bool IsNull => string.IsNullOrEmpty( ObjectName );
}

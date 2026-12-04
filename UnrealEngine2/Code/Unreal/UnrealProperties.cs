using System;
using System.Collections.Generic;

namespace UnrealEngine2.Unreal;

public enum UnrealPropertyType : byte
{
	Byte = 1,
	Int = 2,
	Bool = 3,
	Float = 4,
	Object = 5,
	Name = 6,
	String = 7,
	Class = 8,
	Array = 9,
	Struct = 10,
	Vector = 11,
	Rotator = 12,
	Str = 13,
	Map = 14,
	FixedArray = 15
}

public sealed class UnrealProperty
{
	// Class defaults can refer to exports and array bytes in a different package than the instance.
	public UnrealPackage SourcePackage { get; internal set; }
	public UnrealExport SourceExport { get; internal set; }
	public string Name { get; init; }
	public UnrealPropertyType Type { get; init; }
	public string StructName { get; init; }
	public int ArrayIndex { get; init; }
	public int RawOffset { get; init; }
	public int RawSize { get; init; }

	public bool BoolValue { get; init; }
	public int IntValue { get; init; }
	public float FloatValue { get; init; }
	public string StringValue { get; init; }
	public UVec3 Vec3Value { get; init; }
	public URotator RotatorValue { get; init; }
	public UColor ColorValue { get; init; }
	public List<UnrealProperty> StructProperties { get; init; }
}

public static class UnrealProperties
{
	const int MaxRecursionDepth = 32;

	public static List<UnrealProperty> ReadProperties( UnrealReader r, UnrealPackage pkg, int endOffset )
		=> ReadProperties( r, pkg, endOffset, out _, 0 );

	public static List<UnrealProperty> ReadProperties( UnrealReader r, UnrealPackage pkg, int endOffset, out bool terminatedByNone )
		=> ReadProperties( r, pkg, endOffset, out terminatedByNone, 0 );

	static List<UnrealProperty> ReadProperties( UnrealReader r, UnrealPackage pkg, int endOffset, out bool terminatedByNone, int depth )
	{
		if ( depth > MaxRecursionDepth )
			throw new InvalidDataException( $"Property nesting depth exceeded {MaxRecursionDepth} in {pkg.PackageName}." );

		terminatedByNone = false;
		int limit = Math.Min( endOffset, r.End );
		var list = new List<UnrealProperty>();

		while ( r.Position < limit )
		{
			int nameIdx = r.ReadCompactIndex();
			string propName = pkg.GetName( nameIdx );
			if ( propName.Equals( "None", StringComparison.OrdinalIgnoreCase ) && r.Position <= limit )
			{
				terminatedByNone = true;
				break;
			}
			if ( string.IsNullOrEmpty( propName ) ) break;

			if ( r.Position >= limit ) break;
			byte info = r.ReadByte();
			var type = (UnrealPropertyType)(info & 0x0F);
			int sizeType = (info >> 4) & 0x07;
			bool arrayFlag = (info & 0x80) != 0;

			string structName = null;
			if ( type == UnrealPropertyType.Struct )
			{
				int structIdx = r.ReadCompactIndex();
				structName = pkg.GetName( structIdx );
			}

			int size = sizeType switch
			{
				0 => 1,
				1 => 2,
				2 => 4,
				3 => 12,
				4 => 16,
				5 => r.ReadByte(),
				6 => r.ReadUInt16(),
				7 => r.ReadInt32(),
				_ => 0
			};

			int arrayIndex = 0;
			if ( type != UnrealPropertyType.Bool && arrayFlag )
			{
				arrayIndex = ReadArrayIndex( r );
			}

			if ( type == UnrealPropertyType.Bool )
			{
				list.Add( new UnrealProperty
				{
					Name = propName,
					Type = type,
					ArrayIndex = arrayIndex,
					BoolValue = arrayFlag
				} );
				continue;
			}

			int valueStart = r.Position;
			if ( size < 0 || size > limit - valueStart )
			{
				r.Seek( limit );
				break;
			}

			int valueEnd = valueStart + size;

			// UE2 SavePackage can under-report Tag.Size by +1 byte per 3-byte object CompactIndex (>= 8192)
			// inside embedded .rom structs/arrays (e.g. StaticMesh.Materials, TerrainInfo.DecoLayers).
			if ( type == UnrealPropertyType.Array )
			{
				int arrEnd = TryAdvanceTaggedStructArray( r, pkg, valueStart, valueEnd, limit, depth + 1 );
				list.Add( new UnrealProperty
				{
					Name = propName,
					Type = type,
					StructName = structName,
					ArrayIndex = arrayIndex,
					RawOffset = valueStart,
					RawSize = arrEnd - valueStart
				} );
				r.Seek( arrEnd );
				continue;
			}

			if ( type == UnrealPropertyType.Struct && !IsAtomicStruct( structName ) )
			{
				int structEnd = TryReadTaggedStruct( r, pkg, valueStart, valueEnd, limit, depth + 1, out var nested );
				list.Add( new UnrealProperty
				{
					Name = propName,
					Type = type,
					StructName = structName,
					ArrayIndex = arrayIndex,
					RawOffset = valueStart,
					RawSize = structEnd - valueStart,
					StructProperties = nested
				} );
				r.Seek( structEnd );
				continue;
			}

			UnrealProperty prop = ParseValue( r, pkg, propName, type, structName, arrayIndex, valueStart, size );
			list.Add( prop );

			r.Seek( valueEnd );
		}

		return list;
	}

	static int TryReadTaggedStruct( UnrealReader r, UnrealPackage pkg, int valueStart, int tagEnd, int limit, int depth, out List<UnrealProperty> nested )
	{
		nested = null;
		if ( depth > MaxRecursionDepth )
			throw new InvalidDataException( $"Struct property nesting depth exceeded {MaxRecursionDepth} in {pkg.PackageName}." );
		if ( valueStart >= limit ) return tagEnd;

		try
		{
			// Allow a small slack (+12 bytes) beyond tagEnd for UE2 SavePackage 3-byte object ref overflow
			int maxEnd = tagEnd + Math.Min( limit - tagEnd, 12 );
			r.Seek( valueStart );
			var parsed = ReadProperties( r, pkg, maxEnd, out bool terminated, depth );
			int parsedEnd = r.Position;

			if ( parsedEnd <= tagEnd )
			{
				nested = parsed;
				return tagEnd;
			}

			// Accept slight overflow ONLY if parsedEnd > tagEnd and the next byte starts a valid outer property or "None"
			if ( terminated && parsedEnd <= maxEnd && LooksLikeOuterPropertyOrNone( r, pkg, parsedEnd, limit ) )
			{
				nested = parsed;
				return parsedEnd;
			}
		}
		catch ( InvalidDataException )
		{
			throw;
		}
		catch
		{
			// Fallback to declared tag end
		}

		return tagEnd;
	}

	static bool LooksLikeOuterPropertyOrNone( UnrealReader r, UnrealPackage pkg, int pos, int limit )
	{
		if ( pos >= limit ) return true;
		int saved = r.Position;
		try
		{
			r.Seek( pos );
			int nameIdx = r.ReadCompactIndex();
			string name = pkg.GetName( nameIdx );
			if ( name.Equals( "None", StringComparison.OrdinalIgnoreCase ) ) return r.Position <= limit;
			if ( string.IsNullOrEmpty( name ) || !char.IsLetter( name[0] ) ) return false;
			if ( r.Position >= limit ) return false;
			byte info = r.ReadByte();
			int type = info & 0x0F;
			return type >= 1 && type <= 15;
		}
		catch
		{
			return false;
		}
		finally
		{
			r.Seek( saved );
		}
	}

	static int TryAdvanceTaggedStructArray( UnrealReader r, UnrealPackage pkg, int valueStart, int tagEnd, int endOffset, int depth )
	{
		if ( depth > MaxRecursionDepth )
			throw new InvalidDataException( $"Array property nesting depth exceeded {MaxRecursionDepth} in {pkg.PackageName}." );

		try
		{
			r.Seek( valueStart );
			int count = r.ReadCompactIndex();
			if ( count <= 0 || count > 256 )
				return tagEnd;

			int peekPos = r.Position;
			// The first tag header must fit in the declared payload. In an object-reference array,
			// the first index can name a valid property even when there are no tag bytes after it.
			if ( count > tagEnd - peekPos || !LooksLikeOuterPropertyOrNone( r, pkg, peekPos, tagEnd ) )
				return tagEnd;

			int maxEnd = tagEnd + Math.Min( endOffset - tagEnd, Math.Max( 12, count * 8 ) );
			for ( int i = 0; i < count; i++ )
			{
				ReadProperties( r, pkg, maxEnd, out bool terminated, depth );
				if ( !terminated ) return tagEnd;
			}

			if ( r.Position == tagEnd )
				return tagEnd;
			if ( r.Position > tagEnd && r.Position <= maxEnd && LooksLikeOuterPropertyOrNone( r, pkg, r.Position, endOffset ) )
				return r.Position;
		}
		catch ( InvalidDataException )
		{
			throw;
		}
		catch
		{
			// Fall back to declared tag end
		}

		return tagEnd;
	}

	static int ReadArrayIndex( UnrealReader r )
	{
		byte b0 = r.ReadByte();
		if ( (b0 & 0x80) == 0 )
			return b0;

		if ( (b0 & 0x40) == 0 )
			return ((b0 & 0x3F) << 8) | r.ReadByte();

		return ((b0 & 0x3F) << 24) | (r.ReadByte() << 16) | (r.ReadByte() << 8) | r.ReadByte();
	}

	static UnrealProperty ParseValue(
		UnrealReader r,
		UnrealPackage pkg,
		string name,
		UnrealPropertyType type,
		string structName,
		int arrayIndex,
		int rawOffset,
		int rawSize )
	{
		switch ( type )
		{
			case UnrealPropertyType.Byte:
				return new UnrealProperty
				{
					Name = name,
					Type = type,
					ArrayIndex = arrayIndex,
					RawOffset = rawOffset,
					RawSize = rawSize,
					IntValue = rawSize >= 1 ? r.ReadByte() : 0
				};

			case UnrealPropertyType.Int:
				return new UnrealProperty
				{
					Name = name,
					Type = type,
					ArrayIndex = arrayIndex,
					RawOffset = rawOffset,
					RawSize = rawSize,
					IntValue = rawSize >= 4 ? r.ReadInt32() : 0
				};

			case UnrealPropertyType.Float:
				return new UnrealProperty
				{
					Name = name,
					Type = type,
					ArrayIndex = arrayIndex,
					RawOffset = rawOffset,
					RawSize = rawSize,
					FloatValue = rawSize >= 4 ? r.ReadFloat() : 0f
				};

			case UnrealPropertyType.Object:
			case UnrealPropertyType.Class:
			{
				int objRef = 0;
				if ( rawSize > 0 )
				{
					var br = new UnrealReader( r.Buffer, rawOffset, rawSize );
					objRef = br.ReadCompactIndex();
				}
				return new UnrealProperty
				{
					Name = name,
					Type = type,
					ArrayIndex = arrayIndex,
					RawOffset = rawOffset,
					RawSize = rawSize,
					IntValue = objRef,
					StringValue = pkg.GetObjectPath( objRef )
				};
			}

			case UnrealPropertyType.Name:
			{
				int nameIdx = 0;
				if ( rawSize > 0 )
				{
					var br = new UnrealReader( r.Buffer, rawOffset, rawSize );
					nameIdx = br.ReadCompactIndex();
				}
				return new UnrealProperty
				{
					Name = name,
					Type = type,
					ArrayIndex = arrayIndex,
					RawOffset = rawOffset,
					RawSize = rawSize,
					IntValue = nameIdx,
					StringValue = pkg.GetName( nameIdx )
				};
			}

			case UnrealPropertyType.Str:
			{
				string strVal = string.Empty;
				if ( rawSize > 0 )
				{
					var br = new UnrealReader( r.Buffer, rawOffset, rawSize );
					strVal = br.ReadFString();
				}
				return new UnrealProperty
				{
					Name = name,
					Type = type,
					ArrayIndex = arrayIndex,
					RawOffset = rawOffset,
					RawSize = rawSize,
					StringValue = strVal
				};
			}

			case UnrealPropertyType.Vector:
				return new UnrealProperty
				{
					Name = name,
					Type = type,
					ArrayIndex = arrayIndex,
					RawOffset = rawOffset,
					RawSize = rawSize,
					Vec3Value = rawSize >= 12 ? r.ReadVec3() : default
				};

			case UnrealPropertyType.Rotator:
				return new UnrealProperty
				{
					Name = name,
					Type = type,
					ArrayIndex = arrayIndex,
					RawOffset = rawOffset,
					RawSize = rawSize,
					RotatorValue = rawSize >= 12 ? r.ReadRotator() : default
				};

			case UnrealPropertyType.Struct:
			{
				if ( string.Equals( structName, "Vector", StringComparison.OrdinalIgnoreCase ) && rawSize == 12 )
				{
					return new UnrealProperty
					{
						Name = name,
						Type = type,
						StructName = structName,
						ArrayIndex = arrayIndex,
						RawOffset = rawOffset,
						RawSize = rawSize,
						Vec3Value = r.ReadVec3()
					};
				}

				if ( string.Equals( structName, "Rotator", StringComparison.OrdinalIgnoreCase ) && rawSize == 12 )
				{
					return new UnrealProperty
					{
						Name = name,
						Type = type,
						StructName = structName,
						ArrayIndex = arrayIndex,
						RawOffset = rawOffset,
						RawSize = rawSize,
						RotatorValue = r.ReadRotator()
					};
				}

				if ( string.Equals( structName, "Color", StringComparison.OrdinalIgnoreCase ) && rawSize == 4 )
				{
					return new UnrealProperty
					{
						Name = name,
						Type = type,
						StructName = structName,
						ArrayIndex = arrayIndex,
						RawOffset = rawOffset,
						RawSize = rawSize,
						ColorValue = r.ReadColor()
					};
				}

				return new UnrealProperty
				{
					Name = name,
					Type = type,
					StructName = structName,
					ArrayIndex = arrayIndex,
					RawOffset = rawOffset,
					RawSize = rawSize
				};
			}

			default:
				return new UnrealProperty
				{
					Name = name,
					Type = type,
					StructName = structName,
					ArrayIndex = arrayIndex,
					RawOffset = rawOffset,
					RawSize = rawSize
				};
		}
	}

	static readonly HashSet<string> AtomicStructs = new( StringComparer.OrdinalIgnoreCase )
	{
		"Vector", "Rotator", "Color", "Plane", "Quat", "Box", "Sphere", "Matrix", "Coords", "Guid"
	};

	static bool IsAtomicStruct( string structName )
		=> !string.IsNullOrEmpty( structName ) && AtomicStructs.Contains( structName );

	public static UnrealProperty Find( this List<UnrealProperty> props, string name, int arrayIndex = 0 )
	{
		for ( int i = 0; i < props.Count; i++ )
		{
			var p = props[i];
			if ( p.ArrayIndex == arrayIndex && string.Equals( p.Name, name, StringComparison.OrdinalIgnoreCase ) )
				return p;
		}
		return null;
	}

	public static List<UnrealProperty> FindAll( this List<UnrealProperty> props, string name )
	{
		var result = new List<UnrealProperty>();
		for ( int i = 0; i < props.Count; i++ )
		{
			if ( string.Equals( props[i].Name, name, StringComparison.OrdinalIgnoreCase ) )
				result.Add( props[i] );
		}
		return result;
	}

	public static int GetInt( this List<UnrealProperty> props, string name, int fallback = 0 )
		=> props.Find( name )?.IntValue ?? fallback;

	public static float GetFloat( this List<UnrealProperty> props, string name, float fallback = 0f )
		=> props.Find( name )?.FloatValue ?? fallback;

	public static bool GetBool( this List<UnrealProperty> props, string name, bool fallback = false )
		=> props.Find( name )?.BoolValue ?? fallback;

	public static string GetString( this List<UnrealProperty> props, string name, string fallback = null )
		=> props.Find( name )?.StringValue ?? fallback;

	public static UVec3 GetVec3( this List<UnrealProperty> props, string name, UVec3 fallback = default )
		=> props.Find( name )?.Vec3Value ?? fallback;

	public static URotator GetRotator( this List<UnrealProperty> props, string name, URotator fallback = default )
		=> props.Find( name )?.RotatorValue ?? fallback;

	public static IEnumerable<List<UnrealProperty>> ReadStructArray( UnrealProperty prop, UnrealReader source, UnrealPackage pkg )
	{
		if ( prop == null || prop.RawSize == 0 ) yield break;
		var r = new UnrealReader( source.Buffer, prop.RawOffset, prop.RawSize );
		int count = r.ReadCheckedCount( 1, 10000 );
		for ( int i = 0; i < count; i++ )
		{
			var fields = ReadProperties( r, pkg, r.End, out bool terminated );
			if ( !terminated ) yield break;
			yield return fields;
		}
	}

	/// <summary>
	/// Reads an Array property of compact-index object references from the reader's backing buffer.
	/// </summary>
	public static int[] ReadObjectRefArray( UnrealProperty prop, UnrealReader source )
	{
		if ( prop == null || prop.RawSize <= 0 ) return Array.Empty<int>();
		var r = new UnrealReader( source.Buffer, prop.RawOffset, prop.RawSize );
		int count = r.ReadCheckedCount( 1, 10000 );
		if ( count <= 0 ) return Array.Empty<int>();

		var refs = new int[count];
		for ( int i = 0; i < count && r.Remaining > 0; i++ )
			refs[i] = r.ReadCompactIndex();

		return refs;
	}

	/// <summary>
	/// Reads an Array property of 32-bit integers (e.g., QuadVisibilityBitmap, EdgeTurnBitmap).
	/// </summary>
	public static int[] ReadInt32Array( UnrealProperty prop, UnrealReader source )
	{
		if ( prop == null || prop.RawSize <= 0 ) return Array.Empty<int>();
		var r = new UnrealReader( source.Buffer, prop.RawOffset, prop.RawSize );
		int count = r.ReadCheckedCount( 4, 262144 );
		var arr = new int[count];
		for ( int i = 0; i < count; i++ )
			arr[i] = r.ReadInt32();
		return arr;
	}
}

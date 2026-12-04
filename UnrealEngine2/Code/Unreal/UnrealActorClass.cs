using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace UnrealEngine2.Unreal;

/// <summary>
/// A placed actor's class: the nearest class in its lineage that the game's table lists, and its merged defaults.
/// </summary>
internal sealed record UnrealActorClass( string Kind, UnrealActorSpec Spec, UnrealVolumeRole Role, List<UnrealProperty> Defaults, string StartupLoop )
{
	internal static UnrealActorClass Resolve( UnrealActorTable table, UnrealObjectRef type, string name,
		Func<UnrealObjectRef, UnrealObjectRef> resolveSuper, Func<UnrealObjectRef, UnrealObjectRef> resolveClass,
		Dictionary<UnrealExport, List<UnrealProperty>> templates )
	{
		string kind = table.Contains( name ) ? name : null;
		var defaults = new List<UnrealProperty>();
		string startupLoop = null;
		var lineage = new List<UnrealObjectRef>();
		var seen = new HashSet<(string, int)>();
		for ( int depth = 0; !type.IsNull && depth < 64; depth++ )
		{
			if ( kind == null && table.Contains( type.ObjectName ) ) kind = type.ObjectName;
			var cls = resolveClass?.Invoke( type ) ?? default;
			if ( cls.LocalExport != null && cls.OwnerPackage != null )
			{
				if ( !templates.TryGetValue( cls.LocalExport, out var properties ) )
					templates[cls.LocalExport] = properties = ReadDefaults( cls.OwnerPackage, cls.LocalExport );
				foreach ( var prop in properties )
					if ( seen.Add( (prop.Name, prop.ArrayIndex) ) ) defaults.Add( prop );
				lineage.Add( cls );
				type = cls.OwnerPackage.ResolveRef( cls.LocalExport.SuperIndex );
			}
			else if ( resolveSuper != null )
				type = resolveSuper( type );
			else break;
		}
		var spec = table.Find( kind );
		if ( spec?.Kind is UnrealActorKind.Actor or UnrealActorKind.Decoration && defaults.Any( p => p.Name == "Mesh" && p.IntValue != 0 ) )
		{
			foreach ( var cls in lineage )
			{
				if ( cls.OwnerPackage.FindExport( cls.LocalExport.FullName + ".PostBeginPlay", "Function" ) == null ) continue;
				startupLoop = ReadDecorativeLoop( cls.OwnerPackage, cls.LocalExport );
				break;
			}
		}
		return new( kind, spec, table.FindVolume( kind ), defaults, startupLoop );
	}

	// Decorative classes often start a literal looping sequence in PostBeginPlay. Recognize
	// the simple visual initializer only; conditional game-state animation remains game-owned.
	static string ReadDecorativeLoop( UnrealPackage pkg, UnrealExport cls )
	{
		var text = pkg.FindExport( cls.FullName + ".ScriptText", "TextBuffer" );
		if ( text == null ) return null;
		var r = pkg.CreateExportReader( text );
		pkg.ReadObjectHeader( r, text );
		if ( r.Remaining < 9 ) return null;
		r.Skip( 8 ); // UTextBuffer.Pos and Top
		var source = r.ReadFString();
		var match = Regex.Match( source, @"(?i)\b(?:function|event)\s+PostBeginPlay\s*\(\s*\)\s*\{\s*(?:super\.PostBeginPlay\s*\(\s*\)\s*;\s*)?(?:if\s*\(\s*Level\.NetMode\s*!=\s*NM_DedicatedServer\s*\)\s*\{?\s*)?LoopAnim\s*\(\s*'([A-Za-z0-9_]+)'\s*\)" );
		return match.Success ? match.Groups[1].Value : null;
	}

	internal void ApplyDefaults( List<UnrealProperty> instance )
	{
		// Defaults have already been merged child first. Most instances contain only a few explicit overrides.
		var seen = instance.Select( p => (p.Name, p.ArrayIndex) ).ToHashSet();
		foreach ( var prop in Defaults )
			if ( !seen.Contains( (prop.Name, prop.ArrayIndex) ) ) instance.Add( prop );
	}

	// A KF UClass has variable-length UnrealScript bytecode before its UState and UClass headers.
	// The class state always ignores all probes and has no state-label table. Validate the following
	// counted dependency/name tables and the exact end of the default property stream before using it.
	static List<UnrealProperty> ReadDefaults( UnrealPackage pkg, UnrealExport exp )
	{
		if ( exp.SerialSize <= 0 ) return new();
		var r = pkg.CreateExportReader( exp );
		for ( int i = r.Start; i <= r.End - 40; i++ )
		{
			if ( r.Buffer[i] != 0xff || r.Buffer[i + 9] != 0xff ) continue;
			r.Seek( i );
			if ( r.ReadUInt64() != ulong.MaxValue || r.ReadUInt16() != ushort.MaxValue ) continue;
			try
			{
				r.Skip( 4 + 4 + 16 ); // StateFlags, ClassFlags, ClassGuid
				int deps = r.ReadCheckedCount( 9, 10000 );
				for ( int d = 0; d < deps; d++ ) { _ = r.ReadCompactIndex(); r.Skip( 8 ); }
				int imports = r.ReadCheckedCount( 1, 10000 );
				for ( int d = 0; d < imports; d++ ) _ = r.ReadCompactIndex();
				_ = r.ReadCompactIndex(); // Within
				_ = r.ReadCompactIndex(); // ConfigName
				int hidden = r.ReadCheckedCount( 1, 10000 );
				for ( int d = 0; d < hidden; d++ ) _ = r.ReadCompactIndex();
				var props = UnrealProperties.ReadProperties( r, pkg, r.End, out var terminated );
				if ( !terminated || r.Position != r.End ) continue;
				foreach ( var p in props ) { p.SourcePackage = pkg; p.SourceExport = exp; }
				return props;
			}
			catch ( IOException ) { }
			catch ( InvalidDataException ) { }
		}
		return new();
	}
}

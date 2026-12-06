using System.Collections.Concurrent;
using System.IO;
using UnrealEngine2.Unreal;
using ScriptFunction = System.Func<System.Collections.Generic.Dictionary<string,float>, System.Func<string,string,float>, float>;
using ActionProgram = System.Func<string,System.Collections.Generic.Dictionary<string,float>,System.Func<string,string,float>,float>;

namespace UnrealEngine2;

public sealed partial class KillingFloorMount
{
	// Resolve only an export from an indexed package. Delegates stay inside the host process.
	public Func<string,int,ActionProgram> MapActionCompiler => CompileMapAction;

	static readonly string[] ActionHooks = ["postbeginplay", "reset", "getscript", "initactionfor", "actioncompleted",
		"proceedtonextaction", "startssection", "endssection", "completewhentimer", "completewhentriggered",
		"waitforplayer", "getdistance", "tickedaction", "stillticking", "completeonanim"];
	readonly ConcurrentDictionary<UnrealPackage, ILookup<int, UnrealExport>> _actionMembers = new();

	ActionProgram CompileMapAction( string source, int index )
	{
		var pkg = IndexedPackage( source ) ?? throw new InvalidDataException( "Missing action package " + source );
		var placed = pkg.ResolveRef( index ).LocalExport;
		if ( placed == null || !TryResolveObject( pkg, pkg.ResolveRef( placed.ClassIndex ), ".u", out var owner, out var cls, "Class" ) )
			throw new InvalidDataException( "Missing action class" );
		var chain = Lineage( owner, cls ).TakeWhile( c => !c.Package.PackageName.Equals( "Core", StringComparison.OrdinalIgnoreCase ) ).ToArray();
		if ( !chain.Any( c => c.Package.PackageName.Equals( "Gameplay", StringComparison.OrdinalIgnoreCase ) && c.Class.ObjectName.Equals( "ScriptedAction", StringComparison.OrdinalIgnoreCase ) ) )
			throw new InvalidDataException( "Class does not inherit Gameplay.ScriptedAction" );

		var names = new UnrealGameplayFunction.ActionNames();
		var defaults = new List<UnrealProperty>();
		var virtuals = new Dictionary<string,(UnrealPackage Pkg, UnrealExport Fn)>( StringComparer.OrdinalIgnoreCase );
		var qualified = new Dictionary<string,(UnrealPackage Pkg, UnrealExport Fn)>( StringComparer.OrdinalIgnoreCase );
		var types = new Dictionary<string,string>();
		foreach ( var (p, c) in chain )
		{
			defaults.AddRange( UnrealActorClass.ReadDefaults( p, c, out _ ) );
			var members = _actionMembers.GetOrAdd( p, package => package.Exports.ToLookup( e => e.PackageIndex ) );
			foreach ( var member in members[c.Index + 1] )
			{
				string key = member.ObjectName.ToLowerInvariant();
				if ( member.ClassName == "Function" )
				{
					virtuals.TryAdd( key, (p, member) );
					qualified[p.PackageName + "." + member.FullName] = (p, member);
					if ( key is "movetogoal" or "turntogoal" or "getmovetargetfor" or "completeonlipsincanim"
						&& !(p.PackageName.Equals( "Gameplay", StringComparison.OrdinalIgnoreCase ) && c.ObjectName.Equals( "LatentScriptedAction", StringComparison.OrdinalIgnoreCase )) )
						throw new InvalidDataException( "Unsupported action callback " + member.FullName );
				}
				else if ( member.ClassName == "ObjectProperty" )
				{
					var reader = p.CreateExportReader( member );
					p.ReadObjectHeader( reader, member );
					reader.ReadCompactIndex(); reader.ReadCompactIndex(); reader.Skip( 8 ); reader.ReadCompactIndex();
					if ( p.ResolveRef( reader.ReadCompactIndex() ).ObjectName.Equals( "ScriptedSequence", StringComparison.OrdinalIgnoreCase ) )
						types.TryAdd( key, member.ClassName );
				}
				else if ( member.ClassName is "FloatProperty" or "IntProperty" or "ByteProperty" or "BoolProperty" or "NameProperty" )
					types.TryAdd( key, member.ClassName );
			}
		}
		float Scalar( string type, UnrealProperty value ) => type switch
		{
			"ObjectProperty" when value?.IntValue is > 0 or < 0 => throw new InvalidDataException( "unbound sequence object " + value.Name ),
			"NameProperty" => names.Intern( value?.StringValue ),
			"FloatProperty" => value?.FloatValue ?? 0,
			"BoolProperty" => value?.BoolValue == true ? 1 : 0,
			_ => value?.IntValue ?? 0
		};
		var cooked = pkg.ReadObjectHeader( pkg.CreateExportReader( placed ), placed );
		var fields = new Dictionary<string,float>();
		var initial = new Dictionary<string,float>();
		foreach ( var (key, type) in types )
		{
			fields[key] = Scalar( type, defaults.Find( key ) );
			initial[key] = cooked.Find( key ) is { } value ? Scalar( type, value ) : fields[key];
		}
		var hooks = new Dictionary<string,ScriptFunction>();
		var cache = new Dictionary<UnrealExport, UnrealGameplayFunction>();
		UnrealGameplayFunction.LinkedMethod Link( string key, UnrealObjectRef? direct )
		{
			var target = direct is { } path ? qualified.GetValueOrDefault( path.PackageName + "." + path.ObjectPath ) : virtuals.GetValueOrDefault( key );
			if ( target.Fn == null ) return null;
			if ( cache.TryGetValue( target.Fn, out var existing ) ) return existing.Method;
			if ( cache.Count >= 48 ) throw new InvalidDataException( "action method graph limit" );
			var code = new UnrealGameplayFunction( target.Pkg, target.Fn, false, fields, Link, false, null, names );
			cache.Add( target.Fn, code );
			if ( target.Pkg.PackageName.Equals( "Gameplay", StringComparison.OrdinalIgnoreCase ) && target.Fn.FullName.ToLowerInvariant() is
				"scriptedaction.actioncompleted" or "scriptedaction.postbeginplay" or "scriptedaction.reset" ) code.Method.Run = (_, _) => 0;
			else if ( target.Pkg.PackageName.Equals( "Gameplay", StringComparison.OrdinalIgnoreCase ) && target.Fn.FullName.Equals( "ScriptedAction.ProceedToSectionEnd", StringComparison.OrdinalIgnoreCase ) )
				code.Method.Run = (frame, _) => frame.Call( "sectionend", "" );
			else code.Build();
			return code.Method;
		}
		foreach ( var key in ActionHooks )
		{
			try
			{
				if ( Link( key, null ) != null ) hooks[key] = cache[virtuals[key].Fn].AsHook;
			}
			catch ( Exception e ) when ( e is InvalidDataException or EndOfStreamException )
			{
				// An unsupported completion query must not prevent an immediate action or a skipped section.
				string message = cls.ObjectName + "." + key + ": " + e.Message;
				hooks[key] = (_, _) => throw new InvalidDataException( message );
				cache.Clear();
			}
		}
		return (method, values, call) =>
		{
			if ( method == "$init" )
			{
				foreach ( var (key, value) in initial ) values[key] = value;
				return 0;
			}
			if ( method.StartsWith( "$name.", StringComparison.Ordinal ) ) return names.Intern( method[6..] );
			return hooks.TryGetValue( method, out var fn ) ? fn( values, call ) : 0;
		};
	}
}

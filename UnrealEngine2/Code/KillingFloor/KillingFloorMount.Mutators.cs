using System.Text;
using UnrealEngine2.Unreal;
using UnrealEngine2.Unreal.Vm;
using ScriptFunction = System.Func<System.Collections.Generic.Dictionary<string,float>,System.Func<string,string,float>,float>;

namespace UnrealEngine2;

public sealed partial class KillingFloorMount
{
	HashSet<string> RegisteredMutators( List<Dictionary<string,string>> scan )
	{
		var registered = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var path in ScriptRegistries )
		{
			byte[] contents;
			try { contents = ReadFileBytes( path, 2 * 1024 * 1024 ); }
			catch ( Exception ex ) when ( ex is IOException or InvalidDataException )
			{
				ScanRecord( scan, Path.GetFileNameWithoutExtension( path ), "", "Error", "Mutator registry", ex.Message );
				continue;
			}
			using var input = new MemoryStream( contents );
			using var reader = new StreamReader( input, Encoding.UTF8, detectEncodingFromByteOrderMarks: true );
			while ( reader.ReadLine() is { } line )
			{
				int eq = line.IndexOf( '=' );
				if ( eq < 0 || !line[..eq].Trim().Equals( "Mutator", StringComparison.OrdinalIgnoreCase ) ) continue;
				string record = line[(eq + 1)..].Trim();
				if ( !record.StartsWith( '(' ) || !record.EndsWith( ')' ) ) continue;
				int start = 1;
				bool quoted = false;
				for ( int i = 1; i < record.Length; i++ )
				{
					if ( record[i] == '"' ) quoted = !quoted;
					if ( quoted || record[i] != ',' && i != record.Length - 1 ) continue;
					string field = record[start..i];
					start = i + 1;
					int separator = field.IndexOf( '=' );
					if ( separator < 0 || !field[..separator].Trim().Equals( "ClassName", StringComparison.OrdinalIgnoreCase ) ) continue;
					registered.Add( field[(separator + 1)..].Trim().Trim( '"' ) );
					break;
				}
			}
		}
		return registered;
	}

	Dictionary<string,string> ReadMatchMutator( UnrealPackage pkg, UnrealExport cls,
		Dictionary<UnrealExport,(List<UnrealProperty> Props, uint Flags)> defaults,
		Dictionary<string, Dictionary<string, ScriptFunction>> functions, List<Dictionary<string,string>> scan )
	{
		var chain = Lineage( pkg, cls, includeEngine: true ).ToArray();
		if ( !chain.Any( c => c.Package.PackageName == "Engine" && c.Class.ObjectName == "Mutator" ) ) return null;
		var props = ClassDefaults( chain, defaults, true );
		if ( (defaults[cls].Flags & 1u) != 0 ) return null;
		var id = pkg.PackageName + "." + cls.FullName;
		var row = new Dictionary<string,string>
		{
			["Class"] = id, ["Type"] = "Mutator", ["Bases"] = "engine.mutator",
			["Name"] = props.GetString( "FriendlyName" ) ?? cls.ObjectName, ["Description"] = props.GetString( "Description" ) ?? "",
			["Group"] = props.GetString( "GroupName" ) ?? "", ["VmSupported"] = "True"
		};

		var methods = new Dictionary<string,(UnrealPackage Package, UnrealExport Function)>( StringComparer.OrdinalIgnoreCase );
		foreach ( var c in chain.TakeWhile( c => !RetailScripts.Contains( c.Package.PackageName ) ) )
		{
			if ( !_scriptMembers.TryGetValue( c.Package, out var members ) ) _scriptMembers[c.Package] = members = c.Package.Exports.ToLookup( e => e.PackageIndex );
			foreach ( var fn in members[c.Class.Index + 1].Where( e => e.ClassName == "Function" ) )
				methods.TryAdd( fn.ObjectName, (c.Package, fn) );
		}

		var inheritedEvents = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var c in chain.Where( c => RetailScripts.Contains( c.Package.PackageName ) ) )
		{
			if ( !_scriptMembers.TryGetValue( c.Package, out var members ) ) _scriptMembers[c.Package] = members = c.Package.Exports.ToLookup( e => e.PackageIndex );
			foreach ( var fn in members[c.Class.Index + 1] )
				if ( fn.ClassName == "Function" ) inheritedEvents.Add( fn.ObjectName );
		}

		var vmLoader = GetSharedVmLoader();
		var vmClass = vmLoader.LoadClass( pkg, cls );

		var grants = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		var spawnedClasses = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		var referencedClasses = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		var unsupported = new List<string>();
		var bound = new List<string>();
		bool hasStart = false, hasTimer = false, hasReplacement = false, hasModifyPlayer = false;

		// Compile all non-retail methods on the mutator class to validate bytecode and collect static hints.
		foreach ( var hook in methods.Values.Where( m => inheritedEvents.Contains( m.Function.ObjectName ) ) )
		{
			string name = hook.Function.ObjectName;
			if ( name.ToLowerInvariant() is "fillplayinfo" or "getdescriptiontext" or "getdisplaytext" )
			{
				ScanRecord( scan, pkg.PackageName, cls.FullName, "Unsupported", name, "KF1 settings menu" );
				continue;
			}
			try
			{
				var fn = vmClass?.FindMethod( name );
				if ( fn?.Export != null )
				{
					var body = UeScriptCompiler.CompileFunction( fn );
					if ( body != null )
					{
						foreach ( var g in body.GrantedWeapons ) grants.Add( g );
						foreach ( var s in body.SpawnedClasses ) spawnedClasses.Add( s );
						foreach ( var r in body.ReferencedClasses ) referencedClasses.Add( r );
					}
				}
				if ( name.Equals( "ModifyPlayer", StringComparison.OrdinalIgnoreCase ) ) hasModifyPlayer = true;
				else if ( name.Equals( "PostBeginPlay", StringComparison.OrdinalIgnoreCase ) ) hasStart = true;
				else if ( name.Equals( "Timer", StringComparison.OrdinalIgnoreCase ) ) hasTimer = true;
				else if ( name.Equals( "CheckReplacement", StringComparison.OrdinalIgnoreCase ) ) hasReplacement = true;
				bound.Add( name );
			}
			catch ( Exception ex ) when ( ex is IOException or InvalidDataException or EndOfStreamException )
			{
				unsupported.Add( name );
				ScanRecord( scan, pkg.PackageName, cls.FullName, "Unsupported", name, ex.Message );
			}
		}

		// Also scan helper methods declared on the mutator class for Spawn/GiveWeapon/Class references.
		foreach ( var helper in methods.Values.Where( m => !inheritedEvents.Contains( m.Function.ObjectName ) ) )
		{
			try
			{
				var fn = vmClass?.FindMethod( helper.Function.ObjectName );
				if ( fn?.Export != null && UeScriptCompiler.CompileFunction( fn ) is { } body )
				{
					foreach ( var g in body.GrantedWeapons ) grants.Add( g );
					foreach ( var s in body.SpawnedClasses ) spawnedClasses.Add( s );
					foreach ( var r in body.ReferencedClasses ) referencedClasses.Add( r );
				}
			}
			catch { }
		}

		if ( hasModifyPlayer && unsupported.Count == 0 )
		{
			row["GrantClasses"] = string.Join( ",", grants );
			functions[id] = new( StringComparer.OrdinalIgnoreCase )
			{
				["ModifyPlayer"] = CreateVmModifyPlayerHook( pkg, cls )
			};
		}

		if ( unsupported.Count == 0 && (hasStart || hasTimer || hasReplacement) )
		{
			_installRules[id] = new( pkg, cls, hasStart, hasTimer, hasReplacement );
			row["SpawnClasses"] = string.Join( ",", spawnedClasses );
			if ( hasReplacement )
			{
				row["PickupInstaller"] = "True";
				row["ReferencedClasses"] = string.Join( ",", referencedClasses );
			}
			row["SquadInstaller"] = "True";
		}

		if ( unsupported.Count == 0 )
			foreach ( var name in bound ) ScanRecord( scan, pkg.PackageName, cls.FullName, "Bound", name, "" );
		row["ScriptHooks"] = string.Join( ", ", bound );
		row["UnsupportedScript"] = string.Join( ", ", unsupported );
		return row;
	}

	ScriptFunction CreateVmModifyPlayerHook( UnrealPackage pkg, UnrealExport cls )
	{
		return (values, call) =>
		{
			var loader = CreateVmLoader();
			var vm = new UeScriptVm( loader );
			vm.OnHostCall = (cbName, cbTarget, cbArgs) =>
			{
				if ( cbName.Equals( "GiveWeapon", StringComparison.OrdinalIgnoreCase ) && cbArgs.Length > 0 )
					return UeValue.FromFloat( call( "giveweapon", cbArgs[0].Value.AsString() ) );
				if ( cbName.Equals( "NextMutator", StringComparison.OrdinalIgnoreCase ) )
					return UeValue.FromFloat( call( "nextmutator", "" ) );
				return UeValue.Null;
			};
			var mutCls = loader.LoadClass( pkg, cls );
			var mut = vm.AddMutator( mutCls, runLifecycle: false );
			var pawn = vm.CreateObject( loader.FindClass( "KFMod.KFHumanPawn" ) ?? loader.FindClass( "Engine.Pawn" ), "PlayerPawn" );
			vm.Call( mut, "ModifyPlayer", [new UeSlot( UeValue.FromObject( pawn ) )] );
			return 0f;
		};
	}
}

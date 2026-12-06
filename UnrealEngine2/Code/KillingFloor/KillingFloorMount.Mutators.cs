using System.Text;
using UnrealEngine2.Unreal;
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
			try { contents = ReadFileBytes( path ); }
			catch ( IOException ex )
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
			["Group"] = props.GetString( "GroupName" ) ?? ""
		};
		var methods = new Dictionary<string,(UnrealPackage Package, UnrealExport Function)>( StringComparer.OrdinalIgnoreCase );
		var qualified = new Dictionary<string,(UnrealPackage Package, UnrealExport Function)>( StringComparer.OrdinalIgnoreCase );
		foreach ( var c in chain.TakeWhile( c => !RetailScripts.Contains( c.Package.PackageName ) ) )
		{
			if ( !_scriptMembers.TryGetValue( c.Package, out var members ) ) _scriptMembers[c.Package] = members = c.Package.Exports.ToLookup( e => e.PackageIndex );
			foreach ( var fn in members[c.Class.Index + 1].Where( e => e.ClassName == "Function" ) )
			{
				methods.TryAdd( fn.ObjectName, (c.Package, fn) );
				qualified.TryAdd( c.Package.PackageName + "." + fn.FullName, (c.Package, fn) );
			}
		}
		var grants = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		var compiled = new Dictionary<UnrealExport,UnrealGameplayFunction>();
		UnrealGameplayFunction.LinkedMethod Resolve( string name, UnrealObjectRef? direct )
		{
			var table = direct.HasValue ? qualified : methods;
			string key = direct is { } r ? r.PackageName + "." + r.ObjectPath : name;
			if ( !table.TryGetValue( key, out var target ) ) return null;
			if ( compiled.TryGetValue( target.Function, out var existing ) ) return existing.Method;
			if ( compiled.Count >= 48 ) throw new InvalidDataException( "mutator method graph limit" );
			var code = new UnrealGameplayFunction( target.Package, target.Function, false, new Dictionary<string,float>(), Resolve, false, null, grantedWeapons: grants );
			compiled.Add( target.Function, code );
			code.Build();
			return code.Method;
		}
		var spawnedClasses = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		var referencedClasses = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		var installMethods = new Dictionary<UnrealExport,UnrealGameplayFunction.MatchMethod>();
		UnrealGameplayFunction.MatchMethod LinkInstall( string name, UnrealObjectRef? direct )
		{
			var table = direct.HasValue ? qualified : methods;
			string key = direct is { } r ? r.PackageName + "." + r.ObjectPath : name;
			if ( !table.TryGetValue( key, out var target ) ) return null;
			if ( installMethods.TryGetValue( target.Function, out var known ) ) return known;
			if ( installMethods.Count >= 48 ) throw new InvalidDataException( "match installation method graph limit" );
			var method = new UnrealGameplayFunction.MatchMethod();
			installMethods.Add( target.Function, method );
			var body = new UnrealGameplayFunction( target.Package, target.Function, false, new Dictionary<string,float>(), null, false, null );
			body.BuildMatch( method, LinkInstall, referencedClasses, spawnedClasses );
			return method;
		}
		var unsupported = new List<string>();
		var bound = new List<string>();
		UnrealGameplayFunction.MatchMethod start = null, timer = null, replacement = null;
		var inheritedEvents = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var c in chain.Where( c => RetailScripts.Contains( c.Package.PackageName ) ) )
		{
			if ( !_scriptMembers.TryGetValue( c.Package, out var members ) ) _scriptMembers[c.Package] = members = c.Package.Exports.ToLookup( e => e.PackageIndex );
			foreach ( var fn in members[c.Class.Index + 1] )
				if ( fn.ClassName == "Function" ) inheritedEvents.Add( fn.ObjectName );
		}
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
				if ( name.Equals( "ModifyPlayer", StringComparison.OrdinalIgnoreCase ) )
				{
					Resolve( name, null );
					functions[id] = new( StringComparer.OrdinalIgnoreCase ) { ["ModifyPlayer"] = compiled[hook.Function].AsHook };
					row["GrantClasses"] = string.Join( ",", grants );
				}
				else if ( name.Equals( "PostBeginPlay", StringComparison.OrdinalIgnoreCase ) ) start = LinkInstall( name, null );
				else if ( name.Equals( "Timer", StringComparison.OrdinalIgnoreCase ) ) timer = LinkInstall( name, null );
				else if ( name.Equals( "CheckReplacement", StringComparison.OrdinalIgnoreCase ) ) replacement = LinkInstall( name, null );
				else throw new InvalidDataException( "match host has no binding" );
				bound.Add( name );
			}
			catch ( InvalidDataException ex )
			{
				unsupported.Add( name );
				ScanRecord( scan, pkg.PackageName, cls.FullName, "Unsupported", name, ex.Message );
			}
		}
		if ( unsupported.Count == 0 && (start != null || replacement != null) )
		{
			var initial = new UnrealGameplayFunction.RuleObject();
			foreach ( var prop in props )
				if ( prop.StringValue != null ) initial.TryAdd( prop.Name, prop.StringValue );
				else if ( prop.Type is UnrealPropertyType.Int or UnrealPropertyType.Byte ) initial.TryAdd( prop.Name, prop.IntValue );
				else if ( prop.Type == UnrealPropertyType.Float ) initial.TryAdd( prop.Name, prop.FloatValue );
				else if ( prop.Type == UnrealPropertyType.Bool ) initial.TryAdd( prop.Name, prop.BoolValue ? 1 : 0 );
			_installRules[id] = new( start, timer, replacement, initial );
			row["SpawnClasses"] = string.Join( ",", spawnedClasses );
			if ( replacement != null )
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
}

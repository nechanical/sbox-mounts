using UnrealEngine2.Unreal;
using RuleObject = UnrealEngine2.Unreal.UnrealGameplayFunction.RuleObject;
using RuleArray = UnrealEngine2.Unreal.UnrealGameplayFunction.RuleArray;

namespace UnrealEngine2;

public sealed partial class KillingFloorMount
{
	sealed record InstallRule( UnrealGameplayFunction.MatchMethod Start, UnrealGameplayFunction.MatchMethod Timer,
		UnrealGameplayFunction.MatchMethod Replacement, RuleObject Defaults );
	readonly Dictionary<string,InstallRule> _installRules = new( StringComparer.OrdinalIgnoreCase );
	readonly Dictionary<string,string[]> _levelRuleItems = new( StringComparer.OrdinalIgnoreCase );

	void IndexLevelRules( UnrealPackage pkg, UnrealExport cls, (UnrealPackage Package, UnrealExport Class)[] chain,
		Dictionary<UnrealExport,(List<UnrealProperty> Props, uint Flags)> cache )
	{
		// Data is enough only for a level rule whose subclass does not introduce executable behavior.
		foreach ( var (owner, child) in chain.TakeWhile( c => !RetailScripts.Contains( c.Package.PackageName ) ) )
		{
			if ( !_scriptMembers.TryGetValue( owner, out var members ) ) _scriptMembers[owner] = members = owner.Exports.ToLookup( e => e.PackageIndex );
			if ( members[child.Index + 1].Any( e => e.ClassName is "Function" or "State" ) ) return;
		}
		// UCC serializes both whole dynamic arrays and individual overridden slots.
		// Apply parent defaults first so a child can replace or clear either form.
		var tables = new Dictionary<string,Dictionary<int,string>>( StringComparer.OrdinalIgnoreCase );
		ClassDefaults( chain, cache, true );
		foreach ( var c in chain.Reverse() )
		foreach ( var prop in cache[c.Class].Props )
		{
			if ( !prop.Name.EndsWith( "ItemForSale", StringComparison.OrdinalIgnoreCase ) || prop.Name.Equals( "FaveItemForSale", StringComparison.OrdinalIgnoreCase ) ) continue;
			if ( !tables.TryGetValue( prop.Name, out var slots ) ) tables[prop.Name] = slots = new();
			void SetSlot( int slot, int index )
			{
				var item = prop.SourcePackage.ResolveRef( index );
				if ( item.IsNull ) slots.Remove( slot );
				else slots[slot] = item.PackageName + "." + item.ObjectPath;
			}
			if ( prop.Type is UnrealPropertyType.Object or UnrealPropertyType.Class ) SetSlot( prop.ArrayIndex, prop.IntValue );
			else if ( prop.Type == UnrealPropertyType.Array )
			{
				slots.Clear();
				var source = prop.SourcePackage.CreateExportReader( prop.SourceExport );
				var reader = new UnrealReader( source.Buffer, prop.RawOffset, prop.RawSize );
				int count = reader.ReadCompactIndex();
				if ( count is < 0 or > 4096 ) throw new InvalidDataException( "level rules item count" );
				for ( int i = 0; i < count; ++i ) SetSlot( i, reader.ReadCompactIndex() );
			}
		}
		_levelRuleItems[pkg.PackageName + "." + cls.FullName] = tables.Values.SelectMany( t => t.Values ).Distinct( StringComparer.OrdinalIgnoreCase ).ToArray();
	}

	void CheckMatchDependencies( List<Dictionary<string,string>> rows, List<Dictionary<string,string>> scan,
		Dictionary<UnrealExport,(List<UnrealProperty> Props, uint Flags)> defaults )
	{
		foreach ( var entry in rows.Where( r => r.ContainsKey( "SpawnClasses" ) ) )
		foreach ( var name in entry["SpawnClasses"].Split( ',', StringSplitOptions.RemoveEmptyEntries ) )
		{
			if ( _levelRuleItems.ContainsKey( name ) ) continue;
			string detail = "Unbound spawned class " + name;
			try
			{
				if ( TryResolveObject( null, PathReference( name, "Class" ), ".u", out var pkg, out var cls, "Class" ) )
				{
					var chain = Lineage( pkg, cls, includeEngine: true ).ToArray();
					if ( chain.Any( c => c.Package.PackageName.Equals( "KFMod", StringComparison.OrdinalIgnoreCase ) && c.Class.ObjectName.Equals( "KFLevelRules", StringComparison.OrdinalIgnoreCase ) ) )
						IndexLevelRules( pkg, cls, chain, defaults );
				}
			}
			catch ( Exception e ) when ( e is IOException or InvalidDataException or ArgumentOutOfRangeException )
			{
				detail += " (" + e.Message + ")";
			}
			if ( _levelRuleItems.ContainsKey( name ) ) continue;
			string id = entry["Class"];
			string[] fullName = id.Split( '.', 2 );
			_installRules.Remove( id );
			entry.Remove( "SquadInstaller" );
			entry.Remove( "PickupInstaller" );
			entry["UnsupportedScript"] = "Spawn(" + name + ")";
			entry["ScriptHooks"] = "";
			scan.RemoveAll( r => r["Package"] == fullName[0] && r["Class"] == fullName[1] && r["Status"] == "Bound" );
			ScanRecord( scan, fullName[0], fullName[1], "Unsupported", "Match installation", detail );
			break;
		}
	}

	public Func<string,string> WorkshopPickupInventory => PickupInventory;
	string PickupInventory( string qualified )
	{
		if ( !TryResolveObject( null, PathReference( qualified, "Class" ), ".u", out var pkg, out var cls, "Class" ) ) return "";
		var prop = ClassDefaults( Lineage( pkg, cls ).ToArray(), new(), true ).Find( "InventoryType" );
		if ( prop == null ) return "";
		var inv = prop.SourcePackage.ResolveRef( prop.IntValue );
		return inv.IsNull ? "" : inv.PackageName + "." + inv.ObjectPath;
	}

	public string[][] WorkshopPickupDefaults
	{
		get
		{
			if ( !TryResolveObject( null, PathReference( "KFMod.KFRandomItemSpawn", "Class" ), ".u", out var pkg, out var cls, "Class" ) ) return [];
			var props = ClassDefaults( Lineage( pkg, cls ).ToArray(), new(), true );
			var types = new string[11]; var weights = new string[11];
			for ( int i = 0; i < 11; i++ )
			{
				var p = props.Find( "PickupClasses", i );
				var reference = p == null ? default : p.SourcePackage.ResolveRef( p.IntValue );
				types[i] = reference.IsNull ? "" : reference.PackageName + "." + reference.ObjectPath;
				weights[i] = (props.Find( "PickupWeight", i )?.IntValue ?? 0).ToString();
			}
			return [types, weights];
		}
	}
	public Func<string[],string[][],int,string[][]> WorkshopConfigureMatch => ConfigureMatchLegacy;
	public Func<string[],Dictionary<string,string[]>,int,Dictionary<string,string[]>> WorkshopConfigureMatchNamed => ConfigureMatchNamed;

	static readonly string[] SquadKeys = ["StandardSquads", "ShortSpecialSquads", "NormalSpecialSquads", "LongSpecialSquads"];
	static readonly string[] LegacyMatchInput = [.. SquadKeys, "RetailClasses", "PickupClasses", "PickupWeights", "ElapsedSeconds"];
	static readonly string[] LegacyMatchOutput = [.. SquadKeys, "ShopItems", "PickupClasses", "PickupWeights", "RemovedMutators", "NextTimer"];

	string[][] ConfigureMatchLegacy( string[] selected, string[][] source, int netMode )
	{
		var named = new Dictionary<string,string[]>();
		// The legacy input only applied pickup overrides when both tables were provided.
		int length = source.Length == 6 ? 5 : Math.Min( LegacyMatchInput.Length, source.Length );
		for ( int i = 0; i < length; i++ )
			named.Add( LegacyMatchInput[i], source[i] );
		var result = ConfigureMatchNamed( selected, named, netMode );
		return LegacyMatchOutput.Select( key => result[key] ).ToArray();
	}

	// RetailClasses lists monster classes in MID order. Output squads list the resolved concrete classes.
	Dictionary<string,string[]> ConfigureMatchNamed( string[] selected, Dictionary<string,string[]> source, int netMode )
	{
		bool hasSelection = selected is { Length: > 0 };
		if ( hasSelection ) EnsureWorkshopPackages();
		lock ( _workshopLock )
		{
			if ( hasSelection ) EnsureWorkshopIndex();
			return ConfigureMatch( selected ?? [], source, netMode );
		}
	}

	Dictionary<string,string[]> ConfigureMatch( string[] selected, Dictionary<string,string[]> source, int netMode )
	{
		string[] Read( string key ) => source?.GetValueOrDefault( key ) ?? [];
		var retail = Read( "RetailClasses" );
		RuleObject EmptyMonster() => new() { IsStruct = true, ["MID"] = "", ["MClassName"] = "" };
		var classes = new RuleArray( EmptyMonster );
		RuleObject Monster( int i ) => new() { IsStruct = true, ["MID"] = ((char)('A' + i)).ToString(), ["MClassName"] = retail[i] };
		for ( int i = 0; i < retail.Length; ++i ) classes.Add( Monster( i ) );
		var standard = new RuleArray( () => "" ); standard.AddRange( Read( "StandardSquads" ) );
		var collection = new RuleObject { ["MonsterClasses"] = classes, ["StandardMonsterClasses"] = new RuleArray( EmptyMonster ) };
		foreach ( string key in SquadKeys.Skip( 1 ) )
		{
			var waves = new RuleArray( () => new RuleObject() );
			foreach ( string squad in Read( key ) )
			{
				var types = new RuleArray( () => "" );
				var counts = new RuleArray( () => 0 );
				for ( int j = 1; j < squad.Length; j += 2 )
				{
					int index = squad[j] - 'A';
					if ( (uint)index >= retail.Length ) continue;
					types.Add( retail[index] ); counts.Add( squad[j - 1] - '0' );
				}
				waves.Add( new RuleObject { IsStruct = true, ["ZedClass"] = types, ["NumZeds"] = counts } );
			}
			collection[key] = waves;
		}
		var game = new RuleObject { ["KFLRules"] = new RuleObject(), ["StandardMonsterSquads"] = standard, ["MonsterCollection"] = collection, ["StandardMonsterClasses"] = new RuleArray( EmptyMonster ) };
		var level = new RuleObject { ["Game"] = game, ["NetMode"] = netMode };
		var actors = new List<(InstallRule Rule, UnrealGameplayFunction.RuleRun Run)>();
		RuleObject Spawn( string name )
		{
			if ( !_levelRuleItems.TryGetValue( name, out var list ) ) throw new InvalidDataException( "unsupported level rules " + name );
			return new RuleObject { ["$items"] = list };
		}
		foreach ( var name in selected )
		{
			if ( !_installRules.TryGetValue( name, out var mod ) ) continue;
			var self = new RuleObject { LocalFields = true };
			foreach ( var pair in mod.Defaults ) self[pair.Key] = pair.Value;
			self["Level"] = level;
			self["$class"] = name;
			self["Class"] = new RuleObject { ["Outer"] = new RuleObject { ["Name"] = name.Split( '.' )[0] } };
			var run = new UnrealGameplayFunction.RuleRun( self, Spawn );
			mod.Start?.Run( run, [] );
			actors.Add( (mod, run) );
		}
		// Map actors pass CheckReplacement before their PostBeginPlay restores forced defaults.
		var pickupTypes = new RuleArray( () => null ); var pickupWeights = new RuleArray( () => 0 );
		pickupTypes.Resize( 11 ); pickupWeights.Resize( 11 );
		var marker = new RuleObject { ["PickupClasses"] = pickupTypes, ["PickupWeight"] = pickupWeights };
		var sourceTypes = Read( "PickupClasses" );
		var sourceWeights = Read( "PickupWeights" );
		for ( int i = 0; i < Math.Min( 11, sourceTypes.Length ); i++ )
			{
			pickupTypes[i] = string.IsNullOrEmpty( sourceTypes[i] ) ? null : sourceTypes[i];
			pickupWeights[i] = i < sourceWeights.Length && int.TryParse( sourceWeights[i], out int w ) ? w : 0;
		}
		int relevant = 0;
		bool keep = true;
		foreach ( var actor in actors )
		{
			if ( actor.Rule.Replacement == null || actor.Run.Self.ContainsKey( "$destroyed" ) ) continue;
			actor.Run.Pickup = marker;
			if ( Convert.ToInt32( actor.Rule.Replacement.Run( actor.Run, [new( marker ), new( relevant, v => relevant = Convert.ToInt32( v ) )] ) ) == 0 )
			{ keep = false; actor.Run.Pickup = null; break; }
			actor.Run.Pickup = null;
		}
		var elapsedInput = Read( "ElapsedSeconds" );
		double elapsed = elapsedInput.Length > 0
			? double.Parse( elapsedInput[0], System.Globalization.CultureInfo.InvariantCulture ) : double.PositiveInfinity;
		double nextTimer = double.PositiveInfinity;
		foreach ( var actor in actors.Where( a => !a.Run.Self.ContainsKey( "$destroyed" ) && a.Rule.Timer != null )
			.OrderBy( a => Convert.ToDouble( a.Run.Self.GetValueOrDefault( "$timer" ) ) ) )
			{
			double when = Convert.ToDouble( actor.Run.Self.GetValueOrDefault( "$timer" ) );
			if ( when <= 0 ) continue;
			if ( when > elapsed ) { nextTimer = Math.Min( nextTimer, when ); continue; }
			actor.Run.InTimer = true;
			actor.Rule.Timer.Run( actor.Run, [] );
		}
		// Retail survival resolves squad letters from the monster collection. A mutator
		// that only edits the game type's StandardMonsterClasses cannot replace that table.
		var byId = new Dictionary<string,string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var entry in (RuleArray)collection["MonsterClasses"] )
			if ( entry is RuleObject row && row.GetValueOrDefault( "MID" ) is string id && row.GetValueOrDefault( "MClassName" ) is string name )
				byId.TryAdd( id, name );
		var result = new Dictionary<string,string[]>
		{
			["NextTimer"] = double.IsFinite( nextTimer ) ? [nextTimer.ToString( "R", System.Globalization.CultureInfo.InvariantCulture )] : [],
			["RemovedMutators"] = actors.Where( a => a.Run.Self.ContainsKey( "$destroyed" ) ).Select( a => (string)a.Run.Self["$class"] ).ToArray(),
			["ShopItems"] = game["KFLRules"] is RuleObject active && !active.ContainsKey( "$destroyed" ) && active.GetValueOrDefault( "$items" ) is string[] items ? items : [],
			["PickupClasses"] = keep ? pickupTypes.Select( p => p as string ?? "" ).ToArray() : [],
			["PickupWeights"] = pickupWeights.Select( p => Convert.ToString( p, System.Globalization.CultureInfo.InvariantCulture ) ).ToArray()
		};
		result["StandardSquads"] = ((RuleArray)game["StandardMonsterSquads"]).Select( entry =>
		{
			string text = entry as string ?? "";
			var members = new List<string>();
			for ( int i = 1; i < text.Length; i += 2 )
				if ( byId.TryGetValue( text[i].ToString(), out var cls ) && text[i - 1] is >= '1' and <= '9' )
					members.AddRange( Enumerable.Repeat( cls, text[i - 1] - '0' ) );
			return string.Join( ",", members );
		} ).ToArray();
		foreach ( string key in SquadKeys.Skip( 1 ) )
			result[key] = ((RuleArray)collection[key]).Cast<RuleObject>().Select( wave =>
			{
				var types = (RuleArray)wave["ZedClass"]; var counts = (RuleArray)wave["NumZeds"];
				var members = new List<string>();
				for ( int j = 0; j < Math.Min( types.Count, counts.Count ); ++j )
				{
					int count = Convert.ToInt32( counts[j] );
					if ( count > 512 - members.Count ) throw new InvalidDataException( "special squad size" );
					if ( count > 0 && types[j] is string name ) members.AddRange( Enumerable.Repeat( name, count ) );
				}
				return string.Join( ",", members );
			} ).ToArray();
		return result;
	}
}

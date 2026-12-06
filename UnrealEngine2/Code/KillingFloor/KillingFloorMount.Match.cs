using System.Globalization;
using UnrealEngine2.Unreal;
using UnrealEngine2.Unreal.Vm;

namespace UnrealEngine2;

public sealed partial class KillingFloorMount
{
	sealed record InstallRule( UnrealPackage Package, UnrealExport Export, bool HasStart, bool HasTimer, bool HasReplacement );
	readonly Dictionary<string, InstallRule> _installRules = new( StringComparer.OrdinalIgnoreCase );
	readonly Dictionary<string, string[]> _levelRuleItems = new( StringComparer.OrdinalIgnoreCase );

	void IndexLevelRules( UnrealPackage pkg, UnrealExport cls, (UnrealPackage Package, UnrealExport Class)[] chain,
		Dictionary<UnrealExport, (List<UnrealProperty> Props, uint Flags)> cache )
	{
		// UCC serializes both whole dynamic arrays and individual overridden slots.
		// Apply parent defaults first so a child can replace or clear either form.
		var tables = new Dictionary<string, Dictionary<int, string>>( StringComparer.OrdinalIgnoreCase );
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

	void CheckMatchDependencies( List<Dictionary<string, string>> rows, List<Dictionary<string, string>> scan,
		Dictionary<UnrealExport, (List<UnrealProperty> Props, uint Flags)> defaults )
	{
		foreach ( var entry in rows.Where( r => r.ContainsKey( "SpawnClasses" ) ) )
		foreach ( var name in entry["SpawnClasses"].Split( ',', StringSplitOptions.RemoveEmptyEntries ) )
		{
			if ( _levelRuleItems.ContainsKey( name ) ) continue;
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
				ScanRecord( scan, entry["Class"].Split( '.', 2 )[0], entry["Class"].Split( '.', 2 )[^1], "Warning", "Spawned class", $"{name} ({e.Message})" );
			}
		}
	}

	public Func<string, string> WorkshopPickupInventory => PickupInventory;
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
	public Func<string[], string[][], int, string[][]> WorkshopConfigureMatch => ConfigureMatchLegacy;
	public Func<string[], Dictionary<string, string[]>, int, Dictionary<string, string[]>> WorkshopConfigureMatchNamed => ConfigureMatchNamed;

	static readonly string[] SquadKeys = ["StandardSquads", "ShortSpecialSquads", "NormalSpecialSquads", "LongSpecialSquads"];
	static readonly string[] LegacyMatchInput = [.. SquadKeys, "RetailClasses", "PickupClasses", "PickupWeights", "ElapsedSeconds"];
	static readonly string[] LegacyMatchOutput = [.. SquadKeys, "ShopItems", "PickupClasses", "PickupWeights", "RemovedMutators", "NextTimer"];

	string[][] ConfigureMatchLegacy( string[] selected, string[][] source, int netMode )
	{
		var named = new Dictionary<string, string[]>();
		// The legacy input only applied pickup overrides when both tables were provided.
		int length = source.Length == 6 ? 5 : Math.Min( LegacyMatchInput.Length, source.Length );
		for ( int i = 0; i < length; i++ )
			named.Add( LegacyMatchInput[i], source[i] );
		var result = ConfigureMatchNamed( selected, named, netMode );
		return LegacyMatchOutput.Select( key => result[key] ).ToArray();
	}

	// RetailClasses lists monster classes in MID order. Output squads list the resolved concrete classes.
	Dictionary<string, string[]> ConfigureMatchNamed( string[] selected, Dictionary<string, string[]> source, int netMode )
	{
		bool hasSelection = selected is { Length: > 0 };
		if ( hasSelection ) EnsureWorkshopPackages();
		lock ( _workshopLock )
		{
			if ( hasSelection ) EnsureWorkshopIndex();
			return ConfigureMatch( selected ?? [], source, netMode );
		}
	}

	Dictionary<string, string[]> ConfigureMatch( string[] selected, Dictionary<string, string[]> source, int netMode )
	{
		string[] Read( string key ) => source?.GetValueOrDefault( key ) ?? [];
		var loader = CreateVmLoader();
		var vm = new UeScriptVm( loader, netMode ) { RunMutatorCheckReplacement = false };
		var spawnedShopItems = new Dictionary<UeObject, string[]>();
		vm.OnActorSpawned = actor =>
		{
			if ( actor.Class != null && _levelRuleItems.TryGetValue( actor.Class.QualifiedName, out var list ) )
				spawnedShopItems[actor] = list;
		};

		var retail = Read( "RetailClasses" );
		static UeValue EmptyMonster()
		{
			var s = new UeStruct( "MonsterStruct" );
			s.Set( "MID", UeValue.FromString( "" ) );
			s.Set( "MClassName", UeValue.FromString( "" ) );
			return UeValue.FromStruct( s );
		}
		var classes = new UeArray( EmptyMonster );
		for ( int i = 0; i < retail.Length; ++i )
		{
			var s = new UeStruct( "MonsterStruct" );
			s.Set( "MID", UeValue.FromString( ((char)('A' + i)).ToString() ) );
			s.Set( "MClassName", UeValue.FromString( retail[i] ) );
			classes.Items.Add( UeValue.FromStruct( s ) );
		}

		var standard = new UeArray( () => UeValue.FromString( "" ) );
		foreach ( var sq in Read( "StandardSquads" ) )
			standard.Items.Add( UeValue.FromString( sq ) );

		var collectionCls = loader.EnsureSyntheticClass( "KFMod", "KFMonstersCollection", loader.FindClass( "Core.Object" ) );
		var collection = vm.CreateObject( collectionCls, "MonsterCollection" );
		collection.SetField( "MonsterClasses", UeValue.FromArray( classes ) );
		collection.SetField( "StandardMonsterClasses", UeValue.FromArray( new UeArray( EmptyMonster ) ) );

		foreach ( string key in SquadKeys.Skip( 1 ) )
		{
			var waves = new UeArray( () =>
			{
				var wave = new UeStruct( "SpecialSquad" );
				wave.Set( "ZedClass", UeValue.FromArray( new UeArray( () => UeValue.FromString( "" ) ) ) );
				wave.Set( "NumZeds", UeValue.FromArray( new UeArray( () => UeValue.Zero ) ) );
				return UeValue.FromStruct( wave );
			} );
			foreach ( string squad in Read( key ) )
			{
				var types = new UeArray( () => UeValue.FromString( "" ) );
				var counts = new UeArray( () => UeValue.Zero );
				for ( int j = 1; j < squad.Length; j += 2 )
				{
					int index = squad[j] - 'A';
					if ( (uint)index >= retail.Length ) continue;
					types.Items.Add( UeValue.FromString( retail[index] ) );
					counts.Items.Add( UeValue.FromInt( squad[j - 1] - '0' ) );
				}
				var wave = new UeStruct( "SpecialSquad" );
				wave.Set( "ZedClass", UeValue.FromArray( types ) );
				wave.Set( "NumZeds", UeValue.FromArray( counts ) );
				waves.Items.Add( UeValue.FromStruct( wave ) );
			}
			collection.SetField( key, UeValue.FromArray( waves ) );
		}

		vm.Game.SetField( "StandardMonsterSquads", UeValue.FromArray( standard ) );
		vm.Game.SetField( "MonsterCollection", UeValue.FromObject( collection ) );
		vm.Game.SetField( "StandardMonsterClasses", UeValue.FromArray( new UeArray( EmptyMonster ) ) );

		var actors = new List<(string Id, InstallRule Rule, UeObject Actor)>();
		foreach ( var name in selected )
		{
			if ( !_installRules.TryGetValue( name, out var mod ) ) continue;
			var mutCls = loader.LoadClass( mod.Package, mod.Export );
			var mut = vm.AddMutator( mutCls, runLifecycle: false );
			if ( mut == null ) continue;
			if ( mod.HasStart ) vm.Call( mut, "PostBeginPlay", [] );
			actors.Add( (name, mod, mut) );
		}

		// Map actors pass CheckReplacement before their PostBeginPlay restores forced defaults.
		var pickupTypes = new UeArray( () => UeValue.Null );
		var pickupWeights = new UeArray( () => UeValue.Zero );
		pickupTypes.Resize( 11 );
		pickupWeights.Resize( 11 );
		var sourceTypes = Read( "PickupClasses" );
		var sourceWeights = Read( "PickupWeights" );
		for ( int i = 0; i < Math.Min( 11, sourceTypes.Length ); i++ )
		{
			if ( !string.IsNullOrEmpty( sourceTypes[i] ) )
			{
				var pCls = loader.FindClass( sourceTypes[i] )
					?? loader.EnsureSyntheticClass( sourceTypes[i].Split( '.', 2 )[0], sourceTypes[i].Split( '.', 2 )[^1], null );
				pickupTypes.Set( i, UeValue.FromClass( pCls ) );
			}
			pickupWeights.Set( i, UeValue.FromInt( i < sourceWeights.Length && int.TryParse( sourceWeights[i], out int w ) ? w : 0 ) );
		}
		var markerCls = loader.FindClass( "KFMod.KFRandomItemSpawn" );
		var marker = vm.CreateObject( markerCls, "KFRandomItemSpawn0" );
		marker.SetField( "PickupClasses", UeValue.FromArray( pickupTypes ) );
		marker.SetField( "PickupWeight", UeValue.FromArray( pickupWeights ) );

		bool keep = true;
		byte superRelevant = 0;
		foreach ( var actor in actors )
		{
			if ( !actor.Rule.HasReplacement || actor.Actor.Destroyed ) continue;
			var res = vm.Call( actor.Actor, "CheckReplacement", [
				new UeSlot( UeValue.FromObject( marker ) ),
				new UeSlot( UeValue.FromByte( superRelevant ), v => superRelevant = v.AsByte() )
			] );
			if ( !res.IsNone && !res.AsBool() ) { keep = false; break; }
		}

		var elapsedInput = Read( "ElapsedSeconds" );
		double nextTimer = double.PositiveInfinity;
		if ( elapsedInput.Length > 0 )
		{
			nextTimer = vm.ReplayTimers( double.Parse( elapsedInput[0], CultureInfo.InvariantCulture ) );
		}
		else
		{
			// The menu and pickup previews run each installer's initial timer once.
			foreach ( var actor in actors.Where( a => !a.Actor.Destroyed && a.Rule.HasTimer && a.Actor.TimerRate > 0f )
				.OrderBy( a => a.Actor.TimerRate ) )
			{
				if ( actor.Actor.Destroyed || actor.Actor.TimerRate <= 0f ) continue;
				actor.Actor.TimerRate = 0f;
				actor.Actor.TimerRemaining = 0f;
				vm.Call( actor.Actor, "Timer", [] );
			}
		}

		// Retail survival resolves squad letters from the monster collection.
		var byId = new Dictionary<string, string>( StringComparer.OrdinalIgnoreCase );
		if ( collection.GetField( "MonsterClasses" ).AsArray is { } mc )
		{
			foreach ( var entry in mc.Items )
			{
				if ( entry.AsStruct is { } row )
				{
					string id = row.Get( "MID" ).AsString();
					string clsName = row.Get( "MClassName" ).AsString();
					if ( !string.IsNullOrEmpty( id ) && !string.IsNullOrEmpty( clsName ) )
						byId.TryAdd( id, clsName );
				}
			}
		}

		var shopSet = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		if ( vm.Game.GetField( "KFLRules" ).AsObject is { Destroyed: false } activeRules )
		{
			if ( spawnedShopItems.TryGetValue( activeRules, out var indexed ) )
				shopSet.UnionWith( indexed );
			else if ( activeRules.Class != null && _levelRuleItems.TryGetValue( activeRules.Class.QualifiedName, out var byClass ) )
				shopSet.UnionWith( byClass );

			foreach ( var (fieldName, fieldVal) in activeRules.Fields )
			{
				if ( !fieldName.EndsWith( "ItemForSale", StringComparison.OrdinalIgnoreCase )
					|| fieldName.Equals( "FaveItemForSale", StringComparison.OrdinalIgnoreCase ) ) continue;
				if ( fieldVal.AsArray is not { } arr ) continue;
				foreach ( var item in arr.Items )
				{
					string clsName = item.AsClass?.QualifiedName ?? item.AsString();
					if ( !string.IsNullOrEmpty( clsName ) && !clsName.Equals( "None", StringComparison.OrdinalIgnoreCase ) )
						shopSet.Add( clsName );
				}
			}
		}
		string[] shopItems = shopSet.ToArray();

		var result = new Dictionary<string, string[]>
		{
			["NextTimer"] = double.IsFinite( nextTimer ) ? [nextTimer.ToString( "R", CultureInfo.InvariantCulture )] : [],
			["RemovedMutators"] = actors.Where( a => a.Actor.Destroyed ).Select( a => a.Id ).ToArray(),
			["ShopItems"] = shopItems,
			["PickupClasses"] = keep ? pickupTypes.Items.Select( p => p.IsNone ? "" : (p.AsClass?.QualifiedName ?? p.AsString()) ).ToArray() : [],
			["PickupWeights"] = pickupWeights.Items.Select( p => p.AsInt().ToString( CultureInfo.InvariantCulture ) ).ToArray()
		};

		const int MaxSquadMembers = 800;
		int remainingSquadCharacters = 4 * 1024 * 1024;
		void AddMembers( List<string> members, string className, int count )
		{
			if ( count <= 0 || string.IsNullOrEmpty( className ) || className.Contains( ',' ) ) return;
			int width = className.Length + 1;
			count = Math.Min( count, Math.Min( MaxSquadMembers - members.Count, remainingSquadCharacters / width ) );
			members.AddRange( Enumerable.Repeat( className, count ) );
			remainingSquadCharacters -= width * count;
		}

		result["StandardSquads"] = (vm.Game.GetField( "StandardMonsterSquads" ).AsArray?.Items ?? []).Select( entry =>
		{
			string text = entry.AsString();
			var members = new List<string>();
			for ( int i = 1; i < text.Length && members.Count < MaxSquadMembers && remainingSquadCharacters > 0; i += 2 )
				if ( byId.TryGetValue( text[i].ToString(), out var cls ) && text[i - 1] is >= '1' and <= '9' )
					AddMembers( members, cls, text[i - 1] - '0' );
			return string.Join( ",", members );
		} ).ToArray();

		foreach ( string key in SquadKeys.Skip( 1 ) )
		{
			var waves = collection.GetField( key ).AsArray?.Items ?? [];
			result[key] = waves.Select( waveVal =>
			{
				var wave = waveVal.AsStruct;
				if ( wave == null ) return "";
				var types = wave.Get( "ZedClass" ).AsArray?.Items ?? [];
				var counts = wave.Get( "NumZeds" ).AsArray?.Items ?? [];
				var members = new List<string>();
				for ( int i = 0; i < Math.Min( types.Count, counts.Count ) && members.Count < MaxSquadMembers && remainingSquadCharacters > 0; i++ )
					AddMembers( members, types[i].AsString(), counts[i].AsInt() );
				return string.Join( ",", members );
			} ).ToArray();
		}

		return result;
	}
}

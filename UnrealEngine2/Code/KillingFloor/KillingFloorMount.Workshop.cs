using System.Globalization;
using UnrealEngine2.Unreal;
using ScriptFunction = System.Func<System.Collections.Generic.Dictionary<string,float>,System.Func<string,string,float>,float>;

namespace UnrealEngine2;

public sealed partial class KillingFloorMount
{
	// Retail v1065 script packages shipped with KF1. Workshop and manual installations both
	// put loose packages in System; their filenames do not identify their Steam publisher.
	static readonly HashSet<string> RetailScripts = new( StringComparer.OrdinalIgnoreCase )
	{
		"Core", "Editor", "Engine", "Fire", "FrightScript", "GamePlay", "GoodKarma", "GUI2K4",
		"IpDrv", "KFChar", "KFGui", "KFMod", "KFMutators", "KFStoryGame", "KFStoryUI", "Old2k4",
		"ROEffects", "ROEngine", "ROInterface", "SideshowScript", "UnrealEd", "UnrealGame",
		"UTV2004c", "UTV2004s", "UWeb", "XAdmin", "XGame", "XInterface", "XVoting", "XWebAdmin"
	};

	// The game and the mount are independently compiled. Keep the boundary plain BCL data.
	public IReadOnlyList<Dictionary<string, string>> WorkshopClasses { get; private set; } = [];

	public IReadOnlyDictionary<string, Dictionary<string, ScriptFunction>> WorkshopFunctions { get; private set; }
		= new Dictionary<string, Dictionary<string, ScriptFunction>>();
	readonly Dictionary<UnrealPackage, ILookup<int, UnrealExport>> _scriptMembers = new();

	protected override void OnPackagesIndexed()
	{
		var rows = new List<Dictionary<string, string>>();
		var functions = new Dictionary<string, Dictionary<string, ScriptFunction>>( StringComparer.OrdinalIgnoreCase );
		var defaults = new Dictionary<UnrealExport, (List<UnrealProperty> Props, uint Flags)>();
		foreach ( var path in ScriptPackagePaths.OrderBy( p => p, StringComparer.OrdinalIgnoreCase ) )
		{
			var name = Path.GetFileNameWithoutExtension( path );
			if ( RetailScripts.Contains( name ) ) continue;
			try
			{
				var pkg = LoadPackageByPath( path, name );
				foreach ( var cls in pkg.Exports )
				{
					if ( cls.ClassIndex != 0 || cls.SuperIndex == 0 ) continue;
					try
					{
						if ( ReadWorkshopClass( pkg, cls, defaults, functions ) is { } row ) rows.Add( row );
					}
					catch ( Exception e ) { Log.Warning( $"Skipping {name}.{cls.ObjectName}: {e.Message}" ); }
				}
			}
			catch ( Exception e ) { Log.Warning( $"Skipping Workshop package {path}: {e.Message}" ); }
		}
		WorkshopFunctions = functions;
		_scriptMembers.Clear();
		WorkshopClasses = rows;
	}

	protected override void Shutdown()
	{
		WorkshopClasses = [];
		WorkshopFunctions = new Dictionary<string, Dictionary<string, ScriptFunction>>();
		_scriptMembers.Clear();
		base.Shutdown();
	}

	IEnumerable<(UnrealPackage Package, UnrealExport Class)> Lineage( UnrealPackage pkg, UnrealExport cls, bool includeEngine = false )
	{
		var seen = new HashSet<UnrealExport>();
		while ( cls != null && seen.Count < 64 && seen.Add( cls ) )
		{
			yield return (pkg, cls);
			var parent = pkg.ResolveRef( cls.SuperIndex );
			if ( parent.IsNull || parent.PackageName.Equals( "Core", StringComparison.OrdinalIgnoreCase )
				|| !includeEngine && parent.PackageName.Equals( "Engine", StringComparison.OrdinalIgnoreCase )
				|| !TryResolveObject( pkg, parent, ".u", out pkg, out cls, "Class" ) ) yield break;
		}
	}

	Dictionary<string, string> ReadWorkshopClass( UnrealPackage pkg, UnrealExport cls,
		Dictionary<UnrealExport, (List<UnrealProperty> Props, uint Flags)> cache, Dictionary<string, Dictionary<string, ScriptFunction>> functions )
	{
		var chain = Lineage( pkg, cls ).ToArray();
		var bases = chain.Where( c => RetailScripts.Contains( c.Package.PackageName ) )
			.Select( c => $"{c.Package.PackageName}.{c.Class.ObjectName}".ToLowerInvariant() ).ToArray();
		bool weapon = bases.Contains( "kfmod.kfweapon" );
		if ( !weapon && !bases.Contains( "kfmod.kfmonster" ) ) return null;

		// The game supplies implemented retail defaults. Carry overrides across all mod parents,
		// resolving object indices in the package that declared the property.
		List<UnrealProperty> Defaults( IEnumerable<(UnrealPackage Package, UnrealExport Class)> classes, bool includeRetail = false )
		{
			var props = new List<UnrealProperty>();
			foreach ( var c in classes.TakeWhile( c => includeRetail || !RetailScripts.Contains( c.Package.PackageName ) ) )
			{
				if ( !cache.TryGetValue( c.Class, out var list ) )
					cache[c.Class] = list = (UnrealActorClass.ReadDefaults( c.Package, c.Class, out var flags ), flags);
				props.AddRange( list.Props );
			}
			return props;
		}

		// A direct KFMonster subclass can rely on the retail Claw animation set without declaring it again.
		var props = Defaults( chain, includeRetail: bases.FirstOrDefault() == "kfmod.kfmonster" );
		if ( (cache[cls].Flags & 1u) != 0 ) return null; // UE2 CLASS_Abstract
		var row = new Dictionary<string, string>
		{
			["Class"] = $"{pkg.PackageName}.{cls.ObjectName}", ["Type"] = weapon ? "Weapon" : "Zed",
			["Bases"] = string.Join( ",", bases ),
			["Name"] = props.GetString( weapon ? "ItemName" : "MenuName" ) ?? cls.ObjectName
		};
		void Number( List<UnrealProperty> source, string key )
		{
			var p = source.Find( key );
			if ( p?.Type == UnrealPropertyType.Float ) row[key] = p.FloatValue.ToString( CultureInfo.InvariantCulture );
			else if ( p?.Type is UnrealPropertyType.Int or UnrealPropertyType.Byte ) row[key] = p.IntValue.ToString( CultureInfo.InvariantCulture );
		}
		var compiled = new Dictionary<string, ScriptFunction>( StringComparer.OrdinalIgnoreCase );
		var unbound = new SortedSet<string>( StringComparer.OrdinalIgnoreCase );

		BindWorkshopFunctions( chain, Defaults( chain, true ), weapon, false, compiled, unbound, row );

		(UnrealPackage Package, UnrealExport Class)[] RelatedClasses( List<UnrealProperty> source, string key )
		{
			var p = source.Find( key );
			if ( p == null ) return [];
			var reference = p.SourcePackage.ResolveRef( p.IntValue );
			return TryResolveObject( p.SourcePackage, reference, ".u", out var owner, out var export, "Class" )
				? Lineage( owner, export, includeEngine: key == "ControllerClass" ).ToArray() : [];
		}
		// MeshRef is a late-loaded Package.Object string; Mesh is a serialized object index.
		var mesh = props.FirstOrDefault( p => p.ArrayIndex == 0 && (p.Name.Equals( "MeshRef", StringComparison.OrdinalIgnoreCase )
			|| p.Name.Equals( "Mesh", StringComparison.OrdinalIgnoreCase )) );
		if ( mesh != null )
		{
			var reference = mesh.SourcePackage.ResolveRef( mesh.IntValue );
			if ( mesh.Name.Equals( "MeshRef", StringComparison.OrdinalIgnoreCase ) && mesh.StringValue is { } path )
			{
				int dot = path.IndexOf( '.' );
				if ( dot > 0 ) reference = new( path[..dot], path[(dot + 1)..], path[(path.LastIndexOf( '.' ) + 1)..], "SkeletalMesh", false, null );
			}
			if ( TryGetSkeletalMeshMountPath( reference, out var model ) ) row["Model"] = model;
			else if ( !reference.IsNull || !string.IsNullOrWhiteSpace( mesh.StringValue ) ) row["MissingModel"] = mesh.StringValue ?? reference.ObjectPath;
		}
		if ( weapon )
		{
			Number( props, "MagCapacity" );
			Number( props, "Weight" );
			var fireClasses = RelatedClasses( props, "FireModeClass" );
			if ( props.Find( "FireModeClass", 1 ) is { } alt )
			{
				var reference = alt.SourcePackage.ResolveRef( alt.IntValue );
				if ( !reference.IsNull && !RetailScripts.Contains( reference.PackageName ) )
					unbound.Add( "secondary fire " + reference.PackageName + "." + reference.ObjectName );
			}
			var fire = Defaults( fireClasses, true );
			if ( fireClasses.Any( c => c.Package.PackageName.Equals( "KFMod", StringComparison.OrdinalIgnoreCase ) && c.Class.ObjectName.Equals( "KFFire", StringComparison.OrdinalIgnoreCase ) ) )
			{
				row["FireFamily"] = "Hitscan";
				BindWorkshopFunctions( fireClasses, fire, weapon, true, compiled, unbound, row );
			}
			else if ( fireClasses.Length > 0 && !RetailScripts.Contains( fireClasses[0].Package.PackageName ) )
				unbound.Add( "primary fire " + fireClasses[0].Class.ObjectName );
			if ( Defaults( chain, true ).Find( "EffectOffset" ) is { } effect )
			{
				row["EffectX"] = effect.Vec3Value.X.ToString( CultureInfo.InvariantCulture );
				row["EffectY"] = effect.Vec3Value.Y.ToString( CultureInfo.InvariantCulture );
				row["EffectZ"] = effect.Vec3Value.Z.ToString( CultureInfo.InvariantCulture );
			}
			if ( props.Find( "PlayerViewOffset" ) is { } offset )
			{
				row["ViewX"] = offset.Vec3Value.X.ToString( CultureInfo.InvariantCulture );
				row["ViewY"] = offset.Vec3Value.Y.ToString( CultureInfo.InvariantCulture );
				row["ViewZ"] = offset.Vec3Value.Z.ToString( CultureInfo.InvariantCulture );
			}
			foreach ( var key in new[] { "DamageMin", "DamageMax", "FireRate", "Spread", "TraceRange", "Momentum" } ) Number( fire, key );
			foreach ( var key in new[] { "ReloadRate", "PlayerIronSightFOV", "StandardDisplayFOV", "ZoomedDisplayFOV" } ) Number( props, key );
			var ammo = Defaults( RelatedClasses( fire, "AmmoClass" ), true );
			Number( ammo, "MaxAmmo" ); Number( ammo, "InitialAmount" );
			var damage = Defaults( RelatedClasses( fire, "DamageType" ), true );
			Number( damage, "HeadShotDamageMult" );
			if ( fire.Find( "bWaitForRelease" ) is { } wait ) row["WaitForRelease"] = wait.BoolValue.ToString();
			if ( (fire.Find( "StereoFireSound" ) ?? fire.Find( "FireSound" )) is { } snd && TryGetSoundMountPath( snd.SourcePackage.ResolveRef( snd.IntValue ), false, out var sound ) )
				row["FireSound"] = sound;
			if ( props.Find( "TraderInfoTexture" ) is { } tex && TryGetTextureMountPath( tex.SourcePackage.ResolveRef( tex.IntValue ), out var icon ) )
				row["TraderImage"] = icon;
			var pickup = Defaults( RelatedClasses( props, "PickupClass" ), true );
			Number( pickup, "CorrespondingPerkIndex" );
			Number( pickup, "Cost" );
			Number( pickup, "AmmoCost" );
			if ( pickup.GetString( "Description" ) is { Length: > 0 } desc ) row["Description"] = desc;
			if ( pickup.Find( "StaticMesh" ) is { } sm && TryGetStaticMeshMountPath( sm.SourcePackage.ResolveRef( sm.IntValue ), out var pickupModel ) )
				row["PickupModel"] = pickupModel;
		}
		else
		{
			if ( Defaults( chain, true ).GetString( "IdleRestAnim" ) is { Length: > 0 } idle ) row["IdleRestAnim"] = idle;
			if ( Defaults( chain, true ).GetString( "AIScriptTag" ) is { Length: > 0 } aiTag ) row["AIScriptTag"] = aiTag;
			var controllerProperty = props.Find( "ControllerClass" );
			if ( controllerProperty != null )
			{
				var reference = controllerProperty.SourcePackage.ResolveRef( controllerProperty.IntValue );
				if ( !reference.IsNull && !RetailScripts.Contains( reference.PackageName ) )
				{
					var lineage = RelatedClasses( props, "ControllerClass" );
					if ( !lineage.Any( c => c.Package.PackageName.Equals( "Engine", StringComparison.OrdinalIgnoreCase ) &&
						c.Class.ObjectName.Equals( "Controller", StringComparison.OrdinalIgnoreCase ) ) )
						unbound.Add( "controller " + reference.ObjectPath );
					else
					{
						var hooks = new Dictionary<string, ScriptFunction>( StringComparer.OrdinalIgnoreCase );
						var missing = new SortedSet<string>( StringComparer.OrdinalIgnoreCase );
						var metadata = new Dictionary<string, string>();
						BindWorkshopFunctions( lineage, Defaults( lineage, true ), false, false, hooks, missing, metadata, controller: true );
						if ( hooks.TryGetValue( "$StateTick", out var tick ) ) compiled["$ControllerTick"] = tick;
						if ( hooks.TryGetValue( "$SequenceTick", out var mapTick ) ) compiled["$MapControllerTick"] = mapTick;
						foreach ( var item in missing ) unbound.Add( "controller " + item );
						if ( metadata.TryGetValue( "ScriptStates", out var names ) )
						{
							var states = names.Split( ", " ).Select( n => n.Contains( '.' ) ? n : reference.ObjectName + "." + n );
							row["ScriptStates"] = string.Join( ", ", new[] { row.GetValueOrDefault( "ScriptStates" ) }
								.Concat( states ).Where( n => !string.IsNullOrEmpty( n ) ) );
						}
					}
				}
			}
			foreach ( var key in new[] { "Health", "HeadHealth", "MeleeDamage", "ScoringValue", "GroundSpeed", "MeleeRange", "DrawScale" } ) Number( props, key );
		}
		if ( compiled.Count > 0 ) functions[row["Class"]] = compiled;
		row["ScriptHooks"] = string.Join( ", ", compiled.Keys.Where( k => !k.StartsWith( "$" ) ).OrderBy( s => s, StringComparer.Ordinal ) );
		row["OtherScript"] = string.Join( ", ", unbound );
		if ( !weapon )
		{
			if ( (props.GetString( "WalkAnim" ) ?? props.GetString( "MovementAnims" )) is { Length: > 0 } walk ) row["WalkAnim"] = walk;
			row["MeleeAnims"] = string.Join( ",", props.Where( p => p.Name.Equals( "MeleeAnims", StringComparison.OrdinalIgnoreCase ) )
				.GroupBy( p => p.ArrayIndex ).OrderBy( g => g.Key ).Select( g => g.First().StringValue ).Where( s => !string.IsNullOrEmpty( s ) ) );
		}
		return row;
	}

	void BindWorkshopFunctions( (UnrealPackage Package, UnrealExport Class)[] classes, List<UnrealProperty> values,
		bool weapon, bool fireMode, Dictionary<string, ScriptFunction> compiled, SortedSet<string> unbound, Dictionary<string,string> row, bool controller = false )
	{
		var states = new Dictionary<string, (UnrealPackage Package, UnrealExport State)>( StringComparer.OrdinalIgnoreCase );
		var fields = new Dictionary<string,float>( StringComparer.Ordinal );
		var methods = new Dictionary<string, (UnrealPackage Package, UnrealExport Function)>( StringComparer.OrdinalIgnoreCase );
		var qualified = new Dictionary<string, (UnrealPackage Package, UnrealExport Function)>( StringComparer.OrdinalIgnoreCase );
		var retailStates = new Dictionary<string, (UnrealPackage Package, UnrealExport State)>( StringComparer.OrdinalIgnoreCase );
		foreach ( var c in classes.TakeWhile( c => controller || !RetailScripts.Contains( c.Package.PackageName ) ) )
		{
			if ( !_scriptMembers.TryGetValue( c.Package, out var members ) )
				_scriptMembers[c.Package] = members = c.Package.Exports.ToLookup( e => e.PackageIndex );
			foreach ( var member in members[c.Class.Index + 1] )
			{
				if ( controller && c.Package.PackageName.Equals( "Gameplay", StringComparison.OrdinalIgnoreCase ) &&
					c.Class.ObjectName.Equals( "ScriptedController", StringComparison.OrdinalIgnoreCase ) &&
					member.ObjectName.ToLowerInvariant() is ("currentaction" or "currentanimation" or "sequencescript" or "pendingcontroller") )
				{
					// Map action objects are not instantiated on a standalone Zed. A serialized
					// non-null default must remain unsupported rather than being evaluated as None.
					if ( values.Find( member.ObjectName )?.IntValue is null or 0 )
						fields["$absent." + member.ObjectName.ToLowerInvariant()] = 0;
				}
				if ( member.ClassName == "Function" )
				{
					methods.TryAdd( member.ObjectName, (c.Package, member) );
					qualified[c.Package.PackageName + "." + member.FullName] = (c.Package, member);
				}
				else if ( member.ClassName == "State" )
					(RetailScripts.Contains( c.Package.PackageName ) ? retailStates : states).TryAdd( member.ObjectName, (c.Package, member) );
				else if ( controller && member.ClassName == "StructProperty" )
				{
					var reader = c.Package.CreateExportReader( member );
					c.Package.ReadObjectHeader( reader, member );
					reader.ReadCompactIndex(); reader.ReadCompactIndex(); reader.Skip( 8 ); reader.ReadCompactIndex();
					if ( c.Package.ResolveRef( reader.ReadCompactIndex() ).ObjectName == "Vector" )
					{
						string key = member.ObjectName.ToLowerInvariant();
						var vector = values.GetVec3( member.ObjectName );
						fields[key + ".x"] = vector.X; fields[key + ".y"] = vector.Y; fields[key + ".z"] = vector.Z;
					}
				}
				else if ( member.ClassName is "FloatProperty" or "BoolProperty" or "ByteProperty" or "IntProperty" )
				{
					var value = values.Find( member.ObjectName );
					fields[member.ObjectName.ToLowerInvariant()] = value?.Type switch
					{
						UnrealPropertyType.Float => value.FloatValue, UnrealPropertyType.Bool => value.BoolValue ? 1 : 0,
						_ => value?.IntValue ?? 0
					};
				}
			}
		}
		foreach ( var property in values.Where( p => p.Type == UnrealPropertyType.Name && p.ArrayIndex == 0 )
			.GroupBy( p => p.Name, StringComparer.OrdinalIgnoreCase ).Select( g => g.First() ) )
			if ( property.StringValue is { } name ) fields["$name." + property.Name.ToLowerInvariant() + "=" + name.ToLowerInvariant()] = 0;
		var transitions = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		var candidateTargets = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		void ReferenceState( string name ) => candidateTargets.Add( name );
		var helpers = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		// A fresh linker per entry counts inlined helper calls and rejects recursion before gameplay.
		Func<string, UnrealObjectRef?, int, ScriptFunction> Linker(
			Dictionary<string, (UnrealPackage Package, UnrealExport Function)> virtuals, HashSet<string> used )
		{
			int calls = 0;
			var stack = new HashSet<UnrealExport>();
			ScriptFunction Resolve( string called, UnrealObjectRef? direct, int arity )
			{
				var table = direct.HasValue ? qualified : virtuals;
				bool global = called.StartsWith( "global.", StringComparison.Ordinal );
				if ( global ) table = methods;
				string key = direct is { } r ? r.PackageName + "." + r.ObjectPath : global ? called[7..] : called;
				if ( !table.TryGetValue( key, out var target ) ) return null;
				if ( controller && target.Package.PackageName.Equals( "Gameplay", StringComparison.OrdinalIgnoreCase ) &&
					target.Function.FullName.Equals( "ScriptedController.CheckIfNearPlayer", StringComparison.OrdinalIgnoreCase ) )
					return (values, call) => call( "checkifnearplayer", "" );
				if ( controller && target.Package.PackageName.Equals( "Gameplay", StringComparison.OrdinalIgnoreCase ) &&
					target.Function.FullName.Equals( "ScriptedController.Scripting.UnPossess", StringComparison.OrdinalIgnoreCase ) )
					return (values, call) => call( "releasecontroller", "" );
				if ( !stack.Add( target.Function ) || stack.Count > 8 || ++calls > 24 )
					throw new InvalidDataException( "recursive or oversized helper chain" );
				int count = 0;
				foreach ( var p in _scriptMembers[target.Package][target.Function.Index + 1] )
				{
					if ( !p.ClassName.EndsWith( "Property", StringComparison.Ordinal ) ) continue;
					var reader = target.Package.CreateExportReader( p );
					target.Package.ReadObjectHeader( reader, p );
					reader.ReadCompactIndex(); reader.ReadCompactIndex(); reader.Skip( 4 );
					uint flags = reader.ReadUInt32();
					if ( (flags & 0x80) == 0 || (flags & 0x400) != 0 ) continue;
					if ( (flags & 0x100) != 0 ) throw new InvalidDataException( "out parameter on " + called );
					count++;
				}
				if ( count != arity ) throw new InvalidDataException( "parameter count on " + called );
				if ( !RetailScripts.Contains( target.Package.PackageName ) ) used.Add( (fireMode ? "Fire." : "") + target.Function.ObjectName );
				var fn = UnrealGameplayFunction.Decode( target.Package, target.Function, weapon, fields, Resolve, controller, ReferenceState );
				stack.Remove( target.Function );
				return fn;
			}
			return Resolve;
		}
		foreach ( var (name, method) in methods )
		{
			if ( RetailScripts.Contains( method.Package.PackageName ) ) continue;
			string key = (fireMode ? "Fire." : "") + name;
			string lower = name.ToLowerInvariant();
			bool bound = controller && lower is ("possess" or "timer" or "tick" or "beginstate" or "endstate") || !fireMode && states.Count > 0 && lower == "tick" || (fireMode
				? lower is "allowfire" or "getfirespeed" or "dotrace" : weapon
				? lower is "startfire" or "weapontick" or "canzoomnow" or "allowreload"
				: !controller && lower is ("rangedattack" or "canattack" or "canspeedadjust" or "hitcaninterruptaction"));
			if ( !bound ) { unbound.Add( key ); continue; }
			try
			{
				var used = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
				candidateTargets.Clear();
				compiled[key] = fireMode && lower == "dotrace" ? UnrealTraceProgram.Decode( method.Package, method.Function, fields )
					: UnrealGameplayFunction.Decode( method.Package, method.Function, weapon, fields, Linker( methods, used ), controller, ReferenceState );
				transitions.UnionWith( candidateTargets );
				helpers.UnionWith( used );
			}
			catch ( Exception e ) when ( e is InvalidDataException or EndOfStreamException )
			{ unbound.Add( key + " (" + e.Message + ")" ); }
		}

		var machine = new UnrealGameplayStates();
		var loaded = new List<string>();
		var decoded = new Dictionary<UnrealExport, UnrealGameplayStates.State>();
		UnrealGameplayStates.State ReadState( UnrealPackage pkg, UnrealExport state, int depth )
		{
			if ( decoded.TryGetValue( state, out var cached ) ) return cached;
			if ( depth > 16 ) throw new InvalidDataException( "state inheritance depth" );
			UnrealGameplayStates.State parent = null;
			if ( state.SuperIndex != 0 )
			{
				var reference = pkg.ResolveRef( state.SuperIndex );
				if ( RetailScripts.Contains( reference.PackageName ) ||
					!TryResolveObject( pkg, reference, ".u", out var owner, out var baseState, "State" ) )
					throw new InvalidDataException( "unbound parent state " + reference.ObjectPath );
				parent = ReadState( owner, baseState, depth + 1 );
			}
			var events = parent == null ? new Dictionary<string, ScriptFunction>( StringComparer.OrdinalIgnoreCase )
				: new Dictionary<string, ScriptFunction>( parent.Events, StringComparer.OrdinalIgnoreCase );
			if ( !_scriptMembers.TryGetValue( pkg, out var members ) )
				_scriptMembers[pkg] = members = pkg.Exports.ToLookup( e => e.PackageIndex );
			var stateMethods = new Dictionary<string, (UnrealPackage Package, UnrealExport Function)>( methods, StringComparer.OrdinalIgnoreCase );
			var own = members[state.Index + 1].Where( e => e.ClassName == "Function" ).ToArray();
			foreach ( var fn in own )
			{
				stateMethods[fn.ObjectName] = (pkg, fn);
				qualified[pkg.PackageName + "." + fn.FullName] = (pkg, fn);
			}
			var used = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
			var body = UnrealGameplayFunction.DecodeState( pkg, state, weapon, fields, Linker( stateMethods, used ), controller );
			foreach ( var fn in own )
			{
				var lower = fn.ObjectName.ToLowerInvariant();
				if ( lower is not ("beginstate" or "endstate" or "tick") && !(weapon
					? lower is "startfire" or "allowreload" or "canzoomnow" or "weapontick"
					: !controller && lower is ("rangedattack" or "canattack" or "canspeedadjust" or "hitcaninterruptaction")) )
					{
					if ( fn.SuperIndex != 0 ) throw new InvalidDataException( "event " + fn.ObjectName );
					continue;
				}
				events[fn.ObjectName] = UnrealGameplayFunction.Decode( pkg, fn, weapon, fields, Linker( stateMethods, used ), controller );
			}
			helpers.UnionWith( used );
			return decoded[state] = new( state.ObjectName, body, events, parent );
		}
		// A retail state's virtual calls still dispatch on the active Workshop state. Specialize
		// its body for each concrete state, keeping Super calls tied to their declaring exports.
		UnrealGameplayStates.State ReadController( UnrealPackage pkg, UnrealExport leaf )
		{
			var lineage = new List<(UnrealPackage Package, UnrealExport State)>();
			var virtuals = new Dictionary<string, (UnrealPackage Package, UnrealExport Function)>( methods, StringComparer.OrdinalIgnoreCase );
			var overrides = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
			var visible = new Dictionary<string,(UnrealPackage Package, UnrealExport Function)>( StringComparer.OrdinalIgnoreCase );
			for ( var state = leaf; ; )
			{
				if ( lineage.Count >= 16 || lineage.Any( n => n.State == state ) ) throw new InvalidDataException( "state inheritance cycle or depth" );
				lineage.Add( (pkg, state) );
				if ( !_scriptMembers.TryGetValue( pkg, out var members ) )
					_scriptMembers[pkg] = members = pkg.Exports.ToLookup( e => e.PackageIndex );
				foreach ( var fn in members[state.Index + 1].Where( e => e.ClassName == "Function" ) )
				{
					qualified[pkg.PackageName + "." + fn.FullName] = (pkg, fn);
					if ( !overrides.Add( fn.ObjectName ) ) continue;
					virtuals[fn.ObjectName] = (pkg, fn);
					visible[fn.ObjectName] = (pkg, fn);
				}
				if ( state.SuperIndex == 0 ) break;
				var reference = pkg.ResolveRef( state.SuperIndex );
				if ( !TryResolveObject( pkg, reference, ".u", out var owner, out var parent, "State" ) ||
					!parent.FullName.Equals( reference.ObjectPath, StringComparison.OrdinalIgnoreCase ) )
					throw new InvalidDataException( "unbound parent state " + reference.ObjectPath );
				pkg = owner; state = parent;
			}
			var used = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
			var events = new Dictionary<string, ScriptFunction>( StringComparer.OrdinalIgnoreCase );
			var labels = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
			var bodies = new List<UnrealGameplayFunction>();
			foreach ( var part in lineage )
			{
				var body = UnrealGameplayFunction.DecodeState( part.Package, part.State, false, fields, Linker( virtuals, used ), true, ReferenceState, labels );
				bodies.Add( body );
				labels.UnionWith( body.Labels.Keys );
			}
			// UCC writes ignores only on the declaring UState. A closer event implementation
			// takes precedence over an ancestor's ignores declaration.
			foreach ( string probe in new[] { "Tick", "Timer" } )
			{
				visible.TryGetValue( probe, out var implementation );
				for ( int i = 0; i < lineage.Count; ++i )
				{
					if ( bodies[i].Ignores( probe ) ) { bodies[0].IgnoreInheritedProbe( probe ); break; }
					if ( implementation.Package == lineage[i].Package &&
						implementation.Function.PackageIndex == lineage[i].State.Index + 1 ) break;
				}
			}
			UnrealGameplayStates.State node = null;
			for ( int i = lineage.Count - 1; i >= 0; i-- )
				node = new( lineage[i].State.ObjectName, bodies[i], events, node );
			foreach ( var (name, method) in visible )
			{
				if ( name.ToLowerInvariant() is not ("tick" or "beginstate" or "endstate" or "timer") )
				{
					// Engine entry points outside this host's event surface stay visible in Mods.
					if ( !RetailScripts.Contains( method.Package.PackageName ) && method.Function.SuperIndex != 0 &&
						name.ToLowerInvariant() is ("trigger" or "animend" or "bump" or "hitwall" or "seeplayer") )
						unbound.Add( leaf.ObjectName + "." + name );
					continue;
				}
				if ( node.Code.Ignores( name ) ) continue;
				events[name] = UnrealGameplayFunction.Decode( method.Package, method.Function, false, fields, Linker( virtuals, used ), true, ReferenceState );
			}
			helpers.UnionWith( used );
			return node;
		}
		string initial = values.GetString( "InitialState" );
		var selected = new Queue<string>( states.Keys );
		var queued = new HashSet<string>( states.Keys, StringComparer.OrdinalIgnoreCase );
		void IncludeRetail( string name )
		{
			if ( !string.IsNullOrEmpty( name ) && retailStates.ContainsKey( name ) && queued.Add( name ) ) selected.Enqueue( name );
		}
		if ( controller )
		{
			if ( string.IsNullOrEmpty( initial ) || initial.Equals( "None", StringComparison.OrdinalIgnoreCase ) ||
				initial.Equals( "Auto", StringComparison.OrdinalIgnoreCase ) )
			{
				// UState's final flags word carries STATE_Auto. Prefer the nearest class declaration.
				foreach ( var item in states.Values.Concat( retailStates.Values ) )
				{
					var reader = item.Package.CreateExportReader( item.State );
					if ( reader.Remaining < 22 ) continue;
					reader.Position += reader.Remaining - 4;
					if ( (reader.ReadUInt32() & 2) == 0 ) continue;
					initial = item.State.ObjectName;
					break;
				}
			}
			IncludeRetail( initial );
			if ( classes.Any( c => c.Class.FullName == "ScriptedController" && c.Package.PackageName.Equals( "Gameplay", StringComparison.OrdinalIgnoreCase ) ) ) IncludeRetail( "Scripting" );
			foreach ( var target in transitions ) IncludeRetail( target );
		}
		while ( selected.TryDequeue( out var name ) )
		{
			try
			{
				if ( fireMode ) throw new InvalidDataException( "fire-mode state" );
				var state = states.TryGetValue( name, out var local ) ? local : retailStates[name];
				candidateTargets.Clear();
				var concrete = controller ? ReadController( state.Package, state.State ) : ReadState( state.Package, state.State, 0 );
				machine.Add( concrete );
				if ( controller )
				{
					for ( var n = concrete.Parent; n != null; n = n.Parent ) IncludeRetail( n.Name );
					foreach ( var target in candidateTargets ) IncludeRetail( target );
				}
				loaded.Add( controller && RetailScripts.Contains( state.Package.PackageName )
					? state.Package.PackageName + "." + state.State.FullName : state.State.ObjectName );
			}
			catch ( Exception e ) when ( e is InvalidDataException or EndOfStreamException )
			{ unbound.Add( "state " + name + " (" + e.Message + ")" ); }
		}
		unbound.ExceptWith( helpers );
		if ( !fireMode && loaded.Count == 0 && compiled.Remove( "Tick" ) ) unbound.Add( "Tick (no active state dispatcher)" );
		if ( loaded.Count > 0 )
		{
			machine.Bind( compiled, initial, controller );
			row["ScriptStates"] = string.Join( ", ", loaded );
		}
	}
}

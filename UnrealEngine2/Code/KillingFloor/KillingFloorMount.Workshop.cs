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
	public int WorkshopProtocolVersion => 3;
	public IReadOnlyList<Dictionary<string, string>> WorkshopClasses
	{
		get
		{
			EnsureWorkshopPackages();
			lock ( _workshopLock ) { EnsureWorkshopIndex(); return _workshopClasses; }
		}
	}
	public IReadOnlyDictionary<string, Dictionary<string, ScriptFunction>> WorkshopFunctions
	{
		get
		{
			EnsureWorkshopPackages();
			lock ( _workshopLock ) { EnsureWorkshopIndex(); return _workshopFunctions; }
		}
	}

	readonly object _workshopLock = new();
	volatile bool _workshopIndexAvailable;
	bool _workshopIndexed;
	IReadOnlyList<Dictionary<string, string>> _workshopClasses = [];
	IReadOnlyDictionary<string, Dictionary<string, ScriptFunction>> _workshopFunctions =
		new Dictionary<string, Dictionary<string, ScriptFunction>>( StringComparer.OrdinalIgnoreCase );
	readonly Dictionary<UnrealPackage, ILookup<int, UnrealExport>> _scriptMembers = new();

	protected override void OnPackagesIndexed()
	{
		lock ( _workshopLock ) _workshopIndexAvailable = true;
	}

	// s&box can enable a mount before its resources are indexed. Enter that lifecycle outside our lock.
	void EnsureWorkshopPackages()
	{
		if ( !_workshopIndexAvailable && IsMounted ) _ = Resources;
	}

	// Called with _workshopLock held. Publish class metadata and its executable hooks together.
	void EnsureWorkshopIndex()
	{
		if ( !_workshopIndexAvailable || _workshopIndexed ) return;
		var rows = new List<Dictionary<string, string>>();
		_installRules.Clear();
		_levelRuleItems.Clear();
		var scan = new List<Dictionary<string, string>>();
		var mutators = RegisteredMutators( scan );
		var functions = new Dictionary<string, Dictionary<string, ScriptFunction>>( StringComparer.OrdinalIgnoreCase );
		var defaults = new Dictionary<UnrealExport, (List<UnrealProperty> Props, uint Flags)>();
		foreach ( var path in ScriptPackagePaths.OrderBy( p => p, StringComparer.OrdinalIgnoreCase ) )
		{
			var name = Path.GetFileNameWithoutExtension( path );
			if ( RetailScripts.Contains( name ) ) continue;
			try
			{
				var pkg = LoadPackageByPath( path, name );
				ScanImports( pkg, scan );
				foreach ( var cls in pkg.Exports )
				{
					if ( cls.ClassIndex != 0 || cls.SuperIndex == 0 ) continue;
					try
					{
						var row = mutators.Contains( name + "." + cls.FullName )
							? ReadMatchMutator( pkg, cls, defaults, functions, scan ) : ReadWorkshopClass( pkg, cls, defaults, functions, scan );
						if ( row != null )
						{
							rows.Add( row );
							ScanRecord( scan, name, cls.FullName, "Catalog", row["Type"], "" );
							if ( row.TryGetValue( "MissingModel", out var missing ) )
								ScanRecord( scan, name, cls.FullName, "Missing", "Model", missing );
						}
						else ScanOtherClass( pkg, cls, scan, defaults );
					}
					catch ( Exception e ) { ScanRecord( scan, name, cls.FullName, "Error", "Class", e.Message ); Log.Warning( $"Skipping {name}.{cls.ObjectName}: {e.Message}" ); }
				}
			}
			catch ( Exception e ) { ScanRecord( scan, name, "", "Error", "Package", e.Message ); Log.Warning( $"Skipping Workshop package {path}: {e.Message}" ); }
		}
		CheckMatchDependencies( rows, scan, defaults );
		_scanRoots = scan;
		_scanReport = null;
		_workshopFunctions = functions;
		_scriptMembers.Clear();
		_weaponNotifyNames.Clear();
		_workshopClasses = rows;
		_workshopIndexed = true;
	}

	protected override void Shutdown()
	{
		lock ( _workshopLock )
		{
			_workshopIndexAvailable = _workshopIndexed = false;
			_installRules.Clear();
			_levelRuleItems.Clear();
			_workshopClasses = [];
			_scanRoots = [];
			_scanReport = null;
			_workshopFunctions = new Dictionary<string, Dictionary<string, ScriptFunction>>( StringComparer.OrdinalIgnoreCase );
			_actionMembers.Clear();
			_scriptMembers.Clear();
			_weaponNotifyNames.Clear();
			_cachedIniTexts = null;
			_sharedVmLoader = null;
			base.Shutdown();
		}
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
		Dictionary<UnrealExport, (List<UnrealProperty> Props, uint Flags)> cache, Dictionary<string, Dictionary<string, ScriptFunction>> functions,
		List<Dictionary<string, string>> scan )
	{
		var chain = Lineage( pkg, cls ).ToArray();
		var bases = chain.Where( c => RetailScripts.Contains( c.Package.PackageName ) )
			.Select( c => $"{c.Package.PackageName}.{c.Class.ObjectName}".ToLowerInvariant() ).ToArray();
		bool weapon = bases.Contains( "kfmod.kfweapon" );
		if ( !weapon && !bases.Contains( "kfmod.kfmonster" ) ) return null;

		List<UnrealProperty> Defaults( IEnumerable<(UnrealPackage Package, UnrealExport Class)> classes, bool includeRetail = false )
			=> ClassDefaults( classes, cache, includeRetail );

		// A direct KFMonster subclass can rely on the retail Claw animation set without declaring it again.
		bool includeRetail = bases.FirstOrDefault() == "kfmod.kfmonster";
		var props = Defaults( chain, includeRetail );
		if ( (cache[cls].Flags & 1u) != 0 ) return null; // UE2 CLASS_Abstract
		var fullDefaults = includeRetail ? props : Defaults( chain, true );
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

		HashSet<string> notifyNames = null;

		// MeshRef is a late-loaded Package.Object string; Mesh is a serialized object index.
		bool IsMesh( UnrealProperty p ) => p.ArrayIndex == 0 && (p.Name.Equals( "MeshRef", StringComparison.OrdinalIgnoreCase )
			|| p.Name.Equals( "Mesh", StringComparison.OrdinalIgnoreCase ));
		var overrideMesh = props.FirstOrDefault( IsMesh );
		var mesh = overrideMesh ?? (weapon ? fullDefaults.FirstOrDefault( IsMesh ) : null);
		if ( mesh != null )
		{
			var reference = mesh.SourcePackage.ResolveRef( mesh.IntValue );
			if ( mesh.Name.Equals( "MeshRef", StringComparison.OrdinalIgnoreCase ) && mesh.StringValue is { } path )
			{
				reference = PathReference( path, "SkeletalMesh" );
			}
			if ( TryGetSkeletalMeshMountPath( reference, out var model ) )
			{
				if ( overrideMesh != null ) row["Model"] = model;
				if ( weapon && TryResolveObject( mesh.SourcePackage, reference, ".ukx", out var owner, out var skel, "SkeletalMesh" ) )
				{
					try { notifyNames = WeaponAnimationCallbacks( owner, skel ); }
					catch ( Exception e ) when ( e is IOException or InvalidDataException )
					{ unbound.Add( "viewmodel animation callbacks (" + e.Message + ")" ); }
				}
			}
			else if ( overrideMesh != null && (!reference.IsNull || !string.IsNullOrWhiteSpace( mesh.StringValue )) ) row["MissingModel"] = mesh.StringValue ?? reference.ObjectPath;
		}
		BindWorkshopFunctions( chain, fullDefaults, weapon, false, compiled, unbound, row, notifyNames: notifyNames );
		if ( weapon )
		{
			foreach ( var key in new[] { "ReloadAnim", "ReloadShortAnim" } )
				if ( props.Find( key )?.StringValue is { Length: > 0 } clip ) row[key] = clip;
			Number( props, "ReloadShortRate" );
			Number( props, "ReloadAnimRate" );
			if ( notifyNames is { Count: > 0 } )
			{
				string AmmoClass( int mode )
				{
					var fire = RelatedClasses( fullDefaults, "FireModeClass", mode );
					if ( Defaults( fire, true ).Find( "AmmoClass" ) is not { } ammo ) return null;
					var type = ammo.SourcePackage.ResolveRef( ammo.IntValue );
					return type.IsNull ? null : type.PackageName + "." + type.ObjectPath;
				}
				string primary = AmmoClass( 0 ), secondary = AmmoClass( 1 );
				row["HasPrimaryAmmo"] = (primary != null).ToString();
				row["SecondaryAmmoPool"] = secondary == null ? "None" :
					string.Equals( primary, secondary, StringComparison.OrdinalIgnoreCase ) ? "Primary" : "Secondary";
			}
			Number( props, "MagCapacity" );
			Number( props, "Weight" );
			var fireClasses = RelatedClasses( props, "FireModeClass" );
			var fire = Defaults( fireClasses, true );
			var inherited = Defaults( chain.SkipWhile( c => !RetailScripts.Contains( c.Package.PackageName ) ), true );
			ReadFireMode( 0, props, row, cache, compiled, unbound );
			if ( !row.ContainsKey( "AmmoClass" ) && Defaults( RelatedClasses( inherited, "FireModeClass" ), true ).Find( "AmmoClass" ) is { } primaryAmmo )
			{
				var r = primaryAmmo.SourcePackage.ResolveRef( primaryAmmo.IntValue );
				if ( !r.IsNull ) row["AmmoClass"] = r.PackageName + "." + r.ObjectPath;
			}
			// Explicitly redeclaring the same retail alt does not replace its existing native implementation.
			var alt = props.Find( "FireModeClass", 1 );
			var parentAlt = inherited.Find( "FireModeClass", 1 );
			var replacement = alt == null ? default : alt.SourcePackage.ResolveRef( alt.IntValue );
			var original = parentAlt == null ? default : parentAlt.SourcePackage.ResolveRef( parentAlt.IntValue );
			if ( alt != null && (bases.FirstOrDefault() == "kfmod.kfweapon" ||
				!string.Equals( replacement.PackageName, original.PackageName, StringComparison.OrdinalIgnoreCase ) ||
				!string.Equals( replacement.ObjectPath, original.ObjectPath, StringComparison.OrdinalIgnoreCase )) )
				ReadFireMode( 1, props, row, cache, compiled, unbound );
			if ( fullDefaults.Find( "EffectOffset" ) is { } effect )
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
			if ( props.Find( "bHasScope" ) is { Type: UnrealPropertyType.Bool } hasScope )
				row["HasScope"] = hasScope.BoolValue.ToString();
			foreach ( var scopeProp in props )
			{
				if ( scopeProp.ArrayIndex != 0 ) continue;
				UnrealObjectRef scopeRef;
				if ( scopeProp.Name.Equals( "ZoomMatRef", StringComparison.OrdinalIgnoreCase ) && scopeProp.StringValue is { Length: > 0 } zoomPath )
					scopeRef = PathReference( zoomPath, "Material" );
				else if ( scopeProp.Type == UnrealPropertyType.Object && scopeProp.IntValue != 0 &&
					(scopeProp.Name.Equals( "ZoomMat", StringComparison.OrdinalIgnoreCase ) ||
					 scopeProp.Name.Equals( "TexturedScopeTexture", StringComparison.OrdinalIgnoreCase )) )
					scopeRef = scopeProp.SourcePackage.ResolveRef( scopeProp.IntValue );
				else continue;

				if ( TryGetMaterialTextureMountPath( scopeProp.SourcePackage, scopeRef, out var scopeTexture ) )
				{
					row["ScopeTexture"] = scopeTexture;
					break;
				}
			}
			var pickupClasses = RelatedClasses( props, "PickupClass" ).ToArray();
			if ( pickupClasses.Length > 0 ) row["PickupClass"] = pickupClasses[0].Package.PackageName + "." + pickupClasses[0].Class.ObjectName;
			var pickup = Defaults( pickupClasses, true );
			Number( pickup, "CorrespondingPerkIndex" );
			Number( pickup, "Cost" );
			Number( pickup, "AmmoCost" );
			if ( pickup.GetString( "Description" ) is { Length: > 0 } desc ) row["Description"] = desc;
			if ( pickup.Find( "StaticMesh" ) is { } sm && TryGetStaticMeshMountPath( sm.SourcePackage.ResolveRef( sm.IntValue ), out var pickupModel ) )
				row["PickupModel"] = pickupModel;
		}
		else
		{
			if ( fullDefaults.GetString( "IdleRestAnim" ) is { Length: > 0 } idle ) row["IdleRestAnim"] = idle;
			if ( fullDefaults.GetString( "AIScriptTag" ) is { Length: > 0 } aiTag ) row["AIScriptTag"] = aiTag;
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
		foreach ( var detail in unbound )
			ScanRecord( scan, pkg.PackageName, cls.FullName, "Unsupported", detail.Split( " (" )[0], detail );
		foreach ( var method in compiled.Keys.Where( key => !key.StartsWith( "$" ) ).OrderBy( key => key, StringComparer.Ordinal ) )
			ScanRecord( scan, pkg.PackageName, cls.FullName, "Bound", method, "" );
		if ( !weapon )
		{
			if ( (props.GetString( "WalkAnim" ) ?? props.GetString( "MovementAnims" )) is { Length: > 0 } walk ) row["WalkAnim"] = walk;
			row["MeleeAnims"] = string.Join( ",", props.Where( p => p.Name.Equals( "MeleeAnims", StringComparison.OrdinalIgnoreCase ) )
				.GroupBy( p => p.ArrayIndex ).OrderBy( g => g.Key ).Select( g => g.First().StringValue ).Where( s => !string.IsNullOrEmpty( s ) ) );
		}
		return row;
	}

	void BindWorkshopFunctions( (UnrealPackage Package, UnrealExport Class)[] classes, List<UnrealProperty> values,
		bool weapon, bool fireMode, Dictionary<string, ScriptFunction> compiled, SortedSet<string> unbound, Dictionary<string,string> row, bool controller = false, HashSet<string> notifyNames = null )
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
		// Specialize virtual dispatch per entry and concrete state. A slot exists before its body is decoded,
		// so recursive calls link back to the same function.
		UnrealGameplayFunction.Resolver Linker(
			Dictionary<string, (UnrealPackage Package, UnrealExport Function)> virtuals, HashSet<string> used, bool notify = false,
			Dictionary<string, (UnrealPackage Package, UnrealExport Function)> notifyDirect = null )
		{
			var cache = new Dictionary<UnrealExport, UnrealGameplayFunction.LinkedMethod>();
			UnrealGameplayFunction.LinkedMethod Resolve( string called, UnrealObjectRef? direct )
			{
				var table = direct.HasValue ? notifyDirect ?? qualified : virtuals;
				bool global = called.StartsWith( "global.", StringComparison.Ordinal );
				if ( global ) table = methods;
				string key = direct is { } r ? r.PackageName + "." + r.ObjectPath : global ? called[7..] : called;
				if ( !table.TryGetValue( key, out var target ) ) return null;
				if ( cache.TryGetValue( target.Function, out var cached ) ) return cached;
				if ( cache.Count >= 48 ) throw new InvalidDataException( "script method graph limit" );
				var code = new UnrealGameplayFunction( target.Package, target.Function, weapon, fields, Resolve, controller, ReferenceState, viewNotify: notify );
				cache.Add( target.Function, code.Method );
				if ( controller && target.Package.PackageName.Equals( "Gameplay", StringComparison.OrdinalIgnoreCase ) &&
					target.Function.FullName.Equals( "ScriptedController.CheckIfNearPlayer", StringComparison.OrdinalIgnoreCase ) )
					code.Method.Run = (frame, args) =>
					{
						bool present = frame.Values.TryGetValue( "$argument", out float saved );
						frame.Values["$argument"] = args[0];
						try { return frame.Call( "checkifnearplayer", "" ); }
						finally { if ( present ) frame.Values["$argument"] = saved; else frame.Values.Remove( "$argument" ); }
					};
				else if ( controller && target.Package.PackageName.Equals( "Gameplay", StringComparison.OrdinalIgnoreCase ) &&
					target.Function.FullName.Equals( "ScriptedController.Scripting.UnPossess", StringComparison.OrdinalIgnoreCase ) )
					code.Method.Run = (frame, _) => frame.Call( "releasecontroller", "" );
				else code.Build();
				if ( !RetailScripts.Contains( target.Package.PackageName ) ) used.Add( (fireMode ? "Fire." : "") + target.Function.ObjectName );
				return code.Method;
			}
			return Resolve;
		}
		foreach ( var (name, method) in methods )
		{
			if ( RetailScripts.Contains( method.Package.PackageName ) ) continue;
			if ( IsBenignNonGameplayMethod( name ) ) continue;
			string key = (fireMode ? "Fire." : "") + name;
			string lower = name.ToLowerInvariant();
			bool bound = controller && lower is ("possess" or "timer" or "tick" or "beginstate" or "endstate") || !fireMode && states.Count > 0 && lower == "tick" || (fireMode
				? lower is "allowfire" or "getfirespeed" or "dotrace" : weapon
				? lower is "startfire" or "weapontick" or "canzoomnow" or "allowreload"
				: !controller && lower is ("rangedattack" or "canattack" or "canspeedadjust" or "hitcaninterruptaction"));
			if ( !bound )
			{
				if ( TryCompileGenericVmHook( classes[0].Package, classes[0].Class, name, out _ ) is { } vmHook )
					compiled[key] = vmHook;
				else
					unbound.Add( key );
				continue;
			}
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
			{
				if ( TryCompileGenericVmHook( classes[0].Package, classes[0].Class, name, out _ ) is { } vmHook )
					compiled[key] = vmHook;
				else
					unbound.Add( key + " (" + e.Message + ")" );
			}
		}

		if ( notifyNames is { Count: > 0 } )
		{
			var notifyMethods = new Dictionary<string, (UnrealPackage Package, UnrealExport Function)>( methods, StringComparer.OrdinalIgnoreCase );
			var direct = new Dictionary<string, (UnrealPackage Package, UnrealExport Function)>( qualified, StringComparer.OrdinalIgnoreCase );
			foreach ( var (owner, cls) in classes.Where( c => RetailScripts.Contains( c.Package.PackageName ) ) )
			{
				if ( !_scriptMembers.TryGetValue( owner, out var members ) ) _scriptMembers[owner] = members = owner.Exports.ToLookup( e => e.PackageIndex );
				foreach ( var fn in members[cls.Index + 1].Where( e => e.ClassName == "Function" ) )
				{
					notifyMethods.TryAdd( fn.ObjectName, (owner, fn) );
					direct[owner.PackageName + "." + fn.FullName] = (owner, fn);
				}
			}
			foreach ( string name in notifyNames )
			{
				if ( !notifyMethods.TryGetValue( name, out var method ) ) continue;
				string key = "AnimNotify." + method.Function.ObjectName;
				unbound.Remove( method.Function.ObjectName );
				try
				{
					var used = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
					var code = new UnrealGameplayFunction( method.Package, method.Function, true, fields, Linker( notifyMethods, used, true, direct ), false, null, viewNotify: true );
					if ( code.Method.Parameters.Length != 0 ) throw new InvalidDataException( "animation callback requires arguments" );
					compiled[key] = code.Build();
					helpers.UnionWith( used );
				}
				catch ( Exception ex ) when ( ex is InvalidDataException or EndOfStreamException )
				{
					if ( TryCompileGenericVmHook( classes[0].Package, classes[0].Class, method.Function.ObjectName, out _ ) is { } vmHook )
						compiled[key] = vmHook;
					else
						unbound.Add( key + " (" + ex.Message + ")" );
				}
			}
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
			{
				if ( !fireMode && TryCompileGenericVmState( classes[0].Package, classes[0].Class, name, compiled, "State.", out _ ) )
					loaded.Add( name );
				else
					unbound.Add( "state " + name + " (" + e.Message + ")" );
			}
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

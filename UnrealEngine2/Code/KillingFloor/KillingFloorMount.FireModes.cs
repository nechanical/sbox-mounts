using System.Globalization;
using UnrealEngine2.Unreal;
using ScriptFunction = System.Func<System.Collections.Generic.Dictionary<string,float>,System.Func<string,string,float>,float>;

namespace UnrealEngine2;

public sealed partial class KillingFloorMount
{
	// The game supplies implemented retail defaults. Carry overrides across all mod parents,
	// resolving object indices in the package that declared the property.
	List<UnrealProperty> ClassDefaults( IEnumerable<(UnrealPackage Package, UnrealExport Class)> classes, Dictionary<UnrealExport, (List<UnrealProperty> Props, uint Flags)> cache, bool includeRetail )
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

	(UnrealPackage Package, UnrealExport Class)[] RelatedClasses( List<UnrealProperty> source, string key, int index = 0 )
	{
		var p = source.Find( key, index );
		if ( p == null ) return [];
		var reference = p.SourcePackage.ResolveRef( p.IntValue );
		return TryResolveObject( p.SourcePackage, reference, ".u", out var owner, out var export, "Class" )
			? Lineage( owner, export, includeEngine: key is "ControllerClass" or "ProjectileClass" or "FireModeClass" ).ToArray() : [];
	}

	void ReadFireMode( int slot, List<UnrealProperty> props, Dictionary<string,string> row,
		Dictionary<UnrealExport,(List<UnrealProperty> Props, uint Flags)> cache, Dictionary<string, ScriptFunction> compiled, SortedSet<string> unbound )
	{
		var property = props.Find( "FireModeClass", slot );
		if ( property == null ) return;
		string prefix = slot == 0 ? "" : "Alt";
		var reference = property.SourcePackage.ResolveRef( property.IntValue );
		if ( reference.IsNull )
		{
			if ( slot == 1 ) row["AltFamily"] = "None";
			return;
		}
		var classes = RelatedClasses( props, "FireModeClass", slot );
		string id = reference.PackageName + "." + reference.ObjectPath;
		row[prefix + "FireClass"] = id;
		string label = slot == 0 ? "primary fire " : "secondary fire ";
		if ( slot == 1 ) row["AltBlocked"] = id;
		if ( classes.Length == 0 )
		{
			unbound.Add( label + id + " (missing class)" );
			return;
		}
		
		bool hitscan = classes.Any( c => c.Package.PackageName == "KFMod" && c.Class.ObjectName == "KFFire" );
		bool projectile = classes.Any( c => c.Package.PackageName == "ROEngine" && c.Class.ObjectName == "BaseProjectileFire" );
		var values = ClassDefaults( classes, cache, true );
		if ( !hitscan && !projectile )
		{
			if ( !RetailScripts.Contains( reference.PackageName ) || slot == 1 && classes[0].Class.ObjectName != "NoFire" ) {
				bool anyBound = false;
				foreach ( var c in classes.TakeWhile( c => !RetailScripts.Contains( c.Package.PackageName ) ) )
					foreach ( var fn in c.Package.Exports.Where( e => e.PackageIndex == c.Class.Index + 1 && e.ClassName == "Function" ) )
					{
						if ( IsBenignNonGameplayMethod( fn.ObjectName ) ) continue;
						if ( TryCompileGenericVmHook( classes[0].Package, classes[0].Class, fn.ObjectName, out var err ) is { } vmHook )
						{
							compiled[prefix + "Fire." + fn.ObjectName] = vmHook;
							anyBound = true;
						}
						else
							unbound.Add( prefix + "Fire." + fn.ObjectName + " (" + (err ?? "no host binding") + ")" );
					}
				if ( !anyBound )
					unbound.Add( label + id + " (unsupported " + classes.FirstOrDefault( c => RetailScripts.Contains( c.Package.PackageName ) ).Class?.ObjectName + " family)" );
			}
			return;
		}
		var modeHooks = new Dictionary<string, ScriptFunction>( StringComparer.OrdinalIgnoreCase );
		var missing = new SortedSet<string>( StringComparer.OrdinalIgnoreCase );
		BindWorkshopFunctions( classes, values, true, true, modeHooks, missing, new() );
		foreach ( var item in missing ) unbound.Add( prefix + item );
		if ( (slot == 1 || projectile) && missing.Any( detail => detail.Split( " (" )[0].ToLowerInvariant() is
			"fire.allowfire" or "fire.dotrace" or "fire.dofireeffect" or "fire.modedofire" or "fire.spawnprojectile" or "fire.getdesiredprojectileclass" ) )
		{
			unbound.Add( label + id + " (required fire override unavailable)" ); return;
		}
		if ( projectile )
		{
			var target = RelatedClasses( values, "ProjectileClass" );
			var projectileValues = ClassDefaults( target, cache, true );
			var damageTypes = RelatedClasses( projectileValues, "MyDamageType" );
			row[prefix + "DamageTypes"] = string.Join( ",", damageTypes.Select( c => c.Package.PackageName + "." + c.Class.ObjectName ) );
			if ( !ReadProjectile( target, projectileValues, prefix, row, modeHooks, unbound ) )
			{
				unbound.Add( label + id + " (projectile unavailable)" );
				return;
			}
		}
		foreach ( var (key, fn) in modeHooks ) compiled[prefix + key] = fn;
		row[slot == 0 ? "FireFamily" : "AltFamily"] = hitscan ? "Hitscan" : "Projectile";
		foreach ( var key in new[] { "DamageMin", "DamageMax", "FireRate", "Spread", "TraceRange", "Momentum", "AmmoPerFire", "ProjPerFire", "SpreadStyle" } )
			WriteModeNumber( values, key, prefix + key, row );
		if ( values.Find( "ProjSpawnOffset" ) is { } offset )
		{
			row[prefix + "SpawnX"] = offset.Vec3Value.X.ToString( CultureInfo.InvariantCulture );
			row[prefix + "SpawnY"] = offset.Vec3Value.Y.ToString( CultureInfo.InvariantCulture );
			row[prefix + "SpawnZ"] = offset.Vec3Value.Z.ToString( CultureInfo.InvariantCulture );
		}
		if ( values.Find( "bWaitForRelease" ) is { } wait ) row[prefix + "WaitForRelease"] = wait.BoolValue.ToString();
		if ( values.GetString( "FireAnim" ) is { } anim ) row[prefix + "FireAnim"] = anim;
		if ( values.GetString( "FireAimedAnim" ) is { } iron ) row[prefix + "FireIronAnim"] = iron;
		if ( (values.Find( "StereoFireSound" ) ?? values.Find( "FireSound" )) is { } soundProp &&
			TryGetSoundMountPath( soundProp.SourcePackage.ResolveRef( soundProp.IntValue ), false, out var path ) ) row[prefix + "FireSound"] = path;
		if ( !row.ContainsKey( prefix + "FireSound" ) )
		{
			foreach ( var key in new[] { "StereoFireSoundRef", "FireSoundRef" } )
			{
				if ( !TryGetSoundMountPath( PathReference( values.GetString( key ), "Sound" ), false, out var sound ) ) continue;
				row[prefix + "FireSound"] = sound;
				break;
			}
		}
		if ( values.Find( "AmmoClass" ) is { } ap )
		{
			var ammoRef = ap.SourcePackage.ResolveRef( ap.IntValue );
			if ( !ammoRef.IsNull ) row[prefix + "AmmoClass"] = ammoRef.PackageName + "." + ammoRef.ObjectPath;
		}
		if ( slot == 1 )
		{
			var altAmmo = ClassDefaults( RelatedClasses( values, "AmmoClass" ), cache, true );
			WriteModeNumber( altAmmo, "MaxAmmo", "AltMaxAmmo", row );
			WriteModeNumber( altAmmo, "InitialAmount", "AltInitialAmmo", row );
		}
	}
}

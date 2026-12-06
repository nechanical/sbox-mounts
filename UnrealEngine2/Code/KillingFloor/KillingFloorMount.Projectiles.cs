using System.Globalization;
using UnrealEngine2.Unreal;
using ScriptFunction = System.Func<System.Collections.Generic.Dictionary<string,float>,System.Func<string,string,float>,float>;

namespace UnrealEngine2;

public sealed partial class KillingFloorMount
{
	static UnrealObjectRef PathReference( string path, string type )
	{
		if ( string.IsNullOrWhiteSpace( path ) || path.IndexOf( '.' ) <= 0 ) return default;
		int dot = path.IndexOf( '.' );
		return new( path[..dot], path[(dot + 1)..], path[(path.LastIndexOf( '.' ) + 1)..], type, false, null );
	}

	static void WriteModeNumber( List<UnrealProperty> values, string key, string output, Dictionary<string, string> row )
	{
		var p = values.Find( key );
		if ( p?.Type == UnrealPropertyType.Float ) row[output] = p.FloatValue.ToString( CultureInfo.InvariantCulture );
		else if ( p?.Type is UnrealPropertyType.Int or UnrealPropertyType.Byte ) row[output] = p.IntValue.ToString( CultureInfo.InvariantCulture );
	}

	bool ReadProjectile( (UnrealPackage Package, UnrealExport Class)[] chain, List<UnrealProperty> values, string prefix,
		Dictionary<string, string> row, Dictionary<string, ScriptFunction> hooks, SortedSet<string> missing )
	{
		if ( !chain.Any( c => c.Package.PackageName == "Engine" && c.Class.ObjectName == "Projectile" ) ) return false;
		string id = chain[0].Package.PackageName + "." + chain[0].Class.ObjectName;
		row[prefix + "ProjectileClass"] = id;
		foreach ( var key in new[] { "Speed", "MaxSpeed", "Damage", "DamageRadius", "MomentumTransfer", "LifeSpan", "Physics", "CollisionRadius", "DrawScale" } )
			WriteModeNumber( values, key, prefix + "Projectile" + key, row );
		string model = null;
		if ( values.Find( "StaticMesh" ) is { } mesh ) TryGetStaticMeshMountPath( mesh.SourcePackage.ResolveRef( mesh.IntValue ), out model );
		if ( model == null && values.Find( "Mesh" ) is { } skin ) TryGetSkeletalMeshMountPath( skin.SourcePackage.ResolveRef( skin.IntValue ), out model );
		if ( model == null ) TryGetSkeletalMeshMountPath( PathReference( values.GetString( "MeshRef" ), "SkeletalMesh" ), out model );
		if ( !string.IsNullOrEmpty( model ) ) row[prefix + "ProjectileModel"] = model;
		// Reuse a retail projectile implementation only when the mod changes defaults alone.
		foreach ( var (owner, cls) in chain )
		{
			string retailWeapon = owner.PackageName == "KFMod" ? cls.ObjectName switch
			{
				"CrossbowArrow" => "crossbow", "LAWProj" => "law", "M79GrenadeProjectile" => "m79",
				"M32GrenadeProjectile" => "m32", "FlareRevolverProjectile" => "flare", _ => null
			} : null;
			if ( retailWeapon != null ) { row[prefix + "ProjectileRetailWeapon"] = retailWeapon; return true; }
			if ( owner.Exports.Any( e => e.PackageIndex == cls.Index + 1 && e.ClassName is ("Function" or "State") ) ) break;
		}
		var fields = new Dictionary<string,float>( StringComparer.OrdinalIgnoreCase );
		foreach ( var p in values )
		{
			if ( p.ArrayIndex != 0 ) continue;
			if ( p.Type == UnrealPropertyType.Float ) fields.TryAdd( p.Name, p.FloatValue );
			if ( p.Type is UnrealPropertyType.Byte or UnrealPropertyType.Int or UnrealPropertyType.Bool )
				fields.TryAdd( p.Name, p.Type == UnrealPropertyType.Bool ? (p.BoolValue ? 1 : 0) : p.IntValue );
		}
		// A property omitted from the serialized defaults still has its UE zero value.
		foreach ( var (owner, cls) in chain ) {
			if ( !_scriptMembers.TryGetValue( owner, out var members ) ) _scriptMembers[owner] = members = owner.Exports.ToLookup( e => e.PackageIndex );
			foreach ( var member in members[cls.Index + 1] )
				if ( member.ClassName is "FloatProperty" or "BoolProperty" or "ByteProperty" or "IntProperty" ) fields.TryAdd( member.ObjectName, 0 );
		}
		bool runnable = true;
		var seen = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var (pkg, cls) in chain.TakeWhile( c => c.Package.PackageName != "Engine" || c.Class.ObjectName != "Projectile" ) )
		{
			if ( !_scriptMembers.TryGetValue( pkg, out var children ) ) _scriptMembers[pkg] = children = pkg.Exports.ToLookup( e => e.PackageIndex );
			foreach ( var child in children[cls.Index + 1].Where( e => e.ClassName is "Function" or "State" ) )
			{
				if ( !seen.Add( child.ObjectName ) ) continue;
				string key = "Projectile." + child.ObjectName;
				bool eventHook = child.ObjectName.ToLowerInvariant() is "processtouch" or "hitwall" or "explode";
				if ( eventHook ) {
					try { hooks[key] = UnrealTraceProgram.DecodeProjectile( pkg, child, fields ); continue; }
					catch ( Exception e ) when ( e is InvalidDataException or EndOfStreamException )
					{ missing.Add( prefix + key + " (" + e.Message + ")" ); runnable = false; }
				}
				else {
					missing.Add( prefix + key + " (" + child.ClassName + " has no projectile binding)" );
					if ( child.ClassName == "State" ) {
						foreach ( var fn in children[child.Index + 1].Where( e => e.ClassName == "Function" ) )
						{
							string detail = prefix + key + "." + fn.ObjectName;
							try {
								UnrealTraceProgram.DecodeProjectile( pkg, fn, fields );
								missing.Add( detail + " (requires projectile state dispatch)" );
							}
							catch ( Exception e ) when ( e is InvalidDataException or EndOfStreamException ) { missing.Add( detail + " (" + e.Message + ")" ); }
						}
					}
					if ( child.ClassName == "State" || child.ObjectName.ToLowerInvariant() is "touch" or "tick" or "timer" or "postbeginplay" or "postnetbeginplay" or "landed" ) runnable = false;
				}
			}
		}
		return runnable;
	}
}

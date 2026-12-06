using UnrealEngine2.Unreal;

namespace UnrealEngine2;

public sealed partial class KillingFloorMount
{
	readonly Dictionary<UnrealExport, HashSet<string>> _weaponNotifyNames = new();

	HashSet<string> WeaponAnimationCallbacks( UnrealPackage owner, UnrealExport mesh )
	{
		if ( _weaponNotifyNames.TryGetValue( mesh, out var cached ) ) return cached;
		var result = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		var seen = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		var data = UnrealSkeletalMesh.ReadMesh( owner, mesh, skeletonOnly: true );
		var bones = new Dictionary<string,int>( StringComparer.OrdinalIgnoreCase );
		for ( int i = 0; i < data.RefSkeleton.Length; i++ ) bones.TryAdd( data.RefSkeleton[i].Name, i );
		void Read( UnrealPackage pkg, UnrealExport anim )
		{
			foreach ( var seq in UnrealSkeletalMesh.ReadAnimation( pkg, anim, sequencesOnly: true ).Sequences )
			{
				if ( !seen.Add( seq.Name ) ) continue;
				foreach ( var ev in seq.Notifies )
				{
					if ( ev.NotifyObject.IsNull )
					{
						if ( !string.IsNullOrEmpty( ev.Function ) && !ev.Function.Equals( "None", StringComparison.OrdinalIgnoreCase ) )
							result.Add( ev.Function );
					}
					else if ( ev.NotifyObject.ClassName.Equals( "AnimNotify_Script", StringComparison.OrdinalIgnoreCase ) &&
						TryResolveObject( pkg, ev.NotifyObject, ".ukx", out var p, out var notify, "AnimNotify_Script" ) )
					{
						var props = p.ReadObjectHeader( p.CreateExportReader( notify ), notify );
						if ( props.GetString( "NotifyName" ) is { Length: > 0 } callback ) result.Add( callback );
					}
				}
			}
		}
		if ( TryResolveObject( owner, data.DefaultAnim, ".ukx", out var primary, out var animation, "MeshAnimation" ) ) Read( primary, animation );
		foreach ( var secondary in GetSecondaryAnimations( owner, mesh, data, bones ) ) Read( secondary.OwnerPackage, secondary.LocalExport );
		return _weaponNotifyNames[mesh] = result;
	}
}

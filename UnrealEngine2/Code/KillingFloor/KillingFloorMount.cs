using UnrealEngine2.Unreal;

namespace UnrealEngine2;

/// <summary>
/// Killing Floor (2009, Unreal Engine 2.5, Steam AppID 1250).
/// </summary>
public sealed class KillingFloorMount : UnrealEngine2Mount
{
	public override string Ident => "kf1";
	public override string Title => "Killing Floor";
	protected override long AppId => 1250;
	protected internal override string MapExtension => ".rom";

	protected override UnrealActorTable CreateActorTable() => base.CreateActorTable()
		.Add( "KFElevator", UnrealActorKind.Mover )
		.Add( "KFDoorMover", UnrealActorKind.WeldableDoor )
		.Add( "KFElevatorDoorMover", UnrealActorKind.WeldableDoor )
		.Add( "KFTraderDoor", UnrealActorKind.TraderDoor )
		.Add( "KFGlassMover", UnrealActorKind.Glass )
		.Add( "RODestroyableStaticMesh", UnrealActorKind.Destructible )
		.Add( "KFAmmoPickup", UnrealActorKind.Pickup, "kf_ammo_spawn", 20f, 10f )
		.Add( "KFRandomItemSpawn", UnrealActorKind.Pickup, "kf_item_spawn", 60f, 6f )
		.Add( "KFWeaponPickup", UnrealActorKind.Pickup, "kf_weapon_spawn", 20f, 15f )
		.Add( "KFShopDirectionPointer", UnrealActorKind.DirectionPointer, "kf_shop_direction_pointer", 0f, 0f )
		.Add( "KFUseTrigger", UnrealActorKind.UseTrigger, "kf_use_trigger", 40f, 40f )
		.Add( "KFMusicTrigger", UnrealActorKind.MusicTrigger, "kf_music_config", 40f, 40f )
		.Add( "KFLevelRules", UnrealActorKind.Marker, "kf_level_rules" )
		.Add( "KFTraderTeleporter", UnrealActorKind.Teleporter, "kf_teleporter", 40f, 43f )
		.Add( "KFBloodSplatter", UnrealActorKind.BloodSplatter, "kf_blood_splatter" )
		.AddVolume( "BlockingVolume_Toggleable", "ue2_toggleable_blocker", blocks: true, toggleable: true )
		.AddVolume( "KFZombieZoneVolume", "kf_zombie_zone_volume", blocks: true, toggleable: true )
		.AddVolume( "ShopVolume", "kf_shop_volume" )
		.AddVolume( "ZombieVolume", "kf_zombie_volume" )
		.AddVolume( "BESpawnVolume", "kf_spawn_volume" )
		.AddVolume( "KFPhysicsVolume", "kf_physics_volume", type: "PhysicsVolume" )
		.AddVolume( "KFSPZombieKillVolume", "kf_kill_volume", type: "KillVolume" )
		.AddVolume( "KF_StoryCheckPointVolume", "kf_story_checkpoint" );

	// KFChar's Zombie*Mix classes and KFMod's decorations explicitly call LinkSkelAnim.
	// Use fully qualified mesh identities so other packages with the same short names keep their own animations.
	static readonly Dictionary<string, string> LinkedAnimations = new( StringComparer.OrdinalIgnoreCase )
	{
		["KF_Freaks_Trip.Stalker_Freak"] = "KF_Freaks_Trip.Clot_anim",
		["KF_Freaks_Trip.FleshPound_Freak"] = "KF_Freaks_Trip.Bloat_anim",
		["KF_Freaks_Trip.CLOT_Freak"] = "KF_Freaks_Trip.Patriarch_Anim",
		["KF_Freaks_Trip.Siren_Freak"] = "KF_Freaks_Trip.Crawler_Anim",
		["KF_Freaks_Trip.GoreFast_Freak"] = "KF_Freaks_Trip.FleshPound_anim",
		["KF_Freaks_Trip.Scrake_Freak"] = "KF_Freaks_Trip.GoreFast_Anim",
		["KF_Freaks_Trip.Crawler_Freak"] = "KF_Freaks_Trip.Scrake_Anim",
		["KF_Freaks_Trip.Patriarch_Freak"] = "KF_Freaks_Trip.Siren_Anim",
		["KF_Freaks_Trip.Bloat_Freak"] = "KF_Freaks_Trip.Stalker_Anim",
		["KFMapObjects.Drapes"] = "KFMapObjects.Drapes",
		["KFMapObjects.Trader_Cam"] = "KFMapObjects.camera_rotation"
	};

	// Sets the game's script plays on a mesh besides its default animation, keyed by that default.
	static readonly Dictionary<string, string> CompanionAnimations = new( StringComparer.OrdinalIgnoreCase )
	{
		["KF_Weapons2_Trip.MAC10_Anim"] = "KF_MAC10MPAnims.MAC10_ANIMS",
		["KFSoldiers.BipedMaleA"] = "Patch2Anims.BipedMaleA",
		["KF_Soldier_Trip.Soldier_Animations_Trip"] = "KF_Soldier_Trip.driving",
		["KF_Freaks_Trip.Patriarch_Anim"] = "KF_Freaks_Trip.RadialAttack"
	};

	protected override string GetLinkedAnimation( UnrealPackage pkg, UnrealExport mesh )
		=> LinkedAnimations.GetValueOrDefault( $"{pkg.PackageName}.{mesh.FullName}" );

	protected override IEnumerable<string> GetCompanionAnimations( UnrealPackage pkg, UnrealExport mesh, UnrealObjectRef defaultAnimation )
	{
		if ( CompanionAnimations.TryGetValue( $"{defaultAnimation.PackageName}.{defaultAnimation.ObjectPath}", out var companion ) )
			yield return companion;

		// 50CalFrame has no default animation of its own.
		if ( defaultAnimation.IsNull && pkg.PackageName.Equals( "KFVehicleModels", StringComparison.OrdinalIgnoreCase )
			&& mesh.ObjectName.Equals( "50CalFrame", StringComparison.OrdinalIgnoreCase ) )
			yield return "KFVehicleModels.50Cal";
	}
}

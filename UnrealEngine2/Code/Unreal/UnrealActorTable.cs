namespace UnrealEngine2.Unreal;

/// <summary>
/// What the map importer builds for a placed actor.
/// </summary>
public enum UnrealActorKind
{
	/// <summary>A bare Actor drawn as a static mesh, without collision unless the map asks for it.</summary>
	Actor,
	StaticMesh,
	/// <summary>Draws a skeletal mesh unless the map says otherwise, without collision.</summary>
	Decoration,
	Mover,
	/// <summary>A door players can weld shut.</summary>
	WeldableDoor,
	TraderDoor,
	Destructible,
	Glass,
	Marker,
	/// <summary>A marker with a vertical trigger cylinder.</summary>
	UseTrigger,
	/// <summary>A marker that names the next marker in its chain.</summary>
	DirectionPointer,
	MusicTrigger,
	Pickup,
	Teleporter,
	Light,
	PlayerStart,
	Terrain,
	Zone,
	SkyZone,
	AmbientSound,
	Emitter,
	Projector,
	BloodSplatter
}

/// <summary>
/// One placed actor class: what it imports as, the scene tag it carries, and the collision cylinder it inherits
/// from its class defaults, in Unreal units.
/// </summary>
public sealed record UnrealActorSpec( string ClassName, UnrealActorKind Kind, string Tag = null, float Radius = 22f, float HalfHeight = 22f )
{
	/// <summary>Movers, doors and breakables carry gameplay state, unlike level art.</summary>
	public bool IsInteractive => Kind is UnrealActorKind.Mover or UnrealActorKind.WeldableDoor or UnrealActorKind.TraderDoor
		or UnrealActorKind.Destructible or UnrealActorKind.Glass;
}

public sealed record UnrealVolumeRole( string Type, string Tag, bool Blocks = false, bool Toggleable = false );

/// <summary>
/// The actor and volume classes a game's maps place. Classes are matched by name the way Unreal matches names,
/// ignoring case, and a placed subclass resolves to its nearest listed ancestor.
/// </summary>
public sealed class UnrealActorTable
{
	readonly Dictionary<string, UnrealActorSpec> actors = new( StringComparer.OrdinalIgnoreCase );
	readonly Dictionary<string, UnrealVolumeRole> volumes = new( StringComparer.OrdinalIgnoreCase );

	public UnrealActorTable Add( string className, UnrealActorKind kind, string tag = null, float radius = 22f, float halfHeight = 22f )
	{
		actors[className] = new( className, kind, tag, radius, halfHeight );
		return this;
	}

	// Several classes can share one role type, such as a game's subclass of PhysicsVolume.
	public UnrealActorTable AddVolume( string className, string tag, string type = null, bool blocks = false, bool toggleable = false )
	{
		volumes[className] = new( type ?? className, tag, blocks, toggleable );
		return this;
	}

	public UnrealActorSpec Find( string className ) => className != null && actors.TryGetValue( className, out var spec ) ? spec : null;

	public UnrealVolumeRole FindVolume( string className ) => className != null && volumes.TryGetValue( className, out var role ) ? role : null;

	public bool Contains( string className ) => className != null && (actors.ContainsKey( className ) || volumes.ContainsKey( className ));

	/// <summary>
	/// The classes every Unreal Engine 2 game inherits from Engine.u and its stock gameplay packages.
	/// </summary>
	public static UnrealActorTable CreateStock() => new UnrealActorTable()
		.Add( "Actor", UnrealActorKind.Actor )
		.Add( "StaticMeshActor", UnrealActorKind.StaticMesh )
		.Add( "KActor", UnrealActorKind.StaticMesh )
		.Add( "Decoration", UnrealActorKind.Decoration )
		.Add( "Mover", UnrealActorKind.Mover )
		.Add( "ClientMover", UnrealActorKind.Mover )
		.Add( "Teleporter", UnrealActorKind.Teleporter, "ue2_teleporter", 40f, 43f )
		.Add( "ScriptedSequence", UnrealActorKind.Marker, "ue2_scripted_sequence", 50f, 100f )
		.Add( "TriggeredCondition", UnrealActorKind.Marker, "ue2_script_condition" )
		.Add( "ScriptedTrigger", UnrealActorKind.Marker, "ue2_scripted_trigger", 50f, 100f )
		.Add( "WeaponLocker", UnrealActorKind.Pickup, "ue2_weapon_spawn", 15f, 50f )
		.Add( "Light", UnrealActorKind.Light )
		.Add( "Spotlight", UnrealActorKind.Light )
		.Add( "Sunlight", UnrealActorKind.Light )
		.Add( "TriggerLight", UnrealActorKind.Light )
		.Add( "PlayerStart", UnrealActorKind.PlayerStart )
		.Add( "TerrainInfo", UnrealActorKind.Terrain )
		.Add( "LevelInfo", UnrealActorKind.Zone )
		.Add( "ZoneInfo", UnrealActorKind.Zone )
		.Add( "SkyZoneInfo", UnrealActorKind.SkyZone )
		.Add( "AmbientSound", UnrealActorKind.AmbientSound )
		.Add( "Emitter", UnrealActorKind.Emitter )
		.Add( "Projector", UnrealActorKind.Projector )
		.AddVolume( "BlockingVolume", "ue2_blocking_volume", blocks: true )
		.AddVolume( "PhysicsVolume", "ue2_physics_volume" )
		.AddVolume( "WaterVolume", "ue2_water_volume" )
		.AddVolume( "LavaVolume", "ue2_lava_volume" )
		.AddVolume( "LadderVolume", "ue2_ladder_volume" );
}

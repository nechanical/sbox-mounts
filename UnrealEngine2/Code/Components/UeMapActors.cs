namespace UnrealEngine2;

/// <summary>UE2 actor identity. An Event names the Tag of its receivers.</summary>
public abstract class UeMapActor : Component
{
	[Property] public string ClassName { get; set; }
	[Property] public string Tag { get; set; }
	[Property] public string Event { get; set; }
}

public sealed class UePlayerStart : UeMapActor
{
	[Property] public bool InitiallyEnabled { get; set; }
	[Property] public string Map { get; set; }

	public void RestoreInitialState() => SetAvailable( InitiallyEnabled );

	public void SetAvailable( bool available )
	{
		var point = GetComponent<SpawnPoint>( true );
		if ( available )
		{
			(point ?? GameObject.AddComponent<SpawnPoint>()).Enabled = true;
			GameObject.Tags.Add( "spawn", "info_player_start" );
		}
		else
		{
			if ( point != null ) point.Enabled = false;
			GameObject.Tags.Remove( "spawn" );
			GameObject.Tags.Remove( "info_player_start" );
		}
	}
}

public sealed partial class UeMover : UeMapActor, Component.IPressable
{
	[Property] public bool AutoDrive { get; set; } = true;
	[Property] public string Group { get; set; }
	[Property] public bool IsDoor { get; set; }
	[Property] public bool IsTraderDoor { get; set; }
	[Property] public bool IsWeldable { get; set; }
	[Property] public bool StartSealed { get; set; }
	[Property] public Vector3 BasePosition { get; set; }
	[Property] public Angles BaseAngles { get; set; }
	[Property] public int InitialKey { get; set; }
	/// <summary>World-axis offsets in s&amp;box units. Add to BasePosition without rotating or scaling.</summary>
	[Property] public List<Vector3> KeyPositions { get; set; } = new();
	/// <summary>Signed pitch, yaw and roll offsets in degrees. Add to BaseAngles before converting to a rotation to preserve full turns.</summary>
	[Property] public List<Angles> KeyRotations { get; set; } = new();
	[Property] public int NumKeys { get; set; }
	[Property] public float MoveTime { get; set; }
	[Property] public float StayOpenTime { get; set; }
	[Property] public string InitialState { get; set; } = "";
	[Property] public bool OscillatingLoop { get; set; }
	[Property] public bool UseShortestRotation { get; set; }
	[Property] public float ElevatorMoveSpeed { get; set; }
	[Property] public List<string> ElevatorFloorTags { get; set; } = new();
	[Property] public string OpeningSound { get; set; }
	[Property] public string ClosingSound { get; set; }
	[Property] public string OpenedSound { get; set; }
	[Property] public string ClosedSound { get; set; }
	[Property] public int SurfaceType { get; set; }
}

public sealed class UeDestructible : UeMapActor
{
	[Property] public int Health { get; set; }
	[Property] public int SurfaceType { get; set; }
}

public sealed partial class UeBlockingVolume : UeMapActor, Component.ExecuteInEditor
{
	[Property] public string Group { get; set; }
	[Property] public bool BlockZeroExtentTraces { get; set; }
	[Property] public bool BlockNonZeroExtentTraces { get; set; }
	[Property] public bool ClassBlocker { get; set; }
	[Property] public List<string> BlockedClasses { get; set; } = new();
	[Property] public bool IsToggleable { get; set; }
	[Property] public bool InitiallyColliding { get; set; } = true;
	[Property] public string RuleTag { get; set; }
}

public sealed class UeVolume : UeMapActor
{
	[Property] public string VolumeType { get; set; }
	[Property] public string Group { get; set; }
	[Property] public string Url { get; set; }
	[Property] public float CanRespawnTime { get; set; }
	/// <summary>Authored distance in Unreal units.</summary>
	[Property] public float MinDistanceToPlayer { get; set; }
	/// <summary>Authored distance in Unreal units. Zero when no limit is specified.</summary>
	[Property] public float MaxDistanceToPlayer { get; set; }
	[Property] public float DamagePerSec { get; set; }
	[Property] public bool IsWater { get; set; }
	[Property] public bool IsPainCausing { get; set; }
	[Property] public bool MassiveZeds { get; set; }
	[Property] public bool LeapingZeds { get; set; }
	[Property] public bool NormalZeds { get; set; }
	[Property] public bool RangedZeds { get; set; }
	[Property] public bool VolumeIsEnabled { get; set; }
	[Property] public bool AllowPlainSightSpawns { get; set; }
	[Property] public float SpawnDesirability { get; set; } = 3000f;
	[Property] public float ZombieCountMulti { get; set; } = 1f;
	[Property] public float TouchDisableTime { get; set; } = 10f;
	[Property] public bool NoZAxisDistPenalty { get; set; }
	[Property] public List<string> OnlyAllowedZeds { get; set; } = new();
	[Property] public List<string> DisallowedZeds { get; set; } = new();
	[Property] public List<int> DisabledWaveNums { get; set; } = new();
	[Property] public bool HasGravity { get; set; }
	[Property] public Vector3 Gravity { get; set; }
	[Property] public bool ObjectiveModeOnly { get; set; }
	[Property] public List<string> ClosedOrWeldedDoors { get; set; } = new();
	[Property] public List<string> WeldedOnlyDoors { get; set; } = new();
}

public sealed class UePickupSpawn : UeMapActor
{
	[Property] public bool ForceDefaultItems { get; set; } = true;
	[Property] public List<string> ItemClassOverrides { get; set; } = new();
	[Property] public List<string> ItemWeightOverrides { get; set; } = new();
}

public sealed class UeMapMarker : UeMapActor
{
	[Property] public float WaveSpawnPeriod { get; set; } = -1f;
	[Property] public string ScriptSource { get; set; }
	[Property] public int ScriptExport { get; set; }
	[Property] public string SequenceActions { get; set; }
	[Property] public bool PawnlessSequence { get; set; }
	[Property] public string ScriptPawnClass { get; set; }
	[Property] public string AIScriptTag { get; set; }
	[Property] public bool IsScriptCondition { get; set; }
	[Property] public bool ConditionInitiallyEnabled { get; set; }
	[Property] public bool ConditionToggles { get; set; }
	[Property] public bool ConditionTriggerControlled { get; set; }
	[Property] public string Url { get; set; }
	[Property] public string TargetTag { get; set; }
	[Property] public float CollisionRadius { get; set; }
	/// <summary>Half-height of the upright UE2 collision cylinder in s&amp;box units.</summary>
	[Property] public float CollisionHeight { get; set; }
}

public sealed class UeMusicConfig : Component
{
	[Property] public string Tag { get; set; }
	[Property] public string CalmSong { get; set; }
	[Property] public string CombatSong { get; set; }
	[Property] public string CalmSoundPath { get; set; }
	[Property] public string CombatSoundPath { get; set; }
}

public sealed class UeColorKey
{
	public float Time { get; set; }
	public Color Color { get; set; } = Color.White;
}

public sealed class UeSizeKey
{
	public float Time { get; set; }
	public float Size { get; set; } = 1f;
}

public sealed class UeSubEmitter
{
	public string ClassName { get; set; }
	public string TexturePath { get; set; }
	public string StaticMeshPath { get; set; }
	public Model EmbeddedMesh { get; set; }
	public int DrawStyle { get; set; } = 3;
	public int MaxParticles { get; set; } = 10;
	public int USubdivisions { get; set; } = 1;
	public int VSubdivisions { get; set; } = 1;
	public bool UseRandomSubdivision { get; set; }
	public bool BlendBetweenSubdivisions { get; set; }
	public bool FadeIn { get; set; }
	public float FadeInEndTime { get; set; }
	public bool FadeOut { get; set; }
	public float FadeOutStartTime { get; set; }
	public float Opacity { get; set; } = 1f;
	public bool SpinParticles { get; set; }
	public float StartSpinMin { get; set; }
	public float StartSpinMax { get; set; }
	public float SpinsPerSecondMin { get; set; }
	public float SpinsPerSecondMax { get; set; }
	public Vector3 StartSpin3DMin { get; set; }
	public Vector3 StartSpin3DMax { get; set; }
	public Vector3 SpinsPerSecond3DMin { get; set; }
	public Vector3 SpinsPerSecond3DMax { get; set; }
	public bool Disabled { get; set; }
	public Vector3 Acceleration { get; set; }
	public float LifetimeMin { get; set; } = 4f;
	public float LifetimeMax { get; set; } = 4f;
	public bool UniformSize { get; set; }
	public Vector3 StartSizeMin { get; set; } = new( 75f, 75f, 75f );
	public Vector3 StartSizeMax { get; set; } = new( 75f, 75f, 75f );
	public Vector3 StartVelocityMin { get; set; }
	public Vector3 StartVelocityMax { get; set; }
	public int StartLocationShape { get; set; }
	public Vector3 StartLocationMin { get; set; }
	public Vector3 StartLocationMax { get; set; }
	public float SphereRadiusMin { get; set; }
	public float SphereRadiusMax { get; set; }
	public bool UseColorScale { get; set; }
	public List<UeColorKey> ColorScale { get; set; } = new();
	public bool UseSizeScale { get; set; }
	public bool UseRegularSizeScale { get; set; } = true;
	public List<UeSizeKey> SizeScale { get; set; } = new();
	public int CoordinateSystem { get; set; }
	public bool AutomaticInitialSpawning { get; set; } = true;
	public float InitialParticlesPerSecond { get; set; }
	public float ParticlesPerSecond { get; set; }
	public bool RespawnDeadParticles { get; set; } = true;
	public float InitialDelayMin { get; set; }
	public float InitialDelayMax { get; set; }
	public float RelativeWarmupTime { get; set; }
	public float WarmupTicksPerSecond { get; set; }
	public bool UseParticleColor { get; set; }
	public Vector3 StartLocationOffset { get; set; }
	public int BeamEndPointMode { get; set; }
	public float BeamDistanceMin { get; set; }
	public float BeamDistanceMax { get; set; }
	public Vector2 BeamTextureScale { get; set; } = Vector2.One;
	public int BeamSheets { get; set; }
	public List<UeBeamEndPoint> BeamEndPoints { get; set; } = new();
	public int BeamNoisePoints { get; set; }
	public Vector3 BeamNoiseMin { get; set; }
	public Vector3 BeamNoiseMax { get; set; }
	public int UseDirectionAs { get; set; }
	public Vector3 ProjectionNormal { get; set; } = Vector3.Up;
	public bool UseCollision { get; set; }
	public bool UseMaxCollisions { get; set; }
	public float MaxCollisionsMin { get; set; }
	public float MaxCollisionsMax { get; set; }
	public Vector3 DampingFactorMin { get; set; } = Vector3.One;
	public Vector3 DampingFactorMax { get; set; } = Vector3.One;
	public bool DampRotation { get; set; }
	public Vector3 RotationDampingFactorMin { get; set; } = Vector3.One;
	public Vector3 RotationDampingFactorMax { get; set; } = Vector3.One;
}

public sealed class UeBeamEndPoint
{
	public List<Vector3> Targets { get; set; } = new();
	public Vector3 OffsetMin { get; set; }
	public Vector3 OffsetMax { get; set; }
	public float Weight { get; set; }
}

public sealed partial class UeEmitter : UeMapActor, Component.ExecuteInEditor
{
	[Property] public string Group { get; set; }
	[Property] public bool AutoDestroy { get; set; }
	[Property] public bool AutoReset { get; set; }
	[Property] public float DrawScale { get; set; } = 1f;
	[Property] public Vector3 DrawScale3D { get; set; } = Vector3.One;
	/// <summary>Authored cull distance in Unreal units.</summary>
	[Property] public float CullDistance { get; set; }
	[Property] public List<UeSubEmitter> SubEmitters { get; set; } = new();
}

public sealed partial class UeProjector : UeMapActor, Component.ExecuteInEditor
{
	[Property] public string Group { get; set; }
	[Property] public bool IsBloodSplatter { get; set; }
	[Property] public bool LevelArt { get; set; }
	[Property] public string TexturePath { get; set; }
	[Property] public string MaterialPath { get; set; }
	/// <summary>0 for orthographic projection; positive degrees for perspective projection.</summary>
	[Property] public int Fov { get; set; }
	/// <summary>Projection trace depth in s&amp;box units.</summary>
	[Property] public float MaxTraceDistance { get; set; }
	[Property] public float DrawScale { get; set; } = 1f;
	/// <summary>Estimated projection width and height in s&amp;box units.</summary>
	[Property] public Vector2 ProjectedSize { get; set; }
	/// <summary>UE2 EProjectorBlending: 0=None, 1=Modulate, 2=AlphaBlend, 3=Add.</summary>
	[Property] public int MaterialBlendingOp { get; set; }
	/// <summary>UE2 EProjectorBlending: 0=None, 1=Modulate, 2=AlphaBlend, 3=Add.</summary>
	[Property] public int FrameBufferBlendingOp { get; set; }
	[Property] public bool ProjectBsp { get; set; } = true;
	[Property] public bool ProjectTerrain { get; set; } = true;
	[Property] public bool ProjectStaticMesh { get; set; } = true;
	[Property] public bool ProjectActors { get; set; } = true;
	[Property] public bool ProjectOnUnlit { get; set; }
	[Property] public bool ProjectOnBackfaces { get; set; }
	[Property] public bool Gradient { get; set; }
	[Property] public Texture EmbeddedTexture { get; set; }
	internal Material EmbeddedMaterial { get; set; }
	// Projector-local position and receiver facing, grouped into clipped triangles.
	[Property] public List<Vector4> ProjectedVertices { get; set; } = new();
	/// <summary>Authored cull distance in Unreal units.</summary>
	[Property] public float CullDistance { get; set; }
}

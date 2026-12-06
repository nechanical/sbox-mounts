using System;
using System.Collections.Generic;
using System.Linq;

namespace UnrealEngine2.Unreal;

[Flags]
public enum UnrealPolyFlags : uint
{
	None = 0,
	Invisible = 0x00000001,
	Masked = 0x00000002,
	Translucent = 0x00000004,
	NotSolid = 0x00000008,
	Environment = 0x00000010,
	Semisolid = 0x00000020,
	Modulated = 0x00000040,
	FakeBackdrop = 0x00000080,
	TwoSided = 0x00000100,
	NoSmooth = 0x00000800,
	SpecialPoly = 0x00001000,
	Unlit = 0x00400000,
	Mirror = 0x08000000,
	Portal = 0x04000000
}

public readonly record struct BspNode(
	UPlane Plane,
	byte NodeFlags,
	int VertPoolIndex,
	int SurfIndex,
	byte NumVertices,
	byte Zone0,
	byte Zone1,
	int Back,
	int Front,
	int SectionIndex = -1,
	int FirstVertex = -1,
	int LightMapIndex = -1 );

public readonly record struct BspSurf(
	UnrealObjectRef MaterialRef,
	UnrealPolyFlags PolyFlags,
	int BasePointIndex,
	int NormalIndex,
	int TextureUIndex,
	int TextureVIndex,
	UPlane Plane );

public readonly record struct BspVert( int PointIndex, int SideIndex );

public readonly record struct BspSectionVertex(
	UVec3 Position,
	float U,
	float V,
	float LightMapU,
	float LightMapV,
	UVec3 Normal );

public sealed class BspSection
{
	public BspSectionVertex[] Vertices { get; init; } = Array.Empty<BspSectionVertex>();
	public UnrealObjectRef MaterialRef { get; init; }
	public UnrealPolyFlags PolyFlags { get; init; }
	public int LightMapTextureIndex { get; init; } = -1;
}

public sealed class BspLightBitmap
{
	public int LightActorRef { get; init; }
	public byte[] Bits { get; init; } = Array.Empty<byte>();
	public int SizeX { get; init; }
	public int SizeY { get; init; }
	public int Stride { get; init; }
	public int MinX { get; init; }
	public int MinY { get; init; }
	public int MaxX { get; init; }
	public int MaxY { get; init; }
}

public sealed class BspLightMap
{
	public int SurfIndex { get; init; }
	public int TextureIndex { get; init; }
	public int OffsetX { get; init; }
	public int OffsetY { get; init; }
	public int SizeX { get; init; }
	public int SizeY { get; init; }
	public UVec3 Base { get; init; }
	public UVec3 AxisX { get; init; }
	public UVec3 AxisY { get; init; }
	public BspLightBitmap[] Bitmaps { get; init; } = Array.Empty<BspLightBitmap>();
}

public sealed class BspLightMapTexture
{
	public UnrealTextureFormat Format { get; init; }
	public int Width { get; init; }
	public int Height { get; init; }
	public byte[] Mip0Data { get; init; } = Array.Empty<byte>();
	public int[] LightMapIndices { get; init; } = Array.Empty<int>();
}

public sealed class UnrealBspModel
{
	public UVec3[] Vectors { get; init; } = Array.Empty<UVec3>();
	public UVec3[] Points { get; init; } = Array.Empty<UVec3>();
	public BspNode[] Nodes { get; init; } = Array.Empty<BspNode>();
	public BspSurf[] Surfs { get; init; } = Array.Empty<BspSurf>();
	public BspVert[] Verts { get; init; } = Array.Empty<BspVert>();
	public int[] ZoneActors { get; init; } = Array.Empty<int>();
	public BspSection[] Sections { get; init; } = Array.Empty<BspSection>();
	public BspLightMap[] LightMaps { get; init; } = Array.Empty<BspLightMap>();
	public BspLightMapTexture[] LightMapTextures { get; init; } = Array.Empty<BspLightMapTexture>();
}

public sealed class UnrealStaticMeshPlacement
{
	public string Name { get; init; }
	public string ClassName { get; init; }
	public string Tag { get; init; }
	public UnrealMapActor GameplayActor { get; init; }
	public UnrealObjectRef MeshRef { get; init; }
	public string InitialAnimation { get; init; }
	public bool BlockZeroExtentTraces { get; init; } = true;
	public bool BlockNonZeroExtentTraces { get; init; } = true;
	public UVec3 Location { get; init; }
	public URotator Rotation { get; init; }
	public UVec3 PrePivot { get; init; }
	public float DrawScale { get; init; } = 1f;
	public UVec3 DrawScale3D { get; init; } = new( 1f, 1f, 1f );
	public bool Hidden { get; init; }
	public bool CollideActors { get; init; } = true;
	public bool BlockActors { get; init; } = true;
	public bool Unlit { get; init; }
	public byte AmbientGlow { get; init; }
	public int RegionZoneRef { get; init; }
	public byte RegionZoneNumber { get; init; }
	public UnrealObjectRef[] SkinOverrides { get; init; } = Array.Empty<UnrealObjectRef>();
	public UColor[] VertexColors { get; init; } = Array.Empty<UColor>();
}

public sealed record UnrealMapActor( string Name, string ClassName, List<UnrealProperty> Properties )
{
	/// <summary>
	/// The table entry for this actor's nearest listed class in its lineage, which decides what a point actor,
	/// mover, or projector imports as while retaining the placed subclass's original <see cref="ClassName"/>.
	/// </summary>
	public UnrealActorSpec Spec { get; init; }
	/// <summary>The scene tag of the nearest listed class in this actor's lineage.</summary>
	public string SceneTag { get; init; }
	public string ScriptPawnClass { get; init; }
	public UnrealExport Export { get; init; }
	public string Tag => Properties.GetString( "Tag", ClassName );
	public string Event => Properties.GetString( "Event", "" );
	public string Group => Properties.GetString( "Group", "" );
	public UVec3 Location => Properties.GetVec3( "Location" );
	public URotator Rotation => Properties.GetRotator( "Rotation" );
	public float CollisionRadius => Properties.GetFloat( "CollisionRadius", DefaultCylinder.Radius );
	public float CollisionHeight => Properties.GetFloat( "CollisionHeight", DefaultCylinder.HalfHeight );

	// Inherited class defaults for the imported point actors, in Unreal units.
	(float Radius, float HalfHeight) DefaultCylinder => Spec is { } spec ? (spec.Radius, spec.HalfHeight) : (22, 22);
}

public sealed class UnrealBrushVolume
{
	public UnrealMapActor Actor { get; init; }
	public UnrealObjectRef BrushRef { get; init; }
	public bool BlockZeroExtentTraces => Actor.Properties.GetBool( "bBlockZeroExtentTraces" );
	public bool BlockNonZeroExtentTraces => Actor.Properties.GetBool( "bBlockNonZeroExtentTraces", true );
	public UnrealVolumeRole Role { get; init; }
	public bool IsToggleable => Role.Toggleable;
	public bool ClassBlocker => Actor.Properties.GetBool( "bClassBlocker", IsToggleable );
	public bool CollisionEnabled => Actor.Properties.GetBool( "bCollideActors", true ) && Actor.Properties.GetBool( "bBlockActors", true );
	public List<string> BlockedClasses { get; init; }
	public List<string> ClosedOrWeldedDoors { get; init; } = new();
	public List<string> WeldedOnlyDoors { get; init; } = new();
	public List<string> OnlyAllowedZeds { get; init; } = new();
	public List<string> DisallowedZeds { get; init; } = new();
	public List<int> DisabledWaveNums { get; init; } = new();
	public UVec3 PrePivot { get; init; }
	public UVec3 MainScale { get; init; } = new( 1f, 1f, 1f );
	public UVec3 PostScale { get; init; } = new( 1f, 1f, 1f );
}

public sealed class UnrealLightActor
{
	public int ExportObjectRef { get; init; }
	public string Name { get; init; }
	public string ClassName { get; init; }
	public UVec3 Location { get; init; }
	public URotator Rotation { get; init; }
	public byte Hue { get; init; }
	public byte Saturation { get; init; }
	public float Brightness { get; init; }
	public float Radius { get; init; }
	public bool IsSunlight { get; init; }
	public bool IsDynamicLight { get; init; }
	public byte LightType { get; init; }
	public byte LightEffect { get; init; }
	public byte LightCone { get; init; }
	public string TriggerMode { get; init; }
	public string Tag { get; init; }
	public float ChangeTime { get; init; }
	public bool DelayFullOn { get; init; }
	public bool InitiallyOn { get; init; }
	public bool IsSpotlight => LightEffect is 8 or 12;
	public int RegionZoneRef { get; init; }
	public byte RegionZoneNumber { get; init; }
}

public sealed class UnrealPlayerStart
{
	public bool Enabled { get; init; } = true;
	public string Tag { get; init; }
	public string Event { get; init; }
	public string Name { get; init; }
	public UVec3 Location { get; init; }
	public URotator Rotation { get; init; }
	public int RegionZoneRef { get; init; }
}

public sealed class UnrealTerrainLayer
{
	public UnrealObjectRef TextureRef { get; init; }
	public UnrealObjectRef AlphaMapRef { get; init; }
	public float UScale { get; init; } = 1f;
	public float VScale { get; init; } = 1f;
	public float UPan { get; init; }
	public float VPan { get; init; }
	public float TextureRotation { get; init; }
	public URotator LayerRotation { get; init; }
	/// <summary>Columns of the UE row-vector matrix producing U and V from a world position in UU.</summary>
	public (UPlane U, UPlane V)? TerrainMatrix { get; init; }

	public (UPlane U, UPlane V) GetWorldToUv( UVec3 scale, UVec3 gridOrigin )
	{
		if ( TerrainMatrix is { } matrix ) return matrix;

		float sx = scale.X == 0f ? 1f : scale.X;
		float sy = scale.Y == 0f ? 1f : scale.Y;
		float us = UScale == 0f ? 1f : UScale;
		float vs = VScale == 0f ? 1f : VScale;
		// UE2 indexes its 16384-entry sine table with the high 14 rotator bits.
		const float radians = 2f * MathF.PI / 65536f;
		var (sl, cl) = MathF.SinCos( (LayerRotation.Yaw & 0xfffc) * radians );
		var (st, ct) = MathF.SinCos( ((int)TextureRotation & 0xfffc) * radians );

		// UE rotates the projection axes by LayerRotation, and the texture axes in the
		// opposite direction. The heightmap origin contributes to pan before texture rotation.
		float panX = -gridOrigin.X / sx - UPan * us;
		float panY = -gridOrigin.Y / sy - VPan * vs;
		return (
			new UPlane( (cl * ct / sx + sl * st / sy) / us, (-sl * ct / sx + cl * st / sy) / us, 0, (panX * ct + panY * st) / us ),
			new UPlane( (-cl * st / sx + sl * ct / sy) / vs, (sl * st / sx + cl * ct / sy) / vs, 0, (-panX * st + panY * ct) / vs )
		);
	}
}

public sealed class UnrealTerrainDecoLayer
{
	public bool ShowOnTerrain { get; init; } = true;
	public UnrealObjectRef StaticMeshRef { get; init; }
	public UnrealObjectRef DensityMapRef { get; init; }
	public UnrealObjectRef ScaleMapRef { get; init; }
	public UnrealObjectRef ColorMapRef { get; init; }
	public UVec3 ScaleMin { get; init; } = new( 1f, 1f, 1f );
	public UVec3 ScaleMax { get; init; } = new( 1f, 1f, 1f );
	public float DensityMin { get; init; } = 1f;
	public float DensityMax { get; init; } = 1f;
	public float FadeoutMin { get; init; }
	public float FadeoutMax { get; init; }
	public int MaxPerQuad { get; init; } = 1;
	public int Seed { get; init; }
	public bool AlignToTerrain { get; init; }
	public bool ShowOnInvisibleTerrain { get; init; }
	public bool DisregardTerrainLighting { get; init; }
	public bool RandomYaw { get; init; }
}

public sealed class UnrealTerrainActor
{
	public string Name { get; init; }
	public UVec3 Location { get; init; }
	public UVec3 TerrainScale { get; init; } = new( 64f, 64f, 64f );
	public bool Inverted { get; init; }
	public float DecoLayerOffset { get; init; }
	public UnrealObjectRef HeightmapRef { get; init; }
	public List<UnrealTerrainLayer> Layers { get; init; } = new();
	public List<UnrealTerrainDecoLayer> DecoLayers { get; init; } = new();
	public int[] QuadVisibilityBitmap { get; init; } = Array.Empty<int>();
	public int[] EdgeTurnBitmap { get; init; } = Array.Empty<int>();
	public UVec3[] SerializedVertices { get; init; } = Array.Empty<UVec3>();
	public UColor[] VertexColors { get; init; } = Array.Empty<UColor>();
}

public sealed class UnrealZoneFog
{
	public string Name { get; init; }
	public int ExportObjectRef { get; init; }
	public byte RegionZoneNumber { get; init; }
	public bool IsLevelInfo { get; init; }
	public bool HasDistanceFog { get; init; }
	public bool ClearToFogColor { get; init; }
	public UColor FogColor { get; init; }
	public float FogStart { get; init; }
	public float FogEnd { get; init; }
	public byte AmbientHue { get; init; }
	public byte AmbientSaturation { get; init; }
	public byte AmbientBrightness { get; init; }
}

public sealed class UnrealSkyZone
{
	public string Name { get; init; }
	public int ExportObjectRef { get; init; }
	public byte ZoneNumber { get; init; }
	public UVec3 Location { get; init; }
	public URotator Rotation { get; init; }
	public UnrealZoneFog Fog { get; init; }
}

public readonly record struct UnrealSoundEmitter( UnrealObjectRef Sound, float Interval, float Variance );

public sealed class UnrealAmbientSoundActor
{
	public List<UnrealSoundEmitter> Emitters { get; init; } = new();
	public string Name { get; init; }
	public UnrealObjectRef SoundRef { get; init; }
	public UVec3 Location { get; init; }
	public byte SoundVolume { get; init; } = 128;
	public float SoundRadius { get; init; } = 64f;
	public byte SoundPitch { get; init; } = 64;
	public bool FullVolume { get; init; }
	public int RegionZoneRef { get; init; }
	public byte RegionZoneNumber { get; init; }
}

public readonly record struct UnrealColorScalePoint( float RelativeTime, UColor Color );
public readonly record struct UnrealSizeScalePoint( float RelativeTime, float RelativeSize );
public readonly record struct UnrealBeamEndPoint( string ActorTag, UVec3 OffsetMin, UVec3 OffsetMax, float Weight );

public sealed class UnrealSubEmitter
{
	public string ClassName { get; init; }
	public UnrealObjectRef TextureRef { get; init; }
	public UnrealObjectRef StaticMeshRef { get; init; }
	public int DrawStyle { get; init; } = 3;
	public int MaxParticles { get; init; } = 10;
	public int USubdivisions { get; init; } = 1;
	public int VSubdivisions { get; init; } = 1;
	public bool UseRandomSubdivision { get; init; }
	public bool BlendBetweenSubdivisions { get; init; }
	public bool FadeIn { get; init; }
	public float FadeInEndTime { get; init; }
	public bool FadeOut { get; init; }
	public float FadeOutStartTime { get; init; }
	public float Opacity { get; init; } = 1f;
	public bool SpinParticles { get; init; }
	public float StartSpinMin { get; init; }
	public float StartSpinMax { get; init; }
	public float SpinsPerSecondMin { get; init; }
	public float SpinsPerSecondMax { get; init; }
	public UVec3 StartSpin3DMin { get; init; }
	public UVec3 StartSpin3DMax { get; init; }
	public UVec3 SpinsPerSecond3DMin { get; init; }
	public UVec3 SpinsPerSecond3DMax { get; init; }
	public bool Disabled { get; init; }
	public UVec3 Acceleration { get; init; }
	public float LifetimeMin { get; init; } = 4f;
	public float LifetimeMax { get; init; } = 4f;
	public bool UniformSize { get; init; }
	public UVec3 StartSizeMin { get; init; } = new( 100f, 100f, 100f );
	public UVec3 StartSizeMax { get; init; } = new( 100f, 100f, 100f );
	public UVec3 StartVelocityMin { get; init; }
	public UVec3 StartVelocityMax { get; init; }
	public int StartLocationShape { get; init; }
	public UVec3 StartLocationMin { get; init; }
	public UVec3 StartLocationMax { get; init; }
	public float SphereRadiusMin { get; init; }
	public float SphereRadiusMax { get; init; }
	public bool UseColorScale { get; init; }
	public List<UnrealColorScalePoint> ColorScale { get; init; } = new();
	public bool UseSizeScale { get; init; }
	public bool UseRegularSizeScale { get; init; } = true;
	public List<UnrealSizeScalePoint> SizeScale { get; init; } = new();
	public int CoordinateSystem { get; init; }
	public bool AutomaticInitialSpawning { get; init; } = true;
	public float InitialParticlesPerSecond { get; init; }
	public float ParticlesPerSecond { get; init; }
	public bool RespawnDeadParticles { get; init; } = true;
	public float InitialDelayMin { get; init; }
	public float InitialDelayMax { get; init; }
	public float RelativeWarmupTime { get; init; }
	public float WarmupTicksPerSecond { get; init; }
	public bool UseParticleColor { get; init; }
	public UVec3 StartLocationOffset { get; init; }
	public int BeamEndPointMode { get; init; }
	public float BeamDistanceMin { get; init; }
	public float BeamDistanceMax { get; init; }
	public float BeamTextureUScale { get; init; } = 1f;
	public float BeamTextureVScale { get; init; } = 1f;
	public int BeamSheets { get; init; }
	public List<UnrealBeamEndPoint> BeamEndPoints { get; init; } = new();
	public int BeamNoisePoints { get; init; }
	public UVec3 BeamNoiseMin { get; init; }
	public UVec3 BeamNoiseMax { get; init; }
	public int UseDirectionAs { get; init; }
	public UVec3 ProjectionNormal { get; init; } = new( 0f, 0f, 1f );
	public bool UseCollision { get; init; }
	public bool UseMaxCollisions { get; init; }
	public float MaxCollisionsMin { get; init; }
	public float MaxCollisionsMax { get; init; }
	public UVec3 DampingFactorMin { get; init; } = new( 1f, 1f, 1f );
	public UVec3 DampingFactorMax { get; init; } = new( 1f, 1f, 1f );
	public bool DampRotation { get; init; }
	public UVec3 RotationDampingFactorMin { get; init; } = new( 1f, 1f, 1f );
	public UVec3 RotationDampingFactorMax { get; init; } = new( 1f, 1f, 1f );
}

public sealed class UnrealEmitterActor
{
	public string Name { get; init; }
	public string ClassName { get; init; }
	public string Tag { get; init; }
	public string Event { get; init; }
	public string Group { get; init; }
	public UVec3 Location { get; init; }
	public URotator Rotation { get; init; }
	public float DrawScale { get; init; } = 1f;
	public UVec3 DrawScale3D { get; init; } = new( 1f, 1f, 1f );
	public bool AutoDestroy { get; init; }
	public bool AutoReset { get; init; }
	public float CullDistance { get; init; }
	public int RegionZoneRef { get; init; }
	public byte RegionZoneNumber { get; init; }
	public List<UnrealSubEmitter> SubEmitters { get; init; } = new();
}

public sealed class UnrealProjectorActor
{
	public string Name { get; init; }
	public string ClassName { get; init; }
	public string Tag { get; init; }
	public string Event { get; init; }
	public string Group { get; init; }
	public UVec3 Location { get; init; }
	public URotator Rotation { get; init; }
	public UnrealObjectRef ProjTextureRef { get; init; }
	public int Fov { get; init; }
	public int MaxTraceDistance { get; init; } = 1000;
	public float DrawScale { get; init; } = 1f;
	public int MaterialBlendingOp { get; init; }
	public int FrameBufferBlendingOp { get; init; } = 1;
	public bool ProjectBsp { get; init; } = true;
	public bool ProjectTerrain { get; init; } = true;
	public bool ProjectStaticMesh { get; init; } = true;
	public bool ProjectActors { get; init; } = true;
	public bool ProjectOnUnlit { get; init; }
	public bool ProjectOnBackfaces { get; init; }
	public bool ProjectOnParallelBsp { get; init; }
	public bool Gradient { get; init; }
	public bool IsBloodSplatter { get; init; }
	public string ProjectTag { get; init; }
	public bool LevelArt { get; init; }
	public float CullDistance { get; init; }
	public int RegionZoneRef { get; init; }
	public byte RegionZoneNumber { get; init; }
}

public sealed class UnrealLevelData
{
	public UnrealBspModel WorldBsp { get; init; }
	public List<UnrealStaticMeshPlacement> StaticMeshes { get; init; } = new();
	public List<UnrealBrushVolume> BlockingVolumes { get; init; } = new();
	public List<UnrealBrushVolume> GameplayVolumes { get; init; } = new();
	public Dictionary<string, List<UnrealCheckpointSource>> CheckpointSources { get; init; } = new( StringComparer.OrdinalIgnoreCase );
	public List<UnrealMapActor> PointActors { get; init; } = new();
	public UnrealMapActor LevelMusic { get; init; }
	public List<UnrealLightActor> Lights { get; init; } = new();
	public List<UnrealPlayerStart> PlayerStarts { get; init; } = new();
	public List<UnrealTerrainActor> Terrains { get; init; } = new();
	public List<UnrealAmbientSoundActor> AmbientSounds { get; init; } = new();
	public List<UnrealEmitterActor> Emitters { get; init; } = new();
	public Dictionary<string, List<UVec3>> BeamTargets { get; init; } = new( StringComparer.OrdinalIgnoreCase );
	public List<UnrealProjectorActor> Projectors { get; init; } = new();
	public UnrealZoneFog Fog { get; init; }
	public List<UnrealZoneFog> ZoneFogs { get; init; } = new();
	public UnrealSkyZone SkyZone { get; init; }
}

/// <summary>
/// Parses UE2.5 level packages (Killing Floor 1 .rom):
/// world BSP, StaticMeshActors, Movers (doors/glass), BlockingVolumes, TerrainInfo, Lights, PlayerStarts, and Fog.
/// </summary>
public static class UnrealLevel
{
	/// <summary>
	/// Reads the actors a level places, importing the classes the game's table lists.
	/// </summary>
	public static UnrealLevelData Read( UnrealPackage pkg, UnrealActorTable table, Func<UnrealObjectRef, UnrealObjectRef> resolveSuper = null,
		Func<UnrealObjectRef, UnrealObjectRef> resolveClass = null )
	{
		var (worldModelExport, actorIndices) = ReadLevelReferences( pkg );
		UnrealBspModel worldBsp = worldModelExport != null ? ReadBspModel( pkg, worldModelExport, includeLighting: true ) : null;

		var staticMeshes = new List<UnrealStaticMeshPlacement>();
		var blockingVolumes = new List<UnrealBrushVolume>();
		var gameplayVolumes = new List<UnrealBrushVolume>();
		var pointActors = new List<UnrealMapActor>();
		UnrealMapActor levelMusic = null;
		var lights = new List<UnrealLightActor>();
		var playerStarts = new List<UnrealPlayerStart>();
		var terrains = new List<UnrealTerrainActor>();
		var ambientSounds = new List<UnrealAmbientSoundActor>();
		var emitters = new List<UnrealEmitterActor>();
		var beamTargets = new Dictionary<string, List<UVec3>>( StringComparer.OrdinalIgnoreCase );
		var projectors = new List<UnrealProjectorActor>();
		var zoneFogs = new List<UnrealZoneFog>();
		UnrealSkyZone skyZone = null;

		// The export table also owns resources and actors removed from the level in UnrealEd.
		var actors = actorIndices?.Select( i => pkg.Exports[i] ) ?? pkg.Exports;
		var classes = new Dictionary<int, UnrealActorClass>();
		var templates = new Dictionary<UnrealExport, List<UnrealProperty>>();
		foreach ( var exp in actors )
		{
			try
			{
				if ( !classes.TryGetValue( exp.ClassIndex, out var cls ) )
					classes[exp.ClassIndex] = cls = UnrealActorClass.Resolve( table, pkg.ResolveRef( exp.ClassIndex ), exp.ClassName, resolveSuper, resolveClass, templates );
				if ( cls.Kind == null && actorIndices == null ) continue;
				var (actor, reader) = ReadMapActor( pkg, exp );
				var beamTag = actor.Properties.GetString( "Tag" );
				if ( !string.IsNullOrEmpty( beamTag ) && !beamTag.Equals( exp.ClassName, StringComparison.OrdinalIgnoreCase ) && !beamTag.Equals( "None", StringComparison.OrdinalIgnoreCase ) )
				{
					if ( !beamTargets.TryGetValue( beamTag, out var positions ) )
						beamTargets[beamTag] = positions = new();
					positions.Add( actor.Location );
				}
				if ( cls.Kind == null ) continue;
				actor = actor with { Spec = cls.Spec, SceneTag = cls.Spec?.Tag, Export = exp };
				cls.ApplyDefaults( actor.Properties );
				var scriptTag = actor.Properties.GetString( "AIScriptTag" );
				if ( !string.IsNullOrEmpty( scriptTag ) && !scriptTag.Equals( "None", StringComparison.OrdinalIgnoreCase ) )
				{
					var pawnClass = pkg.ResolveRef( exp.ClassIndex );
					pointActors.Add( actor with { Spec = null, SceneTag = null, ScriptPawnClass = pawnClass.PackageName + "." + pawnClass.ObjectName } );
				}
				if ( ReadAmbientSoundActor( pkg, exp, reader, actor.Properties ) is { } sound ) ambientSounds.Add( sound );
				if ( cls.Role is { } role )
				{
					if ( ReadBrushVolume( pkg, reader, actor, role ) is { } volume )
						(role.Blocks ? blockingVolumes : gameplayVolumes).Add( volume );
					continue;
				}
				switch ( cls.Spec?.Kind )
				{
					case UnrealActorKind.Actor:
					case UnrealActorKind.StaticMesh:
					case UnrealActorKind.Decoration:
					case UnrealActorKind.Mover:
					case UnrealActorKind.WeldableDoor:
					case UnrealActorKind.TraderDoor:
					case UnrealActorKind.Destructible:
					case UnrealActorKind.Glass:
					{
						var sm = ReadStaticMeshActor( pkg, exp, reader, actor, cls );
						if ( sm != null ) staticMeshes.Add( sm );
						break;
					}

					case UnrealActorKind.Marker:
					case UnrealActorKind.UseTrigger:
					case UnrealActorKind.DirectionPointer:
					case UnrealActorKind.MusicTrigger:
					case UnrealActorKind.Pickup:
						pointActors.Add( actor );
						break;

					case UnrealActorKind.Teleporter:
						pointActors.Add( actor with { Spec = cls.Spec } );
						break;

					case UnrealActorKind.Light:
					{
						var light = ReadLightActor( pkg, exp, actor.Properties, cls.Spec.ClassName == "TriggerLight" );
						if ( light != null ) lights.Add( light );
						break;
					}

					case UnrealActorKind.PlayerStart:
					{
						var ps = ReadPlayerStart( exp, actor.Properties );
						if ( ps != null ) playerStarts.Add( ps );
						break;
					}

					case UnrealActorKind.Terrain:
					{
						var terrain = ReadTerrainActor( pkg, exp, reader, actor.Properties );
						if ( terrain != null ) terrains.Add( terrain );
						break;
					}

					case UnrealActorKind.Zone:
					{
						if ( exp.ClassName.Equals( "LevelInfo", StringComparison.OrdinalIgnoreCase ) && !string.IsNullOrWhiteSpace( actor.Properties.GetString( "Song" ) ) )
							levelMusic = actor;
						zoneFogs.Add( ParseZoneFog( exp, actor.Properties ) );
						break;
					}

					case UnrealActorKind.SkyZone:
					{
						skyZone ??= ReadSkyZone( exp, actor.Properties );
						break;
					}

					case UnrealActorKind.Emitter:
					{
						var em = ReadEmitterActor( pkg, exp, reader, actor.Properties );
						if ( em != null ) emitters.Add( em );
						break;
					}

					case UnrealActorKind.Projector:
					case UnrealActorKind.BloodSplatter:
					{
						var proj = ReadProjectorActor( pkg, exp, actor.Properties, actor.Spec?.Kind == UnrealActorKind.BloodSplatter );
						if ( proj != null ) projectors.Add( proj );
						break;
					}

				}
			}
			catch ( Exception ex )
			{
				Log.Warning( $"Skipping unreadable actor {pkg.PackageName}.{exp.FullName} ({exp.ClassName}): {ex.Message}" );
			}
		}

		var fog = SelectMainFog( zoneFogs, playerStarts );

		return new UnrealLevelData
		{
			WorldBsp = worldBsp,
			StaticMeshes = staticMeshes,
			BlockingVolumes = blockingVolumes,
			GameplayVolumes = gameplayVolumes,
			CheckpointSources = UnrealCheckpointSources.Read( pkg, gameplayVolumes, actors ),
			PointActors = pointActors,
			LevelMusic = levelMusic,
			Lights = lights,
			PlayerStarts = playerStarts,
			Terrains = terrains,
			AmbientSounds = ambientSounds,
			Emitters = emitters,
			BeamTargets = beamTargets,
			Projectors = projectors,
			Fog = fog,
			ZoneFogs = zoneFogs,
			SkyZone = skyZone
		};
	}

	/// <summary>
	/// Fast metadata-only lookup for a map's LevelSummary/LevelInfo Title string.
	/// </summary>
	public static string ReadMapTitle( UnrealPackage pkg )
	{
		foreach ( var exp in pkg.Exports )
		{
			if ( !exp.ClassName.Equals( "LevelSummary", StringComparison.OrdinalIgnoreCase )
				&& !exp.ClassName.Equals( "LevelInfo", StringComparison.OrdinalIgnoreCase ) )
				continue;

			try
			{
				var r = pkg.CreateExportReader( exp, maxBytes: 8192 );
				var props = pkg.ReadObjectHeader( r, exp );
				var title = props.GetString( "Title" );
				if ( !string.IsNullOrWhiteSpace( title ) && !title.Equals( "Untitled", StringComparison.OrdinalIgnoreCase ) )
					return title.Trim();
			}
			catch ( Exception ex )
			{
				Log.Warning( $"Failed reading map title for {pkg.PackageName}.{exp.FullName}: {ex.Message}" );
			}
		}
		return null;
	}

	/// <summary>
	/// Fast metadata-only lookup for a map's LevelInfo/LevelSummary Screenshot material or texture.
	/// </summary>
	public static UnrealObjectRef ReadScreenshotRef( UnrealPackage pkg )
	{
		foreach ( var exp in pkg.Exports )
		{
			if ( !exp.ClassName.Equals( "LevelInfo", StringComparison.OrdinalIgnoreCase )
				&& !exp.ClassName.Equals( "LevelSummary", StringComparison.OrdinalIgnoreCase ) )
				continue;

			var r = pkg.CreateExportReader( exp );
			var props = pkg.ReadObjectHeader( r, exp );
			var sp = props.Find( "Screenshot" );
			if ( sp != null && sp.IntValue != 0 )
			{
				var resolved = pkg.ResolveRef( sp.IntValue );
				if ( !resolved.IsNull )
					return resolved;
			}
		}

		var fallbackTex = pkg.Exports.FirstOrDefault( e =>
			e.ClassName.Equals( "Texture", StringComparison.OrdinalIgnoreCase )
			&& (e.ObjectName.Contains( "Screenshot", StringComparison.OrdinalIgnoreCase )
				|| e.ObjectName.Contains( "Preview", StringComparison.OrdinalIgnoreCase )) );

		if ( fallbackTex != null )
			return new UnrealObjectRef( pkg.PackageName, fallbackTex.FullName, fallbackTex.ObjectName, fallbackTex.ClassName, true, fallbackTex, pkg );

		return default;
	}

	static UnrealZoneFog SelectMainFog( List<UnrealZoneFog> zones, List<UnrealPlayerStart> starts )
	{
		if ( zones.Count == 0 ) return null;

		var byRef = new Dictionary<int, UnrealZoneFog>( zones.Count );
		foreach ( var z in zones )
			byRef[z.ExportObjectRef] = z;

		// 1. Prefer the most common ZoneInfo containing PlayerStarts (the playable outdoor/spawn zone)
		if ( starts.Count > 0 )
		{
			var spawnZoneCounts = new Dictionary<int, int>();
			foreach ( var ps in starts )
			{
				if ( ps.Enabled && ps.RegionZoneRef > 0 && byRef.ContainsKey( ps.RegionZoneRef ) )
					spawnZoneCounts[ps.RegionZoneRef] = spawnZoneCounts.GetValueOrDefault( ps.RegionZoneRef ) + 1;
			}

			UnrealZoneFog bestSpawnFog = null;
			int bestFogCount = -1;
			UnrealZoneFog bestSpawnAny = null;
			int bestAnyCount = -1;

			foreach ( var (zoneRef, count) in spawnZoneCounts )
			{
				var z = byRef[zoneRef];
				if ( z.HasDistanceFog && count > bestFogCount )
				{
					bestFogCount = count;
					bestSpawnFog = z;
				}
				if ( count > bestAnyCount )
				{
					bestAnyCount = count;
					bestSpawnAny = z;
				}
			}

			if ( bestSpawnFog != null ) return bestSpawnFog;
			if ( bestSpawnAny != null ) return bestSpawnAny;
		}

		// 2. Fallback to LevelInfo with distance fog, then any ZoneInfo with distance fog, then LevelInfo/first zone
		return zones.FirstOrDefault( z => z.IsLevelInfo && z.HasDistanceFog )
			?? zones.FirstOrDefault( z => z.HasDistanceFog )
			?? zones.FirstOrDefault( z => z.IsLevelInfo )
			?? zones[0];
	}

	static (int ZoneRef, byte ZoneNumber) ReadActorRegion( List<UnrealProperty> props )
	{
		var reg = props.Find( "Region" )?.StructProperties;
		if ( reg == null ) return (0, 0);
		int zoneRef = reg.GetInt( "Zone", 0 );
		byte zoneNum = (byte)reg.GetInt( "ZoneNumber", 0 );
		return (zoneRef, zoneNum);
	}

	static (UnrealExport WorldModelExport, HashSet<int> ActorIndices) ReadLevelReferences( UnrealPackage pkg )
	{
		HashSet<int> actorIndices = null;
		var lvl = pkg.Exports.FirstOrDefault( e => e.ClassName.Equals( "Level", StringComparison.OrdinalIgnoreCase ) );
		if ( lvl != null )
		{
			try
			{
				var r = pkg.CreateExportReader( lvl );
				_ = pkg.ReadObjectHeader( r, lvl );
				int dbNum = r.ReadInt32();
				int dbMax = r.ReadInt32();
				if ( dbNum >= 0 && dbNum <= dbMax && dbNum <= r.Remaining )
				{
					var members = new HashSet<int>();
					for ( int i = 0; i < dbNum; i++ )
					{
						int actorRef = r.ReadCompactIndex();
						if ( actorRef > 0 && actorRef <= pkg.Exports.Length )
							members.Add( actorRef - 1 );
					}
					actorIndices = members;

					_ = r.ReadFString();
					_ = r.ReadFString();
					_ = r.ReadFString();
					_ = r.ReadFString();
					int opCount = r.ReadCheckedCount( 1, 256 );
					for ( int i = 0; i < opCount; i++ ) _ = r.ReadFString();
					_ = r.ReadInt32();
					_ = r.ReadInt32();

					int modelRef = r.ReadCompactIndex();
					var resolved = pkg.ResolveRef( modelRef );
					if ( resolved.IsLocal && resolved.LocalExport != null && resolved.LocalExport.ClassName.Equals( "Model", StringComparison.OrdinalIgnoreCase ) )
						return (resolved.LocalExport, actorIndices);
				}
			}
			catch ( Exception ex )
			{
				Log.Warning( $"Failed reading level references for {pkg.PackageName}.{lvl.FullName}: {ex.Message}" );
			}
		}

		UnrealExport best = null;
		foreach ( var e in pkg.Exports )
		{
			if ( e.ClassName.Equals( "Model", StringComparison.OrdinalIgnoreCase ) && (best == null || e.SerialSize > best.SerialSize) )
				best = e;
		}
		return (best, actorIndices);
	}

	public static UnrealBspModel ReadBspModel( UnrealPackage pkg, UnrealExport export, bool includeLighting = false )
	{
		var r = pkg.CreateExportReader( export );
		_ = pkg.ReadObjectHeader( r, export );

		_ = r.ReadBox();
		_ = r.ReadSphere();

		// Vectors (12 bytes each)
		int vecCount = r.ReadCheckedCount( 12, 500_000 );
		var vectors = new UVec3[vecCount];
		for ( int i = 0; i < vecCount; i++ )
			vectors[i] = r.ReadVec3();

		// Points (12 bytes each)
		int ptCount = r.ReadCheckedCount( 12, 500_000 );
		var points = new UVec3[ptCount];
		for ( int i = 0; i < ptCount; i++ )
			points[i] = r.ReadVec3();

		// Nodes (FBspNode: minimum 71 bytes each)
		int nodeCount = r.ReadCheckedCount( 71, 250_000 );
		var nodes = new BspNode[nodeCount];
		for ( int i = 0; i < nodeCount; i++ )
		{
			var plane = r.ReadPlane();
			_ = r.ReadUInt64();
			byte nodeFlags = r.ReadByte();
			int iVertPool = r.ReadCompactIndex();
			int iSurf = r.ReadCompactIndex();
			int back = r.ReadCompactIndex();
			int front = r.ReadCompactIndex();
			_ = r.ReadCompactIndex(); // iPlane
			_ = r.ReadCompactIndex(); // iCollisionBound
			_ = r.ReadCompactIndex(); // iRenderBound
			_ = r.ReadVec3();         // ExclusiveSphereBound center
			_ = r.ReadFloat();        // ExclusiveSphereBound radius
			byte iZone0 = r.ReadByte();         // iZone[0]
			byte iZone1 = r.ReadByte();         // iZone[1]
			byte numVerts = r.ReadByte();
			_ = r.ReadInt32();        // iLeaf[0]
			_ = r.ReadInt32();        // iLeaf[1]
			int iSection = r.ReadInt32();
			int iFirstVertex = r.ReadInt32();
			int iLightMap = r.ReadInt32();

			nodes[i] = new BspNode( plane, nodeFlags, iVertPool, iSurf, numVerts, iZone0, iZone1, back, front, iSection, iFirstVertex, iLightMap );
		}

		// Surfs (FBspSurf: minimum 31 bytes each)
		int surfCount = r.ReadCheckedCount( 31, 250_000 );
		var surfs = new BspSurf[surfCount];
		for ( int i = 0; i < surfCount; i++ )
		{
			var matRef = pkg.ResolveRef( r.ReadCompactIndex() );
			var polyFlags = (UnrealPolyFlags)r.ReadUInt32();
			int pBase = r.ReadCompactIndex();
			int vNormal = r.ReadCompactIndex();
			int vTexU = r.ReadCompactIndex();
			int vTexV = r.ReadCompactIndex();
			_ = r.ReadCompactIndex(); // Actor (ABrush*)
			_ = r.ReadCompactIndex(); // iBrushPoly
			var plane = r.ReadPlane();
			_ = r.ReadFloat();        // LightMapScale

			surfs[i] = new BspSurf( matRef, polyFlags, pBase, vNormal, vTexU, vTexV, plane );
		}

		// Verts (FVert: minimum 2 bytes each)
		int vertCount = r.Remaining > 0 ? r.ReadCheckedCount( 2, 2_000_000 ) : 0;
		var verts = new BspVert[vertCount];
		for ( int i = 0; i < vertCount; i++ )
		{
			int pVertex = r.ReadCompactIndex();
			int iSide = r.ReadCompactIndex();
			verts[i] = new BspVert( pVertex, iSide );
		}

		int[] zoneActors = Array.Empty<int>();
		BspSection[] sections = Array.Empty<BspSection>();
		BspLightMap[] lightMaps = Array.Empty<BspLightMap>();
		BspLightMapTexture[] lightMapTextures = Array.Empty<BspLightMapTexture>();

		if ( includeLighting && r.Remaining > 8 )
		{
			try
			{
				_ = r.ReadInt32(); // NumSharedSides
				int numZones = r.ReadInt32();
				if ( numZones is >= 0 and <= 64 )
				{
					zoneActors = new int[numZones];
					for ( int i = 0; i < numZones; i++ )
					{
						zoneActors[i] = r.ReadCompactIndex();
						_ = r.ReadUInt64(); // Connectivity
						_ = r.ReadUInt64(); // Visibility
						_ = r.ReadFloat();  // LastRenderTime
					}

					_ = r.ReadCompactIndex(); // Polys
					int boundsCount = r.ReadCheckedCount( 25, 250_000 );
					for ( int i = 0; i < boundsCount; i++ ) _ = r.ReadBox();

					int leafHullCount = r.ReadCheckedCount( 4, 2_000_000 );
					r.Skip( leafHullCount * 4 );

					int leafCount = r.ReadCheckedCount( 11, 250_000 );
					for ( int i = 0; i < leafCount; i++ )
					{
						_ = r.ReadCompactIndex();
						_ = r.ReadCompactIndex();
						_ = r.ReadCompactIndex();
						_ = r.ReadUInt64();
					}

					int lightCount = r.ReadCheckedCount( 1, 1_000_000 );
					for ( int i = 0; i < lightCount; i++ ) _ = r.ReadCompactIndex();

					_ = r.ReadInt32(); // RootOutside
					_ = r.ReadInt32(); // Linked

					int secCount = r.ReadCheckedCount( 13, 200_000 );
					sections = new BspSection[secCount];
					for ( int s = 0; s < secCount; s++ )
					{
						int bvc = r.ReadCheckedCount( 40, 2_000_000 );
						var secVerts = new BspSectionVertex[bvc];
						for ( int v = 0; v < bvc; v++ )
						{
							var pos = r.ReadVec3();
							float u = r.ReadFloat();
							float vCoord = r.ReadFloat();
							float lu = r.ReadFloat();
							float lv = r.ReadFloat();
							var nrm = r.ReadVec3();
							secVerts[v] = new BspSectionVertex( pos, u, vCoord, lu, lv, nrm );
						}
						_ = r.ReadInt32(); // Revision
						var matRef = pkg.ResolveRef( r.ReadCompactIndex() );
						_ = r.ReadInt32(); // NumNodes
						var pFlags = (UnrealPolyFlags)r.ReadUInt32();
						int iLmTex = r.ReadInt32();
						sections[s] = new BspSection
						{
							Vertices = secVerts,
							MaterialRef = matRef,
							PolyFlags = pFlags,
							LightMapTextureIndex = iLmTex
						};
					}

					int lmCount = r.ReadCheckedCount( 100, 250_000 );
					lightMaps = new BspLightMap[lmCount];
					for ( int i = 0; i < lmCount; i++ )
					{
						_ = r.ReadCompactIndex(); // Level
						int iSurf = r.ReadCompactIndex();
						int iTex = r.ReadCompactIndex();
						int ox = r.ReadCompactIndex();
						int oy = r.ReadCompactIndex();
						int sx = r.ReadCompactIndex();
						int sy = r.ReadCompactIndex();
						r.Skip( 64 ); // WorldToLightMap
						var lmBase = r.ReadVec3();
						var lmX = r.ReadVec3();
						var lmY = r.ReadVec3();
						int bmCount = r.ReadCheckedCount( 29, 10_000 );
						var bitmaps = bmCount > 0 ? new BspLightBitmap[bmCount] : Array.Empty<BspLightBitmap>();
						for ( int b = 0; b < bmCount; b++ )
						{
							int lightActor = r.ReadCompactIndex();
							int bitBytes = r.ReadCheckedCount( 1, 262_144 );
							var bits = r.ReadBytes( bitBytes );
							int bSx = r.ReadInt32();
							int bSy = r.ReadInt32();
							int bStride = r.ReadInt32();
							int bMinX = r.ReadInt32();
							int bMinY = r.ReadInt32();
							int bMaxX = r.ReadInt32();
							int bMaxY = r.ReadInt32();
							bitmaps[b] = new BspLightBitmap
							{
								LightActorRef = lightActor,
								Bits = bits,
								SizeX = bSx,
								SizeY = bSy,
								Stride = bStride,
								MinX = bMinX,
								MinY = bMinY,
								MaxX = bMaxX,
								MaxY = bMaxY
							};
						}
						_ = r.ReadCompactIndex(); // Static lightmap index
						_ = r.ReadInt32();        // Revision
						lightMaps[i] = new BspLightMap
						{
							SurfIndex = iSurf,
							TextureIndex = iTex,
							OffsetX = ox,
							OffsetY = oy,
							SizeX = sx,
							SizeY = sy,
							Base = lmBase,
							AxisX = lmX,
							AxisY = lmY,
							Bitmaps = bitmaps
						};
					}

					int lmTexCount = r.ReadCheckedCount( 20, 4096 );
					lightMapTextures = new BspLightMapTexture[lmTexCount];
					for ( int t = 0; t < lmTexCount; t++ )
					{
						_ = r.ReadCompactIndex(); // Level
						int lmIdxCount = r.ReadCheckedCount( 4, 250_000 );
						var lmIndices = new int[lmIdxCount];
						for ( int k = 0; k < lmIdxCount; k++ ) lmIndices[k] = r.ReadInt32();
						r.Skip( 12 ); // CacheId / Revision header
						_ = r.ReadLazySkipOffset();
						int len0 = r.ReadCheckedCount( 1, 16_777_216 );
						var mip0 = len0 > 0 ? r.ReadBytes( len0 ) : Array.Empty<byte>();
						_ = r.ReadLazySkipOffset();
						int len1 = r.ReadCheckedCount( 1, 16_777_216 );
						if ( len1 > 0 ) r.Skip( len1 );
						var fmt = (UnrealTextureFormat)r.ReadByte();
						int w = r.ReadInt32();
						int h = r.ReadInt32();
						_ = r.ReadInt32(); // Revision
						const int MaxLightMapAtlasSide = 4096;
						int atlasW = mip0.Length > 0 ? Math.Clamp( w, 1, MaxLightMapAtlasSide ) : 512;
						int atlasH = mip0.Length > 0 ? Math.Clamp( h, 1, MaxLightMapAtlasSide ) : 512;
						lightMapTextures[t] = new BspLightMapTexture
						{
							Format = fmt,
							Width = atlasW,
							Height = atlasH,
							Mip0Data = mip0,
							LightMapIndices = lmIndices
						};
					}
				}
			}
			catch ( Exception ex )
			{
				Log.Warning( $"Failed reading BSP lighting for {pkg.PackageName}.{export.FullName}: {ex.Message}" );
				sections = Array.Empty<BspSection>();
				lightMaps = Array.Empty<BspLightMap>();
				lightMapTextures = Array.Empty<BspLightMapTexture>();
			}
		}

		return new UnrealBspModel
		{
			Vectors = vectors,
			Points = points,
			Nodes = nodes,
			Surfs = surfs,
			Verts = verts,
			ZoneActors = zoneActors,
			Sections = sections,
			LightMaps = lightMaps,
			LightMapTextures = lightMapTextures
		};
	}

	static UnrealStaticMeshPlacement ReadStaticMeshActor( UnrealPackage pkg, UnrealExport exp, UnrealReader reader, UnrealMapActor actor, UnrealActorClass type )
	{
		var props = actor.Properties;
		var kind = type.Spec.Kind;
		bool interactive = type.Spec.IsInteractive;
		// Bare actors and decorations do not collide unless the map says so.
		bool solid = kind is not (UnrealActorKind.Actor or UnrealActorKind.Decoration);
		int drawType = props.GetInt( "DrawType", kind == UnrealActorKind.Decoration ? 2 : 8 );
		var mesh = props.Find( drawType == 2 ? "Mesh" : "StaticMesh" );
		var meshRef = (mesh?.SourcePackage ?? pkg).ResolveRef( mesh?.IntValue ?? 0 );
		if ( !interactive && (drawType is not (2 or 8) || meshRef.IsNull) ) return null;

		bool hidden = props.GetBool( "bHidden" );
		// In UE2 StaticMeshActor/Mover defaultproperties: bCollideActors=True, bBlockActors=True
		bool collideActors = props.GetBool( "bCollideActors", solid );
		bool blockActors = props.GetBool( "bBlockActors", solid );

		var loc = props.GetVec3( "Location" );
		var rot = props.GetRotator( "Rotation" );
		var prePivot = props.GetVec3( "PrePivot" );

		// Preserve explicit DrawScale (including 0!), default to 1f only when property is absent
		var dsProp = props.Find( "DrawScale" );
		float drawScale = dsProp != null ? dsProp.FloatValue : 1f;
		var scale3D = props.Find( "DrawScale3D" )?.Vec3Value ?? new UVec3( 1f, 1f, 1f );

		var skinsProp = props.Find( "Skins" );
		UnrealObjectRef[] skins = Array.Empty<UnrealObjectRef>();
		if ( skinsProp != null )
		{
			var owner = skinsProp.SourcePackage ?? pkg;
			var rawRefs = UnrealProperties.ReadObjectRefArray( skinsProp, GetPropertyReader( pkg, reader, skinsProp ) );
			skins = new UnrealObjectRef[rawRefs.Length];
			for ( int i = 0; i < rawRefs.Length; i++ )
				skins[i] = owner.ResolveRef( rawRefs[i] );
		}

		var (regionZoneRef, regionZoneNum) = ReadActorRegion( props );

		UColor[] vertexColors = Array.Empty<UColor>();
		if ( !interactive && drawType == 8 && props.GetBool( "bStaticLighting", true ) )
		{
			var instProp = props.Find( "StaticMeshInstance" );
			if ( instProp != null && instProp.IntValue != 0 )
			{
				var instRef = (instProp.SourcePackage ?? pkg).ResolveRef( instProp.IntValue );
				if ( instRef.IsLocal && instRef.LocalExport != null )
					vertexColors = ReadStaticMeshInstanceColors( instRef.OwnerPackage ?? pkg, instRef.LocalExport );
			}
		}

		return new UnrealStaticMeshPlacement
		{
			Name = exp.ObjectName,
			ClassName = exp.ClassName,
			Tag = actor.Tag,
			GameplayActor = interactive ? actor : null,
			InitialAnimation = props.GetString( "AnimSequence", type.StartupLoop ),
			BlockZeroExtentTraces = props.GetBool( "bBlockZeroExtentTraces", true ),
			BlockNonZeroExtentTraces = props.GetBool( "bBlockNonZeroExtentTraces", true ),
			MeshRef = meshRef,
			Location = loc,
			Rotation = rot,
			PrePivot = prePivot,
			DrawScale = drawScale,
			DrawScale3D = scale3D,
			Hidden = hidden,
			CollideActors = collideActors,
			BlockActors = blockActors,
			Unlit = props.GetBool( "bUnlit" ),
			AmbientGlow = (byte)Math.Clamp( props.GetInt( "AmbientGlow", 0 ), 0, 255 ),
			RegionZoneRef = regionZoneRef,
			RegionZoneNumber = regionZoneNum,
			SkinOverrides = skins,
			VertexColors = vertexColors
		};
	}

	static UColor[] ReadStaticMeshInstanceColors( UnrealPackage pkg, UnrealExport exp )
	{
		try
		{
			var r = pkg.CreateExportReader( exp );
			_ = pkg.ReadObjectHeader( r, exp );
			if ( r.Remaining <= 0 ) return Array.Empty<UColor>();
			int count = r.ReadCheckedCount( 4, 500_000 );
			if ( count <= 0 ) return Array.Empty<UColor>();
			var colors = new UColor[count];
			for ( int i = 0; i < count; i++ )
				colors[i] = r.ReadRgbaColor();
			return colors;
		}
		catch ( Exception ex )
		{
			Log.Warning( $"Failed reading static mesh instance colors for {pkg.PackageName}.{exp.FullName}: {ex.Message}" );
			return Array.Empty<UColor>();
		}
	}

	static (UnrealMapActor Actor, UnrealReader Reader) ReadMapActor( UnrealPackage pkg, UnrealExport exp )
	{
		var r = pkg.CreateExportReader( exp );
		var props = pkg.ReadObjectHeader( r, exp );
		return (new UnrealMapActor( exp.ObjectName, exp.ClassName, props ), r);
	}

	static UnrealReader GetPropertyReader( UnrealPackage pkg, UnrealReader actorReader, UnrealProperty property )
	{
		if ( property?.SourceExport is not { } export ) return actorReader;
		var owner = property.SourcePackage ?? pkg;
		// In-memory readers share the whole package buffer. A header-only reader has just one export's bytes.
		return owner == pkg && pkg.HasInMemoryBuffer ? actorReader : owner.CreateExportReader( export );
	}

	static UnrealBrushVolume ReadBrushVolume( UnrealPackage pkg, UnrealReader reader, UnrealMapActor actor, UnrealVolumeRole role )
	{
		var props = actor.Properties;
		if ( role.Blocks && !role.Toggleable && (!props.GetBool( "bCollideActors", true ) || !props.GetBool( "bBlockActors", true )) )
			return null;

		var brushProp = props.Find( "Brush" );
		if ( brushProp == null || brushProp.IntValue == 0 )
			return null;

		var classes = new List<string>();
		var blocked = props.Find( "BlockedClasses" );
		if ( blocked != null )
		{
			var owner = blocked.SourcePackage ?? pkg;
			foreach ( int index in UnrealProperties.ReadObjectRefArray( blocked, GetPropertyReader( pkg, reader, blocked ) ) )
			{
				var cls = owner.ResolveRef( index );
				if ( !cls.IsNull ) classes.Add( $"{cls.PackageName}.{cls.ObjectPath}" );
			}
		}
		else if ( role.Toggleable )
		{
			classes.Add( "KFMod.KFHumanPawn" );
		}

		List<string> ReadClassNames( string key )
		{
			if ( props.Find( key ) is not { } property ) return [];
			var owner = property.SourcePackage ?? pkg;
			return UnrealProperties.ReadObjectRefArray( property, GetPropertyReader( pkg, reader, property ) )
				.Select( owner.ResolveRef ).Where( cls => !cls.IsNull )
				.Select( cls => cls.PackageName + "." + cls.ObjectPath ).ToList();
		}
		var closed = new List<string>();
		var welded = new List<string>();
		if ( props.Find( "RoomDoorsList" ) is { } doorList )
		{
			var owner = doorList.SourcePackage ?? pkg;
			var r = GetPropertyReader( pkg, reader, doorList );
			foreach ( var entry in UnrealProperties.ReadStructArray( doorList, r, owner ) )
			{
				var door = owner.ResolveRef( entry.GetInt( "DoorActor" ) );
				if ( !door.IsNull ) (entry.GetBool( "bOnlyWhenWelded" ) ? welded : closed).Add( door.ObjectName );
			}
		}
		var brushRef = (brushProp.SourcePackage ?? pkg).ResolveRef( brushProp.IntValue );
		if ( brushRef.IsNull ) return null;

		static UVec3 ExtractScale( List<UnrealProperty> list, string name )
		{
			var p = list.Find( name );
			var inner = p?.StructProperties?.Find( "Scale" );
			return inner != null ? inner.Vec3Value : new UVec3( 1f, 1f, 1f );
		}

		return new UnrealBrushVolume
		{
			Actor = actor,
			Role = role,
			BrushRef = brushRef,
			BlockedClasses = classes,
			ClosedOrWeldedDoors = closed,
			WeldedOnlyDoors = welded,
			OnlyAllowedZeds = ReadClassNames( "OnlyAllowedZeds" ),
			DisallowedZeds = ReadClassNames( "DisallowedZeds" ),
			DisabledWaveNums = props.Find( "DisabledWaveNums" ) is { } waves
				? UnrealProperties.ReadInt32Array( waves, GetPropertyReader( pkg, reader, waves ) ).ToList() : [],
			PrePivot = props.GetVec3( "PrePivot" ),
			MainScale = ExtractScale( props, "MainScale" ),
			PostScale = ExtractScale( props, "PostScale" )
		};
	}

	static UnrealLightActor ReadLightActor( UnrealPackage pkg, UnrealExport exp, List<UnrealProperty> props, bool triggered )
	{
		byte effect = (byte)props.GetInt( "LightEffect", exp.ClassName.Equals( "Spotlight", StringComparison.OrdinalIgnoreCase ) ? 12 : 0 );
		bool isSun = exp.ClassName.Equals( "Sunlight", StringComparison.OrdinalIgnoreCase )
			|| effect == 20;

		var (regionZoneRef, regionZoneNum) = ReadActorRegion( props );

		return new UnrealLightActor
		{
			ExportObjectRef = exp.Index + 1,
			Name = exp.ObjectName,
			ClassName = exp.ClassName,
			Location = props.GetVec3( "Location" ),
			Rotation = props.GetRotator( "Rotation" ),
			Hue = (byte)props.GetInt( "LightHue", 0 ),
			Saturation = (byte)props.GetInt( "LightSaturation", 255 ),
			Brightness = props.GetFloat( "LightBrightness", 64f ),
			Radius = props.GetFloat( "LightRadius", 64f ),
			IsSunlight = isSun,
			IsDynamicLight = props.GetBool( "bDynamicLight" ),
			LightType = (byte)props.GetInt( "LightType", 1 ),
			LightEffect = effect,
			TriggerMode = triggered ? props.GetString( "InitialState" )?.ToLowerInvariant() : null,
			Tag = props.GetString( "Tag", exp.ClassName ),
			InitiallyOn = props.GetBool( "bInitiallyOn" ),
			ChangeTime = props.GetFloat( "ChangeTime" ),
			DelayFullOn = props.GetBool( "bDelayFullOn" ),
			LightCone = (byte)props.GetInt( "LightCone", 128 ),
			RegionZoneRef = regionZoneRef,
			RegionZoneNumber = regionZoneNum
		};
	}

	static UnrealPlayerStart ReadPlayerStart( UnrealExport exp, List<UnrealProperty> props )
	{
		var (regionZoneRef, _) = ReadActorRegion( props );

		return new UnrealPlayerStart
		{
			Enabled = props.GetBool( "bEnabled", true ),
			Tag = props.GetString( "Tag", exp.ClassName ),
			Event = props.GetString( "Event", "" ),
			Name = exp.ObjectName,
			Location = props.GetVec3( "Location" ),
			Rotation = props.GetRotator( "Rotation" ),
			RegionZoneRef = regionZoneRef
		};
	}

	static UnrealTerrainActor ReadTerrainActor( UnrealPackage pkg, UnrealExport exp, UnrealReader r, List<UnrealProperty> props )
	{
		var mapProp = props.Find( "TerrainMap" );
		if ( mapProp == null || mapProp.IntValue == 0 ) return null;

		// UE2 ATerrainInfo evaluates the fixed Layers[32] array in order and stops at the first empty slot
		// (missing array index, null Texture, or null AlphaMap on an overlay layer). Maps such as KF-MountainPass,
		// KF-HillbillyHorror and KF-Stronghold intentionally leave an empty slot before DecoLayer paint masks.
		var layers = new List<UnrealTerrainLayer>();
		int expectedLayerIndex = 0;
		foreach ( var lp in props.FindAll( "Layers" ).OrderBy( p => p.ArrayIndex ) )
		{
			if ( lp.ArrayIndex != expectedLayerIndex ) break;
			if ( lp.StructProperties == null ) break;
			var texProp = lp.StructProperties.Find( "Texture" );
			if ( texProp == null || texProp.IntValue == 0 ) break;
			var alphaProp = lp.StructProperties.Find( "AlphaMap" );
			if ( expectedLayerIndex > 0 && (alphaProp == null || alphaProp.IntValue == 0) ) break;

			var owner = lp.SourcePackage ?? pkg;
			var matrix = lp.StructProperties.Find( "TerrainMatrix" );
			var textureMatrix = lp.StructProperties.Find( "TextureMatrix" );
			var matrixReader = matrix != null || textureMatrix != null ? GetPropertyReader( pkg, r, lp ) : r;
			layers.Add( new UnrealTerrainLayer
			{
				TextureRef = owner.ResolveRef( texProp.IntValue ),
				AlphaMapRef = owner.ResolveRef( alphaProp?.IntValue ?? 0 ),
				UScale = lp.StructProperties.GetFloat( "UScale", 1f ),
				VScale = lp.StructProperties.GetFloat( "VScale", 1f ),
				UPan = lp.StructProperties.GetFloat( "UPan", 0f ),
				VPan = lp.StructProperties.GetFloat( "VPan", 0f ),
				TextureRotation = lp.StructProperties.GetFloat( "TextureRotation" ),
				LayerRotation = lp.StructProperties.GetRotator( "LayerRotation" ),
				TerrainMatrix = ReadTerrainMatrix( owner, matrixReader, matrix )
					?? ReadTerrainMatrix( owner, matrixReader, textureMatrix )
			} );
			expectedLayerIndex++;
		}

		var decoLayers = new List<UnrealTerrainDecoLayer>();
		var decoProp = props.Find( "DecoLayers" );
		if ( decoProp != null && decoProp.RawSize > 0 )
		{
			var decoOwner = decoProp.SourcePackage ?? pkg;
			var decoReader = GetPropertyReader( pkg, r, decoProp );
			foreach ( var dp in UnrealProperties.ReadStructArray( decoProp, decoReader, decoOwner ) )
			{
				var meshProp = dp.Find( "StaticMesh" );
				var densityProp = dp.Find( "DensityMap" );
				var scaleMapProp = dp.Find( "ScaleMap" );
				var colorMapProp = dp.Find( "ColorMap" );
				var (scaleMin, scaleMax) = ReadRangeVector( dp.Find( "ScaleMultiplier" ), decoReader, decoOwner,
					new UVec3( 1f, 1f, 1f ), new UVec3( 1f, 1f, 1f ) );
				var (densMin, densMax) = ReadRange( dp.Find( "DensityMultiplier" ), decoReader, decoOwner, 1f, 1f );
				var (fadeMin, fadeMax) = ReadRange( dp.Find( "FadeoutRadius" ), decoReader, decoOwner, 0f, 0f );
				decoLayers.Add( new UnrealTerrainDecoLayer
				{
					ShowOnTerrain = dp.GetInt( "ShowOnTerrain", 1 ) != 0,
					StaticMeshRef = meshProp != null && meshProp.IntValue != 0 ? decoOwner.ResolveRef( meshProp.IntValue ) : default,
					DensityMapRef = densityProp != null && densityProp.IntValue != 0 ? decoOwner.ResolveRef( densityProp.IntValue ) : default,
					ScaleMapRef = scaleMapProp != null && scaleMapProp.IntValue != 0 ? decoOwner.ResolveRef( scaleMapProp.IntValue ) : default,
					ColorMapRef = colorMapProp != null && colorMapProp.IntValue != 0 ? decoOwner.ResolveRef( colorMapProp.IntValue ) : default,
					ScaleMin = scaleMin,
					ScaleMax = scaleMax,
					DensityMin = densMin,
					DensityMax = densMax,
					FadeoutMin = fadeMin,
					FadeoutMax = fadeMax,
					MaxPerQuad = dp.GetInt( "MaxPerQuad", 1 ),
					Seed = dp.GetInt( "Seed", 0 ),
					AlignToTerrain = dp.GetInt( "AlignToTerrain", 0 ) != 0,
					ShowOnInvisibleTerrain = dp.GetInt( "ShowOnInvisibleTerrain", 0 ) != 0,
					DisregardTerrainLighting = dp.GetInt( "DisregardTerrainLighting", 0 ) != 0,
					RandomYaw = dp.GetInt( "RandomYaw", 0 ) != 0
				} );
			}
		}

		var quadVisProp = props.Find( "QuadVisibilityBitmap" );
		var edgeTurnProp = props.Find( "EdgeTurnBitmap" );
		var quadVis = UnrealProperties.ReadInt32Array( quadVisProp, GetPropertyReader( pkg, r, quadVisProp ) );
		var edgeTurn = UnrealProperties.ReadInt32Array( edgeTurnProp, GetPropertyReader( pkg, r, edgeTurnProp ) );

		// Read ATerrainInfo native tail: Sectors, Vertices, SectorsX/Y, FaceNormals, ToWorld/ToHeightmap, HeightmapX/Y, VertexColors
		UVec3[] serializedVerts = Array.Empty<UVec3>();
		UColor[] vertexColors = Array.Empty<UColor>();
		try
		{
			if ( r.Remaining > 0 )
			{
				int nSectors = r.ReadCheckedCount( 1, 16384 );
				for ( int i = 0; i < nSectors; i++ )
					_ = r.ReadCompactIndex();

				if ( r.Remaining > 0 )
				{
					int nVerts = r.ReadCheckedCount( 12, 300_000 );
					if ( nVerts > 0 )
					{
						serializedVerts = new UVec3[nVerts];
						for ( int i = 0; i < nVerts; i++ )
							serializedVerts[i] = r.ReadVec3();
					}

					if ( r.Remaining > 8 )
					{
						_ = r.ReadInt32(); // SectorsX
						_ = r.ReadInt32(); // SectorsY
						int fnCount = r.ReadCheckedCount( 24, 300_000 );
						r.Skip( fnCount * 24 ); // FaceNormals
						if ( r.Remaining >= 104 )
						{
							r.Skip( 96 ); // ToWorld + ToHeightmap (2x FCoords)
							_ = r.ReadInt32(); // HeightmapX
							_ = r.ReadInt32(); // HeightmapY
							if ( r.Remaining > 0 )
							{
								int vcCount = r.ReadCheckedCount( 4, 300_000 );
								if ( vcCount > 0 )
								{
									vertexColors = new UColor[vcCount];
									for ( int i = 0; i < vcCount; i++ )
										vertexColors[i] = r.ReadRgbaColor();
								}
							}
						}
					}
				}
			}
		}
		catch ( Exception ex )
		{
			Log.Warning( $"Failed reading terrain data for {pkg.PackageName}.{exp.FullName}: {ex.Message}" );
			if ( serializedVerts.Length == 0 )
				serializedVerts = Array.Empty<UVec3>();
			vertexColors = Array.Empty<UColor>();
		}

		return new UnrealTerrainActor
		{
			Name = exp.ObjectName,
			Location = props.GetVec3( "Location" ),
			TerrainScale = props.Find( "TerrainScale" )?.Vec3Value ?? new UVec3( 64f, 64f, 64f ),
			Inverted = props.GetBool( "Inverted" ),
			DecoLayerOffset = props.GetFloat( "DecoLayerOffset", 0f ),
			HeightmapRef = (mapProp.SourcePackage ?? pkg).ResolveRef( mapProp.IntValue ),
			Layers = layers,
			DecoLayers = decoLayers,
			QuadVisibilityBitmap = quadVis,
			EdgeTurnBitmap = edgeTurn,
			SerializedVertices = serializedVerts,
			VertexColors = vertexColors
		};
	}

	static (UPlane U, UPlane V)? ReadTerrainMatrix( UnrealPackage pkg, UnrealReader source, UnrealProperty matrix )
	{
		if ( !string.Equals( matrix?.StructName, "Matrix", StringComparison.OrdinalIgnoreCase ) ) return null;
		var r = new UnrealReader( source.Buffer, matrix.RawOffset, matrix.RawSize );
		UPlane x, y, z, w;
		if ( r.Length == 64 )
		{
			x = r.ReadPlane();
			y = r.ReadPlane();
			z = r.ReadPlane();
			w = r.ReadPlane();
		}
		else
		{
			// Stock KF1 maps serialize Matrix as four tagged Plane structs; their W field comes first.
			try
			{
				var rows = UnrealProperties.ReadProperties( r, pkg, r.End );
				UPlane? ReadRow( string name )
				{
					var row = rows.Find( name );
					if ( !string.Equals( row?.StructName, "Plane", StringComparison.OrdinalIgnoreCase ) ) return null;
					var rr = new UnrealReader( r.Buffer, row.RawOffset, row.RawSize );
					if ( rr.Length == 16 ) return rr.ReadPlane();
					var fields = UnrealProperties.ReadProperties( rr, pkg, rr.End );
					return new UPlane( fields.GetFloat( "X" ), fields.GetFloat( "Y" ), fields.GetFloat( "Z" ), fields.GetFloat( "W" ) );
				}
				if ( ReadRow( "XPlane" ) is not { } xp || ReadRow( "YPlane" ) is not { } yp
					|| ReadRow( "ZPlane" ) is not { } zp || ReadRow( "WPlane" ) is not { } wp ) return null;
				(x, y, z, w) = (xp, yp, zp, wp);
			}
			catch ( System.IO.EndOfStreamException )
			{
				return null;
			}
		}

		var u = new UPlane( x.X, y.X, z.X, w.X );
		var v = new UPlane( x.Y, y.Y, z.Y, w.Y );
		static bool ValidAxis( UPlane p ) => (p.X != 0 || p.Y != 0 || p.Z != 0)
			&& float.IsFinite( p.X ) && float.IsFinite( p.Y ) && float.IsFinite( p.Z ) && float.IsFinite( p.W );
		return x.W == 0 && y.W == 0 && z.W == 0 && w.W == 1 && ValidAxis( u ) && ValidAxis( v ) ? (u, v) : null;
	}

	static UnrealZoneFog ParseZoneFog( UnrealExport exp, List<UnrealProperty> props )
	{
		bool hasFog = props.GetBool( "bDistanceFog" );
		bool clearToFog = props.GetBool( "bClearToFogColor" );
		var fogColor = props.Find( "DistanceFogColor" )?.ColorValue ?? new UColor( 128, 128, 128, 255 );
		float fogStart = props.GetFloat( "DistanceFogStart", 3000f );
		float fogEnd = props.GetFloat( "DistanceFogEnd", 8000f );
		byte ambHue = (byte)props.GetInt( "AmbientHue", 0 );
		byte ambSat = (byte)props.GetInt( "AmbientSaturation", 255 );
		byte ambBri = (byte)props.GetInt( "AmbientBrightness", 0 );

		var (_, zoneNum) = ReadActorRegion( props );
		return new UnrealZoneFog
		{
			Name = exp.ObjectName,
			ExportObjectRef = exp.Index + 1,
			RegionZoneNumber = zoneNum,
			IsLevelInfo = exp.ClassName.Equals( "LevelInfo", StringComparison.OrdinalIgnoreCase ),
			HasDistanceFog = hasFog,
			ClearToFogColor = clearToFog,
			FogColor = fogColor,
			FogStart = fogStart,
			FogEnd = fogEnd,
			AmbientHue = ambHue,
			AmbientSaturation = ambSat,
			AmbientBrightness = ambBri
		};
	}

	static UnrealAmbientSoundActor ReadAmbientSoundActor( UnrealPackage pkg, UnrealExport exp, UnrealReader reader, List<UnrealProperty> props )
	{
		var ambient = props.Find( "AmbientSound" );
		var sndRef = ambient == null ? default : (ambient.SourcePackage ?? pkg).ResolveRef( ambient.IntValue );
		var soundEmitters = props.Find( "SoundEmitters" );
		if ( sndRef.IsNull && soundEmitters == null ) return null;
		var emitters = new List<UnrealSoundEmitter>();
		if ( soundEmitters != null )
		{
			var owner = soundEmitters.SourcePackage ?? pkg;
			var source = GetPropertyReader( pkg, reader, soundEmitters );
			foreach ( var fields in UnrealProperties.ReadStructArray( soundEmitters, source, owner ) )
			{
				var sample = owner.ResolveRef( fields.GetInt( "EmitSound" ) );
				if ( !sample.IsNull )
					emitters.Add( new( sample, fields.GetFloat( "EmitInterval" ), fields.GetFloat( "EmitVariance" ) ) );
			}
		}
		if ( sndRef.IsNull && emitters.Count == 0 ) return null;

		var (regionZoneRef, regionZoneNum) = ReadActorRegion( props );
		bool standalone = exp.ClassName.Equals( "AmbientSound", StringComparison.OrdinalIgnoreCase );

		return new UnrealAmbientSoundActor
		{
			Name = exp.ObjectName,
			SoundRef = sndRef,
			Emitters = emitters,
			Location = props.GetVec3( "Location" ),
			SoundVolume = (byte)Math.Clamp( props.GetInt( "SoundVolume", standalone ? 100 : 128 ), 0, 255 ),
			SoundRadius = props.GetFloat( "SoundRadius", standalone ? 100f : 64f ),
			SoundPitch = (byte)Math.Clamp( props.GetInt( "SoundPitch", 64 ), 1, 255 ),
			FullVolume = props.GetBool( "bFullVolume" ),
			RegionZoneRef = regionZoneRef,
			RegionZoneNumber = regionZoneNum
		};
	}

	static UnrealSkyZone ReadSkyZone( UnrealExport exp, List<UnrealProperty> props )
	{
		var (_, zoneNum) = ReadActorRegion( props );

		return new UnrealSkyZone
		{
			Name = exp.ObjectName,
			ExportObjectRef = exp.Index + 1,
			ZoneNumber = zoneNum,
			Location = props.GetVec3( "Location" ),
			Rotation = props.GetRotator( "Rotation" ),
			Fog = ParseZoneFog( exp, props )
		};
	}

	static UnrealEmitterActor ReadEmitterActor( UnrealPackage pkg, UnrealExport exp, UnrealReader reader, List<UnrealProperty> props )
	{
		var (regionZoneRef, regionZoneNum) = ReadActorRegion( props );

		var subEmitters = new List<UnrealSubEmitter>();
		var emittersProp = props.Find( "Emitters" );
		if ( emittersProp != null )
		{
			var owner = emittersProp.SourcePackage ?? pkg;
			var r = GetPropertyReader( pkg, reader, emittersProp );
			var rawRefs = UnrealProperties.ReadObjectRefArray( emittersProp, r );
			foreach ( var rawRef in rawRefs )
			{
				if ( rawRef == 0 ) continue;
				var subRef = owner.ResolveRef( rawRef );
				if ( !subRef.IsLocal || subRef.LocalExport == null )
					continue;

				var subExp = subRef.LocalExport;
				try
				{
					var sr = owner.CreateExportReader( subExp );
					var sp = owner.ReadObjectHeader( sr, subExp );

					var texProp = sp.Find( "Texture" );
					var meshProp = sp.Find( "StaticMesh" );
					var defaultSize = subExp.ClassName.Equals( "MeshEmitter", StringComparison.OrdinalIgnoreCase ) ? new UVec3( 1f, 1f, 1f ) : new UVec3( 100f, 100f, 100f );
					var (lifeMin, lifeMax) = ReadRange( sp.Find( "LifetimeRange" ), sr, owner, 4f, 4f );
					var (sizeMin, sizeMax) = ReadRangeVector( sp.Find( "StartSizeRange" ), sr, owner, defaultSize, defaultSize );
					var (velMin, velMax) = ReadRangeVector( sp.Find( "StartVelocityRange" ), sr, owner, default, default );
					var (locMin, locMax) = ReadRangeVector( sp.Find( "StartLocationRange" ), sr, owner, default, default );
					var (sphMin, sphMax) = ReadRange( sp.Find( "SphereRadiusRange" ), sr, owner, 0f, 0f );
					var (spinMin, spinMax) = ReadRangeVector( sp.Find( "StartSpinRange" ), sr, owner, default, default );
					var (spsMin, spsMax) = ReadRangeVector( sp.Find( "SpinsPerSecondRange" ), sr, owner, default, default );
					var (delayMin, delayMax) = ReadRange( sp.Find( "InitialDelayRange" ), sr, owner, 0f, 0f );
					var (beamMin, beamMax) = ReadRange( sp.Find( "BeamDistanceRange" ), sr, owner, 0f, 0f );
					var (maxColMin, maxColMax) = ReadRange( sp.Find( "MaxCollisions" ), sr, owner, 0f, 0f );
					var (dampMin, dampMax) = ReadRangeVector( sp.Find( "DampingFactorRange" ), sr, owner, new UVec3( 1f, 1f, 1f ), new UVec3( 1f, 1f, 1f ) );
					var (rotDampMin, rotDampMax) = ReadRangeVector( sp.Find( "RotationDampingFactorRange" ), sr, owner, new UVec3( 1f, 1f, 1f ), new UVec3( 1f, 1f, 1f ) );
					var noise = sp.Find( "HighFrequencyNoiseRange" ) ?? sp.Find( "LowFrequencyNoiseRange" );
					bool highFrequencyNoise = noise?.Name.Equals( "HighFrequencyNoiseRange", StringComparison.OrdinalIgnoreCase ) == true;
					var (noiseMin, noiseMax) = ReadRangeVector( noise, sr, owner, default, default );
					var endPoints = new List<UnrealBeamEndPoint>();
					foreach ( var fields in UnrealProperties.ReadStructArray( sp.Find( "BeamEndPoints" ), sr, owner ) )
					{
						var (min, max) = ReadRangeVector( fields.Find( "Offset" ), sr, owner, default, default );
						endPoints.Add( new UnrealBeamEndPoint( fields.GetString( "ActorTag" ), min, max, fields.GetFloat( "Weight", 1f ) ) );
					}

					subEmitters.Add( new UnrealSubEmitter
					{
						ClassName = subExp.ClassName,
						TextureRef = texProp != null ? owner.ResolveRef( texProp.IntValue ) : default,
						StaticMeshRef = meshProp != null ? owner.ResolveRef( meshProp.IntValue ) : default,
						DrawStyle = sp.GetInt( "DrawStyle", 3 ), // PTDS_Translucent default in UE2
						MaxParticles = sp.GetInt( "MaxParticles", 10 ),
						USubdivisions = Math.Max( 1, sp.GetInt( "TextureUSubdivisions", 1 ) ),
						VSubdivisions = Math.Max( 1, sp.GetInt( "TextureVSubdivisions", 1 ) ),
						UseRandomSubdivision = sp.GetBool( "UseRandomSubdivision" ),
						BlendBetweenSubdivisions = sp.GetBool( "BlendBetweenSubdivisions" ),
						FadeIn = sp.GetBool( "FadeIn" ),
						FadeInEndTime = sp.GetFloat( "FadeInEndTime", 0f ),
						FadeOut = sp.GetBool( "FadeOut" ),
						FadeOutStartTime = sp.GetFloat( "FadeOutStartTime", 0f ),
						Opacity = sp.GetFloat( "Opacity", 1f ),
						SpinParticles = sp.GetBool( "SpinParticles" ),
						StartSpinMin = spinMin.X,
						StartSpinMax = spinMax.X,
						SpinsPerSecondMin = spsMin.X,
						SpinsPerSecondMax = spsMax.X,
						StartSpin3DMin = spinMin,
						StartSpin3DMax = spinMax,
						SpinsPerSecond3DMin = spsMin,
						SpinsPerSecond3DMax = spsMax,
						Disabled = sp.GetBool( "Disabled" ),
						Acceleration = sp.GetVec3( "Acceleration" ),
						LifetimeMin = lifeMin,
						LifetimeMax = lifeMax,
						UniformSize = sp.GetBool( "UniformSize" ),
						StartSizeMin = sizeMin,
						StartSizeMax = sizeMax,
						StartVelocityMin = velMin,
						StartVelocityMax = velMax,
						StartLocationShape = sp.GetInt( "StartLocationShape", 0 ),
						StartLocationMin = locMin,
						StartLocationMax = locMax,
						SphereRadiusMin = sphMin,
						SphereRadiusMax = sphMax,
						UseColorScale = sp.GetBool( "UseColorScale" ),
						ColorScale = ReadColorScale( sp.Find( "ColorScale" ), sr, owner ),
						UseSizeScale = sp.GetBool( "UseSizeScale" ),
						UseRegularSizeScale = sp.GetBool( "UseRegularSizeScale", true ),
						SizeScale = ReadSizeScale( sp.Find( "SizeScale" ), sr, owner ),
						CoordinateSystem = sp.GetInt( "CoordinateSystem", 0 ),
						AutomaticInitialSpawning = sp.GetBool( "AutomaticInitialSpawning", true ),
						InitialParticlesPerSecond = sp.GetFloat( "InitialParticlesPerSecond" ),
						ParticlesPerSecond = sp.GetFloat( "ParticlesPerSecond" ),
						RespawnDeadParticles = sp.GetBool( "RespawnDeadParticles", true ),
						InitialDelayMin = delayMin,
						InitialDelayMax = delayMax,
						RelativeWarmupTime = sp.GetFloat( "RelativeWarmupTime" ),
						WarmupTicksPerSecond = sp.GetFloat( "WarmupTicksPerSecond" ),
						UseParticleColor = sp.GetBool( "UseParticleColor" ),
						StartLocationOffset = sp.GetVec3( "StartLocationOffset" ),
						BeamEndPointMode = sp.GetInt( "DetermineEndPointBy" ),
						BeamDistanceMin = beamMin,
						BeamDistanceMax = beamMax,
						BeamTextureUScale = sp.GetFloat( "BeamTextureUScale", 1f ),
						BeamTextureVScale = sp.GetFloat( "BeamTextureVScale", 1f ),
						BeamSheets = sp.GetInt( "RotatingSheets" ),
						BeamEndPoints = endPoints,
						BeamNoisePoints = noise == null ? 0 : sp.GetInt( highFrequencyNoise ? "HighFrequencyPoints" : "LowFrequencyPoints", highFrequencyNoise ? 10 : 3 ),
						BeamNoiseMin = noiseMin,
						BeamNoiseMax = noiseMax,
						UseDirectionAs = sp.GetInt( "UseDirectionAs", 0 ),
						ProjectionNormal = sp.Find( "ProjectionNormal" )?.Vec3Value ?? new UVec3( 0f, 0f, 1f ),
						UseCollision = sp.GetBool( "UseCollision" ),
						UseMaxCollisions = sp.GetBool( "UseMaxCollisions" ),
						MaxCollisionsMin = maxColMin,
						MaxCollisionsMax = maxColMax,
						DampingFactorMin = dampMin,
						DampingFactorMax = dampMax,
						DampRotation = sp.GetBool( "DampRotation" ),
						RotationDampingFactorMin = rotDampMin,
						RotationDampingFactorMax = rotDampMax
					} );
				}
				catch ( Exception ex )
				{
					Log.Warning( $"Failed reading emitter {owner.PackageName}.{subExp.FullName} for {pkg.PackageName}.{exp.FullName}: {ex.Message}" );
					subEmitters.Add( new UnrealSubEmitter { ClassName = subExp.ClassName, Disabled = true } );
				}
			}
		}

		var dsProp = props.Find( "DrawScale" );
		float drawScale = dsProp != null ? dsProp.FloatValue : 1f;
		var scale3D = props.Find( "DrawScale3D" )?.Vec3Value ?? new UVec3( 1f, 1f, 1f );

		return new UnrealEmitterActor
		{
			Name = exp.ObjectName,
			ClassName = exp.ClassName,
			Tag = props.GetString( "Tag", exp.ClassName ),
			Event = props.GetString( "Event", "" ),
			Group = props.GetString( "Group", "" ),
			Location = props.GetVec3( "Location" ),
			Rotation = props.GetRotator( "Rotation" ),
			DrawScale = drawScale,
			DrawScale3D = scale3D,
			AutoDestroy = props.GetBool( "AutoDestroy" ),
			AutoReset = props.GetBool( "AutoReset" ),
			CullDistance = props.GetFloat( "CullDistance", 0f ),
			RegionZoneRef = regionZoneRef,
			RegionZoneNumber = regionZoneNum,
			SubEmitters = subEmitters
		};
	}

	static (float Min, float Max) ReadRange( UnrealProperty prop, UnrealReader source, UnrealPackage pkg, float defMin, float defMax )
	{
		if ( prop == null || prop.RawSize <= 0 )
			return (defMin, defMax);

		var r = new UnrealReader( source.Buffer, prop.RawOffset, prop.RawSize );
		var sub = UnrealProperties.ReadProperties( r, pkg, r.End );
		if ( sub.Count == 0 && prop.RawSize == 8 )
		{
			r.Seek( prop.RawOffset );
			return (r.ReadFloat(), r.ReadFloat());
		}

		float min = sub.GetFloat( "Min", defMin );
		float max = sub.GetFloat( "Max", defMax );
		return (min, max);
	}

	static (UVec3 Min, UVec3 Max) ReadRangeVector( UnrealProperty prop, UnrealReader source, UnrealPackage pkg, UVec3 defMin, UVec3 defMax )
	{
		if ( prop == null || prop.RawSize <= 0 )
			return (defMin, defMax);

		var r = new UnrealReader( source.Buffer, prop.RawOffset, prop.RawSize );
		var sub = UnrealProperties.ReadProperties( r, pkg, r.End );
		if ( sub.Count == 0 && prop.RawSize == 24 )
		{
			r.Seek( prop.RawOffset );
			float xMin = r.ReadFloat(), xMax = r.ReadFloat();
			float yMin = r.ReadFloat(), yMax = r.ReadFloat();
			float zMin = r.ReadFloat(), zMax = r.ReadFloat();
			return (new UVec3( xMin, yMin, zMin ), new UVec3( xMax, yMax, zMax ));
		}

		var (x0, x1) = ReadRange( sub.Find( "X" ), source, pkg, defMin.X, defMax.X );
		var (y0, y1) = ReadRange( sub.Find( "Y" ), source, pkg, defMin.Y, defMax.Y );
		var (z0, z1) = ReadRange( sub.Find( "Z" ), source, pkg, defMin.Z, defMax.Z );
		return (new UVec3( x0, y0, z0 ), new UVec3( x1, y1, z1 ));
	}

	static List<UnrealColorScalePoint> ReadColorScale( UnrealProperty prop, UnrealReader source, UnrealPackage pkg )
	{
		var list = new List<UnrealColorScalePoint>();
		if ( prop == null || prop.RawSize <= 0 )
			return list;

		var r = new UnrealReader( source.Buffer, prop.RawOffset, prop.RawSize );
		int count = r.ReadCompactIndex();
		if ( count <= 0 || count > 64 ) return list;

		for ( int i = 0; i < count && r.Remaining > 0; i++ )
		{
			var item = UnrealProperties.ReadProperties( r, pkg, r.End );
			float t = item.GetFloat( "RelativeTime", 0f );
			var colProp = item.Find( "Color" );
			var col = colProp != null ? colProp.ColorValue : new UColor( 255, 255, 255, 255 );
			list.Add( new UnrealColorScalePoint( t, col ) );
		}
		return list;
	}

	static List<UnrealSizeScalePoint> ReadSizeScale( UnrealProperty prop, UnrealReader source, UnrealPackage pkg )
	{
		var list = new List<UnrealSizeScalePoint>();
		if ( prop == null || prop.RawSize <= 0 )
			return list;

		var r = new UnrealReader( source.Buffer, prop.RawOffset, prop.RawSize );
		int count = r.ReadCompactIndex();
		if ( count <= 0 || count > 64 ) return list;

		for ( int i = 0; i < count && r.Remaining > 0; i++ )
		{
			var item = UnrealProperties.ReadProperties( r, pkg, r.End );
			float t = item.GetFloat( "RelativeTime", 0f );
			float s = item.GetFloat( "RelativeSize", 1f );
			list.Add( new UnrealSizeScalePoint( t, s ) );
		}
		return list;
	}

	static UnrealProjectorActor ReadProjectorActor( UnrealPackage pkg, UnrealExport exp, List<UnrealProperty> props, bool isBlood )
	{
		var (regionZoneRef, regionZoneNum) = ReadActorRegion( props );

		var texProp = props.Find( "ProjTexture" );
		UnrealObjectRef texRef = texProp != null ? (texProp.SourcePackage ?? pkg).ResolveRef( texProp.IntValue ) : default;

		var dsProp = props.Find( "DrawScale" );
		float drawScale = dsProp != null ? dsProp.FloatValue : 1f;

		return new UnrealProjectorActor
		{
			Name = exp.ObjectName,
			ClassName = exp.ClassName,
			Tag = props.GetString( "Tag", exp.ClassName ),
			Event = props.GetString( "Event", "" ),
			Group = props.GetString( "Group", "" ),
			Location = props.GetVec3( "Location" ),
			Rotation = props.GetRotator( "Rotation" ),
			ProjTextureRef = texRef,
			Fov = props.GetInt( "FOV", isBlood ? 6 : 0 ),
			MaxTraceDistance = props.GetInt( "MaxTraceDistance", 1000 ),
			DrawScale = drawScale,
			MaterialBlendingOp = props.GetInt( "MaterialBlendingOp", 0 ),
			FrameBufferBlendingOp = props.GetInt( "FrameBufferBlendingOp", 1 ), // PB_Modulate
			ProjectBsp = props.GetBool( "bProjectBSP", true ),
			ProjectTerrain = props.GetBool( "bProjectTerrain", true ),
			ProjectStaticMesh = props.GetBool( "bProjectStaticMesh", true ),
			ProjectActors = props.GetBool( "bProjectActor", !isBlood ),
			ProjectOnUnlit = props.GetBool( "bProjectOnUnlit" ),
			ProjectOnBackfaces = props.GetBool( "bProjectOnBackfaces" ),
			ProjectOnParallelBsp = props.GetBool( "bProjectOnParallelBSP" ),
			Gradient = props.GetBool( "bGradient" ),
			IsBloodSplatter = isBlood,
			ProjectTag = props.GetString( "ProjectTag" ),
			LevelArt = props.GetBool( "bLevelArt" ),
			CullDistance = props.GetFloat( "CullDistance", isBlood ? 7000f : 0f ),
			RegionZoneRef = regionZoneRef,
			RegionZoneNumber = regionZoneNum
		};
	}
}

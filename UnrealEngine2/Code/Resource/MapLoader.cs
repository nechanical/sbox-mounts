using UnrealEngine2.Unreal;

namespace UnrealEngine2;

/// <summary>
/// Loads Unreal Engine 2 maps (Killing Floor 1 .rom) into s&amp;box Scenes:
/// world BSP geometry (with separate render/collision visibility), multi-layer TerrainInfo
/// (serialized vertices, visibility holes, edge-turn diagonals), StaticMeshActors &amp; Movers
/// (doors/glass, PrePivot, DrawScale, negative-scale collision, map-local Skins), BlockingVolumes,
/// SkyZoneInfo 3D skyboxes, Lights, ZoneInfo Distance Fog, and PlayerStarts.
/// </summary>
public sealed partial class MapLoader : SceneLoader<UnrealEngine2Mount>
{
	readonly string _relPath;
	readonly string _mapName;
	readonly bool _skybox;
	string _title;

	// SceneLoader serializes the scene and destroys temporary GameObjects; keep strong references
	// to all generated Models, Materials and Textures until OnSceneUnloaded so they are never GC'd while the scene is active.
	readonly List<Model> _generatedModels = new();
	readonly List<Material> _generatedMaterials = new();
	readonly List<Texture> _generatedTextures = new();

	public MapLoader( string relPath, string mapName, bool skybox = false )
	{
		_relPath = relPath;
		_mapName = mapName;
		_skybox = skybox;

		bool devOnly = skybox
			|| mapName.StartsWith( "Auto", StringComparison.OrdinalIgnoreCase )
			|| mapName.Equals( "Entry", StringComparison.OrdinalIgnoreCase );
		Flags = Flags.WithFlag( ResourceFlags.DeveloperOnly, devOnly );
	}

	public override string Title => _title ??= ReadTitle();

	string ReadTitle()
	{
		if ( _skybox || Host == null ) return _mapName;
		try
		{
			var pkg = Host.ReadPackageHeaderUncached( _relPath, _mapName );
			return UnrealLevel.ReadMapTitle( pkg ) ?? _mapName;
		}
		catch ( Exception ex )
		{
			Log.Warning( $"Failed reading title for {_mapName}: {ex.Message}" );
			return _mapName;
		}
	}

	protected override void BuildScene()
	{
		_generatedModels.Clear();
		_generatedMaterials.Clear();
		_generatedTextures.Clear();

		UnrealPackage pkg;
		UnrealLevelData level;
		if ( _skybox && Host.TryTakePendingSkyboxLevel( _mapName, out var cachedPkg, out var cachedLevel ) )
		{
			pkg = cachedPkg;
			level = cachedLevel;
		}
		else
		{
			pkg = Host.LoadPackageFull( _relPath, _mapName );
			level = UnrealLevel.Read( pkg, Host.Actors, null, type =>
				Host.TryResolveObject( pkg, type, ".u", out var owner, out var cls, expectedClass: "Class" )
					? owner.ResolveRef( cls.Index + 1 ) : default );
		}

		if ( _skybox )
		{
			BuildSkyboxScene( pkg, level );
			return;
		}

		var probeSamples = new List<BakedLightSample>();
		var lightMaps = BuildBspLightMaps( level, onlySkyZone: false, probeSamples );
		var ambientSoundOwners = level.AmbientSounds
			.Select( a => a.Name )
			.Where( n => !string.IsNullOrEmpty( n ) )
			.ToHashSet( StringComparer.OrdinalIgnoreCase );

		BuildWorldBsp( pkg, level.WorldBsp, level.SkyZone, onlySkyZone: false, parent: null, lightMaps );
		var terrainReceivers = level.Projectors.Any( p => p.ProjectTerrain ) ? new List<ProjectorTerrain>() : null;
		var meshReceivers = level.Projectors.Any( p => p.ProjectStaticMesh ) ? new List<ProjectorMesh>() : null;
		BuildTerrains( pkg, level.Terrains, terrainReceivers, probeSamples );
		BuildStaticMeshes( pkg, level.StaticMeshes, level.SkyZone, onlySkyZone: false, parent: null, meshReceivers, ambientSoundOwners, probeSamples );
		BuildBlockingVolumes( pkg, level.BlockingVolumes );
		BuildGameplayVolumes( pkg, level.GameplayVolumes, level.PlayerStarts, level.CheckpointSources );
		BuildPointActors( level.PointActors, level.LevelMusic );
		BuildEmitters( pkg, level.Emitters, level.BeamTargets, level.SkyZone, onlySkyZone: false, parent: null );
		BuildProjectors( pkg, level.Projectors, level.SkyZone, level.WorldBsp, terrainReceivers, meshReceivers );
		BuildLights( level, probeSamples );
		BuildSpawnPoints( level.PlayerStarts );
		BuildAmbientSounds( pkg, level.AmbientSounds, level.SkyZone );
		BuildFog( level.WorldBsp, level.ZoneFogs );
		BuildSkybox3D( pkg, level );
	}

	protected override Texture GetThumbnail()
	{
		if ( _skybox )
			return null;

		try
		{
			var pkg = Host.ReadPackageHeaderUncached( _relPath, _mapName );
			var shotRef = UnrealLevel.ReadScreenshotRef( pkg );
			// SceneLoader destroys the returned texture when the scene unloads.
			return FindTexture( pkg, shotRef, 0 ) is { } image
				? TextureLoader.BuildTexture( image.Package, image.Export, $"ue2thumb/{_mapName.ToLowerInvariant()}" )
				: null;
		}
		catch ( Exception ex )
		{
			Log.Warning( $"Skipping thumbnail for {_mapName}: {ex.Message}" );
			return null;
		}

		(UnrealPackage Package, UnrealExport Export)? FindTexture( UnrealPackage owner, UnrealObjectRef reference, int depth )
		{
			if ( depth > 8 || reference.IsNull || !Host.TryResolveObject( owner, reference, ".utx",
				out var package, out var export, classPredicate: UnrealEngine2Mount.IsMaterialOrTextureClass ) ) return null;
			if ( UnrealEngine2Mount.IsTextureClass( export.ClassName ) ) return (package, export);

			var material = UnrealTexture.ReadMaterial( package, export );
			return FindTexture( package, material.DiffuseRef, depth + 1 )
				?? FindTexture( package, material.SecondaryRef, depth + 1 )
				?? FindTexture( package, material.FallbackRef, depth + 1 );
		}
	}

	protected override void OnSceneUnloaded()
	{
		_generatedModels.Clear();
		_generatedMaterials.Clear();
		_generatedTextures.Clear();
	}

	string ModelPrefix => $"ue2map/{_mapName}{(_skybox ? "_skybox" : "")}".ToLowerInvariant();

	static bool IsInSkyZone( UnrealSkyZone sky, int zoneRef, byte zoneNum )
	{
		if ( sky == null ) return false;
		if ( zoneRef > 0 && zoneRef == sky.ExportObjectRef ) return true;
		if ( sky.ZoneNumber > 0 && zoneNum == sky.ZoneNumber ) return true;
		return false;
	}

	static bool IsBspNodeInSkyZone( UnrealSkyZone sky, BspNode node )
	{
		if ( sky == null || sky.ZoneNumber == 0 ) return false;
		return node.Zone0 == sky.ZoneNumber || node.Zone1 == sky.ZoneNumber;
	}

	void BuildSkyboxScene( UnrealPackage pkg, UnrealLevelData level )
	{
		var sky = level.SkyZone;
		if ( sky == null )
			return;

		var skyOrigin = UnrealMath.ToPosition( sky.Location );
		var skyRot = UnrealMath.ToRotation( sky.Rotation );
		var invRot = skyRot.Inverse;

		var skyRoot = new GameObject( true, "SkyZoneRoot" ) { IsStatic = true };
		skyRoot.WorldRotation = invRot;
		skyRoot.WorldPosition = -(invRot * skyOrigin);

		var skyLightMaps = BuildBspLightMaps( level, onlySkyZone: true, probeSamples: null );
		BuildWorldBsp( pkg, level.WorldBsp, sky, onlySkyZone: true, parent: skyRoot, skyLightMaps );
		BuildStaticMeshes( pkg, level.StaticMeshes, sky, onlySkyZone: true, parent: skyRoot );
		BuildSkyLights( sky, skyRoot );
		BuildEmitters( pkg, level.Emitters, level.BeamTargets, sky, onlySkyZone: true, parent: skyRoot );
	}
}

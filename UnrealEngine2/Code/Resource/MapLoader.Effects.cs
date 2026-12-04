using UnrealEngine2.Unreal;

namespace UnrealEngine2;

public sealed partial class MapLoader
{
	void BuildEmitters( UnrealPackage pkg, List<UnrealEmitterActor> emitters, Dictionary<string, List<UVec3>> beamTargets,
		UnrealSkyZone sky, bool onlySkyZone, GameObject parent )
	{
		if ( emitters.Count == 0 )
			return;

		GameObject group = null;
		var embeddedMeshes = new Dictionary<UnrealObjectRef, Model>();
		foreach ( var em in emitters )
		{
			try
			{
				if ( onlySkyZone != IsInSkyZone( sky, em.RegionZoneRef, em.RegionZoneNumber ) )
					continue;

			group ??= new GameObject( true, "MapEmitters" ) { Parent = parent, LocalPosition = Vector3.Zero, LocalRotation = Rotation.Identity };
			var go = new GameObject( true, em.Name ) { Parent = group, IsStatic = true };
			go.LocalPosition = UnrealMath.ToPosition( em.Location );
			go.LocalRotation = UnrealMath.ToRotation( em.Rotation );
			go.Tags.Add( "ue2_emitter" );

			var comp = go.AddComponent<UeEmitter>( false );
			comp.ClassName = em.ClassName;
			comp.Tag = em.Tag;
			comp.Event = em.Event;
			comp.Group = em.Group;
			comp.AutoDestroy = em.AutoDestroy;
			comp.AutoReset = em.AutoReset;
			comp.DrawScale = em.DrawScale;
			comp.DrawScale3D = UnrealMath.ToScale( em.DrawScale3D );
			comp.CullDistance = em.CullDistance;

			var subs = new List<UeSubEmitter>( em.SubEmitters.Count );
			foreach ( var sub in em.SubEmitters )
			{
				string texPath = "";
				if ( !sub.TextureRef.IsNull )
				{
					if ( Host.TryGetTextureMountPath( sub.TextureRef, out var mp ) )
					{
						texPath = mp;
					}
					else
					{
						// Map-embedded texture (e.g. CandleFlame inside a .rom)
						var embedded = Host.GetOrCreateTexture( pkg, sub.TextureRef, out var texKey );
						if ( embedded != null && !string.IsNullOrEmpty( texKey ) )
						{
							_generatedTextures.Add( embedded );
							texPath = texKey;
						}
						else
						{
							texPath = $"{sub.TextureRef.PackageName}.{sub.TextureRef.ObjectPath}";
						}
					}
				}

				string meshPath = "";
				Model mesh = null;
				if ( !sub.StaticMeshRef.IsNull )
				{
					if ( Host.TryGetStaticMeshMountPath( sub.StaticMeshRef, out var mp ) )
						meshPath = mp;
					else if ( !embeddedMeshes.TryGetValue( sub.StaticMeshRef, out mesh )
						&& Host.TryResolveObject( pkg, sub.StaticMeshRef, ".usx", out var owner, out var meshExport, expectedClass: "StaticMesh" ) )
					{
						try
						{
							mesh = StaticMeshLoader.BuildModel( Host, owner, meshExport, $"{ModelPrefix}/particles/{owner.PackageName}/{meshExport.FullName}".ToLowerInvariant() );
						}
						catch ( Exception ex )
						{
							Log.Warning( $"Skipping particle static mesh {owner.PackageName}.{meshExport.FullName}: {ex.Message}" );
						}
						embeddedMeshes[sub.StaticMeshRef] = mesh;
						if ( mesh != null ) _generatedModels.Add( mesh );
					}
				}

				var colorKeys = new List<UeColorKey>( sub.ColorScale.Count );
				foreach ( var ck in sub.ColorScale )
					colorKeys.Add( new UeColorKey { Time = ck.RelativeTime, Color = UnrealMath.FromUnrealColor( ck.Color ) } );

				var sizeKeys = new List<UeSizeKey>( sub.SizeScale.Count );
				foreach ( var sk in sub.SizeScale )
					sizeKeys.Add( new UeSizeKey { Time = sk.RelativeTime, Size = sk.RelativeSize } );

				float sizeUnits = string.Equals( sub.ClassName, "MeshEmitter", StringComparison.OrdinalIgnoreCase ) ? 1f : UnrealMath.UnitScale;
				subs.Add( new UeSubEmitter
				{
					ClassName = sub.ClassName,
					TexturePath = texPath,
					StaticMeshPath = meshPath,
					EmbeddedMesh = mesh,
					DrawStyle = sub.DrawStyle,
					MaxParticles = sub.MaxParticles,
					USubdivisions = sub.USubdivisions,
					VSubdivisions = sub.VSubdivisions,
					UseRandomSubdivision = sub.UseRandomSubdivision,
					BlendBetweenSubdivisions = sub.BlendBetweenSubdivisions,
					FadeIn = sub.FadeIn,
					FadeInEndTime = sub.FadeInEndTime,
					FadeOut = sub.FadeOut,
					FadeOutStartTime = sub.FadeOutStartTime,
					Opacity = sub.Opacity,
					SpinParticles = sub.SpinParticles,
					StartSpinMin = sub.StartSpinMin,
					StartSpinMax = sub.StartSpinMax,
					SpinsPerSecondMin = sub.SpinsPerSecondMin,
					SpinsPerSecondMax = sub.SpinsPerSecondMax,
					StartSpin3DMin = UnrealMath.ToScale( sub.StartSpin3DMin ),
					StartSpin3DMax = UnrealMath.ToScale( sub.StartSpin3DMax ),
					SpinsPerSecond3DMin = UnrealMath.ToScale( sub.SpinsPerSecond3DMin ),
					SpinsPerSecond3DMax = UnrealMath.ToScale( sub.SpinsPerSecond3DMax ),
					Disabled = sub.Disabled,
					Acceleration = UnrealMath.ToPosition( sub.Acceleration ),
					LifetimeMin = sub.LifetimeMin,
					LifetimeMax = sub.LifetimeMax,
					UniformSize = sub.UniformSize,
					StartSizeMin = UnrealMath.ToScale( sub.StartSizeMin ) * sizeUnits,
					StartSizeMax = UnrealMath.ToScale( sub.StartSizeMax ) * sizeUnits,
					StartVelocityMin = UnrealMath.ToPosition( sub.StartVelocityMin ),
					StartVelocityMax = UnrealMath.ToPosition( sub.StartVelocityMax ),
					StartLocationShape = sub.StartLocationShape,
					StartLocationMin = UnrealMath.ToPosition( sub.StartLocationMin ),
					StartLocationMax = UnrealMath.ToPosition( sub.StartLocationMax ),
					SphereRadiusMin = sub.SphereRadiusMin * UnrealMath.UnitScale,
					SphereRadiusMax = sub.SphereRadiusMax * UnrealMath.UnitScale,
					UseColorScale = sub.UseColorScale,
					ColorScale = colorKeys,
					UseSizeScale = sub.UseSizeScale,
					UseRegularSizeScale = sub.UseRegularSizeScale,
					SizeScale = sizeKeys,
					CoordinateSystem = sub.CoordinateSystem,
					AutomaticInitialSpawning = sub.AutomaticInitialSpawning,
					InitialParticlesPerSecond = sub.InitialParticlesPerSecond,
					ParticlesPerSecond = sub.ParticlesPerSecond,
					RespawnDeadParticles = sub.RespawnDeadParticles,
					InitialDelayMin = sub.InitialDelayMin,
					InitialDelayMax = sub.InitialDelayMax,
					RelativeWarmupTime = sub.RelativeWarmupTime,
					WarmupTicksPerSecond = sub.WarmupTicksPerSecond,
					UseParticleColor = sub.UseParticleColor,
					StartLocationOffset = UnrealMath.ToPosition( sub.StartLocationOffset ),
					BeamEndPointMode = sub.BeamEndPointMode,
					BeamDistanceMin = sub.BeamDistanceMin * UnrealMath.UnitScale,
					BeamDistanceMax = sub.BeamDistanceMax * UnrealMath.UnitScale,
					BeamTextureScale = new Vector2( sub.BeamTextureUScale, sub.BeamTextureVScale ),
					BeamSheets = sub.BeamSheets,
					BeamEndPoints = sub.BeamEndPoints.Select( p => new UeBeamEndPoint
					{
						Targets = p.ActorTag != null && beamTargets.TryGetValue( p.ActorTag, out var targets )
							? targets.Select( UnrealMath.ToPosition ).ToList() : new(),
						OffsetMin = UnrealMath.ToPosition( p.OffsetMin ),
						OffsetMax = UnrealMath.ToPosition( p.OffsetMax ),
						Weight = p.Weight
					} ).ToList(),
					BeamNoisePoints = sub.BeamNoisePoints,
					BeamNoiseMin = UnrealMath.ToPosition( sub.BeamNoiseMin ),
					BeamNoiseMax = UnrealMath.ToPosition( sub.BeamNoiseMax ),
					UseDirectionAs = sub.UseDirectionAs,
					ProjectionNormal = UnrealMath.ToDirection( sub.ProjectionNormal ),
					UseCollision = sub.UseCollision,
					UseMaxCollisions = sub.UseMaxCollisions,
					MaxCollisionsMin = sub.MaxCollisionsMin,
					MaxCollisionsMax = sub.MaxCollisionsMax,
					DampingFactorMin = UnrealMath.ToScale( sub.DampingFactorMin ),
					DampingFactorMax = UnrealMath.ToScale( sub.DampingFactorMax ),
					DampRotation = sub.DampRotation,
					RotationDampingFactorMin = UnrealMath.ToScale( sub.RotationDampingFactorMin ),
					RotationDampingFactorMax = UnrealMath.ToScale( sub.RotationDampingFactorMax )
				} );
			}
			comp.SubEmitters = subs;
			comp.Enabled = true;
			}
			catch ( Exception ex )
			{
				Log.Warning( $"Skipping emitter {pkg.PackageName}.{em.Name}: {ex.Message}" );
			}
		}
	}

	void BuildAmbientSounds( UnrealPackage pkg, List<UnrealAmbientSoundActor> sounds, UnrealSkyZone sky )
	{
		if ( sounds.Count == 0 )
			return;

		var owners = new Dictionary<string, GameObject>( StringComparer.OrdinalIgnoreCase );
		foreach ( var item in Game.ActiveScene.GetAllObjects( false ) )
			if ( !string.IsNullOrEmpty( item.Name ) ) owners.TryAdd( item.Name, item );
		var timedEvents = new Dictionary<(UnrealObjectRef, byte, byte, float, bool), SoundEvent>();
		var loopEvents = new Dictionary<(UnrealObjectRef, byte, byte, float, bool), List<UeAmbientSoundSample>>();
		foreach ( var amb in sounds )
		{
			try
			{
				if ( amb.SoundVolume == 0 || IsInSkyZone( sky, amb.RegionZoneRef, amb.RegionZoneNumber ) ) continue;
				var position = UnrealMath.ToPosition( amb.Location );
				owners.TryGetValue( amb.Name, out var go );
				GameObject Owner() => go ??= new GameObject( true, amb.Name ) { IsStatic = true, WorldPosition = position };

				SoundEvent MakeEvent( List<SoundFile> samples )
				{
					float distance = Math.Clamp( amb.SoundRadius * 25f * UnrealMath.UnitScale, 128f, 4096f );
					return new SoundEvent
					{
						Sounds = samples,
						Volume = amb.SoundVolume / 255f,
						Pitch = Math.Clamp( amb.SoundPitch / 64f, 0.25f, 4f ),
						DistanceAttenuation = true,
						MinDistance = amb.FullVolume ? distance * 0.5f : 0f,
						Distance = distance,
						OcclusionEnabled = false,
						ReverbEnabled = false,
						EmbeddedResource = new Sandbox.Resources.EmbeddedResource { ResourceCompiler = "embed" }
					};
				}

				if ( !amb.SoundRef.IsNull )
				{
					var key = (amb.SoundRef, amb.SoundVolume, amb.SoundPitch, amb.SoundRadius, amb.FullVolume);
					if ( !loopEvents.TryGetValue( key, out var choices ) )
					{
						choices = Host.GetLoopingSoundChoices( pkg, amb.SoundRef )
							.Select( item => new UeAmbientSoundSample { Sample = MakeEvent( [item.Sample] ), Weight = item.Weight } ).ToList();
						loopEvents[key] = choices;
					}
					if ( choices.Count > 0 )
					{
						var owner = Owner();
						var continuous = owner.AddComponent<UeLoopingAmbientSound>( false );
						continuous.Samples = choices;
						continuous.LocalOffset = owner.WorldTransform.PointToLocal( position );
						continuous.Enabled = true;
					}
				}
				foreach ( var emitter in amb.Emitters )
				{
					var key = (emitter.Sound, amb.SoundVolume, amb.SoundPitch, amb.SoundRadius, amb.FullVolume);
					if ( !timedEvents.TryGetValue( key, out var sound ) )
					{
						// Keep timed SoundGroup playback using the event's per-play sample selection.
						var samples = string.Equals( emitter.Sound.ClassName, "SoundGroup", StringComparison.OrdinalIgnoreCase )
							? Host.GetNotifySoundPaths( pkg, emitter.Sound ).Select( SoundFile.Load ).Where( s => s != null && !s.IsError ).ToList()
							: new List<SoundFile>();
						if ( samples.Count == 0 && Host.GetOrCreateSound( pkg, emitter.Sound, false ) is { IsError: false } sample ) samples.Add( sample );
						timedEvents[key] = sound = samples.Count > 0 ? MakeEvent( samples ) : null;
					}
					if ( sound == null ) continue;
					var owner = Owner();
					var timed = owner.AddComponent<UeTimedAmbientSound>( false );
					timed.Sample = sound;
					timed.LocalOffset = owner.WorldTransform.PointToLocal( position );
					timed.Interval = emitter.Interval;
					timed.Variance = emitter.Variance;
					timed.Enabled = true;
				}
			}
			catch ( Exception ex )
			{
				Log.Warning( $"Skipping ambient sound {pkg.PackageName}.{amb.Name}: {ex.Message}" );
			}
		}
	}
}

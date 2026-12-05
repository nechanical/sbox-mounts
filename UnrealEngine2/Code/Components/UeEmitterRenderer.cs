namespace UnrealEngine2;

public sealed partial class UeEmitter
{
	const int MaxSimulatedParticles = 512;
	const int MaxMeshParticles = 160;
	const float MaxStepDt = 0.1f;
	const float FullDensityDistance = 768f;
	const float MinDensityDistance = 2560f;

	struct Particle
	{
		public bool Alive;
		public Vector3 Pos;
		public Vector3 Vel;
		public float Age;
		public float Lifetime;
		public Vector3 StartSize;
		public float SpinAngle;
		public float SpinRate;
		public Vector3 SpinAngle3D;
		public Vector3 SpinRate3D;
		public int Tile;
		public int NextTile;
		public Vector3 BeamOffset;
		public bool BeamFixedTarget;
		public Vector3 BeamTarget;
		public Vector3[] BeamNoise;
		public int Collisions;
		public int MaxCollisions;
	}

	sealed class SubRuntime
	{
		public UeSubEmitter Def;
		public int BlendMode;
		public Material Material;
		public Model Model;
		public SceneModel[] MeshParticles;
		public RenderAttributes Attributes;
		public Particle[] Particles;
		public int AliveCount;
		public double SpawnAccum;
		public float InitialRate;
		public float RecurringRate;
		public int InitialSpawnsRemaining;
		public float InitialDelay;
		public int TotalSpawns;
		public int TileCount;
		public bool IsRelative;
		public bool IsBeam;

		public bool Finished => InitialSpawnsRemaining == 0 && RecurringRate <= 0f && !Def.RespawnDeadParticles
			&& InitialDelay <= 0f && AliveCount == 0 && TotalSpawns > 0;
	}

	static readonly Material[] _blendMaterials = new Material[5];

	SceneCustomObject _sceneObj;
	List<SubRuntime> _runtimes;
	List<Vertex> _verts;
	Random _rng;
	bool _warmedUp;
	Vector3 _emitterScale;
	float _boundsRadius;
	Vector3 _lastOrigin;
	int _distanceCap = MaxSimulatedParticles;

	static Material GetBlendMaterial( int blendMode )
	{
		blendMode = Math.Clamp( blendMode, 0, 4 );
		var mat = _blendMaterials[blendMode];
		if ( mat != null && !mat.IsError ) return mat;

		mat = Material.Create( $"ue2_particle_b{blendMode}", "shaders/ue2_particle.shader" );
		if ( mat == null || mat.IsError ) return null;
		mat.SetFeature( "F_BLEND_MODE", blendMode );
		_blendMaterials[blendMode] = mat;
		return mat;
	}

	static int MapDrawStyleToBlendMode( int drawStyle ) => drawStyle switch
	{
		0 => 0, // PTDS_Regular (opaque / alpha-masked)
		1 => 0, // PTDS_AlphaBlend
		2 => 3, // PTDS_Modulated
		3 => 1, // PTDS_Translucent (UE2 screen/additive: fires, candles)
		4 => 0, // PTDS_AlphaModulate -> AlphaBlend
		5 => 4, // PTDS_Darken
		6 => 2, // PTDS_Brighten (additive: smoke, glows)
		_ => 1
	};

	static Texture ResolveTexture( string path )
	{
		if ( string.IsNullOrEmpty( path ) ) return null;
		if ( path.StartsWith( "mount://", StringComparison.OrdinalIgnoreCase ) )
		{
			var loaded = Texture.Load( path );
			return loaded != null && !loaded.IsError ? loaded : null;
		}

		var named = UnrealEngine2Mount.FindNamedTexture( path );
		if ( named != null ) return named;

		var found = Texture.Find( path );
		return found != null && !found.IsError ? found : null;
	}

	// In UE2, AEmitter.DrawScale / DrawScale3D only scales the editor S_Emitter sprite icon
	// and never scales ParticleEmitter spawn locations, velocities, accelerations, or particle sizes
	// (e.g. KF-Manor WaterSplash emitters use DrawScale=2..3 and CandleFlame emitters use DrawScale=0.1).
	Vector3 EmitterScale() => Vector3.One;

	static Vector3 MaxRangeMagnitude( Vector3 min, Vector3 max ) => min.Abs().ComponentMax( max.Abs() );

	protected override void OnEnabled()
	{
		Cleanup();
		if ( SubEmitters == null || SubEmitters.Count == 0 ) return;
		if ( Scene?.SceneWorld == null || !Graphics.IsAvailable ) return;

		_rng = new Random( HashCode.Combine( GameObject?.Name, WorldPosition.x, WorldPosition.y, WorldPosition.z ) );
		_runtimes = new List<SubRuntime>( SubEmitters.Count );
		_emitterScale = EmitterScale();

		var scale = _emitterScale.Abs();
		float maxScale = MathF.Max( scale.x, MathF.Max( scale.y, scale.z ) );
		float maxReach = 64f;
		foreach ( var def in SubEmitters )
		{
			if ( def == null || def.Disabled ) continue;
			bool mesh = string.Equals( def.ClassName, "MeshEmitter", StringComparison.OrdinalIgnoreCase );
			bool beam = string.Equals( def.ClassName, "BeamEmitter", StringComparison.OrdinalIgnoreCase );
			if ( !mesh && !beam && !string.Equals( def.ClassName, "SpriteEmitter", StringComparison.OrdinalIgnoreCase ) ) continue;

			int cap = mesh ? MaxMeshParticles : MaxSimulatedParticles;
			int maxP = Math.Clamp( def.MaxParticles > 0 ? def.MaxParticles : 10, 1, cap );
			float minLife = MathF.Max( 0.02f, MathF.Min( def.LifetimeMin, def.LifetimeMax ) );
			float maxLife = MathF.Max( minLife, MathF.Max( def.LifetimeMin, def.LifetimeMax ) );
			float avgLife = 0.5f * (minLife + maxLife);
			float initialRate = def.AutomaticInitialSpawning && def.ParticlesPerSecond <= 0f
				? maxP / avgLife
				: MathF.Max( 0f, def.InitialParticlesPerSecond );
			var rt = new SubRuntime
			{
				Def = def,
				Particles = new Particle[maxP],
				InitialRate = initialRate,
				RecurringRate = MathF.Max( 0f, def.ParticlesPerSecond ),
				TileCount = Math.Max( 1, def.USubdivisions ) * Math.Max( 1, def.VSubdivisions ),
				IsRelative = def.CoordinateSystem == 1,
				IsBeam = beam
			};
			ResetInitialSpawning( rt );
			if ( mesh )
			{
				rt.Model = def.EmbeddedMesh ?? (string.IsNullOrEmpty( def.StaticMeshPath ) ? null : Model.Load( def.StaticMeshPath ));
				if ( rt.Model == null || rt.Model.IsError ) continue;
				rt.MeshParticles = new SceneModel[maxP];
			}
			else
			{
				var tex = ResolveTexture( def.TexturePath );
				if ( tex == null ) continue;

				rt.BlendMode = MapDrawStyleToBlendMode( def.DrawStyle );
				rt.Material = GetBlendMaterial( rt.BlendMode );
				if ( rt.Material == null ) continue;
				rt.Attributes = new RenderAttributes();
				rt.Attributes.Set( "BaseTexture", tex );
				rt.Attributes.Set( "TiledBeam", beam );
			}
			_runtimes.Add( rt );

			// Bound the full sampled ranges, including mixed corners under nonuniform scale.
			float locExtent = def.StartLocationShape == 1
				? MathF.Max( MathF.Abs( def.SphereRadiusMin ), MathF.Abs( def.SphereRadiusMax ) ) * maxScale
				: (MaxRangeMagnitude( def.StartLocationMin, def.StartLocationMax ) * scale).Length;
			locExtent += (def.StartLocationOffset * scale).Length;
			float maxSpeed = (MaxRangeMagnitude( def.StartVelocityMin, def.StartVelocityMax ) * scale).Length;
			float velExtent = maxSpeed * maxLife + 0.5f * (def.Acceleration * scale).Length * maxLife * maxLife;
			var maxSize = MaxRangeMagnitude( def.StartSizeMin, def.StartSizeMax );
			maxSize = def.UniformSize ? new Vector3( maxSize.x ) : maxSize.ComponentMax( new Vector3( maxSize.x ) );
			if ( !mesh ) maxSize = maxSize.ComponentMax( new Vector3( 12f, 12f, 0f ) );
			float sizeCurveMax = 1f;
			if ( def.UseSizeScale && def.SizeScale != null )
				foreach ( var key in def.SizeScale ) sizeCurveMax = MathF.Max( sizeCurveMax, MathF.Abs( key.Size ) );
			float sizeExtent = (maxSize * scale).Length * sizeCurveMax;
			float beamExtent = 0f;
			if ( beam )
			{
				beamExtent = MathF.Max( MathF.Abs( def.BeamDistanceMin ), MathF.Abs( def.BeamDistanceMax ) ) * maxScale;
				if ( def.BeamEndPointMode == 6 ) beamExtent *= maxSize.y * sizeCurveMax / UnrealMath.UnitScale;
				foreach ( var end in def.BeamEndPoints )
				{
					var offset = MaxRangeMagnitude( end.OffsetMin, end.OffsetMax );
					float offsetExtent = (offset * scale).Length;
					if ( def.BeamEndPointMode == 5 )
						offsetExtent = (TargetToWorld( Vector3.Zero ) - WorldPosition).Length
							+ (offset * (GameObject.Parent?.WorldScale ?? Vector3.One)).Length;
					beamExtent = MathF.Max( beamExtent, offsetExtent );
					foreach ( var target in end.Targets )
						beamExtent = MathF.Max( beamExtent, (TargetToWorld( target ) - WorldPosition).Length
							+ (offset * scale * (GameObject.Parent?.WorldScale ?? Vector3.One)).Length );
				}
				beamExtent = MathF.Max( beamExtent, maxSpeed ) + (MaxRangeMagnitude( def.BeamNoiseMin, def.BeamNoiseMax ) * scale).Length;
			}
			maxReach = MathF.Max( maxReach, locExtent + velExtent + sizeExtent * 2f + beamExtent + 64f );
		}

		if ( _runtimes.Count == 0 )
		{
			_runtimes = null;
			return;
		}

		_verts = new List<Vertex>( 256 );
		_warmedUp = false;
		_boundsRadius = maxReach;
		_lastOrigin = WorldPosition;

		if ( !_runtimes.Any( r => r.Material != null ) ) return;
		_sceneObj = new SceneCustomObject( Scene.SceneWorld )
		{
			Transform = global::Transform.Zero,
			Bounds = BBox.FromPositionAndSize( WorldPosition, new Vector3( maxReach * 2f ) ),
			RenderOverride = RenderParticles
		};
		_sceneObj.Flags.IsTranslucent = true;
		_sceneObj.Flags.IsOpaque = false;
		_sceneObj.Flags.CastShadows = false;
	}

	protected override void OnDisabled() => Cleanup();
	protected override void OnDestroy() => Cleanup();

	void Cleanup()
	{
		_sceneObj?.Delete();
		_sceneObj = null;
		if ( _runtimes != null )
		{
			foreach ( var rt in _runtimes )
			{
				if ( rt.MeshParticles == null ) continue;
				foreach ( var particle in rt.MeshParticles )
					particle?.Delete();
			}
		}
		_runtimes = null;
		_verts = null;
		_warmedUp = false;
	}

	void ResetInitialSpawning( SubRuntime rt )
	{
		rt.InitialSpawnsRemaining = rt.InitialRate > 0f ? rt.Particles.Length : 0;
		rt.InitialDelay = MathF.Max( 0f, RandRange( rt.Def.InitialDelayMin, rt.Def.InitialDelayMax ) );
		rt.SpawnAccum = 0d;
		rt.TotalSpawns = 0;
	}

	protected override void OnUpdate()
	{
		if ( _runtimes == null ) return;

		var cam = Scene?.Camera;
		bool culled = false;
		bool frozen = false;
		_distanceCap = MaxSimulatedParticles;
		if ( cam != null )
		{
			float distSq = (cam.WorldPosition - WorldPosition).LengthSquared;
			if ( CullDistance > 0f )
			{
				float maxDist = CullDistance * UnrealMath.UnitScale;
				culled = distSq > maxDist * maxDist;
			}
			else
			{
				float freezeDist = MathF.Max( MinDensityDistance * 2f, _boundsRadius * 2f );
				frozen = _warmedUp && distSq > freezeDist * freezeDist;
			}
			if ( !culled && distSq > FullDensityDistance * FullDensityDistance )
			{
				float dist = MathF.Sqrt( distSq );
				float t = Math.Clamp( (dist - FullDensityDistance) / (MinDensityDistance - FullDensityDistance), 0f, 1f );
				_distanceCap = Math.Max( 32, (int)MathF.Round( MathX.Lerp( MaxSimulatedParticles, MaxSimulatedParticles * 0.25f, t ) ) );
			}
		}
		if ( _sceneObj != null )
			_sceneObj.RenderingEnabled = !culled;
		if ( culled )
		{
			foreach ( var rt in _runtimes )
			{
				if ( rt.MeshParticles == null ) continue;
				foreach ( var model in rt.MeshParticles )
					if ( model != null ) model.RenderingEnabled = false;
			}
			return;
		}
		if ( frozen ) return;

		var origin = WorldPosition;
		var rot = WorldRotation;
		var movement = origin - _lastOrigin;
		if ( movement.LengthSquared > 0f && _sceneObj != null )
			_sceneObj.Bounds = BBox.FromPositionAndSize( origin, new Vector3( _boundsRadius * 2f ) );
		_lastOrigin = origin;

		if ( !_warmedUp )
		{
			_warmedUp = true;
			foreach ( var rt in _runtimes )
			{
				float maxLife = MathF.Max( rt.Def.LifetimeMin, rt.Def.LifetimeMax );
				float warmup = Math.Clamp( rt.Def.RelativeWarmupTime * maxLife, 0f, 20f );
				if ( warmup <= 0f ) continue;
				float ticks = Math.Clamp( rt.Def.WarmupTicksPerSecond > 0f ? rt.Def.WarmupTicksPerSecond : 30f, 10f, 120f );
				int steps = Math.Clamp( (int)MathF.Ceiling( warmup * ticks ), 1, 60 );
				float step = warmup / steps;
				for ( int s = 0; s < steps; s++ )
					Step( rt, step, origin, rot, Vector3.Zero, allowCollision: false );
			}
		}

		float dt = Math.Clamp( Time.Delta, 0f, MaxStepDt );
		bool allFinished = AutoReset || AutoDestroy;
		foreach ( var rt in _runtimes )
		{
			if ( dt > 0f ) Step( rt, dt, origin, rot, rt.IsRelative ? movement : Vector3.Zero );
			if ( rt.Model != null ) UpdateMeshParticles( rt, rot );
			allFinished = allFinished && rt.Finished;
		}

		if ( !allFinished ) return;
		if ( AutoReset )
		{
			foreach ( var rt in _runtimes ) ResetInitialSpawning( rt );
			_warmedUp = false;
		}
		else if ( Scene is { IsEditor: false } )
		{
			GameObject.Destroy();
		}
	}

	void Step( SubRuntime rt, float dt, Vector3 origin, Rotation rot, Vector3 movement, bool allowCollision = true )
	{
		if ( rt.InitialDelay > 0f )
		{
			float delay = rt.InitialDelay;
			rt.InitialDelay = MathF.Max( 0f, delay - dt );
			dt -= delay;
			if ( dt <= 0f ) return;
		}

		var def = rt.Def;
		var accel = def.Acceleration * _emitterScale;
		if ( rt.IsRelative ) accel = rot * accel;
		var arr = rt.Particles;
		int activeCap = Math.Min( arr.Length, Math.Max( 1, _distanceCap ) );
		bool initial = rt.InitialSpawnsRemaining > 0;
		bool replaceOnDeath = !initial && rt.RecurringRate <= 0f && def.RespawnDeadParticles;
		bool checkCollision = allowCollision && def.UseCollision && Scene != null;
		int alive = 0;

		for ( int i = 0; i < arr.Length; i++ )
		{
			ref var particle = ref arr[i];
			if ( !particle.Alive ) continue;
			particle.Pos += movement;
			particle.Age += dt;
			if ( particle.Age >= particle.Lifetime )
			{
				if ( replaceOnDeath && alive < activeCap )
					SpawnParticle( rt, ref particle, origin, rot, particle.Age - particle.Lifetime );
				else
					particle.Alive = false;
			}
			else
			{
				var oldPos = particle.Pos;
				particle.Pos += particle.Vel * dt + accel * (0.5f * dt * dt);
				particle.Vel += accel * dt;
				if ( checkCollision && (particle.Pos - oldPos).LengthSquared > 1e-4f )
				{
					var tr = Scene.Trace.Ray( oldPos, particle.Pos ).ForUnrealLine().Run();
					if ( tr.Hit )
					{
						particle.Collisions++;
						if ( def.UseMaxCollisions && particle.MaxCollisions > 0 && particle.Collisions >= particle.MaxCollisions )
						{
							if ( replaceOnDeath && alive < activeCap )
								SpawnParticle( rt, ref particle, origin, rot, 0f );
							else
								particle.Alive = false;
						}
						else
						{
							particle.Pos = tr.EndPosition + tr.Normal * 0.5f;
							var reflected = particle.Vel - 2f * Vector3.Dot( particle.Vel, tr.Normal ) * tr.Normal;
							particle.Vel = reflected * RandVector( def.DampingFactorMin, def.DampingFactorMax );
							if ( def.DampRotation )
							{
								var rotDamp = RandVector( def.RotationDampingFactorMin, def.RotationDampingFactorMax );
								particle.SpinRate *= rotDamp.x;
								particle.SpinRate3D *= rotDamp;
							}
						}
					}
				}
				if ( particle.Alive )
				{
					if ( rt.Model != null )
					{
						particle.SpinAngle3D += particle.SpinRate3D * dt;
						particle.SpinAngle = particle.SpinAngle3D.x;
					}
					else particle.SpinAngle += particle.SpinRate * dt;
				}
			}
			if ( particle.Alive ) alive++;
		}

		float rate = initial ? rt.InitialRate : rt.RecurringRate;
		if ( rate > 0f )
		{
			double accrued = rt.SpawnAccum + rate * (double)dt;
			double due = Math.Floor( accrued + 1e-7 );
			int count = (int)Math.Min( due, Math.Max( 0, activeCap - alive ) );
			if ( initial ) count = Math.Min( count, rt.InitialSpawnsRemaining );
			rt.SpawnAccum = Math.Max( 0d, accrued - due );

			for ( int slot = 0, spawned = 0; slot < arr.Length && spawned < count; slot++ )
			{
				if ( arr[slot].Alive ) continue;
				float age = Math.Clamp( (float)((accrued - 1 - spawned) / rate), 0f, dt );
				SpawnParticle( rt, ref arr[slot], origin, rot, age );
				spawned++;
			}
			alive += count;
			if ( initial )
			{
				rt.InitialSpawnsRemaining -= count;
				if ( rt.InitialSpawnsRemaining == 0 ) rt.SpawnAccum = 0d;
			}
		}
		rt.AliveCount = alive;
	}

	void SpawnParticle( SubRuntime rt, ref Particle p, Vector3 origin, Rotation rot, float initialAge )
	{
		var def = rt.Def;
		float life = MathF.Max( 0.02f, RandRange( def.LifetimeMin, def.LifetimeMax ) );

		Vector3 offset;
		if ( def.StartLocationShape == 1 )
		{
			// PTLS_Sphere
			float radius = RandRange( def.SphereRadiusMin, def.SphereRadiusMax );
			offset = RandUnitVector() * radius;
		}
		else
		{
			// PTLS_Box
			offset = RandVector( def.StartLocationMin, def.StartLocationMax );
		}

		offset = (offset + def.StartLocationOffset) * _emitterScale;
		var startVelocity = RandVector( def.StartVelocityMin, def.StartVelocityMax );
		var vel = startVelocity * _emitterScale;

		if ( rt.IsRelative )
		{
			offset = rot * offset;
			vel = rot * vel;
		}

		float sx = MathF.Abs( RandRange( def.StartSizeMin.x, def.StartSizeMax.x ) );
		float sy = def.UniformSize
			? sx
			: MathF.Abs( RandRange( def.StartSizeMin.y, def.StartSizeMax.y ) );
		float sz = def.UniformSize
			? sx
			: MathF.Abs( RandRange( def.StartSizeMin.z, def.StartSizeMax.z ) );
		if ( sy < 0.001f ) sy = sx;
		if ( sz < 0.001f ) sz = sx;
		if ( sx < 0.001f && rt.Model == null ) sx = sy = 12f;

		int tile = def.UseRandomSubdivision && rt.TileCount > 1
			? _rng.Next( rt.TileCount )
			: 0;
		int nextTile = def.UseRandomSubdivision && rt.TileCount > 1
			? _rng.Next( rt.TileCount )
			: Math.Min( tile + 1, rt.TileCount - 1 );

		p.Alive = true;
		p.Age = Math.Clamp( initialAge, 0f, life * 0.9f );
		p.Lifetime = life;
		var accel = def.Acceleration * _emitterScale;
		if ( rt.IsRelative ) accel = rot * accel;
		p.Pos = origin + offset + vel * p.Age + accel * (0.5f * p.Age * p.Age);
		p.Vel = vel + accel * p.Age;
		p.StartSize = new Vector3( sx, sy, sz ) * (rt.Model == null ? _emitterScale.Abs() : _emitterScale);
		if ( def.SpinParticles && rt.Model != null )
		{
			p.SpinAngle3D = SampleSpin( def.StartSpin3DMin, def.StartSpin3DMax, def.StartSpinMin, def.StartSpinMax );
			p.SpinRate3D = SampleSpin( def.SpinsPerSecond3DMin, def.SpinsPerSecond3DMax, def.SpinsPerSecondMin, def.SpinsPerSecondMax );
			p.SpinAngle = p.SpinAngle3D.x;
			p.SpinRate = p.SpinRate3D.x;
		}
		else
		{
			p.SpinAngle3D = p.SpinRate3D = Vector3.Zero;
			p.SpinAngle = def.SpinParticles ? RandRange( def.StartSpinMin, def.StartSpinMax ) * MathF.Tau : 0f;
			p.SpinRate = def.SpinParticles ? RandRange( def.SpinsPerSecondMin, def.SpinsPerSecondMax ) * MathF.Tau : 0f;
		}
		p.Tile = tile;
		p.NextTile = nextTile;
		p.Collisions = 0;
		p.MaxCollisions = def.UseMaxCollisions
			? Math.Max( 1, (int)MathF.Round( RandRange( def.MaxCollisionsMin, def.MaxCollisionsMax ) ) )
			: 0;
		rt.TotalSpawns++;
		if ( rt.IsBeam ) InitBeam( rt, ref p, rot, startVelocity, sy );
	}

	Vector3 SampleSpin( Vector3 min, Vector3 max, float legacyMin, float legacyMax )
		=> min == Vector3.Zero && max == Vector3.Zero
			? new Vector3( RandRange( legacyMin, legacyMax ) * MathF.Tau, 0f, 0f )
			: RandVector( min, max ) * MathF.Tau;

	Vector3 TargetToWorld( Vector3 target )
		=> GameObject.Parent == null ? target : GameObject.Parent.WorldTransform.PointToWorld( target );

	void InitBeam( SubRuntime rt, ref Particle p, Rotation rot, Vector3 velocity, float authoredHalfHeight )
	{
		var def = rt.Def;
		var distance = RandRange( def.BeamDistanceMin, def.BeamDistanceMax );
		var configured = def.BeamEndPoints;
		UeBeamEndPoint end = null;
		if ( configured.Count > 0 )
		{
			end = configured[0];
			float totalWeight = configured.Sum( e => MathF.Max( 0f, e.Weight ) );
			if ( totalWeight > 0f )
			{
				float chance = RandRange( 0f, totalWeight );
				foreach ( var candidate in configured )
				{
					chance -= MathF.Max( 0f, candidate.Weight );
					if ( chance > 0f ) continue;
					end = candidate;
					break;
				}
			}
		}

		p.BeamFixedTarget = false;
		var beamOffset = velocity;
		if ( def.BeamEndPointMode is 1 or 6 )
		{
			var fallbackDirection = rt.IsRelative ? Vector3.Forward : rot.Forward;
			var direction = velocity.LengthSquared > 0.001f ? velocity.Normal : fallbackDirection;
			// Dynamic distance uses the authored size so the actor scale is applied once.
			if ( def.BeamEndPointMode == 6 ) distance *= authoredHalfHeight / UnrealMath.UnitScale;
			beamOffset = direction * distance;
		}
		beamOffset *= _emitterScale;
		p.BeamOffset = rt.IsRelative ? rot * beamOffset : beamOffset;
		if ( end != null && def.BeamEndPointMode is 2 or 3 or 4 or 5 )
		{
			var offset = RandVector( end.OffsetMin, end.OffsetMax );
			if ( def.BeamEndPointMode == 3 && end.Targets.Count > 0 )
			{
				p.BeamFixedTarget = true;
				p.BeamTarget = end.Targets[_rng.Next( end.Targets.Count )] + offset * _emitterScale;
			}
			else if ( def.BeamEndPointMode == 5 )
			{
				p.BeamFixedTarget = true;
				p.BeamTarget = offset;
			}
			else
			{
				offset *= _emitterScale;
				p.BeamOffset = rt.IsRelative ? rot * offset : offset;
				if ( def.BeamEndPointMode == 4 && p.BeamOffset.LengthSquared > 0.001f )
					p.BeamOffset = Scene.Trace.Ray( p.Pos, p.Pos + p.BeamOffset ).ForUnrealLine().Run().EndPosition - p.Pos;
			}
		}

		int segments = Math.Clamp( def.BeamNoisePoints, 0, 32 );
		if ( segments > 1 )
		{
			p.BeamNoise ??= new Vector3[segments + 1];
			for ( int i = 1; i < segments; i++ )
				p.BeamNoise[i] = RandVector( def.BeamNoiseMin, def.BeamNoiseMax ) * _emitterScale;
		}
	}

	void UpdateMeshParticles( SubRuntime rt, Rotation actorRotation )
	{
		var def = rt.Def;
		for ( int i = 0; i < rt.Particles.Length; i++ )
		{
			ref readonly var p = ref rt.Particles[i];
			var sceneModel = rt.MeshParticles[i];
			if ( !p.Alive )
			{
				if ( sceneModel != null ) sceneModel.RenderingEnabled = false;
				continue;
			}

			if ( sceneModel == null )
			{
				sceneModel = new SceneModel( Scene.SceneWorld, rt.Model, global::Transform.Zero );
				sceneModel.Flags.CastShadows = false;
				rt.MeshParticles[i] = sceneModel;
			}

			float rel = Math.Clamp( p.Age / p.Lifetime, 0f, 1f );
			var scale = p.StartSize * EvalSizeScale( def, rel );
			var spin = p.SpinAngle3D;
			var rotation = spin.y == 0f && spin.z == 0f
				? Rotation.FromYaw( p.SpinAngle * 180f / MathF.PI )
				: new Angles( spin.y * 180f / MathF.PI, spin.x * 180f / MathF.PI, spin.z * 180f / MathF.PI ).ToRotation();
			sceneModel.Transform = new Transform( p.Pos, actorRotation * rotation, scale );
			if ( def.UseParticleColor || def.FadeIn || def.FadeOut )
				sceneModel.ColorTint = EvalColor( def, p.Age, p.Lifetime, rel ).ToColor( true );
			sceneModel.RenderingEnabled = true;
		}
	}

	void RenderParticles( SceneObject obj )
	{
		if ( _runtimes == null || _verts == null ) return;

		var camRot = Graphics.CameraRotation;
		var camRight = camRot.Right;
		var camUp = camRot.Up;
		var actorRot = WorldRotation;

		for ( int r = 0; r < _runtimes.Count; r++ )
		{
			var rt = _runtimes[r];
			if ( rt.AliveCount <= 0 ) continue;

			var mat = rt.Material;
			if ( mat == null ) continue;

			var def = rt.Def;
			int cols = Math.Max( 1, def.USubdivisions );
			int rows = Math.Max( 1, def.VSubdivisions );
			float invCols = 1f / cols;
			float invRows = 1f / rows;

			_verts.Clear();
			var arr = rt.Particles;

			for ( int i = 0; i < arr.Length; i++ )
			{
				if ( !arr[i].Alive ) continue;

				ref readonly var p = ref arr[i];
				float rel = p.Lifetime > 0f ? Math.Clamp( p.Age / p.Lifetime, 0f, 1f ) : 1f;

				float sizeMul = EvalSizeScale( def, rel );
				// In UE2 USpriteEmitter, StartSizeRange defines full quad width/height (diameter), not half-extent.
				float halfW = 0.5f * p.StartSize.x * sizeMul;
				float halfH = 0.5f * p.StartSize.y * sizeMul;
				if ( halfW <= 0.01f || halfH <= 0.01f ) continue;

				var color = EvalColor( def, p.Age, p.Lifetime, rel );
				if ( color.a == 0 && rt.BlendMode == 0 ) continue;
				if ( (rt.BlendMode == 1 || rt.BlendMode == 2) && color.r == 0 && color.g == 0 && color.b == 0 ) continue;
				if ( rt.IsBeam )
				{
					AddBeam( rt, p, halfW, sizeMul, color );
					continue;
				}

				Vector3 basisRight, basisUp;
				ComputeSpriteBasis( def, rt.IsRelative, actorRot, p.Vel, camRot, camRight, camUp, out basisRight, out basisUp );
				if ( def.UseDirectionAs == 7 && p.Vel.LengthSquared > 1e-4f )
					halfH *= Math.Clamp( p.Vel.Length * 0.02f, 0.25f, 8f );

				Vector3 rightVec, upVec;
				if ( def.SpinParticles && MathF.Abs( p.SpinAngle ) > 1e-4f )
				{
					float c = MathF.Cos( p.SpinAngle );
					float s = MathF.Sin( p.SpinAngle );
					rightVec = (basisRight * c + basisUp * s) * halfW;
					upVec = (-basisRight * s + basisUp * c) * halfH;
				}
				else
				{
					rightVec = basisRight * halfW;
					upVec = basisUp * halfH;
				}

				int tileA = p.Tile;
				int tileB = p.NextTile;
				float blend = 0f;
				if ( rt.TileCount > 1 )
				{
					if ( !def.UseRandomSubdivision )
					{
						float f = rel * (rt.TileCount - 1);
						tileA = Math.Clamp( (int)f, 0, rt.TileCount - 1 );
						tileB = Math.Min( tileA + 1, rt.TileCount - 1 );
						blend = def.BlendBetweenSubdivisions ? (f - tileA) : 0f;
					}
					else if ( def.BlendBetweenSubdivisions )
					{
						blend = rel;
					}
				}

				// UV rect for tileA and tileB (inset slightly to prevent neighbor bleed across subdivisions)
				float epsU = cols > 1 ? 0.002f : 0f;
				float epsV = rows > 1 ? 0.002f : 0f;

				float u0A = (tileA % cols) * invCols + epsU;
				float u1A = u0A + invCols - epsU * 2f;
				float v0A = (tileA / cols) * invRows + epsV;
				float v1A = v0A + invRows - epsV * 2f;

				float u0B = (tileB % cols) * invCols + epsU;
				float u1B = u0B + invCols - epsU * 2f;
				float v0B = (tileB / cols) * invRows + epsV;
				float v1B = v0B + invRows - epsV * 2f;

				var bl = p.Pos - rightVec - upVec;
				var br = p.Pos + rightVec - upVec;
				var tr = p.Pos + rightVec + upVec;
				var tl = p.Pos - rightVec + upVec;

				float feather = halfW > 5f ? Math.Clamp( halfW * 0.28f, 2f, 12f ) : 0f;
				var extra = new Vector3( blend, feather, 0f );
				var vBL = new Vertex { Position = bl, TexCoord0 = new Vector4( u0A, v1A, u0B, v1B ), Color = color, Normal = extra };
				var vBR = new Vertex { Position = br, TexCoord0 = new Vector4( u1A, v1A, u1B, v1B ), Color = color, Normal = extra };
				var vTR = new Vertex { Position = tr, TexCoord0 = new Vector4( u1A, v0A, u1B, v0B ), Color = color, Normal = extra };
				var vTL = new Vertex { Position = tl, TexCoord0 = new Vector4( u0A, v0A, u0B, v0B ), Color = color, Normal = extra };

				_verts.Add( vBL );
				_verts.Add( vBR );
				_verts.Add( vTR );
				_verts.Add( vBL );
				_verts.Add( vTR );
				_verts.Add( vTL );
			}

			if ( _verts.Count > 0 )
				Graphics.Draw( _verts, _verts.Count, mat, rt.Attributes, Graphics.PrimitiveType.Triangles );
		}
	}

	static void ComputeSpriteBasis( UeSubEmitter def, bool isRelative, Rotation actorRot, Vector3 vel,
		Rotation camRot, Vector3 camRight, Vector3 camUp, out Vector3 right, out Vector3 up )
	{
		int mode = def.UseDirectionAs;
		if ( mode == 0 )
		{
			right = camRight;
			up = camUp;
			return;
		}

		Vector3 projNormal = def.ProjectionNormal.LengthSquared > 1e-4f ? def.ProjectionNormal.Normal : Vector3.Up;
		if ( isRelative ) projNormal = (actorRot * projNormal).Normal;

		Vector3 dir = vel.LengthSquared > 1e-4f ? vel.Normal : Vector3.Up;
		var camForward = camRot.Forward;

		switch ( mode )
		{
			case 1: // PTDU_Up
			case 7: // PTDU_Scale
			{
				up = dir;
				var r = Vector3.Cross( camForward, up );
				right = r.LengthSquared > 1e-4f ? r.Normal : camRight;
				return;
			}
			case 2: // PTDU_Right
			{
				right = dir;
				var u = Vector3.Cross( right, camForward );
				up = u.LengthSquared > 1e-4f ? u.Normal : camUp;
				return;
			}
			case 3: // PTDU_Forward
			{
				var refAxis = MathF.Abs( dir.z ) < 0.99f ? Vector3.Up : Vector3.Forward;
				right = Vector3.Cross( dir, refAxis ).Normal;
				up = Vector3.Cross( right, dir ).Normal;
				return;
			}
			case 4: // PTDU_Normal
			{
				var refAxis = MathF.Abs( projNormal.z ) < 0.99f ? Vector3.Up : Vector3.Forward;
				right = Vector3.Cross( refAxis, projNormal ).Normal;
				up = Vector3.Cross( projNormal, right ).Normal;
				return;
			}
			case 5: // PTDU_UpAndNormal
			{
				var projected = dir - projNormal * Vector3.Dot( dir, projNormal );
				if ( projected.LengthSquared > 1e-4f )
				{
					up = projected.Normal;
					right = Vector3.Cross( up, projNormal ).Normal;
				}
				else
				{
					var refAxis = MathF.Abs( projNormal.z ) < 0.99f ? Vector3.Up : Vector3.Forward;
					right = Vector3.Cross( refAxis, projNormal ).Normal;
					up = Vector3.Cross( projNormal, right ).Normal;
				}
				return;
			}
			case 6: // PTDU_RightAndNormal
			{
				var projected = dir - projNormal * Vector3.Dot( dir, projNormal );
				if ( projected.LengthSquared > 1e-4f )
				{
					right = projected.Normal;
					up = Vector3.Cross( projNormal, right ).Normal;
				}
				else
				{
					var refAxis = MathF.Abs( projNormal.z ) < 0.99f ? Vector3.Up : Vector3.Forward;
					right = Vector3.Cross( refAxis, projNormal ).Normal;
					up = Vector3.Cross( projNormal, right ).Normal;
				}
				return;
			}
			default:
				right = camRight;
				up = camUp;
				return;
		}
	}

	void AddBeam( SubRuntime rt, in Particle particle, float halfWidth, float sizeMultiplier, Color32 color )
	{
		var def = rt.Def;
		Vector3 start = particle.Pos;
		Vector3 end = particle.BeamFixedTarget
			? TargetToWorld( particle.BeamTarget )
			: start + particle.BeamOffset * (def.BeamEndPointMode == 6 ? sizeMultiplier : 1f);
		if ( (end - start).LengthSquared < 1e-4f ) return;

		int segments = particle.BeamNoise?.Length - 1 ?? 1;
		int sheets = Math.Clamp( def.BeamSheets, 1, 8 );
		Vector3 PointAt( int i, Vector3[] noise ) => Vector3.Lerp( start, end, (float)i / segments ) + (noise?[i] ?? Vector3.Zero);
		var last = start;
		for ( int i = 1; i <= segments; i++ )
		{
			var next = PointAt( i, particle.BeamNoise );
			var direction = (next - last).Normal;
			var side = Vector3.Cross( direction, Graphics.CameraPosition - (last + next) * 0.5f ).Normal;
			if ( side.LengthSquared < 0.001f )
				side = Vector3.Cross( direction, Graphics.CameraRotation.Up ).Normal;

			float u0 = (i - 1) * def.BeamTextureScale.x / segments;
			float u1 = i * def.BeamTextureScale.x / segments;
			float v = def.BeamTextureScale.y;
			for ( int sheet = 0; sheet < sheets; sheet++ )
			{
				var edge = (Rotation.FromAxis( direction, 180f * sheet / sheets ) * side) * halfWidth;
				var a = new Vertex { Position = last - edge, TexCoord0 = new Vector4( u0, 0f, 0f, 0f ), Color = color };
				var b = new Vertex { Position = next - edge, TexCoord0 = new Vector4( u1, 0f, 0f, 0f ), Color = color };
				var c = new Vertex { Position = next + edge, TexCoord0 = new Vector4( u1, v, 0f, 0f ), Color = color };
				var d = new Vertex { Position = last + edge, TexCoord0 = new Vector4( u0, v, 0f, 0f ), Color = color };
				_verts.Add( a );
				_verts.Add( b );
				_verts.Add( c );
				_verts.Add( a );
				_verts.Add( c );
				_verts.Add( d );
			}
			last = next;
		}
	}

	static float EvalSizeScale( UeSubEmitter def, float rel )
	{
		if ( !def.UseSizeScale || def.SizeScale == null || def.SizeScale.Count == 0 )
			return 1f;

		var keys = def.SizeScale;
		if ( rel <= keys[0].Time )
		{
			// UE2 implicitly starts at 1.0 when the first keyframe has RelativeTime > 0
			if ( keys[0].Time > 0.001f )
				return MathX.Lerp( 1f, keys[0].Size, rel / keys[0].Time );
			return keys[0].Size;
		}

		for ( int i = 0; i < keys.Count - 1; i++ )
		{
			if ( rel <= keys[i + 1].Time )
			{
				float span = keys[i + 1].Time - keys[i].Time;
				float t = span > 1e-4f ? (rel - keys[i].Time) / span : 1f;
				return MathX.Lerp( keys[i].Size, keys[i + 1].Size, t );
			}
		}

		return keys[^1].Size;
	}

	static Color32 EvalColor( UeSubEmitter def, float age, float lifetime, float rel )
	{
		Color c = Color.White;
		if ( def.UseColorScale && def.ColorScale != null && def.ColorScale.Count > 0 )
		{
			var keys = def.ColorScale;
			if ( rel <= keys[0].Time )
			{
				c = keys[0].Color;
			}
			else if ( rel >= keys[^1].Time )
			{
				c = keys[^1].Color;
			}
			else
			{
				for ( int i = 0; i < keys.Count - 1; i++ )
				{
					if ( rel <= keys[i + 1].Time )
					{
						float span = keys[i + 1].Time - keys[i].Time;
						float t = span > 1e-4f ? (rel - keys[i].Time) / span : 1f;
						c = Color.Lerp( keys[i].Color, keys[i + 1].Color, t );
						break;
					}
				}
			}
		}

		float fade = 1f;
		if ( def.FadeIn && def.FadeInEndTime > 0.001f && age < def.FadeInEndTime )
			fade *= Math.Clamp( age / def.FadeInEndTime, 0f, 1f );
		if ( def.FadeOut && def.FadeOutStartTime < lifetime && age > def.FadeOutStartTime )
			fade *= Math.Clamp( (lifetime - age) / MathF.Max( 0.001f, lifetime - def.FadeOutStartTime ), 0f, 1f );

		float opacity = Math.Clamp( def.Opacity, 0f, 1f );

		// UE2 PTDS_Translucent (3) ignores ColorScale.A (fire3 keyframes have A=0!) and modulates RGB by opacity & fade.
		float alpha = def.DrawStyle == 3
			? opacity * fade
			: c.a * opacity * fade;

		return new Color32(
			(byte)Math.Clamp( c.r * 255f, 0f, 255f ),
			(byte)Math.Clamp( c.g * 255f, 0f, 255f ),
			(byte)Math.Clamp( c.b * 255f, 0f, 255f ),
			(byte)Math.Clamp( alpha * 255f, 0f, 255f ) );
	}

	float RandRange( float a, float b )
	{
		if ( MathF.Abs( a - b ) < 1e-5f ) return a;
		return a + (float)_rng.NextDouble() * (b - a);
	}

	Vector3 RandVector( Vector3 a, Vector3 b )
		=> new( RandRange( a.x, b.x ), RandRange( a.y, b.y ), RandRange( a.z, b.z ) );

	Vector3 RandUnitVector()
	{
		float z = (float)_rng.NextDouble() * 2f - 1f;
		float a = (float)_rng.NextDouble() * MathF.Tau;
		float r = MathF.Sqrt( MathF.Max( 0f, 1f - z * z ) );
		return new Vector3( r * MathF.Cos( a ), r * MathF.Sin( a ), z );
	}
}

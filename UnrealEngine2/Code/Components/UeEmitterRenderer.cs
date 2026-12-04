namespace UnrealEngine2;

public sealed partial class UeEmitter
{
	const int MaxSimulatedParticles = 160;
	const float MaxStepDt = 0.1f;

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
		public int Tile;
		public int NextTile;
		public Vector3 BeamOffset;
		public bool BeamFixedTarget;
		public Vector3 BeamTarget;
		public Vector3[] BeamNoise;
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
	}

	static readonly Material[] _blendMaterials = new Material[5];

	SceneCustomObject _sceneObj;
	List<SubRuntime> _runtimes;
	List<Vertex> _verts;
	Random _rng;
	bool _warmedUp;
	float _boundsRadius;
	Vector3 _lastOrigin;

	static Material GetBlendMaterial( int blendMode )
	{
		blendMode = Math.Clamp( blendMode, 0, 4 );
		var mat = _blendMaterials[blendMode];
		if ( mat != null ) return mat;

		mat = Material.Create( $"ue2_particle_b{blendMode}", "shaders/ue2_particle.shader" );
		if ( mat != null )
		{
			mat.SetFeature( "F_BLEND_MODE", blendMode );
			_blendMaterials[blendMode] = mat;
		}
		return mat;
	}

	static int MapDrawStyleToBlendMode( int drawStyle ) => drawStyle switch
	{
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

	protected override void OnEnabled()
	{
		Cleanup();
		if ( SubEmitters == null || SubEmitters.Count == 0 ) return;
		if ( Scene?.SceneWorld == null || !Graphics.IsAvailable ) return;

		_rng = new Random( HashCode.Combine( GameObject?.Name, WorldPosition.x, WorldPosition.y, WorldPosition.z ) );
		_runtimes = new List<SubRuntime>( SubEmitters.Count );

		float maxReach = 64f;
		foreach ( var def in SubEmitters )
		{
			if ( def == null || def.Disabled ) continue;
			bool mesh = def.ClassName == "MeshEmitter";
			bool beam = def.ClassName == "BeamEmitter";
			if ( !mesh && !beam && def.ClassName != "SpriteEmitter" ) continue;

			int maxP = Math.Clamp( def.MaxParticles > 0 ? def.MaxParticles : 10, 1, MaxSimulatedParticles );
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
				InitialSpawnsRemaining = initialRate > 0f ? maxP : 0,
				InitialDelay = MathF.Max( 0f, RandRange( def.InitialDelayMin, def.InitialDelayMax ) ),
				TileCount = Math.Max( 1, def.USubdivisions ) * Math.Max( 1, def.VSubdivisions ),
				IsRelative = def.CoordinateSystem == 1,
				IsBeam = beam
			};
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

			// Estimate generous bounding radius so SceneCustomObject is never frustum-culled early
			float locExtent = MathF.Max( def.StartLocationMin.Length, def.StartLocationMax.Length )
				+ MathF.Max( def.SphereRadiusMin, def.SphereRadiusMax ) + def.StartLocationOffset.Length;
			float velExtent = MathF.Max( def.StartVelocityMin.Length, def.StartVelocityMax.Length ) * maxLife
				+ 0.5f * def.Acceleration.Length * maxLife * maxLife;
			float sizeExtent = MathF.Max( def.StartSizeMin.Length, def.StartSizeMax.Length );
			float beamExtent = beam ? MathF.Max( def.BeamDistanceMin, def.BeamDistanceMax ) : 0f;
			if ( beam )
			{
				foreach ( var end in def.BeamEndPoints )
				{
					beamExtent = MathF.Max( beamExtent, MathF.Max( end.OffsetMin.Length, end.OffsetMax.Length ) );
					foreach ( var target in end.Targets )
						beamExtent = MathF.Max( beamExtent, (TargetToWorld( target ) - WorldPosition).Length );
				}
				beamExtent = MathF.Max( beamExtent, MathF.Max( def.StartVelocityMin.Length, def.StartVelocityMax.Length ) );
				beamExtent += MathF.Max( def.BeamNoiseMin.Length, def.BeamNoiseMax.Length );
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

	protected override void OnUpdate()
	{
		if ( _runtimes == null ) return;

		var cam = Scene?.Camera;
		bool culled = false;
		if ( CullDistance > 0f && cam != null )
		{
			float maxDist = CullDistance * UnrealMath.UnitScale;
			culled = (cam.WorldPosition - WorldPosition).LengthSquared > maxDist * maxDist;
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
				float warmup = Math.Clamp( rt.Def.RelativeWarmupTime * rt.Def.LifetimeMax, 0f, 20f );
				float step = 1f / Math.Clamp( rt.Def.WarmupTicksPerSecond > 0f ? rt.Def.WarmupTicksPerSecond : 30f, 10f, 120f );
				for ( float remaining = warmup; remaining > 0f; remaining -= step )
					Step( rt, MathF.Min( step, remaining ), origin, rot, Vector3.Zero );
			}
		}

		float dt = Math.Clamp( Time.Delta, 0f, MaxStepDt );
		foreach ( var rt in _runtimes )
		{
			if ( dt > 0f ) Step( rt, dt, origin, rot, rt.IsRelative ? movement : Vector3.Zero );
			if ( rt.Model != null ) UpdateMeshParticles( rt, rot );
		}
	}

	void Step( SubRuntime rt, float dt, Vector3 origin, Rotation rot, Vector3 movement )
	{
		if ( rt.InitialDelay > 0f )
		{
			float delay = rt.InitialDelay;
			rt.InitialDelay = MathF.Max( 0f, delay - dt );
			dt -= delay;
			if ( dt <= 0f ) return;
		}

		var def = rt.Def;
		var accel = rt.IsRelative ? rot * def.Acceleration : def.Acceleration;
		var arr = rt.Particles;
		bool initial = rt.InitialSpawnsRemaining > 0;
		bool replaceOnDeath = !initial && rt.RecurringRate <= 0f && def.RespawnDeadParticles;
		int alive = 0;

		for ( int i = 0; i < arr.Length; i++ )
		{
			ref var particle = ref arr[i];
			if ( !particle.Alive ) continue;
			particle.Pos += movement;
			particle.Age += dt;
			if ( particle.Age >= particle.Lifetime )
			{
				if ( replaceOnDeath )
					SpawnParticle( rt, ref particle, origin, rot, particle.Age - particle.Lifetime );
				else
					particle.Alive = false;
			}
			else
			{
				particle.Pos += particle.Vel * dt + accel * (0.5f * dt * dt);
				particle.Vel += accel * dt;
				particle.SpinAngle += particle.SpinRate * dt;
			}
			if ( particle.Alive ) alive++;
		}

		float rate = initial ? rt.InitialRate : rt.RecurringRate;
		if ( rate > 0f )
		{
			double accrued = rt.SpawnAccum + rate * (double)dt;
			double due = Math.Floor( accrued + 1e-7 );
			int count = (int)Math.Min( due, arr.Length - alive );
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

		offset += def.StartLocationOffset;
		var vel = RandVector( def.StartVelocityMin, def.StartVelocityMax );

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
		var accel = rt.IsRelative ? rot * def.Acceleration : def.Acceleration;
		p.Pos = origin + offset + vel * p.Age + accel * (0.5f * p.Age * p.Age);
		p.Vel = vel + accel * p.Age;
		p.StartSize = new Vector3( sx, sy, sz );
		p.SpinAngle = def.SpinParticles ? RandRange( def.StartSpinMin, def.StartSpinMax ) * MathF.Tau : 0f;
		p.SpinRate = def.SpinParticles ? RandRange( def.SpinsPerSecondMin, def.SpinsPerSecondMax ) * MathF.Tau : 0f;
		p.Tile = tile;
		p.NextTile = nextTile;
		rt.TotalSpawns++;
		if ( rt.IsBeam ) InitBeam( rt, ref p, rot, vel );
	}

	Vector3 TargetToWorld( Vector3 target )
		=> GameObject.Parent == null ? target : GameObject.Parent.WorldTransform.PointToWorld( target );

	void InitBeam( SubRuntime rt, ref Particle p, Rotation rot, Vector3 velocity )
	{
		var def = rt.Def;
		var direction = velocity.LengthSquared > 0.001f ? velocity.Normal : rot.Forward;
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
		p.BeamOffset = def.BeamEndPointMode is 1 or 6 ? direction * distance : velocity;
		if ( end != null && def.BeamEndPointMode is 2 or 3 or 4 or 5 )
		{
			var offset = RandVector( end.OffsetMin, end.OffsetMax );
			if ( def.BeamEndPointMode == 3 && end.Targets.Count > 0 )
			{
				p.BeamFixedTarget = true;
				p.BeamTarget = end.Targets[_rng.Next( end.Targets.Count )] + offset;
			}
			else if ( def.BeamEndPointMode == 5 )
			{
				p.BeamFixedTarget = true;
				p.BeamTarget = offset;
			}
			else
			{
				p.BeamOffset = rt.IsRelative ? rot * offset : offset;
				if ( def.BeamEndPointMode == 4 && p.BeamOffset.LengthSquared > 0.001f )
					p.BeamOffset = Scene.Trace.Ray( p.Pos, p.Pos + p.BeamOffset ).Run().EndPosition - p.Pos;
			}
		}

		int segments = Math.Clamp( def.BeamNoisePoints, 0, 32 );
		if ( segments > 1 )
		{
			p.BeamNoise ??= new Vector3[segments + 1];
			for ( int i = 1; i < segments; i++ )
				p.BeamNoise[i] = RandVector( def.BeamNoiseMin, def.BeamNoiseMax );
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
			var rotation = actorRotation * Rotation.FromYaw( p.SpinAngle * 180f / MathF.PI );
			sceneModel.Transform = new Transform( p.Pos, rotation, scale );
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
				float halfW = p.StartSize.x * sizeMul;
				float halfH = p.StartSize.y * sizeMul;
				if ( halfW <= 0.01f || halfH <= 0.01f ) continue;

				var color = EvalColor( def, p.Age, p.Lifetime, rel );
				if ( color.a == 0 && rt.BlendMode == 0 ) continue;
				if ( (rt.BlendMode == 1 || rt.BlendMode == 2) && color.r == 0 && color.g == 0 && color.b == 0 ) continue;
				if ( rt.IsBeam )
				{
					AddBeam( rt, p, halfW, sizeMul, color );
					continue;
				}

				Vector3 rightVec, upVec;
				if ( def.SpinParticles && MathF.Abs( p.SpinAngle ) > 1e-4f )
				{
					float c = MathF.Cos( p.SpinAngle );
					float s = MathF.Sin( p.SpinAngle );
					rightVec = (camRight * c + camUp * s) * halfW;
					upVec = (-camRight * s + camUp * c) * halfH;
				}
				else
				{
					rightVec = camRight * halfW;
					upVec = camUp * halfH;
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

	void AddBeam( SubRuntime rt, in Particle particle, float halfWidth, float sizeMultiplier, Color32 color )
	{
		var def = rt.Def;
		Vector3 start = particle.Pos;
		Vector3 end = particle.BeamFixedTarget
			? TargetToWorld( particle.BeamTarget )
			: start + particle.BeamOffset * (def.BeamEndPointMode == 6 ? particle.StartSize.y * sizeMultiplier / UnrealMath.UnitScale : 1f);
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

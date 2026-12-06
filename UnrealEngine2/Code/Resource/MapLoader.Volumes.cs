using UnrealEngine2.Unreal;

namespace UnrealEngine2;

public sealed partial class MapLoader
{
	void BuildBlockingVolumes( UnrealPackage pkg, List<UnrealBrushVolume> volumes )
	{
		if ( volumes.Count == 0 ) return;

		var names = new HashSet<string>();
		var batches = volumes.GroupBy( v => (v.BlockZeroExtentTraces, v.BlockNonZeroExtentTraces, v.Actor.Tag,
			v.Actor.Event, v.Actor.Group, Individual: v.IsToggleable || v.ClassBlocker || v.BlockedClasses.Count > 0 ? v : null) );
		foreach ( var batch in batches )
		{
			var volume = batch.First();
			try
			{
				bool individual = batch.Key.Individual != null;
				var builder = Model.Builder.WithName( $"{ModelPrefix}/blockers/{volume.Actor.Name.ToLowerInvariant()}" );
				GameObject go;
				if ( individual )
				{
					var brush = ReadBrush( pkg, volume );
					if ( brush == null || !AddBrushHulls( builder, brush, volume ) ) continue;
					go = PlaceActor( volume.Actor, null );
				}
				else
				{
					var verts = new List<Vector3>();
					var indices = new List<int>();
					foreach ( var bv in batch )
					{
						var brush = ReadBrush( pkg, bv );
						if ( brush != null ) AddStaticBrush( bv, brush, verts, indices );
					}
					if ( indices.Count == 0 ) continue;
					builder.AddCollisionMesh( verts.ToArray(), indices.ToArray() );
					string name = (volume.BlockZeroExtentTraces, volume.BlockNonZeroExtentTraces) switch
					{
						(true, true) => "BlockingVolumes_Solid",
						(true, false) => "BlockingVolumes_ZeroExtent",
						(false, true) => "BlockingVolumes_NonZeroExtent",
						_ => "BlockingVolumes_NoTraces"
					};
					if ( !names.Add( name ) ) name += $"_{volume.Actor.Name}";
					go = new GameObject( true, name );
				}

				go.IsStatic = !volume.IsToggleable;
				go.Tags.Add( "ue2_blocking_volume" );
				go.Tags.Add( volume.Role.Tag );
				UeCollision.SetExtentTags( go, volume.BlockZeroExtentTraces, volume.BlockNonZeroExtentTraces );
				if ( volume.IsToggleable ) go.Tags.Add( "ue2_toggleable_blocker" );
				var metadata = go.AddComponent<UeBlockingVolume>( false );
				metadata.ClassName = volume.Actor.ClassName;
				metadata.Tag = volume.Actor.Tag;
				metadata.Event = volume.Actor.Event;
				metadata.Group = volume.Actor.Group;
				metadata.BlockZeroExtentTraces = volume.BlockZeroExtentTraces;
				metadata.BlockNonZeroExtentTraces = volume.BlockNonZeroExtentTraces;
				metadata.ClassBlocker = volume.ClassBlocker;
				metadata.BlockedClasses = volume.BlockedClasses;
				metadata.IsToggleable = volume.IsToggleable;
				metadata.InitiallyColliding = volume.CollisionEnabled;
				if ( metadata.ClassBlocker )
				{
					go.Tags.Add( "ue2_class_blocker" );
					metadata.RuleTag = UeCollision.ClassFilterTag( metadata.BlockedClasses );
					go.Tags.Add( metadata.RuleTag );
				}
				metadata.Enabled = true;

				var model = builder.Create();
				_generatedModels.Add( model );
				var collider = go.AddComponent<ModelCollider>( false );
				collider.Static = !volume.IsToggleable;
				collider.Model = model;
				collider.Enabled = volume.CollisionEnabled && (volume.BlockZeroExtentTraces || volume.BlockNonZeroExtentTraces);
			}
			catch ( Exception ex )
			{
				Log.Warning( $"Skipping blocking volume {pkg.PackageName}.{volume.Actor.Name}: {ex.Message}" );
			}
		}
	}

	static void AddStaticBrush( UnrealBrushVolume bv, UnrealBspModel brush, List<Vector3> allVerts, List<int> allIndices )
	{
		var rot = UnrealMath.ToRotation( bv.Actor.Rotation );
		var loc = UnrealMath.ToPosition( bv.Actor.Location );
		var prePivot = UnrealMath.ToPosition( bv.PrePivot );
		var mainScale = BrushScale( bv.MainScale );
		var postScale = BrushScale( bv.PostScale );
		var scale = mainScale * postScale;
		bool negDet = (scale.x * scale.y * scale.z) < 0f;

		for ( int n = 0; n < brush.Nodes.Length; n++ )
		{
			var node = brush.Nodes[n];
			if ( node.NumVertices < 3 ) continue;
			if ( node.VertPoolIndex < 0 || node.VertPoolIndex + node.NumVertices > brush.Verts.Length ) continue;

			int baseIdx = allVerts.Count;
			int valid = 0;

			for ( int i = 0; i < node.NumVertices; i++ )
			{
				int pIdx = brush.Verts[node.VertPoolIndex + i].PointIndex;
				if ( pIdx < 0 || pIdx >= brush.Points.Length ) continue;

				var p = (UnrealMath.ToPosition( brush.Points[pIdx] ) - prePivot) * mainScale;
				allVerts.Add( loc + (rot * p) * postScale );
				valid++;
			}

			if ( valid < 3 ) continue;

			for ( int k = 1; k < valid - 1; k++ )
			{
				allIndices.Add( baseIdx );
				if ( negDet )
				{
					allIndices.Add( baseIdx + k );
					allIndices.Add( baseIdx + k + 1 );
				}
				else
				{
					allIndices.Add( baseIdx + k + 1 );
					allIndices.Add( baseIdx + k );
				}
			}
		}
	}

	UnrealBspModel ReadBrush( UnrealPackage pkg, UnrealBrushVolume volume )
	{
		if ( !Host.TryResolveObject( pkg, volume.BrushRef, null, out var brushPkg, out var brushExp, expectedClass: "Model" ) )
			return null;
		try
		{
			var brush = UnrealLevel.ReadBspModel( brushPkg, brushExp );
			return brush.Nodes.Length > 0 && brush.Points.Length > 0 ? brush : null;
		}
		catch ( Exception e )
		{
			Log.Warning( $"Unable to read {pkg.PackageName}.{volume.Actor.Name} brush: {e.Message}" );
			return null;
		}
	}

	static Vector3 BrushScale( UVec3 axes )
	{
		var scale = UnrealMath.ToScale( axes );
		if ( MathF.Abs( scale.x ) < 1e-4f ) scale.x = 1f;
		if ( MathF.Abs( scale.y ) < 1e-4f ) scale.y = 1f;
		if ( MathF.Abs( scale.z ) < 1e-4f ) scale.z = 1f;
		return scale;
	}

	void BuildGameplayVolumes( UnrealPackage pkg, List<UnrealBrushVolume> volumes, List<UnrealPlayerStart> starts,
		Dictionary<string, List<UnrealCheckpointSource>> checkpointSources )
	{
		if ( volumes.Count == 0 ) return;
		var parent = new GameObject( true, "GameplayVolumes" );
		foreach ( var volume in volumes )
		{
			try
			{
				var actor = volume.Actor;
				var go = PlaceActor( actor, parent );
				go.IsStatic = true;
				var component = AddActor<UeVolume>( go, actor );
				var p = actor.Properties;
				bool zombie = volume.Role.Type == "ZombieVolume";
				bool lava = volume.Role.Type == "LavaVolume";
				component.VolumeType = volume.Role.Type;
				component.ClosedOrWeldedDoors = volume.ClosedOrWeldedDoors;
				component.WeldedOnlyDoors = volume.WeldedOnlyDoors;
				component.Group = actor.Group;
				component.Url = p.GetString( "URL", "" );
				component.CanRespawnTime = p.GetFloat( "CanRespawnTime", zombie ? 1.5f : 0f );
				component.MinDistanceToPlayer = p.GetFloat( "MinDistanceToPlayer", zombie ? 600f : 0f );
				component.MaxDistanceToPlayer = p.GetFloat( "MaxDistanceToPlayer" );
				component.DamagePerSec = p.GetFloat( "DamagePerSec", lava ? 40f : 0f );
				component.IsWater = p.GetBool( "bWaterVolume", actor.ClassName == "WaterVolume" );
				component.IsPainCausing = p.GetBool( "bPainCausing", lava );
				component.MassiveZeds = p.GetBool( "bMassiveZeds", zombie );
				component.LeapingZeds = p.GetBool( "bLeapingZeds", zombie );
				component.NormalZeds = p.GetBool( "bNormalZeds", zombie );
				component.RangedZeds = p.GetBool( "bRangedZeds", zombie );
				component.VolumeIsEnabled = p.GetBool( "bVolumeIsEnabled", true );
				component.AllowPlainSightSpawns = p.GetBool( "bAllowPlainSightSpawns" );
				component.SpawnDesirability = p.GetFloat( "SpawnDesirability", 3000f );
				component.ZombieCountMulti = p.GetFloat( "ZombieCountMulti", 1f );
				component.TouchDisableTime = p.GetFloat( "TouchDisableTime", 10f );
				component.NoZAxisDistPenalty = p.GetBool( "bNoZAxisDistPenalty" );
				component.OnlyAllowedZeds = volume.OnlyAllowedZeds;
				component.DisallowedZeds = volume.DisallowedZeds;
				component.DisabledWaveNums = volume.DisabledWaveNums;
				component.HasGravity = p.Find( "Gravity" ) != null;
				var gravity = p.GetVec3( "Gravity" );
				component.Gravity = new Vector3( gravity.X, -gravity.Y, gravity.Z );
				component.ObjectiveModeOnly = p.GetBool( "bObjectiveModeOnly" );
				go.Tags.Add( volume.Role.Tag );

				var brush = ReadBrush( pkg, volume );
				if ( brush == null ) continue;
				if ( volume.Role.Type == "KF_StoryCheckPointVolume" )
				{
					var checkpoint = AddActor<UeStoryCheckpoint>( go, actor );
					checkpoint.Map = _mapName;
					checkpoint.StoryMode = _mapName.StartsWith( "KFO-", StringComparison.OrdinalIgnoreCase );
					checkpoint.ActivateOnTouch = p.GetInt( "CheckPointTriggerType" ) == 0;
					checkpoint.StartsEnabled = p.GetBool( "bStartEnabled" );
					checkpoint.SingleActivation = p.GetBool( "bSingleActivationOnly", true );
					if ( !string.IsNullOrEmpty( actor.Tag ) && checkpointSources.TryGetValue( actor.Tag, out var sources ) )
						checkpoint.ObjectiveSources = sources.Select( source => new UeCheckpointObjectiveSource
						{
							Objective = source.Objective,
							Stage = source.Stage,
							InitialWave = source.InitialWave
						} ).ToList();
					var invRotation = go.WorldRotation.Inverse;
					var mainScale = BrushScale( volume.MainScale );
					var postScale = BrushScale( volume.PostScale );
					var prePivot = UnrealMath.ToPosition( volume.PrePivot );
					foreach ( var start in starts )
					{
						var worldOffset = UnrealMath.ToPosition( start.Location ) - go.WorldPosition;
						var pos = (invRotation * (worldOffset / postScale)) / mainScale + prePivot;
						if ( BrushContains( brush, pos ) ) checkpoint.PlayerStarts.Add( start.Name );
					}
				}
				var builder = Model.Builder.WithName( $"{ModelPrefix}/volumes/{actor.Name.ToLowerInvariant()}" );
				if ( !AddBrushHulls( builder, brush, volume ) ) continue;
				var model = builder.Create();
				_generatedModels.Add( model );
				var collider = go.AddComponent<ModelCollider>( false );
				collider.IsTrigger = true;
				collider.Static = true;
				collider.Model = model;
				collider.Enabled = true;
			}
			catch ( Exception ex )
			{
				Log.Warning( $"Skipping gameplay volume {pkg.PackageName}.{volume.Actor.Name}: {ex.Message}" );
			}
		}
	}

	// UE2 brush planes point out of solid space. A missing back child is inside the brush.
	static bool BrushContains( UnrealBspModel brush, Vector3 point )
	{
		int index = 0;
		for ( int depth = 0; depth < brush.Nodes.Length && (uint)index < brush.Nodes.Length; depth++ )
		{
			var n = brush.Nodes[index];
			var plane = n.Plane;
			bool front = Vector3.Dot( point, new Vector3( plane.X, -plane.Y, plane.Z ) ) > plane.W * UnrealMath.UnitScale;
			index = front ? n.Front : n.Back;
			if ( index < 0 ) return !front;
		}
		return false;
	}

	// A triangle shell misses actors wholly inside the brush. Each solid BSP leaf is convex.
	static bool AddBrushHulls( ModelBuilder builder, UnrealBspModel brush, UnrealBrushVolume volume )
	{
		const int MaxBrushHullPlanes = 64;
		const int MaxBrushHullDepth = 1024;
		const int MaxBrushHulls = 256;

		var mainScale = BrushScale( volume.MainScale );
		var postScale = BrushScale( volume.PostScale );
		var prePivot = UnrealMath.ToPosition( volume.PrePivot );
		var rotation = UnrealMath.ToRotation( volume.Actor.Rotation );
		var inverse = rotation.Inverse;
		bool hasNonUniformPostScale = postScale.x != postScale.y || postScale.x != postScale.z;

		Vector3 TransformBrushPoint( Vector3 point )
		{
			var scaled = (point - prePivot) * mainScale;
			return hasNonUniformPostScale ? inverse * ((rotation * scaled) * postScale) : scaled * postScale;
		}

		if ( brush.Nodes.All( n => n.Front < 0 ) )
		{
			// A single convex brush has no front children. Ignore unused texture-base points.
			var points = brush.Verts.Select( v => v.PointIndex ).Distinct()
				.Where( i => i >= 0 && i < brush.Points.Length )
				.Select( i => TransformBrushPoint( UnrealMath.ToPosition( brush.Points[i] ) ) ).ToList();
			if ( points.Count < 4 ) return false;
			builder.AddCollisionHull( points );
			return true;
		}

		var planes = new List<Plane>();
		var visited = new HashSet<int>();
		var stack = new Stack<(int Index, int Stage, bool Pushed)>();
		int hulls = 0;

		if ( brush.Nodes.Length > 0 && visited.Add( 0 ) )
			stack.Push( (0, 0, false) );

		while ( stack.Count > 0 && hulls < MaxBrushHulls )
		{
			var frame = stack.Pop();
			var node = brush.Nodes[frame.Index];
			var normal = new Vector3( node.Plane.X, -node.Plane.Y, node.Plane.Z );
			float distance = node.Plane.W * UnrealMath.UnitScale;

			if ( frame.Stage == 0 )
			{
				bool pushed = TryPushPlane( normal, distance );
				stack.Push( (frame.Index, 1, pushed) );
				if ( node.Back >= 0 )
				{
					if ( stack.Count < MaxBrushHullDepth && node.Back < brush.Nodes.Length && visited.Add( node.Back ) )
						stack.Push( (node.Back, 0, false) );
				}
				else
				{
					AddLeaf();
				}
			}
			else if ( frame.Stage == 1 )
			{
				if ( frame.Pushed ) planes.RemoveAt( planes.Count - 1 );
				if ( node.Front >= 0 && stack.Count < MaxBrushHullDepth && node.Front < brush.Nodes.Length && visited.Add( node.Front ) )
				{
					bool pushed = TryPushPlane( -normal, -distance );
					stack.Push( (frame.Index, 2, pushed) );
					stack.Push( (node.Front, 0, false) );
				}
			}
			else
			{
				if ( frame.Pushed ) planes.RemoveAt( planes.Count - 1 );
			}
		}

		return hulls > 0;

		bool TryPushPlane( Vector3 normal, float distance )
		{
			foreach ( var existing in planes )
				if ( Vector3.Dot( existing.Normal, normal ) > 0.9999f && MathF.Abs( existing.Distance - distance ) < 0.01f )
					return false;
			planes.Add( new Plane( normal, distance ) );
			return true;
		}

		void AddLeaf()
		{
			// Each plane triple is tested against every plane, so bound the cost of a malformed leaf.
			if ( planes.Count > MaxBrushHullPlanes ) return;
			var points = new List<Vector3>();
			for ( int i = 0; i < planes.Count; i++ )
			for ( int j = i + 1; j < planes.Count; j++ )
			for ( int k = j + 1; k < planes.Count; k++ )
			{
				var point = Plane.GetIntersection( planes[i], planes[j], planes[k] );
				if ( point is { } v && planes.All( plane => plane.GetDistance( v ) <= 0.01f ) )
					points.Add( TransformBrushPoint( v ) );
			}
			if ( points.Count < 4 ) return;
			builder.AddCollisionHull( points );
			hulls++;
		}
	}
}

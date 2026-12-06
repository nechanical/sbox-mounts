using UnrealEngine2.Unreal;

namespace UnrealEngine2;

public sealed partial class MapLoader
{
	const float BakedBatchCellSize = 1024f;

	void BuildStaticMeshes( UnrealPackage pkg, List<UnrealStaticMeshPlacement> placements, UnrealSkyZone sky,
		bool onlySkyZone, GameObject parent, List<ProjectorMesh> projectorReceivers = null,
		HashSet<string> ambientSoundOwners = null, List<BakedLightSample> probeSamples = null,
		Dictionary<(string, int), UnrealStaticMeshData> parsedStaticMeshes = null )
	{
		var modelCache = new Dictionary<string, Model>( StringComparer.OrdinalIgnoreCase );
		var collisionModelCache = new Dictionary<(UnrealObjectRef, bool), Model>();
		var lineModels = new Dictionary<(UnrealObjectRef, bool), Model>();
		parsedStaticMeshes ??= new Dictionary<(string, int), UnrealStaticMeshData>();
		var bakedCells = new Dictionary<(int X, int Y), Dictionary<string, StaticMeshBatch>>();
		var warnedMeshes = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		int localModelIndex = 0;

		UnrealStaticMeshData ReadStaticMeshCached( UnrealPackage meshPkg, UnrealExport meshExp )
		{
			var key = (meshPkg.RelativePath ?? meshPkg.PackageName, meshExp.Index);
			if ( !parsedStaticMeshes.TryGetValue( key, out var data ) )
			{
				try
				{
					data = UnrealStaticMesh.Read( meshPkg, meshExp );
				}
				catch ( Exception ex )
				{
					if ( warnedMeshes.Add( $"{meshPkg.PackageName}.{meshExp.FullName}" ) )
						Log.Warning( $"Skipping unreadable static mesh {meshPkg.PackageName}.{meshExp.FullName}: {ex.Message}" );
					data = null;
				}
				parsedStaticMeshes[key] = data;
			}
			return data;
		}

		foreach ( var sm in placements )
		{
			try
			{
				bool inSky = IsInSkyZone( sky, sm.RegionZoneRef, sm.RegionZoneNumber );
				if ( onlySkyZone != inSky )
					continue;

				// An interactive actor remains addressable even when hidden, collapsed or missing its mesh.
				GameObject actorRoot = null;
				if ( sm.GameplayActor != null )
				{
					actorRoot = PlaceActor( sm.GameplayActor, parent );
					AddInteractiveMeshMetadata( pkg, actorRoot, sm.GameplayActor );
				}
				bool wantsCollision = !onlySkyZone && (actorRoot != null || (sm.CollideActors && sm.BlockActors));
				if ( (sm.Hidden && !wantsCollision) || sm.MeshRef.IsNull )
					continue;

				float sx = sm.DrawScale * sm.DrawScale3D.X;
				float sy = sm.DrawScale * sm.DrawScale3D.Y;
				float sz = sm.DrawScale * sm.DrawScale3D.Z;
				if ( MathF.Abs( sx ) < 1e-4f || MathF.Abs( sy ) < 1e-4f || MathF.Abs( sz ) < 1e-4f )
					continue;

				bool skeletal = string.Equals( sm.MeshRef.ClassName, "SkeletalMesh", StringComparison.OrdinalIgnoreCase );
				bool hasOverrides = sm.SkinOverrides != null && sm.SkinOverrides.Length > 0
					&& sm.SkinOverrides.Any( s => !s.IsNull );
				bool negativeDet = (sx * sy * sz) < 0f;
				bool needsFlippedCollision = wantsCollision && negativeDet;
				bool hasAmbientOwner = ambientSoundOwners != null && ambientSoundOwners.Contains( sm.Name );
				bool hasBakedColors = !skeletal && !sm.Hidden && !sm.Unlit && actorRoot == null
					&& sm.VertexColors != null && sm.VertexColors.Length > 0;
				bool batchVisual = hasBakedColors && !hasAmbientOwner;

				var scale = new Vector3( sx, sy, sz );
				var pivotOffset = -UnrealMath.ToPosition( sm.PrePivot ) * scale;
				var meshRot = UnrealMath.ToRotation( sm.Rotation );
				var meshPos = UnrealMath.ToPosition( sm.Location ) + meshRot * pivotOffset;
				var worldTransform = new Transform( meshPos, meshRot, scale );
				bool receivesProjectors = projectorReceivers != null && !onlySkyZone && !sm.Hidden && !skeletal && actorRoot == null;

				bool didBatchVisual = false;
				UnrealPackage batchedMeshPkg = null;
				UnrealStaticMeshData batchedMeshData = null;
				if ( batchVisual
					&& Host.TryResolveObject( pkg, sm.MeshRef, ".usx", out var bMeshPkg, out var bMeshExp, expectedClass: "StaticMesh" ) )
				{
					var meshData = ReadStaticMeshCached( bMeshPkg, bMeshExp );
					if ( meshData != null && meshData.Vertices.Length > 0 && meshData.Vertices.Length == sm.VertexColors.Length && meshData.Indices.Length > 0 )
					{
						var cellKey = onlySkyZone
							? (0, 0)
							: ((int)MathF.Floor( meshPos.x / BakedBatchCellSize ), (int)MathF.Floor( meshPos.y / BakedBatchCellSize ));
						if ( !bakedCells.TryGetValue( cellKey, out var cellBatches ) )
							bakedCells[cellKey] = cellBatches = new Dictionary<string, StaticMeshBatch>( StringComparer.OrdinalIgnoreCase );

						didBatchVisual = AppendBakedStaticMesh( pkg, bMeshPkg, sm, meshData, meshPos, meshRot, scale, negativeDet,
							cellBatches, onlySkyZone ? null : probeSamples );
						if ( didBatchVisual )
						{
							batchedMeshPkg = bMeshPkg;
							batchedMeshData = meshData;
							if ( !wantsCollision && !hasAmbientOwner )
							{
								if ( receivesProjectors )
									projectorReceivers.Add( new ProjectorMesh( sm, worldTransform, ProjectorMeshBounds( meshData, worldTransform ) ) );
								continue;
							}
						}
					}
				}

				Model model = null;
				if ( didBatchVisual && wantsCollision && batchedMeshData != null )
				{
					// Visuals are already baked into the cell batch; build a collision-only model without render meshes or materials.
					var colKey = (sm.MeshRef, needsFlippedCollision);
					if ( !collisionModelCache.TryGetValue( colKey, out model ) )
					{
						model = StaticMeshLoader.BuildCollisionModel( Host, batchedMeshPkg, batchedMeshData,
							$"{ModelPrefix}/col/{collisionModelCache.Count}", needsFlippedCollision );
						collisionModelCache[colKey] = model;
						if ( model != null ) _generatedModels.Add( model );
					}
				}
				else
				{
					UnrealPackage resolvedStaticPkg = null;
					UnrealExport resolvedStaticExp = null;
					UnrealStaticMeshData resolvedStaticData = null;
					bool individualBaked = false;
					if ( hasBakedColors && !didBatchVisual
						&& Host.TryResolveObject( pkg, sm.MeshRef, ".usx", out resolvedStaticPkg, out resolvedStaticExp, expectedClass: "StaticMesh" ) )
					{
						resolvedStaticData = ReadStaticMeshCached( resolvedStaticPkg, resolvedStaticExp );
						individualBaked = resolvedStaticData != null && resolvedStaticData.Vertices.Length == sm.VertexColors.Length;
					}
					var lighting = new MaterialOverrides( Unlit: sm.Unlit, AmbientGlow: sm.AmbientGlow / 255f, VertexLighting: individualBaked );
					bool hasLightingOverride = sm.Unlit || sm.AmbientGlow > 0 || individualBaked;

					string overrideKey = hasOverrides
						? string.Join( ',', sm.SkinOverrides.Select( s => $"{s.OwnerPackage?.PackageName ?? s.PackageName}.{s.ObjectPath}" ) )
						: string.Empty;

					string cacheKey = individualBaked
						? $"__baked__|{sm.Name}|{localModelIndex}"
						: $"{(skeletal ? "sk" : "sm")}|{sm.MeshRef.PackageName}.{sm.MeshRef.ObjectPath}|{overrideKey}|{(needsFlippedCollision ? 1 : 0)}|{(sm.Unlit ? 1 : 0)}|{sm.AmbientGlow}";

					if ( !modelCache.TryGetValue( cacheKey, out model ) )
					{
						if ( skeletal )
						{
							if ( !hasOverrides && !hasLightingOverride && Host.TryGetSkeletalMeshMountPath( sm.MeshRef, out var path ) )
								model = Model.Load( path );
							else if ( Host.TryResolveObject( pkg, sm.MeshRef, ".ukx", out var owner, out var export, expectedClass: "SkeletalMesh" ) )
							{
								model = SkeletalMeshLoader.BuildModel( Host, owner, export, $"{ModelPrefix}/sk/{localModelIndex++}", sm.SkinOverrides, pkg, overrides: lighting );
								if ( model != null ) _generatedModels.Add( model );
							}
						}
						else if ( !hasOverrides && !needsFlippedCollision && !hasLightingOverride && !sm.MeshRef.IsLocal
							&& Host.TryGetStaticMeshMountPath( sm.MeshRef, out var mountPath ) )
						{
							model = Model.Load( mountPath );
						}
						else if ( resolvedStaticExp != null
							|| Host.TryResolveObject( pkg, sm.MeshRef, ".usx", out resolvedStaticPkg, out resolvedStaticExp, expectedClass: "StaticMesh" ) )
						{
							resolvedStaticData ??= ReadStaticMeshCached( resolvedStaticPkg, resolvedStaticExp );
							string localName = $"{ModelPrefix}/sm/{localModelIndex++}";
							model = StaticMeshLoader.BuildModel(
								Host,
								resolvedStaticPkg,
								resolvedStaticExp,
								localName,
								hasOverrides ? sm.SkinOverrides : null,
								skinOwnerPkg: pkg,
								flipWindingForNegativeScale: needsFlippedCollision,
								overrides: lighting,
								instanceColors: individualBaked ? sm.VertexColors : null,
								preloaded: resolvedStaticData );

							if ( model != null )
								_generatedModels.Add( model );
						}

						modelCache[cacheKey] = model;
					}
				}

				if ( model == null || model == Model.Error )
					continue;

				if ( receivesProjectors )
				{
					var bounds = batchedMeshData != null
						? ProjectorMeshBounds( batchedMeshData, worldTransform )
						: model.Bounds.Transform( worldTransform );
					projectorReceivers.Add( new ProjectorMesh( sm, worldTransform, bounds ) );
				}

				var go = actorRoot;
				if ( actorRoot == null )
				{
					go = new GameObject( true, sm.Name ) { Parent = parent, IsStatic = true };
					go.LocalRotation = meshRot;
					go.LocalPosition = meshPos;
				}
				else if ( sm.PrePivot != default )
				{
					// Rotate the actor around its UE hinge. Only the mesh origin is offset.
					go = new GameObject( true, "Mesh" ) { Parent = actorRoot, LocalPosition = pivotOffset, LocalRotation = Rotation.Identity };
					CopyInteractiveTags( actorRoot, go );
				}
				go.LocalScale = scale;

				if ( !sm.Hidden && !didBatchVisual )
				{
					ModelRenderer mr;
					if ( skeletal )
					{
						var skin = go.AddComponent<SkinnedModelRenderer>();
						skin.Model = model;
						if ( !string.IsNullOrEmpty( sm.InitialAnimation ) )
						{
							skin.UseAnimGraph = false;
							skin.Sequence.Name = sm.InitialAnimation;
							skin.Sequence.Looping = true;
						}
						mr = skin;
					}
					else
					{
						mr = go.AddComponent<ModelRenderer>();
						mr.Model = model;
					}
					if ( onlySkyZone ) mr.RenderType = ModelRenderer.ShadowRenderType.Off;
				}

				if ( wantsCollision )
				{
					bool separate = model.GetData<UeStaticCollisionData>()?.SeparateLineMesh == true;
					bool ray = sm.BlockZeroExtentTraces, sweep = sm.BlockNonZeroExtentTraces;
					if ( sweep || (ray && !separate) || !sm.BlockActors )
					{
						var body = separate && ray && sweep ? CollisionChild( go, "Movement" ) : go;
						AddCollider( body, model, !separate && ray, sweep );
					}
					if ( separate && ray && sm.BlockActors )
					{
						var key = (sm.MeshRef, needsFlippedCollision);
						if ( !lineModels.TryGetValue( key, out var line ) )
						{
							if ( Host.TryResolveObject( pkg, sm.MeshRef, ".usx", out var owner, out var export, expectedClass: "StaticMesh" ) )
								line = StaticMeshLoader.BuildLineCollider( Host, owner, export, $"{ModelPrefix}/lines/{lineModels.Count}", needsFlippedCollision );
							lineModels.Add( key, line );
							if ( line != null ) _generatedModels.Add( line );
						}
						if ( line != null ) AddCollider( sweep ? CollisionChild( go, "Line" ) : go, line, true, false );
					}

					void AddCollider( GameObject owner, Model shape, bool lines, bool hulls )
					{
						if ( actorRoot != null && owner != go ) CopyInteractiveTags( actorRoot, owner );
						UeCollision.SetExtentTags( owner, lines, hulls );
						var col = owner.AddComponent<ModelCollider>( false );
						col.Model = shape;
						col.Static = actorRoot == null;
						col.IsTrigger = !sm.BlockActors;
						col.Enabled = sm.CollideActors;
					}
				}
			}
			catch ( Exception ex )
			{
				Log.Warning( $"Skipping mesh placement {pkg.PackageName}.{sm.Name}: {ex.Message}" );
			}
		}

		if ( bakedCells.Count > 0 )
		{
			var batchRoot = bakedCells.Count > 1
				? new GameObject( true, onlySkyZone ? "SkyStaticMeshes" : "WorldStaticMeshes" ) { Parent = parent, IsStatic = true }
				: null;

			foreach ( var (cell, cellBatches) in bakedCells )
			{
				string cellSuffix = bakedCells.Count > 1 ? $"_{cell.X}_{cell.Y}" : string.Empty;
				var builder = Model.Builder.WithName( $"{ModelPrefix}/staticmeshes{cellSuffix}" );
				int meshCount = 0;
				foreach ( var batch in cellBatches.Values )
				{
					if ( batch.Vertices.Count == 0 || batch.Indices.Count < 3 ) continue;
					var bounds = new BBox( batch.Min, batch.Max );
					var mesh = new Mesh( batch.Material ) { Bounds = bounds };
					mesh.CreateVertexBuffer( batch.Vertices.Count, batch.Vertices );
					mesh.CreateIndexBuffer( batch.Indices.Count, batch.Indices );
					builder.AddMesh( mesh );
					meshCount++;

					if ( batch.SecondaryMaterial != null )
					{
						var transMesh = new Mesh( batch.SecondaryMaterial ) { Bounds = bounds };
						transMesh.CreateVertexBuffer( batch.Vertices.Count, batch.Vertices );
						transMesh.CreateIndexBuffer( batch.Indices.Count, batch.Indices );
						builder.AddMesh( transMesh );
					}
				}

				if ( meshCount > 0 )
				{
					var combinedModel = builder.Create();
					_generatedModels.Add( combinedModel );
					var go = new GameObject( true, onlySkyZone ? $"SkyStaticMeshes{cellSuffix}" : $"WorldStaticMeshes{cellSuffix}" )
					{
						Parent = batchRoot ?? parent,
						IsStatic = true
					};
					var mr = go.AddComponent<ModelRenderer>();
					mr.Model = combinedModel;
					if ( onlySkyZone ) mr.RenderType = ModelRenderer.ShadowRenderType.Off;
				}
			}
		}
	}

	bool AppendBakedStaticMesh(
		UnrealPackage levelPkg,
		UnrealPackage meshPkg,
		UnrealStaticMeshPlacement sm,
		UnrealStaticMeshData meshData,
		Vector3 meshPos,
		Rotation meshRot,
		Vector3 scale,
		bool negativeDet,
		Dictionary<string, StaticMeshBatch> batches,
		List<BakedLightSample> probeSamples )
	{
		var uv0 = meshData.UvChannels.Length > 0 ? meshData.UvChannels[0] : null;
		var invScale = new Vector3( 1f / scale.x, 1f / scale.y, 1f / scale.z );
		var overrides = new MaterialOverrides( Unlit: false, AmbientGlow: sm.AmbientGlow / 255f, VertexLighting: true );
		bool hasAny = false;

		Vector3 samplePosSum = Vector3.Zero;
		Vector3 sampleColSum = Vector3.Zero;
		int sampleCount = 0;

		var transformedVerts = new UeStaticVertex[meshData.Vertices.Length];
		for ( int i = 0; i < meshData.Vertices.Length; i++ )
		{
			var v = meshData.Vertices[i];
			var localPos = UnrealMath.ToPosition( v.Position );
			var worldPos = meshPos + meshRot * (localPos * scale);
			var localNrm = UnrealMath.ToDirection( v.Normal );
			var worldNrm = (meshRot * (localNrm * invScale)).Normal;
			if ( worldNrm.LengthSquared < 0.001f ) worldNrm = Vector3.Up;

			var uv = uv0 != null && i < uv0.Length ? new Vector2( uv0[i].X, uv0[i].Y ) : Vector2.Zero;
			var ic = sm.VertexColors[i];
			var col = new Color32( ic.R, ic.G, ic.B, 255 );
			transformedVerts[i] = new UeStaticVertex( worldPos, worldNrm, uv, col );

			if ( probeSamples != null )
			{
				samplePosSum += worldPos;
				sampleColSum += new Vector3( ic.R / 255f, ic.G / 255f, ic.B / 255f );
				sampleCount++;
			}
		}

		if ( probeSamples != null && sampleCount > 0 )
		{
			var avgPos = samplePosSum / sampleCount;
			var avgCol = sampleColSum / sampleCount;
			probeSamples.Add( new BakedLightSample( avgPos, Vector3.Up, avgCol ) );
		}

		for ( int s = 0; s < meshData.Sections.Length; s++ )
		{
			var sec = meshData.Sections[s];
			int idxCount = sec.NumFaces * 3;
			if ( idxCount <= 0 || sec.FirstIndex + idxCount > meshData.Indices.Length )
				continue;

			UnrealObjectRef matRef = default;
			UnrealPackage matOwner = meshPkg;
			if ( s < meshData.Materials.Count )
				matRef = meshData.Materials[s].MaterialRef;
			if ( sm.SkinOverrides != null && s < sm.SkinOverrides.Length && !sm.SkinOverrides[s].IsNull )
			{
				matRef = sm.SkinOverrides[s];
				matOwner = matRef.OwnerPackage ?? levelPkg ?? meshPkg;
			}

			string matKey = matRef.IsNull
				? $"__default__|{overrides.Variant}"
				: $"{matRef.PackageName}.{matRef.ObjectPath}|{overrides.Variant}";

			if ( !batches.TryGetValue( matKey, out var batch ) )
			{
				var passes = Host.GetOrCreateMaterialPasses( matOwner, matRef, overrides );
				var mat = passes?.Primary;
				if ( mat == null )
				{
					mat = Material.Create( $"{ModelPrefix}/sm_default/{batches.Count}", "shaders/ue2.shader" );
					mat.SetFeature( "F_BAKED_LIGHTING", 2 );
					_generatedMaterials.Add( mat );
				}
				batch = new StaticMeshBatch( mat, passes?.Secondary );
				batches[matKey] = batch;
			}

			var remap = new Dictionary<int, int>();
			int AddVert( int srcIdx )
			{
				if ( remap.TryGetValue( srcIdx, out int dst ) ) return dst;
				dst = batch.Vertices.Count;
				remap[srcIdx] = dst;
				batch.AddVertex( transformedVerts[srcIdx] );
				return dst;
			}

			for ( int f = 0; f < sec.NumFaces; f++ )
			{
				int baseI = sec.FirstIndex + f * 3;
				int i0 = meshData.Indices[baseI];
				int i1 = meshData.Indices[baseI + 1];
				int i2 = meshData.Indices[baseI + 2];
				if ( i0 >= transformedVerts.Length || i1 >= transformedVerts.Length || i2 >= transformedVerts.Length )
					continue;

				batch.Indices.Add( AddVert( i0 ) );
				batch.Indices.Add( AddVert( negativeDet ? i2 : i1 ) );
				batch.Indices.Add( AddVert( negativeDet ? i1 : i2 ) );
				hasAny = true;
			}
		}

		return hasAny;
	}

	sealed class StaticMeshBatch( Material material, Material secondaryMaterial = null )
	{
		public Material Material { get; } = material;
		public Material SecondaryMaterial { get; } = secondaryMaterial;
		public List<UeStaticVertex> Vertices { get; } = new();
		public List<int> Indices { get; } = new();
		public Vector3 Min = new( float.MaxValue );
		public Vector3 Max = new( float.MinValue );

		public void AddVertex( UeStaticVertex v )
		{
			Vertices.Add( v );
			Min = Vector3.Min( Min, v.position );
			Max = Vector3.Max( Max, v.position );
		}
	}

	static GameObject CollisionChild( GameObject parent, string name )
		=> new GameObject( true, name ) { Parent = parent, LocalTransform = global::Transform.Zero, IsStatic = parent.IsStatic };

	static BBox ProjectorMeshBounds( UnrealStaticMeshData mesh, Transform transform )
	{
		var box = mesh.BoundingBox;
		if ( box.IsValid != 0 )
		{
			var a = UnrealMath.ToPosition( box.Min );
			var b = UnrealMath.ToPosition( box.Max );
			return new BBox( Vector3.Min( a, b ), Vector3.Max( a, b ) ).Transform( transform );
		}

		var min = new Vector3( float.MaxValue );
		var max = new Vector3( float.MinValue );
		foreach ( var vertex in mesh.Vertices )
		{
			var point = transform.PointToWorld( UnrealMath.ToPosition( vertex.Position ) );
			min = Vector3.Min( min, point );
			max = Vector3.Max( max, point );
		}
		return new BBox( min, max );
	}

	static readonly string[] InteractiveTags = [ "ue2_mover", "kf_door", "kf_trader_door", "kf_destructible", "kf_glass" ];

	static void CopyInteractiveTags( GameObject actor, GameObject child )
	{
		foreach ( var tag in InteractiveTags )
			if ( actor.Tags.Has( tag ) ) child.Tags.Add( tag );
	}

	static GameObject PlaceActor( UnrealMapActor actor, GameObject parent )
	{
		return new GameObject( true, actor.Name )
		{
			Parent = parent,
			LocalPosition = UnrealMath.ToPosition( actor.Location ),
			LocalRotation = UnrealMath.ToRotation( actor.Rotation ),
			IsStatic = false
		};
	}

	static T AddActor<T>( GameObject go, UnrealMapActor actor ) where T : UeMapActor, new()
	{
		var component = go.AddComponent<T>();
		component.ClassName = actor.ClassName;
		component.Tag = actor.Tag;
		component.Event = actor.Event;
		return component;
	}

	// The same handedness conversion as UnrealMath.ToRotation, retaining signed revolutions.
	static Angles ToKeyAngles( URotator r ) => new Angles( -r.Pitch, -r.Yaw, r.Roll ) * (360f / 65536f);

	void AddInteractiveMeshMetadata( UnrealPackage pkg, GameObject go, UnrealMapActor actor )
	{
		var p = actor.Properties;
		var kind = actor.Spec?.Kind;
		if ( kind is UnrealActorKind.Glass or UnrealActorKind.Destructible )
		{
			var destructible = AddActor<UeDestructible>( go, actor );
			bool glass = kind == UnrealActorKind.Glass;
			destructible.Health = p.GetInt( "Health", glass ? 50 : 0 );
			destructible.SurfaceType = p.GetInt( "SurfaceType" );
			go.Tags.Add( "kf_destructible" );
			if ( glass ) go.Tags.Add( "kf_glass" );
			return;
		}

		var mover = AddActor<UeMover>( go, actor );
		bool weldDoor = kind == UnrealActorKind.WeldableDoor;
		mover.Group = actor.Group;
		mover.IsTraderDoor = kind == UnrealActorKind.TraderDoor;
		mover.IsDoor = weldDoor || mover.IsTraderDoor;
		mover.IsWeldable = weldDoor && !p.GetBool( "bDisallowWeld" );
		mover.StartSealed = p.GetBool( "bStartSealed" );
		mover.MoveTime = p.GetFloat( "MoveTime", 1f );
		mover.StayOpenTime = p.GetFloat( "StayOpenTime", weldDoor ? 5f : 4f );
		mover.InitialState = p.GetString( "InitialState", "" );
		mover.OscillatingLoop = p.GetBool( "bOscillatingLoop" );
		mover.UseShortestRotation = p.GetBool( "bUseShortestRotation" );
		mover.ElevatorMoveSpeed = p.GetFloat( "ElevatorMoveSpeed" );
		mover.SurfaceType = p.GetInt( "SurfaceType" );
		mover.OpeningSound = SoundPath( "OpeningSound" );
		mover.ClosingSound = SoundPath( "ClosingSound" );
		mover.OpenedSound = SoundPath( "OpenedSound" );
		mover.ClosedSound = SoundPath( "ClosedSound" );

		// Mover.uc has 24 slots. Some placed actors start on a saved key beyond NumKeys.
		const int slots = 24;
		mover.NumKeys = Math.Clamp( p.GetInt( "NumKeys", 2 ), 1, slots );
		mover.InitialKey = Math.Clamp( p.GetInt( "KeyNum" ), 0, slots - 1 );
		int lastKey = Math.Max( mover.InitialKey, mover.NumKeys - 1 );
		foreach ( var prop in p )
		{
			if ( prop.ArrayIndex < slots && (prop.Name.Equals( "KeyPos", StringComparison.OrdinalIgnoreCase )
				|| prop.Name.Equals( "KeyRot", StringComparison.OrdinalIgnoreCase )) )
				lastKey = Math.Max( lastKey, prop.ArrayIndex );
			else if ( prop.ArrayIndex < 8 && prop.Name.Equals( "ElevatorFloorTags", StringComparison.OrdinalIgnoreCase )
				&& !string.IsNullOrEmpty( prop.StringValue ) && !prop.StringValue.Equals( "None", StringComparison.OrdinalIgnoreCase ) )
			{
				while ( mover.ElevatorFloorTags.Count <= prop.ArrayIndex )
					mover.ElevatorFloorTags.Add( "" );
				mover.ElevatorFloorTags[prop.ArrayIndex] = prop.StringValue;
				lastKey = Math.Max( lastKey, prop.ArrayIndex );
			}
		}
		for ( int i = 0; i <= lastKey; i++ )
		{
			mover.KeyPositions.Add( i == 0 ? Vector3.Zero : UnrealMath.ToPosition( p.Find( "KeyPos", i )?.Vec3Value ?? default ) );
			mover.KeyRotations.Add( ToKeyAngles( p.Find( "KeyRot", i )?.RotatorValue ?? default ) );
		}
		var delta = mover.KeyPositions[mover.InitialKey];
		var angles = mover.KeyRotations[mover.InitialKey];
		mover.BasePosition = p.Find( "BasePos" ) is { } pos ? UnrealMath.ToPosition( pos.Vec3Value ) : go.LocalPosition - delta;
		mover.BaseAngles = p.Find( "BaseRot" ) is { } rot ? ToKeyAngles( rot.RotatorValue ) : ToKeyAngles( actor.Rotation ) - angles;
		go.LocalPosition = mover.BasePosition + delta;
		go.LocalRotation = (mover.BaseAngles + angles).ToRotation();
		go.Tags.Add( "ue2_mover" );
		if ( mover.IsDoor ) go.Tags.Add( "kf_door" );
		if ( mover.IsTraderDoor ) go.Tags.Add( "kf_trader_door" );

		string SoundPath( string field )
		{
			var prop = p.Find( field );
			if ( prop == null || prop.IntValue == 0 ) return p.GetString( field, "" );
			var owner = prop.SourcePackage ?? pkg;
			var reference = owner.ResolveRef( prop.IntValue );
			if ( Host.TryGetSoundMountPath( reference, loop: false, out var path ) ) return path;
			var first = Host.GetNotifySoundPaths( owner, reference ).FirstOrDefault();
			return !string.IsNullOrEmpty( first ) ? first : p.GetString( field, "" );
		}
	}

	void BuildPointActors( UnrealPackage pkg, List<UnrealMapActor> actors, UnrealMapActor levelMusic, Dictionary<string, List<UVec3>> targets )
	{
		if ( actors.Count == 0 && levelMusic == null ) return;
		var parent = new GameObject( true, "GameplayMarkers" );
		bool hasMusicTrigger = false;
		foreach ( var actor in actors )
		{
			GameObject go = null;
			try
			{
				go = PlaceActor( actor, parent );
				var kind = actor.Spec?.Kind;
				switch ( kind )
				{
					case UnrealActorKind.MusicTrigger:
						AddMusic( go, actor, levelMusic );
						hasMusicTrigger = true;
						break;
					case UnrealActorKind.Pickup:
						var pickup = AddActor<UePickupSpawn>( go, actor );
						pickup.ForceDefaultItems = actor.Properties.GetBool( "bForceDefault", true );
						foreach ( var prop in actor.Properties.Where( p => p.ArrayIndex is >= 0 and < 11 ) )
						{
							if ( prop.Name == "PickupClasses" )
							{
								var type = (prop.SourcePackage ?? pkg).ResolveRef( prop.IntValue );
								pickup.ItemClassOverrides.Add( prop.ArrayIndex + "=" + (type.IsNull ? "" : type.PackageName + "." + type.ObjectPath) );
							}
							else if ( prop.Name == "PickupWeight" ) pickup.ItemWeightOverrides.Add( prop.ArrayIndex + "=" + prop.IntValue );
						}
						if ( actor.SceneTag != null ) go.Tags.Add( actor.SceneTag );
						break;
					default:
						var marker = AddActor<UeMapMarker>( go, actor );
						if ( actor.Export != null && !string.IsNullOrEmpty( pkg.RelativePath )
							&& actor.Spec?.ClassName is not ("ScriptedSequence" or "ScriptedTrigger" or "TriggeredCondition" or "PlayerStart") )
						{
							var clsRef = pkg.ResolveRef( actor.Export.ClassIndex );
							if ( clsRef.LocalExport != null || actor.Spec?.ClassName is "Counter" or "Dispatcher" or "TimedTrigger" or "Trigger" )
							{
								marker.ScriptSource = pkg.RelativePath;
								marker.ScriptExport = actor.Export.Index + 1;
							}
						}
						marker.CollisionRadius = actor.CollisionRadius * UnrealMath.UnitScale;
						marker.CollisionHeight = actor.CollisionHeight * UnrealMath.UnitScale;
						if ( kind == UnrealActorKind.UseTrigger && marker.CollisionRadius > 0 && marker.CollisionHeight > 0 )
						{
							// UE cylinders stay vertical even on pitched/rolled directional triggers.
							var body = go;
							if ( actor.Rotation.Pitch != 0 || actor.Rotation.Roll != 0 )
								body = new GameObject( true, "UseCylinder" ) { Parent = go, LocalPosition = Vector3.Zero, LocalRotation = go.LocalRotation.Inverse };
							var cylinder = body.AddComponent<HullCollider>( false );
							cylinder.Type = HullCollider.PrimitiveType.Cylinder;
							cylinder.Radius = marker.CollisionRadius;
							cylinder.Height = 2f * marker.CollisionHeight;
							cylinder.Slices = 32;
							cylinder.Static = true;
							cylinder.IsTrigger = true;
							cylinder.Enabled = actor.Properties.GetBool( "bCollideActors", true );
						}
						if ( actor.Spec?.ClassName is "ScriptedSequence" or "ScriptedTrigger" )
						{
							marker.PawnlessSequence = actor.Spec.ClassName == "ScriptedTrigger";
							marker.SequenceActions = ReadSequenceActions( pkg, actor, targets );
						}
						if ( actor.Spec?.ClassName == "TriggeredCondition" )
						{
							marker.IsScriptCondition = true;
							marker.ConditionInitiallyEnabled = actor.Properties.GetBool( "bEnabled" );
							marker.ConditionToggles = actor.Properties.GetBool( "bToggled" );
							marker.ConditionTriggerControlled = actor.Properties.GetBool( "bTriggerControlled" );
						}
						marker.ScriptPawnClass = actor.ScriptPawnClass;
						marker.AIScriptTag = actor.Properties.GetString( "AIScriptTag" );
						marker.WaveSpawnPeriod = actor.Properties.GetFloat( "WaveSpawnPeriod", -1f );
						marker.Url = actor.Properties.GetString( "URL", "" );
						marker.TargetTag = kind switch
						{
							UnrealActorKind.Teleporter => marker.Url,
							UnrealActorKind.DirectionPointer => actor.Properties.GetString( "NextPointer",
								string.IsNullOrEmpty( actor.Event ) ? actor.Tag : actor.Event ),
							_ => actor.Event
						};
						if ( actor.SceneTag != null ) go.Tags.Add( actor.SceneTag );
						break;
				}
			}
			catch ( Exception ex )
			{
				go?.Destroy();
				Log.Warning( $"Skipping point actor {pkg.PackageName}.{actor.Name}: {ex.Message}" );
			}
		}
		if ( !hasMusicTrigger && levelMusic != null )
		{
			GameObject go = null;
			try
			{
				go = PlaceActor( levelMusic, parent );
				AddMusic( go, levelMusic, null );
			}
			catch ( Exception ex )
			{
				go?.Destroy();
				Log.Warning( $"Skipping level music for {_mapName}: {ex.Message}" );
			}
		}
	}

	void AddMusic( GameObject go, UnrealMapActor actor, UnrealMapActor levelMusic )
	{
		var config = go.AddComponent<UeMusicConfig>();
		config.Tag = actor.Tag;
		config.CalmSong = actor.Properties.GetString( "Song", "" );
		if ( string.IsNullOrWhiteSpace( config.CalmSong ) )
			config.CalmSong = levelMusic?.Properties.GetString( "Song" ) ?? "";
		config.CombatSong = actor.Properties.GetString( "CombatSong", "" );
		config.CalmSoundPath = MusicPath( config.CalmSong );
		config.CombatSoundPath = MusicPath( config.CombatSong );
		go.Tags.Add( actor.SceneTag ?? "ue2_music_config" );

		string MusicPath( string song )
		{
			if ( string.IsNullOrWhiteSpace( song ) ) return "";
			song = song.Trim();
			if ( song.Equals( "None", StringComparison.OrdinalIgnoreCase ) ) return "";
			string file = song.ToLowerInvariant();
			if ( !file.EndsWith( ".ogg" ) ) file += ".ogg";
			return $"mount://{Host.Ident}/music/{file}.vsnd";
		}
	}

	void BuildSpawnPoints( List<UnrealPlayerStart> starts )
	{
		foreach ( var ps in starts )
		{
			var go = new GameObject( true, ps.Name );
			go.WorldPosition = UnrealMath.ToPosition( ps.Location );
			go.WorldRotation = UnrealMath.ToRotation( ps.Rotation );
			var start = go.AddComponent<UePlayerStart>();
			start.ClassName = "PlayerStart";
			start.Tag = ps.Tag;
			start.Event = ps.Event;
			start.InitiallyEnabled = ps.Enabled;
			start.Map = _mapName;
			if ( ps.Enabled )
			{
				go.AddComponent<SpawnPoint>();
				go.Tags.Add( "spawn", "info_player_start" );
			}
		}
	}
}

using UnrealEngine2.Unreal;

namespace UnrealEngine2;

public sealed partial class MapLoader
{
	void BuildWorldBsp( UnrealPackage pkg, UnrealBspModel bsp, UnrealSkyZone sky, bool onlySkyZone, GameObject parent,
		DecodedLightMap[] lightMaps = null )
	{
		if ( bsp == null || bsp.Nodes.Length == 0 || bsp.Points.Length == 0 )
			return;

		var batches = new Dictionary<string, BspBatch>( StringComparer.OrdinalIgnoreCase );
		var allCollisionVerts = new List<Vector3>();
		var allCollisionIndices = new List<int>();
		int bspMatIndex = 0;

		for ( int n = 0; n < bsp.Nodes.Length; n++ )
		{
			var node = bsp.Nodes[n];
			if ( node.NumVertices < 3 ) continue;
			if ( node.SurfIndex < 0 || node.SurfIndex >= bsp.Surfs.Length ) continue;
			if ( node.VertPoolIndex < 0 || node.VertPoolIndex + node.NumVertices > bsp.Verts.Length ) continue;

			bool inSky = IsBspNodeInSkyZone( sky, node );
			if ( onlySkyZone != inSky )
				continue;

			var surf = bsp.Surfs[node.SurfIndex];
			var pf = surf.PolyFlags;

			// Evaluate render visibility and solid collision independently (invisible solid brushes still collide!)
			bool isBackdropOrPortal = pf.HasFlag( UnrealPolyFlags.FakeBackdrop )
				|| pf.HasFlag( UnrealPolyFlags.Portal )
				|| pf.HasFlag( UnrealPolyFlags.Mirror );

			bool visible = !isBackdropOrPortal && !pf.HasFlag( UnrealPolyFlags.Invisible );
			bool solid = !onlySkyZone && !pf.HasFlag( UnrealPolyFlags.Portal ) && !pf.HasFlag( UnrealPolyFlags.NotSolid );

			if ( !visible && !solid )
				continue;

			BspBatch batch = null;
			float texW = 256f, texH = 256f;
			UVec3 basePt = default;
			UVec3 texU = new( 1, 0, 0 );
			UVec3 texV = new( 0, 1, 0 );
			Vector3 nrm = Vector3.Up;
			BspSection section = null;
			int lmTexIdx = -1;

			if ( visible )
			{
				bool twoSided = pf.HasFlag( UnrealPolyFlags.TwoSided );
				bool masked = pf.HasFlag( UnrealPolyFlags.Masked );
				bool translucent = pf.HasFlag( UnrealPolyFlags.Translucent );
				bool unlit = pf.HasFlag( UnrealPolyFlags.Unlit );
				bool modulated = pf.HasFlag( UnrealPolyFlags.Modulated );

				if ( node.SectionIndex >= 0 && node.SectionIndex < bsp.Sections.Length )
				{
					var cand = bsp.Sections[node.SectionIndex];
					if ( node.FirstVertex >= 0 && node.FirstVertex + node.NumVertices <= cand.Vertices.Length )
					{
						section = cand;
						if ( !unlit && lightMaps != null
							&& cand.LightMapTextureIndex >= 0 && cand.LightMapTextureIndex < lightMaps.Length
							&& lightMaps[cand.LightMapTextureIndex]?.GpuTexture != null )
						{
							lmTexIdx = cand.LightMapTextureIndex;
						}
					}
				}

				string materialPath = surf.MaterialRef.IsNull ? "__default__" : $"{surf.MaterialRef.PackageName}.{surf.MaterialRef.ObjectPath}";
				string matKey = $"{materialPath}|{(twoSided ? 1 : 0)}{(masked ? 1 : 0)}{(translucent ? 1 : 0)}{(unlit ? 1 : 0)}{(modulated ? 1 : 0)}|{lmTexIdx}";

				if ( !batches.TryGetValue( matKey, out batch ) )
				{
					var overrides = new MaterialOverrides( twoSided, masked, translucent, unlit, Modulated: modulated );
					MaterialPasses passes = null;
					try
					{
						if ( lmTexIdx >= 0 )
						{
							var lmTex = lightMaps[lmTexIdx].GpuTexture;
							if ( !surf.MaterialRef.IsNull )
								passes = MaterialLoader.BuildMaterialPasses( Host, pkg, surf.MaterialRef, $"{ModelPrefix}/bspmat/{bspMatIndex++}", overrides, lmTex );
							if ( passes?.Primary != null ) _generatedMaterials.Add( passes.Primary );
							if ( passes?.Secondary != null ) _generatedMaterials.Add( passes.Secondary );
						}
						else passes = Host.GetOrCreateMaterialPasses( pkg, surf.MaterialRef, overrides );
					}
					catch ( Exception ex )
					{
						Log.Warning( $"Using fallback BSP material for {_mapName}: {materialPath}: {ex.Message}" );
					}

					var mat = passes?.Primary;
					if ( mat == null )
					{
						mat = Material.Create( $"{ModelPrefix}/bsp_default/{bspMatIndex++}", "shaders/ue2.shader" );
						if ( modulated )
						{
							mat.SetFeature( "F_TRANSLUCENT", 1 );
							mat.SetFeature( "F_MODULATE_BLEND", 1 );
						}
						else if ( lmTexIdx >= 0 )
						{
							mat.SetFeature( "F_BAKED_LIGHTING", 1 );
							mat.Set( "g_tLightMap", lightMaps[lmTexIdx].GpuTexture );
						}
						_generatedMaterials.Add( mat );
					}
					batch = new BspBatch( mat, passes?.Secondary );
					batches[matKey] = batch;
				}

				(texW, texH) = Host.GetTextureDimensions( pkg, surf.MaterialRef );

				if ( surf.BasePointIndex >= 0 && surf.BasePointIndex < bsp.Points.Length )
					basePt = bsp.Points[surf.BasePointIndex];
				if ( surf.TextureUIndex >= 0 && surf.TextureUIndex < bsp.Vectors.Length )
					texU = bsp.Vectors[surf.TextureUIndex];
				if ( surf.TextureVIndex >= 0 && surf.TextureVIndex < bsp.Vectors.Length )
					texV = bsp.Vectors[surf.TextureVIndex];

				var rawNrm = surf.NormalIndex >= 0 && surf.NormalIndex < bsp.Vectors.Length
					? bsp.Vectors[surf.NormalIndex]
					: new UVec3( surf.Plane.X, surf.Plane.Y, surf.Plane.Z );
				nrm = UnrealMath.ToDirection( rawNrm ).Normal;
				if ( nrm.LengthSquared < 0.001f ) nrm = Vector3.Up;
			}

			int baseVertIdx = batch?.Vertices.Count ?? 0;
			int colBaseIdx = allCollisionVerts.Count;
			int validVerts = 0;

			for ( int i = 0; i < node.NumVertices; i++ )
			{
				int pIdx = bsp.Verts[node.VertPoolIndex + i].PointIndex;
				if ( pIdx < 0 || pIdx >= bsp.Points.Length ) continue;

				var uePt = bsp.Points[pIdx];
				var pos = UnrealMath.ToPosition( uePt );

				if ( visible )
				{
					float u;
					float v;
					Vector2 lmUv = Vector2.Zero;
					if ( section != null )
					{
						var sv = section.Vertices[node.FirstVertex + i];
						float dpx = sv.Position.X - uePt.X;
						float dpy = sv.Position.Y - uePt.Y;
						float dpz = sv.Position.Z - uePt.Z;
						if ( dpx * dpx + dpy * dpy + dpz * dpz <= 0.25f )
						{
							u = sv.U;
							v = sv.V;
						}
						else
						{
							float dx = uePt.X - basePt.X;
							float dy = uePt.Y - basePt.Y;
							float dz = uePt.Z - basePt.Z;
							u = (dx * texU.X + dy * texU.Y + dz * texU.Z) / texW;
							v = (dx * texV.X + dy * texV.Y + dz * texV.Z) / texH;
						}
						if ( lmTexIdx >= 0 )
							lmUv = new Vector2( sv.LightMapU, sv.LightMapV );
					}
					else
					{
						float dx = uePt.X - basePt.X;
						float dy = uePt.Y - basePt.Y;
						float dz = uePt.Z - basePt.Z;
						u = (dx * texU.X + dy * texU.Y + dz * texU.Z) / texW;
						v = (dx * texV.X + dy * texV.Y + dz * texV.Z) / texH;
					}
					batch.AddVertex( new UeBspVertex( pos, nrm, new Vector2( u, v ), lmUv, Color.White ) );
				}

				if ( solid )
					allCollisionVerts.Add( pos );

				validVerts++;
			}

			if ( validVerts < 3 ) continue;

			// BSP polygon vertices in UE2 are wound so (0, k+1, k) faces along the surface normal after Y-mirror
			for ( int k = 1; k < validVerts - 1; k++ )
			{
				if ( visible )
				{
					batch.Indices.Add( baseVertIdx );
					batch.Indices.Add( baseVertIdx + k + 1 );
					batch.Indices.Add( baseVertIdx + k );
				}

				if ( solid )
				{
					allCollisionIndices.Add( colBaseIdx );
					allCollisionIndices.Add( colBaseIdx + k + 1 );
					allCollisionIndices.Add( colBaseIdx + k );
				}
			}
		}

		if ( batches.Count == 0 && allCollisionIndices.Count < 3 )
			return;

		var builder = Model.Builder.WithName( $"{ModelPrefix}/bsp" );

		foreach ( var batch in batches.Values )
		{
			if ( batch.Vertices.Count == 0 || batch.Indices.Count < 3 )
				continue;

			var bounds = new BBox( batch.Min, batch.Max );
			var mesh = new Mesh( batch.Material ) { Bounds = bounds };
			mesh.CreateVertexBuffer( batch.Vertices.Count, batch.Vertices );
			mesh.CreateIndexBuffer( batch.Indices.Count, batch.Indices );
			builder.AddMesh( mesh );

			if ( batch.SecondaryMaterial != null )
			{
				var transMesh = new Mesh( batch.SecondaryMaterial ) { Bounds = bounds };
				transMesh.CreateVertexBuffer( batch.Vertices.Count, batch.Vertices );
				transMesh.CreateIndexBuffer( batch.Indices.Count, batch.Indices );
				builder.AddMesh( transMesh );
			}
		}

		if ( allCollisionIndices.Count >= 3 )
		{
			var colVerts = allCollisionVerts.ToArray();
			var colIdx = allCollisionIndices.ToArray();
			builder.AddTraceMesh( colVerts, colIdx );
			builder.AddCollisionMesh( colVerts, colIdx );
		}

		var worldModel = builder.Create();
		_generatedModels.Add( worldModel );

		var go = new GameObject( true, onlySkyZone ? "SkyBSP" : "WorldBSP" ) { IsStatic = true };
		if ( parent != null ) go.Parent = parent;
		var mr = go.AddComponent<ModelRenderer>();
		mr.Model = worldModel;
		if ( onlySkyZone )
		{
			mr.RenderType = ModelRenderer.ShadowRenderType.Off;
		}
		else if ( allCollisionIndices.Count >= 3 )
		{
			var collider = go.AddComponent<ModelCollider>();
			collider.Model = worldModel;
			collider.Static = true;
		}
	}

	void BuildTerrains( UnrealPackage pkg, List<UnrealTerrainActor> terrains, List<ProjectorTerrain> projectorReceivers,
		List<BakedLightSample> probeSamples = null, Dictionary<(string, int), UnrealStaticMeshData> parsedStaticMeshes = null )
	{
		const int MaxSplatLayers = 8;

		foreach ( var terrain in terrains )
		{
			try
			{
				BuildTerrain( pkg, terrain, projectorReceivers, probeSamples, parsedStaticMeshes, MaxSplatLayers );
			}
			catch ( Exception ex )
			{
				Log.Warning( $"Skipping terrain {pkg.PackageName}.{terrain.Name}: {ex.Message}" );
			}
		}
	}

	static bool GetQuadBit( int[] bitmap, int quadIdx, bool defaultVal )
	{
		if ( bitmap == null || bitmap.Length == 0 ) return defaultVal;
		int word = quadIdx >> 5;
		if ( word < 0 || word >= bitmap.Length ) return defaultVal;
		return (bitmap[word] & (1 << (quadIdx & 31))) != 0;
	}

	static byte SampleAlphaBilinear( byte[] alpha, int aw, int ah, int sx, int sy, int dstW, int dstH )
	{
		if ( aw == dstW && ah == dstH )
			return alpha[sy * aw + sx];

		float fx = ((sx + 0.5f) * aw / dstW) - 0.5f;
		float fy = ((sy + 0.5f) * ah / dstH) - 0.5f;
		int x0 = Math.Clamp( (int)MathF.Floor( fx ), 0, aw - 1 );
		int y0 = Math.Clamp( (int)MathF.Floor( fy ), 0, ah - 1 );
		int x1 = Math.Clamp( x0 + 1, 0, aw - 1 );
		int y1 = Math.Clamp( y0 + 1, 0, ah - 1 );
		float tx = Math.Clamp( fx - x0, 0f, 1f );
		float ty = Math.Clamp( fy - y0, 0f, 1f );

		float a00 = alpha[y0 * aw + x0];
		float a10 = alpha[y0 * aw + x1];
		float a01 = alpha[y1 * aw + x0];
		float a11 = alpha[y1 * aw + x1];
		float top = a00 + (a10 - a00) * tx;
		float bot = a01 + (a11 - a01) * tx;
		return (byte)Math.Clamp( (int)MathF.Round( top + (bot - top) * ty ), 0, 255 );
	}

	void BuildTerrain( UnrealPackage pkg, UnrealTerrainActor terrain, List<ProjectorTerrain> projectorReceivers,
		List<BakedLightSample> probeSamples, Dictionary<(string, int), UnrealStaticMeshData> parsedStaticMeshes, int MaxSplatLayers )
	{
			if ( !Host.TryResolveObject( pkg, terrain.HeightmapRef, ".utx", out var hmPkg, out var hmExp, classPredicate: UnrealEngine2Mount.IsTextureClass ) )
				return;

			var hm = UnrealTexture.ReadTexture( hmPkg, hmExp );
			if ( hm.Mips.Count == 0 ) return;

			var mip = hm.Mips[0];
			int w = mip.Width;
			int h = mip.Height;
			if ( w < 2 || h < 2 || w > 1024 || h > 1024 ) return;

			bool hasSerializedVerts = terrain.SerializedVertices != null && terrain.SerializedVertices.Length == w * h;
			bool isG16 = hm.Format == UnrealTextureFormat.G16 && mip.Data.Length >= w * h * 2;
			bool is8Bit = mip.Data.Length >= w * h;
			if ( !hasSerializedVerts && !isG16 && !is8Bit ) return;

			float sz = terrain.TerrainScale.Z / 256f;
			// UE2 ATerrainInfo centers the grid at w/2, h/2 (not (w-1)/2)
			float halfX = w * terrain.TerrainScale.X * 0.5f;
			float halfY = h * terrain.TerrainScale.Y * 0.5f;

			var positions = new Vector3[w * h];
			for ( int py = 0; py < h; py++ )
			{
				for ( int px = 0; px < w; px++ )
				{
					int idx = py * w + px;
					UVec3 uePos;
					if ( hasSerializedVerts )
					{
						uePos = terrain.SerializedVertices[idx];
					}
					else
					{
						float hVal = isG16
							? (BitConverter.ToUInt16( mip.Data, idx * 2 ) - 32768f) * sz
							: (mip.Data[idx] - 128f) * terrain.TerrainScale.Z;
						uePos = new UVec3(
							terrain.Location.X + (px * terrain.TerrainScale.X - halfX),
							terrain.Location.Y + (py * terrain.TerrainScale.Y - halfY),
							terrain.Location.Z + hVal );
					}

					positions[idx] = UnrealMath.ToPosition( uePos );
				}
			}

			// Compute smooth vertex normals facing +Z (or -Z if Inverted)
			var normals = new Vector3[w * h];
			for ( int py = 0; py < h; py++ )
			{
				for ( int px = 0; px < w; px++ )
				{
					int l = py * w + Math.Max( 0, px - 1 );
					int ri = py * w + Math.Min( w - 1, px + 1 );
					int d = Math.Max( 0, py - 1 ) * w + px;
					int u = Math.Min( h - 1, py + 1 ) * w + px;

					var dx = positions[ri] - positions[l];
					var dy = positions[u] - positions[d];
					var n = Vector3.Cross( dy, dx );
					if ( terrain.Inverted )
					{
						if ( n.z > 0f ) n = -n;
					}
					else
					{
						if ( n.z < 0f ) n = -n;
					}
					normals[py * w + px] = n.LengthSquared > 1e-6f ? n.Normal : (terrain.Inverted ? Vector3.Down : Vector3.Up);
				}
			}

			// Emit one unified terrain mesh (preserving visibility holes & edge-turn diagonals)
			var indices = new List<int>( (w - 1) * (h - 1) * 6 );
			for ( int py = 0; py < h - 1; py++ )
			{
				for ( int px = 0; px < w - 1; px++ )
				{
					int quadIdx = py * w + px;
					if ( !GetQuadBit( terrain.QuadVisibilityBitmap, quadIdx, defaultVal: true ) )
						continue;

					bool edgeTurned = GetQuadBit( terrain.EdgeTurnBitmap, quadIdx, defaultVal: false );

					int i00 = py * w + px;
					int i10 = i00 + 1;
					int i01 = i00 + w;
					int i11 = i01 + 1;

					// Emit CCW up-facing (+Z) triangles after Y-mirror (flipped if Inverted).
					int t0a, t0b, t0c, t1a, t1b, t1c;
					if ( !edgeTurned )
					{
						t0a = i00; t0b = i11; t0c = i10;
						t1a = i00; t1b = i01; t1c = i11;
					}
					else
					{
						t0a = i00; t0b = i01; t0c = i10;
						t1a = i10; t1b = i01; t1c = i11;
					}

					if ( terrain.Inverted )
					{
						(t0b, t0c) = (t0c, t0b);
						(t1b, t1c) = (t1c, t1b);
					}

					indices.Add( t0a ); indices.Add( t0b ); indices.Add( t0c );
					indices.Add( t1a ); indices.Add( t1b ); indices.Add( t1c );
				}
			}

			if ( indices.Count < 3 )
				return;

			// Build unified vertex buffer storing grid-space (px, py) in TexCoord for exact splatmap & per-layer UVs
			bool hasBakedVertexColors = terrain.VertexColors != null && terrain.VertexColors.Length == w * h
				&& terrain.VertexColors.Any( c => c.R > 0 || c.G > 0 || c.B > 0 );
			var verts = new UeStaticVertex[w * h];
			var minPos = new Vector3( float.MaxValue );
			var maxPos = new Vector3( float.MinValue );
			for ( int py = 0; py < h; py++ )
			{
				for ( int px = 0; px < w; px++ )
				{
					int idx = py * w + px;
					var pos = positions[idx];
					Color32 vertCol = Color.White;
					if ( hasBakedVertexColors )
					{
						var vc = terrain.VertexColors[idx];
						vertCol = new Color32( vc.R, vc.G, vc.B, 255 );
						if ( probeSamples != null && (px & 3) == 0 && (py & 3) == 0
							&& GetQuadBit( terrain.QuadVisibilityBitmap, idx, defaultVal: true ) )
						{
							probeSamples.Add( new BakedLightSample( pos, normals[idx], new Vector3( vc.R / 255f, vc.G / 255f, vc.B / 255f ) ) );
						}
					}
					verts[idx] = new UeStaticVertex( pos, normals[idx], new Vector2( px, py ), vertCol );
					minPos = Vector3.Min( minPos, pos );
					maxPos = Vector3.Max( maxPos, pos );
				}
			}

			// Decode up to 8 layer alpha maps and pack into two RGBA8 splatmaps for smooth GPU alpha splatting
			int layerCount = Math.Clamp( terrain.Layers.Count, 1, MaxSplatLayers );
			var layerAlphaMaps = new (byte[] Alpha, int W, int H)[layerCount];
			int splatW = w;
			int splatH = h;

			for ( int li = 1; li < layerCount; li++ )
			{
				var aRef = terrain.Layers[li].AlphaMapRef;
				if ( aRef.IsNull || !Host.TryResolveObject( pkg, aRef, ".utx", out var aPkg, out var aExp, classPredicate: UnrealEngine2Mount.IsTextureClass ) )
					continue;
				var aTex = UnrealTexture.ReadTexture( aPkg, aExp );
				if ( aTex.Mips.Count == 0 ) continue;
				var aMip = aTex.Mips[0];
				var alpha = DecodeTerrainAlphaMap( aTex, aMip );
				if ( alpha == null ) continue;
				layerAlphaMaps[li] = (alpha, aMip.Width, aMip.Height);
				splatW = Math.Max( splatW, aMip.Width );
				splatH = Math.Max( splatH, aMip.Height );
			}

			splatW = Math.Clamp( splatW, 2, 1024 );
			splatH = Math.Clamp( splatH, 2, 1024 );

			var splat0Bytes = new byte[splatW * splatH * 4];
			var splat1Bytes = new byte[splatW * splatH * 4];

			for ( int sy = 0; sy < splatH; sy++ )
			{
				for ( int sx = 0; sx < splatW; sx++ )
				{
					int dst = (sy * splatW + sx) * 4;
					splat0Bytes[dst] = 255; // Base layer 0 is always opaque in UE2

					for ( int li = 1; li < layerCount; li++ )
					{
						var (alpha, aw, ah) = layerAlphaMaps[li];
						byte val = (alpha != null && aw > 0 && ah > 0)
							? SampleAlphaBilinear( alpha, aw, ah, sx, sy, splatW, splatH )
							: (byte)0;

						if ( li < 4 )
							splat0Bytes[dst + li] = val;
						else
							splat1Bytes[dst + (li - 4)] = val;
					}
				}
			}

			string terrainKey = $"{ModelPrefix}/terrain/{terrain.Name.ToLowerInvariant()}";
			var splat0Tex = Texture.Create( splatW, splatH, ImageFormat.RGBA8888 )
				.WithName( $"{terrainKey}/splat0" )
				.WithStaticUsage()
				.WithData( splat0Bytes )
				.Finish();
			var splat1Tex = Texture.Create( splatW, splatH, ImageFormat.RGBA8888 )
				.WithName( $"{terrainKey}/splat1" )
				.WithStaticUsage()
				.WithData( splat1Bytes )
				.Finish();
			_generatedTextures.Add( splat0Tex );
			_generatedTextures.Add( splat1Tex );

			var mat = Material.Create( $"{terrainKey}/mat", "shaders/ue2_terrain.shader" );
			mat.Set( "g_tSplat0", splat0Tex );
			mat.Set( "g_tSplat1", splat1Tex );
			mat.Set( "g_vTerrainInfo", new Vector4( w, h, layerCount, 0f ) );
			mat.Set( "g_flHasBakedVertexLighting", hasBakedVertexColors ? 1f : 0f );

			var gridOrigin = new UVec3( terrain.Location.X - halfX, terrain.Location.Y - halfY, terrain.Location.Z );
			// Mesh positions are local s&box units (Y mirrored). The authored matrix consumes UE world units.
			static Vector4 ToMeshRow( UPlane row ) => new( row.X / UnrealMath.UnitScale, -row.Y / UnrealMath.UnitScale,
				row.Z / UnrealMath.UnitScale, row.W );
			for ( int li = 0; li < MaxSplatLayers; li++ )
			{
				var layer = li < terrain.Layers.Count ? terrain.Layers[li] : null;
				var layerTex = layer == null ? null : Host.ResolveMaterialToTexture( pkg, layer.TextureRef );
				mat.Set( $"g_tLayer{li}", layerTex ?? Texture.White );
				if ( layer == null ) continue;
				var (u, v) = layer.GetWorldToUv( terrain.TerrainScale, gridOrigin );
				mat.Set( $"g_vLayerUvU{li}", ToMeshRow( u ) );
				mat.Set( $"g_vLayerUvV{li}", ToMeshRow( v ) );
			}

			_generatedMaterials.Add( mat );

			var idxArr = indices.ToArray();
			projectorReceivers?.Add( new ProjectorTerrain( positions, idxArr, new BBox( minPos, maxPos ) ) );
			var mesh = new Mesh( mat ) { Bounds = new BBox( minPos, maxPos ) };
			mesh.CreateVertexBuffer( verts.Length, verts );
			mesh.CreateIndexBuffer( idxArr.Length, idxArr );

			var builder = Model.Builder.WithName( terrainKey );
			builder.AddMesh( mesh );
			builder.AddTraceMesh( positions, idxArr );
			builder.AddCollisionMesh( positions, idxArr );

			var model = builder.Create();
			_generatedModels.Add( model );

			var go = new GameObject( true, terrain.Name ) { IsStatic = true };
			go.AddComponent<ModelRenderer>().Model = model;
			var col = go.AddComponent<ModelCollider>();
			col.Model = model;
			col.Static = true;

			if ( terrain.DecoLayers.Count > 0 )
				BuildTerrainDecoLayers( pkg, terrain, terrainKey, go, w, h, positions, normals, hasBakedVertexColors, parsedStaticMeshes );
	}

	sealed record DecoSectionTemplate(
		string MaterialKey,
		Material PrimaryMaterial,
		Material SecondaryMaterial,
		Vector3[] Positions,
		Vector3[] Normals,
		Vector2[] Uvs,
		int[] Indices );

	void BuildTerrainDecoLayers(
		UnrealPackage pkg,
		UnrealTerrainActor terrain,
		string terrainKey,
		GameObject terrainGo,
		int w,
		int h,
		Vector3[] positions,
		Vector3[] normals,
		bool hasBakedVertexColors,
		Dictionary<(string, int), UnrealStaticMeshData> parsedStaticMeshes )
	{
		var cells = new Dictionary<(int X, int Y), Dictionary<string, StaticMeshBatch>>();
		float offsetDist = terrain.DecoLayerOffset * UnrealMath.UnitScale;

		for ( int di = 0; di < terrain.DecoLayers.Count; di++ )
		{
			var deco = terrain.DecoLayers[di];
			if ( !deco.ShowOnTerrain || deco.StaticMeshRef.IsNull || deco.DensityMapRef.IsNull || deco.MaxPerQuad <= 0 )
				continue;

			if ( !Host.TryResolveObject( pkg, deco.DensityMapRef, ".utx", out var dmPkg, out var dmExp, classPredicate: UnrealEngine2Mount.IsTextureClass ) )
				continue;
			var dmTex = UnrealTexture.ReadTexture( dmPkg, dmExp );
			if ( dmTex.Mips.Count == 0 ) continue;
			var dmMip = dmTex.Mips[0];
			var densityBytes = DecodeTerrainAlphaMap( dmTex, dmMip );
			if ( densityBytes == null || dmMip.Width <= 0 || dmMip.Height <= 0 ) continue;

			if ( !Host.TryResolveObject( pkg, deco.StaticMeshRef, ".usx", out var meshPkg, out var meshExp, expectedClass: "StaticMesh" ) )
				continue;

			UnrealStaticMeshData meshData = null;
			var meshKey = (meshPkg.RelativePath ?? meshPkg.PackageName, meshExp.Index);
			if ( parsedStaticMeshes != null && parsedStaticMeshes.TryGetValue( meshKey, out var cached ) )
			{
				meshData = cached;
			}
			else
			{
				try
				{
					meshData = UnrealStaticMesh.Read( meshPkg, meshExp );
				}
				catch ( Exception ex )
				{
					Log.Warning( $"Skipping unreadable deco static mesh {meshPkg.PackageName}.{meshExp.FullName}: {ex.Message}" );
				}
				if ( parsedStaticMeshes != null )
					parsedStaticMeshes[meshKey] = meshData;
			}

			if ( meshData == null || meshData.Vertices.Length == 0 || meshData.Indices.Length == 0 || meshData.Sections.Length == 0 )
				continue;

			(byte[] Rgba, int W, int H) scaleMap = default;
			if ( !deco.ScaleMapRef.IsNull && Host.TryResolveObject( pkg, deco.ScaleMapRef, ".utx", out var smPkg, out var smExp, classPredicate: UnrealEngine2Mount.IsTextureClass ) )
			{
				var smTex = UnrealTexture.ReadTexture( smPkg, smExp );
				if ( smTex.Mips.Count > 0 && UnrealTexture.DecodeToRgba8( smTex, smTex.Mips[0] ) is { } rgba )
					scaleMap = (rgba, smTex.Mips[0].Width, smTex.Mips[0].Height);
			}

			(byte[] Rgba, int W, int H) colorMap = default;
			if ( !deco.ColorMapRef.IsNull && Host.TryResolveObject( pkg, deco.ColorMapRef, ".utx", out var cmPkg, out var cmExp, classPredicate: UnrealEngine2Mount.IsTextureClass ) )
			{
				var cmTex = UnrealTexture.ReadTexture( cmPkg, cmExp );
				if ( cmTex.Mips.Count > 0 && UnrealTexture.DecodeToRgba8( cmTex, cmTex.Mips[0] ) is { } rgba )
					colorMap = (rgba, cmTex.Mips[0].Width, cmTex.Mips[0].Height);
			}

			bool useTerrainVertexLighting = hasBakedVertexColors && !deco.DisregardTerrainLighting;
			var overrides = new MaterialOverrides( VertexLighting: useTerrainVertexLighting );
			var uv0 = meshData.UvChannels.Length > 0 ? meshData.UvChannels[0] : null;
			var templates = new List<DecoSectionTemplate>( meshData.Sections.Length );

			for ( int s = 0; s < meshData.Sections.Length; s++ )
			{
				var sec = meshData.Sections[s];
				int idxCount = sec.NumFaces * 3;
				if ( idxCount <= 0 || sec.FirstIndex + idxCount > meshData.Indices.Length )
					continue;

				var matRef = s < meshData.Materials.Count ? meshData.Materials[s].MaterialRef : default;
				var matOwner = matRef.OwnerPackage ?? meshPkg;
				string matKey = matRef.IsNull
					? $"__default__|{overrides.Variant}"
					: $"{matRef.PackageName}.{matRef.ObjectPath}|{overrides.Variant}";
				var passes = Host.GetOrCreateMaterialPasses( matOwner, matRef, overrides );
				var mat = passes?.Primary ?? Host.GetFallbackMaterial();

				var localPos = new List<Vector3>();
				var localNrm = new List<Vector3>();
				var localUv = new List<Vector2>();
				var localIdx = new List<int>( idxCount );
				var remap = new Dictionary<int, int>();

				int AddLocalVert( int srcIdx )
				{
					if ( remap.TryGetValue( srcIdx, out int dst ) ) return dst;
					dst = localPos.Count;
					remap[srcIdx] = dst;
					var v = meshData.Vertices[srcIdx];
					localPos.Add( UnrealMath.ToPosition( v.Position ) );
					var n = UnrealMath.ToDirection( v.Normal );
					localNrm.Add( n.LengthSquared > 1e-6f ? n.Normal : Vector3.Up );
					localUv.Add( uv0 != null && srcIdx < uv0.Length ? new Vector2( uv0[srcIdx].X, uv0[srcIdx].Y ) : Vector2.Zero );
					return dst;
				}

				for ( int f = 0; f < sec.NumFaces; f++ )
				{
					int baseI = sec.FirstIndex + f * 3;
					int i0 = meshData.Indices[baseI];
					int i1 = meshData.Indices[baseI + 1];
					int i2 = meshData.Indices[baseI + 2];
					if ( i0 >= meshData.Vertices.Length || i1 >= meshData.Vertices.Length || i2 >= meshData.Vertices.Length )
						continue;
					localIdx.Add( AddLocalVert( i0 ) );
					localIdx.Add( AddLocalVert( i1 ) );
					localIdx.Add( AddLocalVert( i2 ) );
				}

				if ( localPos.Count > 0 && localIdx.Count >= 3 )
					templates.Add( new DecoSectionTemplate( matKey, mat, passes?.Secondary, localPos.ToArray(), localNrm.ToArray(), localUv.ToArray(), localIdx.ToArray() ) );
			}

			if ( templates.Count == 0 )
				continue;

			int seed = unchecked( deco.Seed * 73856093 ^ di * 19349663 ^ 0x517CC1B7 );
			var rng = new Random( seed );
			int dw = dmMip.Width, dh = dmMip.Height;

			for ( int py = 0; py < h - 1; py++ )
			{
				for ( int px = 0; px < w - 1; px++ )
				{
					int quadIdx = py * w + px;
					if ( !deco.ShowOnInvisibleTerrain && !GetQuadBit( terrain.QuadVisibilityBitmap, quadIdx, defaultVal: true ) )
						continue;

					float density = SampleAlphaBilinear( densityBytes, dw, dh, px, py, w, h ) / 255f;
					if ( density <= 0f )
						continue;

					float mult = deco.DensityMin + (deco.DensityMax - deco.DensityMin) * rng.NextSingle();
					if ( mult <= 0f )
						continue;

					float expected = density * mult * deco.MaxPerQuad;
					int count = (int)MathF.Floor( expected );
					if ( rng.NextSingle() < expected - count )
						count++;
					count = Math.Clamp( count, 0, deco.MaxPerQuad );
					if ( count <= 0 )
						continue;

					bool edgeTurned = GetQuadBit( terrain.EdgeTurnBitmap, quadIdx, defaultVal: false );
					int i00 = quadIdx;
					int i10 = i00 + 1;
					int i01 = i00 + w;
					int i11 = i01 + 1;

					var p00 = positions[i00];
					var p10 = positions[i10];
					var p01 = positions[i01];
					var p11 = positions[i11];
					var n00 = normals[i00];
					var n10 = normals[i10];
					var n01 = normals[i01];
					var n11 = normals[i11];

					Vector3 mapScale = Vector3.One;
					if ( scaleMap.Rgba != null && scaleMap.W > 0 && scaleMap.H > 0 )
					{
						int sx = Math.Clamp( px * scaleMap.W / w, 0, scaleMap.W - 1 );
						int sy = Math.Clamp( py * scaleMap.H / h, 0, scaleMap.H - 1 );
						int o = (sy * scaleMap.W + sx) * 4;
						mapScale = new Vector3( scaleMap.Rgba[o] / 255f, scaleMap.Rgba[o + 1] / 255f, scaleMap.Rgba[o + 2] / 255f );
					}

					Vector3 mapColor = Vector3.One;
					if ( colorMap.Rgba != null && colorMap.W > 0 && colorMap.H > 0 )
					{
						int cx = Math.Clamp( px * colorMap.W / w, 0, colorMap.W - 1 );
						int cy = Math.Clamp( py * colorMap.H / h, 0, colorMap.H - 1 );
						int o = (cy * colorMap.W + cx) * 4;
						mapColor = new Vector3( colorMap.Rgba[o] / 255f, colorMap.Rgba[o + 1] / 255f, colorMap.Rgba[o + 2] / 255f );
					}

					for ( int k = 0; k < count; k++ )
					{
						float u = rng.NextSingle();
						float v = rng.NextSingle();

						Vector3 pos;
						if ( !edgeTurned )
						{
							pos = u >= v
								? p00 + (p10 - p00) * u + (p11 - p10) * v
								: p00 + (p01 - p00) * v + (p11 - p01) * u;
						}
						else
						{
							pos = u + v <= 1f
								? p00 + (p10 - p00) * u + (p01 - p00) * v
								: p11 + (p01 - p11) * (1f - u) + (p10 - p11) * (1f - v);
						}

						var topN = n00 + (n10 - n00) * u;
						var botN = n01 + (n11 - n01) * u;
						var n = topN + (botN - topN) * v;
						n = n.LengthSquared > 1e-6f ? n.Normal : (terrain.Inverted ? Vector3.Down : Vector3.Up);
						pos += n * offsetDist;

						float sx = (deco.ScaleMin.X + (deco.ScaleMax.X - deco.ScaleMin.X) * rng.NextSingle()) * mapScale.x;
						float sy = (deco.ScaleMin.Y + (deco.ScaleMax.Y - deco.ScaleMin.Y) * rng.NextSingle()) * mapScale.y;
						float sz = (deco.ScaleMin.Z + (deco.ScaleMax.Z - deco.ScaleMin.Z) * rng.NextSingle()) * mapScale.z;
						if ( sx <= 1e-4f || sy <= 1e-4f || sz <= 1e-4f )
							continue;

						var scale = new Vector3( sx, sy, sz );
						var invScale = new Vector3( 1f / sx, 1f / sy, 1f / sz );
						var baseRot = deco.AlignToTerrain ? Rotation.FromToRotation( Vector3.Up, n ) : Rotation.Identity;
						var rot = deco.RandomYaw ? baseRot * Rotation.FromYaw( rng.NextSingle() * 360f ) : baseRot;

						Color32 vertCol;
						if ( useTerrainVertexLighting )
						{
							var c00 = terrain.VertexColors[i00];
							var c10 = terrain.VertexColors[i10];
							var c01 = terrain.VertexColors[i01];
							var c11 = terrain.VertexColors[i11];
							float rTop = c00.R + (c10.R - c00.R) * u;
							float rBot = c01.R + (c11.R - c01.R) * u;
							float gTop = c00.G + (c10.G - c00.G) * u;
							float gBot = c01.G + (c11.G - c01.G) * u;
							float bTop = c00.B + (c10.B - c00.B) * u;
							float bBot = c01.B + (c11.B - c01.B) * u;
							byte cr = (byte)Math.Clamp( (int)MathF.Round( (rTop + (rBot - rTop) * v) * mapColor.x ), 0, 255 );
							byte cg = (byte)Math.Clamp( (int)MathF.Round( (gTop + (gBot - gTop) * v) * mapColor.y ), 0, 255 );
							byte cb = (byte)Math.Clamp( (int)MathF.Round( (bTop + (bBot - bTop) * v) * mapColor.z ), 0, 255 );
							vertCol = new Color32( cr, cg, cb, 255 );
						}
						else
						{
							vertCol = new Color32(
								(byte)Math.Clamp( (int)MathF.Round( 255f * mapColor.x ), 0, 255 ),
								(byte)Math.Clamp( (int)MathF.Round( 255f * mapColor.y ), 0, 255 ),
								(byte)Math.Clamp( (int)MathF.Round( 255f * mapColor.z ), 0, 255 ),
								255 );
						}

						var cellKey = ((int)MathF.Floor( pos.x / BakedBatchCellSize ), (int)MathF.Floor( pos.y / BakedBatchCellSize ));
						if ( !cells.TryGetValue( cellKey, out var cellBatches ) )
							cells[cellKey] = cellBatches = new Dictionary<string, StaticMeshBatch>( StringComparer.OrdinalIgnoreCase );

						foreach ( var tmpl in templates )
						{
							if ( !cellBatches.TryGetValue( tmpl.MaterialKey, out var batch ) )
								cellBatches[tmpl.MaterialKey] = batch = new StaticMeshBatch( tmpl.PrimaryMaterial, tmpl.SecondaryMaterial );

							int baseVert = batch.Vertices.Count;
							for ( int vi = 0; vi < tmpl.Positions.Length; vi++ )
							{
								var worldPos = pos + rot * (tmpl.Positions[vi] * scale);
								var worldNrm = (rot * (tmpl.Normals[vi] * invScale)).Normal;
								if ( worldNrm.LengthSquared < 0.001f ) worldNrm = Vector3.Up;
								batch.AddVertex( new UeStaticVertex( worldPos, worldNrm, tmpl.Uvs[vi], vertCol ) );
							}
							for ( int ii = 0; ii < tmpl.Indices.Length; ii++ )
								batch.Indices.Add( baseVert + tmpl.Indices[ii] );
						}
					}
				}
			}
		}

		if ( cells.Count == 0 )
			return;

		var decoRoot = new GameObject( true, $"{terrain.Name}_Deco" ) { Parent = terrainGo, IsStatic = true };
		foreach ( var (cell, cellBatches) in cells )
		{
			string suffix = cells.Count > 1 ? $"_{cell.X}_{cell.Y}" : string.Empty;
			var builder = Model.Builder.WithName( $"{terrainKey}/deco{suffix}" );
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
				var decoModel = builder.Create();
				_generatedModels.Add( decoModel );
				var cellGo = new GameObject( true, $"Deco{suffix}" ) { Parent = decoRoot, IsStatic = true };
				var mr = cellGo.AddComponent<ModelRenderer>();
				mr.Model = decoModel;
				mr.RenderType = ModelRenderer.ShadowRenderType.Off;
			}
		}
	}

	static byte[] DecodeTerrainAlphaMap( UnrealTextureData texture, UnrealMipmap mip )
	{
		int w = mip.Width, h = mip.Height;
		var data = mip.Data;
		if ( w <= 0 || h <= 0 || data == null ) return null;
		int pixels = w * h;

		if ( texture.Format == UnrealTextureFormat.L8 )
			return data.Length >= pixels ? data : null;

		if ( texture.Format == UnrealTextureFormat.G16 )
		{
			if ( data.Length < pixels * 2 ) return null;
			var alpha = new byte[pixels];
			for ( int p = 0; p < pixels; p++ ) alpha[p] = data[p * 2 + 1];
			return alpha;
		}

		if ( texture.Format is UnrealTextureFormat.DXT1 or UnrealTextureFormat.DXT3 or UnrealTextureFormat.DXT5 )
			return DecodeDxtTerrainAlpha( texture.Format, data, w, h );

		var rgba = UnrealTexture.DecodeToRgba8( texture, mip );
		if ( rgba == null || rgba.Length < pixels * 4 ) return null;
		int channelOffset = 3;
		if ( texture.Format == UnrealTextureFormat.P8 )
		{
			// UE2 grayscale P8 terrain/deco masks store density in the palette RGB with opaque 255 alpha (e.g. KF-Manor).
			bool allOpaqueAlpha = true;
			for ( int p = 0; p < pixels; p++ )
			{
				if ( rgba[p * 4 + 3] != 255 ) { allOpaqueAlpha = false; break; }
			}
			if ( allOpaqueAlpha ) channelOffset = 0;
		}
		var channel = new byte[pixels];
		for ( int p = 0; p < pixels; p++ ) channel[p] = rgba[p * 4 + channelOffset];
		return channel;
	}

	static byte[] DecodeDxtTerrainAlpha( UnrealTextureFormat format, byte[] data, int w, int h )
	{
		int blockSize = format == UnrealTextureFormat.DXT1 ? 8 : 16;
		int blocksWide = (w + 3) >> 2, blocksHigh = (h + 3) >> 2;
		if ( data.Length < blocksWide * blocksHigh * blockSize ) return null;

		var alpha = new byte[w * h];
		Span<byte> palette = stackalloc byte[8];
		for ( int by = 0; by < blocksHigh; by++ )
		for ( int bx = 0; bx < blocksWide; bx++ )
		{
			int offset = (by * blocksWide + bx) * blockSize;
			ulong bits = BitConverter.ToUInt64( data, offset );
			if ( format == UnrealTextureFormat.DXT5 )
			{
				int a0 = palette[0] = data[offset];
				int a1 = palette[1] = data[offset + 1];
				if ( a0 > a1 )
				{
					for ( int i = 2; i < 8; i++ ) palette[i] = (byte)(((8 - i) * a0 + (i - 1) * a1) / 7);
				}
				else
				{
					for ( int i = 2; i < 6; i++ ) palette[i] = (byte)(((6 - i) * a0 + (i - 1) * a1) / 5);
					palette[6] = 0;
					palette[7] = 255;
				}
			}

			bool transparentDxt1 = format == UnrealTextureFormat.DXT1 && (ushort)bits <= (ushort)(bits >> 16);
			for ( int y = 0; y < 4 && by * 4 + y < h; y++ )
			for ( int x = 0; x < 4 && bx * 4 + x < w; x++ )
			{
				int p = y * 4 + x;
				alpha[(by * 4 + y) * w + bx * 4 + x] = format switch
				{
					UnrealTextureFormat.DXT5 => palette[(int)((bits >> (16 + p * 3)) & 7)],
					UnrealTextureFormat.DXT3 => (byte)(((bits >> (p * 4)) & 15) * 17),
					_ => (byte)(transparentDxt1 && ((bits >> (32 + p * 2)) & 3) == 3 ? 0 : 255)
				};
			}
		}
		return alpha;
	}

	sealed class BspBatch( Material material, Material secondaryMaterial = null )
	{
		public Material Material { get; } = material;
		public Material SecondaryMaterial { get; } = secondaryMaterial;
		public List<UeBspVertex> Vertices { get; } = new();
		public List<int> Indices { get; } = new();
		public Vector3 Min = new( float.MaxValue );
		public Vector3 Max = new( float.MinValue );

		public void AddVertex( UeBspVertex v )
		{
			Vertices.Add( v );
			Min = Vector3.Min( Min, v.position );
			Max = Vector3.Max( Max, v.position );
		}
	}
}

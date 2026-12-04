using UnrealEngine2.Unreal;

namespace UnrealEngine2;

public sealed partial class MapLoader
{
	const int MaxProjectorVertices = 12_000;

	readonly record struct ProjectorTerrain( Vector3[] Positions, int[] Indices, BBox Bounds );
	readonly record struct ProjectorMesh( UnrealStaticMeshPlacement Placement, Transform Transform, BBox Bounds );
	readonly record struct ProjectorBspFace( Vector3[] Vertices, Vector3 Normal, BBox Bounds, bool Unlit );

	void BuildProjectors( UnrealPackage pkg, List<UnrealProjectorActor> projectors, UnrealSkyZone sky, UnrealBspModel bsp,
		List<ProjectorTerrain> terrains, List<ProjectorMesh> meshes, Dictionary<(string, int), UnrealStaticMeshData> parsedStaticMeshes = null )
	{
		if ( projectors.Count == 0 ) return;

		var parent = new GameObject( true, "MapProjectors" );
		var bspFaces = ReadProjectorBspFaces( bsp, sky );
		var meshData = new Dictionary<UnrealObjectRef, UnrealStaticMeshData>();

		foreach ( var projector in projectors )
		{
			try
			{
				if ( IsInSkyZone( sky, projector.RegionZoneRef, projector.RegionZoneNumber ) ) continue;

			bool isBlood = projector.IsBloodSplatter;
			var go = new GameObject( true, projector.Name ) { Parent = parent, IsStatic = true };
			go.WorldPosition = UnrealMath.ToPosition( projector.Location );
			go.WorldRotation = UnrealMath.ToRotation( projector.Rotation );
			go.Tags.Add( "ue2_projector" );
			if ( Host.Actors.Find( projector.ClassName )?.Tag is { } classTag ) go.Tags.Add( classTag );

			var source = projector.ProjTextureRef;
			var (width, height) = Host.GetTextureDimensions( pkg, source );
			float scale = MathF.Abs( projector.DrawScale ) * UnrealMath.UnitScale;
			var component = go.AddComponent<UeProjector>( false );
			component.ClassName = projector.ClassName;
			component.Tag = projector.Tag;
			component.Event = projector.Event;
			component.Group = projector.Group;
			component.IsBloodSplatter = isBlood;
			component.LevelArt = projector.LevelArt;
			component.Fov = projector.Fov;
			component.MaxTraceDistance = projector.MaxTraceDistance * UnrealMath.UnitScale;
			component.DrawScale = projector.DrawScale;
			component.ProjectedSize = new Vector2( width, height ) * scale;
			component.MaterialBlendingOp = projector.MaterialBlendingOp;
			component.FrameBufferBlendingOp = projector.FrameBufferBlendingOp;
			component.ProjectBsp = projector.ProjectBsp;
			component.ProjectTerrain = projector.ProjectTerrain;
			component.ProjectStaticMesh = projector.ProjectStaticMesh;
			component.ProjectActors = projector.ProjectActors;
			component.ProjectOnUnlit = projector.ProjectOnUnlit;
			component.ProjectOnBackfaces = projector.ProjectOnBackfaces;
			component.CullDistance = projector.CullDistance;
			component.Gradient = projector.Gradient;

			if ( !source.IsNull && component.MaxTraceDistance > 0f && scale > 0.0001f )
			{
				if ( Host.TryGetMaterialMountPath( source, out string materialPath ) )
					component.MaterialPath = materialPath;
				if ( Host.TryGetTextureMountPath( source, out string texturePath ) )
					component.TexturePath = texturePath;
				else if ( Host.GetOrCreateTexture( pkg, source, out texturePath ) is { } texture )
				{
					component.TexturePath = texturePath;
					_generatedTextures.Add( texture );
				}
				else if ( string.IsNullOrEmpty( component.MaterialPath ) )
				{
					if ( Host.GetOrCreateMaterial( pkg, source ) is { IsError: false } embeddedMat )
					{
						component.EmbeddedMaterial = embeddedMat;
						_generatedMaterials.Add( embeddedMat );
					}
					if ( Host.ResolveMaterialToTexture( pkg, source, out var diffuseKey ) is { } diffuse )
					{
						component.EmbeddedTexture = diffuse;
						if ( component.EmbeddedMaterial == null && !string.IsNullOrEmpty( diffuseKey ) )
							component.TexturePath = diffuseKey;
						_generatedTextures.Add( diffuse );
					}
				}

				var volume = new UeProjectorVolume( go.WorldTransform, component.ProjectedSize, projector.Fov, component.MaxTraceDistance );
				var triangles = component.ProjectedVertices;
				if ( projector.ProjectBsp )
				{
					foreach ( var face in bspFaces )
					{
						if ( triangles.Count >= MaxProjectorVertices ) break;
						if ( !volume.WorldBounds.Overlaps( face.Bounds ) || (face.Unlit && !projector.ProjectOnUnlit) ) continue;
						for ( int i = 1; i < face.Vertices.Length - 1 && triangles.Count < MaxProjectorVertices; i++ )
							volume.ClipTriangle( face.Vertices[0], face.Vertices[i + 1], face.Vertices[i], face.Normal,
								projector.ProjectOnBackfaces, projector.ProjectOnParallelBsp, triangles );
					}
				}

				if ( projector.ProjectTerrain && terrains != null )
				{
					foreach ( var terrain in terrains )
					{
						if ( triangles.Count >= MaxProjectorVertices ) break;
						if ( !volume.WorldBounds.Overlaps( terrain.Bounds ) ) continue;
						for ( int i = 0; i < terrain.Indices.Length && triangles.Count < MaxProjectorVertices; i += 3 )
						{
							var a = terrain.Positions[terrain.Indices[i]];
							var b = terrain.Positions[terrain.Indices[i + 1]];
							var c = terrain.Positions[terrain.Indices[i + 2]];
							ClipReceiverTriangle( volume, a, b, c, projector.ProjectOnBackfaces, triangles );
						}
					}
				}

				if ( projector.ProjectStaticMesh && meshes != null )
				{
					foreach ( var mesh in meshes )
					{
						if ( triangles.Count >= MaxProjectorVertices ) break;
						if ( !volume.WorldBounds.Overlaps( mesh.Bounds ) || (mesh.Placement.Unlit && !projector.ProjectOnUnlit) ) continue;
						var tag = mesh.Placement.GameplayActor?.Tag ?? mesh.Placement.Tag ?? mesh.Placement.ClassName;
						if ( !string.IsNullOrEmpty( projector.ProjectTag ) && !projector.ProjectTag.Equals( "None", StringComparison.OrdinalIgnoreCase )
							&& !projector.ProjectTag.Equals( tag, StringComparison.OrdinalIgnoreCase ) ) continue;

						var reference = mesh.Placement.MeshRef;
						if ( !meshData.TryGetValue( reference, out var data ) )
						{
							try
							{
								if ( Host.TryResolveObject( pkg, reference, ".usx", out var owner, out var export, expectedClass: "StaticMesh" ) )
								{
									var meshKey = (owner.RelativePath ?? owner.PackageName, export.Index);
									if ( parsedStaticMeshes == null || !parsedStaticMeshes.TryGetValue( meshKey, out data ) )
									{
										data = UnrealStaticMesh.Read( owner, export );
										if ( parsedStaticMeshes != null ) parsedStaticMeshes[meshKey] = data;
									}
								}
							}
							catch ( Exception ex )
							{
								Log.Warning( $"Skipping projector receiver mesh {reference.PackageName}.{reference.ObjectPath}: {ex.Message}" );
								data = null;
							}
							meshData[reference] = data;
						}
						if ( data != null ) ClipMesh( mesh.Transform, data, volume, projector.ProjectOnBackfaces, triangles );
					}
				}
				// A clipped polygon can emit several triangles at once. Trim only complete triangles.
				if ( triangles.Count > MaxProjectorVertices )
					triangles.RemoveRange( MaxProjectorVertices, triangles.Count - MaxProjectorVertices );
			}
			component.Enabled = true;
			}
			catch ( Exception ex )
			{
				Log.Warning( $"Skipping projector {pkg.PackageName}.{projector.Name}: {ex.Message}" );
			}
		}
	}

	static List<ProjectorBspFace> ReadProjectorBspFaces( UnrealBspModel bsp, UnrealSkyZone sky )
	{
		var faces = new List<ProjectorBspFace>();
		if ( bsp == null ) return faces;
		const UnrealPolyFlags excluded = UnrealPolyFlags.Invisible | UnrealPolyFlags.Portal | UnrealPolyFlags.FakeBackdrop
			| UnrealPolyFlags.Mirror | UnrealPolyFlags.Translucent | UnrealPolyFlags.Masked;
		foreach ( var node in bsp.Nodes )
		{
			if ( node.NumVertices < 3 || node.SurfIndex < 0 || node.SurfIndex >= bsp.Surfs.Length || node.VertPoolIndex < 0
				|| node.VertPoolIndex + node.NumVertices > bsp.Verts.Length || IsBspNodeInSkyZone( sky, node ) ) continue;
			var surface = bsp.Surfs[node.SurfIndex];
			if ( (surface.PolyFlags & excluded) != 0 ) continue;
			var vertices = new List<Vector3>( node.NumVertices );
			var min = new Vector3( float.MaxValue );
			var max = new Vector3( float.MinValue );
			for ( int i = 0; i < node.NumVertices; i++ )
			{
				int point = bsp.Verts[node.VertPoolIndex + i].PointIndex;
				if ( point < 0 || point >= bsp.Points.Length ) continue;
				var position = UnrealMath.ToPosition( bsp.Points[point] );
				vertices.Add( position );
				min = Vector3.Min( min, position );
				max = Vector3.Max( max, position );
			}
			if ( vertices.Count < 3 ) continue;
			var normal = UnrealMath.ToDirection( new UVec3( surface.Plane.X, surface.Plane.Y, surface.Plane.Z ) ).Normal;
			faces.Add( new ProjectorBspFace( vertices.ToArray(), normal, new BBox( min, max ), surface.PolyFlags.HasFlag( UnrealPolyFlags.Unlit ) ) );
		}
		return faces;
	}

	static void ClipMesh( Transform transform, UnrealStaticMeshData mesh, UeProjectorVolume volume, bool backfaces, List<Vector4> output )
	{
		var scale = transform.Scale;
		bool mirror = scale.x * scale.y * scale.z < 0f;
		var positions = new Vector3[mesh.Vertices.Length];
		for ( int i = 0; i < positions.Length; i++ )
			positions[i] = transform.PointToWorld( UnrealMath.ToPosition( mesh.Vertices[i].Position ) );
		foreach ( var section in mesh.Sections )
		{
			if ( output.Count >= MaxProjectorVertices ) break;
			int end = section.FirstIndex + section.NumFaces * 3;
			if ( end > mesh.Indices.Length ) continue;
			for ( int i = section.FirstIndex; i < end && output.Count < MaxProjectorVertices; i += 3 )
			{
				int a = mesh.Indices[i];
				int b = mesh.Indices[i + (mirror ? 2 : 1)];
				int c = mesh.Indices[i + (mirror ? 1 : 2)];
				if ( a >= positions.Length || b >= positions.Length || c >= positions.Length ) continue;
				ClipReceiverTriangle( volume, positions[a], positions[b], positions[c], backfaces, output );
			}
		}
	}

	static void ClipReceiverTriangle( UeProjectorVolume volume, Vector3 a, Vector3 b, Vector3 c, bool backfaces, List<Vector4> output )
	{
		var bounds = new BBox( Vector3.Min( a, Vector3.Min( b, c ) ), Vector3.Max( a, Vector3.Max( b, c ) ) );
		if ( !volume.WorldBounds.Overlaps( bounds ) ) return;
		var normal = Vector3.Cross( b - a, c - a ).Normal;
		volume.ClipTriangle( a, b, c, normal, backfaces, false, output );
	}
}

using System.Runtime.InteropServices;
using UnrealEngine2.Unreal;

namespace UnrealEngine2;

[StructLayout( LayoutKind.Sequential, Pack = 1 )]
public struct UeStaticVertex( Vector3 position, Vector3 normal, Vector2 texcoord, Color32 color )
{
	[VertexLayout.Position]
	public Vector3 position = position;

	[VertexLayout.Normal]
	public Vector3 normal = normal;

	[VertexLayout.TexCoord]
	public Vector2 texcoord = texcoord;

	[VertexLayout.Color]
	public Color32 color = color;
}

[StructLayout( LayoutKind.Sequential, Pack = 1 )]
public struct UeBspVertex( Vector3 position, Vector3 normal, Vector2 texcoord, Vector2 lightmapUv, Color32 color )
{
	[VertexLayout.Position]
	public Vector3 position = position;

	[VertexLayout.Normal]
	public Vector3 normal = normal;

	[VertexLayout.TexCoord( 0 )]
	public Vector2 texcoord = texcoord;

	[VertexLayout.TexCoord( 1 )]
	public Vector2 lightmapUv = lightmapUv;

	[VertexLayout.Color]
	public Color32 color = color;
}

/// <summary>
/// Loads UE2.5 StaticMesh exports (.usx / embedded .rom) into s&amp;box Models.
/// </summary>
public sealed class StaticMeshLoader( string packageRelPath, string packageName, string exportPath ) : ResourceLoader<UnrealEngine2Mount>
{
	protected override object Load()
	{
		var pkg = Host.LoadPackageByPath( packageRelPath, packageName );
		var exp = pkg.FindExport( exportPath, expectedClass: "StaticMesh" );
		if ( exp == null ) return Model.Error;

		return BuildModel( Host, pkg, exp, Path ) ?? Model.Error;
	}

	protected override async Task<object> LoadAsync()
	{
		var (pkg, exp, parsed) = await GameTask.RunInThreadAsync( () =>
		{
			var p = Host.LoadPackageByPath( packageRelPath, packageName );
			var e = p.FindExport( exportPath, expectedClass: "StaticMesh" );
			if ( e == null ) return (p, (UnrealExport)null, (UnrealStaticMeshData)null);
			return (p, e, UnrealStaticMesh.Read( p, e ));
		} );

		await GameTask.MainThread();
		if ( !Host.IsMounted || !ReferenceEquals( Host.GetByPath( Path ), this ) || exp == null || parsed == null ) return Model.Error;

		return BuildModel( Host, pkg, exp, Path, preloaded: parsed ) ?? Model.Error;
	}

	public static Model BuildModel(
		UnrealEngine2Mount host,
		UnrealPackage pkg,
		UnrealExport export,
		string modelName,
		UnrealObjectRef[] skinOverrides = null,
		UnrealPackage skinOwnerPkg = null,
		bool flipWindingForNegativeScale = false,
		MaterialOverrides overrides = default,
		UColor[] instanceColors = null,
		UnrealStaticMeshData preloaded = null )
	{
		var sm = preloaded ?? UnrealStaticMesh.Read( pkg, export );
		if ( sm.Vertices.Length == 0 || sm.Indices.Length == 0 || sm.Sections.Length == 0 )
			return null;

		var builder = Model.Builder.WithName( modelName );
		var allPositions = new Vector3[sm.Vertices.Length];
		var uv0 = sm.UvChannels.Length > 0 ? sm.UvChannels[0] : null;
		var allVerts = new UeStaticVertex[sm.Vertices.Length];
		bool useInstanceColors = instanceColors != null && instanceColors.Length == sm.Vertices.Length;

		for ( int i = 0; i < sm.Vertices.Length; i++ )
		{
			var v = sm.Vertices[i];
			var pos = UnrealMath.ToPosition( v.Position );
			var nrm = UnrealMath.ToDirection( v.Normal ).Normal;
			if ( nrm.LengthSquared < 0.001f ) nrm = Vector3.Up;

			var uv = uv0 != null && i < uv0.Length ? new Vector2( uv0[i].X, uv0[i].Y ) : Vector2.Zero;
			Color32 col;
			if ( useInstanceColors )
			{
				var ic = instanceColors[i];
				col = new Color32( ic.R, ic.G, ic.B, 255 );
			}
			else if ( i < sm.Colors.Length )
			{
				col = new Color32( sm.Colors[i].R, sm.Colors[i].G, sm.Colors[i].B, sm.Colors[i].A );
			}
			else
			{
				col = new Color32( 255, 255, 255, 255 );
			}

			allPositions[i] = pos;
			allVerts[i] = new UeStaticVertex( pos, nrm, uv, col );
		}

		var collisionIndices = new List<int>( sm.Indices.Length );
		var traceIndices = new List<int>( sm.Indices.Length );

		for ( int s = 0; s < sm.Sections.Length; s++ )
		{
			var sec = sm.Sections[s];
			int idxCount = sec.NumFaces * 3;
			if ( idxCount <= 0 || sec.FirstIndex + idxCount > sm.Indices.Length )
				continue;

			// Determine material: resolve skinOverrides against skinOwnerPkg (the .rom),
			// and default StaticMesh materials against pkg (the .usx)
			UnrealObjectRef matRef = default;
			UnrealPackage matOwner = pkg;
			bool enableCollision = true;

			if ( s < sm.Materials.Count )
			{
				matRef = sm.Materials[s].MaterialRef;
				enableCollision = sm.Materials[s].EnableCollision;
			}
			if ( skinOverrides != null && s < skinOverrides.Length && !skinOverrides[s].IsNull )
			{
				matRef = skinOverrides[s];
				matOwner = matRef.OwnerPackage ?? skinOwnerPkg ?? pkg;
			}

			var passes = host.GetOrCreateMaterialPasses( matOwner, matRef, overrides );
			var mat = passes?.Primary ?? host.GetFallbackMaterial();

			var localVerts = new List<UeStaticVertex>();
			var localIndices = new List<int>( idxCount );
			var remap = new Dictionary<int, int>();
			var minPos = new Vector3( float.MaxValue );
			var maxPos = new Vector3( float.MinValue );

			int AddVert( int srcIdx )
			{
				if ( remap.TryGetValue( srcIdx, out int dst ) )
					return dst;
				dst = localVerts.Count;
				remap[srcIdx] = dst;
				var vert = allVerts[srcIdx];
				localVerts.Add( vert );
				minPos = Vector3.Min( minPos, vert.position );
				maxPos = Vector3.Max( maxPos, vert.position );
				return dst;
			}

			for ( int f = 0; f < sec.NumFaces; f++ )
			{
				int baseI = sec.FirstIndex + f * 3;
				int i0 = sm.Indices[baseI];
				int i1 = sm.Indices[baseI + 1];
				int i2 = sm.Indices[baseI + 2];
				if ( i0 >= sm.Vertices.Length || i1 >= sm.Vertices.Length || i2 >= sm.Vertices.Length )
					continue;

				// UE2 is LH-CW; mirroring Y into s&box (RH-CCW) automatically yields front-facing (i0, i1, i2).
				// Flip only when building a negative-determinant mirrored collider variant.
				int a = i0;
				int b = flipWindingForNegativeScale ? i2 : i1;
				int c = flipWindingForNegativeScale ? i1 : i2;

				// Visual mesh always uses standard (i0, i1, i2) since the renderer handles negative WorldScale
				localIndices.Add( AddVert( i0 ) );
				localIndices.Add( AddVert( i1 ) );
				localIndices.Add( AddVert( i2 ) );

				if ( enableCollision )
				{
					traceIndices.Add( a );
					traceIndices.Add( b );
					traceIndices.Add( c );
					collisionIndices.Add( a );
					collisionIndices.Add( b );
					collisionIndices.Add( c );
				}
			}

			if ( localVerts.Count == 0 || localIndices.Count < 3 )
				continue;

			var bounds = new BBox( minPos, maxPos );
			var mesh = new Mesh( mat ) { Bounds = bounds };
			mesh.CreateVertexBuffer( localVerts.Count, localVerts );
			mesh.CreateIndexBuffer( localIndices.Count, localIndices );
			builder.AddMesh( mesh );

			if ( passes?.Secondary != null )
			{
				var transMesh = new Mesh( passes.Secondary ) { Bounds = bounds };
				transMesh.CreateVertexBuffer( localVerts.Count, localVerts );
				transMesh.CreateIndexBuffer( localIndices.Count, localIndices );
				builder.AddMesh( transMesh );
			}
		}

		// Zero-extent traces and swept/player collision have independent UE2 switches.
		Vector3[] tracePoints = allPositions, solidPoints = allPositions;
		if ( (sm.UseSimpleLineCollision || sm.UseSimpleBoxCollision)
			&& ReadProxy( host, pkg, sm, flipWindingForNegativeScale, out var points, out var triangles ) )
		{
			if ( sm.UseSimpleLineCollision ) (tracePoints, traceIndices) = (points, triangles);
			if ( sm.UseSimpleBoxCollision ) (solidPoints, collisionIndices) = (points, triangles);
			if ( sm.UseSimpleLineCollision != sm.UseSimpleBoxCollision )
				builder.WithData( new UeStaticCollisionData { SeparateLineMesh = true } );
		}

		if ( traceIndices.Count >= 3 )
			builder.AddTraceMesh( tracePoints, traceIndices.ToArray() );

		if ( collisionIndices.Count >= 3 )
			builder.AddCollisionMesh( solidPoints, collisionIndices.ToArray() );

		return builder.Create();
	}

	// Collision-only model for placements whose visuals are already baked into a combined static mesh batch.
	internal static Model BuildCollisionModel( UnrealEngine2Mount host, UnrealPackage pkg, UnrealStaticMeshData sm,
		string modelName, bool flipWindingForNegativeScale )
	{
		if ( sm == null || sm.Vertices.Length == 0 || sm.Indices.Length == 0 || sm.Sections.Length == 0 )
			return null;

		var allPositions = new Vector3[sm.Vertices.Length];
		for ( int i = 0; i < sm.Vertices.Length; i++ )
			allPositions[i] = UnrealMath.ToPosition( sm.Vertices[i].Position );

		var collisionIndices = new List<int>( sm.Indices.Length );
		var traceIndices = new List<int>( sm.Indices.Length );
		for ( int s = 0; s < sm.Sections.Length; s++ )
		{
			if ( s < sm.Materials.Count && !sm.Materials[s].EnableCollision ) continue;
			var sec = sm.Sections[s];
			int idxCount = sec.NumFaces * 3;
			if ( idxCount <= 0 || sec.FirstIndex + idxCount > sm.Indices.Length ) continue;

			for ( int f = 0; f < sec.NumFaces; f++ )
			{
				int baseI = sec.FirstIndex + f * 3;
				int i0 = sm.Indices[baseI];
				int i1 = sm.Indices[baseI + 1];
				int i2 = sm.Indices[baseI + 2];
				if ( i0 >= sm.Vertices.Length || i1 >= sm.Vertices.Length || i2 >= sm.Vertices.Length ) continue;

				int b = flipWindingForNegativeScale ? i2 : i1;
				int c = flipWindingForNegativeScale ? i1 : i2;
				traceIndices.Add( i0 ); traceIndices.Add( b ); traceIndices.Add( c );
				collisionIndices.Add( i0 ); collisionIndices.Add( b ); collisionIndices.Add( c );
			}
		}

		var builder = Model.Builder.WithName( modelName );
		Vector3[] tracePoints = allPositions, solidPoints = allPositions;
		if ( (sm.UseSimpleLineCollision || sm.UseSimpleBoxCollision)
			&& ReadProxy( host, pkg, sm, flipWindingForNegativeScale, out var points, out var triangles ) )
		{
			if ( sm.UseSimpleLineCollision ) (tracePoints, traceIndices) = (points, triangles);
			if ( sm.UseSimpleBoxCollision ) (solidPoints, collisionIndices) = (points, triangles);
			if ( sm.UseSimpleLineCollision != sm.UseSimpleBoxCollision )
				builder.WithData( new UeStaticCollisionData { SeparateLineMesh = true } );
		}

		if ( traceIndices.Count < 3 && collisionIndices.Count < 3 )
			return null;

		if ( traceIndices.Count >= 3 )
			builder.AddTraceMesh( tracePoints, traceIndices.ToArray() );
		if ( collisionIndices.Count >= 3 )
			builder.AddCollisionMesh( solidPoints, collisionIndices.ToArray() );

		return builder.Create();
	}

	// A ModelCollider only uses the physics mesh. Give line queries their own physical shape
	// on placements whose native line and swept collision geometry differ.
	internal static Model BuildLineCollider( UnrealEngine2Mount host, UnrealPackage pkg, UnrealExport exp, string name, bool flip )
	{
		var sm = UnrealStaticMesh.Read( pkg, exp );
		Vector3[] points;
		List<int> indices;
		if ( !sm.UseSimpleLineCollision || !ReadProxy( host, pkg, sm, flip, out points, out indices ) )
		{
			points = sm.Vertices.Select( v => UnrealMath.ToPosition( v.Position ) ).ToArray();
			indices = new();
			for ( int i = 0; i < sm.Sections.Length; i++ )
			{
				if ( i < sm.Materials.Count && !sm.Materials[i].EnableCollision ) continue;
				var sec = sm.Sections[i];
				int end = sec.FirstIndex + sec.NumFaces * 3;
				if ( end > sm.Indices.Length ) continue;
				for ( int t = sec.FirstIndex; t < end; t += 3 )
				{
					int a = sm.Indices[t], b = sm.Indices[t + 1], c = sm.Indices[t + 2];
					if ( (uint)a >= points.Length || (uint)b >= points.Length || (uint)c >= points.Length ) continue;
					indices.Add( a ); indices.Add( flip ? c : b ); indices.Add( flip ? b : c );
				}
			}
		}
		if ( indices.Count == 0 ) return null;
		var builder = Model.Builder.WithName( name );
		builder.AddCollisionMesh( points, indices.ToArray() );
		return builder.Create();
	}

	static bool ReadProxy( UnrealEngine2Mount host, UnrealPackage pkg, UnrealStaticMeshData sm, bool flipWindingForNegativeScale,
		out Vector3[] points, out List<int> triangles )
	{
		points = null;
		triangles = null;
		if ( !host.TryResolveObject( pkg, sm.CollisionModel, ".usx", out var owner, out var proxy, expectedClass: "Model" ) ) return false;
		var brush = UnrealLevel.ReadBspModel( owner, proxy );
		triangles = new List<int>();
		foreach ( var node in brush.Nodes )
		{
			int first = node.VertPoolIndex;
			if ( node.NumVertices < 3 || first < 0 || first > brush.Verts.Length - node.NumVertices ) continue;
			int a = brush.Verts[first].PointIndex;
			for ( int k = 1; k + 1 < node.NumVertices; k++ )
			{
				int b = brush.Verts[first + k].PointIndex;
				int c = brush.Verts[first + k + 1].PointIndex;
				if ( (uint)a >= brush.Points.Length || (uint)b >= brush.Points.Length || (uint)c >= brush.Points.Length ) continue;
				triangles.Add( a );
				triangles.Add( flipWindingForNegativeScale ? b : c );
				triangles.Add( flipWindingForNegativeScale ? c : b );
			}
		}
		if ( triangles.Count == 0 ) return false;
		points = brush.Points.Select( UnrealMath.ToPosition ).ToArray();
		return true;
	}

}

[Sandbox.ModelEditor.GameData( "ue2_static_collision" )]
public sealed class UeStaticCollisionData
{
	public bool SeparateLineMesh { get; set; }
}

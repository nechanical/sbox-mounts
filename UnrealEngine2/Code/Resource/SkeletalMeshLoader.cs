using System.Runtime.InteropServices;
using UnrealEngine2.Unreal;

namespace UnrealEngine2;

[StructLayout( LayoutKind.Sequential, Pack = 1 )]
public struct UeSkinnedVertex( Vector3 position, Vector3 normal, Vector2 texcoord, Color32 blendIndices, Color32 blendWeights )
{
	[VertexLayout.Position]
	public Vector3 position = position;

	[VertexLayout.Normal]
	public Vector3 normal = normal;

	[VertexLayout.TexCoord]
	public Vector2 texcoord = texcoord;

	[VertexLayout.BlendIndices]
	public Color32 blendIndices = blendIndices;

	[VertexLayout.BlendWeight]
	public Color32 blendWeights = blendWeights;
}

[StructLayout( LayoutKind.Sequential, Pack = 1 )]
struct UeScaledSkinnedVertex( UeSkinnedVertex vertex )
{
	[VertexLayout.Position]
	public Vector3 position = vertex.position;
	[VertexLayout.Normal]
	public Vector3 normal = vertex.normal;
	[VertexLayout.TexCoord]
	public Vector2 texcoord = vertex.texcoord;
	[VertexLayout.BlendIndices]
	public Color32 blendIndices = vertex.blendIndices;
	[VertexLayout.BlendWeight]
	public Color32 blendWeights = vertex.blendWeights;
	// Keep all four palette indices available after the compute skinning pass.
	[VertexLayout.TexCoord( 1 )]
	public Vector2 skinIndices = new( vertex.blendIndices.r + vertex.blendIndices.g * 256, vertex.blendIndices.b + vertex.blendIndices.a * 256 );
}

/// <summary>
/// Loads UE2.5 SkeletalMesh exports (.ukx) along with their authored import transform (Scale/Origin/RotOrigin),
/// skeleton, sockets, hitboxes, animation sequences and notify metadata.
/// </summary>
public sealed class SkeletalMeshLoader( string packageRelPath, string packageName, string exportPath ) : ResourceLoader<UnrealEngine2Mount>
{
	protected override object Load()
	{
		var pkg = Host.LoadPackageByPath( packageRelPath, packageName );
		var exp = pkg.FindExport( exportPath, expectedClass: "SkeletalMesh" );
		if ( exp == null ) return Model.Error;

		return BuildModel( Host, pkg, exp, Path ) ?? Model.Error;
	}

	protected override async Task<object> LoadAsync()
	{
		var (pkg, exp, skm, pinnedAnims) = await GameTask.RunInThreadAsync( () =>
		{
			var p = Host.LoadPackageByPath( packageRelPath, packageName );
			var e = p.FindExport( exportPath, expectedClass: "SkeletalMesh" );
			if ( e == null ) return (p, (UnrealExport)null, (UnrealSkeletalMeshData)null, (List<UnrealMeshAnimationData>)null);

			var parsed = UnrealSkeletalMesh.ReadMesh( p, e );
			// Pre-parse animation track data on the worker thread and keep strong references
			// until BuildModel consumes them on the main thread.
			var anims = new List<UnrealMeshAnimationData>();
			if ( parsed.RefSkeleton.Length > 0 )
			{
				if ( Host.TryResolveObject( p, parsed.DefaultAnim, ".ukx", out var animOwner, out var animExp, expectedClass: "MeshAnimation" ) )
				{
					try { anims.Add( Host.GetAnimationData( animOwner, animExp ) ); }
					catch ( Exception ex ) when ( ex is IOException or InvalidDataException ) { }
				}
				var bones = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
				for ( int i = 0; i < parsed.RefSkeleton.Length; i++ ) bones.TryAdd( parsed.RefSkeleton[i].Name, i );
				foreach ( var sec in Host.GetSecondaryAnimations( p, e, parsed, bones ) )
				{
					try { anims.Add( Host.GetAnimationData( sec.OwnerPackage, sec.LocalExport ) ); }
					catch ( Exception ex ) when ( ex is IOException or InvalidDataException ) { }
				}
			}
			return (p, e, parsed, anims);
		} );

		await GameTask.MainThread();
		if ( !Host.IsMounted || !ReferenceEquals( Host.GetByPath( Path ), this ) || exp == null || skm == null ) return Model.Error;

		var model = BuildModel( Host, pkg, exp, Path, preloaded: skm ) ?? Model.Error;
		pinnedAnims?.Clear();
		return model;
	}

	public static Model BuildModel( UnrealEngine2Mount host, UnrealPackage pkg, UnrealExport export, string modelName,
		UnrealObjectRef[] skinOverrides = null, UnrealPackage skinOwnerPkg = null, UnrealSkeletalMeshData preloaded = null )
	{
		var skm = preloaded ?? UnrealSkeletalMesh.ReadMesh( pkg, export );
		if ( skm.Points.Length == 0 || skm.Wedges.Length == 0 || skm.Faces.Length == 0 )
			return null;

		var builder = Model.Builder.WithName( modelName );
		int numBones = skm.RefSkeleton.Length;

		// Authored UE2 import transform (Scale, Origin, RotOrigin) converted into s&box space
		var meshScale = new Vector3(
			MathF.Abs( skm.Scale.X ) > 1e-5f ? skm.Scale.X : 1f,
			MathF.Abs( skm.Scale.Y ) > 1e-5f ? skm.Scale.Y : 1f,
			MathF.Abs( skm.Scale.Z ) > 1e-5f ? skm.Scale.Z : 1f );
		var meshOrigin = UnrealMath.ToPosition( skm.Origin );
		var meshRot = UnrealMath.ToRotation( skm.RotOrigin );
		bool negativeScaleDet = (meshScale.x * meshScale.y * meshScale.z) < 0f;

		var import = new MeshImport( meshScale, meshOrigin, meshRot );

		var sourceBind = new Transform[numBones];
		var worldRefTransforms = new Transform[numBones];
		var refRotations = new Rotation[numBones];
		for ( int i = 0; i < numBones; i++ )
		{
			var bone = skm.RefSkeleton[i];
			bool isRoot = bone.ParentIndex < 0 || bone.ParentIndex >= i;
			var local = new Transform( UnrealMath.ToPosition( bone.Position ), BoneRotation( bone.Orientation, isRoot ) );
			sourceBind[i] = isRoot ? local : sourceBind[bone.ParentIndex].ToWorld( local );
			refRotations[i] = isRoot ? (meshRot * local.Rotation).Normal : local.Rotation;

			// Bone pivots receive the same mesh-space transform as the vertices.
			var world = import.Uniform && !isRoot
				? worldRefTransforms[bone.ParentIndex].ToWorld( new Transform( local.Position * meshScale, local.Rotation ) )
				: new Transform( import.ApplyPoint( sourceBind[i].Position ), (meshRot * sourceBind[i].Rotation).Normal );
			worldRefTransforms[i] = world;
			string parent = isRoot ? null : skm.RefSkeleton[bone.ParentIndex].Name;
			builder.AddBone( bone.Name, world.Position, world.Rotation, parent );
		}

		NonuniformSkinning skinning = null;
		if ( Graphics.IsAvailable && !import.Uniform && numBones is > 0 and <= byte.MaxValue )
		{
			string reference = "__ue2_scale_reference";
			while ( skm.RefSkeleton.Any( bone => string.Equals( bone.Name, reference, StringComparison.OrdinalIgnoreCase ) ) )
				reference += "_";
			builder.AddBone( reference, Vector3.Zero, Rotation.Identity );
			skinning = new NonuniformSkinning( modelName, import, worldRefTransforms );
		}
		var (sboxPoints, primaryBones, traceIndices) = BuildLod( 0, skm.Lods[0], host, pkg, skm, builder, import, negativeScaleDet, skinning, skinOverrides, skinOwnerPkg );
		// UE2 stores relative display factors. Scale the model's diameter by their
		// reciprocals to supply switch distances to the s&box builder.
		float diameter = MathF.Max( 1f, 2 * skm.BoundingSphere.Radius * UnrealMath.UnitScale );
		diameter *= MathF.Max( MathF.Abs( meshScale.x ), MathF.Max( MathF.Abs( meshScale.y ), MathF.Abs( meshScale.z ) ) );
		float distance = 0f;
		int level = 1;
		for ( ; level < Math.Min( 8, skm.Lods.Length ); level++ )
		{
			float factor = skm.Lods[level - 1].DisplayFactor;
			if ( factor <= 0f ) break; // the preceding tier has no farther transition
			distance = MathF.Max( distance + 0.01f, diameter / factor );
			builder.WithLodDistance( level, distance );
			BuildLod( level, skm.Lods[level], host, pkg, skm, builder, import, negativeScaleDet, skinning, skinOverrides, skinOwnerPkg );
		}

		// ModelBuilder initializes eight finite switch distances, even for absent meshes.
		// Keep the last authored level visible at arbitrarily small screen sizes.
		for ( ; level < 8; level++ ) builder.WithLodDistance( level, float.MaxValue );

		if ( numBones > 0 )
		{
			var meshBones = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
			for ( int i = 0; i < numBones; i++ ) meshBones.TryAdd( skm.RefSkeleton[i].Name, i );
			var socketPivots = new List<SocketPivot>();
			foreach ( var socket in skm.Attachments )
			{
				if ( !meshBones.TryGetValue( socket.Bone, out int parent ) ) continue;
				// Conjugating the FCoords basis by the Y mirror gives mirrored X and Z
				// and the negative mirrored Y. LookAt reconstructs the latter from X and Z.
				var rotation = Rotation.LookAt( UnrealMath.ToDirection( socket.XAxis ), UnrealMath.ToDirection( socket.ZAxis ) );
				var offset = UnrealMath.ToPosition( socket.Origin );
				string parentName = skm.RefSkeleton[parent].Name;
				if ( !import.Uniform && offset != Vector3.Zero )
				{
					// A translated socket needs a different local offset as its parent turns under nonuniform scale.
					string pivot = $"__ue2_socket_{socketPivots.Count}";
					while ( meshBones.ContainsKey( pivot ) ) pivot += "_";
					var point = import.ApplyPoint( sourceBind[parent].PointToWorld( offset ) );
					builder.AddBone( pivot, point, worldRefTransforms[parent].Rotation, parentName );
					socketPivots.Add( new( parent, offset ) );
					builder.AddAttachment( socket.Name, Vector3.Zero, rotation, pivot );
				}
				else
				{
					builder.AddAttachment( socket.Name, offset * meshScale, rotation, parentName );
				}
			}
			AddHitboxes( builder, skm.RefSkeleton, worldRefTransforms, sboxPoints, primaryBones );

			var animations = new AnimationImporter( host, builder, meshBones, skm.RefSkeleton, refRotations, import, skinning != null, socketPivots );
			if ( host.TryResolveObject( pkg, skm.DefaultAnim, ".ukx", out var owner, out var animation, expectedClass: "MeshAnimation" ) )
				animations.Import( owner, animation, primary: true );
			foreach ( var secondary in host.GetSecondaryAnimations( pkg, export, skm, meshBones ) )
				animations.Import( secondary.OwnerPackage, secondary.LocalExport, primary: false );
			if ( animations.Metadata.Sequences.Count > 0 )
				builder.WithData( animations.Metadata );
		}

		AddCollision( builder, skm, import, sourceBind, worldRefTransforms, sboxPoints, traceIndices );
		return builder.Create();
	}

	static (Vector3[] Points, int[] PrimaryBones, List<int> TraceIndices) BuildLod( int level, SkelLod lod, UnrealEngine2Mount host,
		UnrealPackage pkg, UnrealSkeletalMeshData skm, ModelBuilder builder, MeshImport import, bool negativeScaleDet, NonuniformSkinning skinning,
		UnrealObjectRef[] skinOverrides, UnrealPackage skinOwnerPkg )
	{
		int numPoints = lod.Points.Length;
		int numWedges = lod.Wedges.Length;
		// Convert bind-pose points into s&box coordinates with authored import transform
		var sboxPoints = new Vector3[numPoints];
		for ( int i = 0; i < numPoints; i++ )
			sboxPoints[i] = import.ApplyPoint( UnrealMath.ToPosition( lod.Points[i] ) );

		// Accumulate smooth per-point normals matching emitted CCW triangle winding (W0, W1, W2)
		var pointNormals = new Vector3[numPoints];
		for ( int f = 0; f < lod.Faces.Length; f++ )
		{
			var face = lod.Faces[f];
			if ( face.W0 >= numWedges || face.W1 >= numWedges || face.W2 >= numWedges ) continue;
			int wA = face.W0;
			int wB = negativeScaleDet ? face.W2 : face.W1;
			int wC = negativeScaleDet ? face.W1 : face.W2;

			int p0 = lod.Wedges[wA].PointIndex;
			int p1 = lod.Wedges[wB].PointIndex;
			int p2 = lod.Wedges[wC].PointIndex;
			if ( p0 >= numPoints || p1 >= numPoints || p2 >= numPoints ) continue;

			var e1 = sboxPoints[p1] - sboxPoints[p0];
			var e2 = sboxPoints[p2] - sboxPoints[p0];
			var fn = Vector3.Cross( e1, e2 );
			pointNormals[p0] += fn;
			pointNormals[p1] += fn;
			pointNormals[p2] += fn;
		}
		for ( int i = 0; i < numPoints; i++ )
		{
			var n = pointNormals[i];
			pointNormals[i] = n.LengthSquared > 1e-6f ? n.Normal : Vector3.Up;
		}

		// Pack top-4 bone influences per point
		var pointInfluences = BuildPointInfluences( numPoints, skm.RefSkeleton.Length, lod.Influences, out var primaryBones );

		// Multiple native slots can refer to the same texture or Skins override.
		var facesByMat = new Dictionary<int, List<SkelFace>>();
		for ( int f = 0; f < lod.Faces.Length; f++ )
		{
			var face = lod.Faces[f];
			int textureIndex = skm.GetMaterialTextureIndex( face.MaterialIndex, skinOverrides );
			if ( !facesByMat.TryGetValue( textureIndex, out var list ) )
				facesByMat[textureIndex] = list = new List<SkelFace>();
			list.Add( face );
		}

		var traceIndices = level == 0 ? new List<int>( lod.Faces.Length * 3 ) : null;

		foreach ( var (matIdx, matFaces) in facesByMat )
		{
			UnrealObjectRef matRef = (uint)matIdx < skm.Materials.Length ? skm.Materials[matIdx] : default;
			var materialOwner = pkg;
			if ( skinOverrides != null && (uint)matIdx < skinOverrides.Length && !skinOverrides[matIdx].IsNull )
			{
				matRef = skinOverrides[matIdx];
				materialOwner = matRef.OwnerPackage ?? skinOwnerPkg ?? pkg;
			}
			var passes = host.GetOrCreateMaterialPasses( materialOwner, matRef );
			var mat = passes?.Primary ?? host.GetFallbackMaterial();
			if ( skinning != null ) mat = skinning.Apply( mat );

			var localVerts = new List<UeSkinnedVertex>();
			var localIndices = new List<int>( matFaces.Count * 3 );
			var wedgeRemap = new Dictionary<int, int>();
			var minPos = new Vector3( float.MaxValue );
			var maxPos = new Vector3( float.MinValue );

			int AddWedge( int wedgeIdx )
			{
				if ( wedgeRemap.TryGetValue( wedgeIdx, out int dst ) )
					return dst;

				dst = localVerts.Count;
				wedgeRemap[wedgeIdx] = dst;

				var w = lod.Wedges[wedgeIdx];
				int pt = w.PointIndex < numPoints ? w.PointIndex : 0;
				var pos = sboxPoints[pt];
				var nrm = pointNormals[pt];
				var uv = new Vector2( w.U, w.V );
				var (bIdx, bWgt) = pointInfluences[pt];

				localVerts.Add( new UeSkinnedVertex( pos, nrm, uv, bIdx, bWgt ) );
				minPos = Vector3.Min( minPos, pos );
				maxPos = Vector3.Max( maxPos, pos );
				return dst;
			}

			foreach ( var face in matFaces )
			{
				if ( face.W0 >= numWedges || face.W1 >= numWedges || face.W2 >= numWedges ) continue;

				int wA = face.W0;
				int wB = negativeScaleDet ? face.W2 : face.W1;
				int wC = negativeScaleDet ? face.W1 : face.W2;

				// UE2 LH-CW mirrored on Y becomes RH-CCW (W0, W1, W2)
				localIndices.Add( AddWedge( wA ) );
				localIndices.Add( AddWedge( wB ) );
				localIndices.Add( AddWedge( wC ) );

				int p0 = lod.Wedges[wA].PointIndex;
				int p1 = lod.Wedges[wB].PointIndex;
				int p2 = lod.Wedges[wC].PointIndex;
				if ( traceIndices != null && p0 < numPoints && p1 < numPoints && p2 < numPoints )
				{
					traceIndices.Add( p0 );
					traceIndices.Add( p1 );
					traceIndices.Add( p2 );
				}
			}

			if ( localVerts.Count == 0 || localIndices.Count < 3 )
				continue;
			var bounds = new BBox( minPos, maxPos );
			var scaledVerts = skinning?.BuildVertices( localVerts );
			void AddPass( Material material )
			{
				var mesh = new Mesh( material ) { Bounds = bounds };
				if ( scaledVerts == null ) mesh.CreateVertexBuffer( localVerts.Count, localVerts );
				else mesh.CreateVertexBuffer( scaledVerts.Length, scaledVerts );
				mesh.CreateIndexBuffer( localIndices.Count, localIndices );
				builder.AddMesh( mesh, level );
			}
			AddPass( mat );
			if ( passes?.Secondary != null )
				AddPass( skinning == null ? passes.Secondary : skinning.Apply( passes.Secondary ) );
		}

		return (sboxPoints, primaryBones, traceIndices);
	}

	readonly record struct SocketPivot( int Parent, Vector3 Offset );

	sealed class NonuniformSkinning
	{
		readonly string modelName;
		readonly MeshImport import;
		readonly Texture pivots;
		readonly byte referenceBone;
		readonly Dictionary<Material, Material> variants = new();

		public NonuniformSkinning( string modelName, MeshImport import, Transform[] bindPose )
		{
			this.modelName = modelName;
			this.import = import;
			referenceBone = (byte)bindPose.Length;
			var positions = bindPose.Select( bone => new Vector4( bone.Position, 0 ) ).ToArray();
			pivots = Texture.Create( positions.Length, 1, ImageFormat.RGBA32323232F )
				.WithStaticUsage().WithData<Vector4>( positions ).Finish();
		}

		public Material Apply( Material original )
		{
			if ( variants.TryGetValue( original, out var variant ) ) return variant;
			variant = original.CreateCopy( $"{original.Name} ({modelName})" );
			variant.SetFeature( "F_UE_SKEL_SCALE", 1 );
			variant.Set( "g_vUeSkelScale", import.Scale );
			var q = import.Rotation;
			variant.Set( "g_vUeSkelRotation", new Vector4( q.x, q.y, q.z, q.w ) );
			variant.Set( "g_nUeSkelReference", (int)referenceBone );
			variant.Set( "g_tUeSkelPivots", pivots );
			variants.Add( original, variant );
			return variant;
		}

		public UeScaledSkinnedVertex[] BuildVertices( List<UeSkinnedVertex> vertices )
		{
			var result = new UeScaledSkinnedVertex[vertices.Count + 1];
			for ( int i = 0; i < vertices.Count; i++ ) result[i] = new( vertices[i] );

			// Keep the fixed reference in every draw's skinning palette without adding any triangles.
			var first = vertices[0];
			result[^1] = new( new UeSkinnedVertex( first.position, first.normal, first.texcoord,
				new Color32( referenceBone, 0, 0, 0 ), new Color32( 255, 0, 0, 0 ) ) );
			return result;
		}
	}

	readonly record struct MeshImport( Vector3 Scale, Vector3 Origin, Rotation Rotation )
	{
		public bool Uniform => Scale.x == Scale.y && Scale.y == Scale.z;
		public Vector3 ApplyPoint( Vector3 point ) => Rotation * ((point - Origin) * Scale);

		// In a parent's frame, the difference between two imported mesh-space points is R^-1 S R d.
		// Origin and import rotation cancel. For a uniform scale the two parent rotations cancel too.
		public Vector3 ChildOffset( Vector3 offset, Rotation parent )
			=> Uniform ? offset * Scale : parent.Inverse * ((parent * offset) * Scale);
	}

	static void AddCollision( ModelBuilder builder, UnrealSkeletalMeshData mesh, MeshImport import,
		Transform[] sourceBind, Transform[] bindPose, Vector3[] points, List<int> visualTriangles )
	{
		if ( mesh.Collision.Length == 0 )
		{
			// Native convex cooking can return an empty hull for large point clouds.
			// A support point in each axial, diagonal and corner direction keeps this hull bounded.
			var support = new HashSet<Vector3>();
			for ( int x = -1; x <= 1; x++ )
				for ( int y = -1; y <= 1; y++ )
					for ( int z = -1; z <= 1; z++ )
					{
						if ( x == 0 && y == 0 && z == 0 ) continue;
						var dir = new Vector3( x, y, z );
						Vector3 best = points[0];
						float max = Vector3.Dot( best, dir );
						foreach ( var point in points )
						{
							float d = Vector3.Dot( point, dir );
							if ( d > max ) (best, max) = (point, d);
						}
						support.Add( best );
					}
			var hull = support.ToArray();
			var bounds = BBox.FromPoints( points );
			if ( HasVolume( hull ) )
				builder.AddCollisionHull( hull );
			else
				builder.AddCollisionBox( Vector3.Max( bounds.Size * 0.5f, new Vector3( 0.125f ) ), bounds.Center );
			if ( visualTriangles.Count > 0 ) builder.AddTraceMesh( points, visualTriangles.ToArray() );
			return;
		}

		var bodies = new Dictionary<int, PhysicsBodyBuilder>();
		var tracePoints = new List<Vector3>();
		var traceIndices = new List<int>();
		foreach ( var primitive in mesh.Collision )
		{
			int bone = Array.FindIndex( mesh.RefSkeleton, b => string.Equals( b.Name, primitive.Bone, StringComparison.OrdinalIgnoreCase ) );
			if ( bone < 0 ) continue;
			var offset = UnrealMath.ToPosition( primitive.Offset );
			var radii = UnrealMath.ToScale( primitive.Radii ) * UnrealMath.UnitScale;
			if ( radii.x <= 0 || radii.y <= 0 || radii.z <= 0 ) continue;

			// Transform the whole primitive so rotated bones under nonuniform mesh scale keep their shape.
			var local = new List<Vector3>();
			Vector3 ToModel( Vector3 p ) => import.ApplyPoint( sourceBind[bone].PointToWorld( offset + p * radii ) );
			int first = tracePoints.Count;
			void Vertex( Vector3 p )
			{
				var model = ToModel( p );
				local.Add( bindPose[bone].PointToLocal( model ) );
				if ( primitive.BlockLine ) tracePoints.Add( model );
			}
			void Tri( int a, int b, int c )
			{
				if ( !primitive.BlockLine ) return;
				traceIndices.Add( first + a );
				bool mirrored = import.Scale.x * import.Scale.y * import.Scale.z < 0;
				traceIndices.Add( first + (mirrored ? c : b) );
				traceIndices.Add( first + (mirrored ? b : c) );
			}
			if ( primitive.Sphere )
			{
				const int sides = 8, rings = 5;
				Vertex( Vector3.Down );
				for ( int row = 1; row <= rings; row++ )
				{
					float lat = MathF.PI * row / (rings + 1) - MathF.PI / 2;
					for ( int col = 0; col < sides; col++ )
					{
						float lon = MathF.Tau * col / sides;
						Vertex( new Vector3( MathF.Cos( lat ) * MathF.Cos( lon ), MathF.Cos( lat ) * MathF.Sin( lon ), MathF.Sin( lat ) ) );
					}
				}
				Vertex( Vector3.Up );
				for ( int col = 0; col < sides; col++ )
				{
					int a = col + 1, b = (col + 1) % sides + 1;
					Tri( 0, b, a );
					for ( int row = 1; row < rings; row++, a += sides, b += sides )
					{
						Tri( a, b, a + sides ); Tri( b, b + sides, a + sides );
					}
					Tri( a, b, local.Count - 1 );
				}
			}
			else
			{
				for ( int i = 0; i < 8; i++ ) Vertex( new Vector3( (i & 1) * 2 - 1, (i & 2) - 1, (i >> 2) * 2 - 1 ) );
				void Quad( int a, int b, int c, int d ) { Tri( a, b, c ); Tri( a, c, d ); }
				Quad( 0, 2, 3, 1 ); Quad( 4, 5, 7, 6 ); Quad( 0, 1, 5, 4 );
				Quad( 2, 6, 7, 3 ); Quad( 0, 4, 6, 2 ); Quad( 1, 3, 7, 5 );
			}

			if ( !primitive.BlockExtent && !primitive.BlockKarma ) continue;
			if ( !bodies.TryGetValue( bone, out var body ) )
				bodies[bone] = body = builder.AddBody( boneName: mesh.RefSkeleton[bone].Name ).SetBindPose( bindPose[bone] );
			if ( primitive.Sphere && import.Uniform )
				body.AddSphere( new Sphere( bindPose[bone].PointToLocal( ToModel( Vector3.Zero ) ), radii.x * MathF.Abs( import.Scale.x ) ) );
			else
				body.AddHull( local.ToArray() );
		}
		if ( traceIndices.Count > 0 ) builder.AddTraceMesh( tracePoints.ToArray(), traceIndices.ToArray() );
	}

	static bool HasVolume( Vector3[] points )
	{
		if ( points.Length < 4 ) return false;
		var origin = points[0];
		var axis = (points[1] - origin).Normal;
		foreach ( var p in points )
		{
			var n = Vector3.Cross( axis, p - origin );
			if ( n.LengthSquared < 1e-6f ) continue;
			n = n.Normal;
			return points.Any( q => MathF.Abs( Vector3.Dot( n, q - origin ) ) > 0.001f );
		}
		return false;
	}

	static Rotation BoneRotation( UQuat q, bool isRoot )
		=> UnrealMath.ToRotation( isRoot ? q : new UQuat( -q.X, -q.Y, -q.Z, q.W ) );

	static (Color32 Indices, Color32 Weights)[] BuildPointInfluences( int numPoints, int numBones, SkelInfluence[] influences, out int[] primaryBones )
	{
		primaryBones = new int[numPoints];
		Array.Fill( primaryBones, -1 );
		var result = new (Color32, Color32)[numPoints];
		var perPoint = new List<(byte bone, float weight)>[numPoints];

		for ( int i = 0; i < influences.Length; i++ )
		{
			var inf = influences[i];
			if ( inf.PointIndex >= numPoints || inf.Weight <= 0f || inf.BoneIndex >= numBones || inf.BoneIndex > byte.MaxValue ) continue;
			byte bone = (byte)inf.BoneIndex;

			perPoint[inf.PointIndex] ??= new List<(byte, float)>( 4 );
			perPoint[inf.PointIndex].Add( (bone, inf.Weight) );
		}

		// Allocate once outside the loop (meshes like Thompson have >30k points)
		Span<byte> idx = stackalloc byte[4];
		Span<byte> wgt = stackalloc byte[4];

		for ( int p = 0; p < numPoints; p++ )
		{
			var list = perPoint[p];
			if ( list == null || list.Count == 0 )
			{
				result[p] = (new Color32( 0, 0, 0, 0 ), new Color32( 255, 0, 0, 0 ));
				continue;
			}

			if ( list.Count > 1 )
			{
				list.Sort( ( a, b ) => b.weight.CompareTo( a.weight ) );
				if ( list.Count > 4 ) list.RemoveRange( 4, list.Count - 4 );
			}
			primaryBones[p] = list[0].bone;

			float sum = 0f;
			for ( int i = 0; i < list.Count; i++ ) sum += list[i].weight;
			if ( sum <= 1e-6f ) sum = 1f;

			idx.Clear();
			wgt.Clear();
			int wSum = 0;

			for ( int i = 0; i < list.Count; i++ )
			{
				idx[i] = list[i].bone;
				int w = (int)MathF.Round( (list[i].weight / sum) * 255f );
				w = Math.Clamp( w, 0, 255 );
				wgt[i] = (byte)w;
				wSum += w;
			}

			if ( wSum != 255 )
			{
				int diff = 255 - wSum;
				wgt[0] = (byte)Math.Clamp( wgt[0] + diff, 0, 255 );
			}

			result[p] = (
				new Color32( idx[0], idx[1], idx[2], idx[3] ),
				new Color32( wgt[0], wgt[1], wgt[2], wgt[3] )
			);
		}

		return result;
	}

	static void AddHitboxes( ModelBuilder builder, SkelBone[] bones, Transform[] bindPose, Vector3[] points, int[] primaryBones )
	{
		var bounds = new BBox[bones.Length];
		var counts = new int[bones.Length];
		for ( int i = 0; i < points.Length; i++ )
		{
			int bone = primaryBones[i];
			if ( bone < 0 ) continue;
			var p = bindPose[bone].PointToLocal( points[i] );
			bounds[bone] = counts[bone]++ == 0 ? new BBox( p, p ) : bounds[bone].AddPoint( p );
		}

		HitboxSetBuilder set = null;
		for ( int i = 0; i < bones.Length; i++ )
		{
			var box = bounds[i];
			if ( counts[i] < 3 || box.Size.Length < 0.25f ) continue;
			var half = Vector3.Max( box.Size * 0.5f, new Vector3( 0.125f ) );
			set ??= builder.AddHitboxSet( "default" );
			string name = bones[i].Name;
			set.AddBox( name, name, new BBox( box.Center - half, box.Center + half ) ).AddTag( HitboxTag( name ) );
		}
	}

	static string HitboxTag( string name )
	{
		string n = name.ToLowerInvariant();
		if ( n.StartsWith( "chr_" ) ) n = n[4..];
		else if ( n.StartsWith( "bip01 " ) ) n = n[6..];
		// The Patriarch's abdominal tentacle ends in TentMain_Head and Snake_Head.
		if ( n.StartsWith( "head" ) || n.StartsWith( "skull" ) || n.StartsWith( "jaw" ) || n.StartsWith( "neck" ) ) return "head";
		if ( n.Contains( "pelvis" ) || n.Contains( "spine" ) || n.Contains( "ribcage" ) || n.Contains( "chest" ) ) return "torso";
		if ( n.Contains( "arm" ) || n.Contains( "hand" ) || n.Contains( "clavic" ) || n.Contains( "finger" ) || n.Contains( "wrist" ) ) return "arm";
		if ( n.Contains( "leg" ) || n.Contains( "thigh" ) || n.Contains( "calf" ) || n.Contains( "ankle" ) || n.Contains( "foot" ) || n.Contains( "toe" ) ) return "leg";
		return "generic";
	}

	static UeAnimEvent ReadEvent( UnrealEngine2Mount host, UnrealPackage pkg, UnrealAnimNotify notify, int frameCount,
		float fps, Dictionary<UnrealObjectRef, string[]> soundPaths )
	{
		float time = Math.Clamp( notify.Time, 0f, 1f );
		var ev = new UeAnimEvent
		{
			NormalizedTime = time, Frame = time * frameCount, TimeSeconds = time * frameCount / fps,
			FunctionName = notify.Function, NotifyClass = notify.NotifyObject.ClassName
		};
		var obj = notify.NotifyObject;
		if ( !host.TryResolveObject( pkg, obj, ".ukx", out var owner, out var export, expectedClass: obj.ClassName ) ) return ev;
		ev.NotifyClass = export.ClassName;
		var props = owner.ReadObjectHeader( owner.CreateExportReader( export ), export );
		var sound = owner.ResolveRef( props.GetInt( "Sound" ) );
		if ( !sound.IsNull )
		{
			ev.SoundObject = $"{sound.PackageName}.{sound.ObjectPath}";
			if ( !soundPaths.TryGetValue( sound, out var paths ) )
				soundPaths[sound] = paths = host.GetNotifySoundPaths( owner, sound ).ToArray();
			ev.SoundPaths = paths;
		}
		ev.Volume = props.GetFloat( "Volume", 1 );
		var radius = props.Find( "Radius" );
		ev.Radius = radius?.Type == UnrealPropertyType.Float ? radius.FloatValue : radius?.IntValue ?? 0;
		ev.RandomPitch = props.GetBool( "bRandomPitch" );
		ev.NotifyName = props.GetString( "NotifyName" );
		var effect = owner.ResolveRef( props.GetInt( "EffectClass" ) );
		if ( !effect.IsNull ) ev.EffectClass = $"{effect.PackageName}.{effect.ObjectPath}";
		ev.EffectTag = props.GetString( "Tag" );
		ev.DrawScale = props.GetFloat( "DrawScale", 1f );
		ev.DrawScale3D = UnrealMath.ToScale( props.GetVec3( "DrawScale3D", new UVec3( 1, 1, 1 ) ) );
		ev.Bone = props.GetString( "Bone" );
		ev.OffsetLocation = UnrealMath.ToPosition( props.GetVec3( "OffsetLocation" ) );
		ev.OffsetRotation = UnrealMath.ToRotation( props.GetRotator( "OffsetRotation" ) );
		ev.Attach = props.GetBool( "Attach" );
		ev.DestroyTag = props.GetString( "DestroyTag" );
		ev.ExpireParticles = props.GetBool( "bExpireParticles", ev.NotifyClass == "AnimNotify_DestroyEffect" );
		return ev;
	}

	sealed class AnimationImporter( UnrealEngine2Mount host, ModelBuilder builder, Dictionary<string, int> meshBoneByName,
		SkelBone[] bones, Rotation[] refRotations, MeshImport import, bool hasScaleReference, List<SocketPivot> socketPivots )
	{
		public UeAnimEventsData Metadata { get; } = new();
		readonly HashSet<string> usedNames = new( StringComparer.OrdinalIgnoreCase );
		readonly Dictionary<UnrealObjectRef, string[]> soundPaths = new();

		public void Import( UnrealPackage animPkg, UnrealExport animExp, bool primary )
		{
			UnrealMeshAnimationData animData;
			try
			{
				animData = host.GetAnimationData( animPkg, animExp );
			}
			catch ( Exception ex ) when ( ex is IOException or InvalidDataException )
			{
				Log.Warning( $"Could not read animation {animPkg.PackageName}.{animExp.FullName}: {ex.Message}" );
				return;
			}
			int numMeshBones = bones.Length;

			var animBoneToMeshBone = new int[animData.RefBoneNames.Length];
			for ( int i = 0; i < animData.RefBoneNames.Length; i++ )
				animBoneToMeshBone[i] = meshBoneByName.TryGetValue( animData.RefBoneNames[i], out int mIdx ) ? mIdx : -1;

			int seqCount = Math.Min( animData.Sequences.Length, animData.Moves.Length );
			string source = $"{animPkg.PackageName}.{animExp.FullName}";

			for ( int s = 0; s < seqCount; s++ )
			{
				var seq = animData.Sequences[s];
				var move = animData.Moves[s];
				if ( string.IsNullOrWhiteSpace( seq.Name ) || seq.NumFrames <= 0 )
					continue;

				string animName = seq.Name;
				if ( !usedNames.Add( animName ) )
				{
					// Keep the historical aliases for duplicate entries in the default set.
					animName = primary ? $"{seq.Name}_{s}" : $"{source}.{seq.Name}";
					if ( !usedNames.Add( animName ) )
					{
						var prefix = animName;
						int suffix = s;
						do { animName = $"{prefix}_{suffix++}"; } while ( !usedNames.Add( animName ) );
					}
				}

				int frameCount = Math.Max( 1, seq.NumFrames );
				float fps = seq.Rate > 0.1f ? seq.Rate : 30f;
				Metadata.Sequences.Add( new()
				{
					Name = animName,
					SourceAnimation = source,
					NumFrames = frameCount,
					FramesPerSecond = fps,
					Events = seq.Notifies.Select( n => ReadEvent( host, animPkg, n, frameCount, fps, soundPaths ) ).ToArray()
				} );

				// Map mesh bone index -> track index in this move.
				// When BoneIndices is empty (common in UE2 blend/additive tracks), fall back to implicit ref-bone order!
				var meshBoneToTrack = new int[numMeshBones];
				Array.Fill( meshBoneToTrack, -1 );

				if ( move.BoneIndices.Length > 0 )
				{
					int trackMapLen = Math.Min( move.BoneIndices.Length, move.Tracks.Length );
					for ( int t = 0; t < trackMapLen; t++ )
					{
						int aBone = move.BoneIndices[t];
						if ( aBone >= 0 && aBone < animBoneToMeshBone.Length )
						{
							int mBone = animBoneToMeshBone[aBone];
							if ( mBone >= 0 && mBone < numMeshBones )
								meshBoneToTrack[mBone] = t;
						}
					}
				}
				else if ( move.Tracks.Length > 0 )
				{
					int startBone = Math.Max( 0, move.StartBone );
					for ( int t = 0; t < move.Tracks.Length; t++ )
					{
						int aBone = startBone + t;
						if ( aBone >= 0 && aBone < animBoneToMeshBone.Length )
						{
							int mBone = animBoneToMeshBone[aBone];
							if ( mBone >= 0 && mBone < numMeshBones )
								meshBoneToTrack[mBone] = t;
						}
					}
				}

				var animBuilder = builder.AddAnimation( animName, fps );
				int socketOffset = numMeshBones + (hasScaleReference ? 1 : 0);
				var framePose = new Transform[socketOffset + socketPivots.Count];
				if ( hasScaleReference ) framePose[numMeshBones] = Transform.Zero;
				var sourceRotations = import.Uniform ? null : new Rotation[numMeshBones];
				float trackDuration = move.TrackTime > 0f ? move.TrackTime : frameCount;

				for ( int f = 0; f < frameCount; f++ )
				{
					float targetTime = frameCount > 1 ? (f * (trackDuration / frameCount)) : 0f;

					for ( int b = 0; b < numMeshBones; b++ )
					{
						int tIdx = meshBoneToTrack[b];
						var track = tIdx < 0 ? null : move.Tracks[tIdx];
						var bone = bones[b];
						bool isRoot = bone.ParentIndex < 0 || bone.ParentIndex >= b;
						var parent = isRoot || sourceRotations == null ? Rotation.Identity : sourceRotations[bone.ParentIndex];
						var pos = SampleTrackPosition( track, targetTime, bone.Position, import, isRoot, parent, trackDuration );
						var rot = SampleTrackRotation( track, targetTime, refRotations[b], isRoot, import.Rotation, trackDuration );
						framePose[b] = new Transform( pos, rot );
						if ( sourceRotations != null )
							sourceRotations[b] = isRoot ? import.Rotation.Inverse * rot : parent * rot;
					}

					for ( int i = 0; i < socketPivots.Count; i++ )
					{
						var pivot = socketPivots[i];
						framePose[socketOffset + i] = new Transform( import.ChildOffset( pivot.Offset, sourceRotations[pivot.Parent] ), Rotation.Identity );
					}
					animBuilder.AddFrame( framePose );
				}
			}
		}
	}

	static void FindKeyBracket( float[] times, int keyCount, float targetTime, out int k0, out int k1, out float alpha, float trackDuration = 0f )
	{
		if ( keyCount <= 1 )
		{
			k0 = 0;
			k1 = 0;
			alpha = 0f;
			return;
		}

		// If KeyTime matches keyCount, search authored sparse key times
		if ( times != null && times.Length == keyCount )
		{
			if ( targetTime <= times[0] )
			{
				k0 = 0; k1 = 0; alpha = 0f;
				return;
			}
			int last = keyCount - 1;
			if ( targetTime >= times[last] )
			{
				k0 = last; k1 = last; alpha = 0f;
				return;
			}

			int lo = 0, hi = last;
			while ( lo + 1 < hi )
			{
				int mid = (lo + hi) >> 1;
				if ( times[mid] <= targetTime ) lo = mid;
				else hi = mid;
			}

			k0 = lo;
			k1 = hi;
			float span = times[k1] - times[k0];
			alpha = span > 1e-6f ? Math.Clamp( (targetTime - times[k0]) / span, 0f, 1f ) : 0f;
			return;
		}

		// Uniformly sampled keys when KeyTime is absent or mismatched
		float samplePos = trackDuration > 1e-6f && trackDuration != keyCount ? (targetTime / trackDuration) * keyCount : targetTime;
		int i0 = Math.Clamp( (int)MathF.Floor( samplePos ), 0, keyCount - 1 );
		int i1 = Math.Clamp( i0 + 1, 0, keyCount - 1 );
		k0 = i0;
		k1 = i1;
		alpha = i0 == i1 ? 0f : Math.Clamp( samplePos - i0, 0f, 1f );
	}

	static Vector3 SampleTrackPosition( UnrealAnimTrack track, float targetTime, UVec3 fallback, MeshImport import, bool isRoot, Rotation parent, float trackDuration )
	{
		Vector3 ConvertPos( UVec3 raw )
		{
			var point = UnrealMath.ToPosition( raw );
			return isRoot ? import.ApplyPoint( point ) : import.ChildOffset( point, parent );
		}
		int n = track?.KeyPos.Length ?? 0;
		if ( n == 0 ) return ConvertPos( fallback );
		if ( n == 1 ) return ConvertPos( track.KeyPos[0] );

		FindKeyBracket( track.KeyTime, n, targetTime, out int k0, out int k1, out float alpha, trackDuration );
		var p0 = ConvertPos( track.KeyPos[k0] );
		if ( k0 == k1 || alpha <= 1e-5f ) return p0;

		var p1 = ConvertPos( track.KeyPos[k1] );
		return Vector3.Lerp( p0, p1, alpha );
	}

	static Rotation SampleTrackRotation( UnrealAnimTrack track, float targetTime, Rotation fallback, bool isRoot, Rotation meshRot, float trackDuration )
	{
		int n = track?.KeyQuat.Length ?? 0;
		if ( n == 0 ) return fallback;

		Rotation ConvertQ( UQuat rawQ )
		{
			var r = BoneRotation( rawQ, isRoot );
			return isRoot ? (meshRot * r).Normal : r;
		}

		if ( n == 1 ) return ConvertQ( track.KeyQuat[0] );

		FindKeyBracket( track.KeyTime, n, targetTime, out int k0, out int k1, out float alpha, trackDuration );
		var r0 = ConvertQ( track.KeyQuat[k0] );
		if ( k0 == k1 || alpha <= 1e-5f ) return r0;

		var r1 = ConvertQ( track.KeyQuat[k1] );
		return Rotation.Slerp( r0, r1, alpha );
	}
}

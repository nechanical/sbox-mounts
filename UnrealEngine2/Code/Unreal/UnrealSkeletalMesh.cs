using System;
using System.Collections.Generic;

namespace UnrealEngine2.Unreal;

public readonly record struct SkelBone(
	string Name,
	uint Flags,
	UQuat Orientation,
	UVec3 Position,
	int NumChildren,
	int ParentIndex );

public readonly record struct SkelInfluence(
	float Weight,
	ushort PointIndex,
	ushort BoneIndex );

public readonly record struct SkelAttachment( string Name, string Bone, UVec3 Origin, UVec3 XAxis, UVec3 YAxis, UVec3 ZAxis );

public readonly record struct UnrealAnimNotify( float Time, string Function, UnrealObjectRef NotifyObject );

public readonly record struct SkelWedge(
	ushort PointIndex,
	float U,
	float V );

public readonly record struct SkelFace(
	ushort W0,
	ushort W1,
	ushort W2,
	ushort MaterialIndex );

public sealed record SkelLod( UVec3[] Points, SkelWedge[] Wedges, SkelFace[] Faces, SkelInfluence[] Influences, float DisplayFactor );

public sealed record SkelCollisionPrimitive( string Bone, UVec3 Offset, UVec3 Radii, bool Sphere, bool BlockKarma, bool BlockLine, bool BlockExtent );

public sealed class UnrealSkeletalMeshData
{
	public UBox BoundingBox { get; init; }
	public USphere BoundingSphere { get; init; }
	public UVec3 Scale { get; init; }
	public UVec3 Origin { get; init; }
	public URotator RotOrigin { get; init; }
	public UnrealObjectRef[] Materials { get; init; } = Array.Empty<UnrealObjectRef>();
	public int[] MaterialTextureIndices { get; init; } = Array.Empty<int>();
	public SkelBone[] RefSkeleton { get; init; } = Array.Empty<SkelBone>();
	public UnrealObjectRef DefaultAnim { get; init; }
	public SkelAttachment[] Attachments { get; init; } = Array.Empty<SkelAttachment>();
	public SkelLod[] Lods { get; init; } = Array.Empty<SkelLod>();
	public SkelCollisionPrimitive[] Collision { get; init; } = Array.Empty<SkelCollisionPrimitive>();
	public UVec3[] Points => Lods.Length > 0 ? Lods[0].Points : Array.Empty<UVec3>();
	public SkelWedge[] Wedges => Lods.Length > 0 ? Lods[0].Wedges : Array.Empty<SkelWedge>();
	public SkelFace[] Faces => Lods.Length > 0 ? Lods[0].Faces : Array.Empty<SkelFace>();
	public SkelInfluence[] Influences => Lods.Length > 0 ? Lods[0].Influences : Array.Empty<SkelInfluence>();

	public int GetMaterialTextureIndex( int faceSlot, UnrealObjectRef[] skinOverrides = null )
	{
		bool IsAddressable( int index ) => (uint)index < Materials.Length ||
			skinOverrides != null && (uint)index < skinOverrides.Length && !skinOverrides[index].IsNull;

		if ( (uint)faceSlot < MaterialTextureIndices.Length )
		{
			int textureIndex = MaterialTextureIndices[faceSlot];
			if ( IsAddressable( textureIndex ) ) return textureIndex;
		}
		if ( IsAddressable( faceSlot ) ) return faceSlot;
		// Some authored single-material meshes reference a missing section slot in every LOD.
		if ( Materials.Length == 1 && !Materials[0].IsNull ) return 0;
		return faceSlot;
	}
}

public sealed class UnrealAnimTrack
{
	public UQuat[] KeyQuat { get; init; } = Array.Empty<UQuat>();
	public UVec3[] KeyPos { get; init; } = Array.Empty<UVec3>();
	public float[] KeyTime { get; init; } = Array.Empty<float>();
}

public sealed class UnrealAnimMove
{
	public UVec3 RootSpeed3D { get; init; }
	public float TrackTime { get; init; }
	public int StartBone { get; init; }
	public int[] BoneIndices { get; init; } = Array.Empty<int>();
	public UnrealAnimTrack[] Tracks { get; init; } = Array.Empty<UnrealAnimTrack>();
	public UnrealAnimTrack RootTrack { get; init; }
}

public sealed class UnrealAnimSeq
{
	public string Name { get; init; }
	public int StartFrame { get; init; }
	public int NumFrames { get; init; }
	public float Rate { get; init; }
	public UnrealAnimNotify[] Notifies { get; init; } = Array.Empty<UnrealAnimNotify>();
}

public sealed class UnrealMeshAnimationData
{
	public string[] RefBoneNames { get; init; } = Array.Empty<string>();
	public int[] RefBoneParents { get; init; } = Array.Empty<int>();
	public UnrealAnimMove[] Moves { get; init; } = Array.Empty<UnrealAnimMove>();
	public UnrealAnimSeq[] Sequences { get; init; } = Array.Empty<UnrealAnimSeq>();
}

/// <summary>
/// Parses UE2.5 (UT2004 / Killing Floor 1) SkeletalMesh and MeshAnimation exports (.ukx) with enforced export bounds.
/// </summary>
public static class UnrealSkeletalMesh
{
	public static UnrealSkeletalMeshData ReadMesh( UnrealPackage pkg, UnrealExport export ) => ReadMesh( pkg, export, false );

	internal static UnrealSkeletalMeshData ReadMesh( UnrealPackage pkg, UnrealExport export, bool skeletonOnly )
	{
		var r = pkg.CreateExportReader( export );
		_ = pkg.ReadObjectHeader( r, export );

		// UPrimitive
		var bbox = r.ReadBox();
		var bsphere = r.ReadSphere();

		// UMesh / ULodMesh
		_ = r.ReadInt32();          // MeshVersion
		_ = r.ReadLazySkipOffset(); // Verts skip
		int vertsCount = r.ReadCheckedCount( 12, 200_000 );
		if ( vertsCount > 0 ) r.Skip( vertsCount * 12 );

		int matCount = r.ReadCheckedCount( 1, 256 );
		var materials = new UnrealObjectRef[matCount];
		for ( int i = 0; i < matCount; i++ )
			materials[i] = pkg.ResolveRef( r.ReadCompactIndex() );

		var scale = r.ReadVec3();
		var origin = r.ReadVec3();
		var rotOrigin = r.ReadRotator();

		// ULodMesh legacy tables
		int c1 = r.ReadCheckedCount( 2, 200_000 );
		if ( c1 > 0 ) r.Skip( c1 * 2 );
		int c2 = r.ReadCheckedCount( 2, 200_000 );
		if ( c2 > 0 ) r.Skip( c2 * 2 );
		int c3 = r.ReadCheckedCount( 8, 200_000 );
		if ( c3 > 0 ) r.Skip( c3 * 8 );
		int c4 = r.ReadCheckedCount( 2, 200_000 );
		if ( c4 > 0 ) r.Skip( c4 * 2 );
		var materialTextureIndices = new int[r.ReadCheckedCount( 8, 1024 )];
		for ( int i = 0; i < materialTextureIndices.Length; i++ )
		{
			_ = r.ReadUInt32(); // FMeshMaterial.PolyFlags
			materialTextureIndices[i] = r.ReadInt32();
		}

		// LOD parameters (24 bytes) + unused legacy skeletal LOD block (62 bytes in ver 128)
		r.Skip( 24 + 62 );

		// RefSkeleton (min 57 bytes per bone)
		int boneCount = r.ReadCheckedCount( 57, 1024 );
		var bones = new SkelBone[boneCount];
		for ( int i = 0; i < boneCount; i++ )
		{
			int nameIdx = r.ReadCompactIndex();
			uint flags = r.ReadUInt32();
			var orient = r.ReadQuat();
			var pos = r.ReadVec3();
			_ = r.ReadFloat(); // Length
			_ = r.ReadVec3();  // Size
			int numChildren = r.ReadInt32();
			int parentIdx = r.ReadInt32();
			bones[i] = new SkelBone( pkg.GetName( nameIdx ), flags, orient, pos, numChildren, parentIdx );
		}

		var defaultAnim = pkg.ResolveRef( r.ReadCompactIndex() );
		if ( skeletonOnly ) return new() { RefSkeleton = bones, DefaultAnim = defaultAnim };
		_ = r.ReadInt32(); // SkeletalDepth

		// Two legacy TArrays (empty in UT2004/KF1)
		int legacy1 = r.ReadCheckedCount( 1, 100_000 );
		if ( legacy1 > 0 ) r.Skip( legacy1 );
		int legacy2 = r.ReadCheckedCount( 1, 100_000 );
		if ( legacy2 > 0 ) r.Skip( legacy2 );

		// Parallel UE2 arrays. Consume all three even if an exporter left an unmatched entry.
		string[] ReadNames()
		{
			var names = new string[r.ReadCheckedCount( 1, 1024 )];
			for ( int i = 0; i < names.Length; i++ )
				names[i] = pkg.GetName( r.ReadCompactIndex() );
			return names;
		}
		var aliases = ReadNames();
		var parents = ReadNames();
		int coordCount = r.ReadCheckedCount( 48, 1024 );
		var attachments = new SkelAttachment[Math.Min( coordCount, Math.Min( aliases.Length, parents.Length ) )];
		for ( int i = 0; i < coordCount; i++ )
		{
			var originLocal = r.ReadVec3();
			var x = r.ReadVec3();
			var y = r.ReadVec3();
			var z = r.ReadVec3();
			if ( i < attachments.Length )
				attachments[i] = new( aliases[i], parents[i], originLocal, x, y, z );
		}

		var lods = new SkelLod[r.ReadCheckedCount( 1, 64 )];
		for ( int i = 0; i < lods.Length; i++ )
			lods[i] = ReadLod( r );

		// The six source-data TLazyArrays are distinct from the renderable LODs.
		_ = r.ReadCompactIndex();
		for ( int i = 0; i < 6; i++ )
		{
			int end = r.FileToBufferOffset( r.ReadLazySkipOffset() );
			if ( end < r.Position ) throw new System.IO.InvalidDataException( "Invalid skeletal source array offset." );
			r.Seek( end );
		}
		if ( pkg.Version >= 120 ) _ = r.ReadInt32(); // authentication key
		var primitives = new List<SkelCollisionPrimitive>();
		if ( pkg.Version >= 122 && r.Remaining > 0 )
		{
			_ = r.ReadCompactIndex(); // KarmaParams
			ReadPrimitives( sphere: true );
			ReadPrimitives( sphere: false );
		}

		void ReadPrimitives( bool sphere )
		{
			int count = r.ReadCheckedCount( sphere ? 17 : 25, 4096 );
			for ( int i = 0; i < count; i++ )
			{
				string bone = pkg.GetName( r.ReadCompactIndex() );
				var offset = r.ReadVec3();
				float x = r.ReadFloat();
				var radii = sphere ? new UVec3( x, x, x ) : new UVec3( x, r.ReadFloat(), r.ReadFloat() );
				bool karma = pkg.Version <= 123 || r.ReadBool32();
				bool line = pkg.Version <= 124 || r.ReadBool32();
				bool extent = pkg.Version <= 124 || r.ReadBool32();
				primitives.Add( new( bone, offset, radii, sphere, karma, line, extent ) );
			}
		}

		return new UnrealSkeletalMeshData
		{
			BoundingBox = bbox,
			BoundingSphere = bsphere,
			Scale = scale,
			Origin = origin,
			RotOrigin = rotOrigin,
			Materials = materials,
			MaterialTextureIndices = materialTextureIndices,
			RefSkeleton = bones,
			DefaultAnim = defaultAnim,
			Attachments = attachments,
			Lods = lods,
			Collision = primitives.ToArray()
		};
	}

	static SkelLod ReadLod( UnrealReader r )
	{
		// SkinningData (TArray<uint32>)
		int skinCount = r.ReadCheckedCount( 4, 500_000 );
		if ( skinCount > 0 ) r.Skip( skinCount * 4 );

		// SkinPoints (TArray<FSkinPoint> = 16 bytes each)
		int skinPtsCount = r.ReadCheckedCount( 16, 200_000 );
		if ( skinPtsCount > 0 ) r.Skip( skinPtsCount * 16 );

		// SoftVertexCount (int32)
		_ = r.ReadInt32();

		// SoftSections & RigidSections (18 bytes each)
		int softSecCount = r.ReadCheckedCount( 18, 4096 );
		if ( softSecCount > 0 ) r.Skip( softSecCount * 18 );
		int rigidSecCount = r.ReadCheckedCount( 18, 4096 );
		if ( rigidSecCount > 0 ) r.Skip( rigidSecCount * 18 );

		// SoftIndexBuffer & RigidIndexBuffer
		int softIdxCount = r.ReadCheckedCount( 2, 1_500_000 );
		if ( softIdxCount > 0 ) r.Skip( softIdxCount * 2 );
		_ = r.ReadInt32();

		int rigidIdxCount = r.ReadCheckedCount( 2, 1_500_000 );
		if ( rigidIdxCount > 0 ) r.Skip( rigidIdxCount * 2 );
		_ = r.ReadInt32();

		r.Skip( 12 ); // rigid vertex stream header
		r.Skip( r.ReadCheckedCount( 32, 500_000 ) * 32 );

		var influences = ReadLazy( 8, () => new SkelInfluence( r.ReadFloat(), r.ReadUInt16(), r.ReadUInt16() ) );
		var wedges = ReadLazy( 10, () => new SkelWedge( r.ReadUInt16(), r.ReadFloat(), r.ReadFloat() ) );
		var faces = ReadLazy( 8, () => new SkelFace( r.ReadUInt16(), r.ReadUInt16(), r.ReadUInt16(), r.ReadUInt16() ) );
		var points = ReadLazy( 12, r.ReadVec3 );
		float displayFactor = r.ReadFloat();
		r.Skip( 20 ); // hysteresis, shared vertices, max influences and two digest fields
		return new( points, wedges, faces, influences, displayFactor );

		T[] ReadLazy<T>( int stride, Func<T> read )
		{
			int end = r.FileToBufferOffset( r.ReadLazySkipOffset() );
			int count = r.ReadCheckedCount( stride, 200_000 );
			if ( end != r.Position + count * stride )
				throw new System.IO.InvalidDataException( "Unexpected skeletal LOD array size." );
			var items = new T[count];
			for ( int i = 0; i < count; i++ ) items[i] = read();
			return items;
		}
	}

	static (string[] Names, int[] Parents) ReadAnimationSkeleton( UnrealPackage pkg, UnrealExport export, UnrealReader r )
	{
		_ = pkg.ReadObjectHeader( r, export );

		_ = r.ReadInt32(); // Version

		// RefBones (min 9 bytes each)
		int boneCount = r.ReadCheckedCount( 9, 1024 );
		var boneNames = new string[boneCount];
		var boneParents = new int[boneCount];
		for ( int i = 0; i < boneCount; i++ )
		{
			boneNames[i] = pkg.GetName( r.ReadCompactIndex() );
			_ = r.ReadUInt32();
			boneParents[i] = r.ReadInt32();
		}
		return (boneNames, boneParents);
	}

	internal static (string[] Names, int[] Parents) ReadAnimationSkeleton( UnrealPackage pkg, UnrealExport export )
	{
		// Even the 117-bone Patriarch fits in 2 KiB. Grow for unusually large tagged headers.
		int size = Math.Min( 2048, export.SerialSize );
		while ( true )
		{
			try { return ReadAnimationSkeleton( pkg, export, pkg.CreateExportReader( export, size ) ); }
			catch ( EndOfStreamException ) when ( size < export.SerialSize )
			{
				size = (int)Math.Min( (long)size * 2, export.SerialSize );
			}
		}
	}

	public static UnrealMeshAnimationData ReadAnimation( UnrealPackage pkg, UnrealExport export ) => ReadAnimation( pkg, export, false );

	internal static UnrealMeshAnimationData ReadAnimation( UnrealPackage pkg, UnrealExport export, bool sequencesOnly )
	{
		var r = pkg.CreateExportReader( export );
		var (boneNames, boneParents) = ReadAnimationSkeleton( pkg, export, r );

		// Moves (MotionChunk[])
		int moveCount = r.ReadCheckedCount( 24, 4096 );
		var moves = sequencesOnly ? Array.Empty<UnrealAnimMove>() : new UnrealAnimMove[moveCount];
		for ( int m = 0; m < moveCount; m++ )
		{
			var rootSpeed = r.ReadVec3();
			float trackTime = r.ReadFloat();
			int startBone = r.ReadInt32();
			_ = r.ReadUInt32();

			int boneIdxCount = r.ReadCheckedCount( 4, 1024 );
			if ( sequencesOnly )
			{
				r.Skip( boneIdxCount * 4 );
				int tracksAndRoot = r.ReadCheckedCount( 7, 1024 ) + 1;
				for ( int n = 0; n < tracksAndRoot; n++ )
				{
					r.Skip( 4 );
					r.Skip( r.ReadCheckedCount( 16, 100_000 ) * 16 );
					r.Skip( r.ReadCheckedCount( 12, 100_000 ) * 12 );
					r.Skip( r.ReadCheckedCount( 4, 100_000 ) * 4 );
				}
				continue;
			}
			var boneIndices = new int[boneIdxCount];
			for ( int i = 0; i < boneIdxCount; i++ )
				boneIndices[i] = r.ReadInt32();

			int trackCount = r.ReadCheckedCount( 7, 1024 );
			var tracks = new UnrealAnimTrack[trackCount];
			for ( int t = 0; t < trackCount; t++ )
				tracks[t] = ReadAnalogTrack( r );

			var rootTrack = ReadAnalogTrack( r );

			moves[m] = new UnrealAnimMove
			{
				RootSpeed3D = rootSpeed,
				TrackTime = trackTime,
				StartBone = startBone,
				BoneIndices = boneIndices,
				Tracks = tracks,
				RootTrack = rootTrack
			};
		}

		// AnimSeqs (TArray<FMeshAnimSeq>)
		var seqs = new List<UnrealAnimSeq>();
		if ( r.Remaining > 0 )
		{
			int seqCount = r.ReadCheckedCount( 12, 4096 );
			for ( int i = 0; i < seqCount && r.Remaining > 0; i++ )
			{
				_ = r.ReadFloat(); // Bookmark
				string seqName = pkg.GetName( r.ReadCompactIndex() );

				int groupCount = r.ReadCheckedCount( 1, 256 );
				for ( int g = 0; g < groupCount; g++ )
					_ = r.ReadCompactIndex();

				int startFrame = r.ReadInt32();
				int numFrames = r.ReadInt32();
				if ( numFrames < 0 || numFrames > 8192 )
					throw new InvalidDataException( $"Invalid animation sequence frame count {numFrames} in {pkg.PackageName}.{export.FullName}:{seqName}." );

				int notifyCount = r.ReadCheckedCount( 6, 1024 );
				var notifies = new UnrealAnimNotify[notifyCount];
				for ( int n = 0; n < notifyCount; n++ )
				{
					notifies[n] = new( r.ReadFloat(), pkg.GetName( r.ReadCompactIndex() ), pkg.ResolveRef( r.ReadCompactIndex() ) );
				}

				float rate = r.ReadFloat();

				seqs.Add( new UnrealAnimSeq
				{
					Name = seqName,
					StartFrame = startFrame,
					NumFrames = numFrames,
					Notifies = notifies,
					Rate = float.IsFinite( rate ) && rate > 0.1f && rate <= 1000f ? rate : 30f
				} );
			}
		}

		return new UnrealMeshAnimationData
		{
			RefBoneNames = boneNames,
			RefBoneParents = boneParents,
			Moves = moves,
			Sequences = seqs.ToArray()
		};
	}

	static UnrealAnimTrack ReadAnalogTrack( UnrealReader r )
	{
		_ = r.ReadUInt32();

		int qCount = r.ReadCheckedCount( 16, 100_000 );
		var quats = new UQuat[qCount];
		for ( int i = 0; i < qCount; i++ )
			quats[i] = r.ReadQuat();

		int pCount = r.ReadCheckedCount( 12, 100_000 );
		var pos = new UVec3[pCount];
		for ( int i = 0; i < pCount; i++ )
			pos[i] = r.ReadVec3();

		int tCount = r.ReadCheckedCount( 4, 100_000 );
		var times = new float[tCount];
		for ( int i = 0; i < tCount; i++ )
			times[i] = r.ReadFloat();

		return new UnrealAnimTrack
		{
			KeyQuat = quats,
			KeyPos = pos,
			KeyTime = times
		};
	}
}

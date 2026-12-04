using System;
using System.Collections.Generic;

namespace UnrealEngine2.Unreal;

public readonly record struct StaticMeshSection(
	uint Flags,
	ushort FirstIndex,
	ushort FirstVertex,
	ushort LastVertex,
	ushort MaxVertex,
	ushort NumFaces );

public readonly record struct StaticMeshVertex( UVec3 Position, UVec3 Normal );

public sealed class StaticMeshMaterialSlot
{
	public UnrealObjectRef MaterialRef { get; init; }
	public bool EnableCollision { get; init; } = true;
}

public sealed class UnrealStaticMeshData
{
	public UBox BoundingBox { get; init; }
	public USphere BoundingSphere { get; init; }
	public StaticMeshSection[] Sections { get; init; } = Array.Empty<StaticMeshSection>();
	public StaticMeshVertex[] Vertices { get; init; } = Array.Empty<StaticMeshVertex>();
	public UColor[] Colors { get; init; } = Array.Empty<UColor>();
	public UVec2[][] UvChannels { get; init; } = Array.Empty<UVec2[]>();
	public UnrealObjectRef CollisionModel { get; init; }
	public bool UseSimpleLineCollision { get; init; }
	public bool UseSimpleBoxCollision { get; init; }
	public ushort[] Indices { get; init; } = Array.Empty<ushort>();
	public List<StaticMeshMaterialSlot> Materials { get; init; } = new();
}

/// <summary>
/// Parses UE2.5 (UT2004 / Killing Floor 1) StaticMesh exports (.usx / embedded in .rom) with enforced export bounds.
/// </summary>
public static class UnrealStaticMesh
{
	public static UnrealStaticMeshData Read( UnrealPackage pkg, UnrealExport export )
	{
		var r = pkg.CreateExportReader( export );
		var props = pkg.ReadObjectHeader( r, export );

		var materials = ParseMaterialsProperty( props, pkg, r );

		// UPrimitive header
		var bbox = r.ReadBox();
		var bsphere = r.ReadSphere();

		// TArray<FStaticMeshSection> (14 bytes each)
		int sectionCount = r.ReadCheckedCount( 14, 4096 );
		var sections = new StaticMeshSection[sectionCount];
		for ( int i = 0; i < sectionCount; i++ )
		{
			uint f4 = r.ReadUInt32();
			ushort firstIndex = r.ReadUInt16();
			ushort firstVertex = r.ReadUInt16();
			ushort lastVertex = r.ReadUInt16();
			ushort f10 = r.ReadUInt16();
			ushort numFaces = r.ReadUInt16();
			sections[i] = new StaticMeshSection( f4, firstIndex, firstVertex, lastVertex, f10, numFaces );
		}

		// Secondary bounding box stored in UT2004 / UE2.5 StaticMesh
		_ = r.ReadBox();

		// FStaticMeshVertexStream (24 bytes each)
		int vertCount = r.ReadCheckedCount( 24, 500_000 );
		var verts = new StaticMeshVertex[vertCount];
		for ( int i = 0; i < vertCount; i++ )
		{
			var pos = r.ReadVec3();
			var nrm = r.ReadVec3();
			verts[i] = new StaticMeshVertex( pos, nrm );
		}
		_ = r.ReadInt32(); // Revision

		// FRawColorStream ColorStream (4 bytes each, serialized via FColor operator<< in RGBA order)
		int colorCount = r.ReadCheckedCount( 4, 500_000 );
		var colors = new UColor[colorCount];
		for ( int i = 0; i < colorCount; i++ )
			colors[i] = r.ReadRgbaColor();
		_ = r.ReadInt32(); // Revision

		// FRawColorStream AlphaStream (4 bytes each)
		int alphaCount = r.ReadCheckedCount( 4, 500_000 );
		if ( alphaCount > 0 )
			r.Skip( alphaCount * 4 );
		_ = r.ReadInt32(); // Revision

		// TArray<FStaticMeshUVStream>
		int uvStreamCount = r.ReadCheckedCount( 9, 16 );
		var uvChannels = new UVec2[uvStreamCount][];
		for ( int c = 0; c < uvStreamCount; c++ )
		{
			int uvCount = r.ReadCheckedCount( 8, 500_000 );
			var uvs = new UVec2[uvCount];
			for ( int i = 0; i < uvCount; i++ )
				uvs[i] = r.ReadVec2();
			_ = r.ReadInt32(); // CoordinateIndex
			_ = r.ReadInt32(); // Revision
			uvChannels[c] = uvs;
		}

		// FRawIndexBuffer IndexBuffer (2 bytes each)
		int indexCount = r.ReadCheckedCount( 2, 1_500_000 );
		var indices = new ushort[indexCount];
		for ( int i = 0; i < indexCount; i++ )
			indices[i] = r.ReadUInt16();
		_ = r.ReadInt32(); // Revision

		// The wireframe index stream precedes the native UModel collision reference.
		int wireCount = r.ReadCheckedCount( 2, 3_000_000 );
		r.Skip( wireCount * 2 + 4 );
		var collision = pkg.ResolveRef( r.ReadCompactIndex() );

		return new UnrealStaticMeshData
		{
			BoundingBox = bbox,
			BoundingSphere = bsphere,
			Sections = sections,
			Vertices = verts,
			Colors = colors,
			UvChannels = uvChannels,
			Indices = indices,
			CollisionModel = collision,
			UseSimpleLineCollision = props.GetBool( "UseSimpleLineCollision" ),
			UseSimpleBoxCollision = props.GetBool( "UseSimpleBoxCollision", true ),
			Materials = materials
		};
	}

	static List<StaticMeshMaterialSlot> ParseMaterialsProperty( List<UnrealProperty> props, UnrealPackage pkg, UnrealReader source )
	{
		var result = new List<StaticMeshMaterialSlot>();
		var matProp = props.Find( "Materials" );
		if ( matProp == null || matProp.RawSize <= 0 )
			return result;

		var r = new UnrealReader( source.Buffer, matProp.RawOffset, matProp.RawSize );
		int count = r.ReadCompactIndex();
		if ( count <= 0 || count > 256 )
			return result;

		for ( int i = 0; i < count && r.Remaining > 0; i++ )
		{
			var elemProps = UnrealProperties.ReadProperties( r, pkg, r.End );
			var matRefProp = elemProps.Find( "Material" );
			UnrealObjectRef matRef = matRefProp != null && matRefProp.IntValue != 0
				? pkg.ResolveRef( matRefProp.IntValue )
				: default;
			bool enableCol = elemProps.GetBool( "EnableCollision", true );
			result.Add( new StaticMeshMaterialSlot
			{
				MaterialRef = matRef,
				EnableCollision = enableCol
			} );
		}

		return result;
	}
}

// Unreal Engine 2 / Killing Floor 1 multi-layer terrain alpha splat (native Slang standalone pass module).
#include "sbox/pass.slangh"

Mode( Forward );
Mode( Depth, S_MODE_DEPTH );

#include "sbox/common_features.slangh"

#define CUSTOM_MATERIAL_INPUTS
#include "sbox/shared.slangh"

struct VertexInput
{
	#include "sbox/common_vertex_input.slangh"
	float4 vColor : COLOR0 < Semantic( Color ); >;
};

struct PixelInput
{
	#include "sbox/common_pixel_input.slangh"
	float3 vTerrainPositionOs : TEXCOORD8;
};

#if ( PROGRAM == VFX_PROGRAM_VS )
	#include "sbox/vertex.slangh"

	[shader( "vertex" )] PixelInput MainVs( VertexInput v )
	{
		PixelInput i = ProcessVertex( v );
		i.vTerrainPositionOs = v.vPositionOs;
		i.vVertexColor = v.vColor;
		return FinalizeVertex( i );
	}
#endif // VS

#if ( PROGRAM == VFX_PROGRAM_PS )
	#include "sbox/pixel.slangh"
	#include "ue2_fog.slangh"

	SamplerState g_sTerrainWrap < Filter( ANISO ); AddressU( WRAP ); AddressV( WRAP ); >;
	SamplerState g_sSplatClamp < Filter( BILINEAR ); AddressU( CLAMP ); AddressV( CLAMP ); >;

	CreateInputTexture2D( TerrainLayer0, Srgb, 8, "None", "_color", ",0/,0/0", Default4( 1.0, 1.0, 1.0, 1.0 ) );
	CreateInputTexture2D( TerrainLayer1, Srgb, 8, "None", "_color", ",0/,0/0", Default4( 1.0, 1.0, 1.0, 1.0 ) );
	CreateInputTexture2D( TerrainLayer2, Srgb, 8, "None", "_color", ",0/,0/0", Default4( 1.0, 1.0, 1.0, 1.0 ) );
	CreateInputTexture2D( TerrainLayer3, Srgb, 8, "None", "_color", ",0/,0/0", Default4( 1.0, 1.0, 1.0, 1.0 ) );
	CreateInputTexture2D( TerrainLayer4, Srgb, 8, "None", "_color", ",0/,0/0", Default4( 1.0, 1.0, 1.0, 1.0 ) );
	CreateInputTexture2D( TerrainLayer5, Srgb, 8, "None", "_color", ",0/,0/0", Default4( 1.0, 1.0, 1.0, 1.0 ) );
	CreateInputTexture2D( TerrainLayer6, Srgb, 8, "None", "_color", ",0/,0/0", Default4( 1.0, 1.0, 1.0, 1.0 ) );
	CreateInputTexture2D( TerrainLayer7, Srgb, 8, "None", "_color", ",0/,0/0", Default4( 1.0, 1.0, 1.0, 1.0 ) );
	CreateInputTexture2D( TerrainSplat0, Linear, 8, "None", "_mask", ",0/,0/0", Default4( 1.0, 0.0, 0.0, 0.0 ) );
	CreateInputTexture2D( TerrainSplat1, Linear, 8, "None", "_mask", ",0/,0/0", Default4( 0.0, 0.0, 0.0, 0.0 ) );

	Texture2D g_tLayer0 < Channel( RGBA, Box( TerrainLayer0 ), Srgb ); OutputFormat( BC7 ); SrgbRead( true ); >;
	Texture2D g_tLayer1 < Channel( RGBA, Box( TerrainLayer1 ), Srgb ); OutputFormat( BC7 ); SrgbRead( true ); >;
	Texture2D g_tLayer2 < Channel( RGBA, Box( TerrainLayer2 ), Srgb ); OutputFormat( BC7 ); SrgbRead( true ); >;
	Texture2D g_tLayer3 < Channel( RGBA, Box( TerrainLayer3 ), Srgb ); OutputFormat( BC7 ); SrgbRead( true ); >;
	Texture2D g_tLayer4 < Channel( RGBA, Box( TerrainLayer4 ), Srgb ); OutputFormat( BC7 ); SrgbRead( true ); >;
	Texture2D g_tLayer5 < Channel( RGBA, Box( TerrainLayer5 ), Srgb ); OutputFormat( BC7 ); SrgbRead( true ); >;
	Texture2D g_tLayer6 < Channel( RGBA, Box( TerrainLayer6 ), Srgb ); OutputFormat( BC7 ); SrgbRead( true ); >;
	Texture2D g_tLayer7 < Channel( RGBA, Box( TerrainLayer7 ), Srgb ); OutputFormat( BC7 ); SrgbRead( true ); >;
	Texture2D g_tSplat0 < Channel( RGBA, Box( TerrainSplat0 ), Linear ); OutputFormat( RGBA8888 ); SrgbRead( false ); >;
	Texture2D g_tSplat1 < Channel( RGBA, Box( TerrainSplat1 ), Linear ); OutputFormat( RGBA8888 ); SrgbRead( false ); >;

	// (gridWidth, gridHeight, layerCount, 0)
	float4 g_vTerrainInfo < Default4( 128.0, 128.0, 1.0, 0.0 ); >;
	float g_flHasBakedVertexLighting < Default( 0.0 ); >;

	// Mesh-local s&box position to UE layer UV, including world-space projection and pan.
	float4 g_vLayerUvU0 < Default4( 1.0, 0.0, 0.0, 0.0 ); >;
	float4 g_vLayerUvV0 < Default4( 0.0, 1.0, 0.0, 0.0 ); >;
	float4 g_vLayerUvU1 < Default4( 1.0, 0.0, 0.0, 0.0 ); >;
	float4 g_vLayerUvV1 < Default4( 0.0, 1.0, 0.0, 0.0 ); >;
	float4 g_vLayerUvU2 < Default4( 1.0, 0.0, 0.0, 0.0 ); >;
	float4 g_vLayerUvV2 < Default4( 0.0, 1.0, 0.0, 0.0 ); >;
	float4 g_vLayerUvU3 < Default4( 1.0, 0.0, 0.0, 0.0 ); >;
	float4 g_vLayerUvV3 < Default4( 0.0, 1.0, 0.0, 0.0 ); >;
	float4 g_vLayerUvU4 < Default4( 1.0, 0.0, 0.0, 0.0 ); >;
	float4 g_vLayerUvV4 < Default4( 0.0, 1.0, 0.0, 0.0 ); >;
	float4 g_vLayerUvU5 < Default4( 1.0, 0.0, 0.0, 0.0 ); >;
	float4 g_vLayerUvV5 < Default4( 0.0, 1.0, 0.0, 0.0 ); >;
	float4 g_vLayerUvU6 < Default4( 1.0, 0.0, 0.0, 0.0 ); >;
	float4 g_vLayerUvV6 < Default4( 0.0, 1.0, 0.0, 0.0 ); >;
	float4 g_vLayerUvU7 < Default4( 1.0, 0.0, 0.0, 0.0 ); >;
	float4 g_vLayerUvV7 < Default4( 0.0, 1.0, 0.0, 0.0 ); >;

	float2 ComputeLayerUv( float4 position, float4 u, float4 v )
	{
		return float2( dot( position, u ), dot( position, v ) );
	}

	[shader( "pixel" )] float4 MainPs( PixelInput i ) : SV_Target0
	{
		#if S_MODE_DEPTH
			return float4( 0, 0, 0, 1 );
		#endif

		Material m = Material::Init();

		float4 layerPosition = float4( i.vTerrainPositionOs, 1.0 );
		float2 gridPos = i.vTextureCoords.xy;
		float2 splatUv = ( gridPos + 0.5 ) / max( g_vTerrainInfo.xy, float2( 1.0, 1.0 ) );
		float4 splat0 = g_tSplat0.Sample( g_sSplatClamp, splatUv );
		float4 splat1 = g_tSplat1.Sample( g_sSplatClamp, splatUv );
		float layerCount = g_vTerrainInfo.z;

		float3 color = g_tLayer0.Sample( g_sTerrainWrap, ComputeLayerUv( layerPosition, g_vLayerUvU0, g_vLayerUvV0 ) ).rgb;

		if ( layerCount > 1.5 )
		{
			float3 l1 = g_tLayer1.Sample( g_sTerrainWrap, ComputeLayerUv( layerPosition, g_vLayerUvU1, g_vLayerUvV1 ) ).rgb;
			color = lerp( color, l1, splat0.g );
		}
		if ( layerCount > 2.5 )
		{
			float3 l2 = g_tLayer2.Sample( g_sTerrainWrap, ComputeLayerUv( layerPosition, g_vLayerUvU2, g_vLayerUvV2 ) ).rgb;
			color = lerp( color, l2, splat0.b );
		}
		if ( layerCount > 3.5 )
		{
			float3 l3 = g_tLayer3.Sample( g_sTerrainWrap, ComputeLayerUv( layerPosition, g_vLayerUvU3, g_vLayerUvV3 ) ).rgb;
			color = lerp( color, l3, splat0.a );
		}
		if ( layerCount > 4.5 )
		{
			float3 l4 = g_tLayer4.Sample( g_sTerrainWrap, ComputeLayerUv( layerPosition, g_vLayerUvU4, g_vLayerUvV4 ) ).rgb;
			color = lerp( color, l4, splat1.r );
		}
		if ( layerCount > 5.5 )
		{
			float3 l5 = g_tLayer5.Sample( g_sTerrainWrap, ComputeLayerUv( layerPosition, g_vLayerUvU5, g_vLayerUvV5 ) ).rgb;
			color = lerp( color, l5, splat1.g );
		}
		if ( layerCount > 6.5 )
		{
			float3 l6 = g_tLayer6.Sample( g_sTerrainWrap, ComputeLayerUv( layerPosition, g_vLayerUvU6, g_vLayerUvV6 ) ).rgb;
			color = lerp( color, l6, splat1.b );
		}
		if ( layerCount > 7.5 )
		{
			float3 l7 = g_tLayer7.Sample( g_sTerrainWrap, ComputeLayerUv( layerPosition, g_vLayerUvU7, g_vLayerUvV7 ) ).rgb;
			color = lerp( color, l7, splat1.a );
		}

		m.Albedo = color;
		m.Opacity = 1.0;
		m.Normal = normalize( i.vNormalWs );
		m.TextureCoords = splatUv;
		m.Roughness = 0.85;
		m.Metalness = 0.0;
		m.TintMask = 1.0;
		m.Transmission = 0.0;
		if ( g_flHasBakedVertexLighting > 0.5 )
		{
			float3 albedoGamma = SrgbLinearToGamma( saturate( color ) );
			m.Emission = SrgbGammaToLinear( saturate( albedoGamma * ( i.vVertexColor.rgb * 2.0 ) ) );
			m.AmbientOcclusion = 0.0;
		}
		else
		{
			m.AmbientOcclusion = 1.0;
			m.Emission = 0.0;
		}

		return ShadeUeStandard( i, m, true );
	}
#endif // PS

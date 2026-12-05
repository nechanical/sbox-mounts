// Unreal Engine 2 / Killing Floor 1 map particle emitter (native Slang standalone pass module).
#include "sbox/pass.slangh"

Mode( Forward );

#include "sbox/common_features.slangh"
Feature( F_BLEND_MODE, 0..4 ( 0="AlphaBlend", 1="Translucent", 2="Brighten", 3="Modulate", 4="Darken" ), "Blending" );

#define S_TRANSLUCENT 1
#define CUSTOM_MATERIAL_INPUTS
#include "sbox/shared.slangh"

struct VS_INPUT
{
	float3 vPosWs : POSITION < Semantic( None ); >;
	float4 vUv : TEXCOORD0 < Semantic( None ); >;
	float4 vColor : COLOR0 < Semantic( None ); >;
	float3 vExtra : NORMAL < Semantic( None ); >;
};

struct PS_INPUT
{
	float4 vPositionPs : SV_Position;
	float3 vPositionWs : TEXCOORD0;
	float4 vUv : TEXCOORD1;
	float4 vColor : TEXCOORD2;
	float2 vExtra : TEXCOORD3; // x = crossfade blend, y = depth feather distance
};

#if ( PROGRAM == VFX_PROGRAM_VS )
	[shader( "vertex" )] PS_INPUT MainVs( VS_INPUT v )
	{
		PS_INPUT o;
		o.vPositionPs = Position3WsToPs( v.vPosWs );
		o.vPositionWs = v.vPosWs;
		o.vUv = v.vUv;
		o.vColor = v.vColor;
		o.vExtra = v.vExtra.xy;
		return o;
	}
#endif // VS

#if ( PROGRAM == VFX_PROGRAM_PS )
	StaticCombo( S_BLEND_MODE, F_BLEND_MODE, Sys( ALL ) );

	#define BLEND_MODE_ALREADY_SET
	#define DEPTH_STATE_ALREADY_SET
	RenderState( CullMode, NONE );
	RenderState( DepthEnable, true );
	RenderState( DepthFunc, GREATER_EQUAL );
	RenderState( DepthWriteEnable, false );
	RenderState( BlendEnable, true );
	RenderState( BlendOp, ADD );
	RenderState( SrcBlendAlpha, ZERO );
	RenderState( DstBlendAlpha, ONE );

	#if S_BLEND_MODE == 0
		// PTDS_AlphaBlend
		RenderState( SrcBlend, SRC_ALPHA );
		RenderState( DstBlend, INV_SRC_ALPHA );
	#elif S_BLEND_MODE == 1
		// PTDS_Translucent (UE2 glowing fire / candles: pure additive in linear HDR, black RGB = transparent)
		RenderState( SrcBlend, ONE );
		RenderState( DstBlend, ONE );
	#elif S_BLEND_MODE == 2
		// PTDS_Brighten (pure additive)
		RenderState( SrcBlend, ONE );
		RenderState( DstBlend, ONE );
	#elif S_BLEND_MODE == 3
		// PTDS_Modulated (2x modulate)
		RenderState( SrcBlend, DEST_COLOR );
		RenderState( DstBlend, SRC_COLOR );
	#else
		// PTDS_Darken
		RenderState( SrcBlend, ZERO );
		RenderState( DstBlend, INV_SRC_COLOR );
	#endif

	#include "sbox/pixel.slangh"
	#include "ue2_fog.slangh"

	SamplerState g_sClamp < Filter( BILINEAR ); AddressU( CLAMP ); AddressV( CLAMP ); >;
	SamplerState g_sWrap < Filter( BILINEAR ); AddressU( WRAP ); AddressV( WRAP ); >;
	#if S_BLEND_MODE >= 3
		Texture2D g_tColor < Attribute( "BaseTexture" ); SrgbRead( false ); >;
	#else
		Texture2D g_tColor < Attribute( "BaseTexture" ); SrgbRead( true ); >;
	#endif
	bool g_bTiledBeam < Attribute( "TiledBeam" ); Default( 0 ); >;

	[shader( "pixel" )] float4 MainPs( PS_INPUT i ) : SV_Target0
	{
		float4 tex = g_bTiledBeam ? g_tColor.Sample( g_sWrap, i.vUv.xy ) : g_tColor.Sample( g_sClamp, i.vUv.xy );
		if ( i.vExtra.x > 0.001 )
		{
			float4 tex2 = g_tColor.Sample( g_sClamp, i.vUv.zw );
			tex = lerp( tex, tex2, i.vExtra.x );
		}

		float feather = 1.0;
		if ( i.vExtra.y > 0.01 )
		{
			float3 sceneWs = Depth::GetWorldPosition( i.vPositionPs.xy );
			feather = saturate( distance( sceneWs, i.vPositionWs ) / i.vExtra.y );
		}

		#if S_BLEND_MODE >= 3
			float3 tintRgb = i.vColor.rgb;
		#else
			float3 tintRgb = SrgbGammaToLinear( i.vColor.rgb );
		#endif
		float tintA = i.vColor.a * feather;
		float fogT = g_bFogEnabled ? Fog::Transmittance( i.vPositionWs, i.vPositionPs.xy ) : 1.0;

		#if S_BLEND_MODE == 0
			float3 rgb = tex.rgb * tintRgb;
			float alpha = tex.a * tintA;
			if ( g_bFogEnabled )
				rgb = ApplyUeFog( i.vPositionWs, i.vPositionPs.xy, rgb );
			return float4( rgb, alpha );
		#elif S_BLEND_MODE == 1
			// UE2 PTDS_Translucent multiplies ColorScale * Opacity * Fade * Fog in gamma space;
			// applying tintA * fogT before SrgbGammaToLinear prevents low-opacity/fading particles
			// (e.g. WaterSplash mist) from glowing 10-40x too bright in linear HDR.
			float3 rgb = tex.rgb * SrgbGammaToLinear( i.vColor.rgb * ( tintA * fogT ) ) * 1.5;
			return float4( rgb, 1.0 );
		#elif S_BLEND_MODE == 2
			float3 rgb = tex.rgb * SrgbGammaToLinear( i.vColor.rgb * ( tintA * fogT ) );
			return float4( rgb, 1.0 );
		#elif S_BLEND_MODE == 3
			float3 rgb = lerp( 0.5.xxx, tex.rgb * tintRgb, fogT * tintA );
			return float4( rgb, 1.0 );
		#else
			float3 rgb = tex.rgb * tintRgb * ( tintA * fogT );
			return float4( rgb, 1.0 );
		#endif
	}
#endif // PS

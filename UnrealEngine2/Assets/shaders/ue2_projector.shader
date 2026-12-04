HEADER
{
	Description = "Unreal Engine 2 projected decals";
}

FEATURES
{
	#include "common/features.hlsl"
	Feature( F_PROJECTOR_BLEND, 0..3 ( 0="Alpha", 1="Modulate", 2="Add", 3="Modulated Add" ), "Blending" );
}

MODES
{
	Forward();
}

COMMON
{
	#define S_TRANSLUCENT 1
	#define CUSTOM_MATERIAL_INPUTS
	#include "common/shared.hlsl"
}

struct VS_INPUT
{
	float3 vPositionWs : POSITION < Semantic( None ); >;
	float4 vProjectorPosition : TEXCOORD0 < Semantic( None ); >;
};

struct PS_INPUT
{
	float4 vPositionPs : SV_Position;
	float3 vPositionWs : TEXCOORD0;
	float4 vProjectorPosition : TEXCOORD1;
};

VS
{
	PS_INPUT MainVs( VS_INPUT i )
	{
		PS_INPUT o;
		o.vPositionWs = i.vPositionWs;
		o.vPositionPs = Position3WsToPs( i.vPositionWs );
		o.vProjectorPosition = i.vProjectorPosition;
		return o;
	}
}

PS
{
	StaticCombo( S_PROJECTOR_BLEND, F_PROJECTOR_BLEND, Sys( ALL ) );
	#define BLEND_MODE_ALREADY_SET
	#define DEPTH_STATE_ALREADY_SET
	RenderState( CullMode, NONE );
	RenderState( DepthEnable, true );
	RenderState( DepthWriteEnable, false );
	RenderState( DepthFunc, GREATER_EQUAL );
	RenderState( BlendEnable, true );
	RenderState( BlendOp, ADD );
	RenderState( SrcBlendAlpha, ZERO );
	RenderState( DstBlendAlpha, ONE );
	#if S_PROJECTOR_BLEND == 1
		RenderState( SrcBlend, DEST_COLOR );
		RenderState( DstBlend, SRC_COLOR );
	#elif S_PROJECTOR_BLEND == 2
		RenderState( SrcBlend, ONE );
		RenderState( DstBlend, ONE );
	#elif S_PROJECTOR_BLEND == 3
		RenderState( SrcBlend, DEST_COLOR );
		RenderState( DstBlend, ONE );
	#else
		RenderState( SrcBlend, SRC_ALPHA );
		RenderState( DstBlend, INV_SRC_ALPHA );
	#endif

	#include "common/pixel.hlsl"

	SamplerState g_sClamp < Filter( ANISO ); AddressU( CLAMP ); AddressV( CLAMP ); >;
	Texture2D g_tDecal < Attribute( "ProjectorTexture" ); SrgbRead( false ); >;
	float4 g_vProjectorVolume < Attribute( "ProjectorVolume" ); >;
	bool g_bProjectorGradient < Attribute( "ProjectorGradient" ); Default( 0 ); >;

	float4 MainPs( PS_INPUT i ) : SV_Target0
	{
		// The clipper uses the same cross-section. Divide at the pixel for perspective-correct UVs.
		float depth = i.vProjectorPosition.x;
		float2 halfSize = g_vProjectorVolume.xy * (1.0 + depth * g_vProjectorVolume.z);
		float2 uv = 0.5 - i.vProjectorPosition.yz / (2.0 * halfSize);
		float4 decal = g_tDecal.Sample( g_sClamp, uv );
		#if S_PROJECTOR_BLEND == 0
			float coverage = i.vProjectorPosition.w * decal.a;
		#else
			float coverage = i.vProjectorPosition.w;
		#endif
		if ( g_bProjectorGradient ) coverage *= saturate( 1.0 - depth * g_vProjectorVolume.w );
		float fog = g_bFogEnabled ? Fog::Transmittance( i.vPositionWs, i.vPositionPs.xy ) : 1.0;

		#if S_PROJECTOR_BLEND == 1
			// UE2's 2x modulate treats mid-grey as neutral in the source texture's gamma space.
			float3 multiplier = SrgbGammaToLinear( decal.rgb * 2.0 );
			return float4( 0.5 * lerp( 1.0.xxx, multiplier, coverage * fog ), 0.0 );
		#else
			float3 rgb = SrgbGammaToLinear( decal.rgb );
			#if S_PROJECTOR_BLEND == 0
				if ( g_bFogEnabled ) rgb = Fog::Apply( i.vPositionWs, i.vPositionPs.xy, rgb );
				return float4( rgb, coverage );
			#else
				return float4( rgb * coverage * fog, 0.0 );
			#endif
		#endif
	}
}

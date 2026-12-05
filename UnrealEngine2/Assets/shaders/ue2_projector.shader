// Unreal Engine 2 projected decals (native Slang standalone pass module).
#include "sbox/pass.slangh"

Mode( Forward );

#include "sbox/common_features.slangh"
Feature( F_PROJECTOR_BLEND, 0..3 ( 0="Alpha", 1="Modulate", 2="Add", 3="Modulated Add" ), "Blending" );
Feature( F_PROJECTOR_SOURCE, 0..2 ( 0="Texture", 1="UvTransform", 2="MaterialGraph" ), "Source" );

#define S_TRANSLUCENT 1
#define CUSTOM_MATERIAL_INPUTS
#include "sbox/shared.slangh"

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

#if ( PROGRAM == VFX_PROGRAM_VS )
	[shader( "vertex" )] PS_INPUT MainVs( VS_INPUT i )
	{
		PS_INPUT o;
		o.vPositionWs = i.vPositionWs;
		o.vPositionPs = Position3WsToPs( i.vPositionWs );
		o.vProjectorPosition = i.vProjectorPosition;
		return o;
	}
#endif // VS

#if ( PROGRAM == VFX_PROGRAM_PS )
	StaticCombo( S_PROJECTOR_BLEND, F_PROJECTOR_BLEND, Sys( ALL ) );
	StaticCombo( S_PROJECTOR_SOURCE, F_PROJECTOR_SOURCE, Sys( ALL ) );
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

	#include "sbox/pixel.slangh"
	#include "ue2_fog.slangh"

	float4 g_vProjectorVolume < Attribute( "ProjectorVolume" ); >;
	bool g_bProjectorGradient < Attribute( "ProjectorGradient" ); Default( 0 ); >;

	#if S_PROJECTOR_SOURCE == 0
		SamplerState g_sClamp < Filter( ANISO ); AddressU( CLAMP ); AddressV( CLAMP ); >;
		Texture2D g_tDecal < Attribute( "ProjectorTexture" ); SrgbRead( false ); >;
	#else
		// Keep combiners, tints, and graph textures in authored sRGB space to match g_tDecal (SrgbRead(false));
		// the projector blend output below performs the single SrgbGammaToLinear conversion.
		#define S_MODULATE_BLEND 1
		SamplerState g_sUeWrapWrap < Filter( ANISO ); AddressU( WRAP ); AddressV( WRAP ); >;
		SamplerState g_sUeClampWrap < Filter( ANISO ); AddressU( CLAMP ); AddressV( WRAP ); >;
		SamplerState g_sUeWrapClamp < Filter( ANISO ); AddressU( WRAP ); AddressV( CLAMP ); >;
		SamplerState g_sUeClampClamp < Filter( ANISO ); AddressU( CLAMP ); AddressV( CLAMP ); >;

		#if S_PROJECTOR_SOURCE == 1
			#define S_UV_TRANSFORM 1
			Texture2D g_tDecal < Attribute( "ProjectorTexture" ); SrgbRead( false ); >;
			Texture2D g_tDecal2 < Attribute( "ProjectorTexture2" ); SrgbRead( false ); >;
			Texture2D g_tDecalMask < Attribute( "ProjectorMask" ); SrgbRead( false ); >;
			Texture2D g_tDecalOpacity < Attribute( "ProjectorOpacity" ); SrgbRead( false ); >;
			Texture2D g_tDecalUvTransforms < Attribute( "ProjectorUvTransforms" ); SrgbRead( false ); >;
			float4 g_vProjectorTint < Attribute( "ProjectorTint" ); Default4( 1.0, 1.0, 1.0, 1.0 ); >;
			float4 g_vProjectorCombineOps < Attribute( "ProjectorCombineOps" ); Default4( -1.0, 0.0, 0.0, 1.0 ); >;
			float g_flProjectorClampMode < Attribute( "ProjectorClampMode" ); Default( 0.0 ); >;
			float g_flProjectorHasOpacity < Attribute( "ProjectorHasOpacity" ); Default( 0.0 ); >;
			bool g_bProjectorHasUvTransform < Attribute( "ProjectorHasUvTransform" ); Default( 0 ); >;

			float4 UeUvRow( uint row )
			{
				return g_tDecalUvTransforms.Load( int3( row, 0, 0 ) );
			}

			#include "ue2_uv_common.slangh"

			float4 SampleProjectorTexture( Texture2D tex, float2 uv, uint slot )
			{
				if ( g_bProjectorHasUvTransform )
				{
					uint2 range = (uint2)UeUvRow( slot ).xy;
					[loop] for ( uint row = range.x; row < range.y; row += 4 )
						uv = TransformUeUv( uv, row );
				}
				return SampleClamped( tex, uv, ( (uint)g_flProjectorClampMode >> ( 2 * slot ) ) & 3 );
			}
		#else
			#define S_MATERIAL_GRAPH 1
			Texture2D g_tDecalGraphData < Attribute( "ProjectorGraphData" ); SrgbRead( false ); >;
			float g_flProjectorGraphRoot < Attribute( "ProjectorGraphRoot" ); Default( 0.0 ); >;

			float4 UeUvRow( uint row )
			{
				return g_tDecalGraphData.Load( int3( row % 256, row / 256, 0 ) );
			}

			#include "ue2_uv_common.slangh"
			#include "ue2_material_graph.slangh"
		#endif
	#endif

	[shader( "pixel" )] float4 MainPs( PS_INPUT i ) : SV_Target0
	{
		// The clipper uses the same cross-section. Divide at the pixel for perspective-correct UVs.
		float depth = i.vProjectorPosition.x;
		float2 halfSize = g_vProjectorVolume.xy * (1.0 + depth * g_vProjectorVolume.z);
		float2 uv = 0.5 - i.vProjectorPosition.yz / (2.0 * halfSize);
		#if S_PROJECTOR_SOURCE == 1
			float4 decal = SampleProjectorTexture( g_tDecal, uv, 0 );
			if ( g_vProjectorCombineOps.x >= 0.0 )
			{
				float4 secondary = SampleProjectorTexture( g_tDecal2, uv, 1 );
				float4 mask = SampleProjectorTexture( g_tDecalMask, uv, 2 );
				decal = CombineUeInputs( decal, secondary, mask, g_vProjectorCombineOps );
			}
			if ( g_flProjectorHasOpacity > 0.5 )
				decal.a = SampleProjectorTexture( g_tDecalOpacity, uv, 3 ).a;
			decal = ApplyUeTint( decal, g_vProjectorTint );
		#elif S_PROJECTOR_SOURCE == 2
			UeTimelineCursor cursor = BeginTimeline( (int)g_flProjectorGraphRoot );
			float4 decal = 0;
			int frame;
			float weight;
			[loop] while ( NextTimelineLeaf( cursor, frame, weight ) )
			{
				if ( frame == 0 ) continue;
				float4 tint = UeUvRow( frame );
				int4 inputs = (int4)UeUvRow( frame + 1 );
				float4 specular = UeUvRow( frame + 2 );
				float4 c = specular.w > 0.5 ? EvaluateUeInput( inputs.x, uv, 0, true ) : float4( 0, 0, 0, 1 );
				if ( inputs.z != 0 )
				{
					float4 em = EvaluateUeInput( inputs.z, uv, 0, true );
					c.rgb = saturate( c.rgb + em.rgb * ( inputs.w != 0 ? EvaluateUeInput( inputs.w, uv, 0, true ).a : 1.0 ) );
					if ( inputs.y == inputs.z ) c.a = em.a;
				}
				if ( inputs.y != 0 && inputs.y != inputs.z )
					c.a = EvaluateUeInput( inputs.y, uv, 0, true ).a;
				decal += ApplyUeTint( c, tint ) * weight;
			}
		#else
			float4 decal = g_tDecal.Sample( g_sClamp, uv );
		#endif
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
				if ( g_bFogEnabled ) rgb = ApplyUeFog( i.vPositionWs, i.vPositionPs.xy, rgb );
				return float4( rgb, coverage );
			#else
				return float4( rgb * coverage * fog, 0.0 );
			#endif
		#endif
	}
#endif // PS

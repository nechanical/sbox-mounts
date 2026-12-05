// Unreal Engine 2 / Killing Floor 1 material (native Slang standalone pass module).
#include "sbox/pass.slangh"

Mode( Forward );
Mode( Depth, S_MODE_DEPTH );

#include "sbox/common_features.slangh"
Feature( F_ALPHA_TEST, 0..1, "Translucent" );
Feature( F_TRANSLUCENT, 0..1, "Translucent" );
Feature( F_MODULATE_BLEND, 0..3 ( 0="Off", 1="Modulate 2x", 2="Darken", 3="Alpha Modulate" ), "Blending" );
Feature( F_NO_ZTEST, 0..1, "Rendering" );
Feature( F_UV_TRANSFORM, 0..1, "Texture Coordinates" );
Feature( F_MATERIAL_GRAPH, 0..1, "Material Graph" );
Feature( F_UE_SKEL_SCALE, 0..1, "Skeletal Mesh" );
Feature( F_BAKED_LIGHTING, 0..2 ( 0="Dynamic", 1="Lightmap", 2="Vertex Lighting" ), "Lighting" );
FeatureRule( Allow1( F_UV_TRANSFORM, F_MATERIAL_GRAPH ), "Material graphs carry per-input UV transforms" );
FeatureRule( Requires1( F_ADDITIVE_BLEND, F_TRANSLUCENT ), "Requires translucency" );
FeatureRule( Requires1( F_MODULATE_BLEND, F_TRANSLUCENT ), "Requires translucency" );
FeatureRule( Allow1( F_MODULATE_BLEND, F_ADDITIVE_BLEND ), "Select one blend mode" );
FeatureRule( Allow1( F_BAKED_LIGHTING, F_UE_SKEL_SCALE ), "Skeletal meshes are dynamically lit" );
FeatureRule( Allow1( F_BAKED_LIGHTING, F_MODULATE_BLEND ), "Modulate blend is unlit" );
FeatureRule( Allow1( F_BAKED_LIGHTING, F_ADDITIVE_BLEND ), "Additive blend is unlit" );
FeatureRule( Allow1( F_BAKED_LIGHTING, F_NO_ZTEST ), "ZTest-off overlays are unbaked" );

#define CUSTOM_MATERIAL_INPUTS
#include "sbox/shared.slangh"

struct VertexInput
{
	#include "sbox/common_vertex_input.slangh"
	#if S_BAKED_LIGHTING == 2
		float4 vColor : COLOR0 < Semantic( Color ); >;
	#endif
};

struct PixelInput
{
	#include "sbox/common_pixel_input.slangh"
};

#if ( PROGRAM == VFX_PROGRAM_VS )
	StaticCombo( S_BAKED_LIGHTING, F_BAKED_LIGHTING, Sys( ALL ) );
	StaticCombo( S_UE_SKEL_SCALE, F_UE_SKEL_SCALE, Sys( ALL ) );
	StaticComboRule( Allow1( S_BAKED_LIGHTING, S_UE_SKEL_SCALE ) );
	// Borealis OfflineCombinations filters via DynamicComboRule (PassModule.Allows); mirror static rules
	// so offline builds skip impossible feature combinations.
	DynamicComboRule( Allow1( S_BAKED_LIGHTING, S_UE_SKEL_SCALE ) );
	#if S_BAKED_LIGHTING == 1
		#define S_UV2 1
	#endif
	#include "sbox/vertex.slangh"
	#if S_UE_SKEL_SCALE && D_CS_VERTEX_ANIMATION
		#include "ue2_skeletal.slangh"
	#endif

	[shader( "vertex" )] PixelInput MainVs( VertexInput v )
	{
		PixelInput i = ProcessVertex( v );
		#if S_UE_SKEL_SCALE && D_CS_VERTEX_ANIMATION
			ApplyUeSkeletalScale( v, i );
		#endif
		#if S_BAKED_LIGHTING == 1
			i.vTextureCoords.zw = v.vTexCoord2;
			i.vVertexColor.a = 1.0;
		#elif S_BAKED_LIGHTING == 2
			i.vVertexColor = float4( v.vColor.rgb, 2.0 );
		#else
			i.vVertexColor.a = 0.0;
		#endif
		return FinalizeVertex( i );
	}
#endif // VS

#if ( PROGRAM == VFX_PROGRAM_PS )
	// KF1 uses a hard byte comparison in both passes. The standard S_ALPHA_TEST
	// path remaps opacity for alpha-to-coverage, including on translucent leaves.
	StaticCombo( S_RENDER_BACKFACES, F_RENDER_BACKFACES, Sys( ALL ) );
	StaticCombo( S_UE_ALPHA_TEST, F_ALPHA_TEST, Sys( ALL ) );
	StaticCombo( S_TRANSLUCENT, F_TRANSLUCENT, Sys( ALL ) );
	StaticCombo( S_ADDITIVE_BLEND, F_ADDITIVE_BLEND, Sys( ALL ) );
	StaticCombo( S_MODULATE_BLEND, F_MODULATE_BLEND, Sys( ALL ) );
	StaticCombo( S_NO_ZTEST, F_NO_ZTEST, Sys( ALL ) );
	StaticCombo( S_MATERIAL_GRAPH, F_MATERIAL_GRAPH, Sys( ALL ) );

	StaticComboRule( Allow1( S_MODULATE_BLEND, S_ADDITIVE_BLEND ) );
	StaticComboRule( Allow1( S_MODE_DEPTH, S_TRANSLUCENT ) );
	StaticComboRule( Allow1( S_MODE_DEPTH, S_ADDITIVE_BLEND ) );
	StaticComboRule( Allow1( S_MODE_DEPTH, S_MODULATE_BLEND ) );
	StaticComboRule( Allow1( S_MODE_DEPTH, S_NO_ZTEST ) );
	StaticComboRule( Requires1( S_ADDITIVE_BLEND, S_TRANSLUCENT ) );
	StaticComboRule( Requires1( S_MODULATE_BLEND, S_TRANSLUCENT ) );

	// Mirror static rules as DynamicComboRule so Borealis SlangCompiler.OfflineCombinations
	// prunes impossible combinations instead of compiling all raw Cartesian permutations.
	DynamicComboRule( Allow1( S_MODULATE_BLEND, S_ADDITIVE_BLEND ) );
	DynamicComboRule( Allow1( S_MODE_DEPTH, S_TRANSLUCENT ) );
	DynamicComboRule( Allow1( S_MODE_DEPTH, S_ADDITIVE_BLEND ) );
	DynamicComboRule( Allow1( S_MODE_DEPTH, S_MODULATE_BLEND ) );
	DynamicComboRule( Allow1( S_MODE_DEPTH, S_NO_ZTEST ) );
	DynamicComboRule( Requires1( S_ADDITIVE_BLEND, S_TRANSLUCENT ) );
	DynamicComboRule( Requires1( S_MODULATE_BLEND, S_TRANSLUCENT ) );

	#if S_NO_ZTEST
		#define DEPTH_STATE_ALREADY_SET
		RenderState( DepthEnable, false );
		RenderState( DepthWriteEnable, false );
	#endif

	#if S_MODULATE_BLEND
		#define BLEND_MODE_ALREADY_SET
		RenderState( BlendEnable, true );
		RenderState( BlendOp, ADD );
		#if S_MODULATE_BLEND == 1
			RenderState( SrcBlend, DEST_COLOR );
			RenderState( DstBlend, SRC_COLOR );
		#elif S_MODULATE_BLEND == 2
			RenderState( SrcBlend, ZERO );
			RenderState( DstBlend, INV_SRC_COLOR );
		#else
			RenderState( SrcBlend, DEST_COLOR );
			RenderState( DstBlend, INV_SRC_ALPHA );
		#endif
		RenderState( SrcBlendAlpha, ZERO );
		RenderState( DstBlendAlpha, ONE );
	#endif

	#include "sbox/pixel.slangh"

	BoolAttribute( renderbackfaces, F_RENDER_BACKFACES != 0 );
	BoolAttribute( alphatest, F_ALPHA_TEST != 0 );
	// Standalone Slang pass modules skip final_combiner's macro-valued BoolAttribute( NeedsLightProbe, NEEDS_LIGHT_PROBE ),
	// so declare it explicitly for dynamically lit surfaces (Zeds, weapon viewmodels, dynamic props).
	BoolAttribute( NeedsLightProbe, F_BAKED_LIGHTING == 0 );

	SamplerState g_sUeWrapWrap < Filter( ANISO ); AddressU( WRAP ); AddressV( WRAP ); >;
	SamplerState g_sUeClampWrap < Filter( ANISO ); AddressU( CLAMP ); AddressV( WRAP ); >;
	SamplerState g_sUeWrapClamp < Filter( ANISO ); AddressU( WRAP ); AddressV( CLAMP ); >;
	SamplerState g_sUeClampClamp < Filter( ANISO ); AddressU( CLAMP ); AddressV( CLAMP ); >;
	SamplerState g_sLmClamp < Filter( BILINEAR ); AddressU( CLAMP ); AddressV( CLAMP ); >;

	CreateInputTexture2D( UeLightMap, Linear, 8, "None", "_lightmap", ",0/,0/0", Default4( 0.5, 0.5, 0.5, 1.0 ) );
	Texture2D g_tLightMap < Channel( RGBA, Box( UeLightMap ), Linear ); OutputFormat( RGBA8888 ); SrgbRead( false ); >;

	CreateInputTexture2D( UeColor, Srgb, 8, "None", "_color", ",0/,0/0", Default4( 1.0, 1.0, 1.0, 1.0 ) );
	CreateInputTexture2D( UeColor2, Srgb, 8, "None", "_color", ",0/,0/0", Default4( 1.0, 1.0, 1.0, 1.0 ) );
	CreateInputTexture2D( UeMask, Srgb, 8, "None", "_mask", ",0/,0/0", Default4( 1.0, 1.0, 1.0, 1.0 ) );
	CreateInputTexture2D( UeOpacity, Linear, 8, "None", "_trans", ",0/,0/0", Default4( 1.0, 1.0, 1.0, 1.0 ) );
	CreateInputTexture2D( UeSelfIllum, Srgb, 8, "None", "_selfillum", ",0/,0/0", Default4( 0.0, 0.0, 0.0, 1.0 ) );
	CreateInputTexture2D( UeSelfIllumMask, Linear, 8, "None", "_mask", ",0/,0/0", Default4( 1.0, 1.0, 1.0, 1.0 ) );

	// The UE2 framebuffer takes the authored RGB values as blend factors (mid-gray is neutral for 2x).
	#if S_MODULATE_BLEND
		Texture2D g_tColor < Channel( RGBA, Box( UeColor ), Srgb ); OutputFormat( BC7 ); SrgbRead( false ); >;
		Texture2D g_tColor2 < Channel( RGBA, Box( UeColor2 ), Srgb ); OutputFormat( BC7 ); SrgbRead( false ); >;
		Texture2D g_tMask < Channel( RGBA, Box( UeMask ), Srgb ); OutputFormat( BC7 ); SrgbRead( false ); >;
		Texture2D g_tSelfIllum < Channel( RGBA, Box( UeSelfIllum ), Srgb ); OutputFormat( BC7 ); SrgbRead( false ); >;
	#else
		Texture2D g_tColor < Channel( RGBA, Box( UeColor ), Srgb ); OutputFormat( BC7 ); SrgbRead( true ); >;
		Texture2D g_tColor2 < Channel( RGBA, Box( UeColor2 ), Srgb ); OutputFormat( BC7 ); SrgbRead( true ); >;
		Texture2D g_tMask < Channel( RGBA, Box( UeMask ), Srgb ); OutputFormat( BC7 ); SrgbRead( true ); >;
		Texture2D g_tSelfIllum < Channel( RGBA, Box( UeSelfIllum ), Srgb ); OutputFormat( BC7 ); SrgbRead( true ); >;
	#endif
	Texture2D g_tOpacity < Channel( RGBA, Box( UeOpacity ), Linear ); OutputFormat( BC7 ); SrgbRead( false ); >;
	Texture2D g_tSelfIllumMask < Channel( RGBA, Box( UeSelfIllumMask ), Linear ); OutputFormat( BC7 ); SrgbRead( false ); >;

	float4 g_vTintColor < Default4( 1.0, 1.0, 1.0, 1.0 ); >;
	float4 g_vCombineOps < Default4( -1.0, 0.0, 0.0, 1.0 ); >;
	float g_flAlphaRef < Default( 0.5 ); >;
	float g_flAlphaMax < Default( 2.0 ); >;
	float g_flClampMode < Default( 0.0 ); >;
	float g_flHasOpacityMap < Default( 0.0 ); >;
	float g_flHasSelfIllum < Default( 0.0 ); >;
	float g_flHasSelfIllumMask < Default( 0.0 ); >;
	float g_flUnlit < Default( 0.0 ); >;
	float g_flAmbientGlow < Default( 0.0 ); >;
	bool g_bUeNoFog < Attribute( "UeNoFog" ); Default( 0 ); >;

	#include "ue2_fog.slangh"

	#if S_MATERIAL_GRAPH
		CreateInputTexture2D( UeGraphData, Linear, 32, "None", "_graph", ",0/,0/0", Default4( 0, 0, 0, 0 ) );
		Texture2D g_tUeGraphData < Channel( RGBA, Box( UeGraphData ), Linear ); OutputFormat( RGBA32323232F ); SrgbRead( false ); >;
		float g_flUeGraphRoot < Default( 0.0 ); >;
		float4 UeUvRow( uint row )
		{
			return g_tUeGraphData.Load( int3( row % 256, row / 256, 0 ) );
		}
	#else
		#define S_UV_TRANSFORM 1
		CreateInputTexture2D( UeUvTransforms, Linear, 32, "None", "_uvtransforms", ",0/,0/0", Default4( 0, 0, 0, 0 ) );
		Texture2D g_tUeUvTransforms < Channel( RGBA, Box( UeUvTransforms ), Linear ); OutputFormat( RGBA32323232F ); SrgbRead( false ); >;

		float4 UeUvRow( uint row )
		{
			return g_tUeUvTransforms.Load( int3( row, 0, 0 ) );
		}
	#endif

	#include "ue2_uv_common.slangh"

	#if S_MATERIAL_GRAPH
		#include "ue2_material_graph.slangh"
	#else
		float4 SampleUeTexture( Texture2D tex, float2 uv, uint slot )
		{
			uint uvW, uvH;
			g_tUeUvTransforms.GetDimensions( uvW, uvH );
			if ( uvW > 1 )
			{
				uint2 range = (uint2)UeUvRow( slot ).xy;
				for ( uint row = range.x; row < range.y; row += 4 )
					uv = TransformUeUv( uv, row );
			}
			return SampleClamped( tex, uv, ( (uint)g_flClampMode >> ( 2 * slot ) ) & 3 );
		}
	#endif

	struct UeSurface
	{
		float4 color;
		float3 emission;
		float3 specular;
	};

	UeSurface EvaluateFrame( float2 uv, float3 reflectWorld, int frame )
	{
		UeSurface surface = (UeSurface)0;
		#if S_MATERIAL_GRAPH
			if ( frame == 0 ) return surface;
			float4 tint = UeUvRow( frame );
			int4 inputs = (int4)UeUvRow( frame + 1 );
			float4 specular = UeUvRow( frame + 2 );
			float4 color = specular.w > 0.5 ? EvaluateUeInput( inputs.x, uv, reflectWorld, false ) : float4( 0, 0, 0, 1 );
			if ( inputs.z != 0 )
			{
				float4 emission = EvaluateUeInput( inputs.z, uv, reflectWorld, false );
				surface.emission = emission.rgb;
				if ( inputs.w != 0 )
					surface.emission *= EvaluateUeInput( inputs.w, uv, reflectWorld, true ).a;
				if ( inputs.y == inputs.z ) color.a = emission.a;
			}
			if ( inputs.y != 0 && inputs.y != inputs.z )
				color.a = EvaluateUeInput( inputs.y, uv, reflectWorld, true ).a;
			if ( specular.x != 0 )
			{
				float3 highlight = EvaluateUeInput( (int)specular.x, uv, reflectWorld, false ).rgb;
				float mask = specular.y == 0 ? 1.0 : EvaluateUeInput( (int)specular.y, uv, reflectWorld, true ).a;
				if ( specular.z > 1.5 && specular.w > 0.5 )
				{
					// UE2 ModulateSpecular2X blends the specular stage with 2x modulate over Diffuse
					// in gamma space rather than adding an unlit specular pass.
					#if S_MODULATE_BLEND
						color.rgb = saturate( color.rgb * lerp( 1.0.xxx, highlight * 2.0, mask ) );
					#else
						float3 diffGamma = SrgbLinearToGamma( saturate( color.rgb ) );
						float3 specGamma = SrgbLinearToGamma( saturate( highlight ) );
						color.rgb = SrgbGammaToLinear( saturate( diffGamma * lerp( 1.0.xxx, specGamma * 2.0, mask ) ) );
					#endif
				}
				else
				{
					surface.specular = saturate( highlight * mask * specular.z );
				}
			}
		#else
			float4 tint = g_vTintColor;
			float4 color = SampleUeTexture( g_tColor, uv, 0 );
			if ( g_vCombineOps.x >= 0 )
			{
				float4 secondary = SampleUeTexture( g_tColor2, uv, 1 );
				float4 mask = SampleUeTexture( g_tMask, uv, 2 );
				color = CombineUeInputs( color, secondary, mask, g_vCombineOps );
			}
			if ( g_flHasOpacityMap > 0.5 )
				color.a = SampleUeTexture( g_tOpacity, uv, 3 ).a;
			if ( g_flHasSelfIllum > 0.5 )
			{
				surface.emission = SampleUeTexture( g_tSelfIllum, uv, 4 ).rgb;
				if ( g_flHasSelfIllumMask > 0.5 )
					surface.emission *= SampleUeTexture( g_tSelfIllumMask, uv, 5 ).a;
			}
		#endif
		surface.color = ApplyUeTint( color, tint );
		return surface;
	}

	[shader( "pixel" )] float4 MainPs( PixelInput i ) : SV_Target0
	{
		#if S_MODE_DEPTH && !S_UE_ALPHA_TEST
			return float4( 0, 0, 0, 1 );
		#endif

		Material m = Material::Init();
		float2 uv = i.vTextureCoords.xy;
		float3 normal = normalize( i.vNormalWs );
		#if S_RENDER_BACKFACES
			normal = i.face ? normal : -normal;
		#endif
		#if S_MATERIAL_GRAPH
			float3 view = CalculatePositionToCameraDirWs( i.vPositionWithOffsetWs + g_vHighPrecisionLightingOffsetWs.xyz );
			float3 reflectWorld = reflect( -view, normal );
			int root = (int)g_flUeGraphRoot;
			UeTimelineCursor cursor = BeginTimeline( root );
			UeSurface surface = (UeSurface)0;
			int frame;
			float weight;
			[loop] while ( NextTimelineLeaf( cursor, frame, weight ) )
			{
				UeSurface sample = EvaluateFrame( uv, reflectWorld, frame );
				surface.color += sample.color * weight;
				surface.emission += sample.emission * weight;
				surface.specular += sample.specular * weight;
			}
		#else
			UeSurface surface = EvaluateFrame( uv, 0, 0 );
		#endif
		float4 col = surface.color;
		float alpha = col.a;
		float3 emission = surface.emission + surface.specular;

		#if S_UE_ALPHA_TEST
			clip( alpha - ( g_flAlphaRef + 0.5 / 255.0 ) );
		#endif
		#if S_TRANSLUCENT
			if ( alpha >= g_flAlphaMax ) clip( -1 );
		#endif

		m.Albedo = col.rgb;
		#if S_TRANSLUCENT
			m.Opacity = alpha;
		#else
			m.Opacity = 1.0;
		#endif
		m.Normal = normal;
		m.TextureCoords = uv;
		m.Roughness = 0.85;
		m.Metalness = 0.0;
		m.AmbientOcclusion = 1.0;
		m.TintMask = 1.0;
		m.Transmission = 0.0;

		#if S_MODULATE_BLEND && !S_MODE_DEPTH
			float3 factor = saturate( col.rgb + emission );
			#if S_MODULATE_BLEND == 3
				factor = SrgbGammaToLinear( factor );
				if ( g_bFogEnabled && !g_bUeNoFog )
				{
					float fogT = Fog::Transmittance( i.vPositionWithOffsetWs + g_vHighPrecisionLightingOffsetWs.xyz, i.vPositionSs.xy );
					factor *= fogT;
					alpha *= fogT;
				}
			#else
				if ( g_bFogEnabled && !g_bUeNoFog )
				{
					float neutral = S_MODULATE_BLEND == 1 ? 0.5 : 0.0;
					factor = lerp( neutral.xxx, factor, Fog::Transmittance( i.vPositionWithOffsetWs + g_vHighPrecisionLightingOffsetWs.xyz, i.vPositionSs.xy ) );
				}
			#endif
			return float4( factor, alpha );
		#else
		if ( g_flUnlit > 0.5 )
		{
			m.Albedo = 0.0;
			m.Emission = col.rgb + emission;
			m.AmbientOcclusion = 0.0;
		}
		else
		{
			// VS encodes S_BAKED_LIGHTING (0=Dynamic, 1=Lightmap, 2=VertexColor) uniformly per draw in i.vVertexColor.a.
			if ( i.vVertexColor.a > 0.5 )
			{
				float3 bakedGamma = i.vVertexColor.rgb;
				if ( i.vVertexColor.a < 1.5 )
					bakedGamma = g_tLightMap.Sample( g_sLmClamp, i.vTextureCoords.zw ).rgb;
				float3 albedoGamma = SrgbLinearToGamma( saturate( col.rgb ) );
				float3 bakedLinear = SrgbGammaToLinear( saturate( albedoGamma * ( bakedGamma * 2.0 ) ) );
				m.Emission = bakedLinear + emission + col.rgb * g_flAmbientGlow;
				m.AmbientOcclusion = 0.0;
			}
			else
			{
				m.Emission = emission + col.rgb * g_flAmbientGlow;
			}
		}

		return ShadeUeStandard( i, m, !g_bUeNoFog );
		#endif
	}
#endif // PS

HEADER
{
	Description = "Unreal Engine 2 / Killing Floor 1 material";
}

FEATURES
{
	#include "common/features.hlsl"
	Feature( F_ALPHA_TEST, 0..1, "Translucent" );
	Feature( F_TRANSLUCENT, 0..1, "Translucent" );
	Feature( F_MODULATE_BLEND, 0..2 ( 0="Off", 1="Modulate 2x", 2="Darken" ), "Blending" );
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
}

MODES
{
	Forward();
	Depth( S_MODE_DEPTH );
}

COMMON
{
	#define CUSTOM_MATERIAL_INPUTS
	StaticCombo( S_RENDER_BACKFACES, F_RENDER_BACKFACES, Sys( ALL ) );
	StaticCombo( S_BAKED_LIGHTING, F_BAKED_LIGHTING, Sys( ALL ) );
	#if S_BAKED_LIGHTING == 1
		#define S_UV2 1
	#endif
	#include "common/shared.hlsl"
}

struct VertexInput
{
	#include "common/vertexinput.hlsl"
	#if S_BAKED_LIGHTING == 2
		float4 vColor : COLOR0 < Semantic( Color ); >;
	#endif
};

struct PixelInput
{
	#include "common/pixelinput.hlsl"
};

VS
{
	StaticCombo( S_UE_SKEL_SCALE, F_UE_SKEL_SCALE, Sys( ALL ) );
	#include "common/vertex.hlsl"
	#if S_UE_SKEL_SCALE && D_CS_VERTEX_ANIMATION
		#include "ue2_skeletal.hlsl"
	#endif

	PixelInput MainVs( VertexInput v )
	{
		PixelInput i = ProcessVertex( v );
		#if S_UE_SKEL_SCALE && D_CS_VERTEX_ANIMATION
			ApplyUeSkeletalScale( v, i );
		#endif
		#if S_BAKED_LIGHTING == 1
			i.vTextureCoords.zw = v.vTexCoord2;
		#elif S_BAKED_LIGHTING == 2
			i.vVertexColor = v.vColor;
		#endif
		return FinalizeVertex( i );
	}
}

PS
{
	// KF1 uses a hard byte comparison in both passes. The standard S_ALPHA_TEST
	// path remaps opacity for alpha-to-coverage, including on translucent leaves.
	StaticCombo( S_UE_ALPHA_TEST, F_ALPHA_TEST, Sys( ALL ) );
	StaticCombo( S_TRANSLUCENT, F_TRANSLUCENT, Sys( ALL ) );
	StaticCombo( S_ADDITIVE_BLEND, F_ADDITIVE_BLEND, Sys( ALL ) );
	StaticCombo( S_MODULATE_BLEND, F_MODULATE_BLEND, Sys( ALL ) );
	StaticCombo( S_UV_TRANSFORM, F_UV_TRANSFORM, Sys( ALL ) );
	StaticCombo( S_MATERIAL_GRAPH, F_MATERIAL_GRAPH, Sys( ALL ) );

	#if S_MODULATE_BLEND
		#define BLEND_MODE_ALREADY_SET
		RenderState( BlendEnable, true );
		RenderState( BlendOp, ADD );
		#if S_MODULATE_BLEND == 1
			RenderState( SrcBlend, DEST_COLOR );
			RenderState( DstBlend, SRC_COLOR );
		#else
			RenderState( SrcBlend, ZERO );
			RenderState( DstBlend, INV_SRC_COLOR );
		#endif
		RenderState( SrcBlendAlpha, ZERO );
		RenderState( DstBlendAlpha, ONE );
	#endif

	#include "common/pixel.hlsl"

	BoolAttribute( renderbackfaces, F_RENDER_BACKFACES != 0 );
	BoolAttribute( alphatest, F_ALPHA_TEST != 0 );

	SamplerState g_sUeWrapWrap < Filter( ANISO ); AddressU( WRAP ); AddressV( WRAP ); >;
	SamplerState g_sUeClampWrap < Filter( ANISO ); AddressU( CLAMP ); AddressV( WRAP ); >;
	SamplerState g_sUeWrapClamp < Filter( ANISO ); AddressU( WRAP ); AddressV( CLAMP ); >;
	SamplerState g_sUeClampClamp < Filter( ANISO ); AddressU( CLAMP ); AddressV( CLAMP ); >;
	SamplerState g_sLmClamp < Filter( BILINEAR ); AddressU( CLAMP ); AddressV( CLAMP ); >;

	#if S_BAKED_LIGHTING == 1
		CreateInputTexture2D( UeLightMap, Linear, 8, "None", "_lightmap", ",0/,0/0", Default4( 0.5, 0.5, 0.5, 1.0 ) );
		Texture2D g_tLightMap < Channel( RGBA, Box( UeLightMap ), Linear ); OutputFormat( RGBA8888 ); SrgbRead( false ); >;
	#endif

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

	#if S_UV_TRANSFORM
		CreateInputTexture2D( UeUvTransforms, Linear, 32, "None", "_uvtransforms", ",0/,0/0", Default4( 0, 0, 0, 0 ) );
		Texture2D g_tUeUvTransforms < Channel( RGBA, Box( UeUvTransforms ), Linear ); OutputFormat( RGBA32323232F ); SrgbRead( false ); >;

		float4 UeUvRow( uint row )
		{
			return g_tUeUvTransforms.Load( int3( row, 0, 0 ) );
		}

	#elif S_MATERIAL_GRAPH
		CreateInputTexture2D( UeGraphData, Linear, 32, "None", "_graph", ",0/,0/0", Default4( 0, 0, 0, 0 ) );
		Texture2D g_tUeGraphData < Channel( RGBA, Box( UeGraphData ), Linear ); OutputFormat( RGBA32323232F ); SrgbRead( false ); >;
		float g_flUeGraphRoot < Default( 0.0 ); >;
		float4 UeUvRow( uint row )
		{
			return g_tUeGraphData.Load( int3( row % 256, row / 256, 0 ) );
		}
	#endif

	#if S_UV_TRANSFORM || S_MATERIAL_GRAPH
		float OscillateAxis( float uv, float mode, float rate, float pivot, float amplitude, float phase, float seed )
		{
			float time = g_flTime * rate;
			float cycle = frac( time );
			if ( mode == 3.0 )
			{
				// Hold a deterministic offset for each cycle. UE2 uses the native random stream.
				float step = floor( time - phase );
				return uv + (step < 1.0 ? 0.0 : frac( sin( step * 27.17 + seed ) * 43758.5453 ) * amplitude);
			}
			float angle = cycle * (mode == 2.0 ? 1.57079632679 : 6.28318530718) + phase * 6.28318530718;
			float oscillation = amplitude * sin( angle );
			if ( mode == 0.0 ) return uv + oscillation;
			return pivot + (uv - pivot) * (1.0 + oscillation);
		}

		float2 TransformUeUv( float2 uv, uint row )
		{
			float4 rotationAndMode = UeUvRow( row );
			float4 rateAndPivotU = UeUvRow( row + 1 );
			float mode = rotationAndMode.w;
			if ( mode == -2.0 )
			{
				float4 amplitudeAndPhase = UeUvRow( row + 2 );
				return float2(
					OscillateAxis( uv.x, rotationAndMode.x, rateAndPivotU.x, rateAndPivotU.z, amplitudeAndPhase.x, amplitudeAndPhase.z, 7.41 ),
					OscillateAxis( uv.y, rotationAndMode.y, rateAndPivotU.y, rateAndPivotU.w, amplitudeAndPhase.y, amplitudeAndPhase.w, 91.53 ) );
			}
			if ( mode < 0.0 )
				return uv * rotationAndMode.xy + rateAndPivotU.xy + g_flTime * rateAndPivotU.zw;

			float4 amplitudeAndPivotV = UeUvRow( row + 2 );
			float2 pivot = float2( rateAndPivotU.w, amplitudeAndPivotV.w );
			float3 angle = rotationAndMode.xyz;
			uv -= pivot;
			if ( mode == 0.0 )
			{
				float s, c;
				sincos( angle.y, s, c );
				return pivot + float2( c * uv.x - s * uv.y, s * uv.x + c * uv.y );
			}
			if ( mode == 1.0 )
				angle *= g_flTime;
			else
				angle += amplitudeAndPivotV.xyz * sin( 6.28318530718 * ( frac( rateAndPivotU.xyz * g_flTime ) + frac( UeUvRow( row + 3 ).xyz ) ) );

			// XY of (u,v,1) times UE2's pitch/yaw/roll rotation matrix.
			float3 s, c;
			sincos( angle, s, c );
			float x = uv.x * c.x + ( uv.y * s.z - c.z ) * s.x;
			float y = uv.y * c.z + s.z;
			return pivot + float2( x * c.y - y * s.y, x * s.y + y * c.y );
		}
	#endif

	float4 SampleClamped( Texture2D tex, float2 uv, uint clampMode )
	{
		if ( clampMode == 1 ) return tex.Sample( g_sUeClampWrap, uv );
		if ( clampMode == 2 ) return tex.Sample( g_sUeWrapClamp, uv );
		if ( clampMode == 3 ) return tex.Sample( g_sUeClampClamp, uv );
		return tex.Sample( g_sUeWrapWrap, uv );
	}

	float4 CombineUeInputs( float4 primary, float4 secondary, float4 mask, float4 ops )
	{
		// The UE2 combiner operates on authored RGB, including the mask when used as color.
		#if !S_MODULATE_BLEND
			primary.rgb = SrgbLinearToGamma( saturate( primary.rgb ) );
			secondary.rgb = SrgbLinearToGamma( saturate( secondary.rgb ) );
			mask.rgb = SrgbLinearToGamma( saturate( mask.rgb ) );
		#endif
		float maskA = ops.z > 0.5 ? 1.0 - mask.a : mask.a;
		float3 rgb = primary.rgb;
		if ( ops.x == 1 ) rgb = secondary.rgb;
		else if ( ops.x == 2 ) rgb = primary.rgb * secondary.rgb;
		else if ( ops.x == 3 ) rgb = primary.rgb + secondary.rgb;
		else if ( ops.x == 4 ) rgb = primary.rgb - secondary.rgb;
		else if ( ops.x == 5 ) rgb = lerp( primary.rgb, secondary.rgb, maskA );
		else if ( ops.x == 6 ) rgb = primary.rgb + secondary.rgb * maskA;
		else if ( ops.x == 7 ) rgb = mask.rgb;

		float alpha = maskA;
		if ( ops.y == 1 ) alpha = primary.a * secondary.a;
		else if ( ops.y == 2 ) alpha = saturate( primary.a + secondary.a );
		else if ( ops.y == 3 ) alpha = primary.a;
		else if ( ops.y == 4 ) alpha = secondary.a;
		rgb = saturate( rgb * ops.w );
		#if !S_MODULATE_BLEND
			rgb = SrgbGammaToLinear( rgb );
		#endif
		return float4( rgb, alpha );
	}

	float4 ApplyUeTint( float4 color, float4 tint )
	{
		#if S_MODULATE_BLEND
			color.rgb *= tint.rgb;
		#else
			color.rgb *= SrgbGammaToLinear( saturate( tint.rgb ) );
		#endif
		color.a *= tint.a;
		return color;
	}

	#if S_MATERIAL_GRAPH
		#include "ue2_material_graph.hlsl"
	#else
		float4 SampleUeTexture( Texture2D tex, float2 uv, uint slot )
		{
			#if S_UV_TRANSFORM
				uint2 range = (uint2)UeUvRow( slot ).xy;
				for ( uint row = range.x; row < range.y; row += 4 )
					uv = TransformUeUv( uv, row );
			#endif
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
					float3 diffGamma = SrgbLinearToGamma( saturate( color.rgb ) );
					float3 specGamma = SrgbLinearToGamma( saturate( highlight ) );
					color.rgb = SrgbGammaToLinear( saturate( diffGamma * lerp( 1.0.xxx, specGamma * 2.0, mask ) ) );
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

	float4 MainPs( PixelInput i ) : SV_Target0
	{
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
			if ( g_bFogEnabled )
			{
				float neutral = S_MODULATE_BLEND == 1 ? 0.5 : 0.0;
				factor = lerp( neutral.xxx, factor, Fog::Transmittance( i.vPositionWithOffsetWs + g_vHighPrecisionLightingOffsetWs.xyz, i.vPositionSs.xy ) );
			}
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
			#if S_BAKED_LIGHTING == 1
				float3 bakedGamma = g_tLightMap.Sample( g_sLmClamp, i.vTextureCoords.zw ).rgb;
				float3 albedoGamma = SrgbLinearToGamma( saturate( col.rgb ) );
				float3 bakedLinear = SrgbGammaToLinear( saturate( albedoGamma * ( bakedGamma * 2.0 ) ) );
				m.Emission = bakedLinear + emission + col.rgb * g_flAmbientGlow;
				m.AmbientOcclusion = 0.0;
			#elif S_BAKED_LIGHTING == 2
				float3 bakedGamma = i.vVertexColor.rgb;
				float3 albedoGamma = SrgbLinearToGamma( saturate( col.rgb ) );
				float3 bakedLinear = SrgbGammaToLinear( saturate( albedoGamma * ( bakedGamma * 2.0 ) ) );
				m.Emission = bakedLinear + emission + col.rgb * g_flAmbientGlow;
				m.AmbientOcclusion = 0.0;
			#else
				m.Emission = emission + col.rgb * g_flAmbientGlow;
			#endif
		}

		return ShadingModelStandard::Shade( i, m );
		#endif
	}
}

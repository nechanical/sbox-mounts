// Shared UE2 UV transform, clamping, combiner, and tint helpers used by ue2.shader and ue2_projector.shader.
// Expects g_sUeWrapWrap, g_sUeClampWrap, g_sUeWrapClamp, g_sUeClampClamp, and UeUvRow(uint) when transforms/graphs are enabled.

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

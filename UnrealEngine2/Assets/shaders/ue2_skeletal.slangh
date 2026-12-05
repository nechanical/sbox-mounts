CreateInputTexture2D( UeSkelPivots, Linear, 32, "None", "_skel_pivots", ",0/,0/0", Default4( 0, 0, 0, 0 ) );
Texture2D g_tUeSkelPivots < Channel( RGBA, Box( UeSkelPivots ), Linear ); OutputFormat( RGBA32323232F ); SrgbRead( false ); >;
float3 g_vUeSkelScale < Default3( 1.0, 1.0, 1.0 ); >;
float4 g_vUeSkelRotation < Default4( 0.0, 0.0, 0.0, 1.0 ); >;
int g_nUeSkelReference < Default( 0 ); >;

float3 RotateUeVector( float4 q, float3 p )
{
	return p + 2.0 * cross( q.xyz, cross( q.xyz, p ) + q.w * p );
}

float3x3 UeScaleMatrix( float3 scale, float3x3 rotation )
{
	float3x3 axes = float3x3( rotation[0] * scale.x, rotation[1] * scale.y, rotation[2] * scale.z );
	return mul( transpose( rotation ), axes );
}

void ApplyUeSkeletalScale( VertexInput v, inout PixelInput i )
{
	// The reference bone has an identity skinning transform, leaving only the object's transform.
	float3x3 objectToWorld = (float3x3)GetTransformMatrix( v.nInstanceTransformID, (uint)g_nUeSkelReference );
	float3x3 cofactors = float3x3( cross( objectToWorld[1], objectToWorld[2] ),
		cross( objectToWorld[2], objectToWorld[0] ), cross( objectToWorld[0], objectToWorld[1] ) );
	float determinant = dot( objectToWorld[0], cofactors[0] );
	if ( abs( determinant ) < 1e-12 ) return;
	float3x3 worldToObject = transpose( cofactors ) / determinant;
	float3x3 rotation = float3x3( RotateUeVector( g_vUeSkelRotation, float3( 1, 0, 0 ) ),
		RotateUeVector( g_vUeSkelRotation, float3( 0, 1, 0 ) ), RotateUeVector( g_vUeSkelRotation, float3( 0, 0, 1 ) ) );
	float3x3 scale = UeScaleMatrix( g_vUeSkelScale, rotation );
	float3x3 inverseScale = UeScaleMatrix( rcp( g_vUeSkelScale ), rotation );
	float3x3 correction = mul( objectToWorld, mul( scale, worldToObject ) );

	uint2 packedIndices = (uint2)round( v.vTexCoord2 );
	uint4 indices = uint4( packedIndices.x & 255, packedIndices.x >> 8, packedIndices.y & 255, packedIndices.y >> 8 );
	float3 displacement = 0.0;
	float3x3 blended = (float3x3)0.0;
	[unroll] for ( uint j = 0; j < 4; ++j )
	{
		float weight = v.vBlendWeight[j];
		if ( weight <= 0.0 ) continue;
		uint bone = indices[j];
		float3 pivot = g_tUeSkelPivots.Load( int3( bone, 0, 0 ) ).xyz;
		float3 offset = v.vPositionOs - pivot;
		float3x3 skinned = (float3x3)GetTransformMatrix( v.nInstanceTransformID, bone );
		// The pivots already track their post-scale positions. Conjugate only the rotation of each
		// offset about its pivot, moving import scale from the bind offset to the animated offset.
		float3x3 corrected = mul( correction, mul( skinned, inverseScale ) );
		displacement += weight * mul( corrected - skinned, offset );
		blended += weight * corrected;
	}

	i.vPositionWs += displacement;
	i.vPositionPs = Position3WsToPs( i.vPositionWs.xyz );
	float3 normal;
	float4 tangent;
	VS_DecodeObjectSpaceNormalAndTangent( v, normal, tangent );
	float handedness;
	i.vNormalWs = TransformNormalInverseTranspose( normal, blended, handedness );
	#if PS_INPUT_HAS_TANGENT_BASIS
		float3 u = mul( blended, tangent.xyz );
		i.vTangentUWs = normalize( u - i.vNormalWs * dot( u, i.vNormalWs ) );
		i.vTangentVWs = cross( i.vNormalWs, i.vTangentUWs ) * tangent.w * handedness;
	#endif
}

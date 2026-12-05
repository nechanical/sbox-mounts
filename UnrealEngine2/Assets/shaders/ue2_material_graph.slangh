// Timelines select one row, or the two rows on either side of an active fade.
void SelectUeFrame( int node, out int current, out int previous, out float mix )
{
	uint header = -node;
	float4 timing = UeUvRow( header );
	uint count = (uint)timing.x;
	if ( count == 0 )
	{
		current = 0;
		previous = 0;
		mix = 1.0;
		return;
	}
	float time = timing.w > 0.5 ? 0.0 : max( 0.0, g_flTime );
	if ( timing.y > 0.0 )
	{
		if ( timing.z < 0.0 ) time = min( time, timing.y );
		else if ( time >= timing.y && timing.y > timing.z ) time = timing.z + fmod( time - timing.z, timing.y - timing.z );
		else if ( time >= timing.y ) time = timing.y;
	}

	uint low = 0, high = count - 1;
	[loop] while ( low < high )
	{
		uint mid = (low + high) / 2;
		if ( time < UeUvRow( header + 1 + mid ).x ) high = mid;
		else low = mid + 1;
	}
	float4 item = UeUvRow( header + 1 + low );
	current = (int)item.y;
	previous = 0;
	mix = 1;
	if ( item.z < 0.5 || (low == 0 && timing.z < 0.0) ) return;

	float start = low == 0 ? 0.0 : UeUvRow( header + low ).x;
	mix = item.x > start ? saturate( (time - start) / (item.x - start) ) : 1.0;
	previous = (int)UeUvRow( header + (low == 0 ? count : low) ).y;
	if ( mix <= 0.0 )
	{
		current = previous;
		mix = 1.0;
	}
}

struct UeTimelineCursor
{
	int count;
	int nodes[16];
	float weights[16];
};

UeTimelineCursor BeginTimeline( int root )
{
	UeTimelineCursor c = (UeTimelineCursor)0;
	c.count = 1;
	c.nodes[0] = root;
	c.weights[0] = 1.0;
	return c;
}

bool NextTimelineLeaf( inout UeTimelineCursor c, out int leaf, out float weight )
{
	leaf = 0;
	weight = 0;
	if ( c.count == 0 ) return false;
	int top = --c.count;
	int node = c.nodes[top];
	weight = c.weights[top];
	[loop] while ( node < 0 )
	{
		int current, previous;
		float mix;
		SelectUeFrame( node, current, previous, mix );
		node = current;
		if ( mix >= 1.0 ) continue;
		if ( c.count < 16 )
		{
			c.nodes[c.count] = previous;
			c.weights[c.count++] = weight * (1.0 - mix);
			weight *= mix;
		}
	}
	leaf = node;
	return true;
}

float4 SampleGraphTexture( int node, float4 input, float2 uv, float3 reflectWorld, bool linear )
{
	int index = (int)input.y;
	float3 environment = float3( reflectWorld.x, -reflectWorld.y, reflectWorld.z );
	if ( input.z == 2.0 )
	{
		float3 right = cross( g_vCameraDirWs, g_vCameraUpDirWs );
		environment = float3( dot( right, reflectWorld ), dot( g_vCameraUpDirWs, reflectWorld ), dot( g_vCameraDirWs, reflectWorld ) );
	}
	if ( input.z != 0.0 ) uv = environment.xy;
	uint2 range = (uint2)UeUvRow( node + 1 ).xy;
	[loop] for ( uint row = range.x; row < range.y; row += 4 )
		uv = TransformUeUv( uv, row );

	#if S_MODULATE_BLEND
		linear = true;
	#endif
	if ( input.x == 2.0 )
	{
		float4 cubeSample = Bindless::GetTextureCube( index ).Sample( g_sUeClampClamp, float3( uv, environment.z ) );
		if ( !linear ) cubeSample.rgb = SrgbGammaToLinear( saturate( cubeSample.rgb ) );
		return cubeSample;
	}
	if ( linear ) return SampleClamped( Bindless::GetTexture2D( index ), uv, (uint)input.w );
	return SampleClamped( Bindless::GetTexture2DSrgb( index ), uv, (uint)input.w );
}

struct UeInputFrame
{
	int node;
	int step;
	bool linearRead;
	float4 first;
	float4 second;
};

float4 EvaluateFadeColor( int node, float4 input, bool linear )
{
	float4 c1 = UeUvRow( node + 1 );
	float4 c2 = UeUvRow( node + 2 );
	float w = 0.0;
	if ( input.y > 0.0001 )
	{
		float phase = frac( ( g_flTime + input.z ) / input.y );
		w = input.w > 0.5 ? ( 0.5 - 0.5 * cos( phase * 6.28318530718 ) ) : ( 1.0 - abs( phase * 2.0 - 1.0 ) );
	}
	float4 c = lerp( c1, c2, w );
	#if !S_MODULATE_BLEND
		if ( !linear ) c.rgb = SrgbGammaToLinear( saturate( c.rgb ) );
	#endif
	return c;
}

// Resolve one expression depth-first. Each sample owns its UV path. A nested
// blend applies to its evaluated children before its parent consumes the result.
float4 EvaluateUeInput( int node, float2 uv, float3 reflectWorld, bool linear )
{
	// Pure texture or fade-color inputs bypass the expression stack even on a graph material.
	if ( node == 0 ) return 1.0;
	if ( node > 0 )
	{
		float4 input = UeUvRow( node );
		if ( input.x <= 2.0 ) return SampleGraphTexture( node, input, uv, reflectWorld, linear );
		if ( input.x == 5.0 ) return EvaluateFadeColor( node, input, linear );
	}

	UeInputFrame stack[16] = {};
	int depth = 0;
	int step = 0;
	float4 first = 0, second = 0, value = 1.0;
	[loop] while ( true )
	{
		int child = 0;
		bool descend = false;
		bool childLinear = linear;
		if ( node < 0 )
		{
			int current, previous;
			float mix;
			SelectUeFrame( node, current, previous, mix );
			if ( mix >= 1.0 )
			{
				node = current;
				continue;
			}
			if ( step == 0 ) { child = previous; descend = true; }
			else if ( step == 1 ) { first = value; child = current; descend = true; }
			else value = lerp( first, value, mix );
		}
		else if ( node == 0 ) value = 1.0;
		else
		{
			float4 input = UeUvRow( node );
			if ( input.x <= 2.0 )
				value = SampleGraphTexture( node, input, uv, reflectWorld, linear );
			else if ( input.x == 5.0 )
				value = EvaluateFadeColor( node, input, linear );
			else if ( input.x == 3.0 )
			{
				if ( step == 0 ) { child = (int)input.y; descend = true; }
				else if ( step == 1 ) { first = value; child = (int)input.z; descend = true; }
				else if ( step == 2 ) { second = value; child = (int)input.w; descend = true; }
				else value = CombineUeInputs( first, second, value, UeUvRow( node + 1 ) );
			}
			else
			{
				if ( step == 0 ) { child = (int)input.y; descend = true; }
				else if ( step == 1 && input.z != 0.0 ) { first = value; child = (int)input.z; childLinear = true; descend = true; }
				else
				{
					if ( step == 2 ) value = float4( first.rgb, value.a );
					value = ApplyUeTint( value, UeUvRow( node + 1 ) );
				}
			}
		}

		if ( descend && depth < 16 )
		{
			// MaterialLoader bounds the source graph to twelve links, plus a flipbook leaf.
			UeInputFrame parent;
			parent.node = node;
			parent.step = step + 1;
			parent.linearRead = linear;
			parent.first = first;
			parent.second = second;
			stack[depth++] = parent;
			node = child;
			linear = childLinear;
			step = 0;
			first = 0;
			second = 0;
			continue;
		}

		if ( depth == 0 ) return value;
		UeInputFrame parent = stack[--depth];
		node = parent.node;
		step = parent.step;
		linear = parent.linearRead;
		first = parent.first;
		second = parent.second;
	}
}

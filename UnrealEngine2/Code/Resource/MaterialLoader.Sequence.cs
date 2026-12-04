using UnrealEngine2.Unreal;

namespace UnrealEngine2;

public sealed partial class MaterialLoader
{
	sealed record Timeline<T>( UnrealMaterialSequence Timing, T[] Frames, int LoopStart = 0 ) where T : class
	{
		public static Timeline<T> Resolve( UnrealMaterialSequence timing, Func<UnrealObjectRef, T> resolve )
		{
			var frames = new T[timing.Items.Length];
			var unique = new Dictionary<UnrealObjectRef, T>();
			for ( int i = 0; i < frames.Length; i++ )
			{
				var reference = timing.Items[i].Material;
				if ( !unique.TryGetValue( reference, out var value ) )
					unique[reference] = value = resolve( reference );
				frames[i] = value;
			}
			return new( timing, frames );
		}
	}

	// Shared by direct material loads, mesh overrides and both transparency passes. The GPU
	// samples the clock so animation also works for models placed outside a mounted map.
	sealed class MaterialGraphTable
	{
		const int RowWidth = 256;
		readonly List<Vector4> rows = new() { default }; // node 0 is the default white input
		readonly Dictionary<MaterialInput, int> inputs = new();
		readonly Dictionary<ResolvedMaterialState, int> states = new();
		readonly HashSet<Texture> referencedTextures = new();

		public static bool RequiresGraph( ResolvedMaterialState s ) =>
			s.Animation != null || s.Specular != null || IsGraph( s.Diffuse, permitFlatCombiner: true ) || IsGraph( s.Opacity ) ||
			IsGraph( s.SelfIllumination ) || IsGraph( s.SelfIlluminationMask );

		static bool IsGraph( MaterialInput input, bool permitFlatCombiner = false ) => input switch
		{
			null or TextureInput { Space: UnrealEnvironmentSpace.None } => false,
			CombinerInput c when permitFlatCombiner => IsGraph( c.First ) || IsGraph( c.Second ) || IsGraph( c.Mask ),
			_ => true
		};

		public (Texture Data, int Root) Bind( Material mat, ResolvedMaterialState state )
		{
			int root = State( state );
			int height = (rows.Count + RowWidth - 1) / RowWidth;
			var pixels = new Vector4[RowWidth * height];
			rows.CopyTo( pixels );
			var data = Texture.Create( RowWidth, height, ImageFormat.RGBA32323232F )
				.WithStaticUsage().WithData<Vector4>( pixels ).Finish();
			mat.SetFeature( "F_MATERIAL_GRAPH", 1 );
			mat.Set( "g_flUeGraphRoot", (float)root );
			mat.Set( "g_tUeGraphData", data );
			TrackOwnedTexture( mat, data );
			foreach ( var tex in referencedTextures )
				TrackOwnedTexture( mat, tex );
			return (data, root);
		}

		int State( ResolvedMaterialState s )
		{
			if ( states.TryGetValue( s, out int node ) ) return node;
			if ( s.Animation != null ) return states[s] = Sequence( s.Animation, State );

			var colors = new Vector4( Input( s.Diffuse ), Input( s.Opacity ), Input( s.SelfIllumination ), Input( s.SelfIlluminationMask ) );
			var specular = new Vector4( Input( s.Specular ), Input( s.SpecularityMask ), s.ModulateSpecular2X ? 2 : 1, s.HasDiffuse ? 1 : 0 );
			node = rows.Count;
			// Store authored sRGB tint RGB for the shader, as with g_vTintColor.
			rows.Add( new Vector4( s.Tint.r, s.Tint.g, s.Tint.b, s.Tint.a ) );
			rows.Add( colors );
			rows.Add( specular );
			return states[s] = node;
		}

		// Positive input nodes are tagged with their operation followed by its parameters.
		// A negative index addresses a timeline instead, shared with animated root states.
		int Input( MaterialInput input )
		{
			if ( input == null ) return 0;
			if ( inputs.TryGetValue( input, out int node ) ) return node;
			switch ( input )
			{
				case TextureInput tex:
					node = TextureNode( 1, tex.Texture, tex.ClampMode, tex.Uv, tex.Space );
					break;
				case CubemapInput cube:
					node = TextureNode( 2, cube.Texture, 0, cube.Uv, cube.Space );
					break;
				case CombinerInput combiner:
					var operands = new Vector4( 3, Input( combiner.First ), Input( combiner.Second ), Input( combiner.Mask ) );
					node = rows.Count;
					rows.Add( operands );
					rows.Add( combiner.Operations );
					break;
				case ColorInput color:
					var tint = new Vector4( 4, Input( color.Input ), Input( color.Opacity ), 0 );
					node = rows.Count;
					rows.Add( tint );
					rows.Add( color.Tint );
					break;
				case FadeColorInput fade:
					node = rows.Count;
					rows.Add( new Vector4( 5, fade.Period, fade.Phase, fade.Sinusoidal ? 1f : 0f ) );
					rows.Add( fade.Color1 );
					rows.Add( fade.Color2 );
					break;
				case AnimationInput animation:
					node = Sequence( animation.Timeline, Input );
					break;
			}
			return inputs[input] = node;
		}

		int TextureNode( int kind, Texture texture, int clamp, UvPath uv, UnrealEnvironmentSpace space )
		{
			if ( texture != null ) referencedTextures.Add( texture );
			int first = rows.Count;
			uv?.WriteTo( rows );
			int node = rows.Count;
			rows.Add( new Vector4( kind, texture.Index, (float)space, clamp ) );
			rows.Add( new Vector4( first, node, 0, 0 ) );
			return node;
		}

		// Positive references are leaves. Negative references are a timeline header followed
		// by sorted (end time, child reference, fade) entries. Repeated frames share a leaf.
		int Sequence<T>( Timeline<T> timeline, Func<T, int> encode ) where T : class
		{
			var entries = new Vector4[timeline.Frames.Length];
			float end = 0;
			for ( int i = 0; i < entries.Length; i++ )
			{
				var item = timeline.Timing.Items[i];
				end += item.Duration;
				entries[i] = new Vector4( end, encode( timeline.Frames[i] ), item.Fade ? 1 : 0, 0 );
			}
			int node = rows.Count;
			float loopStart = !timeline.Timing.Loop ? -1 : timeline.LoopStart == 0 ? 0 : entries[timeline.LoopStart - 1].x;
			rows.Add( new Vector4( entries.Length, end, loopStart, timeline.Timing.Paused ? 1 : 0 ) );
			rows.AddRange( entries );
			return -node;
		}
	}
}

namespace UnrealEngine2;

/// <summary>A projector faces local +X. Its rectangular cross-section widens along +X for a nonzero FOV.</summary>
internal readonly struct UeProjectorVolume
{
	readonly Transform _transform;
	readonly Vector2 _halfSize;
	readonly float _expansionPerUnit;
	readonly float _depth;

	public BBox WorldBounds { get; }

	public UeProjectorVolume( Transform transform, Vector2 size, int fov, float depth )
	{
		_transform = transform;
		_halfSize = size * 0.5f;
		_expansionPerUnit = MathF.Tan( Math.Clamp( fov, 0, 175 ) * MathF.PI / 360f ) / MathF.Max( 0.001f, _halfSize.x );
		_depth = depth;
		var farSize = _halfSize * (1f + _expansionPerUnit * depth);
		WorldBounds = new BBox( new Vector3( 0f, -farSize.x, -farSize.y ), new Vector3( depth, farSize.x, farSize.y ) ).Transform( transform );
	}

	public Vector4 ShaderParameters => new( _halfSize.x, _halfSize.y, _expansionPerUnit, 1f / _depth );

	float DistanceInside( Vector3 p, int face )
	{
		var halfSize = _halfSize * (1f + _expansionPerUnit * p.x);
		return face switch
		{
			0 => p.x,
			1 => _depth - p.x,
			2 => halfSize.x + p.y,
			3 => halfSize.x - p.y,
			4 => halfSize.y + p.z,
			_ => halfSize.y - p.z
		};
	}

	public void ClipTriangle( Vector3 a, Vector3 b, Vector3 c, Vector3 normal, bool backfaces, bool parallelFaces, List<Vector4> output )
	{
		float facing = Vector3.Dot( normal, -_transform.Rotation.Forward );
		if ( facing < -0.001f && !backfaces ) return;
		if ( MathF.Abs( facing ) <= 0.001f && !parallelFaces && !backfaces ) return;
		float coverage = backfaces || parallelFaces ? 1f : Math.Clamp( facing, 0f, 1f );

		// Clipping a triangle against six planes adds at most six vertices.
		Span<Vector3> input = stackalloc Vector3[9];
		Span<Vector3> next = stackalloc Vector3[9];
		input[0] = _transform.PointToLocal( a );
		input[1] = _transform.PointToLocal( b );
		input[2] = _transform.PointToLocal( c );
		int count = 3;

		for ( int plane = 0; plane < 6; plane++ )
		{
			int clipped = 0;
			var previous = input[count - 1];
			float prevDistance = DistanceInside( previous, plane );
			for ( int i = 0; i < count; i++ )
			{
				var current = input[i];
				float distance = DistanceInside( current, plane );
				if ( (distance < 0f && prevDistance > 0f) || (distance > 0f && prevDistance < 0f) )
					next[clipped++] = Vector3.Lerp( previous, current, prevDistance / (prevDistance - distance) );
				if ( distance >= 0f ) next[clipped++] = current;
				previous = current;
				prevDistance = distance;
			}

			if ( clipped < 3 ) return;
			count = clipped;
			var oldInput = input;
			input = next;
			next = oldInput;
		}

		// Offset a fraction of a source unit along the receiver normal to clear its depth.
		var offset = _transform.Rotation.Inverse * normal * 0.02f;
		for ( int i = 1; i < count - 1; i++ )
		{
			output.Add( Pack( input[0] ) );
			output.Add( Pack( input[i] ) );
			output.Add( Pack( input[i + 1] ) );
		}

		Vector4 Pack( Vector3 p )
		{
			p += offset;
			return new Vector4( p.x, p.y, p.z, coverage );
		}
	}
}

public sealed partial class UeProjector
{
	SceneCustomObject _decalObject;
	List<Vertex> _decalVertices;
	Material _decalMaterial;
	Material _sourceMaterial;
	RenderAttributes _decalAttributes;
	static readonly Material[] _decalMaterials = new Material[12];

	protected override void OnEnabled()
	{
		if ( ProjectedVertices == null || ProjectedVertices.Count < 3 || Scene?.SceneWorld == null || !Graphics.IsAvailable ) return;

		Texture texture = EmbeddedTexture;
		if ( texture == null && !string.IsNullOrEmpty( TexturePath ) )
		{
			texture = TexturePath.StartsWith( "mount://", StringComparison.OrdinalIgnoreCase )
				? Texture.Load( TexturePath )
				: UnrealEngine2Mount.FindNamedTexture( TexturePath );
		}

		// Only load the full UE2 material when the projector targets a material chain (TexRotator/Combiner/Shader/etc.)
		// rather than a plain texture, or when the direct texture load failed.
		Material sourceMaterial = EmbeddedMaterial;
		if ( sourceMaterial == null && (string.IsNullOrEmpty( TexturePath ) || texture == null || texture.IsError) && !string.IsNullOrEmpty( MaterialPath ) )
			sourceMaterial = Material.Load( MaterialPath );
		if ( sourceMaterial is { IsError: true } )
			sourceMaterial = null;

		var binding = MaterialLoader.GetProjectorBinding( sourceMaterial );
		int sourceMode = 0;
		if ( binding is { IsGraph: true, GraphData: { IsError: false } } )
		{
			sourceMode = 2;
		}
		else if ( binding != null && (binding.HasUvTransform || binding.CombineOps.x >= 0f || binding.HasOpacityMap || binding.TintColor != Vector4.One) )
		{
			sourceMode = 1;
		}
		else
		{
			if ( texture == null || texture.IsError )
				texture = binding?.Color ?? sourceMaterial?.GetTexture( "g_tColor" );
			if ( texture == null || texture.IsError ) return;
		}

		int blend = FrameBufferBlendingOp switch
		{
			0 when MaterialBlendingOp == 2 => 0, // PB_None with an AlphaBlend material op
			0 or 1 => 1, // PB_None / PB_Modulate (UE2 PB_None decals/caustics use opaque 2x-modulate textures)
			3 when MaterialBlendingOp == 1 => 3, // Add the projection multiplied by the receiver
			3 => 2, // Add
			_ => 0 // PB_AlphaBlend (2)
		};
		int slot = blend * 3 + sourceMode;
		_decalMaterial = _decalMaterials[slot];
		if ( _decalMaterial == null || _decalMaterial.IsError )
		{
			_decalMaterial = Material.Create( $"ue2_projector_{blend}_{sourceMode}", "shaders/ue2_projector.shader" );
			if ( _decalMaterial == null || _decalMaterial.IsError ) return;
			_decalMaterial.SetFeature( "F_PROJECTOR_BLEND", blend );
			_decalMaterial.SetFeature( "F_PROJECTOR_SOURCE", sourceMode );
			_decalMaterials[slot] = _decalMaterial;
		}
		_sourceMaterial = sourceMaterial;

		var volume = new UeProjectorVolume( WorldTransform, ProjectedSize, Fov, MaxTraceDistance );
		_decalAttributes = new RenderAttributes();
		_decalAttributes.Set( "ProjectorVolume", volume.ShaderParameters );
		_decalAttributes.Set( "ProjectorGradient", Gradient );
		if ( sourceMode == 2 )
		{
			_decalAttributes.Set( "ProjectorGraphData", binding.GraphData );
			_decalAttributes.Set( "ProjectorGraphRoot", (float)binding.GraphRoot );
		}
		else if ( sourceMode == 1 )
		{
			_decalAttributes.Set( "ProjectorTexture", binding.Color ?? Texture.White );
			_decalAttributes.Set( "ProjectorTexture2", binding.Color2 ?? Texture.White );
			_decalAttributes.Set( "ProjectorMask", binding.Mask ?? Texture.White );
			_decalAttributes.Set( "ProjectorOpacity", binding.Opacity ?? Texture.White );
			_decalAttributes.Set( "ProjectorUvTransforms", binding.UvTransforms ?? Texture.Black );
			_decalAttributes.Set( "ProjectorCombineOps", binding.CombineOps );
			_decalAttributes.Set( "ProjectorTint", binding.TintColor );
			_decalAttributes.Set( "ProjectorClampMode", (float)binding.ClampMode );
			_decalAttributes.Set( "ProjectorHasOpacity", binding.HasOpacityMap ? 1f : 0f );
			_decalAttributes.Set( "ProjectorHasUvTransform", binding.HasUvTransform );
		}
		else
		{
			_decalAttributes.Set( "ProjectorTexture", texture );
		}

		_decalVertices = new List<Vertex>( ProjectedVertices.Count );
		foreach ( var point in ProjectedVertices )
		{
			_decalVertices.Add( new Vertex
			{
				Position = WorldTransform.PointToWorld( new Vector3( point.x, point.y, point.z ) ),
				TexCoord0 = point
			} );
		}
		_decalObject = new SceneCustomObject( Scene.SceneWorld )
		{
			Transform = global::Transform.Zero,
			Bounds = volume.WorldBounds,
			RenderOverride = DrawProjector
		};
		_decalObject.Flags.IsOpaque = false;
		_decalObject.Flags.IsTranslucent = true;
		_decalObject.Flags.CastShadows = false;
	}

	protected override void OnPreRender()
	{
		if ( _decalObject == null || CullDistance <= 0f ) return;
		var camera = Scene?.Camera;
		if ( camera == null ) return;
		float range = CullDistance * UnrealMath.UnitScale;
		_decalObject.RenderingEnabled = (camera.WorldPosition - WorldPosition).LengthSquared <= range * range;
	}

	void DrawProjector( SceneObject _ )
	{
		if ( _decalVertices != null )
			Graphics.Draw( _decalVertices, _decalVertices.Count, _decalMaterial, _decalAttributes, Graphics.PrimitiveType.Triangles );
	}

	protected override void OnDisabled()
	{
		_decalObject?.Delete();
		_decalObject = null;
		_decalVertices = null;
		_decalMaterial = null;
		_sourceMaterial = null;
		_decalAttributes = null;
	}

	protected override void OnDestroy() => OnDisabled();
}

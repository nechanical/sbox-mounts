using System.Runtime.CompilerServices;
using UnrealEngine2.Unreal;

namespace UnrealEngine2;

/// <summary>
/// One or two render passes for a resolved UE2 material. Alpha-blended materials with ZWrite enabled
/// split into an opaque cutout pass (solid pixels write depth and occlude geometry/skybox behind them)
/// plus a non-depth-writing translucent pass (semi-transparent glass and soft edges blend over pass 1).
/// </summary>
public sealed record MaterialPasses( Material Primary, Material Secondary = null );

/// <summary>
/// Resolves UE2 material trees (Texture, Shader, FinalBlend, Combiner, TexScaler/Rotator/Panner, ColorModifier, ConstantColor)
/// into s&amp;box Materials using shaders/ue2.shader.
/// </summary>
public sealed partial class MaterialLoader( string packageRelPath, string packageName, string exportPath ) : ResourceLoader<UnrealEngine2Mount>
{
	protected override object Load()
	{
		var pkg = Host.LoadPackageByPath( packageRelPath, packageName );
		var exp = pkg.FindExport( exportPath, classPredicate: UnrealEngine2Mount.IsMaterialOrTextureClass );
		if ( exp == null )
			return Material.Create( Path, "shaders/ue2.shader" );

		var objRef = new UnrealObjectRef( packageName, exp.FullName, exp.ObjectName, exp.ClassName, true, exp, pkg );
		return BuildMaterial( Host, pkg, objRef, Path ) ?? Material.Create( Path, "shaders/ue2.shader" );
	}

	sealed record UvPath( UvPath Parent, Vector4 RotationAndMode, Vector4 RateAndPivotU = default,
		Vector4 AmplitudeAndPivotV = default, Vector4 Phase = default )
	{
		public void WriteTo( List<Vector4> rows )
		{
			Parent?.WriteTo( rows );
			rows.Add( RotationAndMode );
			rows.Add( RateAndPivotU );
			rows.Add( AmplitudeAndPivotV );
			rows.Add( Phase );
		}
	}

	abstract record MaterialInput
	{
		public virtual TextureInput FirstTexture => null;
	}

	sealed record TextureInput( Texture Texture, int ClampMode, UvPath Uv, UnrealEnvironmentSpace Space = UnrealEnvironmentSpace.None ) : MaterialInput
	{
		public override TextureInput FirstTexture => Space == UnrealEnvironmentSpace.None ? this : null;
	}

	sealed record CubemapInput( Texture Texture, UnrealEnvironmentSpace Space, UvPath Uv ) : MaterialInput;
	sealed record CombinerInput( MaterialInput First, MaterialInput Second, MaterialInput Mask, Vector4 Operations ) : MaterialInput
	{
		public override TextureInput FirstTexture => First?.FirstTexture ?? Second?.FirstTexture ?? Mask?.FirstTexture;
	}

	sealed record AnimationInput( Timeline<MaterialInput> Timeline ) : MaterialInput
	{
		public override TextureInput FirstTexture => Timeline.Frames[0]?.FirstTexture;
	}

	static readonly ConditionalWeakTable<Material, List<Texture>> _ownedTextures = new();
	static readonly ConditionalWeakTable<Material, ProjectorMaterialBinding> _projectorBindings = new();
	static Material _dynamicTemplate;

	static Material CreateBaseMaterial( string materialName, bool needsLightProbe )
	{
		if ( needsLightProbe && Graphics.IsAvailable )
		{
			if ( _dynamicTemplate is not { IsValid: true, IsError: false } )
				_dynamicTemplate = Material.Load( "materials/ue2_dynamic.vmat" );
			if ( _dynamicTemplate is { IsValid: true, IsError: false } )
				return _dynamicTemplate.CreateCopy( materialName );
		}
		return Material.Create( materialName, "shaders/ue2.shader" );
	}

	internal sealed class ProjectorMaterialBinding
	{
		public Texture Color;
		public Texture Color2;
		public Texture Mask;
		public Texture Opacity;
		public Texture UvTransforms;
		public Texture GraphData;
		public int GraphRoot;
		public Vector4 CombineOps = new( -1, 0, 0, 1 );
		public Vector4 TintColor = Vector4.One;
		public int ClampMode;
		public bool HasOpacityMap;
		public bool HasUvTransform;
		public bool IsGraph;
	}

	internal static ProjectorMaterialBinding GetProjectorBinding( Material mat )
		=> mat != null && _projectorBindings.TryGetValue( mat, out var binding ) ? binding : null;

	internal static void TrackOwnedTexture( Material mat, Texture texture )
	{
		if ( mat == null || texture == null ) return;
		var list = _ownedTextures.GetOrCreateValue( mat );
		list.Add( texture );
	}

	sealed record ColorInput( MaterialInput Input, MaterialInput Opacity, Vector4 Tint ) : MaterialInput
	{
		public override TextureInput FirstTexture => Input?.FirstTexture;
	}

	sealed record FadeColorInput( Vector4 Color1, Vector4 Color2, float Period, float Phase, bool Sinusoidal ) : MaterialInput;

	sealed record ResolvedMaterialState
	{
		public Timeline<ResolvedMaterialState> Animation;
		public MaterialInput Diffuse;
		public MaterialInput Opacity;
		public MaterialInput SelfIllumination;
		public MaterialInput SelfIlluminationMask;
		public MaterialInput Specular;
		public MaterialInput SpecularityMask;
		public bool ModulateSpecular2X;
		public Color Tint = Color.White;
		public bool TwoSided;
		public bool AlphaTest;
		public float? AlphaRef;
		public UnrealBlendMode BlendMode = UnrealBlendMode.Opaque;
		public bool HasExplicitBlendMode;
		public bool ZWrite;
		public bool HasExplicitZWrite;
		public bool ZTest = true;
		public bool HasExplicitZTest;

		public bool HasDiffuse => Diffuse != null || (SelfIllumination == null && Specular == null);
	}

	// One range per texture slot followed by four float4 rows per UV modifier.
	const int TextureSlots = 6;
	const int MaxMaterialDepth = 12;
	const int MaxFlipbookFrames = 256;

	// Threshold separating solid pixels (opaque depth-writing pass) from semi-transparent pixels
	// (translucent pass) on UE2 AlphaBlend+ZWrite materials like barricades and glass phone booths.
	const float OpaqueSplitRef = 240f / 255f;
	const float OpaqueSplitCutoff = 240.5f / 255f;

	enum SplitPass
	{
		Single,
		OpaqueCutout,
		TranslucentRemainder
	}

	static void BindTextures( Material mat, ResolvedMaterialState state )
	{
		bool useGraph = Graphics.IsAvailable && MaterialGraphTable.RequiresGraph( state );
		List<Vector4> transforms = null;
		int clampModes = 0;
		var combiner = state.Diffuse as CombinerInput;

		void Bind( int slot, string name, MaterialInput input, Texture fallback )
		{
			var texture = input?.FirstTexture;
			mat.Set( name, texture?.Texture ?? fallback );
			if ( texture == null ) return;
			clampModes |= texture.ClampMode << (2 * slot);
			if ( texture.Uv == null || useGraph || !Graphics.IsAvailable ) return;

			transforms ??= new List<Vector4>( new Vector4[TextureSlots] );
			int firstRow = transforms.Count;
			texture.Uv.WriteTo( transforms );
			transforms[slot] = new Vector4( firstRow, transforms.Count, 0, 0 );
		}

		var colorTex = (combiner?.First ?? state.Diffuse)?.FirstTexture?.Texture ?? (state.HasDiffuse ? Texture.White : Texture.Black);
		var color2Tex = combiner?.Second?.FirstTexture?.Texture ?? Texture.White;
		var maskTex = combiner?.Mask?.FirstTexture?.Texture ?? Texture.White;
		var opacityTex = state.Opacity?.FirstTexture?.Texture ?? Texture.White;
		var combineOps = combiner?.Operations ?? new Vector4( -1, 0, 0, 1 );
		var tintColor = new Vector4( state.Tint.r, state.Tint.g, state.Tint.b, state.Tint.a );

		Bind( 0, "g_tColor", combiner?.First ?? state.Diffuse, state.HasDiffuse ? Texture.White : Texture.Black );
		Bind( 1, "g_tColor2", combiner?.Second, Texture.White );
		Bind( 2, "g_tMask", combiner?.Mask, Texture.White );
		Bind( 3, "g_tOpacity", state.Opacity, Texture.White );
		Bind( 4, "g_tSelfIllum", state.SelfIllumination, Texture.Black );
		Bind( 5, "g_tSelfIllumMask", state.SelfIlluminationMask, Texture.White );
		mat.Set( "g_vCombineOps", combineOps );
		mat.Set( "g_flClampMode", (float)clampModes );

		var binding = new ProjectorMaterialBinding
		{
			Color = colorTex,
			Color2 = color2Tex,
			Mask = maskTex,
			Opacity = opacityTex,
			CombineOps = combineOps,
			TintColor = tintColor,
			ClampMode = clampModes,
			HasOpacityMap = state.Opacity != null
		};
		if ( useGraph )
		{
			var (graphData, graphRoot) = new MaterialGraphTable().Bind( mat, state );
			binding.IsGraph = true;
			binding.GraphData = graphData;
			binding.GraphRoot = graphRoot;
		}
		if ( transforms != null )
		{
			var parameters = Texture.Create( transforms.Count, 1, ImageFormat.RGBA32323232F )
				.WithStaticUsage().WithData<Vector4>( transforms.ToArray() ).Finish();
			mat.SetFeature( "F_UV_TRANSFORM", 1 );
			mat.Set( "g_tUeUvTransforms", parameters );
			TrackOwnedTexture( mat, parameters );
			binding.HasUvTransform = true;
			binding.UvTransforms = parameters;
		}
		_projectorBindings.AddOrUpdate( mat, binding );
	}

	static UvPath AppendUvTransform( UnrealEngine2Mount host, UnrealPackage pkg, UnrealMaterialInfo info, UvPath parent )
	{
		switch ( info.UvTransform )
		{
			case UnrealUvScale scale:
				return new( parent, new Vector4( scale.U, scale.V, 0, -1 ), new Vector4( scale.OffsetU, scale.OffsetV, 0, 0 ) );
			case UnrealUvPan pan:
				return new( parent, new Vector4( 1, 1, 0, -1 ), new Vector4( 0, 0, pan.RateU, pan.RateV ) );
			case UnrealUvRotation rot:
				// UE2 normalizes the pivot by the wrapped material's size, even when its inputs differ in size.
				var size = host.GetTextureDimensions( pkg, info.DiffuseRef );
				const float radians = MathF.Tau / 65536f;
				// KF1 GetMatrix measures oscillation rate in 65535ths of a cycle/second and phase in cycles.
				return new( parent, Pack( rot.Rotation, radians, (float)rot.Mode ),
					Pack( rot.OscillationRate, 1f / 65535f, rot.PivotUTexels / size.W ),
					Pack( rot.OscillationAmplitude, radians, rot.PivotVTexels / size.H ),
					Pack( rot.OscillationPhase, 1f, 0 ) );
			case UnrealUvOscillation osc:
				var dimensions = host.GetTextureDimensions( pkg, info.DiffuseRef );
				return new( parent, new Vector4( (float)osc.U.Mode, (float)osc.V.Mode, 0, -2 ),
					new Vector4( osc.U.Rate, osc.V.Rate, osc.U.PivotTexels / dimensions.W, osc.V.PivotTexels / dimensions.H ),
					new Vector4( osc.U.Amplitude, osc.V.Amplitude, osc.U.Phase, osc.V.Phase ) );
			default:
				return parent;
		}

		static Vector4 Pack( URotator r, float scale, float w ) => new( r.Pitch * scale, r.Yaw * scale, r.Roll * scale, w );
	}

	/// <summary>
	/// Fast metadata-only check for whether a UE2 material resolves to AlphaBlend with ZWrite enabled,
	/// requiring a two-pass opaque-cutout + translucent split on meshes.
	/// </summary>
	public static bool NeedsZWriteSplit(
		UnrealEngine2Mount host,
		UnrealPackage contextPkg,
		UnrealObjectRef rootRef,
		bool forceTranslucent = false,
		bool forceModulated = false )
	{
		var blendMode = UnrealBlendMode.Opaque;
		bool hasExplicitBlend = false;
		bool zWrite = false;
		bool hasExplicitZWrite = false;
		var visited = new HashSet<string>( StringComparer.OrdinalIgnoreCase );

		void Walk( UnrealPackage pkgCtx, UnrealObjectRef nodeRef, int depth )
		{
			if ( nodeRef.IsNull || depth > MaxMaterialDepth )
				return;

			var owner = nodeRef.OwnerPackage ?? pkgCtx;
			string visitKey = $"{owner?.RelativePath ?? nodeRef.PackageName}|{nodeRef.PackageName}.{nodeRef.ObjectPath}";
			if ( !visited.Add( visitKey ) )
				return;

			if ( !host.TryResolveObject( owner, nodeRef, ".utx", out var pkg, out var exp, classPredicate: UnrealEngine2Mount.IsMaterialOrTextureClass ) )
				return;

			if ( exp.ClassName.Equals( "Cubemap", StringComparison.OrdinalIgnoreCase )
				|| exp.ClassName.Equals( "TexEnvMap", StringComparison.OrdinalIgnoreCase ) )
				return;

			if ( UnrealEngine2Mount.IsTextureClass( exp.ClassName ) )
			{
				var hdr = UnrealTexture.ReadTextureHeader( pkg, exp );
				if ( hdr.AlphaTexture && !hdr.Masked && !hasExplicitBlend )
				{
					blendMode = UnrealBlendMode.AlphaBlend;
					if ( !hasExplicitZWrite )
						zWrite = true;
				}
				return;
			}

			var info = UnrealTexture.ReadMaterial( pkg, exp );
			if ( info.HasExplicitBlendMode && !hasExplicitBlend )
			{
				blendMode = info.BlendMode;
				hasExplicitBlend = true;
			}
			if ( info.HasExplicitZWrite && !hasExplicitZWrite )
			{
				zWrite = info.ZWrite;
				hasExplicitZWrite = true;
			}

			if ( info.IsCombiner )
				return;

			if ( !info.DiffuseRef.IsNull )
				Walk( pkg, info.DiffuseRef, depth + 1 );
			else if ( !info.FallbackRef.IsNull )
				Walk( pkg, info.FallbackRef, depth + 1 );
		}

		Walk( contextPkg, rootRef, 0 );
		return zWrite && ApplyBspBlendFlags( blendMode, hasExplicitBlend, forceTranslucent, forceModulated ) == UnrealBlendMode.AlphaBlend;
	}

	public static Material BuildMaterial(
		UnrealEngine2Mount host,
		UnrealPackage contextPkg,
		UnrealObjectRef rootRef,
		string materialName,
		MaterialOverrides overrides = default )
	{
		var state = ResolveState( host, contextPkg, rootRef, overrides );
		return CreateMaterial( state, materialName, overrides, SplitPass.Single );
	}

	public static MaterialPasses BuildMaterialPasses(
		UnrealEngine2Mount host,
		UnrealPackage contextPkg,
		UnrealObjectRef rootRef,
		string materialName,
		MaterialOverrides overrides = default,
		Texture lightMapTexture = null )
	{
		var state = ResolveState( host, contextPkg, rootRef, overrides );
		if ( state.BlendMode == UnrealBlendMode.AlphaBlend && state.ZWrite )
		{
			var opaque = CreateMaterial( state, $"{materialName}/opaque", overrides, SplitPass.OpaqueCutout, lightMapTexture );
			if ( opaque == null )
				return null;

			if ( state.AlphaTest && state.AlphaRef.HasValue && state.AlphaRef.Value >= OpaqueSplitRef )
				return new MaterialPasses( opaque );

			var translucent = CreateMaterial( state, $"{materialName}/translucent", overrides, SplitPass.TranslucentRemainder, lightMapTexture );
			return new MaterialPasses( opaque, translucent );
		}

		var single = CreateMaterial( state, materialName, overrides, SplitPass.Single, lightMapTexture );
		return single != null ? new MaterialPasses( single ) : null;
	}

	static ResolvedMaterialState ResolveState(
		UnrealEngine2Mount host,
		UnrealPackage contextPkg,
		UnrealObjectRef rootRef,
		MaterialOverrides overrides )
	{
		var state = new ResolvedMaterialState
		{
			TwoSided = overrides.TwoSided,
			AlphaTest = overrides.Masked
		};

		var visited = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		ResolveNode( host, contextPkg, rootRef, 0, visited, state, null );
		var blendMode = ApplyBspBlendFlags( state.BlendMode, state.HasExplicitBlendMode, overrides.Translucent, overrides.Modulated );
		if ( blendMode != state.BlendMode )
		{
			state.BlendMode = blendMode;
			state.ZWrite = false;
		}
		return state;
	}

	static UnrealBlendMode ApplyBspBlendFlags( UnrealBlendMode blendMode, bool hasExplicitBlend, bool translucent, bool modulated )
	{
		if ( hasExplicitBlend && blendMode != UnrealBlendMode.Opaque ) return blendMode;
		if ( modulated ) return UnrealBlendMode.Modulate;
		if ( translucent ) return UnrealBlendMode.Additive;
		return blendMode;
	}

	static Material CreateMaterial(
		ResolvedMaterialState state,
		string materialName,
		MaterialOverrides overrides,
		SplitPass pass,
		Texture lightMapTexture = null )
	{
		bool allowBaked = !overrides.Unlit && state.ZTest
			&& state.BlendMode is not (UnrealBlendMode.Additive or UnrealBlendMode.Modulate or UnrealBlendMode.Darken or UnrealBlendMode.AlphaModulate);
		bool hasBakedLighting = allowBaked && (lightMapTexture != null || overrides.VertexLighting);
		bool needsLightProbe = !hasBakedLighting && !overrides.Unlit
			&& state.BlendMode is not (UnrealBlendMode.Additive or UnrealBlendMode.Modulate or UnrealBlendMode.Darken or UnrealBlendMode.AlphaModulate);

		var mat = CreateBaseMaterial( materialName, needsLightProbe );
		if ( mat == null )
			return null;

		// Keep authored sRGB tint values available to callers and decode RGB in the shader.
		mat.Set( "g_vTintColor", new Vector4( state.Tint.r, state.Tint.g, state.Tint.b, state.Tint.a ) );

		mat.Set( "g_flUnlit", overrides.Unlit ? 1f : 0f );
		mat.Set( "g_flAmbientGlow", Math.Clamp( overrides.AmbientGlow, 0f, 1f ) );

		mat.Set( "g_flHasOpacityMap", state.Opacity != null ? 1f : 0f );
		mat.Set( "g_flHasSelfIllum", state.SelfIllumination != null ? 1f : 0f );
		mat.Set( "g_flHasSelfIllumMask", state.SelfIlluminationMask != null ? 1f : 0f );

		if ( state.TwoSided )
			mat.SetFeature( "F_RENDER_BACKFACES", 1 );
		if ( !state.ZTest )
			mat.SetFeature( "F_NO_ZTEST", 1 );

		if ( allowBaked && lightMapTexture != null )
		{
			mat.SetFeature( "F_BAKED_LIGHTING", 1 );
			mat.Set( "g_tLightMap", lightMapTexture );
		}
		else if ( allowBaked && overrides.VertexLighting )
		{
			mat.SetFeature( "F_BAKED_LIGHTING", 2 );
		}

		if ( pass == SplitPass.OpaqueCutout )
		{
			// Pass 1: opaque depth-writing cutout for solid pixels (alpha >= OpaqueSplitCutoff)
			mat.SetFeature( "F_ALPHA_TEST", 1 );
			mat.Set( "g_flAlphaRef", MathF.Max( state.AlphaTest ? (state.AlphaRef ?? 0.5f) : 0f, OpaqueSplitRef ) );
		}
		else if ( pass == SplitPass.TranslucentRemainder )
		{
			// Pass 2: non-depth-writing alpha blend for semi-transparent pixels (alpha < OpaqueSplitCutoff)
			if ( state.AlphaTest )
			{
				mat.SetFeature( "F_ALPHA_TEST", 1 );
				mat.Set( "g_flAlphaRef", state.AlphaRef ?? 0.5f );
			}
			mat.SetFeature( "F_TRANSLUCENT", 1 );
			mat.Set( "g_flAlphaMax", OpaqueSplitCutoff );
		}
		else
		{
			// Preserve AlphaTest independently from blending (KF1 FinalBlend often combines both!)
			if ( state.AlphaTest || state.BlendMode == UnrealBlendMode.Invisible )
			{
				mat.SetFeature( "F_ALPHA_TEST", 1 );
				mat.Set( "g_flAlphaRef", state.BlendMode == UnrealBlendMode.Invisible ? 2f : state.AlphaRef ?? 0.5f );
			}

			if ( state.BlendMode is not (UnrealBlendMode.Opaque or UnrealBlendMode.Invisible) )
				mat.SetFeature( "F_TRANSLUCENT", 1 );
			if ( state.BlendMode == UnrealBlendMode.Additive )
				mat.SetFeature( "F_ADDITIVE_BLEND", 1 );
			else if ( state.BlendMode is UnrealBlendMode.Modulate or UnrealBlendMode.Darken or UnrealBlendMode.AlphaModulate )
				mat.SetFeature( "F_MODULATE_BLEND", state.BlendMode switch
				{
					UnrealBlendMode.Modulate => 1,
					UnrealBlendMode.Darken => 2,
					_ => 3
				} );
		}

		BindTextures( mat, state );
		return mat;
	}

	static void ResolveNode(
		UnrealEngine2Mount host,
		UnrealPackage contextPkg,
		UnrealObjectRef nodeRef,
		int depth,
		HashSet<string> visited,
		ResolvedMaterialState state,
		UvPath uv )
	{
		if ( nodeRef.IsNull || depth > MaxMaterialDepth )
			return;

		var owner = nodeRef.OwnerPackage ?? contextPkg;
		string visitKey = $"{owner?.RelativePath ?? nodeRef.PackageName}|{nodeRef.PackageName}.{nodeRef.ObjectPath}";
		if ( !visited.Add( visitKey ) )
			return;

		if ( !host.TryResolveObject( owner, nodeRef, ".utx", out var pkg, out var exp, classPredicate: UnrealEngine2Mount.IsMaterialOrTextureClass ) )
			return;

		if ( exp.ClassName.Equals( "Cubemap", StringComparison.OrdinalIgnoreCase )
			|| exp.ClassName.Equals( "TexEnvMap", StringComparison.OrdinalIgnoreCase ) )
		{
			// ResolveInput tracks the entire operand path, including this node.
			visited.Remove( visitKey );
			state.Diffuse ??= ResolveInput( host, owner, nodeRef, depth, visited, uv );
			return;
		}

		if ( UnrealEngine2Mount.IsTextureClass( exp.ClassName ) )
		{
			var hdr = UnrealTexture.ReadTextureHeader( pkg, exp );
			var input = ReadTextureInput( host, pkg, exp, hdr, uv );
			if ( input != null || exp.ClassName.Equals( "Texture", StringComparison.OrdinalIgnoreCase ) )
			{
				state.Diffuse ??= input;

				if ( hdr.TwoSided ) state.TwoSided = true;
				if ( hdr.Masked ) state.AlphaTest = true;

				// Direct bAlphaTexture (when no outer Shader/FinalBlend explicitly specified a blend mode; UE2 keeps ZWrite on)
				if ( hdr.AlphaTexture && !hdr.Masked && !state.HasExplicitBlendMode )
				{
					state.BlendMode = UnrealBlendMode.AlphaBlend;
					if ( !state.HasExplicitZWrite )
						state.ZWrite = true;
				}

				return;
			}
		}

		var info = UnrealTexture.ReadMaterial( pkg, exp );
		if ( info.TwoSided ) state.TwoSided = true;
		if ( info.AlphaTest )
		{
			state.AlphaTest = true;
			state.AlphaRef ??= info.AlphaRef / 255f;
		}

		if ( info.HasExplicitBlendMode && !state.HasExplicitBlendMode )
		{
			state.BlendMode = info.BlendMode;
			state.HasExplicitBlendMode = true;
		}

		if ( info.HasExplicitZWrite && !state.HasExplicitZWrite )
		{
			state.ZWrite = info.ZWrite;
			state.HasExplicitZWrite = true;
		}

		if ( info.HasExplicitZTest && !state.HasExplicitZTest )
		{
			state.ZTest = info.ZTest;
			state.HasExplicitZTest = true;
		}

		if ( info.FadeColor is { } fade )
		{
			var c1 = UnrealMath.FromUnrealColor( fade.Color1 );
			var c2 = UnrealMath.FromUnrealColor( fade.Color2 );
			state.Diffuse ??= new FadeColorInput(
				new Vector4( c1.r, c1.g, c1.b, c1.a ),
				new Vector4( c2.r, c2.g, c2.b, c2.a ),
				fade.Period, fade.Phase, fade.Sinusoidal );
			return;
		}

		if ( info.ConstantColor.HasValue )
		{
			var c = UnrealMath.FromUnrealColor( info.ConstantColor.Value );
			state.Tint = new Color( state.Tint.r * c.r, state.Tint.g * c.g, state.Tint.b * c.b, state.Tint.a * c.a );
		}

		uv = AppendUvTransform( host, pkg, info, uv );

		if ( info.Sequence is { } sequence )
		{
			var timeline = Timeline<ResolvedMaterialState>.Resolve( sequence, material =>
			{
				var frame = state with { };
				ResolveNode( host, pkg, material, depth + 1, new HashSet<string>( visited, visited.Comparer ), frame, uv );
				return frame;
			} );
			// Keep the normal material bindings and render state for frame zero (also used by previews).
			ResolveNode( host, pkg, sequence.Items[0].Material, depth + 1, visited, state, uv );
			state.Animation = timeline;
			return;
		}

		if ( info.IsCombiner )
		{
			state.Diffuse ??= ResolveCombiner( host, pkg, info, depth, visited, uv, UnrealEnvironmentSpace.None );
			if ( state.Diffuse == null && !info.FallbackRef.IsNull )
				ResolveNode( host, pkg, info.FallbackRef, depth + 1, visited, state, uv );
			return;
		}

		if ( state.Opacity == null )
			state.Opacity = ResolveInput( host, pkg, info.OpacityRef, depth + 1, visited, uv );

		if ( state.SelfIllumination == null )
			state.SelfIllumination = ResolveInput( host, pkg, info.SelfIlluminationRef, depth + 1, visited, uv );

		if ( state.SelfIlluminationMask == null )
			state.SelfIlluminationMask = ResolveInput( host, pkg, info.SelfIlluminationMaskRef, depth + 1, visited, uv );

		if ( state.Specular == null )
		{
			state.Specular = ResolveInput( host, pkg, info.SpecularRef, depth + 1, visited, uv );
			if ( state.Specular != null )
			{
				state.SpecularityMask = ResolveInput( host, pkg, info.SpecularityMaskRef, depth + 1, visited, uv );
				state.ModulateSpecular2X = info.ModulateSpecular2X;
			}
		}

		if ( !info.DiffuseRef.IsNull )
			ResolveNode( host, pkg, info.DiffuseRef, depth + 1, visited, state, uv );

		if ( state.Diffuse == null && !info.FallbackRef.IsNull )
			ResolveNode( host, pkg, info.FallbackRef, depth + 1, visited, state, uv );
	}

	static MaterialInput ReadTextureInput( UnrealEngine2Mount host, UnrealPackage pkg, UnrealExport exp, UnrealTextureHeader header,
		UvPath uv, UnrealEnvironmentSpace space = UnrealEnvironmentSpace.None )
	{
		TextureInput Frame( UnrealPackage framePackage, UnrealExport frameExport, UnrealTextureHeader frame )
		{
			var tex = host.GetOrCreateTexture( framePackage, framePackage.ResolveRef( frameExport.Index + 1 ) );
			int clampMode = (frame.UClamp ? 1 : 0) | (frame.VClamp ? 2 : 0);
			return tex != null ? new TextureInput( tex, clampMode, uv, space ) : null;
		}

		var first = Frame( pkg, exp, header );
		if ( first == null || header.AnimNext == 0 || !Graphics.IsAvailable )
			return first;

		var frames = new List<MaterialInput> { first };
		var seen = new Dictionary<(UnrealPackage, UnrealExport), int> { [(pkg, exp)] = 0 };
		int loopStart = 0;
		var next = pkg.ResolveRef( header.AnimNext );
		while ( !next.IsNull && frames.Count < MaxFlipbookFrames )
		{
			if ( !host.TryResolveObject( next.OwnerPackage ?? pkg, next, ".utx", out var framePackage, out var frameExport, classPredicate: UnrealEngine2Mount.IsTextureClass ) )
				break;
			if ( seen.TryGetValue( (framePackage, frameExport), out int repeated ) )
			{
				loopStart = repeated;
				break;
			}

			var frameHeader = UnrealTexture.ReadTextureHeader( framePackage, frameExport );
			var frame = Frame( framePackage, frameExport, frameHeader );
			if ( frame == null ) break;
			seen.Add( (framePackage, frameExport), frames.Count );
			frames.Add( frame );
			next = framePackage.ResolveRef( frameHeader.AnimNext );
		}

		if ( frames.Count == 1 ) return first;
		// UTexture::Tick advances at MaxFrameRate. Zero advances once per native update.
		float rate = float.IsFinite( header.MaxFrameRate ) && header.MaxFrameRate != 0f
			? Math.Clamp( header.MaxFrameRate, 0.1f, 100f ) : 60f;
		var items = Enumerable.Repeat( new UnrealSequenceItem( default, 1f / rate, false ), frames.Count ).ToArray();
		return new AnimationInput( new( new UnrealMaterialSequence( items, true, false ), frames.ToArray(), loopStart ) );
	}

	static MaterialInput ResolveInput( UnrealEngine2Mount host, UnrealPackage contextPkg, UnrealObjectRef nodeRef, int depth,
		HashSet<string> visited, UvPath uv, UnrealEnvironmentSpace space = UnrealEnvironmentSpace.None )
	{
		if ( nodeRef.IsNull || depth > MaxMaterialDepth )
			return null;

		var owner = nodeRef.OwnerPackage ?? contextPkg;
		string visitKey = $"{owner?.RelativePath ?? nodeRef.PackageName}|{nodeRef.PackageName}.{nodeRef.ObjectPath}";
		if ( !visited.Add( visitKey ) )
			return null;

		try
		{
			if ( !host.TryResolveObject( owner, nodeRef, ".utx", out var pkg, out var exp, classPredicate: UnrealEngine2Mount.IsMaterialOrTextureClass ) )
				return null;

			if ( UnrealEngine2Mount.IsTextureClass( exp.ClassName ) )
			{
				var texInput = ReadTextureInput( host, pkg, exp, UnrealTexture.ReadTextureHeader( pkg, exp ), uv, space );
				if ( texInput != null || exp.ClassName.Equals( "Texture", StringComparison.OrdinalIgnoreCase ) )
					return texInput;
			}
			if ( exp.ClassName.Equals( "Cubemap", StringComparison.OrdinalIgnoreCase ) )
			{
				if ( !Graphics.IsAvailable ) return null;
				var cube = host.GetOrCreateCubemap( pkg, exp, name => TextureLoader.BuildCubemap( host, pkg, exp, name ) );
				return cube != null ? new CubemapInput( cube, space == UnrealEnvironmentSpace.None ? UnrealEnvironmentSpace.World : space, uv ) : null;
			}

			var info = UnrealTexture.ReadMaterial( pkg, exp );
			if ( info.FadeColor is { } fade )
			{
				var c1 = UnrealMath.FromUnrealColor( fade.Color1 );
				var c2 = UnrealMath.FromUnrealColor( fade.Color2 );
				return new FadeColorInput(
					new Vector4( c1.r, c1.g, c1.b, c1.a ),
					new Vector4( c2.r, c2.g, c2.b, c2.a ),
					fade.Period, fade.Phase, fade.Sinusoidal );
			}
			if ( (exp.ClassName.Equals( "ConstantColor", StringComparison.OrdinalIgnoreCase )
				|| exp.ClassName.Equals( "FadeColor", StringComparison.OrdinalIgnoreCase ))
				&& info.ConstantColor is { } color )
				return new TextureInput( host.GetConstantTexture( color ), 0, null );

			uv = AppendUvTransform( host, pkg, info, uv );
			if ( info.EnvironmentSpace != UnrealEnvironmentSpace.None ) space = info.EnvironmentSpace;
			MaterialInput Resolve( UnrealObjectRef reference ) => ResolveInput( host, pkg, reference, depth + 1, visited, uv, space );

			if ( info.Sequence is { } sequence )
				return new AnimationInput( Timeline<MaterialInput>.Resolve( sequence, Resolve ) );
			if ( info.IsCombiner )
				return ResolveCombiner( host, pkg, info, depth, visited, uv, space ) ?? Resolve( info.FallbackRef );

			var input = Resolve( info.DiffuseRef ) ?? Resolve( info.FallbackRef );
			var opacity = Resolve( info.OpacityRef );
			if ( input == null && opacity == null ) return null;
			if ( opacity != null || info.ConstantColor.HasValue )
			{
				var tint = info.ConstantColor is { } tintColor ? UnrealMath.FromUnrealColor( tintColor ) : Color.White;
				return new ColorInput( input, opacity, new Vector4( tint.r, tint.g, tint.b, tint.a ) );
			}
			return input;
		}
		finally
		{
			visited.Remove( visitKey );
		}
	}

	static MaterialInput ResolveCombiner( UnrealEngine2Mount host, UnrealPackage pkg, UnrealMaterialInfo info, int depth,
		HashSet<string> visited, UvPath uv, UnrealEnvironmentSpace space )
	{
		MaterialInput Child( UnrealObjectRef reference ) => ResolveInput( host, pkg, reference, depth + 1, visited, uv, space );
		var first = Child( info.DiffuseRef );
		var second = Child( info.SecondaryRef );
		var mask = Child( info.OpacityRef );
		bool needsBoth = info.CombineOp is UnrealCombineColorOp.Multiply or UnrealCombineColorOp.Add
			or UnrealCombineColorOp.Subtract or UnrealCombineColorOp.AlphaBlendWithMask or UnrealCombineColorOp.AddWithMaskModulation;
		if ( needsBoth && (first == null || second == null) )
			return first ?? second;
		if ( info.CombineOp == UnrealCombineColorOp.UseMask && mask == null )
			return first ?? second;
		if ( first == null && second == null && mask == null )
			return null;

		// In UE2's fixed-function pipeline, Stage 0 loads Material1 into CURRENT (including alpha),
		// so a Combiner with Mask == None falls back to Material1's alpha rather than opaque white.
		mask ??= first;

		return new CombinerInput( first, second, mask,
			new Vector4( (float)info.CombineOp, (float)info.AlphaOp, info.InvertMask ? 1f : 0f, info.ColorScale ) );
	}
}

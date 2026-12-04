using System;
using System.Collections.Generic;
using System.Linq;

namespace UnrealEngine2.Unreal;

public enum UnrealTextureFormat : byte
{
	P8 = 0,
	RGBA7 = 1,
	RGB16 = 2,
	DXT1 = 3,
	RGB8 = 4,
	RGBA8 = 5, // BGRA8888 in UE2
	DXT3 = 7,
	DXT5 = 8,
	L8 = 9,
	G16 = 10,
	RRRGGGBBB = 11
}

public sealed class UnrealMipmap
{
	public int Width { get; init; }
	public int Height { get; init; }
	public byte UBits { get; init; }
	public byte VBits { get; init; }
	public byte[] Data { get; init; }
}

public sealed class UnrealTextureHeader
{
	public UnrealTextureFormat Format { get; init; }
	public int Width { get; init; }
	public int Height { get; init; }
	public bool AlphaTexture { get; init; }
	public bool Masked { get; init; }
	public bool TwoSided { get; init; }
	public bool UClamp { get; init; }
	public bool VClamp { get; init; }
	public int PaletteRef { get; init; }
	public int AnimNext { get; init; }
	public float MaxFrameRate { get; init; }
}

public sealed class UnrealTextureData
{
	public UnrealTextureFormat Format { get; init; }
	public int Width { get; init; }
	public int Height { get; init; }
	public bool AlphaTexture { get; init; }
	public bool Masked { get; init; }
	public bool TwoSided { get; init; }
	public bool UClamp { get; init; }
	public bool VClamp { get; init; }
	public UColor[] Palette { get; init; }
	public List<UnrealMipmap> Mips { get; init; } = new();
}

/// <summary>
/// Unified blend classification mapped accurately from KF1 Shader.EOutputBlending and FinalBlend.EFrameBufferBlending.
/// </summary>
public enum UnrealBlendMode : byte
{
	Opaque = 0,
	AlphaBlend = 1,
	Additive = 2,
	Modulate = 3,
	Invisible = 4,
	Darken = 5,
	AlphaModulate = 6
}

public enum UnrealCombineColorOp : byte
{
	UseMaterial1 = 0,
	UseMaterial2 = 1,
	Multiply = 2,
	Add = 3,
	Subtract = 4,
	AlphaBlendWithMask = 5,
	AddWithMaskModulation = 6,
	UseMask = 7
}

public enum UnrealCombineAlphaOp : byte
{
	UseMask = 0,
	Multiply = 1,
	Add = 2,
	UseAlpha1 = 3,
	UseAlpha2 = 4
}

public enum UnrealTexRotationType : byte
{
	Fixed, Constant, Oscillating
}

public abstract record UnrealUvTransform;
public sealed record UnrealUvScale( float U, float V, float OffsetU, float OffsetV ) : UnrealUvTransform;
public sealed record UnrealUvPan( float RateU, float RateV ) : UnrealUvTransform;
public sealed record UnrealUvRotation( UnrealTexRotationType Mode, URotator Rotation, URotator OscillationRate,
	URotator OscillationAmplitude, URotator OscillationPhase, float PivotUTexels, float PivotVTexels ) : UnrealUvTransform;
public enum UnrealTexOscillationType : byte
{
	Pan, Stretch, StretchRepeat, Jitter
}

public readonly record struct UnrealOscillationAxis( UnrealTexOscillationType Mode, float Rate, float Amplitude, float Phase, float PivotTexels );
public sealed record UnrealUvOscillation( UnrealOscillationAxis U, UnrealOscillationAxis V ) : UnrealUvTransform;

public enum UnrealEnvironmentSpace : byte
{
	None, World, Camera
}

public readonly record struct UnrealSequenceItem( UnrealObjectRef Material, float Duration, bool Fade );
public sealed record UnrealMaterialSequence( UnrealSequenceItem[] Items, bool Loop, bool Paused );
public sealed record UnrealFadeColor( UColor Color1, UColor Color2, float Period, float Phase, bool Sinusoidal );

public sealed class UnrealMaterialInfo
{
	public UnrealMaterialSequence Sequence { get; init; }
	public UnrealFadeColor FadeColor { get; init; }
	public string ClassName { get; init; }
	public UnrealObjectRef DiffuseRef { get; init; }
	public UnrealObjectRef SecondaryRef { get; init; }
	public UnrealObjectRef OpacityRef { get; init; }
	public UnrealObjectRef SelfIlluminationRef { get; init; }
	public UnrealObjectRef SelfIlluminationMaskRef { get; init; }
	public UnrealObjectRef SpecularRef { get; init; }
	public UnrealObjectRef SpecularityMaskRef { get; init; }
	public bool ModulateSpecular2X { get; init; }
	public UnrealEnvironmentSpace EnvironmentSpace { get; init; }
	public UnrealObjectRef FallbackRef { get; init; }
	public UnrealBlendMode BlendMode { get; init; }
	public bool HasExplicitBlendMode { get; init; }
	public bool TwoSided { get; init; }
	public bool AlphaTest { get; init; }
	public byte AlphaRef { get; init; } = 128;
	public bool ZWrite { get; init; }
	public bool HasExplicitZWrite { get; init; }
	public bool ZTest { get; init; } = true;
	public bool HasExplicitZTest { get; init; }
	public UColor? ConstantColor { get; init; }

	// Combiner fields
	public bool IsCombiner { get; init; }
	public UnrealCombineColorOp CombineOp { get; init; }
	public UnrealCombineAlphaOp AlphaOp { get; init; }
	public bool InvertMask { get; init; }
	public float ColorScale { get; init; } = 1f;

	// TexModifier UV transform
	public UnrealUvTransform UvTransform { get; init; }
}

/// <summary>
/// Parses UE2/UE2.5 Texture, Palette, and Material tree exports (Shader, FinalBlend, Combiner, TexModifier, etc.).
/// </summary>
public static class UnrealTexture
{
	/// <summary>
	/// Fast metadata-only read of a Texture export's properties (width, height, format, clamp, alpha/masked/twosided)
	/// without reading or allocating mipmap pixel data.
	/// </summary>
	public static UnrealTextureHeader ReadTextureHeader( UnrealPackage pkg, UnrealExport export )
	{
		// Texture properties are typically < 512 bytes; cap initial slice read at 4 KB for on-demand packages
		var r = pkg.CreateExportReader( export, maxBytes: 4096 );
		var props = pkg.ReadObjectHeader( r, export );
		return ParseTextureHeader( props );
	}

	static UnrealTextureHeader ParseTextureHeader( List<UnrealProperty> props )
	{
		return new UnrealTextureHeader
		{
			Format = (UnrealTextureFormat)props.GetInt( "Format", (int)UnrealTextureFormat.P8 ),
			Width = props.GetInt( "USize", 0 ),
			Height = props.GetInt( "VSize", 0 ),
			AlphaTexture = props.GetBool( "bAlphaTexture" ),
			Masked = props.GetBool( "bMasked" ),
			TwoSided = props.GetBool( "bTwoSided" ),
			UClamp = props.GetInt( "UClampMode" ) == 1,
			VClamp = props.GetInt( "VClampMode" ) == 1,
			PaletteRef = props.GetInt( "Palette" ),
			AnimNext = props.GetInt( "AnimNext" ),
			MaxFrameRate = props.GetFloat( "MaxFrameRate" )
		};
	}

	public static UnrealTextureData ReadTexture( UnrealPackage pkg, UnrealExport export )
	{
		var r = pkg.CreateExportReader( export );
		var props = pkg.ReadObjectHeader( r, export );
		var hdr = ParseTextureHeader( props );

		UColor[] palette = null;
		if ( hdr.PaletteRef > 0 )
		{
			var palRef = pkg.ResolveRef( hdr.PaletteRef );
			if ( palRef.IsLocal && palRef.LocalExport != null )
				palette = ReadPalette( pkg, palRef.LocalExport );
		}

		var mips = new List<UnrealMipmap>();

		if ( r.Remaining > 0 )
		{
			int mipCount = r.ReadCompactIndex();
			if ( mipCount > 0 && mipCount <= 16 )
			{
				for ( int i = 0; i < mipCount && r.Remaining > 0; i++ )
				{
					_ = r.ReadLazySkipOffset();
					int dataLen = r.ReadCompactIndex();
					if ( r.Remaining < 10 || dataLen < 0 || dataLen > r.Remaining - 10 )
						break;

					byte[] data = dataLen > 0 ? r.ReadBytes( dataLen ) : Array.Empty<byte>();
					int mipW = r.ReadInt32();
					int mipH = r.ReadInt32();
					byte uBits = r.ReadByte();
					byte vBits = r.ReadByte();

					if ( IsPlausibleMip( hdr.Format, mipW, mipH, data.Length ) )
					{
						mips.Add( new UnrealMipmap
						{
							Width = mipW,
							Height = mipH,
							UBits = uBits,
							VBits = vBits,
							Data = data
						} );
					}
				}
			}
		}

		int width = hdr.Width;
		int height = hdr.Height;
		if ( mips.Count > 0 && (width <= 0 || height <= 0) )
		{
			width = mips[0].Width;
			height = mips[0].Height;
		}

		return new UnrealTextureData
		{
			Format = hdr.Format,
			Width = width,
			Height = height,
			AlphaTexture = hdr.AlphaTexture,
			Masked = hdr.Masked,
			TwoSided = hdr.TwoSided,
			UClamp = hdr.UClamp,
			VClamp = hdr.VClamp,
			Palette = palette,
			Mips = mips
		};
	}

	// The largest side the engine accepts for a texture.
	const int MaxMipSide = 16384;

	// A malformed header must not size a decode buffer. Check the stored byte length per format.
	public static bool IsPlausibleMip( UnrealTextureFormat format, int width, int height, int dataLength )
	{
		if ( dataLength <= 0 || width <= 0 || height <= 0 || width > MaxMipSide || height > MaxMipSide )
			return false;

		long required = ExpectedMipBytes( format, width, height );
		return required > 0 && dataLength >= required;
	}

	internal static long ExpectedMipBytes( UnrealTextureFormat format, int width, int height )
	{
		long pixels = (long)width * height;
		return format switch
		{
			UnrealTextureFormat.DXT1 => (long)Math.Max( 1, (width + 3) >> 2 ) * Math.Max( 1, (height + 3) >> 2 ) * 8L,
			UnrealTextureFormat.DXT3 or UnrealTextureFormat.DXT5 => (long)Math.Max( 1, (width + 3) >> 2 ) * Math.Max( 1, (height + 3) >> 2 ) * 16L,
			UnrealTextureFormat.RGBA8 => pixels * 4L,
			UnrealTextureFormat.RGB8 => pixels * 3L,
			UnrealTextureFormat.RGB16 or UnrealTextureFormat.G16 => pixels * 2L,
			UnrealTextureFormat.P8 or UnrealTextureFormat.L8 or UnrealTextureFormat.RGBA7 => pixels,
			_ => pixels
		};
	}

	/// <summary>
	/// Reads fallback material/texture reference for procedural textures (ScriptedTexture, WetTexture, WaveTexture, IceTexture)
	/// that carry no static mipmap payload.
	/// </summary>
	public static UnrealObjectRef ReadProceduralSourceRef( UnrealPackage pkg, UnrealExport export )
	{
		var r = pkg.CreateExportReader( export, maxBytes: 4096 );
		var props = pkg.ReadObjectHeader( r, export );
		var src = props.Find( "SourceTexture" );
		if ( src != null && src.IntValue != 0 )
		{
			var resolved = pkg.ResolveRef( src.IntValue );
			if ( !resolved.IsNull ) return resolved;
		}
		var fb = props.Find( "FallbackMaterial" );
		if ( fb != null && fb.IntValue != 0 )
			return pkg.ResolveRef( fb.IntValue );
		return default;
	}

	public static UColor[] ReadPalette( UnrealPackage pkg, UnrealExport export )
	{
		var r = pkg.CreateExportReader( export );
		_ = pkg.ReadObjectHeader( r, export );

		if ( r.Remaining <= 0 ) return null;

		int count = r.ReadCheckedCount( 4, 1024 );
		if ( count <= 0 ) return null;

		var colors = new UColor[count];
		for ( int i = 0; i < count; i++ )
			colors[i] = r.ReadRgbaColor();
		return colors;
	}

	public static UnrealMaterialInfo ReadMaterial( UnrealPackage pkg, UnrealExport export )
	{
		var r = pkg.CreateExportReader( export );
		var props = pkg.ReadObjectHeader( r, export );

		UnrealObjectRef RefOf( string propName ) => pkg.ResolveRef( props.GetInt( propName ) );

		string cls = export.ClassName;
		var fallback = RefOf( "FallbackMaterial" );

		// KF1 Shader.uc:
		// EOutputBlending: 0=OB_Normal, 1=OB_Masked, 2=OB_Modulate, 3=OB_Translucent, 4=OB_Invisible, 5=OB_Brighten, 6=OB_Darken
		if ( cls.Equals( "Shader", StringComparison.OrdinalIgnoreCase ) )
		{
			int ob = props.GetInt( "OutputBlending", 0 );
			var blend = ob switch
			{
				2 => UnrealBlendMode.Modulate,
				3 => UnrealBlendMode.Additive, // OB_Translucent is additive in UE2
				4 => UnrealBlendMode.Invisible,
				5 => UnrealBlendMode.Additive, // OB_Brighten
				6 => UnrealBlendMode.Darken,
				_ => UnrealBlendMode.Opaque
			};

			bool alphaTest = ob == 1; // OB_Masked
			var opacityRef = RefOf( "Opacity" );

			// If Shader has an explicit Opacity map with OB_Normal, enable alpha blending (UE2 keeps ZWrite on)
			bool alphaBlend = ob == 0 && !opacityRef.IsNull;
			if ( alphaBlend )
				blend = UnrealBlendMode.AlphaBlend;

			return new UnrealMaterialInfo
			{
				ClassName = cls,
				DiffuseRef = RefOf( "Diffuse" ),
				OpacityRef = opacityRef,
				SelfIlluminationRef = RefOf( "SelfIllumination" ),
				SelfIlluminationMaskRef = RefOf( "SelfIlluminationMask" ),
				SpecularRef = RefOf( "Specular" ),
				SpecularityMaskRef = RefOf( "SpecularityMask" ),
				ModulateSpecular2X = props.GetBool( "ModulateSpecular2X" ),
				FallbackRef = fallback,
				BlendMode = blend,
				HasExplicitBlendMode = true,
				TwoSided = props.GetBool( "TwoSided" ),
				AlphaTest = alphaTest,
				AlphaRef = 128,
				ZWrite = alphaBlend,
				HasExplicitZWrite = true
			};
		}

		// KF1 FinalBlend.uc:
		// EFrameBufferBlending: 0=FB_Overwrite, 1=FB_Modulate, 2=FB_AlphaBlend, 3=FB_AlphaModulate, 4=FB_Translucent, 5=FB_Darken, 6=FB_Brighten, 7=FB_Invisible
		if ( cls.Equals( "FinalBlend", StringComparison.OrdinalIgnoreCase ) )
		{
			int fb = props.GetInt( "FrameBufferBlending", 0 );
			var blend = fb switch
			{
				1 => UnrealBlendMode.Modulate,
				2 => UnrealBlendMode.AlphaBlend,
				3 => UnrealBlendMode.AlphaModulate,
				4 => UnrealBlendMode.Additive, // FB_Translucent is additive in UE2
				5 => UnrealBlendMode.Darken,
				6 => UnrealBlendMode.Additive, // FB_Brighten
				7 => UnrealBlendMode.Invisible,
				_ => UnrealBlendMode.Opaque
			};

			return new UnrealMaterialInfo
			{
				ClassName = cls,
				DiffuseRef = RefOf( "Material" ),
				FallbackRef = fallback,
				BlendMode = blend,
				HasExplicitBlendMode = true,
				TwoSided = props.GetBool( "TwoSided" ),
				AlphaTest = props.GetBool( "AlphaTest" ),
				AlphaRef = (byte)props.GetInt( "AlphaRef", 0 ),
				ZWrite = props.GetBool( "ZWrite", fallback: true ),
				HasExplicitZWrite = true,
				ZTest = props.GetBool( "ZTest", fallback: true ),
				HasExplicitZTest = true
			};
		}

		// KF1 Combiner.uc
		if ( cls.Equals( "Combiner", StringComparison.OrdinalIgnoreCase ) )
		{
			var colorOp = (UnrealCombineColorOp)props.GetInt( "CombineOperation", 0 );
			var alphaOp = (UnrealCombineAlphaOp)props.GetInt( "AlphaOperation", 0 );
			float scale = props.GetBool( "Modulate4X" ) ? 4f : (props.GetBool( "Modulate2X" ) ? 2f : 1f);

			return new UnrealMaterialInfo
			{
				ClassName = cls,
				IsCombiner = true,
				DiffuseRef = RefOf( "Material1" ),
				SecondaryRef = RefOf( "Material2" ),
				OpacityRef = RefOf( "Mask" ),
				FallbackRef = fallback,
				CombineOp = colorOp,
				AlphaOp = alphaOp,
				InvertMask = props.GetBool( "InvertMask" ),
				ColorScale = scale
			};
		}

		if ( cls.Equals( "ConstantColor", StringComparison.OrdinalIgnoreCase ) )
		{
			var c = props.Find( "Color" );
			return new UnrealMaterialInfo
			{
				ClassName = cls,
				ConstantColor = c?.ColorValue ?? default( UColor ),
				FallbackRef = fallback
			};
		}

		if ( cls.Equals( "ColorModifier", StringComparison.OrdinalIgnoreCase ) )
		{
			var c = props.Find( "Color" );
			bool alphaBlend = props.GetBool( "AlphaBlend", true );
			return new UnrealMaterialInfo
			{
				ClassName = cls,
				DiffuseRef = RefOf( "Material" ),
				ConstantColor = c?.ColorValue ?? new UColor( 255, 255, 255, 255 ),
				TwoSided = props.GetBool( "RenderTwoSided", true ),
				BlendMode = alphaBlend ? UnrealBlendMode.AlphaBlend : UnrealBlendMode.Opaque,
				HasExplicitBlendMode = alphaBlend,
				FallbackRef = fallback
			};
		}

		if ( cls.Equals( "TexScaler", StringComparison.OrdinalIgnoreCase ) )
		{
			float us = props.GetFloat( "UScale", 1f );
			float vs = props.GetFloat( "VScale", 1f );
			float uo = props.GetFloat( "UOffset", 0f );
			float vo = props.GetFloat( "VOffset", 0f );
			return new UnrealMaterialInfo
			{
				ClassName = cls,
				DiffuseRef = RefOf( "Material" ),
				FallbackRef = fallback,
				UvTransform = new UnrealUvScale( us, vs, uo, vo )
			};
		}

		if ( cls.Equals( "TexRotator", StringComparison.OrdinalIgnoreCase ) )
		{
			var mode = (UnrealTexRotationType)props.GetInt( "TexRotationType" );
			return new UnrealMaterialInfo
			{
				ClassName = cls,
				DiffuseRef = RefOf( "Material" ),
				FallbackRef = fallback,
				UvTransform = new UnrealUvRotation( mode, props.GetRotator( "Rotation" ), props.GetRotator( "OscillationRate" ),
					props.GetRotator( "OscillationAmplitude" ), props.GetRotator( "OscillationPhase" ),
					props.GetFloat( "UOffset" ), props.GetFloat( "VOffset" ) )
			};
		}

		if ( cls.Equals( "TexPanner", StringComparison.OrdinalIgnoreCase )
			|| cls.Equals( "VariableTexPanner", StringComparison.OrdinalIgnoreCase ) )
		{
			var dir = props.GetRotator( "PanDirection" );
			float rate = props.GetFloat( "PanRate", 0.1f );
			float ang = dir.Yaw * ((MathF.PI * 2f) / 65536f);
			return new UnrealMaterialInfo
			{
				ClassName = cls,
				DiffuseRef = RefOf( "Material" ),
				FallbackRef = fallback,
				UvTransform = new UnrealUvPan( MathF.Cos( ang ) * rate, MathF.Sin( ang ) * rate )
			};
		}

		if ( cls.Equals( "TexOscillator", StringComparison.OrdinalIgnoreCase ) )
		{
			UnrealOscillationAxis Axis( string name ) => new(
				(UnrealTexOscillationType)props.GetInt( name + "OscillationType" ),
				props.GetFloat( name + "OscillationRate", 1f ), props.GetFloat( name + "OscillationAmplitude", 0.1f ),
				props.GetFloat( name + "OscillationPhase" ), props.GetFloat( name + "Offset" ) );

			return new UnrealMaterialInfo
			{
				ClassName = cls,
				DiffuseRef = RefOf( "Material" ),
				FallbackRef = fallback,
				UvTransform = new UnrealUvOscillation( Axis( "U" ), Axis( "V" ) )
			};
		}

		if ( cls.Equals( "TexEnvMap", StringComparison.OrdinalIgnoreCase ) )
		{
			return new UnrealMaterialInfo
			{
				ClassName = cls,
				DiffuseRef = RefOf( "Material" ),
				FallbackRef = fallback,
				EnvironmentSpace = props.GetInt( "EnvMapType", 1 ) == 0 ? UnrealEnvironmentSpace.World : UnrealEnvironmentSpace.Camera
			};
		}

		// TexCoordSource, OpacityModifier, MaterialSwitch, MaterialSequence, FadeColor, procedural textures, etc.
		var inner = RefOf( "Material" );
		if ( inner.IsNull ) inner = RefOf( "Diffuse" );
		if ( inner.IsNull ) inner = RefOf( "SourceTexture" );
		bool materialSwitch = cls.Equals( "MaterialSwitch", StringComparison.OrdinalIgnoreCase );
		if ( inner.IsNull || materialSwitch )
		{
			var mats = props.Find( "Materials" );
			if ( mats != null )
			{
				var arr = UnrealProperties.ReadObjectRefArray( mats, r );
				if ( arr.Length > 0 )
				{
					int current = materialSwitch ? props.GetInt( "Current", 0 ) : 0;
					inner = pkg.ResolveRef( arr[Math.Clamp( current, 0, arr.Length - 1 )] );
				}
			}
		}
		UnrealMaterialSequence sequence = null;
		if ( cls.Equals( "MaterialSequence", StringComparison.OrdinalIgnoreCase ) )
		{
			var items = UnrealProperties.ReadStructArray( props.Find( "SequenceItems" ), r, pkg )
				.Select( item => new UnrealSequenceItem( pkg.ResolveRef( item.GetInt( "Material" ) ),
					MathF.Max( 0, item.GetFloat( "Time" ) ), item.GetInt( "Action" ) == 1 ) ).ToArray();
			if ( items.Length > 0 )
			{
				sequence = new( items, props.GetBool( "Loop", true ), props.GetBool( "Paused" ) );
				inner = items[0].Material; // representative frame for thumbnails and texture dimensions
			}
		}

		UnrealFadeColor fadeColor = null;
		UColor? constantColor = null;
		if ( cls.Equals( "FadeColor", StringComparison.OrdinalIgnoreCase ) )
		{
			var c1 = props.Find( "Color1" )?.ColorValue ?? default;
			var c2 = props.Find( "Color2" )?.ColorValue ?? default;
			float period = props.GetFloat( "FadePeriod", 0f );
			float phase = props.GetFloat( "FadePhase", 0f );
			bool sinusoidal = props.GetInt( "ColorFadeType", 0 ) == 1;
			if ( float.IsFinite( period ) && period > 0.0001f )
				fadeColor = new UnrealFadeColor( c1, c2, period, float.IsFinite( phase ) ? phase : 0f, sinusoidal );
			else
				constantColor = (props.Find( "Color1" ) ?? props.Find( "Color2" ))?.ColorValue ?? new UColor( 255, 255, 255, 255 );
		}

		return new UnrealMaterialInfo
		{
			ClassName = cls,
			DiffuseRef = inner,
			OpacityRef = cls.Equals( "OpacityModifier", StringComparison.OrdinalIgnoreCase ) ? RefOf( "Opacity" ) : default,
			ConstantColor = constantColor,
			FadeColor = fadeColor,
			Sequence = sequence,
			FallbackRef = fallback,
			TwoSided = props.GetBool( "TwoSided" ) || props.GetBool( "bTwoSided" ),
			AlphaTest = props.GetBool( "bMasked" )
		};
	}

	public static UnrealObjectRef[] ReadCubemapFaces( UnrealPackage pkg, UnrealExport export )
	{
		var r = pkg.CreateExportReader( export, maxBytes: 4096 );
		var props = pkg.ReadObjectHeader( r, export );
		return Enumerable.Range( 0, 6 ).Select( face => pkg.ResolveRef( props.Find( "Faces", face )?.IntValue ?? 0 ) ).ToArray();
	}

	/// <summary>
	/// Converts an uncompressed UE2 mipmap (BGRA8, P8, L8, G16, RGB8) into RGBA8888.
	/// Returns null for DXT formats which are uploaded directly.
	/// </summary>
	public static byte[] DecodeToRgba8( UnrealTextureData tex, UnrealMipmap mip )
	{
		if ( !IsPlausibleMip( tex.Format, mip.Width, mip.Height, mip.Data?.Length ?? 0 ) )
			return null;

		int pixelCount = mip.Width * mip.Height;
		switch ( tex.Format )
		{
			case UnrealTextureFormat.RGBA8:
			{
				var dst = new byte[pixelCount * 4];
				int len = Math.Min( pixelCount * 4, mip.Data.Length );
				for ( int i = 0; i + 3 < len; i += 4 )
				{
					dst[i + 0] = mip.Data[i + 2];
					dst[i + 1] = mip.Data[i + 1];
					dst[i + 2] = mip.Data[i + 0];
					dst[i + 3] = mip.Data[i + 3];
				}
				return dst;
			}

			case UnrealTextureFormat.P8:
			{
				var dst = new byte[pixelCount * 4];
				var pal = tex.Palette;
				int len = Math.Min( pixelCount, mip.Data.Length );
				for ( int i = 0; i < len; i++ )
				{
					byte idx = mip.Data[i];
					int d = i * 4;
					if ( pal != null && idx < pal.Length )
					{
						var c = pal[idx];
						dst[d + 0] = c.R;
						dst[d + 1] = c.G;
						dst[d + 2] = c.B;
						dst[d + 3] = (tex.Masked && idx == 0) ? (byte)0 : c.A;
					}
					else
					{
						dst[d + 0] = idx;
						dst[d + 1] = idx;
						dst[d + 2] = idx;
						dst[d + 3] = 255;
					}
				}
				return dst;
			}

			case UnrealTextureFormat.L8:
			{
				var dst = new byte[pixelCount * 4];
				int len = Math.Min( pixelCount, mip.Data.Length );
				for ( int i = 0; i < len; i++ )
				{
					byte v = mip.Data[i];
					int d = i * 4;
					dst[d + 0] = v;
					dst[d + 1] = v;
					dst[d + 2] = v;
					dst[d + 3] = 255;
				}
				return dst;
			}

			case UnrealTextureFormat.G16:
			{
				var dst = new byte[pixelCount * 4];
				int len = Math.Min( pixelCount, mip.Data.Length / 2 );
				for ( int i = 0; i < len; i++ )
				{
					byte v = mip.Data[i * 2 + 1];
					int d = i * 4;
					dst[d + 0] = v;
					dst[d + 1] = v;
					dst[d + 2] = v;
					dst[d + 3] = 255;
				}
				return dst;
			}

			case UnrealTextureFormat.RGB8:
			{
				var dst = new byte[pixelCount * 4];
				int len = Math.Min( pixelCount, mip.Data.Length / 3 );
				for ( int i = 0; i < len; i++ )
				{
					int s = i * 3;
					int d = i * 4;
					dst[d + 0] = mip.Data[s + 2];
					dst[d + 1] = mip.Data[s + 1];
					dst[d + 2] = mip.Data[s + 0];
					dst[d + 3] = 255;
				}
				return dst;
			}

			default:
				return null;
		}
	}
}

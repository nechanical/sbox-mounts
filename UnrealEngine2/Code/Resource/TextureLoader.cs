using UnrealEngine2.Unreal;

namespace UnrealEngine2;

/// <summary>
/// Loads UE2/UE2.5 Texture exports (.utx) into s&amp;box Texture instances.
/// Uploads multi-mip chains in s&amp;box's expected smallest-mip-first order for both
/// DXT1/3/5 and uncompressed (RGBA8, P8, L8, G16, RGB8) textures.
/// </summary>
public sealed class TextureLoader( string packageRelPath, string packageName, string exportPath ) : ResourceLoader<UnrealEngine2Mount>
{
	sealed record PreparedTexture( int Width, int Height, ImageFormat Format, int MipCount, byte[] Data );

	protected override object Load()
	{
		var pkg = Host.LoadPackageByPath( packageRelPath, packageName );
		var exp = pkg.FindExport( exportPath, classPredicate: UnrealEngine2Mount.IsTextureClass );
		if ( exp == null ) return Texture.White;

		return BuildTexture( Host, pkg, exp, Path ) ?? Texture.White;
	}

	protected override async Task<object> LoadAsync()
	{
		var (pkg, exp, prepared) = await GameTask.RunInThreadAsync( () =>
		{
			var p = Host.LoadPackageByPath( packageRelPath, packageName );
			var e = p.FindExport( exportPath, classPredicate: UnrealEngine2Mount.IsTextureClass );
			if ( e == null ) return (p, (UnrealExport)null, (PreparedTexture)null);
			return (p, e, PrepareTexture( p, e ));
		} );

		await GameTask.MainThread();
		if ( !Host.IsMounted || !ReferenceEquals( Host.GetByPath( Path ), this ) || exp == null ) return Texture.White;
		if ( prepared != null ) return UploadPrepared( prepared, Path );
		return BuildProceduralFallback( Host, pkg, exp ) ?? Texture.White;
	}

	public static Texture BuildTexture( UnrealPackage pkg, UnrealExport export, string resourceName )
	{
		var prepared = PrepareTexture( pkg, export );
		return prepared != null ? UploadPrepared( prepared, resourceName ) : null;
	}

	internal static Texture BuildTexture( UnrealEngine2Mount host, UnrealPackage pkg, UnrealExport export, string resourceName )
		=> BuildTexture( pkg, export, resourceName ) ?? BuildProceduralFallback( host, pkg, export );

	static Texture BuildProceduralFallback( UnrealEngine2Mount host, UnrealPackage pkg, UnrealExport export )
	{
		if ( host == null || export.ClassName.Equals( "Texture", StringComparison.OrdinalIgnoreCase ) )
			return null;
		var sourceRef = UnrealTexture.ReadProceduralSourceRef( pkg, export );
		return sourceRef.IsNull ? null : host.ResolveMaterialToTexture( pkg, sourceRef );
	}

	static PreparedTexture PrepareTexture( UnrealPackage pkg, UnrealExport export )
	{
		var data = UnrealTexture.ReadTexture( pkg, export );
		if ( data.Mips.Count == 0 )
			return null;

		var mip0 = data.Mips[0];
		int width = mip0.Width;
		int height = mip0.Height;
		if ( width <= 0 || height <= 0 )
			return null;

		if ( data.Format is UnrealTextureFormat.DXT1 or UnrealTextureFormat.DXT3 or UnrealTextureFormat.DXT5 )
		{
			var imgFmt = data.Format switch
			{
				UnrealTextureFormat.DXT1 => data.Masked ? ImageFormat.DXT1_ONEBITALPHA : ImageFormat.DXT1,
				UnrealTextureFormat.DXT3 => ImageFormat.DXT3,
				UnrealTextureFormat.DXT5 => ImageFormat.DXT5,
				_ => ImageFormat.DXT1
			};

			if ( TryPackCompressedMipsSmallestFirst( data, out var allBytes, out int mipCount ) )
				return new PreparedTexture( width, height, imgFmt, mipCount, allBytes );

			return new PreparedTexture( width, height, imgFmt, 1, PadCompressedMip( mip0, data.Format ) );
		}

		// Uncompressed / palettized formats -> RGBA8888 (pack full mip chain smallest-first when present)
		if ( TryPackUncompressedMipsSmallestFirst( data, out var rgbaAll, out int rgbaMips ) )
			return new PreparedTexture( width, height, ImageFormat.RGBA8888, rgbaMips, rgbaAll );

		var rgba0 = UnrealTexture.DecodeToRgba8( data, mip0 );
		return rgba0 != null ? new PreparedTexture( width, height, ImageFormat.RGBA8888, 1, rgba0 ) : null;
	}

	static Texture UploadPrepared( PreparedTexture prepared, string resourceName )
	{
		var builder = Texture.Create( prepared.Width, prepared.Height, prepared.Format )
			.WithName( resourceName )
			.WithStaticUsage();
		if ( prepared.MipCount > 1 )
			builder = builder.WithMips( prepared.MipCount );
		return builder.WithData( prepared.Data ).Finish();
	}

	internal static Texture BuildCubemap( UnrealEngine2Mount host, UnrealPackage pkg, UnrealExport export, string resourceName )
	{
		var faces = new List<UnrealTextureData>( 6 );
		var decoded = new Dictionary<(UnrealPackage, UnrealExport), UnrealTextureData>();
		foreach ( var reference in UnrealTexture.ReadCubemapFaces( pkg, export ) )
		{
			if ( !host.TryResolveObject( pkg, reference, ".utx", out var facePkg, out var faceExport, expectedClass: "Texture" ) )
				return null;
			if ( !decoded.TryGetValue( (facePkg, faceExport), out var face ) )
				decoded[(facePkg, faceExport)] = face = UnrealTexture.ReadTexture( facePkg, faceExport );
			if ( face.Mips.Count == 0 ) return null;
			faces.Add( face );
		}

		int size = faces[0].Mips[0].Width;
		var format = faces[0].Format;
		int blockSize = format == UnrealTextureFormat.DXT1 ? 8 : format is UnrealTextureFormat.DXT3 or UnrealTextureFormat.DXT5 ? 16 : 0;
		if ( size <= 0 || faces.Any( face => face.Mips[0].Width != size || face.Mips[0].Height != size
			|| (blockSize > 0 && face.Format != format) ) )
			return null;
		var imageFormat = format switch
		{
			UnrealTextureFormat.DXT1 => faces.Any( face => face.Masked ) ? ImageFormat.DXT1_ONEBITALPHA : ImageFormat.DXT1,
			UnrealTextureFormat.DXT3 => ImageFormat.DXT3,
			UnrealTextureFormat.DXT5 => ImageFormat.DXT5,
			_ => ImageFormat.RGBA8888
		};

		var levels = new List<byte[]>();
		int mipCount = faces.Min( face => face.Mips.Count );
		for ( int level = 0; level < mipCount; level++ )
		{
			int dim = Math.Max( 1, size >> level );
			int faceBytes = blockSize == 0 ? dim * dim * 4 : ((dim + 3) >> 2) * ((dim + 3) >> 2) * blockSize;
			var levelData = new byte[faceBytes * faces.Count];
			for ( int index = 0; index < faces.Count; index++ )
			{
				var face = faces[index];
				var mip = face.Mips[level];
				if ( mip.Width != dim || mip.Height != dim ) return null;
				var bytes = blockSize == 0 ? UnrealTexture.DecodeToRgba8( face, mip ) : mip.Data;
				if ( bytes == null || bytes.Length < faceBytes ) return null;
				Buffer.BlockCopy( bytes, 0, levelData, index * faceBytes, faceBytes );
			}
			levels.Add( levelData );
			if ( dim == 1 ) break;
		}

		// UE2 stores faces in D3D cube order (+X, -X, +Y, -Y, +Z, -Z).
		// The s&box builder takes six faces per level, with the smallest mip first.
		levels.Reverse();
		int totalBytes = 0;
		foreach ( var level in levels ) totalBytes += level.Length;
		var packed = new byte[totalBytes];
		int cursor = 0;
		foreach ( var level in levels )
		{
			Buffer.BlockCopy( level, 0, packed, cursor, level.Length );
			cursor += level.Length;
		}
		return Texture.CreateCube( size, size, imageFormat ).WithName( resourceName )
			.WithMips( levels.Count ).WithStaticUsage().WithData( packed ).Finish();
	}

	// The engine reads every block of a mip, so one stored short is completed with empty blocks.
	static byte[] PadCompressedMip( UnrealMipmap mip, UnrealTextureFormat format )
	{
		int blockSize = format == UnrealTextureFormat.DXT1 ? 8 : 16;
		int needed = Math.Max( 1, (mip.Width + 3) >> 2 ) * Math.Max( 1, (mip.Height + 3) >> 2 ) * blockSize;
		if ( mip.Data.Length >= needed )
			return mip.Data;

		var padded = new byte[needed];
		mip.Data.CopyTo( padded, 0 );
		return padded;
	}

	static bool TryPackCompressedMipsSmallestFirst( UnrealTextureData tex, out byte[] packed, out int mipCount )
	{
		packed = null;
		mipCount = 0;

		int blockSize = tex.Format == UnrealTextureFormat.DXT1 ? 8 : 16;
		int expectedW = tex.Mips[0].Width;
		int expectedH = tex.Mips[0].Height;

		int totalBytes = 0;
		var validMips = new List<(UnrealMipmap Mip, int Needed)>( tex.Mips.Count );

		for ( int i = 0; i < tex.Mips.Count; i++ )
		{
			var m = tex.Mips[i];
			if ( m.Width != expectedW || m.Height != expectedH )
				break;

			int bx = Math.Max( 1, (m.Width + 3) >> 2 );
			int by = Math.Max( 1, (m.Height + 3) >> 2 );
			int needed = bx * by * blockSize;
			if ( m.Data.Length < needed )
				break;

			validMips.Add( (m, needed) );
			totalBytes += needed;

			if ( expectedW == 1 && expectedH == 1 )
				break;

			expectedW = Math.Max( 1, expectedW >> 1 );
			expectedH = Math.Max( 1, expectedH >> 1 );
		}

		if ( validMips.Count <= 1 )
			return false;

		// s&box TextureBuilder.WithData expects multi-mip payloads ordered SMALLEST mip first!
		packed = new byte[totalBytes];
		int cursor = 0;
		for ( int i = validMips.Count - 1; i >= 0; i-- )
		{
			var (m, needed) = validMips[i];
			Buffer.BlockCopy( m.Data, 0, packed, cursor, needed );
			cursor += needed;
		}

		mipCount = validMips.Count;
		return true;
	}

	static bool TryPackUncompressedMipsSmallestFirst( UnrealTextureData tex, out byte[] packed, out int mipCount )
	{
		packed = null;
		mipCount = 0;
		if ( tex.Mips.Count <= 1 )
			return false;

		int expectedW = tex.Mips[0].Width;
		int expectedH = tex.Mips[0].Height;
		int totalBytes = 0;
		var decodedMips = new List<byte[]>( tex.Mips.Count );

		for ( int i = 0; i < tex.Mips.Count; i++ )
		{
			var m = tex.Mips[i];
			if ( m.Width != expectedW || m.Height != expectedH )
				break;

			var rgba = UnrealTexture.DecodeToRgba8( tex, m );
			if ( rgba == null || rgba.Length != expectedW * expectedH * 4 )
				break;

			decodedMips.Add( rgba );
			totalBytes += rgba.Length;

			if ( expectedW == 1 && expectedH == 1 )
				break;

			expectedW = Math.Max( 1, expectedW >> 1 );
			expectedH = Math.Max( 1, expectedH >> 1 );
		}

		if ( decodedMips.Count <= 1 )
			return false;

		// Smallest mip first
		packed = new byte[totalBytes];
		int cursor = 0;
		for ( int i = decodedMips.Count - 1; i >= 0; i-- )
		{
			var level = decodedMips[i];
			Buffer.BlockCopy( level, 0, packed, cursor, level.Length );
			cursor += level.Length;
		}

		mipCount = decodedMips.Count;
		return true;
	}
}

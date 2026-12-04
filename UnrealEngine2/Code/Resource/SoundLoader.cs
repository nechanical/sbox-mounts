using System.Buffers.Binary;
using UnrealEngine2.Unreal;

namespace UnrealEngine2;

/// <summary>
/// Loads embedded WAV Sound exports from UE2 .uax packages (with optional looping variant for AmbientSound).
/// Automatically promotes 8-bit unsigned PCM WAVs to 16-bit signed PCM for s&amp;box playback compatibility.
/// </summary>
public sealed class PackageSoundLoader : ResourceLoader<UnrealEngine2Mount>
{
	readonly string _packageRelPath;
	readonly string _packageName;
	readonly string _exportPath;
	readonly bool _loop;

	public PackageSoundLoader( string packageRelPath, string packageName, string exportPath, bool loop = false )
	{
		_packageRelPath = packageRelPath;
		_packageName = packageName;
		_exportPath = exportPath;
		_loop = loop;

		if ( loop )
			Flags = Flags.WithFlag( ResourceFlags.DeveloperOnly, true );
	}

	protected override object Load()
	{
		var pkg = Host.LoadPackageByPath( _packageRelPath, _packageName );
		var exp = pkg.FindExport( _exportPath, classPredicate: UnrealEngine2Mount.IsSoundExportClass );
		if ( exp == null ) return null;

		return BuildSound( Host, pkg, exp, Path, _loop );
	}

	protected override async Task<object> LoadAsync()
	{
		var (pkg, exp, wav) = await GameTask.RunInThreadAsync( () =>
		{
			var p = Host.LoadPackageByPath( _packageRelPath, _packageName );
			var e = p.FindExport( _exportPath, classPredicate: UnrealEngine2Mount.IsSoundExportClass );
			if ( e == null ) return (p, (UnrealExport)null, (byte[])null);
			var snd = UnrealSound.Read( p, e );
			var prepared = snd?.Data is { Length: > 0 } ? PrepareWav( snd.Data, _loop ) : null;
			return (p, e, prepared);
		} );

		await GameTask.MainThread();
		if ( !Host.IsMounted || !ReferenceEquals( Host.GetByPath( Path ), this ) || exp == null ) return null;
		if ( wav != null )
		{
			var path = Path.EndsWith( ".vsnd", StringComparison.OrdinalIgnoreCase ) ? Path : Path + ".vsnd";
			return SoundFile.FromWav( path, wav, new SoundFile.LoadOptions { Loop = _loop } );
		}
		if ( exp.ClassName.Equals( "ProceduralSound", StringComparison.OrdinalIgnoreCase ) )
		{
			var baseRef = UnrealSound.ReadBaseSoundRef( pkg, exp );
			if ( !baseRef.IsNull ) return Host.GetOrCreateSound( pkg, baseRef, _loop );
		}
		return null;
	}

	internal static SoundFile BuildSound( UnrealEngine2Mount host, UnrealPackage pkg, UnrealExport exp, string resourceName, bool loop )
	{
		var direct = BuildSound( pkg, exp, resourceName, loop );
		if ( direct != null ) return direct;
		if ( host != null && exp.ClassName.Equals( "ProceduralSound", StringComparison.OrdinalIgnoreCase ) )
		{
			var baseRef = UnrealSound.ReadBaseSoundRef( pkg, exp );
			if ( !baseRef.IsNull ) return host.GetOrCreateSound( pkg, baseRef, loop );
		}
		return null;
	}

	public static SoundFile BuildSound( UnrealPackage pkg, UnrealExport exp, string resourceName, bool loop )
	{
		var snd = UnrealSound.Read( pkg, exp );
		if ( snd == null || snd.Data == null || snd.Data.Length == 0 )
			return null;

		var wav = PrepareWav( snd.Data, loop );
		var path = resourceName.EndsWith( ".vsnd", StringComparison.OrdinalIgnoreCase ) ? resourceName : resourceName + ".vsnd";
		return SoundFile.FromWav( path, wav, new SoundFile.LoadOptions { Loop = loop } );
	}

	static byte[] PrepareWav( byte[] src, bool loop )
	{
		if ( src.Length < 44 ) return src;
		if ( !src.AsSpan( 0, 4 ).SequenceEqual( "RIFF"u8 ) || !src.AsSpan( 8, 4 ).SequenceEqual( "WAVE"u8 ) ) return src;

		// Unreal packages sometimes retain the pre-export RIFF size. Trust the bounded Sound payload.
		byte[] repaired = null;
		if ( BinaryPrimitives.ReadUInt32LittleEndian( src.AsSpan( 4 ) ) != src.Length - 8 )
			BinaryPrimitives.WriteInt32LittleEndian( (repaired = src.AsSpan().ToArray()).AsSpan( 4 ), src.Length - 8 );

		int pos = 12;
		int formatOffset = -1;
		int dataOffset = -1;
		int dataSize = 0;

		while ( pos <= src.Length - 8 )
		{
			var id = src.AsSpan( pos, 4 );
			uint declared = BinaryPrimitives.ReadUInt32LittleEndian( src.AsSpan( pos + 4 ) );
			int body = pos + 8;
			int chunkSize = (int)Math.Min( declared, (uint)(src.Length - body) );
			if ( declared != chunkSize )
			{
				repaired ??= src.AsSpan().ToArray();
				BinaryPrimitives.WriteInt32LittleEndian( repaired.AsSpan( pos + 4 ), chunkSize );
			}
			// The decoder treats cue/sampler regions as loops even when LoadOptions.Loop is false.
			if ( !loop && (id.SequenceEqual( "cue "u8 ) || id.SequenceEqual( "smpl"u8 )) )
			{
				repaired ??= src.AsSpan().ToArray();
				"JUNK"u8.CopyTo( repaired.AsSpan( pos ) );
			}

			if ( id.SequenceEqual( "fmt "u8 ) && chunkSize >= 16 ) formatOffset = body;
			else if ( id.SequenceEqual( "data"u8 ) )
			{
				dataOffset = body;
				dataSize = chunkSize;
			}

			pos = body + chunkSize;
			if ( (chunkSize & 1) != 0 && pos < src.Length ) pos++;
		}

		var wav = repaired ?? src;
		if ( formatOffset < 0 || dataOffset < 0 || dataSize <= 0 ) return wav;
		var format = wav.AsSpan( formatOffset, 16 );
		ushort audioFormat = BinaryPrimitives.ReadUInt16LittleEndian( format );
		ushort channels = BinaryPrimitives.ReadUInt16LittleEndian( format[2..] );
		int sampleRate = BinaryPrimitives.ReadInt32LittleEndian( format[4..] );
		ushort bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian( format[14..] );
		if ( audioFormat != 1 || bitsPerSample == 0 || bitsPerSample % 8 != 0 || channels == 0 || sampleRate <= 0 ) return wav;
		bool promote8Bit = bitsPerSample == 8;
		if ( promote8Bit && (channels > ushort.MaxValue / 2 || sampleRate > int.MaxValue / (channels * 2)) ) return wav;

		int frameSize = channels * (bitsPerSample / 8);
		int alignedSize = dataSize - dataSize % frameSize;
		if ( !promote8Bit && alignedSize == dataSize ) return wav;
		int outputSize = promote8Bit ? checked(alignedSize * 2) : alignedSize;
		int dataEnd = dataOffset + dataSize;
		if ( (dataSize & 1) != 0 && dataEnd < wav.Length ) dataEnd++;
		int outputEnd = checked(dataOffset + outputSize + (outputSize & 1));
		// Keep all the other chunks, including authored loop regions for the looping variant.
		var dst = new byte[checked(outputEnd + (wav.Length - dataEnd))];
		wav.AsSpan( 0, dataOffset ).CopyTo( dst );
		wav.AsSpan( dataEnd ).CopyTo( dst.AsSpan( outputEnd ) );
		BinaryPrimitives.WriteInt32LittleEndian( dst.AsSpan( 4 ), dst.Length - 8 );
		BinaryPrimitives.WriteInt32LittleEndian( dst.AsSpan( dataOffset - 4 ), outputSize );
		if ( !promote8Bit )
		{
			wav.AsSpan( dataOffset, outputSize ).CopyTo( dst.AsSpan( dataOffset ) );
			return dst;
		}

		int newFormatOffset = formatOffset < dataOffset ? formatOffset : outputEnd + (formatOffset - dataEnd);
		BinaryPrimitives.WriteInt32LittleEndian( dst.AsSpan( newFormatOffset + 8 ), sampleRate * channels * 2 );
		BinaryPrimitives.WriteUInt16LittleEndian( dst.AsSpan( newFormatOffset + 12 ), (ushort)(channels * 2) );
		BinaryPrimitives.WriteUInt16LittleEndian( dst.AsSpan( newFormatOffset + 14 ), 16 );

		for ( int i = 0; i < alignedSize; i++ )
		{
			short s16 = (short)((src[dataOffset + i] - 128) << 8);
			BinaryPrimitives.WriteInt16LittleEndian( dst.AsSpan( dataOffset + i * 2, 2 ), s16 );
		}

		return dst;
	}
}

/// <summary>
/// Loads loose .ogg music tracks from Killing Floor's Music/ directory.
/// </summary>
public sealed class OggSoundLoader( string relPath ) : ResourceLoader<UnrealEngine2Mount>
{
	protected override object Load()
	{
		var data = Host.ReadFileBytes( relPath );
		if ( data == null || data.Length == 0 )
			return null;

		return SoundFile.FromOgg( Path, data );
	}

	protected override async Task<object> LoadAsync()
	{
		var data = await GameTask.RunInThreadAsync( () => Host.ReadFileBytes( relPath ) );
		await GameTask.MainThread();
		if ( !Host.IsMounted || !ReferenceEquals( Host.GetByPath( Path ), this ) || data == null || data.Length == 0 )
			return null;

		return SoundFile.FromOgg( Path, data );
	}
}

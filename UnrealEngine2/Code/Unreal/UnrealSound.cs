using System;

namespace UnrealEngine2.Unreal;

public sealed class UnrealSoundData
{
	public string Format { get; init; }
	public byte[] Data { get; init; }
}

/// <summary>
/// Parses UE2/UE2.5 Sound exports (.uax) using bounded export readers.
/// </summary>
public static class UnrealSound
{
	public static UnrealObjectRef ReadBaseSoundRef( UnrealPackage pkg, UnrealExport export )
	{
		var r = pkg.CreateExportReader( export, maxBytes: 4096 );
		var props = pkg.ReadObjectHeader( r, export );
		var baseSound = props.Find( "BaseSound" );
		return baseSound != null && baseSound.IntValue != 0 ? pkg.ResolveRef( baseSound.IntValue ) : default;
	}

	public static UnrealSoundData Read( UnrealPackage pkg, UnrealExport export )
	{
		var r = pkg.CreateExportReader( export );
		_ = pkg.ReadObjectHeader( r, export );

		if ( r.Remaining <= 0 ) return null;

		int formatIdx = r.ReadCompactIndex();
		string format = pkg.GetName( formatIdx );

		int fileEnd = export.SerialOffset + export.SerialSize;

		if ( r.Remaining >= 8 )
		{
			int peek0 = BitConverter.ToInt32( r.Buffer, r.Position );
			int peek1 = BitConverter.ToInt32( r.Buffer, r.Position + 4 );

			if ( peek0 == fileEnd )
			{
				r.Skip( 4 );
			}
			else if ( peek1 == fileEnd || (peek1 >= r.FilePosition + 8 && peek1 <= fileEnd) )
			{
				r.Skip( 8 );
			}
			else if ( peek0 >= r.FilePosition + 4 && peek0 <= fileEnd )
			{
				r.Skip( 4 );
			}
		}
		else if ( r.Remaining >= 4 )
		{
			r.Skip( 4 );
		}

		if ( r.Remaining <= 0 ) return null;

		int dataLen = r.ReadCompactIndex();
		if ( dataLen <= 0 || dataLen > r.Remaining )
		{
			int riff = FindRiff( r.Buffer, r.Start, r.End );
			if ( riff >= 0 )
			{
				int len = r.End - riff;
				var fallback = new byte[len];
				Buffer.BlockCopy( r.Buffer, riff, fallback, 0, len );
				return new UnrealSoundData { Format = "WAV", Data = fallback };
			}
			return null;
		}

		var bytes = r.ReadBytes( dataLen );
		return new UnrealSoundData { Format = format, Data = bytes };
	}

	static int FindRiff( byte[] data, int start, int end )
	{
		for ( int i = start; i <= end - 12; i++ )
		{
			if ( data[i] == 'R' && data[i + 1] == 'I' && data[i + 2] == 'F' && data[i + 3] == 'F'
				&& data[i + 8] == 'W' && data[i + 9] == 'A' && data[i + 10] == 'V' && data[i + 11] == 'E' )
				return i;
		}
		return -1;
	}
}

using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace UnrealEngine2.Unreal;

public readonly record struct UVec2( float X, float Y );
public readonly record struct UVec3( float X, float Y, float Z );
public readonly record struct UQuat( float X, float Y, float Z, float W );
public readonly record struct URotator( int Pitch, int Yaw, int Roll );
public readonly record struct UColor( byte B, byte G, byte R, byte A );
public readonly record struct UBox( UVec3 Min, UVec3 Max, byte IsValid );
public readonly record struct USphere( UVec3 Center, float Radius );
public readonly record struct UPlane( float X, float Y, float Z, float W );

/// <summary>
/// Bounds-enforced little-endian binary reader for Unreal Engine 2 / 2.5 package and export streams.
/// Supports reading either a full package buffer or an isolated export slice while tracking the
/// original file offset for TLazyArray skip offsets.
/// </summary>
public sealed class UnrealReader
{
	internal const int MaxBulkBytes = 256 * 1024 * 1024;
	const int MaxSerializedStringBytes = 1024 * 1024;

	readonly byte[] _data;
	readonly int _start;
	readonly int _end;
	readonly int _fileOffsetDelta; // filePos = _pos + _fileOffsetDelta
	int _pos;

	public int Position
	{
		get => _pos;
		set
		{
			if ( value < _start || value > _end )
				throw new EndOfStreamException( $"Seek position {value} out of bounds [{_start}..{_end}]." );
			_pos = value;
		}
	}

	public int FilePosition => _pos + _fileOffsetDelta;
	public int Start => _start;
	public int End => _end;
	public int Length => _end - _start;
	public int Remaining => _end - _pos;
	public byte[] Buffer => _data;

	public UnrealReader( byte[] data, int offset = 0, int length = -1, int fileOffsetDelta = 0 )
	{
		_data = data ?? Array.Empty<byte>();
		_start = Math.Clamp( offset, 0, _data.Length );
		_end = length < 0 ? _data.Length : _start + Math.Min( _data.Length - _start, length );
		_fileOffsetDelta = fileOffsetDelta;
		_pos = _start;
	}

	public int FileToBufferOffset( int fileOffset ) => fileOffset - _fileOffsetDelta;

	public void Seek( int position ) => Position = position;

	public void Skip( int count )
	{
		if ( count < 0 || count > Remaining )
			throw new EndOfStreamException( $"Cannot skip {count} bytes at {_pos} (end={_end})." );
		_pos += count;
	}

	public void EnsureRemaining( int count )
	{
		if ( count < 0 || count > Remaining )
			throw new EndOfStreamException( $"Unexpected EOF: need {count} bytes, remaining {Remaining}." );
	}

	public int ReadCheckedCount( int minBytesPerElement, int maxCount = 2_000_000 )
	{
		int count = ReadCompactIndex();
		if ( count < 0 || count > maxCount )
			throw new InvalidDataException( $"Invalid serialized array count: {count}." );
		if ( minBytesPerElement > 0 && (long)count * minBytesPerElement > Remaining )
			throw new EndOfStreamException( $"Array count {count} ({minBytesPerElement} B/elem) exceeds remaining {Remaining} bytes." );
		return count;
	}

	public byte ReadByte()
	{
		EnsureRemaining( 1 );
		return _data[_pos++];
	}

	public sbyte ReadSByte() => (sbyte)ReadByte();
	public bool ReadBool32() => ReadInt32() != 0;

	public short ReadInt16()
	{
		EnsureRemaining( 2 );
		var v = BinaryPrimitives.ReadInt16LittleEndian( _data.AsSpan( _pos, 2 ) );
		_pos += 2;
		return v;
	}

	public ushort ReadUInt16()
	{
		EnsureRemaining( 2 );
		var v = BinaryPrimitives.ReadUInt16LittleEndian( _data.AsSpan( _pos, 2 ) );
		_pos += 2;
		return v;
	}

	public int ReadInt32()
	{
		EnsureRemaining( 4 );
		var v = BinaryPrimitives.ReadInt32LittleEndian( _data.AsSpan( _pos, 4 ) );
		_pos += 4;
		return v;
	}

	public uint ReadUInt32()
	{
		EnsureRemaining( 4 );
		var v = BinaryPrimitives.ReadUInt32LittleEndian( _data.AsSpan( _pos, 4 ) );
		_pos += 4;
		return v;
	}

	public long ReadInt64()
	{
		EnsureRemaining( 8 );
		var v = BinaryPrimitives.ReadInt64LittleEndian( _data.AsSpan( _pos, 8 ) );
		_pos += 8;
		return v;
	}

	public ulong ReadUInt64()
	{
		EnsureRemaining( 8 );
		var v = BinaryPrimitives.ReadUInt64LittleEndian( _data.AsSpan( _pos, 8 ) );
		_pos += 8;
		return v;
	}

	public float ReadFloat()
	{
		EnsureRemaining( 4 );
		var v = BinaryPrimitives.ReadSingleLittleEndian( _data.AsSpan( _pos, 4 ) );
		_pos += 4;
		return v;
	}

	public byte[] ReadBytes( int count )
	{
		if ( count == 0 ) return Array.Empty<byte>();
		if ( count > MaxBulkBytes ) throw new InvalidDataException( $"Byte buffer exceeds {MaxBulkBytes} bytes." );
		EnsureRemaining( count );
		var result = new byte[count];
		System.Buffer.BlockCopy( _data, _pos, result, 0, count );
		_pos += count;
		return result;
	}

	public ReadOnlySpan<byte> ReadSpan( int count )
	{
		EnsureRemaining( count );
		var span = _data.AsSpan( _pos, count );
		_pos += count;
		return span;
	}

	/// <summary>
	/// Reads an Unreal Engine 1/2 variable-length compact index (FCompactIndex).
	/// </summary>
	public int ReadCompactIndex()
	{
		byte b0 = ReadByte();
		bool negative = (b0 & 0x80) != 0;
		int value = b0 & 0x3F;

		if ( (b0 & 0x40) != 0 )
		{
			byte b1 = ReadByte();
			value |= (b1 & 0x7F) << 6;
			if ( (b1 & 0x80) != 0 )
			{
				byte b2 = ReadByte();
				value |= (b2 & 0x7F) << 13;
				if ( (b2 & 0x80) != 0 )
				{
					byte b3 = ReadByte();
					value |= (b3 & 0x7F) << 20;
					if ( (b3 & 0x80) != 0 )
					{
						byte b4 = ReadByte();
						value |= b4 << 27;
					}
				}
			}
		}

		return negative ? -value : value;
	}

	public string ReadFString()
	{
		int len = ReadCompactIndex();
		if ( len == 0 ) return string.Empty;
		long byteCount = len < 0 ? -2L * len : len;
		if ( byteCount > MaxSerializedStringBytes ) throw new InvalidDataException( $"String exceeds {MaxSerializedStringBytes} bytes." );

		if ( len > 0 )
		{
			var span = ReadSpan( len );
			int actual = span.IndexOf( (byte)0 );
			if ( actual < 0 ) actual = span.Length;
			return Encoding.Latin1.GetString( span[..actual] );
		}
		else
		{
			var span = ReadSpan( (int)byteCount );
			var str = Encoding.Unicode.GetString( span );
			int nullIdx = str.IndexOf( '\0' );
			return nullIdx >= 0 ? str[..nullIdx] : str;
		}
	}

	public UVec2 ReadVec2() => new( ReadFloat(), ReadFloat() );
	public UVec3 ReadVec3() => new( ReadFloat(), ReadFloat(), ReadFloat() );
	public UQuat ReadQuat() => new( ReadFloat(), ReadFloat(), ReadFloat(), ReadFloat() );
	public URotator ReadRotator() => new( ReadInt32(), ReadInt32(), ReadInt32() );
	public UColor ReadColor() => new( ReadByte(), ReadByte(), ReadByte(), ReadByte() );

	/// <summary>
	/// Reads a C++ FColor serialized via operator&lt;&lt; (R, G, B, A order) as used by TArray&lt;FColor&gt;
	/// and FRawColorStream (UPalette, UStaticMesh, UStaticMeshInstance, ATerrainInfo).
	/// Tagged StructProperty Color fields serialize UnrealScript declaration order (B, G, R, A) via <see cref="ReadColor"/>.
	/// </summary>
	public UColor ReadRgbaColor()
	{
		byte r = ReadByte();
		byte g = ReadByte();
		byte b = ReadByte();
		byte a = ReadByte();
		return new UColor( b, g, r, a );
	}
	public UBox ReadBox() => new( ReadVec3(), ReadVec3(), ReadByte() );
	public USphere ReadSphere() => new( ReadVec3(), ReadFloat() );
	public UPlane ReadPlane() => new( ReadFloat(), ReadFloat(), ReadFloat(), ReadFloat() );

	/// <summary>
	/// Reads a lazy-loaded array skip offset (present in UE2 TArray/TLazyArray) as an absolute file offset.
	/// </summary>
	public int ReadLazySkipOffset() => ReadInt32();
}

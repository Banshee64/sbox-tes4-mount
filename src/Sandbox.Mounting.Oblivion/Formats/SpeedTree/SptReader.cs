// Ported from SpeedTreeRT (IDV) as reconstructed in tes4decomp-public; see THIRD_PARTY.md
using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace Oblivion.Formats.SpeedTree;

/// <summary>
/// CTreeFileAccess: the .spt byte stream. Little-endian ints and floats, one-byte bools and bytes, longs written as four bytes
/// plus four of padding, strings as an int length then that many bytes. Reading past the end throws (the C++ would read
/// whatever follows the buffer).
/// </summary>
internal sealed class SptReader
{
	readonly byte[] _data;

	public SptReader( ReadOnlySpan<byte> data ) { _data = data.ToArray(); }

	public int Position { get; private set; }
	public int Length => _data.Length;
	public bool EndOfFile => Position >= _data.Length;

	ReadOnlySpan<byte> Take( int count )
	{
		if ( Position + count > _data.Length )
			throw new InvalidDataException( $"SpeedTree file ends at {_data.Length} reading {count} bytes at {Position}" );
		var span = _data.AsSpan( Position, count );
		Position += count;
		return span;
	}

	public int ParseInt() => BinaryPrimitives.ReadInt32LittleEndian( Take( 4 ) );
	public float ParseFloat() => BinaryPrimitives.ReadSingleLittleEndian( Take( 4 ) );
	public bool ParseBool() => Take( 1 )[0] != 0;
	public byte ParseByte() => Take( 1 )[0];
	public int ParseToken() => ParseInt();

	public int PeekToken()
	{
		int token = ParseInt();
		Position -= 4;
		return token;
	}

	/// <summary>ParseLong: four bytes of value, four of padding.</summary>
	public uint ParseLong()
	{
		uint value = BinaryPrimitives.ReadUInt32LittleEndian( Take( 4 ) );
		Take( 4 );
		return value;
	}

	public string ParseString()
	{
		int length = ParseInt();
		if ( length <= 0 )
			return "";
		return Encoding.Latin1.GetString( Take( length ) );
	}

	public Vec3 ParseVector3()
	{
		float x = ParseFloat();
		float y = ParseFloat();
		float z = ParseFloat();
		return new Vec3( x, y, z );
	}

	/// <summary>ParseBranchParameter: a spline, stored as its text.</summary>
	public BezierSpline ParseSpline() => BezierSpline.Parse( ParseString() );

	/// <summary>CIdvFilename::NoPath: everything after the last '/' or '\'.</summary>
	public static string NoPath( string path )
	{
		int slash = path.LastIndexOfAny( ['/', '\\'] );
		return slash < 0 ? path : path.Substring( slash + 1 );
	}
}

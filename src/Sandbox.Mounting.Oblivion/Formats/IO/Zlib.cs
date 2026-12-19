using System;
using System.IO;
using System.IO.Compression;

namespace Oblivion.Formats.IO;

/// <summary>zlib (RFC 1950) inflation, as used by compressed BSA entries and compressed plugin records.</summary>
public static class Zlib
{
	public static byte[] Inflate( ReadOnlySpan<byte> compressed, int uncompressedSize, string what )
	{
		if ( uncompressedSize < 0 )
			throw new InvalidDataException( $"{what}: negative uncompressed size {uncompressedSize}" );

		if ( uncompressedSize == 0 )
			return [];
		if ( compressed.IsEmpty )
			throw new InvalidDataException( $"{what}: no compressed data for {uncompressedSize} bytes" );

		var result = GC.AllocateUninitializedArray<byte>( uncompressedSize );
		unsafe
		{
			fixed ( byte* pointer = compressed )
			{
				using var input = new UnmanagedMemoryStream( pointer, compressed.Length );
				using var zlib = new ZLibStream( input, CompressionMode.Decompress );
				var total = 0;
				while ( total < uncompressedSize )
				{
					var read = zlib.Read( result, total, uncompressedSize - total );
					if ( read <= 0 )
						throw new InvalidDataException( $"{what}: zlib stream ended after {total} of {uncompressedSize} bytes" );
					total += read;
				}
			}
		}
		return result;
	}
}

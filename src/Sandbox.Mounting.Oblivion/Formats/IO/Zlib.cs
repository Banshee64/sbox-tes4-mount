using System;
using System.IO;
using System.IO.Compression;

namespace Oblivion.Formats.IO;

/// <summary>zlib (RFC 1950) inflation, as used by compressed BSA entries and compressed plugin records.</summary>
public static class Zlib
{
	/// <summary>
	/// The largest declared size accepted. Vanilla's largest compressed entry inflates to under 10 MB; this bounds what a
	/// corrupt or hostile size field can make us allocate.
	/// </summary>
	public const int MaxInflatedSize = 256 << 20;

	/// <summary>deflate's best case is about 1032:1, so a declared size past that multiple of the input can't be genuine.</summary>
	const long MaxRatio = 1032;

	public static byte[] Inflate( ReadOnlySpan<byte> compressed, int uncompressedSize, string what )
	{
		if ( uncompressedSize < 0 )
			throw new InvalidDataException( $"{what}: negative uncompressed size {uncompressedSize}" );

		if ( uncompressedSize == 0 )
			return [];
		if ( compressed.IsEmpty )
			throw new InvalidDataException( $"{what}: no compressed data for {uncompressedSize} bytes" );
		if ( uncompressedSize > MaxInflatedSize || uncompressedSize > compressed.Length * MaxRatio + 64 )
			throw new InvalidDataException( $"{what}: declared size {uncompressedSize} is implausible for {compressed.Length} compressed bytes" );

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
				Span<byte> extra = stackalloc byte[1];
				if ( zlib.Read( extra ) != 0 )
					throw new InvalidDataException( $"{what}: zlib stream holds more than the declared {uncompressedSize} bytes" );
			}
		}
		return result;
	}
}

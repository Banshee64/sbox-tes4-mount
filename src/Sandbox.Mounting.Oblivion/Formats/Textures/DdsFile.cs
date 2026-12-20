using System;
using System.Buffers.Binary;
using System.IO;
using System.Numerics;

namespace Oblivion.Formats.Textures;

public enum DdsFormat
{
	Dxt1,
	Dxt3,
	Dxt5,

	/// <summary>Uncompressed, converted to RGBA8 by the reader.</summary>
	Rgba8,
}

/// <summary>
/// A DirectDraw Surface as Oblivion ships them: DXT1/3/5, uncompressed 16/24/32-bit RGB or 8/16-bit luminance, 2D, with mips.
/// The mip chain is kept smallest level first, the order s&amp;box's texture builder takes (<see cref="MipsSmallestFirst"/>);
/// <see cref="Level"/> reads one level.
/// </summary>
public sealed class DdsFile
{
	const uint Magic = 0x20534444; // "DDS "
	const uint PixelFormatFourCC = 0x4;
	const uint PixelFormatRgb = 0x40;
	const uint PixelFormatAlphaPixels = 0x1;
	const uint PixelFormatLuminance = 0x20000;
	const uint CapsCubemap = 0x200;

	/// <summary>The most decoded bytes one texture may take (an uncompressed 4096² chain is about 85 MB).</summary>
	public const long MaxDecodedSize = 256L << 20;

	public int Width { get; private init; }
	public int Height { get; private init; }
	public int MipCount { get; private init; }
	public DdsFormat Format { get; private init; }

	/// <summary>Every mip level back to back, smallest first.</summary>
	readonly byte[] _smallestFirst;
	byte[] _largestFirst;

	DdsFile( byte[] smallestFirst ) => _smallestFirst = smallestFirst;

	/// <summary>Every mip level back to back, largest first (as DDS stores them). A copy, made on first use.</summary>
	public byte[] Data => _largestFirst ??= Reorder( _smallestFirst );

	/// <summary>The byte size of one mip level in this file's format.</summary>
	public int LevelSize( int level ) => MipSize( Format, Math.Max( 1, Width >> level ), Math.Max( 1, Height >> level ) );

	/// <summary>One mip level's bytes (0 is the largest).</summary>
	public ReadOnlySpan<byte> Level( int level )
	{
		if ( (uint)level >= (uint)MipCount )
			throw new ArgumentOutOfRangeException( nameof( level ) );
		int end = _smallestFirst.Length;
		for ( int i = 0; i < level; i++ )
			end -= LevelSize( i );
		int size = LevelSize( level );
		return _smallestFirst.AsSpan( end - size, size );
	}

	/// <summary>
	/// The mip chain, smallest first. DDS stores the largest level first, but s&amp;box's texture builder (like Source 2
	/// resources) expects the smallest first. The reader stores it this way, so this is not a copy: don't modify it.
	/// </summary>
	public byte[] MipsSmallestFirst() => _smallestFirst;

	/// <summary>Reverses the level order of a chain (largest first to smallest first; the same function both ways round).</summary>
	byte[] Reorder( byte[] chain )
	{
		var result = new byte[chain.Length];
		int source = chain.Length, destination = 0;
		for ( int level = 0; level < MipCount; level++ )
		{
			var size = LevelSize( level );
			source -= size;
			chain.AsSpan( source, size ).CopyTo( result.AsSpan( destination ) );
			destination += size;
		}
		return result;
	}

	public static int MipSize( DdsFormat format, int width, int height ) => format switch
	{
		DdsFormat.Dxt1 => Math.Max( 1, (width + 3) / 4 ) * Math.Max( 1, (height + 3) / 4 ) * 8,
		DdsFormat.Dxt3 or DdsFormat.Dxt5 => Math.Max( 1, (width + 3) / 4 ) * Math.Max( 1, (height + 3) / 4 ) * 16,
		_ => width * height * 4,
	};

	/// <summary>The most mip levels a texture of this size can have: down to 1×1.</summary>
	public static int MaxMips( int width, int height ) => 1 + BitOperations.Log2( (uint)Math.Max( width, height ) );

	public static DdsFile Read( ReadOnlySpan<byte> bytes, string name = "texture" )
	{
		if ( bytes.Length < 128 || BinaryPrimitives.ReadUInt32LittleEndian( bytes ) != Magic )
			throw new InvalidDataException( $"{name}: not a DDS file" );

		var header = bytes[4..];
		int height = BinaryPrimitives.ReadInt32LittleEndian( header[8..] );
		int width = BinaryPrimitives.ReadInt32LittleEndian( header[12..] );
		int declaredMips = BinaryPrimitives.ReadInt32LittleEndian( header[24..] );
		var pf = header[72..];
		uint pfFlags = BinaryPrimitives.ReadUInt32LittleEndian( pf[4..] );
		uint fourCC = BinaryPrimitives.ReadUInt32LittleEndian( pf[8..] );
		int bitCount = BinaryPrimitives.ReadInt32LittleEndian( pf[12..] );
		uint rMask = BinaryPrimitives.ReadUInt32LittleEndian( pf[16..] );
		uint gMask = BinaryPrimitives.ReadUInt32LittleEndian( pf[20..] );
		uint bMask = BinaryPrimitives.ReadUInt32LittleEndian( pf[24..] );
		uint aMask = BinaryPrimitives.ReadUInt32LittleEndian( pf[28..] );
		uint caps2 = BinaryPrimitives.ReadUInt32LittleEndian( header[108..] );

		if ( width <= 0 || height <= 0 || width > 16384 || height > 16384 )
			throw new InvalidDataException( $"{name}: invalid size {width}x{height}" );
		if ( (caps2 & CapsCubemap) != 0 )
			throw new NotSupportedException( $"{name}: cube maps are not supported yet" );

		// a mip count past the chain down to 1×1 is corrupt: keep the real chain (and a truncated one: see below)
		int mips = Math.Clamp( declaredMips, 1, MaxMips( width, height ) );
		var payload = bytes[128..];

		if ( (pfFlags & PixelFormatFourCC) != 0 )
		{
			var format = fourCC switch
			{
				0x31545844 => DdsFormat.Dxt1, // DXT1
				0x33545844 => DdsFormat.Dxt3, // DXT3
				0x35545844 => DdsFormat.Dxt5, // DXT5
				_ => throw new NotSupportedException( $"{name}: unsupported FourCC 0x{fourCC:X8}" ),
			};
			// some textures stop short of their declared chain: keep the complete levels there are
			var (count, size) = AvailableMips( format, width, height, mips, payload.Length );
			if ( count == 0 )
				throw new InvalidDataException( $"{name}: no complete mip level in {payload.Length} bytes" );
			var chain = GC.AllocateUninitializedArray<byte>( size );
			int source = 0, destination = size;
			for ( int level = 0; level < count; level++ )
			{
				int levelSize = MipSize( format, Math.Max( 1, width >> level ), Math.Max( 1, height >> level ) );
				destination -= levelSize;
				payload.Slice( source, levelSize ).CopyTo( chain.AsSpan( destination ) );
				source += levelSize;
			}
			return new DdsFile( chain ) { Width = width, Height = height, MipCount = count, Format = format };
		}

		bool rgb = (pfFlags & PixelFormatRgb) != 0 && bitCount is 16 or 24 or 32;
		bool luminance = (pfFlags & PixelFormatLuminance) != 0 && bitCount is 8 or 16;
		if ( rgb || luminance )
		{
			int bytesPerPixel = bitCount / 8;
			bool hasAlpha = (pfFlags & PixelFormatAlphaPixels) != 0 && aMask != 0;
			long sourceTotal = 0, outputTotal = 0;
			int count = 0;
			for ( int level = 0; level < mips; level++ )
			{
				long pixels = (long)Math.Max( 1, width >> level ) * Math.Max( 1, height >> level );
				if ( sourceTotal + pixels * bytesPerPixel > payload.Length ) break;
				sourceTotal += pixels * bytesPerPixel;
				outputTotal += pixels * 4;
				count++;
			}
			if ( count == 0 )
				throw new InvalidDataException( $"{name}: no complete mip level in {payload.Length} bytes" );
			if ( outputTotal > MaxDecodedSize )
				throw new InvalidDataException( $"{name}: {outputTotal} decoded bytes is more than the {MaxDecodedSize} allowed" );

			var output = GC.AllocateUninitializedArray<byte>( (int)outputTotal );
			var r = new Channel( rMask );
			var g = luminance ? r : new Channel( gMask );
			var b = luminance ? r : new Channel( bMask );
			var a = hasAlpha ? new Channel( aMask ) : default;
			int sourceAt = 0, outputEnd = output.Length;
			for ( int level = 0; level < count; level++ )
			{
				int pixels = Math.Max( 1, width >> level ) * Math.Max( 1, height >> level );
				outputEnd -= pixels * 4;
				var src = payload.Slice( sourceAt, pixels * bytesPerPixel );
				var dst = output.AsSpan( outputEnd, pixels * 4 );
				sourceAt += src.Length;

				if ( bytesPerPixel == 4 && rMask == 0x00FF0000 && gMask == 0x0000FF00 && bMask == 0x000000FF && (!hasAlpha || aMask == 0xFF000000) )
				{
					// A8R8G8B8 / X8R8G8B8, by far the most common: a byte swizzle
					for ( int i = 0, o = 0; o < dst.Length; i += 4, o += 4 )
					{
						dst[o] = src[i + 2]; dst[o + 1] = src[i + 1]; dst[o + 2] = src[i];
						dst[o + 3] = hasAlpha ? src[i + 3] : (byte)255;
					}
					continue;
				}

				for ( int i = 0, o = 0; o < dst.Length; i += bytesPerPixel, o += 4 )
				{
					uint pixel = bytesPerPixel switch
					{
						4 => BinaryPrimitives.ReadUInt32LittleEndian( src[i..] ),
						3 => (uint)(src[i] | src[i + 1] << 8 | src[i + 2] << 16),
						2 => BinaryPrimitives.ReadUInt16LittleEndian( src[i..] ),
						_ => src[i],
					};
					dst[o] = r.Expand( pixel );
					dst[o + 1] = g.Expand( pixel );
					dst[o + 2] = b.Expand( pixel );
					dst[o + 3] = hasAlpha ? a.Expand( pixel ) : (byte)255;
				}
			}
			return new DdsFile( output ) { Width = width, Height = height, MipCount = count, Format = DdsFormat.Rgba8 };
		}

		throw new NotSupportedException( $"{name}: unsupported pixel format (flags 0x{pfFlags:X}, {bitCount} bit)" );
	}

	static (int Count, int Size) AvailableMips( DdsFormat format, int width, int height, int mips, int available )
	{
		long total = 0;
		int count = 0;
		for ( int level = 0; level < mips; level++ )
		{
			var size = MipSize( format, Math.Max( 1, width >> level ), Math.Max( 1, height >> level ) );
			if ( total + size > available ) break;
			total += size;
			count++;
		}
		return (count, (int)total);
	}

	/// <summary>One colour channel of an uncompressed pixel: its mask, shift and maximum, expanded to 0..255.</summary>
	readonly struct Channel
	{
		readonly uint _mask, _max;
		readonly int _shift;

		public Channel( uint mask )
		{
			_mask = mask;
			_shift = mask == 0 ? 0 : BitOperations.TrailingZeroCount( mask );
			_max = mask >> _shift;
		}

		public byte Expand( uint pixel ) => _max == 0 ? (byte)0 : (byte)((ulong)((pixel & _mask) >> _shift) * 255 / _max);
	}
}

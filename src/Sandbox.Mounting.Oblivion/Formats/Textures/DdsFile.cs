using System;
using System.Buffers.Binary;
using System.IO;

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
/// A DirectDraw Surface as Oblivion ships them: DXT1/3/5, uncompressed 24/32-bit RGB or 8/16-bit luminance, 2D, with mips.
/// <see cref="Data"/> holds every mip level back to back, largest first, ready to upload.
/// </summary>
public sealed class DdsFile
{
	const uint Magic = 0x20534444; // "DDS "
	const uint PixelFormatFourCC = 0x4;
	const uint PixelFormatRgb = 0x40;
	const uint PixelFormatAlphaPixels = 0x1;
	const uint PixelFormatLuminance = 0x20000;
	const uint CapsCubemap = 0x200;

	public int Width { get; private init; }
	public int Height { get; private init; }
	public int MipCount { get; private init; }
	public DdsFormat Format { get; private init; }
	public byte[] Data { get; private init; }

	/// <summary>The byte size of one mip level in this file's format.</summary>
	public int LevelSize( int level ) => MipSize( Format, Math.Max( 1, Width >> level ), Math.Max( 1, Height >> level ) );

	/// <summary>
	/// The mip chain reordered smallest first. DDS stores the largest level first, but s&amp;box's texture builder
	/// (like Source 2 resources) expects the smallest first.
	/// </summary>
	public byte[] MipsSmallestFirst()
	{
		var result = new byte[Data.Length];
		int source = 0, destination = Data.Length;
		for ( int level = 0; level < MipCount; level++ )
		{
			var size = LevelSize( level );
			destination -= size;
			Data.AsSpan( source, size ).CopyTo( result.AsSpan( destination ) );
			source += size;
		}
		return result;
	}

	public static int MipSize( DdsFormat format, int width, int height ) => format switch
	{
		DdsFormat.Dxt1 => Math.Max( 1, (width + 3) / 4 ) * Math.Max( 1, (height + 3) / 4 ) * 8,
		DdsFormat.Dxt3 or DdsFormat.Dxt5 => Math.Max( 1, (width + 3) / 4 ) * Math.Max( 1, (height + 3) / 4 ) * 16,
		_ => width * height * 4,
	};

	public static DdsFile Read( ReadOnlySpan<byte> bytes, string name = "texture" )
	{
		if ( bytes.Length < 128 || BinaryPrimitives.ReadUInt32LittleEndian( bytes ) != Magic )
			throw new InvalidDataException( $"{name}: not a DDS file" );

		var header = bytes[4..];
		int height = BinaryPrimitives.ReadInt32LittleEndian( header[8..] );
		int width = BinaryPrimitives.ReadInt32LittleEndian( header[12..] );
		int mips = Math.Max( 1, BinaryPrimitives.ReadInt32LittleEndian( header[24..] ) );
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
			var (count, size) = AvailableMips( format, width, height, mips, payload.Length );
			if ( count == 0 )
				throw new InvalidDataException( $"{name}: no complete mip level in {payload.Length} bytes" );
			return new DdsFile { Width = width, Height = height, MipCount = count, Format = format, Data = payload[..size].ToArray() };
		}

		bool rgb = (pfFlags & PixelFormatRgb) != 0 && (bitCount == 24 || bitCount == 32);
		bool luminance = (pfFlags & PixelFormatLuminance) != 0 && (bitCount == 8 || bitCount == 16);
		if ( rgb || luminance )
		{
			int bytesPerPixel = bitCount / 8;
			bool hasAlpha = (pfFlags & PixelFormatAlphaPixels) != 0 && aMask != 0;
			int sourceTotal = 0, outputTotal = 0, count = 0;
			for ( int level = 0, w = width, h = height; level < mips; level++, w = Math.Max( 1, w / 2 ), h = Math.Max( 1, h / 2 ) )
			{
				if ( sourceTotal + w * h * bytesPerPixel > payload.Length ) break;
				sourceTotal += w * h * bytesPerPixel;
				outputTotal += w * h * 4;
				count++;
			}
			if ( count == 0 )
				throw new InvalidDataException( $"{name}: no complete mip level in {payload.Length} bytes" );

			var output = new byte[outputTotal];
			for ( int i = 0, o = 0; i < sourceTotal; i += bytesPerPixel, o += 4 )
			{
				uint pixel = bytesPerPixel switch
				{
					4 => BinaryPrimitives.ReadUInt32LittleEndian( payload[i..] ),
					3 => (uint)(payload[i] | payload[i + 1] << 8 | payload[i + 2] << 16),
					2 => BinaryPrimitives.ReadUInt16LittleEndian( payload[i..] ),
					_ => payload[i],
				};
				output[o] = Channel( pixel, rMask );
				output[o + 1] = luminance ? output[o] : Channel( pixel, gMask );
				output[o + 2] = luminance ? output[o] : Channel( pixel, bMask );
				output[o + 3] = hasAlpha ? Channel( pixel, aMask ) : (byte)255;
			}
			return new DdsFile { Width = width, Height = height, MipCount = count, Format = DdsFormat.Rgba8, Data = output };
		}

		throw new NotSupportedException( $"{name}: unsupported pixel format (flags 0x{pfFlags:X}, {bitCount} bit)" );
	}

	static (int Count, int Size) AvailableMips( DdsFormat format, int width, int height, int mips, int available )
	{
		int total = 0, count = 0;
		for ( int level = 0, w = width, h = height; level < mips; level++, w = Math.Max( 1, w / 2 ), h = Math.Max( 1, h / 2 ) )
		{
			var size = MipSize( format, w, h );
			if ( total + size > available ) break;
			total += size;
			count++;
		}
		return (count, total);
	}

	static byte Channel( uint pixel, uint mask )
	{
		if ( mask == 0 ) return 0;
		int shift = System.Numerics.BitOperations.TrailingZeroCount( mask );
		uint max = mask >> shift;
		return (byte)(((pixel & mask) >> shift) * 255 / max);
	}
}

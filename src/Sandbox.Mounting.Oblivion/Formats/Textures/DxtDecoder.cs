using System;
using System.Buffers.Binary;

namespace Oblivion.Formats.Textures;

/// <summary>Decodes a DDS file's top mip level to RGBA8 on the CPU, for textures the mount composes itself (the sky).</summary>
public static class DxtDecoder
{
	public static byte[] DecodeTopLevel( DdsFile dds )
	{
		int width = dds.Width, height = dds.Height;
		var src = dds.Level( 0 );
		var rgba = new byte[width * height * 4];
		if ( dds.Format == DdsFormat.Rgba8 )
		{
			src[..rgba.Length].CopyTo( rgba );
			return rgba;
		}

		int blockBytes = dds.Format == DdsFormat.Dxt1 ? 8 : 16;
		int blocksWide = Math.Max( 1, (width + 3) / 4 ), blocksHigh = Math.Max( 1, (height + 3) / 4 );
		Span<byte> colors = stackalloc byte[16];
		Span<byte> alpha = stackalloc byte[16];
		Span<byte> palette = stackalloc byte[16];
		for ( int by = 0; by < blocksHigh; by++ )
		for ( int bx = 0; bx < blocksWide; bx++ )
		{
			var block = src.Slice( (by * blocksWide + bx) * blockBytes, blockBytes );
			var colorBlock = dds.Format == DdsFormat.Dxt1 ? block : block[8..];
			bool opaqueOnly = dds.Format != DdsFormat.Dxt1;
			DecodeColors( colorBlock, colors, opaqueOnly, palette );

			if ( dds.Format == DdsFormat.Dxt3 )
				for ( int i = 0; i < 16; i++ )
					alpha[i] = (byte)(((block[i / 2] >> (4 * (i & 1))) & 0xF) * 17);
			else if ( dds.Format == DdsFormat.Dxt5 )
				DecodeAlpha5( block, alpha );

			for ( int i = 0; i < 16; i++ )
			{
				int x = bx * 4 + (i & 3), y = by * 4 + (i >> 2);
				if ( x >= width || y >= height ) continue;
				int o = (y * width + x) * 4, c = colors[i];
				rgba[o] = palette[c * 4]; rgba[o + 1] = palette[c * 4 + 1]; rgba[o + 2] = palette[c * 4 + 2];
				rgba[o + 3] = dds.Format == DdsFormat.Dxt1 ? palette[c * 4 + 3] : alpha[i];
			}
		}
		return rgba;
	}

	static void DecodeColors( ReadOnlySpan<byte> block, Span<byte> indices, bool fourColors, Span<byte> palette )
	{
		ushort c0 = BinaryPrimitives.ReadUInt16LittleEndian( block ), c1 = BinaryPrimitives.ReadUInt16LittleEndian( block[2..] );
		palette.Clear();
		Expand( c0, palette, 0 ); Expand( c1, palette, 4 );
		if ( fourColors || c0 > c1 )
			for ( int k = 0; k < 3; k++ )
			{
				palette[8 + k] = (byte)((2 * palette[k] + palette[4 + k] + 1) / 3);
				palette[12 + k] = (byte)((palette[k] + 2 * palette[4 + k] + 1) / 3);
			}
		else
			for ( int k = 0; k < 3; k++ )
				palette[8 + k] = (byte)((palette[k] + palette[4 + k]) / 2);
		palette[3] = palette[7] = palette[11] = 255;
		palette[15] = (byte)(fourColors || c0 > c1 ? 255 : 0);
		uint bits = BinaryPrimitives.ReadUInt32LittleEndian( block[4..] );
		for ( int i = 0; i < 16; i++ )
			indices[i] = (byte)((bits >> (2 * i)) & 3);
	}

	static void Expand( ushort c, Span<byte> palette, int o )
	{
		palette[o] = (byte)(((c >> 11) & 31) * 255 / 31);
		palette[o + 1] = (byte)(((c >> 5) & 63) * 255 / 63);
		palette[o + 2] = (byte)((c & 31) * 255 / 31);
	}

	static void DecodeAlpha5( ReadOnlySpan<byte> block, Span<byte> alpha )
	{
		int a0 = block[0], a1 = block[1];
		Span<int> values = stackalloc int[8];
		values[0] = a0; values[1] = a1;
		if ( a0 > a1 )
			for ( int i = 1; i < 7; i++ ) values[i + 1] = ((7 - i) * a0 + i * a1) / 7;
		else
		{
			for ( int i = 1; i < 5; i++ ) values[i + 1] = ((5 - i) * a0 + i * a1) / 5;
			values[6] = 0; values[7] = 255;
		}
		ulong bits = 0;
		for ( int i = 0; i < 6; i++ )
			bits |= (ulong)block[2 + i] << (8 * i);
		for ( int i = 0; i < 16; i++ )
			alpha[i] = (byte)values[(int)((bits >> (3 * i)) & 7)];
	}
}

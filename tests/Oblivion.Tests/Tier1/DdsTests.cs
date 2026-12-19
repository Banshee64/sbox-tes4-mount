using Oblivion.Formats.Textures;
using Oblivion.Tests.Support;

namespace Oblivion.Tests.Tier1;

[Trait( "Category", "Synthetic" )]
public class DdsTests
{
	[Fact]
	public void ReadsDxt1WithItsMipChain()
	{
		// 8x8 DXT1: 32 + 8 + 8 + 8 bytes for 8x8, 4x4, 2x2, 1x1.
		var payload = new byte[32 + 8 + 8 + 8];
		var dds = DdsFile.Read( TestFiles.DdsHeader( 8, 8, 4, "DXT1" ).Concat( payload ).ToArray() );
		Assert.Equal( (8, 8, 4, DdsFormat.Dxt1, 56), (dds.Width, dds.Height, dds.MipCount, dds.Format, dds.Data.Length) );
	}

	[Fact]
	public void ReordersMipsSmallestFirstForUpload()
	{
		// 8x8 RGBA: levels of 256, 64, 16 and 4 bytes, each filled with its level number.
		var header = TestFiles.DdsHeader( 8, 8, 4, bitCount: 32, r: 0xFF, g: 0xFF00, b: 0xFF0000, a: 0xFF000000 );
		var payload = new byte[256 + 64 + 16 + 4];
		payload.AsSpan( 256, 64 ).Fill( 1 );
		payload.AsSpan( 320, 16 ).Fill( 2 );
		payload.AsSpan( 336, 4 ).Fill( 3 );
		var dds = DdsFile.Read( header.Concat( payload ).ToArray() );

		var upload = dds.MipsSmallestFirst();
		Assert.Equal( dds.Data.Length, upload.Length );
		Assert.All( upload[..4], b => Assert.Equal( 3, b ) );
		Assert.All( upload[4..20], b => Assert.Equal( 2, b ) );
		Assert.All( upload[20..84], b => Assert.Equal( 1, b ) );
		Assert.All( upload[84..], b => Assert.Equal( 0, b ) );
	}

	[Fact]
	public void KeepsOnlyCompleteMipsWhenTruncated()
	{
		var dds = DdsFile.Read( TestFiles.DdsHeader( 8, 8, 4, "DXT5" ).Concat( new byte[64 + 10] ).ToArray() );
		Assert.Equal( 1, dds.MipCount );
		Assert.Equal( 64, dds.Data.Length );
	}

	[Fact]
	public void ConvertsBgr24ToRgba()
	{
		var header = TestFiles.DdsHeader( 2, 1, 1, bitCount: 24, r: 0xFF0000, g: 0x00FF00, b: 0x0000FF );
		var dds = DdsFile.Read( header.Concat( new byte[] { 0x10, 0x20, 0x30, 0x01, 0x02, 0x03 } ).ToArray() );
		Assert.Equal( DdsFormat.Rgba8, dds.Format );
		Assert.Equal( new byte[] { 0x30, 0x20, 0x10, 255, 0x03, 0x02, 0x01, 255 }, dds.Data );
	}

	[Fact]
	public void ExpandsLuminanceToGrey()
	{
		var header = TestFiles.DdsHeader( 2, 1, 1, bitCount: 8, r: 0xFF );
		header[80] = 0; header[82] = 0x02; // DDPF_LUMINANCE instead of DDPF_RGB
		var dds = DdsFile.Read( header.Concat( new byte[] { 0x40, 0xFF } ).ToArray() );
		Assert.Equal( new byte[] { 0x40, 0x40, 0x40, 255, 0xFF, 0xFF, 0xFF, 255 }, dds.Data );
	}

	[Fact]
	public void RejectsUnknownFormats()
	{
		Assert.Throws<NotSupportedException>( () => DdsFile.Read( TestFiles.DdsHeader( 4, 4, 1, "ATI2" ).Concat( new byte[16] ).ToArray() ) );
	}
}

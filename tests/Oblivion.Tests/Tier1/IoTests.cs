using Oblivion.Formats.IO;
using Oblivion.Tests.Support;

namespace Oblivion.Tests.Tier1;

[Trait( "Category", "Synthetic" )]
public class IoTests
{
	static readonly byte[] Text = Enumerable.Range( 0, 1000 ).Select( i => (byte)(i % 7) ).ToArray();

	[Fact]
	public void InflatesExactly()
	{
		Assert.Equal( Text, Zlib.Inflate( TestFiles.ZlibCompress( Text ), Text.Length, "test" ) );
	}

	[Fact]
	public void RejectsATruncatedStream()
	{
		var compressed = TestFiles.ZlibCompress( Enumerable.Range( 0, 5000 ).Select( i => (byte)(i * 31 % 251) ).ToArray() );
		Assert.Throws<InvalidDataException>( () => Zlib.Inflate( compressed.AsSpan( 0, compressed.Length / 2 ), 5000, "test" ) );
	}

	[Fact]
	public void RejectsMoreOutputThanDeclared()
	{
		Assert.Throws<InvalidDataException>( () => Zlib.Inflate( TestFiles.ZlibCompress( Text ), Text.Length / 2, "test" ) );
	}

	[Fact]
	public void RejectsImplausibleDeclaredSizesBeforeAllocating()
	{
		var compressed = TestFiles.ZlibCompress( Text );
		Assert.Throws<InvalidDataException>( () => Zlib.Inflate( compressed, int.MaxValue, "test" ) );
		Assert.Throws<InvalidDataException>( () => Zlib.Inflate( compressed, compressed.Length * 2000, "test" ) );
	}

	[Fact]
	public void ChecksReadRangesBeforeAllocating()
	{
		var source = new MemoryByteSource( new byte[16] );
		Assert.Throws<EndOfStreamException>( () => source.ReadBytes( 0, int.MaxValue ) );
		Assert.Throws<EndOfStreamException>( () => source.ReadBytes( long.MaxValue - 2, 8 ) );
		Assert.Throws<EndOfStreamException>( () => source.ReadBytes( 0, -1 ) );
		Assert.Equal( 16, source.ReadBytes( 0, 16 ).Length );
	}
}

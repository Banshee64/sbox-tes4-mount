using System.Buffers.Binary;
using System.Text;
using Oblivion.Formats.FaceGen;

namespace Oblivion.Tests.Tier1;

[Trait( "Category", "Synthetic" )]
public class FaceGenFileTests
{
	static byte[] Header( string magic, int size, params int[] counts )
	{
		var bytes = new byte[size];
		Encoding.ASCII.GetBytes( magic, bytes );
		for ( int i = 0; i < counts.Length; i++ )
			BinaryPrimitives.WriteInt32LittleEndian( bytes.AsSpan( 8 + i * 4 ), counts[i] );
		return bytes;
	}

	[Fact]
	public void RejectsEgmModeCountsThatOverflow()
	{
		Assert.Throws<InvalidDataException>( () => EgmFile.Read( Header( "FREGM002", 64 + 10, 1, int.MaxValue, int.MaxValue ) ) );
	}

	[Fact]
	public void ReadsAMinimalTri()
	{
		var tri = TriFile.Read( Header( "FRTRI003", 64 + 12, 1 ) );
		Assert.Equal( 1, tri.VertexCount );
		Assert.Empty( tri.Differences );
	}

	[Theory]
	[InlineData( 1, -1 )] // negative triangles
	[InlineData( 3, -5 )] // negative labelled vertices
	[InlineData( 1, int.MaxValue )] // triangles past the end
	public void RejectsBadTriCounts( int field, int value )
	{
		var bytes = Header( "FRTRI003", 64 + 12, 1 );
		BinaryPrimitives.WriteInt32LittleEndian( bytes.AsSpan( 8 + field * 4 ), value );
		Assert.Throws<InvalidDataException>( () => TriFile.Read( bytes ) );
	}

	[Fact]
	public void RejectsMorphCountsTheFileCantHold()
	{
		var bytes = Header( "FRTRI003", 64 + 12, 1 );
		BinaryPrimitives.WriteInt32LittleEndian( bytes.AsSpan( 36 ), int.MaxValue ); // differences
		Assert.Throws<InvalidDataException>( () => TriFile.Read( bytes ) );
	}
}

using System.Buffers.Binary;
using System.Text;
using Oblivion.Formats.Bsa;
using Oblivion.Formats.IO;
using Oblivion.Tests.Support;

namespace Oblivion.Tests.Tier1;

[Trait( "Category", "Synthetic" )]
public class BsaTests
{
	static readonly (string, byte[])[] Files =
	[
		("Textures/Landscape/Grass01.dds", Encoding.ASCII.GetBytes( new string( 'g', 5000 ) )),
		("textures/landscape/dirt01.dds", Encoding.ASCII.GetBytes( "dirt" )),
		("meshes/rocks/rock01.nif", Enumerable.Range( 0, 256 ).Select( i => (byte)i ).ToArray()),
	];

	[Theory]
	[InlineData( false )]
	[InlineData( true )]
	public void ReadsEveryFileBack( bool compressedByDefault )
	{
		var bytes = TestFiles.Bsa( Files, compressedByDefault, new HashSet<string> { "textures/landscape/dirt01.dds" } );
		using var archive = BsaArchive.Open( new MemoryByteSource( bytes ), "test.bsa" );

		Assert.Equal( 103u, archive.Version );
		Assert.Equal( 3, archive.Files.Count );
		foreach ( var (path, data) in Files )
		{
			Assert.True( archive.TryGet( path, out var file ), path );
			Assert.Equal( data, file.Read() );
		}

		Assert.True( archive.TryGet( @"TEXTURES\LANDSCAPE\DIRT01.DDS", out var dirt ) );
		Assert.Equal( !compressedByDefault, dirt.IsCompressed );
	}

	[Fact]
	public void LaterArchivesOverrideEarlierOnes()
	{
		using var set = new ArchiveSet();
		set.Add( BsaArchive.Open( new MemoryByteSource( TestFiles.Bsa( [("a/x.txt", "first"u8.ToArray())], false ) ), "1.bsa" ) );
		set.Add( BsaArchive.Open( new MemoryByteSource( TestFiles.Bsa( [("a/x.txt", "second"u8.ToArray()), ("a/y.txt", "y"u8.ToArray())], true ) ), "2.bsa" ) );

		Assert.Equal( "second", Encoding.ASCII.GetString( set.Read( "a/x.txt" ) ) );
		Assert.Equal( 2, set.Under( "a" ).Count() );
		Assert.Null( set.Read( "a/missing.txt" ) );
	}

	[Fact]
	public void RejectsOtherVersions()
	{
		var bytes = TestFiles.Bsa( Files, false );
		bytes[4] = 105;
		Assert.Throws<NotSupportedException>( () => BsaArchive.Open( new MemoryByteSource( bytes ), "sse.bsa" ) );
	}

	static (byte[] Bytes, int FileRecord) OneFile( byte[] data, bool compressed = false )
	{
		var bytes = TestFiles.Bsa( [("a/b.txt", data)], compressed );
		// header (36), one folder record (16), the folder's name ("a": length byte, 'a', 0), then its file record
		return (bytes, 36 + 16 + 3);
	}

	[Fact]
	public void RejectsFolderFileCountsPastTheHeader()
	{
		var (bytes, _) = OneFile( "x"u8.ToArray() );
		BinaryPrimitives.WriteInt32LittleEndian( bytes.AsSpan( 36 + 8 ), int.MaxValue );
		Assert.Throws<InvalidDataException>( () => BsaArchive.Open( new MemoryByteSource( bytes ), "bad.bsa" ) );
	}

	[Fact]
	public void RejectsFolderRecordsPointingElsewhere()
	{
		var (bytes, _) = OneFile( "x"u8.ToArray() );
		BinaryPrimitives.WriteUInt32LittleEndian( bytes.AsSpan( 36 + 12 ), 0x12345 );
		Assert.Throws<InvalidDataException>( () => BsaArchive.Open( new MemoryByteSource( bytes ), "bad.bsa" ) );
	}

	[Fact]
	public void RejectsADirectoryPastTheEnd()
	{
		var (bytes, _) = OneFile( "x"u8.ToArray() );
		BinaryPrimitives.WriteInt32LittleEndian( bytes.AsSpan( 28 ), int.MaxValue ); // total file name length
		Assert.Throws<InvalidDataException>( () => BsaArchive.Open( new MemoryByteSource( bytes ), "bad.bsa" ) );
	}

	[Fact]
	public void IgnoresTheUnusedTopBitOfAFileSize()
	{
		var (bytes, record) = OneFile( "hello"u8.ToArray() );
		bytes[record + 8 + 3] |= 0x80;
		using var archive = BsaArchive.Open( new MemoryByteSource( bytes ), "test.bsa" );
		Assert.True( archive.TryGet( "a/b.txt", out var file ) );
		Assert.Equal( 5, file.StoredSize );
		Assert.Equal( "hello"u8.ToArray(), file.Read() );
	}

	[Fact]
	public void RejectsAnEmbeddedNameLongerThanItsEntry()
	{
		var (bytes, _) = OneFile( [200, 1, 2] ); // v104 embedded names: a 200-byte name in a 3-byte entry
		bytes[4] = 104;
		bytes[13] |= 0x01; // archive flags 0x100
		using var archive = BsaArchive.Open( new MemoryByteSource( bytes ), "fo3.bsa" );
		Assert.True( archive.TryGet( "a/b.txt", out var file ) );
		Assert.Throws<InvalidDataException>( () => file.Read() );
	}
}

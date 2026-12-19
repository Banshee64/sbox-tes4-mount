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
}

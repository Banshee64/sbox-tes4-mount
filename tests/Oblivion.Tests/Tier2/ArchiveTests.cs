using Oblivion.Formats.Bsa;
using Oblivion.Formats.Textures;
using Oblivion.Tests.Support;

namespace Oblivion.Tests.Tier2;

[Trait( "Category", "Oblivion" )]
public class ArchiveTests
{
	[SkippableFact]
	public void VanillaArchivesOpen()
	{
		OblivionData.Require();
		Assert.Equal( ArchiveSet.VanillaArchives.Length, OblivionData.Archives.Archives.Count );
		Assert.All( OblivionData.Archives.Archives, a => Assert.Equal( BsaArchive.VersionOblivion, a.Version ) );
		Assert.True( OblivionData.Archives.Count > 100_000 );
	}

	[SkippableFact]
	public void SampledFilesReadFromEveryArchive()
	{
		OblivionData.Require();
		foreach ( var archive in OblivionData.Archives.Archives )
		{
			var files = archive.Files.ToList();
			long total = 0;
			for ( int i = 0; i < files.Count; i += Math.Max( 1, files.Count / 50 ) )
				total += files[i].Read().Length;
			Assert.True( total > 0, $"{archive.Name}: sampled files are all empty" );

			// Empty files exist (e.g. compressed zero-length entries) and must read as empty, not fail.
			foreach ( var empty in files.Where( f => f.IsCompressed && f.StoredSize == 4 ) )
				Assert.Empty( empty.Read() );
		}
	}

	[SkippableFact]
	public void EveryLandscapeTextureDecodes()
	{
		OblivionData.Require();
		var textures = OblivionData.Archives.Under( "textures/landscape" ).Where( f => f.Path.EndsWith( ".dds" ) ).ToList();
		Assert.True( textures.Count > 200 );
		foreach ( var file in textures )
		{
			var dds = DdsFile.Read( file.Read(), file.Path );
			Assert.True( dds.Width >= 4 && dds.Height >= 4, file.Path );
			Assert.True( dds.MipCount >= 1, file.Path );
			Assert.Equal( dds.Data.Length, Enumerable.Range( 0, dds.MipCount ).Sum( dds.LevelSize ) );
		}
	}
}

using Oblivion.Formats.Nif;
using Oblivion.Formats.Textures;
using Oblivion.Tests.Support;

namespace Oblivion.Tests.Tier2;

/// <summary>Vanilla files the format readers once rejected.</summary>
[Trait( "Category", "Oblivion" )]
public class VanillaFormatTests
{
	static NifFile Nif( string path ) => NifFile.Read( OblivionData.Archives.Read( path ) ?? throw new FileNotFoundException( path ) );

	[SkippableTheory]
	[InlineData( "meshes/sky/rainheavy.nif" )]
	[InlineData( "meshes/sky/rainlight.nif" )]
	public void MeshParticleRainReads( string path )
	{
		OblivionData.Require();
		var nif = Nif( path );
		Assert.True( nif.Complete, nif.StoppedAt );
		var data = nif.Blocks.OfType<NifPSysData>().Where( d => d.Type == "NiMeshPSysData" ).ToList();
		Assert.NotEmpty( data );
		Assert.All( data, d => Assert.IsType<NifNode>( nif.Get<NifBlock>( d.ParticleMeshes ) ) );
		Assert.Contains( nif.Blocks, b => b is NifPSysMeshUpdateModifier );
	}

	[SkippableTheory]
	[InlineData( "meshes/landscape/vine01.nif" )]
	[InlineData( "meshes/landscape/vine02.nif" )]
	public void Version10_1_0_101VinesRead( string path )
	{
		OblivionData.Require();
		var nif = Nif( path );
		Assert.Equal( 0x0A010065u, nif.Version );
		Assert.True( nif.Complete, nif.StoppedAt );
		var part = Assert.Single( NifModel.Build( nif ).Parts );
		Assert.NotNull( part.Texture );
		Assert.True( part.Indices.Length > 0 );
	}

	[SkippableFact]
	public void SixteenBitTexturesDecode()
	{
		OblivionData.Require();
		const string path = "textures/menus/icons/magic/illusion_icon00.dds";
		var dds = DdsFile.Read( OblivionData.Archives.Read( path ) ?? throw new FileNotFoundException( path ), path );
		Assert.Equal( DdsFormat.Rgba8, dds.Format );
		Assert.True( dds.Width > 0 && dds.Height > 0 );
		Assert.Equal( dds.Width * dds.Height * 4, dds.Level( 0 ).Length );
		Assert.Contains( dds.Level( 0 ).ToArray().Where( ( _, i ) => i % 4 == 3 ), a => a != 255 ); // its alpha survives
	}

	[SkippableFact]
	public void OldSkinDataReadsPastItsPartitionRef()
	{
		OblivionData.Require();
		// 10.0.1.2: NiSkinData still holds the skin partition ref, and NiSkinPartition has no "has" flags yet
		var nif = Nif( "meshes/creatures/minotaur/minotaurold.nif" );
		var skin = Assert.Single( nif.Blocks.OfType<NifSkinData>() );
		Assert.NotEmpty( skin.Bones );
		Assert.All( skin.Bones, b => Assert.All( b.Weights, w => Assert.InRange( w.Weight, 0, 1.0001f ) ) );
		Assert.Contains( nif.Blocks, b => b.Type == "NiSkinPartition" );
	}
}

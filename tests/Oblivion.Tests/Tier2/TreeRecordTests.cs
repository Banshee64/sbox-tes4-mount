using Oblivion.Formats.SpeedTree;
using Oblivion.Formats.World;
using Oblivion.Tests.Support;
using Xunit.Abstractions;

namespace Oblivion.Tests.Tier2;

[Trait( "Category", "Oblivion" )]
public class TreeRecordTests( ITestOutputHelper output )
{
	[SkippableFact]
	public void TreesHaveSpeedTreesSeedsAndBillboards()
	{
		OblivionData.Require();
		var trees = Trees.Read( OblivionData.Master );
		int spt = trees.Values.Count( t => OblivionData.Archives.TryGet( t.SpeedTreePath, out _ ) );
		int billboards = trees.Values.Count( t => t.HasDistantBillboard && OblivionData.Archives.TryGet( t.BillboardTexture, out _ ) );
		int distant = trees.Values.Count( t => t.HasDistantBillboard );
		output.WriteLine( $"{trees.Count} trees, {spt} with their .spt, {distant} large enough for a billboard, {billboards} of them with it" );
		foreach ( var t in trees.Values.Where( t => t.HasDistantBillboard && !OblivionData.Archives.TryGet( t.BillboardTexture, out _ ) ).Take( 5 ) )
			output.WriteLine( $"  no billboard: {t.EditorId} {t.BillboardTexture}" );
		var pine = trees.Values.First( t => t.Model.Contains( "WhitePineForest.spt", StringComparison.OrdinalIgnoreCase ) );
		output.WriteLine( $"{pine.EditorId}: {pine.SpeedTreePath}, {pine.Seeds.Length} seeds, billboard {pine.BillboardWidth}×{pine.BillboardHeight} {pine.BillboardTexture}" );

		Assert.Equal( 142, trees.Count );
		// Shivering Isles' trees (Dementia*, Mania*, and the D* bushes) are in Oblivion.esm, their files in the SI archives
		bool vanilla( TreeRecord t ) => !t.Model.TrimStart( '\\' ).StartsWith( "D", StringComparison.OrdinalIgnoreCase ) && !t.EditorId.StartsWith( "Mania" ) && !t.EditorId.StartsWith( "Dementia" );
		Assert.All( trees.Values.Where( vanilla ), t => Assert.True( OblivionData.Archives.TryGet( t.SpeedTreePath, out _ ), t.SpeedTreePath ) );
		Assert.All( trees.Values.Where( t => vanilla( t ) && t.HasDistantBillboard ), t => Assert.True( OblivionData.Archives.TryGet( t.BillboardTexture, out _ ), t.BillboardTexture ) );
		foreach ( var t in trees.Values.Where( t => vanilla( t ) && t.Seeds.Length == 0 ) ) output.WriteLine( $"  no seeds: {t.EditorId} {t.Model}" );
		Assert.True( trees.Values.Where( t => vanilla( t ) && !t.EditorId.StartsWith( "Test" ) ).All( t => t.Seeds.Length > 0 ) ); // two test trees have none: seed 0, as the game
	}

	/// <summary>Every vanilla tree grows from one of its seeds, with its bark and leaf textures found.</summary>
	[SkippableFact]
	public void VanillaTreesGrowWithTheirTextures()
	{
		OblivionData.Require();
		int grown = 0, leafy = 0, withNif = 0, capsules = 0;
		foreach ( var tree in Trees.Read( OblivionData.Master ).Values.Where( t => OblivionData.Archives.TryGet( t.SpeedTreePath, out _ ) ) )
		{
			var file = SpeedTreeFile.Load( OblivionData.Archives.Read( tree.SpeedTreePath ) );
			var g = file.Compute( SpeedTreeSettings.ForTree( tree.SeedFor( 0, tree.FormId ), tree.BranchDimming, tree.LeafDimming, tree.MinimumLeafAngle, tree.MaximumLeafAngle ) );
			var bark = "textures\\trees\\branches\\" + Path.ChangeExtension( g.Textures.Branch, ".dds" ).ToLowerInvariant();
			Assert.True( OblivionData.Archives.TryGet( bark, out _ ), $"{tree.EditorId}: {bark}" );
			if ( g.Leaves.Lods.Count > 0 && g.Leaves.Lods[0].Count > 0 )
			{
				Assert.True( tree.LeafTexture is { } leaf && OblivionData.Archives.TryGet( leaf, out _ ), $"{tree.EditorId}: leaf texture {tree.LeafTexture}" );
				var cards = g.Leaves.BuildCards( 0 );
				Assert.All( cards.WindInfo, w => Assert.InRange( (int)w.Z * 4 + 2, 0, g.Leaves.BillboardTable.Length - 1 ) );
				leafy++;
			}
			grown++;
			if ( OblivionData.Archives.TryGet( tree.CollisionModel, out _ ) )
			{
				var collision = Oblivion.Formats.Nif.NifModel.Build( Oblivion.Formats.Nif.NifFile.Read( OblivionData.Archives.Read( tree.CollisionModel ) ) ).Collision;
				Assert.False( collision.IsEmpty, tree.CollisionModel );
				withNif++;
			}
			else if ( g.TrunkLength > 64 ) { capsules++; Assert.InRange( g.TrunkWidth, 1, 400 ); }
		}
		output.WriteLine( $"{grown} trees grown, {leafy} with leaves, {withNif} with a collision model, {capsules} with a trunk capsule" );
		Assert.True( grown >= 100 );
	}
}

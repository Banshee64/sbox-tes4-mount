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
}

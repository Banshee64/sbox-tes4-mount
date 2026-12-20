using System.Numerics;
using Oblivion.Formats.SpeedTree;
using Oblivion.Formats.World;
using Oblivion.Tests.Support;
using Xunit.Abstractions;

namespace Oblivion.Tests.Tier2;

[Trait( "Category", "Oblivion" )]
public class SpeedTreeTests( ITestOutputHelper output )
{
	const uint FixedSeed = 12345;

	static List<(string Path, byte[] Data)> SptFiles() =>
		OblivionData.Archives.Under( "trees" )
			.Where( f => f.Path.EndsWith( ".spt", StringComparison.OrdinalIgnoreCase ) )
			.OrderBy( f => f.Path, StringComparer.Ordinal )
			.Select( f => (f.Path, f.Read()) )
			.ToList();

	[SkippableFact]
	public void EverySptParsesCompletely()
	{
		OblivionData.Require();
		var files = SptFiles();
		output.WriteLine( $"{files.Count} .spt files" );
		Assert.Equal( 113, files.Count );
		foreach ( var (path, data) in files )
		{
			var spt = SpeedTreeFile.Load( data );
			if ( spt.BytesConsumed != spt.Length || spt.StopToken is not null )
				output.WriteLine( $"  {path}: {spt.BytesConsumed}/{spt.Length} bytes, stopped at token {spt.StopToken}" );
			Assert.Equal( spt.Length, spt.BytesConsumed );
			Assert.Null( spt.StopToken );
			Assert.False( string.IsNullOrEmpty( spt.BranchTextureFilename ), path );
		}
	}

	[SkippableFact]
	public void EverySptComputesSaneGeometry()
	{
		OblivionData.Require();
		var trees = Trees.Read( OblivionData.Master ).Values
			.GroupBy( t => t.SpeedTreePath )
			.ToDictionary( g => g.Key, g => g.First() );
		int totalVertices = 0, totalLeaves = 0;
		var emptyBranchLods = new List<string>();
		foreach ( var (path, data) in SptFiles() )
		{
			var spt = SpeedTreeFile.Load( data );
			var settings = trees.TryGetValue( path.ToLowerInvariant(), out var tree )
				? SpeedTreeSettings.ForTree( FixedSeed, tree.BranchDimming, tree.LeafDimming, tree.MinimumLeafAngle, tree.MaximumLeafAngle )
				: new SpeedTreeSettings { Seed = FixedSeed };
			var geometry = spt.Compute( settings );

			var branches = geometry.Branches;
			Assert.True( branches.VertexCount > 0, $"{path}: no branch vertices" );
			Assert.True( branches.Lods.Count > 0, $"{path}: no branch LODs" );
			// a branch level whose radius variance exceeds its radius grows negative radii; when the tree's total branch
			// "volume" ends up negative, no branch reaches an LOD's target volume and SpeedTreeRT leaves every LOD empty
			if ( branches.Lods[0].TriangleCount == 0 )
				emptyBranchLods.Add( path );
			Assert.All( branches.Positions, p => Assert.True( Finite( p ), $"{path}: non-finite position" ) );
			Assert.All( branches.Normals, n => Assert.True( Finite( n ), $"{path}: non-finite normal" ) );
			Assert.All( branches.TexCoords, t => Assert.True( float.IsFinite( t.X ) && float.IsFinite( t.Y ), $"{path}: non-finite texcoord" ) );
			Assert.Equal( branches.VertexCount, branches.Normals.Length );
			Assert.Equal( branches.VertexCount, branches.Colors.Length );
			Assert.Equal( branches.VertexCount, branches.WindWeights.Length );
			foreach ( var lod in branches.Lods )
			{
				Assert.All( lod.Strip, i => Assert.True( i < branches.VertexCount, $"{path}: strip index out of range" ) );
				Assert.Equal( 0, lod.Triangles.Length % 3 );
			}
			CheckMesh( path, geometry.Fronds );

			var height = geometry.BoundsMax.Z - geometry.BoundsMin.Z;
			Assert.True( height is > 50 and < 20000, $"{path}: height {height}" );
			Assert.True( Finite( geometry.BoundsMin ) && Finite( geometry.BoundsMax ), $"{path}: bounds" );

			var leaves = geometry.Leaves;
			Assert.Equal( leaves.TextureCount * 2 * leaves.RockingGroups * 16, leaves.BillboardTable.Length );
			Assert.Equal( leaves.TextureCount * 2 * 8, leaves.TexCoordTable.Length );
			foreach ( var lod in leaves.Lods )
			{
				Assert.All( lod.Centers, c => Assert.True( Finite( c ), $"{path}: leaf center" ) );
				Assert.All( lod.LeafMapIndices, i => Assert.True( i < leaves.TextureCount * 2, $"{path}: leaf map index" ) );
				Assert.All( lod.ClusterIndices, i => Assert.True( i < leaves.TextureCount * 2 * leaves.RockingGroups, $"{path}: cluster index" ) );
			}
			if ( leaves.Lods.Count > 0 && leaves.Lods[0].Count > 0 )
			{
				var cards = leaves.BuildCards( 0 );
				Assert.Equal( leaves.Lods[0].Count * 4, cards.Positions.Length );
				Assert.All( cards.Indices, i => Assert.True( i < cards.Positions.Length ) );
			}

			totalVertices += branches.VertexCount;
			totalLeaves += leaves.Lods.Count > 0 ? leaves.Lods[0].Count : 0;
		}
		output.WriteLine( $"total: {totalVertices} branch vertices, {totalLeaves} leaves (LOD 0)" );
		output.WriteLine( $"{emptyBranchLods.Count} with no branch triangles: {string.Join( ", ", emptyBranchLods )}" );
		Assert.True( emptyBranchLods.Count < 10 );
	}

	[SkippableFact]
	public void SeedsAreDeterministic()
	{
		OblivionData.Require();
		var spt = SpeedTreeFile.Load( OblivionData.Archives.Read( @"trees\treecottonwoodsu.spt" ) );
		var a = spt.Compute( new SpeedTreeSettings { Seed = FixedSeed } );
		var b = spt.Compute( new SpeedTreeSettings { Seed = FixedSeed } );
		var c = spt.Compute( new SpeedTreeSettings { Seed = FixedSeed + 1 } );

		Assert.Equal( Fingerprint( a ), Fingerprint( b ) );
		Assert.NotEqual( Fingerprint( a ), Fingerprint( c ) );
		Assert.Equal( a.Branches.Positions, b.Branches.Positions );
		Assert.Equal( a.Leaves.Lods[0].Centers, b.Leaves.Lods[0].Centers );
	}

	[SkippableFact]
	public void PrintSummaries()
	{
		OblivionData.Require();
		var trees = Trees.Read( OblivionData.Master ).Values.ToList();
		foreach ( var name in new[] { "treecottonwoodsu.spt", "treewhitepineforest.spt", "treeenglishoakforestsu.spt", "shrubboxwood.spt", "shrubmugopine.spt" } )
		{
			var path = @"trees\" + name;
			if ( OblivionData.Archives.Read( path ) is not { } data )
			{
				output.WriteLine( $"{name}: not found" );
				continue;
			}
			var spt = SpeedTreeFile.Load( data );
			var tree = trees.FirstOrDefault( t => t.SpeedTreePath == path && t.Seeds.Length > 0 );
			var settings = tree is null
				? new SpeedTreeSettings()
				: SpeedTreeSettings.ForTree( tree.Seeds[0], tree.BranchDimming, tree.LeafDimming, tree.MinimumLeafAngle, tree.MaximumLeafAngle );
			var g = spt.Compute( settings );
			output.WriteLine( $"{name} (seed {g.Seed}, size {g.TreeSize:F1}, {spt.BranchLevelCount} branch levels, fronds {(spt.FrondsEnabled ? "on" : "off")}):" );
			output.WriteLine( $"  branches: {g.Branches.VertexCount} vertices, triangles per LOD [{string.Join( ", ", g.Branches.Lods.Select( l => l.TriangleCount ) )}]" );
			output.WriteLine( $"  fronds: {g.Fronds.VertexCount} vertices, triangles per LOD [{string.Join( ", ", g.Fronds.Lods.Select( l => l.TriangleCount ) )}]" );
			output.WriteLine( $"  leaves per LOD [{string.Join( ", ", g.Leaves.Lods.Select( l => l.Count ) )}], {g.Leaves.TextureCount} leaf maps, {g.Leaves.RockingGroups} rocking groups, sizes [{string.Join( ", ", g.Leaves.LodSizeAdjustments.Select( s => s.ToString( "F2" ) ) )}]" );
			output.WriteLine( $"  bounds {Format( g.BoundsMin )} .. {Format( g.BoundsMax )}, billboard {g.BillboardSize:F1}, trunk {g.TrunkWidth:F1} wide, {g.TrunkLength:F1} to first branch" );
			output.WriteLine( $"  textures: branch {g.Textures.Branch}, leaves [{string.Join( ", ", g.Textures.Leaves )}], composite {g.Textures.Composite}" );
		}
	}

	static void CheckMesh( string path, SpeedTreeMesh mesh )
	{
		Assert.All( mesh.Positions, p => Assert.True( Finite( p ), $"{path}: non-finite frond position" ) );
		foreach ( var lod in mesh.Lods )
			Assert.All( lod.Triangles, i => Assert.True( i < mesh.VertexCount, $"{path}: frond index out of range" ) );
	}

	static bool Finite( Vector3 v ) => float.IsFinite( v.X ) && float.IsFinite( v.Y ) && float.IsFinite( v.Z );

	static string Format( Vector3 v ) => $"({v.X:F1}, {v.Y:F1}, {v.Z:F1})";

	static int Fingerprint( SpeedTreeGeometry g )
	{
		var hash = new HashCode();
		foreach ( var p in g.Branches.Positions ) hash.Add( p );
		foreach ( var lod in g.Leaves.Lods )
			foreach ( var c in lod.Centers ) hash.Add( c );
		hash.Add( g.Branches.VertexCount );
		return hash.ToHashCode();
	}
}

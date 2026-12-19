using System.Numerics;
using Oblivion.Formats.World;
using Oblivion.Tests.Support;

namespace Oblivion.Tests.Tier2;

[Trait( "Category", "Oblivion" )]
public class TamrielLandTests
{
	static readonly Lazy<Dictionary<(int, int), LandData>> Lands = new( () =>
		OblivionData.Tamriel.Cells.ToDictionary( c => (c.X, c.Y), c => LandData.Decode( OblivionData.Master.ReadRecord( c.LandOffset ) ) ) );

	[SkippableFact]
	public void EveryCellHasFullLandData()
	{
		OblivionData.Require();
		Assert.All( Lands.Value, pair =>
		{
			var land = pair.Value;
			Assert.NotNull( land.Heights );
			Assert.NotNull( land.Normals );
			Assert.Equal( LandData.FlagHasHeights, land.Flags & LandData.FlagHasHeights );
			Assert.All( land.Heights, h => Assert.InRange( h, -8192f, 60000f ) );
		} );
	}

	/// <summary>
	/// Neighbouring cells store their shared edge twice. If the height decoding were wrong (row accumulation, sign, scale) the
	/// copies would disagree; vanilla data matches along every edge.
	/// </summary>
	[SkippableFact]
	public void NeighbouringCellsAgreeAlongSharedEdges()
	{
		OblivionData.Require();
		int edges = 0, mismatched = 0;
		foreach ( var ((x, y), land) in Lands.Value )
		{
			if ( Lands.Value.TryGetValue( (x + 1, y), out var east ) )
			{
				edges++;
				for ( int row = 0; row < LandData.Side; row++ )
					if ( land.Heights[row * LandData.Side + 32] != east.Heights[row * LandData.Side] ) { mismatched++; break; }
			}
			if ( Lands.Value.TryGetValue( (x, y + 1), out var north ) )
			{
				edges++;
				for ( int col = 0; col < LandData.Side; col++ )
					if ( land.Heights[32 * LandData.Side + col] != north.Heights[col] ) { mismatched++; break; }
			}
		}

		Assert.True( edges > 28_000, $"only {edges} shared edges" );
		Assert.True( mismatched <= edges / 1000, $"{mismatched} of {edges} shared edges disagree" );
	}

	[SkippableFact]
	public void NormalsPointUpAndAgreeWithTheSlope()
	{
		OblivionData.Require();
		Assert.True( OblivionData.Tamriel.TryGet( 0, 0, out var cell ) );
		var land = Lands.Value[(0, 0)];
		var agreeing = 0;
		for ( int y = 1; y < LandData.Side - 1; y++ )
		{
			for ( int x = 1; x < LandData.Side - 1; x++ )
			{
				var i = y * LandData.Side + x;
				var dx = (land.Heights[i + 1] - land.Heights[i - 1]) / (2 * LandData.Spacing);
				var dy = (land.Heights[i + LandData.Side] - land.Heights[i - LandData.Side]) / (2 * LandData.Spacing);
				var fromSlope = Vector3.Normalize( new Vector3( -dx, -dy, 1 ) );
				Assert.True( land.Normals[i].Z > 0 );
				if ( Vector3.Dot( fromSlope, land.Normals[i] ) > 0.95f ) agreeing++;
			}
		}
		Assert.True( agreeing > 31 * 31 * 0.9, $"only {agreeing} normals agree with the height field" );
	}

	[SkippableFact]
	public void TerrainMeshesBuildForEveryCell()
	{
		OblivionData.Require();
		int deepest = 0;
		foreach ( var land in Lands.Value.Values )
		{
			var quadrants = TerrainMesh.Build( land );
			Assert.All( quadrants, q => Assert.Equal( 1f, q.TextureWeights.Values.Sum(), 3 ) );
			foreach ( var q in quadrants )
			{
				deepest = Math.Max( deepest, q.Textures.Length - 1 );
				Assert.All( q.LayerOpacity, a => Assert.InRange( a, 0f, 1f ) );
			}
		}
		// Vanilla quadrants use up to eight alpha layers, the most the terrain shader blends: none is dropped.
		Assert.Equal( TerrainMesh.MaxAlphaLayers, deepest );
		Assert.All( Lands.Value.Values, land => Assert.All( Enumerable.Range( 0, 4 ),
			q => Assert.True( land.Layers.Count( l => l.Quadrant == q ) <= TerrainMesh.MaxAlphaLayers ) ) );
	}

	[SkippableFact]
	public void WaterIsAtSeaLevelExceptForLakes()
	{
		OblivionData.Require();
		var cells = OblivionData.Tamriel.Cells;
		Assert.All( cells, c => Assert.NotNull( c.EffectiveWaterHeight ) ); // every Tamriel cell has the water flag
		var raised = cells.Where( c => c.EffectiveWaterHeight != 0 ).ToList();
		Assert.InRange( raised.Count, 100, 200 );                          // 123 lake cells in vanilla
		Assert.All( raised, c => Assert.InRange( c.EffectiveWaterHeight.Value, -1000f, 30000f ) );
	}
}

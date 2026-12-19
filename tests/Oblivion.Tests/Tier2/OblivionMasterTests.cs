using Oblivion.Formats.World;
using Oblivion.Tests.Support;

namespace Oblivion.Tests.Tier2;

/// <summary>Oblivion.esm as shipped on Steam (1.2.0416).</summary>
[Trait( "Category", "Oblivion" )]
public class OblivionMasterTests
{
	[SkippableFact]
	public void HeaderIsTheVanillaMaster()
	{
		OblivionData.Require();
		var master = OblivionData.Master;
		Assert.True( master.IsMaster );
		Assert.Equal( 1.0f, master.Version );
		Assert.Empty( master.Masters );
		Assert.Equal( 1_252_095, master.RecordCount );
	}

	[SkippableFact]
	public void TamrielIsTheBaseWorldspace()
	{
		OblivionData.Require();
		var tamriel = OblivionData.Worlds.Single( w => w.FormId == WorldSpace.TamrielFormId );
		Assert.Equal( "Tamriel", tamriel.EditorId );
		Assert.Equal( 0u, tamriel.ParentFormId );
		Assert.Equal( new System.Numerics.Vector2( -262144, -282624 ), tamriel.BoundsMin );
		Assert.Equal( new System.Numerics.Vector2( 286720, 245760 ), tamriel.BoundsMax );

		// City worldspaces are children of Tamriel.
		Assert.Contains( OblivionData.Worlds, w => w.EditorId == "BrumaWorld" && w.ParentFormId == WorldSpace.TamrielFormId );
	}

	[SkippableFact]
	public void TamrielCellGridMatchesTheWorldBounds()
	{
		OblivionData.Require();
		var cells = OblivionData.Tamriel;
		Assert.Equal( 14_686, cells.Count );
		Assert.Equal( (-64, -69, 69, 59), (cells.MinX, cells.MinY, cells.MaxX, cells.MaxY) );
		Assert.All( cells.Cells, c => Assert.True( c.HasLand, $"({c.X},{c.Y}) has no LAND" ) );
		Assert.NotNull( cells.PersistentCell );

		// The grid is exactly the WRLD object bounds.
		var world = cells.World;
		Assert.Equal( world.BoundsMin.Value.X, cells.MinX * CellEntry.Size );
		Assert.Equal( world.BoundsMax.Value.Y, (cells.MaxY + 1) * CellEntry.Size );
	}

	[SkippableTheory]
	[InlineData( 4, 15, "ICStables01" )]
	[InlineData( 3, 15, "ICTalosBridge01" )]
	[InlineData( 0, 7, "VindaselExterior" )]
	[InlineData( 1, 2, "FortRoebeckExterior" )]
	public void KnownCellsSitAtTheirGridPositions( int x, int y, string editorId )
	{
		OblivionData.Require();
		Assert.True( OblivionData.Tamriel.TryGet( x, y, out var cell ) );
		Assert.Equal( editorId, cell.EditorId );
	}

	[SkippableFact]
	public void LandTexturesUsedByTamrielAreInTheVanillaArchives()
	{
		OblivionData.Require();
		var used = new HashSet<uint>();
		foreach ( var cell in OblivionData.Tamriel.Cells )
		{
			var land = LandData.Decode( OblivionData.Master.ReadRecord( cell.LandOffset ) );
			used.UnionWith( land.BaseTextures.Where( t => t != 0 ) );
			used.UnionWith( land.Layers.Select( l => l.TextureFormId ).Where( t => t != 0 ) );
		}

		Assert.True( used.Count > 50, $"only {used.Count} land textures in use" );
		var missing = used.Where( id => !OblivionData.LandTextures.TryGetValue( id, out var t ) || !OblivionData.Archives.TryGet( t.TexturePath, out _ ) )
			.Select( id => $"{id:X8}" ).ToList();
		Assert.Empty( missing );
		Assert.True( OblivionData.Archives.TryGet( LandTextures.DefaultPath, out _ ) );
	}
}

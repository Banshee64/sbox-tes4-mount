using Oblivion.Formats.IO;
using Oblivion.Formats.Plugin;
using Oblivion.Formats.World;
using Oblivion.Tests.Support;
using static Oblivion.Tests.Support.TestFiles;

namespace Oblivion.Tests.Tier1;

[Trait( "Category", "Synthetic" )]
public class PluginTests
{
	[Fact]
	public void ReadsHeaderAndMasters()
	{
		using var plugin = PluginFile.Open( new MemoryByteSource( Header( "Oblivion.esm" ) ), "test.esp" );
		Assert.Equal( 1.0f, plugin.Version );
		Assert.True( plugin.IsMaster );
		Assert.Equal( ["Oblivion.esm"], plugin.Masters );
		Assert.Empty( plugin.TopLevel() );
	}

	[Fact]
	public void DecompressesRecordsAndAppliesSizeOverrides()
	{
		var big = Enumerable.Range( 0, 70000 ).Select( i => (byte)(i * 7) ).ToArray();
		var xxxx = Subrecord( "XXXX", Int32s( big.Length ) );
		var oversized = new byte[6 + big.Length];
		"DATA"u8.CopyTo( oversized );
		big.CopyTo( oversized, 6 ); // size field left at 0, as the engine writes it after XXXX

		var file = Header()
			.Concat( Group( FourCC.Of( "STAT" ), GroupType.Top,
				Record( "STAT", 0x10, RecordHeader.FlagCompressed, Subrecord( "EDID", ZString( "Packed" ) ), xxxx, oversized ),
				Record( "STAT", 0x11, 0, Subrecord( "EDID", ZString( "Plain" ) ) ) ) )
			.ToArray();

		using var plugin = PluginFile.Open( new MemoryByteSource( file ), "test.esp" );
		var group = Assert.Single( plugin.TopLevel() );
		var records = plugin.Children( group ).Select( e => plugin.ReadRecord( e.Offset ) ).ToList();

		Assert.Equal( ["Packed", "Plain"], records.Select( r => r.EditorId ) );
		Assert.True( records[0].Header.IsCompressed );
		var data = records[0].Find( FourCC.DATA );
		Assert.NotNull( data );
		Assert.Equal( big, data.Value.Data.ToArray() );
	}

	[Fact]
	public void IndexesAWorldspaceCellGrid()
	{
		const uint world = 0x3C;
		byte[] Cell( uint id, int x, int y, string name, bool land ) =>
			Record( "CELL", id, 0, Subrecord( "EDID", ZString( name ) ), Subrecord( "DATA", [0x02] ), Subrecord( "XCLC", Int32s( x, y ) ) )
				.Concat( Group( id, GroupType.CellChildren,
					Group( id, GroupType.CellTemporaryChildren,
						land ? Record( "LAND", id + 0x1000, 0, Subrecord( "DATA", Int32s( 1 ) ) ) : [],
						Record( "REFR", id + 0x2000, 0, Subrecord( "NAME", Int32s( 7 ) ) ) ) ) )
				.ToArray();

		var file = Header()
			.Concat( Group( FourCC.WRLD, GroupType.Top,
				Record( "WRLD", world, 0, Subrecord( "EDID", ZString( "Tamriel" ) ), Subrecord( "NAM0", Floats( -4096, -4096 ) ), Subrecord( "NAM9", Floats( 8192, 4096 ) ) ),
				Group( world, GroupType.WorldChildren,
					Record( "CELL", 0x100, 0, Subrecord( "DATA", [0x02] ), Subrecord( "XCLC", Int32s( 0, 0 ) ) ), // the persistent cell
					Group( 0x100, GroupType.CellChildren, Group( 0x100, GroupType.CellPersistentChildren, Record( "REFR", 0x101, 0x400 ) ) ),
					Group( GridLabel( 0, -1 ), GroupType.ExteriorCellBlock,
						Group( GridLabel( 0, -1 ), GroupType.ExteriorCellSubBlock,
							Cell( 0x200, 0, 0, "Origin", land: true ),
							Cell( 0x201, 1, 0, "East", land: true ) ),
						Group( GridLabel( -1, -1 ), GroupType.ExteriorCellSubBlock,
							Cell( 0x202, -1, -1, "SouthWest", land: false ) ) ) ) ) )
			.ToArray();

		using var plugin = PluginFile.Open( new MemoryByteSource( file ), "test.esm" );
		var tamriel = Assert.Single( WorldSpace.ReadAll( plugin ) );
		Assert.Equal( "Tamriel", tamriel.EditorId );
		Assert.Equal( new System.Numerics.Vector2( -4096, -4096 ), tamriel.BoundsMin );

		var cells = WorldCells.Index( plugin, tamriel );
		Assert.Equal( 3, cells.Count );
		Assert.Equal( 0x100u, cells.PersistentCell.FormId );
		Assert.Equal( (-1, -1, 1, 0), (cells.MinX, cells.MinY, cells.MaxX, cells.MaxY) );

		Assert.True( cells.TryGet( 1, 0, out var east ) );
		Assert.Equal( "East", east.EditorId );
		Assert.True( east.HasLand && east.HasWater );
		Assert.Equal( 0x1201u, plugin.ReadRecord( east.LandOffset ).FormId );

		Assert.True( cells.TryGet( -1, -1, out var southWest ) );
		Assert.False( southWest.HasLand );
		Assert.True( southWest.TemporaryGroupOffset > 0 );

		Assert.Equal( (-1, -1), WorldCells.CellAt( -0.5f, -4096f ) );
		Assert.Equal( (1, 0), WorldCells.CellAt( 4096f, 4095.9f ) );
	}

	[Fact]
	public void GroupLabelsHoldGridYThenX()
	{
		var header = new GroupHeader( 20, GridLabel( -3, 7 ), GroupType.ExteriorCellBlock, 0 );
		Assert.Equal( (-3, 7), header.GridLabel );
	}
}

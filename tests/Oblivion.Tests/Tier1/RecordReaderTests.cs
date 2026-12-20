using Oblivion.Formats.World;
using Oblivion.Tests.Support;
using static Oblivion.Tests.Support.TestFiles;

namespace Oblivion.Tests.Tier1;

[Trait( "Category", "Synthetic" )]
public class RecordReaderTests
{
	static Oblivion.Formats.Plugin.PluginFile Plugin( params byte[][] groups ) =>
		Oblivion.Formats.Plugin.PluginFile.Open( new Oblivion.Formats.IO.MemoryByteSource( Header().Concat( groups.SelectMany( g => g ) ).ToArray() ), "t.esp" );

	static uint Type( string s ) => Oblivion.Formats.Plugin.FourCC.Of( s );

	/// <summary>Short form-ID, hair colour and biped subrecords read zero-padded, as the game's GetChunkData does.</summary>
	[Fact]
	public void CharactersToleratesShortSubrecords()
	{
		using var plugin = Plugin(
			Group( Type( "ARMO" ), Oblivion.Formats.Plugin.GroupType.Top,
				Record( "ARMO", 0x10, 0, Subrecord( "EDID", ZString( "Cuirass" ) ), Subrecord( "BMDT", [0x04, 0x00] ), Subrecord( "MODL", ZString( "armor\\c.nif" ) ) ) ),
			Group( Type( "NPC_" ), Oblivion.Formats.Plugin.GroupType.Top,
				Record( "NPC_", 0x20, 0, Subrecord( "EDID", ZString( "Short" ) ), Subrecord( "RNAM", [0x34, 0x12] ), Subrecord( "HNAM", [] ),
					Subrecord( "ENAM", [1, 2, 3] ), Subrecord( "HCLR", [10, 20, 30] ) ),
				Record( "NPC_", 0x21, 0, Subrecord( "EDID", ZString( "Fine" ) ), Subrecord( "RNAM", Int32s( 0x1234 ) ) ) ) );
		var data = Characters.Read( plugin );
		Assert.Equal( 2, data.Npcs.Count );
		var npc = data.Npcs[0x20];
		Assert.Equal( (0x1234u, 0u, 0x030201u, 0x1E140Au), (npc.Race, npc.Hair, npc.Eyes, npc.HairColor) );
		Assert.Equal( 0x1234u, data.Npcs[0x21].Race );
		var cuirass = data.Wearables[0x10];
		Assert.Equal( 1 << Characters.UpperBody, cuirass.Slots );
		Assert.Equal( @"meshes\armor\c.nif", cuirass.MaleModel );
	}

	/// <summary>A leveled list that holds itself stops at the depth cap instead of overflowing the stack.</summary>
	[Fact]
	public void SelfReferencingLeveledListEnds()
	{
		var data = new ItemData();
		data.Leveled[0x100] = new LeveledItemList( 0x100, "Loop", 0, 0, [(1, 0x100u, 1)] );
		data.Leveled[0x101] = new LeveledItemList( 0x101, "LoopForEach", 0, LeveledItemList.MultCalc, [(1, 0x101u, 2)] );
		Assert.Empty( Equipment.CalculateLeveledList( data, 0x100, 10, 1, new Random( 1 ) ) );
		Assert.Empty( Equipment.CalculateLeveledList( data, 0x101, 10, 1, new Random( 1 ) ) );
		Assert.Equal( (0u, 0), Equipment.CalculateCurrentForm( data, data.Leveled[0x100], 10, true, new Random( 1 ) ) );
		Assert.Empty( Equipment.Resolve( data, [(0x100u, 1)], 10, new Random( 1 ) ) );
	}
}

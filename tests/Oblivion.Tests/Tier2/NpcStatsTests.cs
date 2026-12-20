using System.Buffers.Binary;
using Oblivion.Formats.Plugin;
using Oblivion.Formats.World;
using Oblivion.Tests.Support;
using Xunit.Abstractions;

namespace Oblivion.Tests.Tier2;

public class NpcStatsTests( ITestOutputHelper output )
{
	static readonly string[] MenuNpcs = { "ImperialLegionSoldier", "ImperialLegionForester", "BanditHighwayman01", "ArenaFan1", "Martin", "UrielSeptim" };

	static NpcStats ByEditorId( Dictionary<uint, NpcStats> npcs, string id ) =>
		npcs.Values.Single( n => string.Equals( n.EditorId, id, StringComparison.OrdinalIgnoreCase ) );

	[SkippableFact]
	public void FixedStatNpcsReadTheirRecordValues()
	{
		OblivionData.Require();
		var plugin = OblivionData.Master;
		var npcs = NpcStatsReader.Read( plugin );
		Assert.True( npcs.Count > 1000, $"{npcs.Count} NPCs" );

		// every NPC that neither auto-calculates nor levels with the player: DATA (21 skills, health u32, 8 attributes) and
		// ACBS (magicka, fatigue) exactly as stored
		var group = plugin.FindTopGroup( FourCC.Of( "NPC_" ) )!.Value;
		int fixedCount = 0;
		foreach ( var entry in plugin.Children( group ) )
		{
			if ( entry.IsGroup || entry.Record.IsDeleted ) continue;
			var record = plugin.ReadRecord( entry.Offset );
			var npc = npcs[record.FormId];
			if ( npc.AutoCalc || npc.PcLevelOffset || record.FormId == 7 ) continue;
			var data = record.Find( FourCC.Of( "DATA" ) )!.Value.Span;
			var acbs = record.Find( FourCC.Of( "ACBS" ) )!.Value.Span;
			Assert.Equal( 33, data.Length );
			Assert.False( npc.Calculated );
			for ( int i = 0; i < 21; i++ ) Assert.Equal( data[i], npc.Skills[i] );
			Assert.Equal( (int)BinaryPrimitives.ReadUInt32LittleEndian( data[21..] ), npc.Health );
			for ( int i = 0; i < 8; i++ ) Assert.Equal( data[25 + i], npc.Attributes[i] );
			Assert.Equal( BinaryPrimitives.ReadUInt16LittleEndian( acbs[4..] ), npc.Magicka );
			Assert.Equal( BinaryPrimitives.ReadUInt16LittleEndian( acbs[6..] ), npc.Fatigue );
			Assert.Equal( BinaryPrimitives.ReadInt16LittleEndian( acbs[10..] ), npc.Level );
			fixedCount++;
		}
		output.WriteLine( $"{npcs.Count} NPCs, {fixedCount} with fixed stats, {npcs.Values.Count( n => n.Calculated )} calculated" );
		Assert.True( fixedCount > 50 );
	}

	[SkippableFact]
	public void AutoCalcNpcsGetPlausibleStats()
	{
		OblivionData.Require();
		foreach ( var playerLevel in new[] { 1, 10, 30 } )
		{
			var npcs = NpcStatsReader.Read( OblivionData.Master, playerLevel );
			output.WriteLine( $"player level {playerLevel}" );
			foreach ( var id in MenuNpcs )
			{
				var n = ByEditorId( npcs, id );
				output.WriteLine( $"  {n.EditorId} '{n.Name}' lvl {n.Level} (record {n.RecordLevel}{(n.PcLevelOffset ? $", PC offset, min {n.CalcMinLevel} max {n.CalcMaxLevel}" : "")}) autocalc={n.AutoCalc} calc={n.Calculated} class {n.Class:X8} race {n.Race:X8}"
					+ $"\n    attr [{string.Join( ",", n.Attributes )}] skills [{string.Join( ",", n.Skills )}]"
					+ $"\n    Athletics {n.Skills[NpcStats.Athletics]} HandToHand {n.Skills[NpcStats.HandToHand]} Blade {n.Skills[NpcStats.Blade]} Blunt {n.Skills[NpcStats.Blunt]} Block {n.Skills[NpcStats.Block]} Sneak {n.Skills[NpcStats.Sneak]} Marksman {n.Skills[NpcStats.Marksman]}"
					+ $"\n    health {n.Health} magicka {n.Magicka} fatigue {n.Fatigue} aggression {n.Aggression} confidence {n.Confidence} energy {n.Energy} responsibility {n.Responsibility}" );
				Assert.InRange( n.Level, 1, 100 );
				Assert.All( n.Attributes, a => Assert.InRange( a, 1, 100 ) );
				Assert.All( n.Skills, a => Assert.InRange( a, 0, 100 ) );
				Assert.True( n.Health > 0 );
				if ( n.Calculated )
				{
					// fatigue is the sum of four attributes, magicka Intelligence × (1 + fNPCBaseMagickaMult)
					Assert.Equal( n.Attributes[NpcStats.Strength] + n.Attributes[NpcStats.Willpower] + n.Attributes[NpcStats.Agility] + n.Attributes[NpcStats.Endurance], n.Fatigue );
					Assert.True( n.Magicka >= n.Attributes[NpcStats.Intelligence] );
				}
			}

			// all calculated NPCs stay within the game's ranges
			foreach ( var n in npcs.Values.Where( n => n.Calculated && n.FormId != 7 ) )
			{
				Assert.All( n.Attributes, a => Assert.InRange( a, 0, 100 ) );
				Assert.All( n.Skills, a => Assert.InRange( a, 0, 100 ) );
				Assert.True( n.Health > 0, $"{n.EditorId} health {n.Health}" );
			}
		}

		// a soldier levelled with the player grows with the player
		var low = ByEditorId( NpcStatsReader.Read( OblivionData.Master, 1 ), "ImperialLegionSoldier" );
		var high = ByEditorId( NpcStatsReader.Read( OblivionData.Master, 20 ), "ImperialLegionSoldier" );
		if ( low.PcLevelOffset )
		{
			Assert.True( high.Level > low.Level );
			Assert.True( high.Health > low.Health );
		}
	}

	[SkippableFact]
	public void PcLevelOffsetIsClampedToCalcLevels()
	{
		OblivionData.Require();
		var npcs = NpcStatsReader.Read( OblivionData.Master, 100 );
		foreach ( var n in npcs.Values.Where( n => n.PcLevelOffset ) )
		{
			if ( n.CalcMaxLevel > 0 ) Assert.True( n.Level <= n.CalcMaxLevel, $"{n.EditorId}: {n.Level} > {n.CalcMaxLevel}" );
			Assert.True( n.Level >= 1 );
		}
		npcs = NpcStatsReader.Read( OblivionData.Master, 1 );
		foreach ( var n in npcs.Values.Where( n => n.PcLevelOffset && n.CalcMinLevel > 0 ) )
			Assert.True( n.Level >= n.CalcMinLevel, $"{n.EditorId}: {n.Level} < {n.CalcMinLevel}" );
	}
}

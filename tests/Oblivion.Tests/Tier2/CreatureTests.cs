using Oblivion.Formats.Nif;
using Oblivion.Formats.World;
using Oblivion.Tests.Support;
using Xunit.Abstractions;

namespace Oblivion.Tests.Tier2;

public class CreatureTests( ITestOutputHelper output )
{
	/// <summary>
	/// A player-levelled creature's level and damage (TESActorBaseData::GetLevel, TESCreature::GetAttackDamage): offset plus
	/// the player's level within calc min and max; DATA's Strength and Luck come through to the AI's stats.
	/// </summary>
	[SkippableFact]
	public void CreatureLevelsClampToCalcMinAndMax()
	{
		var c = new CreatureRecord( 1, "test", "test", @"meshes\x\skeleton.nif", [], [], 1, AttackDamage: 10, Level: -2, PcLevelOffset: true,
			CalcMinLevel: 3, CalcMaxLevel: 8 );
		Assert.Equal( 3, c.LevelAt( 1 ) );   // -1, raised to calc min
		Assert.Equal( 6, c.LevelAt( 8 ) );
		Assert.Equal( 8, c.LevelAt( 30 ) );  // 28, lowered to calc max
		Assert.Equal( 1, (c with { CalcMinLevel = 0 }).LevelAt( 1 ) ); // at least 1
		Assert.Equal( 18f, c.BaseDamage( 30, 1 ) );
		Assert.Equal( 14f, c.BaseDamage( 1, 1.5f ) ); // 10 + 1.5 × 3 = 14.5, kept whole
		Assert.Equal( 10f, (c with { PcLevelOffset = false }).BaseDamage( 30 ) );
		Assert.Equal( 8, ActorStats.From( c, 30 ).Level );

		OblivionData.Require();
		var creatures = Creatures.Read( OblivionData.Master ).Values.ToList();
		var levelled = creatures.Where( x => x.PcLevelOffset && (x.CalcMinLevel > 0 || x.CalcMaxLevel > 0) ).ToList();
		output.WriteLine( $"{creatures.Count(x => x.PcLevelOffset)} player-levelled creatures, {levelled.Count} with calc bounds: " +
			string.Join( ", ", levelled.Take( 10 ).Select( x => $"{x.EditorId} {x.Level:+0;-0} [{x.CalcMinLevel},{x.CalcMaxLevel}]" ) ) );
		Assert.All( levelled, x => Assert.True( x.CalcMaxLevel == 0 || x.LevelAt( 100 ) <= x.CalcMaxLevel ) );
		Assert.All( levelled, x => Assert.True( x.LevelAt( 1 ) >= Math.Max( x.CalcMinLevel, 1 ) || x.CalcMinLevel == 0 ) );
		var rat = creatures.Single( x => x.EditorId == "CreatureRat" );
		var stats = ActorStats.From( rat );
		output.WriteLine( $"rat strength {rat.Strength} luck {rat.Luck}" );
		Assert.Equal( (rat.Strength, rat.Luck), (stats.Strength, stats.Luck) );
		Assert.Contains( creatures, x => x.Strength != 50 );
		Assert.Contains( creatures, x => x.Luck != 50 );
	}

	[SkippableFact]
	public void CreaturesHaveTheirSkeletonPartsAndIdle()
	{
		OblivionData.Require();
		var creatures = Creatures.Read( OblivionData.Master );
		int noSkeleton = 0, missingParts = 0, rigidWithPrn = 0, rigid = 0;
		var noIdle = new HashSet<string>();
		foreach ( var c in creatures.Values )
		{
			if ( !OblivionData.Archives.TryGet( c.Skeleton, out _ ) ) { noSkeleton++; continue; }
			if ( !OblivionData.Archives.TryGet( c.Folder + "idle.kf", out _ ) ) noIdle.Add( c.Folder );
			foreach ( var part in c.Parts )
			{
				if ( !OblivionData.Archives.TryGet( part, out _ ) ) { missingParts++; output.WriteLine( $"missing {c.EditorId}: {part}" ); continue; }
				NifFile nif;
				try { nif = NifFile.Read( OblivionData.Archives.Read( part ) ); } catch ( InvalidDataException ) { continue; }
				if ( nif.Blocks.OfType<NifGeometry>().Any( g => g.SkinInstanceRef < 0 ) ) { rigid++; if ( nif.ParentBone is not null ) rigidWithPrn++; }
			}
		}
		output.WriteLine( $"{creatures.Count} creatures, {noSkeleton} without their skeleton in these archives; {missingParts} missing parts; folders without idle.kf: {string.Join( ", ", noIdle )}; rigid parts {rigid}, with Prn {rigidWithPrn}" );
		Assert.True( creatures.Count > 200 );
		Assert.True( missingParts <= creatures.Count / 20 );
	}
}

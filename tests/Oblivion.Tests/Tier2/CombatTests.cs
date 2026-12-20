using System.Linq;
using Oblivion.Formats.World;
using Oblivion.Tests.Support;
using Xunit;
using Xunit.Abstractions;

namespace Oblivion.Tests.Tier2;

public class CombatTests( ITestOutputHelper output )
{
	/// <summary>
	/// The game's engage, flee and damage formulas on the test creatures, with Oblivion.esm's settings (fFightAggrBase -55,
	/// personality weighted 1.5/0.5, fAIFleeConfBase 30) against the player stand-ins (personality 50): the zombie, rat, mud
	/// crab and timber wolf attack on sight; the sheep never; the deer "engages" then flees at once (confidence 0).
	/// </summary>
	[SkippableFact]
	public void CreaturesFightOrFleeByTheGameRules()
	{
		OblivionData.Require();
		var formulas = new CombatFormulas( GameSettings.ReadFloats( OblivionData.Master ) );
		var creatures = Creatures.Read( OblivionData.Master ).Values.ToDictionary( c => c.EditorId );
		bool Engages( string id, bool weapon ) =>
			formulas.WantsEngageCombat( creatures[id].Aggression, formulas.Disposition( creatures[id].Personality, 50, 0, weapon ), 500 ) > 0;
		bool FleesAtOnce( string id ) => formulas.ChoosesFlee( creatures[id].Confidence, 1, formulas.CreatureAttackDamage( creatures[id] ) );

		foreach ( var id in new[] { "CreatureRat", "CreatureWolfTimber", "CreatureMudCrab", "CreatureZombie1", "CreatureDeerDoe", "CreatureSheep" } )
		{
			var c = creatures[id];
			output.WriteLine( $"{id}: aggr {c.Aggression} conf {c.Confidence} pers {c.Personality} reach {c.Reach} damage {formulas.CreatureAttackDamage( c ):0.0} " +
				$"engages {Engages( id, false )}/{Engages( id, true )} flees {FleesAtOnce( id )}" );
		}
		Assert.True( Engages( "CreatureZombie1", false ) );
		Assert.True( Engages( "CreatureRat", false ) );
		Assert.True( Engages( "CreatureMudCrab", false ) );
		Assert.True( Engages( "CreatureWolfTimber", false ) );
		Assert.False( Engages( "CreatureSheep", true ) );
		Assert.True( FleesAtOnce( "CreatureDeerDoe" ) );
		Assert.False( FleesAtOnce( "CreatureZombie1" ) );
		Assert.Equal( 60, creatures["CreatureZombie1"].Reach );
		// with these settings a confidence-70 rat fights to the death, and a middling one (confidence 50) runs once badly hurt
		Assert.False( formulas.ChoosesFlee( 70, 0.05f, formulas.CreatureAttackDamage( creatures["CreatureRat"] ) ) );
		Assert.False( formulas.ChoosesFlee( 50, 1, 2 ) );
		Assert.True( formulas.ChoosesFlee( 50, 0.2f, 2 ) );
	}
}

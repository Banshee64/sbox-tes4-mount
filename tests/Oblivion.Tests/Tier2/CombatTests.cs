using System.Linq;
using Oblivion.Formats.Nif;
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

	/// <summary>
	/// Creature against creature, by the game's faction reactions (TESActorBaseData::GetFactionReaction): fellow members of
	/// CreatureFaction leave each other be, predators go for the sheep and horses, the undead for everything living, and the
	/// sheep for nothing.
	/// </summary>
	[SkippableFact]
	public void CreaturesFightEachOtherByFaction()
	{
		OblivionData.Require();
		var formulas = new CombatFormulas( GameSettings.ReadFloats( OblivionData.Master ) );
		var creatures = Creatures.Read( OblivionData.Master ).Values.ToDictionary( c => c.EditorId );
		var reactions = Creatures.ReadFactionReactions( OblivionData.Master );
		bool Attacks( string a, string b )
		{
			var (reaction, rank) = CombatFormulas.FactionReaction( creatures[a].Factions, creatures[b].Factions, reactions );
			return formulas.WantsEngageCombat( creatures[a].Aggression, formulas.Disposition( creatures[a].Personality, creatures[b].Personality, reaction, false, rank ), 500 ) > 0;
		}
		Assert.Contains( creatures["CreatureWolfTimber"].Factions, f => f.Faction == 0x13 ); // CreatureFaction
		Assert.False( Attacks( "CreatureWolfTimber", "CreatureRat" ) );
		Assert.False( Attacks( "CreatureWolfTimber", "CreatureBearBrown" ) );
		Assert.False( Attacks( "CreatureTroll", "CreatureOgre" ) );
		Assert.True( Attacks( "CreatureWolfTimber", "CreatureSheep" ) );
		Assert.True( Attacks( "CreatureMountainLion", "CreatureHorseBay" ) );
		Assert.True( Attacks( "CreatureZombie1", "CreatureBearBrown" ) );
		Assert.True( Attacks( "CreatureBearBrown", "CreatureZombie1" ) );
		Assert.False( Attacks( "CreatureSheep", "CreatureWolfTimber" ) );
		Assert.False( Attacks( "CreatureZombie1", "CreatureZombie2" ) );
		// the integer settings are read too
		Assert.Equal( 40, GameSettings.ReadFloats( OblivionData.Master )["iAIDefaultAttackChance"] );
	}

	/// <summary>AiFormulas::CalcDetectionLevel and WantsEngageCombat as the game works them: whole numbers, 0 out of range.</summary>
	[SkippableFact]
	public void DetectionAndEngageFollowTheGame()
	{
		OblivionData.Require();
		var gmst = GameSettings.ReadFloats( OblivionData.Master );
		var formulas = new CombatFormulas( gmst );
		float max = formulas.MaxDetectionDistance( true );
		float At( float distance, bool attacked = false, float light = 50, float observer = 50 ) =>
			formulas.DetectionLevel( distance, true, true, true, false, 0, false, light, observer, 0, false, attacked );
		// at the limit everything distance-weighted is gone, leaving the base value; past it 0 unless attacked
		Assert.Equal( (int)gmst.GetValueOrDefault( "fSneakBaseValue", -25 ), At( max ) );
		Assert.Equal( 0, At( max + 1 ) );
		Assert.NotEqual( 0, At( max + 1, attacked: true ) );
		// whole numbers, skills capped at 100, and the light term never negative (fDetectionSneakLightMod -5 in the dark)
		for ( float x = 0; x < max; x += 37.3f ) Assert.Equal( MathF.Truncate( At( x ) ), At( x ) );
		Assert.Equal( At( 300, observer: 100 ), At( 300, observer: 250 ) );
		Assert.Equal( At( 300, light: 0 ), At( 300, light: 2 ) );

		var none = new CombatFormulas( null );
		Assert.Equal( 0, none.WantsEngageCombat( 0, 0, 0 ) );
		Assert.Equal( 100, none.WantsEngageCombat( 200, 0, 0 ) ); // capped
		// (50 - 80) + (-50 + 50) + min(0, 1 - 0.005 × 100) = -30
		Assert.Equal( -30, none.WantsEngageCombat( 50, 50, 100 ) );
		// (88 - 80) + 0 + min(0, 1 - 1.5) = 7.5, kept as 7
		Assert.Equal( 7, none.WantsEngageCombat( 88, 50, 300 ) );
	}

	/// <summary>
	/// The morphs the .kf files drive: the mud crab's idle moves its eye stalks (frames L01/L03 of its eye's NiMorphData),
	/// the rat's power attack its bite, as a compressed B-spline; the eye file holds the frames those tracks name.
	/// </summary>
	[SkippableFact]
	public void AnimationsDriveMorphFrames()
	{
		OblivionData.Require();
		var idle = NifAnimation.Read( NifFile.Read( OblivionData.Archives.Read( @"meshes\creatures\mudcrab\idle.kf" ) ) );
		var stalk = idle.Morphs.Where( m => m.Geometry == "mud crbeye l00" && m.Frame == "Mud Crbeye L01" ).Single();
		float peak = Enumerable.Range( 0, 101 ).Max( i => stalk.Track.Sample( idle.Start + idle.Duration * i / 100f ) );
		Assert.True( peak > 0.9f, $"eye stalk weight peaks at {peak}" );

		var eye = NifFile.Read( OblivionData.Archives.Read( @"meshes\creatures\mudcrab\mud crbeye l00.nif" ) );
		var controller = eye.Blocks.OfType<NifGeomMorpherController>().Single();
		var frames = eye.Get<NifMorphData>( controller.DataRef );
		Assert.True( frames.Relative );
		Assert.Contains( frames.Morphs, m => m.Name == "Mud Crbeye L01" && m.Vertices.Any( v => v.Length() > 1 ) );
		Assert.Equal( "mud crbeye l00", NifAnimation.MorphGeometryKey( eye.Get<NifGeometry>( controller.Target ).Name ) );

		var bite = NifAnimation.Read( NifFile.Read( OblivionData.Archives.Read( @"meshes\creatures\rat\handtohandattackpower.kf" ) ) );
		var jaw = bite.Morphs.Single( m => m.Frame == "Bite" );
		float open = Enumerable.Range( 0, 101 ).Max( i => jaw.Track.Sample( bite.Start + bite.Duration * i / 100f ) );
		Assert.True( open > 0.5f, $"bite weight peaks at {open}" );
	}

	/// <summary>The horse's .kf files carry a rider's Bip01 beside the horse's own Bip02 root, which is the one that travels.</summary>
	[SkippableFact]
	public void HorseWalksOnItsOwnRoot()
	{
		OblivionData.Require();
		var skeleton = NifFile.Read( OblivionData.Archives.Read( @"meshes\creatures\horse\skeleton.nif" ) );
		var names = skeleton.Blocks.OfType<NifNode>().Select( n => n.Name ).ToHashSet( System.StringComparer.OrdinalIgnoreCase );
		Assert.Contains( "Bip02 NonAccum", names );
		Assert.DoesNotContain( "Bip01", names );
		var forward = NifAnimation.Read( NifFile.Read( OblivionData.Archives.Read( @"meshes\creatures\horse\forward.kf" ) ) );
		var root = forward.Tracks["Bip02"];
		var a = root.Sample( forward.Start ).Translation!.Value; var b = root.Sample( forward.Stop ).Translation!.Value;
		Assert.True( new System.Numerics.Vector2( b.X - a.X, b.Y - a.Y ).Length() > 10, "the horse's root travels" );
	}
}

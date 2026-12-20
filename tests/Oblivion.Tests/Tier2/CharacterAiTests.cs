using System.Linq;
using Oblivion.Formats.World;
using Oblivion.Tests.Support;
using Xunit;
using Xunit.Abstractions;

namespace Oblivion.Tests.Tier2;

/// <summary>Characters as the AI sees them: walk and run speeds, unarmed damage and reach from their computed stats.</summary>
public class CharacterAiTests( ITestOutputHelper output )
{
	[SkippableFact]
	public void MenuCharactersMoveAndPunchInRange()
	{
		OblivionData.Require();
		var settings = GameSettings.ReadFloats( OblivionData.Master );
		var movement = new ActorMovement( settings );
		var formulas = new CombatFormulas( settings );
		var npcs = NpcStatsReader.Read( OblivionData.Master, 1 );
		foreach ( var id in new[] { "ImperialLegionSoldier", "ImperialLegionForester", "BanditHighwayman01", "ArenaFan1", "Martin", "UrielSeptim" } )
		{
			var s = ActorStats.From( npcs.Values.First( n => n.EditorId == id ) );
			float walk = movement.CharacterWalk( s.Speed, false ), fighting = movement.CharacterWalk( s.Speed, true );
			float run = movement.Run( fighting, s.Athletics );
			float punch = formulas.AttackDamage( s );
			output.WriteLine( $"{id}: speed {s.Speed} athletics {s.Athletics} walk {walk:0.0} (fists up {fighting:0.0}) run {run:0.0}; punch {punch:0.00} reach {formulas.Reach( s, 1 ):0}" );
			Assert.False( s.IsCreature );
			Assert.InRange( walk, 90, 160 );           // fMoveCharWalkMin..Max × fMoveNoWeaponMult
			Assert.True( walk > fighting );
			Assert.InRange( run, fighting * 3, fighting * 4 );
			Assert.InRange( punch, 1, 20 );            // fHandHealthMin..Max
		}
	}
}

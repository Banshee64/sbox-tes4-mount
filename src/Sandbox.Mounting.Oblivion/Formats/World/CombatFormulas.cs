using System;
using System.Collections.Generic;

namespace Oblivion.Formats.World;

/// <summary>
/// The game's combat formulas for creatures (AiFormulas, CombatFormulas, CombatController), with each game setting read
/// from the plugin's GMSTs where it overrides the engine's default. Distances in game units, percentages 0..100.
/// </summary>
public sealed class CombatFormulas( IReadOnlyDictionary<string, float> settings )
{
	float S( string name, float fallback ) => settings is not null && settings.TryGetValue( name, out var v ) ? v : fallback;

	/// <summary>
	/// AiFormulas::WantsEngageCombat: above zero, an actor of this aggression attacks a target it has this disposition
	/// toward at this distance (no friend term: the target isn't fighting someone it likes).
	/// </summary>
	public float WantsEngageCombat( int aggression, float disposition, float distance )
	{
		if ( aggression <= 0 ) return 0;
		// the game sums in floats and keeps a whole number (SInt32), at most 100
		float result = aggression * S( "fFightAggrMult", 1 ) + S( "fFightAggrBase", -80 )
			+ ((int)disposition * S( "fFightDispMult", -1 ) + S( "fFightDispBase", 50 ))
			+ Math.Min( 0, S( "fFightDistanceMult", -0.005f ) * distance + S( "fFightDistanceBase", 1 ) );
		return Math.Min( (int)result, 100 );
	}

	/// <summary>
	/// A creature's disposition toward a target (AiFormulas::GetActorDispositiontoTarget; fame, infamy and bounty count for
	/// nothing with creatures): its personality and the target's, each weighted (fDispActorPerMult, fDispTargetPerMult), halved,
	/// plus the faction reaction, plus fDispTargetWeaponBase when the target has a weapon out; clamped 0..100 as
	/// Actor::GetDisposition does. Whole numbers, as the game's.
	/// </summary>
	public float Disposition( int personality, int targetPersonality, int factionReaction, bool targetWeaponDrawn, int factionRank = -1 )
	{
		int person = (int)(((personality * S( "fDispActorPerMult", 1 ) + S( "fDispActorPerBase", 0 ))
			+ (targetPersonality * S( "fDispTargetPerMult", 1 ) + S( "fDispTargetPerBase", 0 ))) * 0.5f);
		float factionMult = S( "fDispTargetFactionMult", 1 );
		int faction = (int)((factionRank * factionMult + S( "fDispTargetFactionRankBase", 1 )) * (factionReaction * factionMult));
		int weapon = (int)((targetWeaponDrawn ? 1 : 0) * S( "fDispTargetWeaponBase", -10 ));
		return Math.Clamp( person + faction + weapon, 0, 100 );
	}

	/// <summary>
	/// How an actor's factions react to a target's (TESActorBaseData::GetFactionReaction): the strongest liking for a faction
	/// they share, else the most hostile non-zero reaction to one of the target's, with the target's rank in that faction;
	/// (0, -1) when no faction cares. Ranks below zero don't count.
	/// </summary>
	public static (int Reaction, int Rank) FactionReaction( (uint Faction, int Rank)[] mine, (uint Faction, int Rank)[] theirs,
		IReadOnlyDictionary<uint, Dictionary<uint, int>> reactions )
	{
		if ( mine is null || theirs is null || reactions is null ) return (0, -1);
		int highestSame = 0, lowestDifferent = 10000, highRank = 0, lowRank = 0;
		foreach ( var (faction, _) in mine )
		{
			var table = reactions.TryGetValue( faction, out var t ) ? t : null;
			foreach ( var (other, rank) in theirs )
			{
				if ( rank <= -1 ) continue;
				int reaction = table is not null && table.TryGetValue( other, out var r ) ? r : 0;
				if ( other == faction && highestSame < reaction ) { highestSame = reaction; highRank = rank; }
				else if ( reaction != 0 && lowestDifferent > reaction ) { lowestDifferent = reaction; lowRank = rank; }
			}
		}
		if ( highestSame != 0 ) return (highestSame, highRank);
		if ( lowestDifferent != 10000 ) return (lowestDifferent, lowRank);
		return (0, -1);
	}

	/// <summary>The farthest an actor detects anything: fSneakMaxDistance, doubled outdoors.</summary>
	public float MaxDetectionDistance( bool exterior ) => S( "fSneakMaxDistance", 1500 ) * (exterior ? S( "fSneakExteriorDistanceMult", 2 ) : 1);

	/// <summary>
	/// AiFormulas::CalcDetectionLevel: how well an observer detects a target (above fSneakSeenMin, 0, it is seen); a whole
	/// number, as the game's. <paramref name="light"/> is the light on the target (0..100), <paramref name="observerSneak"/>
	/// the observer's sneak (a creature's Stealth), <paramref name="targetSneak"/> the target's sneak skill when sneaking; the
	/// game takes them, and the boot weight, as integers, and caps both skills at 100. Past the farthest distance it returns
	/// 0 unless the target attacked (HighProcess::RunDetection doesn't call it then: the target is lost, at
	/// <see cref="MinCombatDetection"/>). No blindness, chameleon, swimming or sleep.
	/// </summary>
	public float DetectionLevel( float distance, bool exterior, bool lineOfSight, bool targetMoving, bool targetRunning, float bootWeight,
		bool targetInCombat, float light, float observerSneak, float targetSneak, bool targetSneaking, bool attacked )
	{
		float max = MaxDetectionDistance( exterior );
		if ( max < distance && !attacked ) return 0;
		float d = (max - distance) / max;
		float boots = targetMoving ? (int)bootWeight * S( "fSneakBootWeightMult", 1 ) + S( "fSneakBootWeightBase", 7 ) : 0;
		float combat = targetInCombat ? S( "fSneakTargetInCombatBonus", 25 ) : 0;
		float running = targetRunning ? S( "fSneakRunningMult", 1.5f ) : 1;
		float sound = (running * boots + combat) * d * (lineOfSight ? 1 : S( "fSneakSoundLosMult", 0.5f )) * S( "fSneakSoundsMult", 1.6f );
		sound = Math.Max( sound, 0 );
		float lit = ((int)light + S( "fDetectionSneakLightMod", 0 )) * ((lineOfSight ? 1 : 0) * d) * S( "fSneakLightMult", 1.2f );
		lit = Math.Max( lit, 0 );
		int observer = Math.Min( (int)observerSneak, 100 ), target = Math.Min( (int)targetSneak, 100 );
		float skill = (d * observer - target * (targetSneaking ? 1 : 0)) * S( "fSneakSkillMult", 0.75f );
		float attack = attacked ? S( "fSneakTargetAttackBonus", 100 ) : 0;
		float total = S( "fSneakBaseValue", -25 ) + sound + lit + attack + skill;
		return total is > 0 and < 1 ? 1 : (int)total;
	}

	/// <summary>The fatigue multiplier on damage (CalcFatigueMult), fatigue as a fraction of its maximum.</summary>
	public float FatigueMult( float fatigueFraction = 1 ) => S( "fFatigueBase", 1.25f ) - (1 - fatigueFraction) * S( "fFatigueMult", 0.5f );

	/// <summary>Creature::GetAttackDamage: a creature's unarmed blow.</summary>
	public float CreatureAttackDamage( CreatureRecord creature, float fatigueFraction = 1, int playerLevel = 1 ) =>
		creature.BaseDamage( playerLevel, S( "fCreatureCalcDamage", 1 ) ) * FatigueMult( fatigueFraction );

	/// <summary>An actor's unarmed blow: a creature's as Creature::GetAttackDamage (characters: see NpcAttackDamage).</summary>
	public float AttackDamage( ActorStats actor, float fatigueFraction = 1, int playerLevel = 1 ) =>
		actor is null ? 0 : actor.Creature is { } c ? CreatureAttackDamage( c, fatigueFraction, playerLevel )
		: HandToHandDamage( actor.HandToHand, actor.Luck, actor.Strength, fatigueFraction );

	/// <summary>An actor's reach (game units): a creature's as Creature::GetReach, a character's unarmed one as Actor::GetReach
	/// (fCombatDistance × fHandReachMult, not scaled).</summary>
	public float Reach( ActorStats actor, float scale ) =>
		actor?.Creature is { } c ? Reach( c, scale ) : S( "fCombatDistance", 128 ) * S( "fHandReachMult", 0.5f );

	/// <summary>GamePlayFormulas::GetLuckModifiedSkill: skill + luck × fActorLuckSkillMult + iActorLuckSkillBase, within 0-100.</summary>
	public float LuckModifiedSkill( int skill, int luck ) =>
		Math.Clamp( skill + luck * S( "fActorLuckSkillMult", 0.4f ) + S( "iActorLuckSkillBase", -20 ), 0, 100 );

	/// <summary>
	/// CombatFormulas::CalcHandToHandDamage, the health damage of a character's unarmed blow: (strength (≤100) ÷ 100 ×
	/// fHandDamageStrengthMult + base) × (luck-modified skill ÷ 100 × fHandDamageSkillMult + base) × the fatigue multiplier,
	/// mapped onto fHandHealthMin..Max by that value (at most 1).
	/// </summary>
	public float HandToHandDamage( int skill, int luck, int strength, float fatigueFraction = 1 )
	{
		float fskill = LuckModifiedSkill( skill, luck ) * 0.01f * S( "fHandDamageSkillMult", 1 ) + S( "fHandDamageSkillBase", 0 );
		float fstrength = Math.Min( strength, 100 ) * 0.01f * S( "fHandDamageStrengthMult", 0.75f ) + S( "fHandDamageStrengthBase", 0 );
		float damage = fstrength * fskill * FatigueMult( fatigueFraction );
		float min = S( "fHandHealthMin", 1 ), max = S( "fHandHealthMax", 20 );
		return min + (max - min) * Math.Min( damage, 1 );
	}

	/// <summary>Creature::GetReach: RNAM, doubled for giants, times its scale (game units).</summary>
	public float Reach( CreatureRecord creature, float scale ) =>
		creature.Reach * (creature.Type == CreatureRecord.Giant ? S( "fCombatGiantCreatureReachMult", 2 ) : 1) * scale;

	/// <summary>How far past its reach an attack still lands (CombatController::WithinAttackRange).</summary>
	public static float ReachMargin( float reach ) => Math.Min( reach * 0.25f, 32 );

	/// <summary>Half the cone in front of an attacker a blow lands in (fCombatHitConeAngle, degrees).</summary>
	public float HitConeAngle => S( "fCombatHitConeAngle", 20 );

	/// <summary>CombatController::ChooseStrategy's flee score.</summary>
	public float FleeScore( int confidence, float healthFraction ) =>
		confidence * S( "fAIFleeConfMult", -0.5f ) + S( "fAIFleeConfBase", 40 ) + (1 - Math.Clamp( healthFraction, 0, 1 )) * S( "fAIFleeHealthMult", 20 );

	/// <summary>A creature's melee score against which fleeing is weighed: fAIMeleeHandMult × its attack damage.</summary>
	public float MeleeScore( float attackDamage ) => S( "fAIMeleeHandMult", 1.3f ) * attackDamage;

	/// <summary>Whether it flees rather than fights: the flee score beats the melee score and the threshold.</summary>
	public bool ChoosesFlee( int confidence, float healthFraction, float attackDamage )
	{
		float flee = FleeScore( confidence, healthFraction );
		return flee > MeleeScore( attackDamage ) && flee > S( "fAICombatFleeScoreThreshold", 10 );
	}

	/// <summary>CombatController::MeleeDecision's attack score (combat skill 0..100), and the hold score beside it.</summary>
	public (float Attack, float Hold) MeleeScores( int combatSkill, bool targetAttacking, bool targetBlocking )
	{
		float attack = (S( "iAIDefaultAttackChance", 40 ) + S( "fAIDefaultAttackSkillMult", 20 ) * combatSkill / 100f)
			* (targetAttacking ? 0.75f : 1) * (targetBlocking ? 0.5f : 1);
		return (attack, Math.Min( 100 - attack, S( "fCombatMaxHoldScore", 30 ) ));
	}

	/// <summary>The chance (0..100) of a power attack (CombatFormulas::ChoosePowerAttack).</summary>
	public float PowerAttackChance( float fatigueFraction = 1, bool targetRecoiling = false ) =>
		S( "iAIDefaultPowerAttackChance", 25 ) + (-10 * (1 - fatigueFraction) + 5) + (targetRecoiling ? 5 : 0);

	public float HoldMinTime => S( "fAIDefaultHoldMinTime", 0.5f );
	public float HoldMaxTime => S( "fAIDefaultHoldMaxTime", 1.5f );
	public float IdleMinTime => S( "fAIDefaultIdleMinTime", 0.5f );
	public float IdleMaxTime => S( "fAIDefaultIdleMaxTime", 1.5f );
	public float MinEngageDistance => S( "fCombatMinEngageDistance", 64 );
	public float FleeDistance( bool exterior ) => exterior ? S( "fFleeDistanceExterior", 2000 ) : S( "fFleeDistanceInterior", 300 );
	public float FleeSuccessTimeout => S( "fAIFleeSuccessTimeout", 120 );
	public float FleeIsSafeTime => S( "fFleeIsSafeTimer", 30 );
	public int FleeMaxHitCount => (int)S( "iAIFleeMaxHitCount", 3 );
	public float LoseTargetTime => S( "fFightAbleToDetectTimer", 3 );
	public float MinCombatDetection => S( "iAICombatMinDetection", -50 );
	public float SeenMin => S( "fSneakSeenMin", 0 );
}

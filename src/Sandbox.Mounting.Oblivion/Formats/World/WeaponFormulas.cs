using System;
using System.Collections.Generic;

namespace Oblivion.Formats.World;

/// <summary>
/// The GamePlayFormulas the combat and weapon rules share, with the plugin's game settings (null: the game's defaults).
/// </summary>
public static class GamePlay
{
	static float S( IReadOnlyDictionary<string, float> settings, string name, float fallback ) =>
		settings is not null && settings.TryGetValue( name, out var v ) ? v : fallback;

	/// <summary>GamePlayFormulas::GetLuckModifiedSkill: skill + (luck × fActorLuckSkillMult + iActorLuckSkillBase), within 0..100.</summary>
	public static float LuckModifiedSkill( IReadOnlyDictionary<string, float> settings, int skill, int luck ) =>
		Math.Max( Math.Min( skill + (luck * S( settings, "fActorLuckSkillMult", 0.4f ) + S( settings, "iActorLuckSkillBase", -20 )), 100.0f ), 0.0f );

	/// <summary>GamePlayFormulas::CalcFatigueMult: fFatigueBase − (1 − fatigue fraction) × fFatigueMult.</summary>
	public static float FatigueMult( IReadOnlyDictionary<string, float> settings, float fatigueFraction = 1 ) =>
		S( settings, "fFatigueBase", 1.25f ) - (1.0f - fatigueFraction) * S( settings, "fFatigueMult", 0.5f );

	/// <summary>Actor::GetReach without a weapon: fCombatDistance × fHandReachMult (game units, before scale).</summary>
	public static float UnarmedReach( IReadOnlyDictionary<string, float> settings ) =>
		S( settings, "fCombatDistance", 128.0f ) * S( settings, "fHandReachMult", 0.5f );
}

/// <summary>
/// The game's weapon and armor formulas for characters, ported from CombatFormulas (CalcWeaponDamage, CalcWeaponScore,
/// ChooseMeleeWeapon, ChooseMeleeMagic, CalcArmorRating, CalcBlock, CalcWeaponReach, CalcFatigueAttacking, CalcDamageToWeapon,
/// CalcDamageToArmor), GamePlayFormulas (GetLuckModifiedSkill, CalcFatigueMult), ItemChange::GetModifiedAttackDamage /
/// GetModifiedArmorRating, Character::GetArmorRating, Actor::GetWornArmorSum and the armor and block part of
/// Actor's melee hit (the function that applies a hit after Actor::GetReach / CombatController::GetFacingTarget).
/// Each setting is the plugin's GMST where it has one, else the engine's SettingT default. Percentages 0..100, fractions 0..1.
/// </summary>
public sealed class WeaponFormulas( IReadOnlyDictionary<string, float> settings )
{
	float S( string name, float fallback ) => settings is not null && settings.TryGetValue( name, out var v ) ? v : fallback;

	/// <summary>
	/// The skill (an <see cref="NpcStats"/> skill index) a weapon type trains and fights with: weaponToWeaponSkill
	/// { Blade, Blade, Blunt, Blunt, Blunt, Marksman } (staves are Blunt), hand-to-hand without a weapon (type -1).
	/// </summary>
	public static int SkillFor( int weaponType ) => weaponType switch
	{
		0 or 1 => NpcStats.Blade,
		2 or 3 or 4 => NpcStats.Blunt,
		5 => NpcStats.Marksman,
		_ => NpcStats.HandToHand,
	};

	public static int SkillFor( WeaponRecord weapon ) => SkillFor( weapon?.Type ?? -1 );

	/// <summary>TESObjectARMO::GetArmorSkill: heavy armor (BMDT flag 0x80) trains Heavy Armor, the rest Light Armor.</summary>
	public static int ArmorSkillFor( ArmorRecord armor ) => armor.Heavy ? NpcStats.HeavyArmor : NpcStats.LightArmor;

	/// <summary>GamePlayFormulas::GetLuckModifiedSkill (<see cref="GamePlay.LuckModifiedSkill"/>).</summary>
	public float LuckModifiedSkill( int skill, int luck ) => GamePlay.LuckModifiedSkill( settings, skill, luck );

	/// <summary>GamePlayFormulas::CalcFatigueMult (<see cref="GamePlay.FatigueMult"/>).</summary>
	public float FatigueMult( float fatigueFraction = 1 ) => GamePlay.FatigueMult( settings, fatigueFraction );

	/// <summary>
	/// CombatFormulas::CalcWeaponDamage: damage × fDamageWeaponMult × (condition × fDamageWeaponConditionMult + base)
	/// × (luck-modified skill ÷ 100 × fDamageSkillMult + fDamageSkillBase) × (strength (≤100) ÷ 100 × fDamageStrengthMult +
	/// fDamageStrengthBase) × the fatigue multiplier (unless ignored) × the multiplier.
	/// </summary>
	public float WeaponDamage( int skill, int luck, int strength, float fatigueFraction, int damage, float condition,
		float damageMultiplier = 1, bool ignoreFatigue = false )
	{
		float fskill = LuckModifiedSkill( skill, luck );
		float fdamageWeapon = damage * S( "fDamageWeaponMult", 1.0f );
		float fdamageWeaponCondition = condition * S( "fDamageWeaponConditionMult", 1.0f ) + S( "fDamageWeaponConditionBase", 0.0f );
		float fdamageSkill = (fskill * 0.01f) * S( "fDamageSkillMult", 1.8f ) + S( "fDamageSkillBase", 0.2f );
		int istrength = Math.Min( strength, 100 );
		float fdamageStrength = istrength * 0.01f * S( "fDamageStrengthMult", 1.0f ) + S( "fDamageStrengthBase", 0.5f );
		float fatigue = ignoreFatigue ? 1.0f : FatigueMult( fatigueFraction );
		float value = fdamageWeaponCondition * fdamageWeapon * fdamageSkill * fdamageStrength * fatigue;
		return value * damageMultiplier;
	}

	/// <summary>
	/// The health damage of one blow with a weapon, as ItemChange::GetModifiedAttackDamage hands it to the hit:
	/// CalcWeaponDamage with the weapon's skill, Luck, Strength (Agility for a bow: pass it as <paramref name="strength"/>),
	/// the wielder's fatigue fraction, the weapon's damage and its condition (current health ÷ DATA health), plus the
	/// Attack Bonus actor value. <paramref name="damageMultiplier"/> is the power attack bonus (Actor::GetPowerAttackBonus;
	/// 1 for a normal swing or when sneaking). Before armor, blocking, sneak and weakness/resistance.
	/// </summary>
	public float MeleeDamage( WeaponRecord weapon, int skill, int strength, int luck, float condition = 1, float fatigueFraction = 1,
		float damageMultiplier = 1, int attackBonus = 0 ) =>
		WeaponDamage( skill, luck, strength, fatigueFraction, weapon.Damage, condition, damageMultiplier ) + attackBonus;

	/// <summary><see cref="MeleeDamage(WeaponRecord,int,int,int,float,float,float,int)"/> for an NPC's base stats.</summary>
	public float MeleeDamage( WeaponRecord weapon, NpcStats npc, float condition = 1, float fatigueFraction = 1, float damageMultiplier = 1 ) =>
		MeleeDamage( weapon, npc.Skills[SkillFor( weapon )],
			weapon.Type == 5 ? npc.Attributes[NpcStats.Agility] : npc.Attributes[NpcStats.Strength],
			npc.Attributes[NpcStats.Luck], condition, fatigueFraction, damageMultiplier );

	/// <summary>
	/// An arrow's health damage (ArrowProjectile's constructor): the bow's GetModifiedAttackDamage plus the arrow's
	/// (CalcWeaponDamage with Marksman, Luck, Agility, the arrow's damage, condition 1), each with the Attack Bonus, × the
	/// draw power (0..1). Before armor, as a melee blow.
	/// </summary>
	public float ArrowDamage( WeaponRecord bow, AmmoRecord arrow, int marksman, int agility, int luck, float bowCondition = 1,
		float fatigueFraction = 1, float power = 1, int attackBonus = 0 )
	{
		float bowDamage = MeleeDamage( bow, marksman, agility, luck, bowCondition, fatigueFraction, 1, attackBonus );
		float arrowDamage = arrow is null ? 0 : WeaponDamage( marksman, luck, agility, fatigueFraction, arrow.Damage, 1.0f, 1.0f ) + attackBonus;
		return (bowDamage + arrowDamage) * power;
	}

	/// <summary>CombatFormulas::ChooseMeleeWeapon:fAIMeleeHandMult or fAIMeleeWeaponMult × the damage.</summary>
	public float ChooseMeleeWeapon( float weaponDamage, bool handToHand = false ) =>
		(handToHand ? S( "fAIMeleeHandMult", 1.3f ) : S( "fAIMeleeWeaponMult", 2.0f )) * weaponDamage;

	/// <summary>CombatFormulas::ChooseMeleeMagic: fAIMagicSpellMult × the spell cost.</summary>
	public float ChooseMeleeMagic( float spellCost ) => S( "fAIMagicSpellMult", 3.0f ) * spellCost;

	/// <summary>
	/// CombatFormulas::CalcWeaponScore (1.2 signature), how much an actor wants a weapon: 0 for a weapon whose DATA health
	/// is 0, else ChooseMeleeWeapon( CalcWeaponDamage(skill, luck, strength, fatigue, damage, condition) ) plus
	/// ChooseMeleeMagic( cost ) for a hostile enchantment. <paramref name="adjustedDamage"/> replaces the weapon's damage
	/// unless it is -1 (InventoryChanges::GetBestWeapon passes bow + arrow damage and the ranged preference there).
	/// <paramref name="enchantmentCost"/> is the enchantment's cost when it is hostile, else 0.
	/// </summary>
	public float WeaponScore( WeaponRecord weapon, float condition, int skill, int luck, int strength, float fatigueFraction,
		float adjustedDamage = -1, float enchantmentCost = 0 )
	{
		if ( weapon is null || weapon.Health == 0 ) return 0;
		int attack = weapon.Damage;
		if ( adjustedDamage != -1.0f ) attack = (int)adjustedDamage;
		float score = WeaponDamage( skill, luck, strength, fatigueFraction, attack, condition, 1.0f, false );
		float enchant = enchantmentCost > 0 ? ChooseMeleeMagic( enchantmentCost ) : 0;
		return ChooseMeleeWeapon( score, false ) + enchant;
	}

	/// <summary>
	/// CombatFormulas::CalcArmorRating: the armor's whole rating (its DATA rating ÷ 100, truncated as the callers pass it)
	/// × (fArmorRatingBase + (fArmorRatingMax − fArmorRatingBase) × luck-modified armor skill ÷ 100), floored, at least 1,
	/// × (fArmorRatingConditionMult × condition + fArmorRatingConditionBase).
	/// </summary>
	public float CalcArmorRating( int rating, float armorSkill, float luck, float condition )
	{
		float fskill = LuckModifiedSkill( (int)armorSkill, (int)luck );
		float baseMult = S( "fArmorRatingBase", 0.35f );
		float fskillMult = baseMult + (S( "fArmorRatingMax", 1.0f ) - baseMult) * (fskill / 100.0f);
		float farmorRating = Math.Max( MathF.Floor( fskillMult * (ushort)rating ), 1.0f );
		float farmorCondition = S( "fArmorRatingConditionMult", 1.0f ) * condition + S( "fArmorRatingConditionBase", 0.0f );
		return farmorRating * farmorCondition;
	}

	/// <summary>
	/// ItemChange::GetModifiedArmorRating: one worn armor piece's rating for its wearer, CalcArmorRating with the piece's
	/// skill, Luck and condition (current ÷ DATA health, 0 when DATA health is 0), rounded up. Clothing has no rating.
	/// </summary>
	public float ArmorRating( ArmorRecord armor, int armorSkill, int luck, float condition = 1 )
	{
		if ( armor is null || armor.IsClothing ) return 0;
		float c = armor.Health == 0 ? 0.0f : condition;
		return MathF.Ceiling( CalcArmorRating( (int)armor.ArmorRating, armorSkill, luck, c ) );
	}

	/// <summary>
	/// Character::GetArmorRating, the armor rating of a character wearing these items: each distinct worn ARMO's
	/// GetModifiedArmorRating with the wearer's Heavy/Light Armor skill and Luck, × fPerkLightArmorMasterRatingMult for a
	/// Light Armor master wearing no heavy armor and light armor worth at least iPerkLightArmorMasterMinSum (Actor::GetWornArmorSum),
	/// plus the Defend Bonus actor value (Actor::GetArmorRating: shield spells), capped at fMaxArmorRating when that is above 0.
	/// <paramref name="conditions"/> gives a piece's condition fraction (1 when missing).
	/// </summary>
	public float TotalArmorRating( IEnumerable<ArmorRecord> worn, int heavyArmorSkill, int lightArmorSkill, int luck,
		float defendBonus = 0, Func<ArmorRecord, float> conditions = null )
	{
		float heavy = 0, light = 0;
		var counted = new HashSet<uint>();
		var pieces = new List<ArmorRecord>();
		foreach ( var armor in worn )
		{
			if ( armor is null || armor.IsClothing || !counted.Add( armor.FormId ) ) continue;
			pieces.Add( armor );
			float rating = ArmorRating( armor, armor.Heavy ? heavyArmorSkill : lightArmorSkill, luck, conditions?.Invoke( armor ) ?? 1 );
			if ( armor.Heavy ) heavy += rating; else light += rating;
		}
		float rating2 = heavy + light;
		if ( lightArmorSkill >= S( "iSkillMasterMin", 100 ) && WornArmorSum( pieces, true ) == 0
			&& WornArmorSum( pieces, false ) >= S( "iPerkLightArmorMasterMinSum", 5 ) )
			rating2 *= S( "fPerkLightArmorMasterRatingMult", 1.5f );
		float total = defendBonus + rating2;
		float max = S( "fMaxArmorRating", 90.0f );
		return max > 0.0f ? Math.Min( total, max ) : total;
	}

	/// <summary>TotalArmorRating for an NPC's base skills.</summary>
	public float TotalArmorRating( IEnumerable<ArmorRecord> worn, NpcStats wearer, float defendBonus = 0 ) =>
		TotalArmorRating( worn, wearer.Skills[NpcStats.HeavyArmor], wearer.Skills[NpcStats.LightArmor], wearer.Attributes[NpcStats.Luck], defendBonus );

	/// <summary>
	/// Actor::GetWornArmorSum: the iArmorDamage*Chance of each worn armor piece of that weight in the head, hair (each
	/// counting the helm chance, so a helmet over both counts twice), upper body, lower body, hand and foot slots and the
	/// shield, within 0..100.
	/// </summary>
	public int WornArmorSum( IEnumerable<ArmorRecord> worn, bool heavy )
	{
		var bySlot = new ArmorRecord[16];
		foreach ( var a in worn )
			for ( int slot = 0; slot < 16; slot++ )
				if ( !a.IsClothing && (a.Slots & (1 << slot)) != 0 ) bySlot[slot] = a;
		int sum = 0;
		void Add( int slot, string chance, int fallback )
		{
			if ( bySlot[slot] is { } a && a.Heavy == heavy ) sum += (int)S( chance, fallback );
		}
		Add( 0, "iArmorDamageHelmChance", 10 );
		Add( 1, "iArmorDamageHelmChance", 10 );
		Add( 2, "iArmorDamageCuirassChance", 25 );
		Add( 3, "iArmorDamageGreavesChance", 15 );
		Add( 4, "iArmorDamageGauntletsChance", 10 );
		Add( 5, "iArmorDamageBootsChance", 10 );
		Add( 13, "iArmorDamageShieldChance", 30 );
		return Math.Clamp( sum, 0, 100 );
	}

	/// <summary>
	/// The fraction of a blow's health damage the target's armor takes away, as the melee hit works it out: the target's
	/// armor rating (at most 100) ÷ 100, at most fArmorRatingMax; none for a critical (master sneak) attack.
	/// </summary>
	public float ArmorReduction( float targetArmorRating, bool critical = false )
	{
		float armor = critical ? 0.0f : Math.Min( targetArmorRating, 100.0f ) / 100.0f;
		return Math.Min( armor, S( "fArmorRatingMax", 1.0f ) );
	}

	/// <summary>The blow's health damage after the target's armor: damage × (1 − ArmorReduction).</summary>
	public float DamageAfterArmor( float damage, float targetArmorRating, bool critical = false ) =>
		damage * (1.0f - ArmorReduction( targetArmorRating, critical ));

	/// <summary>CombatFormulas::CalcDamageToArmor: the condition the struck armor loses, damage × armor fraction × fDamageToArmorPercentage.</summary>
	public float DamageToArmor( float healthDamage, float armorFraction ) => healthDamage * armorFraction * S( "fDamageToArmorPercentage", 0.5f );

	/// <summary>CombatFormulas::CalcDamageToWeapon: the condition a weapon loses per hit, fDamageToWeaponPercentage × its DATA damage.</summary>
	public float DamageToWeapon( WeaponRecord weapon ) => S( "fDamageToWeaponPercentage", 0.01f ) * weapon.Damage;

	/// <summary>
	/// CombatFormulas::CalcBlock: the fraction of a blow a block stops, (luck-modified Block skill ÷ 100 × fBlockSkillMult +
	/// fBlockSkillBase) × the fatigue multiplier × fBlockAmountWeaponMult (blocking with a weapon, no shield) or
	/// fBlockAmountHandToHandMult (no shield nor weapon) or 1 (shield), at most fBlockMax. Quirk kept: the hit passes the
	/// blocker's Luck where CalcBlock's second parameter is named agility, so <paramref name="luck"/> is Luck. A hand-to-hand
	/// block against a weapon stops nothing (the hit's own rule).
	/// </summary>
	public float Block( int blockSkill, int luck, float fatigueFraction, bool weaponBlock, bool handToHand )
	{
		float skill = LuckModifiedSkill( blockSkill, luck );
		float b = (skill * 0.01f) * S( "fBlockSkillMult", 1.0f ) + S( "fBlockSkillBase", 0.0f );
		float mult = weaponBlock ? S( "fBlockAmountWeaponMult", 0.5f ) : (handToHand ? S( "fBlockAmountHandToHandMult", 0.25f ) : 1.0f);
		float result = mult * (FatigueMult( fatigueFraction ) * b);
		return Math.Min( result, S( "fBlockMax", 0.75f ) );
	}

	/// <summary>
	/// An attacker's reach in game units: CombatFormulas::CalcWeaponReach (fCombatDistance × the weapon's DATA reach), or
	/// without a weapon Actor::GetReach (fCombatDistance × fHandReachMult), × the attacker's scale.
	/// </summary>
	public float Reach( WeaponRecord weapon, float scale = 1 ) =>
		(weapon is null ? GamePlay.UnarmedReach( settings ) : S( "fCombatDistance", 128.0f ) * weapon.Reach) * scale;

	/// <summary>
	/// A weapon's attack speed: DATA speed, the multiplier the attack animations play at (1 normal). The game has no formula
	/// on it beyond that.
	/// </summary>
	public static float AttackSpeed( WeaponRecord weapon ) => weapon?.Speed ?? 1.0f;

	/// <summary>CombatFormulas::CalcFatigueAttacking: fatigue a swing costs, weight × fFatigueAttackWeaponMult + base, × fPowerAttackFatiguePenalty for a power attack.</summary>
	public float FatigueAttacking( float weaponWeight, bool powerAttack = false )
	{
		float burn = S( "fFatigueAttackWeaponMult", 0.1f ) * weaponWeight + S( "fFatigueAttackWeaponBase", 8.0f );
		return powerAttack ? S( "fPowerAttackFatiguePenalty", 5.0f ) * burn : burn;
	}
}

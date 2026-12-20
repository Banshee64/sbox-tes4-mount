using Oblivion.Formats.World;
using Oblivion.Tests.Support;
using Xunit.Abstractions;

namespace Oblivion.Tests.Tier2;

public class EquipmentTests( ITestOutputHelper output )
{
	static readonly string[] MenuNpcs = { "ImperialLegionSoldier", "BanditHighwayman01", "Martin", "ArenaFan1", "UrielSeptim", "ImperialLegionForester" };

	static readonly Lazy<ItemData> Items = new( () => Equipment.Read( OblivionData.Master ) );

	static NpcStats ByEditorId( Dictionary<uint, NpcStats> npcs, string id ) =>
		npcs.Values.Single( n => string.Equals( n.EditorId, id, StringComparison.OrdinalIgnoreCase ) );

	static string Describe( ItemData data, uint id ) =>
		data.Armor.TryGetValue( id, out var a ) ? $"{a.EditorId} ({(a.IsClothing ? "clothing" : a.Heavy ? "heavy" : "light")} AR {a.ArmorRating} slots {a.Slots:X})"
		: data.Weapons.TryGetValue( id, out var w ) ? $"{w.EditorId} (weapon type {w.Type} dmg {w.Damage})"
		: data.Ammo.TryGetValue( id, out var m ) ? $"{m.EditorId} (ammo dmg {m.Damage})"
		: $"{id:X8}";

	[SkippableFact]
	public void ReadsItemRecords()
	{
		OblivionData.Require();
		var data = Items.Value;
		int armor = data.Armor.Values.Count( a => !a.IsClothing ), clothing = data.Armor.Values.Count( a => a.IsClothing );
		output.WriteLine( $"{data.Weapons.Count} weapons, {armor} armor, {clothing} clothing, {data.Ammo.Count} ammo, {data.Leveled.Count} leveled item lists, {data.Enchantments.Count} enchantments, {data.PreferRangedStyles.Count} ranged combat styles, iLevItemLevelDifferenceMax {data.LevelDifferenceMax}" );
		Assert.True( data.Weapons.Count > 300 );
		Assert.True( armor > 300 );
		Assert.True( clothing > 200 );
		Assert.True( data.Leveled.Count > 300 );

		var silver = data.Weapons.Values.Single( w => w.EditorId == "WeapSilverLongsword" );
		output.WriteLine( $"WeapSilverLongsword: {silver}" );
		Assert.Equal( WeaponRecord.BladeOneHand, silver.Type );
		Assert.True( silver.Damage > 0 && silver.Health > 0 && silver.Reach > 0 && silver.Speed > 0 );

		// leveled lists stay sorted by level; every weapon type is one the game knows
		Assert.All( data.Leveled.Values, l => Assert.True( l.Entries.Zip( l.Entries.Skip( 1 ) ).All( p => p.First.Level <= p.Second.Level ) ) );
		Assert.All( data.Weapons.Values, w => Assert.InRange( w.Type, 0, 5 ) );
		Assert.Contains( data.Armor.Values, a => a.Heavy );
		Assert.Contains( data.Enchantments.Values, e => e.Hostile && e.Cost > 0 );
	}

	[SkippableFact]
	public void LeveledListsFollowTheirRules()
	{
		OblivionData.Require();
		var data = Items.Value;
		var random = new Random( 1234 );
		foreach ( var list in data.Leveled.Values )
		{
			foreach ( var level in new[] { 1, 10, 30 } )
			{
				var items = Equipment.CalculateLeveledList( data, list.FormId, level, 1, random );
				// nothing comes out of a nested list, and nothing above the level unless "calculate from all levels" lowered it
				foreach ( var (item, count) in items )
				{
					Assert.False( data.Leveled.ContainsKey( item ) );
					Assert.True( count > 0 );
				}
			}
		}

		// a list with chance none 100 never yields anything
		foreach ( var list in data.Leveled.Values.Where( l => l.ChanceNone >= 100 ) )
			Assert.Empty( Equipment.CalculateLeveledList( data, list.FormId, 20, 1, random ) );

		// a plain list picks only among its highest entries at or below the level
		var plain = data.Leveled.Values.First( l => l.Flags == 0 && l.ChanceNone == 0 && l.Entries.Select( e => e.Level ).Distinct().Count() > 1
			&& l.Entries.All( e => !data.Leveled.ContainsKey( e.Item ) ) );
		int top = plain.Entries.Max( e => e.Level );
		var allowed = plain.Entries.Where( e => e.Level == top ).Select( e => e.Item ).ToHashSet();
		for ( int i = 0; i < 50; i++ )
			Assert.All( Equipment.CalculateLeveledList( data, plain.FormId, 100, 1, random ), e => Assert.Contains( e.Item, allowed ) );
		output.WriteLine( $"plain list {plain.EditorId}: top level {top}, {allowed.Count} choices" );
	}

	[SkippableFact]
	public void MenuNpcsGetTheirOutfits()
	{
		OblivionData.Require();
		var data = Items.Value;
		var formulas = new WeaponFormulas( data.Settings );
		output.WriteLine( $"fMaxArmorRating {data.Settings.GetValueOrDefault( "fMaxArmorRating", float.NaN )} fArmorRatingMax {data.Settings.GetValueOrDefault( "fArmorRatingMax", float.NaN )} "
			+ $"fArmorRatingBase {data.Settings.GetValueOrDefault( "fArmorRatingBase", float.NaN )} fDamageSkillMult {data.Settings.GetValueOrDefault( "fDamageSkillMult", float.NaN )} "
			+ $"fDamageStrengthBase {data.Settings.GetValueOrDefault( "fDamageStrengthBase", float.NaN )} fCombatDistance {data.Settings.GetValueOrDefault( "fCombatDistance", float.NaN )}" );

		foreach ( var playerLevel in new[] { 1, 10, 25 } )
		{
			var npcs = NpcStatsReader.Read( OblivionData.Master, playerLevel );
			var outfits = new Dictionary<string, (NpcStats Npc, List<uint> Worn, WeaponRecord Weapon, AmmoRecord Ammo)>();
			output.WriteLine( $"=== player level {playerLevel}" );
			foreach ( var id in MenuNpcs )
			{
				var npc = ByEditorId( npcs, id );
				int level = Equipment.LeveledItemLevel( npc, playerLevel );
				var resolved = Equipment.Resolve( data, npc.Items, level, new Random( 42 ) );
				var (worn, weapon) = Equipment.Outfit( data, resolved, npc );
				var details = Equipment.DefaultWorn( data, resolved, npc );
				Assert.Equal( worn, details.Worn );
				outfits[id] = (npc, worn, weapon, details.Ammo);
				output.WriteLine( $"{id} (lvl {npc.Level}, items at {level}): inventory [{string.Join( ", ", npc.Items.Select( i => (data.Leveled.TryGetValue( i.Item, out var l ) ? "LVLI " + l.EditorId : Describe( data, i.Item )) + " x" + i.Count ) )}]" );
				output.WriteLine( $"  resolved [{string.Join( ", ", resolved.Select( i => Describe( data, i.Item ) + " x" + i.Count ) )}]" );
				output.WriteLine( $"  worn: {string.Join( ", ", worn.Select( w => Describe( data, w ) ) )}" );
				var armorWorn = worn.Select( w => data.Armor[w] ).ToList();
				output.WriteLine( $"  weapon: {(weapon is null ? "none" : $"{weapon.EditorId} '{weapon.Name}' type {weapon.Type} dmg {weapon.Damage} reach {formulas.Reach( weapon ):0} speed {weapon.Speed}{(details.Ammo is null ? "" : $" with {details.Ammo.EditorId}")}")}"
					+ $"; own armor rating {formulas.TotalArmorRating( armorWorn, npc ):0.##}" );
				Assert.DoesNotContain( resolved, r => data.Leveled.ContainsKey( r.Item ) );
				// no two worn pieces share a biped slot
				for ( int i = 0; i < armorWorn.Count; i++ )
					for ( int j = i + 1; j < armorWorn.Count; j++ )
						Assert.Equal( 0, armorWorn[i].Slots & armorWorn[j].Slots );
			}

			// damage per hit of each against an unarmored target and against the soldier as armored target
			var soldier = outfits["ImperialLegionSoldier"];
			float soldierRating = formulas.TotalArmorRating( soldier.Worn.Select( w => data.Armor[w] ), soldier.Npc );
			foreach ( var (id, o) in outfits )
			{
				float hit = o.Weapon is null
					? new CombatFormulas( data.Settings ).HandToHandDamage( o.Npc.Skills[NpcStats.HandToHand], o.Npc.Attributes[NpcStats.Luck], o.Npc.Attributes[NpcStats.Strength] )
					: o.Weapon.Type == WeaponRecord.Bow
					? formulas.ArrowDamage( o.Weapon, o.Ammo, o.Npc.Skills[NpcStats.Marksman], o.Npc.Attributes[NpcStats.Agility], o.Npc.Attributes[NpcStats.Luck] )
					: formulas.MeleeDamage( o.Weapon, o.Npc );
				output.WriteLine( $"  {id}: {hit:0.##} per hit unarmored, {formulas.DamageAfterArmor( hit, soldierRating ):0.##} against the soldier (AR {soldierRating:0.##}, -{formulas.ArmorReduction( soldierRating ):P0})" );
				Assert.True( hit > 0 );
			}

			// the soldier wears the Legion set and wields the silver longsword
			Assert.Equal( "WeapSilverLongsword", soldier.Weapon?.EditorId );
			Assert.Contains( soldier.Worn, w => data.Armor[w].EditorId.Contains( "Legion", StringComparison.OrdinalIgnoreCase ) && data.Armor[w].Fills( ArmorRecord.UpperBody ) );
			Assert.True( soldierRating > 0 );

			// the highwayman's inventory is all leveled lists: it gets armor and a weapon from them
			var bandit = outfits["BanditHighwayman01"];
			Assert.All( bandit.Npc.Items, i => Assert.True( data.Leveled.ContainsKey( i.Item ) ) );
			Assert.NotNull( bandit.Weapon );
			Assert.Contains( bandit.Worn, w => !data.Armor[w].IsClothing );
			Assert.Equal( "Arrow2Steel", outfits["ImperialLegionForester"].Ammo?.EditorId );
		}
	}

	[SkippableFact]
	public void ResolveIsDeterministicForASeed()
	{
		OblivionData.Require();
		var data = Items.Value;
		var npcs = NpcStatsReader.Read( OblivionData.Master, 10 );
		var bandit = ByEditorId( npcs, "BanditHighwayman01" );
		var a = Equipment.Resolve( data, bandit.Items, 10, new Random( 7 ) );
		var b = Equipment.Resolve( data, bandit.Items, 10, new Random( 7 ) );
		Assert.Equal( a, b );
		// different seeds give the bandit different gear now and then
		var variety = Enumerable.Range( 0, 40 ).Select( s => string.Join( ",", Equipment.Outfit( data, Equipment.Resolve( data, bandit.Items, 10, new Random( s ) ), bandit ).Worn ) ).Distinct().Count();
		output.WriteLine( $"{variety} different bandit outfits over 40 seeds" );
		Assert.True( variety > 1 );
	}

	[SkippableFact]
	public void FormulasMatchTheGame()
	{
		var f = new WeaponFormulas( null );
		// defaults: skill 50 luck 50 → 50; strength 50; condition 1; fatigue full (1.25)
		Assert.Equal( 50, f.LuckModifiedSkill( 50, 50 ) );
		var sword = new WeaponRecord( 1, "s", "s", null, 0, 1, 1, 10, 100, 10, 10, 0, 0 );
		// 10 × 1 × (0.5 × 1.8 + 0.2) × (0.5 + 0.5) × 1.25
		Assert.Equal( 10 * 1.1f * 1.0f * 1.25f, f.MeleeDamage( sword, 50, 50, 50 ), 3 );
		Assert.Equal( 128, f.Reach( sword ) );
		Assert.Equal( 64, f.Reach( null ) );
		Assert.Equal( 10 * 1.1f * 1.0f * 1.25f * 2, f.WeaponScore( sword, 1, 50, 50, 50, 1 ), 3 );
		// armor: AR 10 at skill 50 → floor(10 × (0.35 + 0.65 × 0.5)) = 6, ceil(6 × 1) = 6
		var cuirass = new ArmorRecord( 2, "c", "c", 1 << ArmorRecord.UpperBody, false, true, 10, 100, 10, 10, 0x80 );
		Assert.Equal( 6, f.ArmorRating( cuirass, 50, 50 ) );
		Assert.Equal( 6, f.TotalArmorRating( new[] { cuirass, cuirass }, 50, 50, 50 ) );
		Assert.Equal( 0.5f, f.ArmorReduction( 50 ) );
		Assert.Equal( 10, f.DamageAfterArmor( 10, 0 ) );
		Assert.Equal( 1, f.ArmorReduction( 150 ) );
		Assert.Equal( NpcStats.Blunt, WeaponFormulas.SkillFor( 4 ) );
		Assert.Equal( NpcStats.Marksman, WeaponFormulas.SkillFor( 5 ) );
		Assert.Equal( NpcStats.HandToHand, WeaponFormulas.SkillFor( -1 ) );
		// block with a shield at Block 50 luck 50 full fatigue: 0.5 × 1.25 = 0.625
		Assert.Equal( 0.625f, f.Block( 50, 50, 1, false, false ), 4 );
		Assert.Equal( 0.75f, f.Block( 100, 100, 1, false, false ), 4 );
	}
}

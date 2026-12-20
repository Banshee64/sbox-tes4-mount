using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using Oblivion.Formats.Plugin;

namespace Oblivion.Formats.World;

/// <summary>
/// A WEAP record as TESObjectWEAP::Load reads it. DATA is the form's own 0x10 bytes (type byte, speed, reach, flags byte)
/// then TESForm::LoadData's component values in its fixed order: value u32, health u32, weight float, damage u16.
/// </summary>
/// <param name="Type">WEAPON_TYPE: 0 blade 1h, 1 blade 2h, 2 blunt 1h, 3 blunt 2h, 4 staff, 5 bow (a type of 6 or more is
/// cleared to 0 with a warning, as Load does).</param>
/// <param name="Speed">Attack animation speed multiplier.</param>
/// <param name="Reach">Reach multiplier of fCombatDistance.</param>
/// <param name="Flags">DATA's flags byte: 0x1 ignores normal weapon resistance.</param>
/// <param name="Enchantment">ENAM (0 when none).</param>
public sealed record WeaponRecord( uint FormId, string EditorId, string Name, string Model, int Type,
	float Speed, float Reach, int Damage, int Health, float Weight, int Value, uint Flags, uint Enchantment )
{
	public const int BladeOneHand = 0, BladeTwoHand = 1, BluntOneHand = 2, BluntTwoHand = 3, Staff = 4, Bow = 5;
	public bool IgnoresResistance => (Flags & 1) != 0;
	/// <summary>TESObjectWEAP::IsTwoHanded's test: two-handed blade, two-handed blunt, staff or bow.</summary>
	public bool TwoHanded => Type == 1 || (Type > 2 && Type <= 5);
}

/// <summary>
/// An ARMO or CLOT record (TESObjectARMO::Load, TESObjectCLOT::Load) with its TESBipedModelForm BMDT: biped slot bits
/// (u16, bit n = BIPED_OBJECT n: 0 head, 1 hair, 2 upper body, 3 lower body, 4 hand, 5 foot, 6 right ring, 7 left ring,
/// 8 amulet, 13 shield, 14 torch, 15 tail) and the flags byte (0x80 heavy armor). ARMO DATA: rating u16 (×100), value u32,
/// health u32, weight float. CLOT DATA: value u32, weight float (clothing has no health nor rating).
/// </summary>
/// <param name="ArmorRating">TESObjectARMO::GetCalculatedArmorRating: DATA rating ÷ 100. The game truncates it to a whole
/// number wherever it rates armor ((UInt16)(SInt32) in CalcArmorRating's callers).</param>
/// <param name="Flags">BMDT's flags byte.</param>
public sealed record ArmorRecord( uint FormId, string EditorId, string Name, ushort Slots, bool IsClothing, bool Heavy,
	float ArmorRating, int Health, float Weight, int Value, uint Flags )
{
	public const int Head = 0, Hair = 1, UpperBody = 2, LowerBody = 3, Hand = 4, Foot = 5, RightRing = 6, LeftRing = 7,
		Amulet = 8, Shield = 13, Torch = 14, Tail = 15;
	public uint Enchantment { get; init; }
	public string MaleModel { get; init; }
	public string FemaleModel { get; init; }
	/// <summary>TESBipedModelForm::FillsBipedSlot( slot, false ).</summary>
	public bool Fills( int slot ) => slot >= 0 && (Slots & (1 << slot)) != 0;
}

/// <summary>An AMMO record: DATA's own 8 bytes (speed, flags byte), value u32, weight float, damage u16.</summary>
public sealed record AmmoRecord( uint FormId, string EditorId, string Name, float Speed, uint Flags, int Value, float Weight, int Damage, uint Enchantment );

/// <summary>
/// An LVLI record as TESLevItem::Load leaves it: LVLD (chance none in the low 7 bits, bit 7 sets "calculate from all
/// levels"), LVLF (the whole flags byte: 0x1 calculate from all levels ≤ the actor's, 0x2 calculate for each item in the
/// count, 0x4 use all), old-style DATA (any non-zero byte sets 0x2), LVLO entries (level u16, form u32, count u16; count 1
/// when the chunk is the old 8 bytes) kept sorted by level as TESLeveledList::AddLeveledObject inserts them (an entry goes
/// before the first of a higher level), with entries whose form doesn't exist dropped (TESLeveledList::InitItem).
/// </summary>
public sealed record LeveledItemList( uint FormId, string EditorId, int ChanceNone, uint Flags, (int Level, uint Item, int Count)[] Entries )
{
	public const uint CalcAllBelow = 1, MultCalc = 2, UseAll = 4;
}

/// <summary>
/// An ENCH record's cost as EnchantmentItem::GetCost(0) works it out (the ENIT cost when its flag 0x1 overrides it, else
/// EffectItemList::GetCost) and whether it is hostile (EffectItemList::IsHostile: any effect whose MGEF is flagged hostile,
/// or a script effect whose SCIT says so).
/// </summary>
public sealed record EnchantmentRecord( uint FormId, string EditorId, int Type, int Charge, float Cost, bool Hostile );

public sealed class ItemData
{
	public Dictionary<uint, WeaponRecord> Weapons { get; } = new();
	/// <summary>Armor and clothing (<see cref="ArmorRecord.IsClothing"/>).</summary>
	public Dictionary<uint, ArmorRecord> Armor { get; } = new();
	public Dictionary<uint, LeveledItemList> Leveled { get; } = new();
	public Dictionary<uint, AmmoRecord> Ammo { get; } = new();
	public Dictionary<uint, EnchantmentRecord> Enchantments { get; } = new();
	/// <summary>CSTY records whose CSTD flags (byte 0x50) have 0x40, "prefer ranged".</summary>
	public HashSet<uint> PreferRangedStyles { get; } = new();
	/// <summary>Every item form a leveled list or container may hold (TESLeveledList::InitItem drops entries not here).</summary>
	public HashSet<uint> Items { get; } = new();
	/// <summary>The plugin's f/i game settings.</summary>
	public IReadOnlyDictionary<string, float> Settings { get; set; } = new Dictionary<string, float>();
	/// <summary>TESLevItem::GetMaxLevelDifference: iLevItemLevelDifferenceMax.</summary>
	public int LevelDifferenceMax { get; set; }
}

/// <summary>What InitDefaultWorn equips: worn armor and clothing in the order it puts them on, the weapon, its arrows.</summary>
public sealed record OutfitResult( List<uint> Worn, WeaponRecord Weapon, AmmoRecord Ammo, float WeaponValue );

/// <summary>
/// NPC inventories and default outfits, ported from TESLeveledList (CalculateCurrentForm, CalculateCurrentFormList,
/// AddLeveledObject), TESContainer (AddObject, AddContainerContents, MultiplyContainerCounts, AddLevItemContainerToChanges),
/// InventoryChanges (InitLeveledItems, GetBestArmor, GetBestClothing, GetBestWeapon, GetBestAmmo) and TESNPC::InitDefaultWorn
/// with Actor::AddWornItem's slot replacement.
/// </summary>
public static class Equipment
{
	static readonly uint WEAP = FourCC.Of( "WEAP" ), ARMO = FourCC.Of( "ARMO" ), CLOT = FourCC.Of( "CLOT" ), LVLI = FourCC.Of( "LVLI" ),
		AMMO = FourCC.Of( "AMMO" ), ENCH = FourCC.Of( "ENCH" ), MGEF = FourCC.Of( "MGEF" ), CSTY = FourCC.Of( "CSTY" ),
		DATA = FourCC.Of( "DATA" ), FULL = FourCC.Of( "FULL" ), EDID = FourCC.Of( "EDID" ), MODL = FourCC.Of( "MODL" ),
		ENAM = FourCC.Of( "ENAM" ), BMDT = FourCC.Of( "BMDT" ), MOD2 = FourCC.Of( "MOD2" ), MOD3 = FourCC.Of( "MOD3" ),
		LVLD = FourCC.Of( "LVLD" ), LVLF = FourCC.Of( "LVLF" ), LVLO = FourCC.Of( "LVLO" ),
		ENIT = FourCC.Of( "ENIT" ), EFIT = FourCC.Of( "EFIT" ), SCIT = FourCC.Of( "SCIT" ), CSTD = FourCC.Of( "CSTD" );

	/// <summary>Item record types a container or leveled list may refer to.</summary>
	static readonly string[] ItemTypes = { "WEAP", "ARMO", "CLOT", "AMMO", "MISC", "BOOK", "ALCH", "INGR", "KEYM", "LIGH", "SGST", "SLGM", "APPA", "LVLI" };

	static IEnumerable<PluginRecord> Records( PluginFile plugin, uint type )
	{
		if ( plugin.FindTopGroup( type ) is not { } group ) yield break;
		foreach ( var entry in plugin.Children( group ) )
			if ( !entry.IsGroup && !entry.Record.IsDeleted )
				yield return plugin.ReadRecord( entry.Offset );
	}

	/// <summary>A chunk read into a zeroed buffer of at least the size the game reads.</summary>
	static byte[] Padded( ReadOnlySpan<byte> data, int size )
	{
		var buffer = new byte[Math.Max( size, data.Length )];
		data.CopyTo( buffer );
		return buffer;
	}

	/// <param name="settings">The plugin's game settings when already read (<see cref="GameSettings.ReadFloats"/>).</param>
	public static ItemData Read( PluginFile plugin, IReadOnlyDictionary<string, float> settings = null )
	{
		var data = new ItemData();
		settings ??= GameSettings.ReadFloats( plugin );
		data.Settings = settings;
		data.LevelDifferenceMax = settings.TryGetValue( "iLevItemLevelDifferenceMax", out var ldm ) ? (int)ldm : 0;

		foreach ( var type in ItemTypes )
		{
			if ( plugin.FindTopGroup( FourCC.Of( type ) ) is not { } group ) continue;
			foreach ( var entry in plugin.Children( group ) )
				if ( !entry.IsGroup && !entry.Record.IsDeleted ) data.Items.Add( entry.Record.FormId );
		}

		foreach ( var r in Records( plugin, WEAP ) ) data.Weapons[r.FormId] = ReadWeapon( r );
		foreach ( var (id, armor) in ReadArmor( plugin ) ) data.Armor[id] = armor;
		foreach ( var r in Records( plugin, AMMO ) ) data.Ammo[r.FormId] = ReadAmmo( r );
		foreach ( var r in Records( plugin, LVLI ) ) data.Leveled[r.FormId] = ReadLeveled( r, data.Items );
		ReadEnchantments( plugin, settings, data.Enchantments );
		foreach ( var r in Records( plugin, CSTY ) )
		{
			// TESCombatStyle::Load: CSTD into a zeroed struct; cFlags at 0x50, PREFER_RANGED 0x40
			if ( r.Find( CSTD ) is { } cstd && cstd.Data.Length > 0x50 && (cstd.Span[0x50] & 0x40) != 0 )
				data.PreferRangedStyles.Add( r.FormId );
		}
		return data;
	}

	static WeaponRecord ReadWeapon( PluginRecord r )
	{
		string editorId = null, name = null, model = null;
		int type = 0, damage = 0, health = 0, value = 0;
		float speed = 0, reach = 0, weight = 0;
		uint flags = 0, enchantment = 0;
		foreach ( var sub in r.Subrecords )
		{
			var d = sub.Span;
			if ( sub.Type == EDID ) editorId = sub.AsString();
			else if ( sub.Type == FULL ) name = sub.AsString();
			else if ( sub.Type == MODL ) model = sub.AsString();
			else if ( sub.Type == ENAM && d.Length >= 4 ) enchantment = BinaryPrimitives.ReadUInt32LittleEndian( d );
			else if ( sub.Type == DATA )
			{
				// TESForm::LoadData( &data, 0x10 ): OBJ_WEAP then value, health, weight, damage, each only while bytes remain
				var b = Padded( d, 0x1E );
				type = (sbyte)b[0];
				speed = BinaryPrimitives.ReadSingleLittleEndian( b.AsSpan( 4 ) );
				reach = BinaryPrimitives.ReadSingleLittleEndian( b.AsSpan( 8 ) );
				flags = b[0x0C];
				if ( d.Length > 0x10 ) value = (int)BinaryPrimitives.ReadUInt32LittleEndian( b.AsSpan( 0x10 ) );
				if ( d.Length > 0x14 ) health = (int)BinaryPrimitives.ReadUInt32LittleEndian( b.AsSpan( 0x14 ) );
				if ( d.Length > 0x18 ) weight = BinaryPrimitives.ReadSingleLittleEndian( b.AsSpan( 0x18 ) );
				if ( d.Length > 0x1C ) damage = BinaryPrimitives.ReadUInt16LittleEndian( b.AsSpan( 0x1C ) );
			}
		}
		// TESObjectWEAP::Load: "Clearing invalid type" (the char compares signed)
		if ( type >= 6 ) type = 0;
		return new WeaponRecord( r.FormId, editorId, name, model, type, speed, reach, damage, health, weight, value, flags, enchantment );
	}

	/// <summary>Only the plugin's armor and clothing (ARMO, CLOT), as <see cref="Read"/> reads them.</summary>
	public static Dictionary<uint, ArmorRecord> ReadArmor( PluginFile plugin )
	{
		var armor = new Dictionary<uint, ArmorRecord>();
		foreach ( var r in Records( plugin, ARMO ) ) armor[r.FormId] = ReadBiped( r, false );
		foreach ( var r in Records( plugin, CLOT ) ) armor[r.FormId] = ReadBiped( r, true );
		return armor;
	}

	static ArmorRecord ReadBiped( PluginRecord r, bool clothing )
	{
		string editorId = null, name = null, male = null, female = null;
		ushort slots = 0;
		byte bflags = 0;
		int rating = 0, value = 0, health = 0;
		float weight = 0;
		uint enchantment = 0;
		foreach ( var sub in r.Subrecords )
		{
			var d = sub.Span;
			if ( sub.Type == EDID ) editorId = sub.AsString();
			else if ( sub.Type == FULL ) name = sub.AsString();
			else if ( sub.Type == MODL ) male = sub.AsString();
			else if ( sub.Type == MOD3 ) female = sub.AsString();
			else if ( sub.Type == ENAM && d.Length >= 4 ) enchantment = BinaryPrimitives.ReadUInt32LittleEndian( d );
			else if ( sub.Type == BMDT )
			{
				// BIPED_MODEL: slots u16, flags u8, pad
				var b = Padded( d, 4 );
				slots = BinaryPrimitives.ReadUInt16LittleEndian( b );
				bflags = b[2];
			}
			else if ( sub.Type == DATA )
			{
				var b = Padded( d, 14 );
				if ( clothing )
				{
					// TESForm::LoadData( 0, 0 ): value, weight
					if ( d.Length > 0 ) value = (int)BinaryPrimitives.ReadUInt32LittleEndian( b );
					if ( d.Length > 4 ) weight = BinaryPrimitives.ReadSingleLittleEndian( b.AsSpan( 4 ) );
				}
				else
				{
					// TESForm::LoadData( &data.sRating, 2 ): rating, value, health, weight
					rating = BinaryPrimitives.ReadUInt16LittleEndian( b );
					if ( d.Length > 2 ) value = (int)BinaryPrimitives.ReadUInt32LittleEndian( b.AsSpan( 2 ) );
					if ( d.Length > 6 ) health = (int)BinaryPrimitives.ReadUInt32LittleEndian( b.AsSpan( 6 ) );
					if ( d.Length > 10 ) weight = BinaryPrimitives.ReadSingleLittleEndian( b.AsSpan( 10 ) );
				}
			}
		}
		// TESObjectARMO::GetArmorWeight / GetArmorSkill: flags byte bit 7. Clothing carries the byte too but has no weight class.
		bool heavy = !clothing && (bflags & 0x80) != 0;
		// GetCalculatedArmorRating: sRating / 100.0f
		return new ArmorRecord( r.FormId, editorId, name, slots, clothing, heavy, rating / 100.0f, health, weight, value, bflags )
		{
			Enchantment = enchantment, MaleModel = male, FemaleModel = female,
		};
	}

	static AmmoRecord ReadAmmo( PluginRecord r )
	{
		string editorId = null, name = null;
		float speed = 0, weight = 0;
		uint flags = 0, enchantment = 0;
		int value = 0, damage = 0;
		foreach ( var sub in r.Subrecords )
		{
			var d = sub.Span;
			if ( sub.Type == EDID ) editorId = sub.AsString();
			else if ( sub.Type == FULL ) name = sub.AsString();
			else if ( sub.Type == ENAM && d.Length >= 4 ) enchantment = BinaryPrimitives.ReadUInt32LittleEndian( d );
			else if ( sub.Type == DATA )
			{
				// TESForm::LoadData( &data, 8 ): AMMO_DATA (speed, flags byte) then value, weight, damage
				var b = Padded( d, 0x12 );
				speed = BinaryPrimitives.ReadSingleLittleEndian( b );
				flags = b[4];
				if ( d.Length > 8 ) value = (int)BinaryPrimitives.ReadUInt32LittleEndian( b.AsSpan( 8 ) );
				if ( d.Length > 12 ) weight = BinaryPrimitives.ReadSingleLittleEndian( b.AsSpan( 12 ) );
				if ( d.Length > 16 ) damage = BinaryPrimitives.ReadUInt16LittleEndian( b.AsSpan( 16 ) );
			}
		}
		return new AmmoRecord( r.FormId, editorId, name, speed, flags, value, weight, damage, enchantment );
	}

	static LeveledItemList ReadLeveled( PluginRecord r, HashSet<uint> items )
	{
		int chanceNone = 0;
		uint flags = 0;
		var entries = new List<(int Level, uint Item, int Count)>();
		foreach ( var sub in r.Subrecords )
		{
			var d = sub.Span;
			if ( sub.Type == LVLD && d.Length >= 1 )
			{
				byte c = d[0];
				if ( (c & 0x80) != 0 ) flags |= LeveledItemList.CalcAllBelow; else flags &= ~LeveledItemList.CalcAllBelow;
				chanceNone = c & 0x7F;
			}
			else if ( sub.Type == DATA && d.Length >= 1 )
			{
				// old format: SetMultCalc( cflags != 0 )
				if ( d[0] != 0 ) flags |= LeveledItemList.MultCalc; else flags &= ~LeveledItemList.MultCalc;
			}
			else if ( sub.Type == LVLF && d.Length >= 1 ) flags = d[0];
			else if ( sub.Type == LVLO )
			{
				// LEVELED_OBJECT::ReadWriteData read into a zeroed struct with count 1, at most 0xC bytes
				var b = new byte[12];
				d[..Math.Min( d.Length, 12 )].CopyTo( b );
				int level = BinaryPrimitives.ReadUInt16LittleEndian( b );
				uint form = BinaryPrimitives.ReadUInt32LittleEndian( b.AsSpan( 4 ) );
				int count = d.Length >= 10 ? BinaryPrimitives.ReadUInt16LittleEndian( b.AsSpan( 8 ) ) : 1;
				// TESLeveledList::AddLeveledObject: before the first entry of a higher level, else at the end
				int at = entries.FindIndex( e => e.Level > level );
				if ( at < 0 ) entries.Add( (level, form, count) ); else entries.Insert( at, (level, form, count) );
			}
		}
		// TESLeveledList::InitItem: entries whose form can't be found are removed (with a warning)
		entries.RemoveAll( e => !items.Contains( e.Item ) );
		return new LeveledItemList( r.FormId, r.EditorId, chanceNone, flags, entries.ToArray() );
	}

	/// <summary>MGEF (flags, base cost) by effect code, and ENCH costs via EffectItem::GetRawCost / GetCost and
	/// MagicFormulas::GetMagicEffectCost.</summary>
	static void ReadEnchantments( PluginFile plugin, IReadOnlyDictionary<string, float> settings, Dictionary<uint, EnchantmentRecord> result )
	{
		float S( string n, float f ) => settings.TryGetValue( n, out var v ) ? v : f;
		var effects = new Dictionary<uint, (uint Flags, float BaseCost)>();
		foreach ( var r in Records( plugin, MGEF ) )
		{
			// the editor ID is the four-character effect code (EffectSetting's iEffectID)
			if ( r.EditorId is not { Length: 4 } code || r.Find( DATA ) is not { Data.Length: >= 8 } d ) continue;
			effects[FourCC.Of( code )] = (d.AsUInt32(), d.AsSingle( 4 ));
		}
		const uint Hostile = 1, NoDuration = 128, NoMagnitude = 256, NoArea = 512, Disabled = 4194304;
		foreach ( var r in Records( plugin, ENCH ) )
		{
			int type = 0, charge = 0, costOverride = 0;
			byte eflags = 0;
			var items = new List<(uint Code, int Mag, int Area, int Dur, int Range, bool? ScriptHostile)>();
			foreach ( var sub in r.Subrecords )
			{
				var d = sub.Span;
				if ( sub.Type == ENIT )
				{
					var b = Padded( d, 16 );
					type = BinaryPrimitives.ReadInt32LittleEndian( b );
					charge = BinaryPrimitives.ReadInt32LittleEndian( b.AsSpan( 4 ) );
					costOverride = BinaryPrimitives.ReadInt32LittleEndian( b.AsSpan( 8 ) );
					eflags = b[12];
				}
				else if ( sub.Type == EFIT )
				{
					var b = Padded( d, 24 );
					items.Add( (BinaryPrimitives.ReadUInt32LittleEndian( b ), BinaryPrimitives.ReadInt32LittleEndian( b.AsSpan( 4 ) ),
						BinaryPrimitives.ReadInt32LittleEndian( b.AsSpan( 8 ) ), BinaryPrimitives.ReadInt32LittleEndian( b.AsSpan( 12 ) ),
						BinaryPrimitives.ReadInt32LittleEndian( b.AsSpan( 16 ) ), null) );
				}
				else if ( sub.Type == SCIT && items.Count > 0 )
				{
					// ScriptEffectSaveData: script, school, visuals effect, bHostile (0x0C)
					var b = Padded( d, 16 );
					var last = items[^1];
					items[^1] = last with { ScriptHostile = b[12] != 0 };
				}
			}
			bool hostile = false;
			float sum = 0;
			bool any = false;
			foreach ( var e in items )
			{
				if ( !effects.TryGetValue( e.Code, out var mgef ) ) continue;
				any = true;
				// EffectItem::IsHostile
				if ( e.ScriptHostile ?? (mgef.Flags & Hostile) != 0 ) hostile = true;
				if ( (mgef.Flags & Disabled) != 0 ) continue;
				// EffectItem::GetRawCost
				int mag = (mgef.Flags & NoMagnitude) != 0 ? 0 : e.Mag;
				int dur = (mgef.Flags & NoDuration) != 0 ? 0 : e.Dur;
				int area = (mgef.Flags & NoArea) != 0 || e.Range == 0 ? 0 : e.Area;
				// MagicFormulas::GetMagicEffectCost
				float farea = Math.Max( area * S( "fMagicAreaBaseCostMult", 0.15f ), 1.0f );
				float fdur = dur == 0 ? 1.0f : dur;
				float fbase = fdur * (S( "fMagicDurMagBaseCostMult", 0.1f ) * mgef.BaseCost);
				float fmag = mag == 0 ? 1.0f : MathF.Pow( mag, S( "fMagicCostScale", 1.25f ) );
				float raw = (e.Range == 2 ? S( "fMagicRangeTargetCostMult", 1.5f ) : 1.0f) * (fbase * farea * fmag);
				// EffectItem::GetCost( 0 ): floored, at least 1
				float cost = MathF.Floor( raw );
				sum += cost > 1.0f ? cost : 1.0f;
			}
			// EffectItemList::GetCost: 0 when empty, floored, not below 0; EnchantmentItem::GetCost: the override when flagged
			float total = !any ? 0 : sum < 0 ? 0 : MathF.Floor( sum );
			if ( (eflags & 1) != 0 ) total = costOverride;
			result[r.FormId] = new EnchantmentRecord( r.FormId, r.EditorId, type, charge, total, hostile );
		}
	}

	// ---- leveled lists ----

	/// <summary>A TESContainer object list: new objects go at the head (TESContainer::AddObject).</summary>
	sealed class Container
	{
		public readonly List<(uint Obj, int Count)> List = new();

		/// <summary>TESContainer::AddObject( obj, count, forceCount ).</summary>
		public void AddObject( uint obj, int count, bool force = false )
		{
			if ( count == 0 ) count = 1; // "Count of 0 not allowed on items"
			int i = List.FindIndex( e => e.Obj == obj );
			if ( i >= 0 )
			{
				int c = List[i].Count;
				if ( force ) c = count;
				else
				{
					if ( count < 0 ) { if ( c > 0 ) c = -c; count = -count; }
					if ( c >= 0 ) c += count; else c -= count;
				}
				List[i] = (obj, c);
			}
			else List.Insert( 0, (obj, count) );
		}

		public void AddContainerContents( Container other )
		{
			foreach ( var (obj, count) in other.List ) AddObject( obj, count );
		}

		public void MultiplyContainerCounts( int mult )
		{
			for ( int i = 0; i < List.Count; i++ ) List[i] = (List[i].Obj, List[i].Count * mult);
		}
	}

	/// <summary>
	/// TESLeveledList::CalculateCurrentForm: after the chance-none roll (Random() % 100 &lt; chance), the entries at or below
	/// the level form runs of equal level; a run restarts at each higher level until one at or above the minimum level is
	/// reached (the level itself, or with "calculate from all levels" the level less iLevItemLevelDifferenceMax, or -1 when
	/// that is 0, which keeps every entry). One of the last run and everything after it up to the level is picked at random.
	/// Quirks kept: entries of level 0 never start a run, so a list of only level-0 entries yields nothing.
	/// Lists nested deeper than <see cref="MaxLeveledDepth"/> (a list that holds itself) yield nothing.
	/// </summary>
	public static (uint Form, int Count) CalculateCurrentForm( ItemData data, LeveledItemList list, int level, bool recurse, Random random ) =>
		CalculateCurrentForm( data, list, level, recurse, random, 0 );

	/// <summary>How deep leveled lists may nest before the rest is dropped (the game has no guard: a list holding itself would
	/// recurse until the stack runs out).</summary>
	public const int MaxLeveledDepth = 32;

	static (uint Form, int Count) CalculateCurrentForm( ItemData data, LeveledItemList list, int level, bool recurse, Random random, int depth )
	{
		if ( depth > MaxLeveledDepth ) return (0, 0);
		if ( list.ChanceNone > 0 && random.Next() % 100 < list.ChanceNone ) return (0, 0);
		int minLevel = level;
		if ( (list.Flags & LeveledItemList.CalcAllBelow) != 0 )
		{
			int maxDiff = data.LevelDifferenceMax;
			minLevel = maxDiff != 0 ? level - maxDiff : -1;
		}
		int validCount = 1, bestLevel = 0, first = -1;
		bool minReached = false;
		var entries = list.Entries;
		for ( int i = 0; i < entries.Length; i++ )
		{
			int thisLevel = entries[i].Level;
			if ( thisLevel > level ) break;
			if ( thisLevel > bestLevel && (bestLevel == 0 || !minReached) )
			{
				if ( thisLevel >= minLevel ) minReached = true;
				validCount = 1;
				first = i;
				bestLevel = thisLevel;
			}
			else validCount++;
		}
		if ( first < 0 ) return (0, 0);
		int pick = first + random.Next() % validCount;
		if ( pick >= entries.Length ) return (0, 0);
		uint form = entries[pick].Item;
		int count = (ushort)entries[pick].Count;
		if ( recurse && data.Leveled.TryGetValue( form, out var nested ) )
		{
			var (sub, subCount) = CalculateCurrentForm( data, nested, level, recurse, random, depth + 1 );
			form = sub;
			count = (ushort)(subCount * count);
		}
		return (form, count);
	}

	/// <summary>
	/// TESLeveledList::CalculateCurrentFormList into a container. "Calculate from all levels" first lowers the level to
	/// the list's highest entry level. "For each item" picks <paramref name="count"/> times, else one pick has its count
	/// multiplied. A nested list is calculated with the original level (not the lowered one) and the picked count.
	/// </summary>
	static void CalculateCurrentFormList( ItemData data, LeveledItemList list, int level, int count, Container output, Random random, int depth = 0 )
	{
		count = (ushort)count;
		if ( output is null || count <= 0 || depth > MaxLeveledDepth ) return;
		int calcLevel = (ushort)level;
		if ( (list.Flags & LeveledItemList.CalcAllBelow) != 0 )
		{
			int maxLevel = 0;
			foreach ( var e in list.Entries ) if ( e.Level > maxLevel ) maxLevel = (ushort)e.Level;
			if ( maxLevel < calcLevel ) calcLevel = maxLevel;
		}
		var temp = new Container();
		if ( (list.Flags & LeveledItemList.MultCalc) != 0 )
		{
			for ( int i = 0; i < count; i++ )
			{
				var (form, c) = CalculateCurrentForm( data, list, calcLevel, false, random );
				if ( form == 0 || c == 0 ) continue;
				if ( data.Leveled.TryGetValue( form, out var nested ) ) CalculateCurrentFormList( data, nested, level, c, temp, random, depth + 1 );
				else temp.AddObject( form, c );
			}
		}
		else
		{
			var (form, c) = CalculateCurrentForm( data, list, calcLevel, false, random );
			if ( form != 0 && c != 0 )
			{
				if ( data.Leveled.TryGetValue( form, out var nested ) ) CalculateCurrentFormList( data, nested, level, c, temp, random, depth + 1 );
				else temp.AddObject( form, c );
				temp.MultiplyContainerCounts( count );
			}
		}
		output.AddContainerContents( temp );
	}

	/// <summary>
	/// One leveled list worked out as the game does (CalculateCurrentFormList into a fresh container), items in the
	/// container's order.
	/// </summary>
	public static List<(uint Item, int Count)> CalculateLeveledList( ItemData data, uint list, int level, int count, Random random )
	{
		var temp = new Container();
		if ( data.Leveled.TryGetValue( list, out var l ) ) CalculateCurrentFormList( data, l, level, count, temp, random );
		return temp.List;
	}

	/// <summary>
	/// The level InventoryChanges::InitLeveledItems works an actor's leveled items out at: the player's level, or the actor's
	/// own when that is lower.
	/// </summary>
	public static int LeveledItemLevel( NpcStats npc, int playerLevel ) => Math.Min( playerLevel, npc?.Level ?? playerLevel );

	/// <summary>
	/// InventoryChanges::InitLeveledItems: each LVLI entry of the container (in the container's order, as NpcStats.Items
	/// holds it) is calculated for |count| at <paramref name="level"/> (see <see cref="LeveledItemLevel"/>) and its items
	/// added as inventory changes (AddLevItemContainerToChanges / AddItem: a new object is appended, a repeated one adds to
	/// its count). The result: the container's other items in its order, then the added items in the changes' order; an
	/// added item the container already holds adds to that entry.
	/// </summary>
	public static List<(uint Item, int Count)> Resolve( ItemData data, IEnumerable<(uint Item, int Count)> inventory, int level, Random random )
	{
		var result = new List<(uint Item, int Count)>();
		var changes = new List<(uint Item, int Count)>();
		var changeIndex = new Dictionary<uint, int>();
		var container = inventory.ToList();
		var inContainer = new HashSet<uint>();
		var resultIndex = new Dictionary<uint, int>(); // each object's first entry in the result
		foreach ( var (item, count) in container )
		{
			inContainer.Add( item );
			if ( data.Leveled.ContainsKey( item ) ) continue;
			resultIndex.TryAdd( item, result.Count );
			result.Add( (item, count) );
		}
		short calcLevel = (short)level;
		foreach ( var (item, count) in container )
		{
			if ( !data.Leveled.TryGetValue( item, out var list ) ) continue;
			var temp = new Container();
			CalculateCurrentFormList( data, list, (ushort)calcLevel, Math.Abs( count ), temp, random );
			foreach ( var (obj, c) in temp.List )
			{
				int n = c == 0 ? 1 : c;
				if ( changeIndex.TryGetValue( obj, out int i ) ) changes[i] = (obj, changes[i].Count + n);
				else { changeIndex[obj] = changes.Count; changes.Add( (obj, n) ); }
			}
		}
		foreach ( var (obj, n) in changes )
		{
			if ( resultIndex.TryGetValue( obj, out int i ) && inContainer.Contains( obj ) ) result[i] = (obj, result[i].Count + n);
			else result.Add( (obj, n) );
		}
		return result;
	}

	// ---- default outfit ----

	public static (List<uint> Worn, WeaponRecord Weapon) Outfit( ItemData data, IReadOnlyList<(uint Item, int Count)> resolved, NpcStats npc )
	{
		var o = DefaultWorn( data, resolved, npc );
		return (o.Worn, o.Weapon);
	}

	/// <summary>Splits a resolved inventory back into the base container's entries and the leveled items' changes.</summary>
	sealed class Inventory
	{
		public List<(uint Item, int Count)> Base = new(), Changes = new();
		public HashSet<uint> BaseObjects = new();
	}

	static Inventory Split( IReadOnlyList<(uint Item, int Count)> resolved, NpcStats npc )
	{
		var inv = new Inventory();
		foreach ( var (item, _) in npc.Items ) inv.BaseObjects.Add( item );
		foreach ( var e in resolved )
			if ( inv.BaseObjects.Contains( e.Item ) ) inv.Base.Add( e );
			else if ( e.Count != 0 ) inv.Changes.Add( e );
		return inv;
	}

	/// <summary>
	/// TESNPC::InitDefaultWorn( armor, weapon, false, false ) on a freshly loaded NPC (nothing worn yet): the best armor of
	/// the upper body, lower body, foot, hand, hair, head, shield, rings and amulet slots (GetBestArmor), the best weapon
	/// (GetBestWeapon) and, for a bow, arrows (GetBestAmmo); clothing (GetBestClothing) for each slot that got no armor.
	/// They go on in this order: amulet, left ring, right ring, upper body, lower body unless the upper body piece covers
	/// it, hand unless covered by those, foot, hair, head likewise, shield, weapon, arrows; each piece not already worn, and
	/// (Actor::AddWornItem) taking off any worn piece sharing a slot with it (rings take a free hand instead). Not ported:
	/// the torch (GetBestLight), ownership and condition (a fresh inventory has neither).
	/// </summary>
	public static OutfitResult DefaultWorn( ItemData data, IReadOnlyList<(uint Item, int Count)> resolved, NpcStats npc, bool armor = true, bool weapon = true )
	{
		var f = new WeaponFormulas( data.Settings );
		var inv = Split( resolved, npc );
		uint upper = 0, lower = 0, feet = 0, hand = 0, hair = 0, head = 0, shield = 0, rightRing = 0, leftRing = 0, amulet = 0;
		if ( armor )
		{
			upper = BestArmor( data, inv, npc, f, ArmorRecord.UpperBody );
			lower = BestArmor( data, inv, npc, f, ArmorRecord.LowerBody );
			feet = BestArmor( data, inv, npc, f, ArmorRecord.Foot );
			hand = BestArmor( data, inv, npc, f, ArmorRecord.Hand );
			hair = BestArmor( data, inv, npc, f, ArmorRecord.Hair );
			head = BestArmor( data, inv, npc, f, ArmorRecord.Head );
			shield = BestArmor( data, inv, npc, f, ArmorRecord.Shield );
			rightRing = BestArmor( data, inv, npc, f, ArmorRecord.RightRing );
			leftRing = BestArmor( data, inv, npc, f, ArmorRecord.LeftRing );
			amulet = BestArmor( data, inv, npc, f, ArmorRecord.Amulet );
		}
		float weaponValue = 0;
		WeaponRecord best = null;
		if ( weapon ) (best, weaponValue) = BestWeapon( data, inv, npc, f );
		AmmoRecord ammo = best is { Type: WeaponRecord.Bow } ? BestAmmo( data, inv ) : null;

		if ( upper == 0 ) upper = BestClothing( data, inv, ArmorRecord.UpperBody );
		if ( lower == 0 ) lower = BestClothing( data, inv, ArmorRecord.LowerBody );
		if ( feet == 0 ) feet = BestClothing( data, inv, ArmorRecord.Foot );
		if ( hand == 0 ) hand = BestClothing( data, inv, ArmorRecord.Hand );
		if ( hair == 0 ) hair = BestClothing( data, inv, ArmorRecord.Hair );
		if ( head == 0 ) head = BestClothing( data, inv, ArmorRecord.Head );
		if ( shield == 0 ) shield = BestClothing( data, inv, ArmorRecord.Shield );
		if ( amulet == 0 ) amulet = BestClothing( data, inv, ArmorRecord.Amulet );
		if ( rightRing == 0 ) rightRing = BestClothing( data, inv, ArmorRecord.RightRing );
		if ( leftRing == 0 ) leftRing = BestClothing( data, inv, ArmorRecord.LeftRing );

		var worn = new List<uint>();
		ArmorRecord Model( uint id ) => id != 0 && data.Armor.TryGetValue( id, out var a ) ? a : null;
		void Wear( uint id )
		{
			if ( id == 0 || worn.Contains( id ) ) return;
			var model = Model( id );
			if ( model is not null && !model.Fills( ArmorRecord.LeftRing ) && !model.Fills( ArmorRecord.RightRing ) )
				worn.RemoveAll( w => Model( w ) is { } other && (other.Slots & model.Slots & 0xFFFF) != 0 );
			worn.Add( id );
		}
		bool Covers( uint id, int slot ) => Model( id )?.Fills( slot ) ?? false;

		Wear( amulet );
		Wear( leftRing );
		Wear( rightRing );
		uint upperModel = 0, lowerModel = 0, handModel = 0, feetModel = 0, hairModel = 0;
		if ( upper != 0 && !worn.Contains( upper ) ) { Wear( upper ); upperModel = upper; }
		if ( !Covers( upperModel, ArmorRecord.LowerBody ) && lower != 0 && !worn.Contains( lower ) ) { Wear( lower ); lowerModel = lower; }
		if ( !(Covers( upperModel, ArmorRecord.Hand ) || Covers( lowerModel, ArmorRecord.Hand )) && hand != 0 && !worn.Contains( hand ) )
		{ Wear( hand ); handModel = hand; }
		if ( !(Covers( upperModel, ArmorRecord.Foot ) || Covers( lowerModel, ArmorRecord.Foot ) || Covers( handModel, ArmorRecord.Foot ))
			&& feet != 0 && !worn.Contains( feet ) ) { Wear( feet ); feetModel = feet; }
		if ( !(Covers( upperModel, ArmorRecord.Hair ) || Covers( lowerModel, ArmorRecord.Hair ) || Covers( handModel, ArmorRecord.Hair )
			|| Covers( feetModel, ArmorRecord.Hair )) && hair != 0 && !worn.Contains( hair ) ) { Wear( hair ); hairModel = hair; }
		if ( !(Covers( upperModel, ArmorRecord.Head ) || Covers( lowerModel, ArmorRecord.Head ) || Covers( handModel, ArmorRecord.Head )
			|| Covers( hairModel, ArmorRecord.Head ) || Covers( feetModel, ArmorRecord.Head )) ) Wear( head );
		Wear( shield );
		return new OutfitResult( worn, best, best is not null ? ammo : null, weaponValue );
	}

	/// <summary>
	/// InventoryChanges::GetBestArmor: the highest CombatFormulas::CalcArmorRating (strictly higher replaces, so the first of
	/// equals stays) over the container's ARMO entries filling the slot, then the added ones the container doesn't hold.
	/// Quirk kept: the condition argument is the armor's raw health (DATA health), not a fraction, so sturdier armor rates
	/// higher in proportion; an added piece needs health above 0.
	/// </summary>
	static uint BestArmor( ItemData data, Inventory inv, NpcStats npc, WeaponFormulas f, int slot )
	{
		float high = -float.MaxValue;
		uint result = 0;
		float Rate( ArmorRecord a ) => f.CalcArmorRating( (ushort)(int)a.ArmorRating, npc.Skills[WeaponFormulas.ArmorSkillFor( a )],
			npc.Attributes[NpcStats.Luck], a.Health );
		foreach ( var (item, _) in inv.Base )
		{
			if ( !data.Armor.TryGetValue( item, out var a ) || a.IsClothing || !a.Fills( slot ) ) continue;
			float r = Rate( a );
			if ( r > high ) { high = r; result = item; }
		}
		foreach ( var (item, count) in inv.Changes )
		{
			if ( !data.Armor.TryGetValue( item, out var a ) || a.IsClothing || !a.Fills( slot ) || count < 0 ) continue;
			if ( !(a.Health > 0) ) continue;
			float r = Rate( a );
			if ( r > high ) { high = r; result = item; }
		}
		return result;
	}

	/// <summary>InventoryChanges::GetBestClothing: the most valuable clothing filling the slot (GetActorClothingDesirability is the value).</summary>
	static uint BestClothing( ItemData data, Inventory inv, int slot )
	{
		float high = -float.MaxValue;
		uint result = 0;
		foreach ( var (item, _) in inv.Base.Concat( inv.Changes ) )
		{
			if ( !data.Armor.TryGetValue( item, out var c ) || !c.IsClothing || !c.Fills( slot ) ) continue;
			float desire = c.Value;
			if ( desire > high ) { high = desire; result = item; }
		}
		return result;
	}

	/// <summary>
	/// InventoryChanges::GetBestAmmo: the container's arrows with the most damage, unless an added kind does more
	/// (GetActorAmmoDesirability is the damage; strictly more replaces).
	/// </summary>
	static AmmoRecord BestAmmo( ItemData data, Inventory inv )
	{
		float high = -float.MaxValue;
		AmmoRecord best = null, temp = null;
		foreach ( var (item, _) in inv.Base )
			if ( data.Ammo.TryGetValue( item, out var a ) && a.Damage > high ) { high = a.Damage; best = a; }
		foreach ( var (item, count) in inv.Changes )
		{
			if ( !data.Ammo.TryGetValue( item, out var a ) || count == 0 ) continue;
			if ( a.Damage > high ) { high = a.Damage; temp = a; }
		}
		// quirk kept: the desirability of no arrows is 0, so added arrows of 0 damage never replace "none"
		if ( temp is not null && temp != best && (best?.Damage ?? 0) < temp.Damage ) best = temp;
		return best;
	}

	/// <summary>
	/// InventoryChanges::GetBestWeapon( npc, out value, any type, true ). Over the container's weapons: a staff with a
	/// non-hostile enchantment is skipped, a bow needs arrows (GetBestAmmo) and adds the best arrow's damage, a combat style
	/// preferring ranged adds 3000 to bows and staves; each is rated by CalcWeaponScore with the base skill, Luck and
	/// Strength. Then over the added (leveled) weapons the container doesn't hold, which always carry extra data, so
	/// CalcWeaponScore with -1: their own damage only, no arrow damage and no ranged bonus (quirk kept); a staff isn't
	/// checked for a hostile enchantment there (quirk kept). Strictly higher replaces. The value returned is
	/// ChooseMeleeWeapon( best score ).
	/// Quirks kept: the fatigue is 1 (the "actor" is a dynamic_cast of the base container, never an Actor), and the
	/// condition is 1 for a fresh inventory.
	/// </summary>
	static (WeaponRecord, float) BestWeapon( ItemData data, Inventory inv, NpcStats npc, WeaponFormulas f )
	{
		float high = -float.MaxValue;
		WeaponRecord best = null;
		bool rangedPreferred = npc.CombatStyle != 0 && data.PreferRangedStyles.Contains( npc.CombatStyle );
		int luck = npc.Attributes[NpcStats.Luck], strength = npc.Attributes[NpcStats.Strength];
		const float fatigue = 1.0f, condition = 1.0f;
		float HostileCost( uint ench ) => ench != 0 && data.Enchantments.TryGetValue( ench, out var e ) && e.Hostile ? e.Cost : 0;
		var arrow = BestAmmo( data, inv ); // the same for every weapon: worked out once

		foreach ( var (item, _) in inv.Base )
		{
			if ( !data.Weapons.TryGetValue( item, out var w ) ) continue;
			if ( w.Type == WeaponRecord.Staff && w.Enchantment != 0 && data.Enchantments.TryGetValue( w.Enchantment, out var se ) && !se.Hostile )
				continue;
			if ( w.Type == WeaponRecord.Bow && arrow is null ) continue;
			float attack = w.Damage;
			if ( arrow is not null && w.Type == WeaponRecord.Bow ) attack += arrow.Damage;
			if ( rangedPreferred && (w.Type == WeaponRecord.Bow || w.Type == WeaponRecord.Staff) ) attack += 3000.0f;
			int skill = npc.Skills[WeaponFormulas.SkillFor( w )];
			float desire = f.WeaponScore( w, condition, skill, luck, strength, fatigue, (int)attack, HostileCost( w.Enchantment ) );
			if ( desire > high ) { high = desire; best = w; }
		}
		foreach ( var (item, count) in inv.Changes )
		{
			if ( !data.Weapons.TryGetValue( item, out var w ) || count == 0 ) continue;
			if ( count < 0 ) continue;
			if ( w.Type == WeaponRecord.Bow && arrow is null ) continue;
			if ( !(w.Health > 0) ) continue;
			int skill = npc.Skills[WeaponFormulas.SkillFor( w )];
			float desire = f.WeaponScore( w, condition, skill, luck, strength, fatigue, -1.0f, HostileCost( w.Enchantment ) );
			if ( desire > high ) { high = desire; best = w; }
		}
		return (best, f.ChooseMeleeWeapon( high ));
	}
}

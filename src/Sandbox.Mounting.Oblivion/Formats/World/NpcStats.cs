using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using Oblivion.Formats.Plugin;

namespace Oblivion.Formats.World;

/// <summary>
/// An NPC_ record's base statistics as the game holds them after loading (TESNPC::Load, TESNPC::InitItem and, for
/// auto-calculated NPCs or NPCs levelled with the player, TESNPC::InitValues).
/// </summary>
/// <param name="Level">TESActorBaseData::GetLevel: ACBS level, or for a PC-level-offset NPC the offset plus the player's
/// level, clamped to the ACBS calc min/max level (each only when above 0), else to at least 1.</param>
/// <param name="Attributes">Strength, Intelligence, Willpower, Agility, Speed, Endurance, Personality, Luck.</param>
/// <param name="Skills">The 21 skills in the game's order (Armorer .. Speechcraft, actor values 12..32).</param>
/// <param name="Magicka">ACBS spell points (or the auto-calculated base magicka).</param>
/// <param name="Fatigue">ACBS fatigue (or the auto-calculated base fatigue).</param>
/// <param name="Flags">ACBS flags: 0x1 female, 0x2 essential, 0x8 respawn, 0x10 auto-calc stats, 0x80 PC level offset, ...</param>
/// <param name="Factions">SNAM, after TESActorBaseData::SetFactionRank: a repeated faction keeps its latest rank, rank -1
/// removes an earlier entry of the faction. Head-first, as the game's list holds them (each new faction is added at the head,
/// so this is the reverse of the record's order).</param>
/// <param name="Packages">PKID in record order (PackageList::AddPackage appends).</param>
/// <param name="Items">CNTO after TESContainer::AddObject: a repeated item keeps its latest count; head-first (reverse order).</param>
public sealed record NpcStats( uint FormId, string EditorId, string Name, int Level, bool PcLevelOffset,
	int[] Attributes,
	int[] Skills,
	int Health, int Magicka, int Fatigue,
	int Aggression, int Confidence, int Energy, int Responsibility,
	uint Class, uint Race, uint CombatStyle, bool Female, bool AutoCalc, uint Flags,
	(uint Faction, int Rank)[] Factions, uint[] Packages, (uint Item, int Count)[] Items )
{
	public const int Strength = 0, Intelligence = 1, Willpower = 2, Agility = 3, Speed = 4, Endurance = 5, Personality = 6, Luck = 7;

	public const int Armorer = 0, Athletics = 1, Blade = 2, Block = 3, Blunt = 4, HandToHand = 5, HeavyArmor = 6, Alchemy = 7,
		Alteration = 8, Conjuration = 9, Destruction = 10, Illusion = 11, Mysticism = 12, Restoration = 13, Acrobatics = 14,
		LightArmor = 15, Marksman = 16, Mercantile = 17, Security = 18, Sneak = 19, Speechcraft = 20;

	public const uint FlagFemale = 0x1, FlagEssential = 0x2, FlagAutoCalc = 0x10, FlagPcLevelOffset = 0x80;

	/// <summary>ACBS barter gold.</summary>
	public int BarterGold { get; init; }
	/// <summary>ACBS calc min / max level (used only for PC-level-offset NPCs).</summary>
	public int CalcMinLevel { get; init; }
	public int CalcMaxLevel { get; init; }
	/// <summary>The raw ACBS level (the offset, for a PC-level-offset NPC).</summary>
	public int RecordLevel { get; init; }
	/// <summary>Whether TESNPC::InitValues ran for this NPC (it needs the race and the class to resolve).</summary>
	public bool Calculated { get; init; }
	/// <summary>AIDT services and training (InitValues copies them from the class).</summary>
	public uint ServiceFlags { get; init; }
	public int TrainingSkill { get; init; }
	public int TrainingLevel { get; init; }
	/// <summary>TESNPC::InitItem: an NPC whose base health is 0 or less starts dead.</summary>
	public bool StartsDead => Health <= 0;
}

/// <summary>
/// Reads NPC_ records with their base stats. Port of TESNPC::Load (DATA, ACBS, AIDT, SNAM, PKID, CNTO, CNAM, RNAM, ZNAM),
/// TESForm::LoadData (DATA's base-form part: health u32 then the eight attribute bytes after the 21 skill bytes),
/// TESNPC::InitItem and TESNPC::InitValues, with GamePlayFormulas::CalcNPCBaseHealth / CalculateMagicka (1.2 build)
/// and Calc_ActorBaseFatigue. Races, classes and skills are looked up in the same plugin.
/// </summary>
public static class NpcStatsReader
{
	static readonly uint NPC_ = FourCC.Of( "NPC_" ), RACE = FourCC.Of( "RACE" ), CLAS = FourCC.Of( "CLAS" ), SKIL = FourCC.Of( "SKIL" ),
		DATA = FourCC.Of( "DATA" ), ATTR = FourCC.Of( "ATTR" ), ACBS = FourCC.Of( "ACBS" ), AIDT = FourCC.Of( "AIDT" ),
		SNAM = FourCC.Of( "SNAM" ), PKID = FourCC.Of( "PKID" ), CNTO = FourCC.Of( "CNTO" ), CNAM = FourCC.Of( "CNAM" ),
		RNAM = FourCC.Of( "RNAM" ), ZNAM = FourCC.Of( "ZNAM" ), FULL = FourCC.Of( "FULL" ), EDID = FourCC.Of( "EDID" );

	const int SkillStart = 12; // ActorValue::SKILL_START (Armorer)
	const int SpecCombat = 0, SpecMagic = 1;

	/// <summary>RACE: ATTR (male then female attribute bytes) and DATA's seven skill bonuses (actor value, bonus; -1 unused).</summary>
	sealed record RaceStats( byte[] Male, byte[] Female, (int Skill, int Bonus)[] SkillBonuses );

	/// <summary>CLAS DATA (CLASS_DATA): primary/secondary attribute, specialization, seven major skills (actor values),
	/// flags, services, training skill and level.</summary>
	sealed record ClassStats( uint FormId, int Primary, int Secondary, int Specialization, int[] MajorSkills, uint Services, int TrainingSkill, int TrainingLevel );

	/// <summary>SKIL DATA (SKILL_DATA): governing attribute and specialization.</summary>
	readonly record struct SkillStats( int Attribute, int Specialization );

	/// <param name="settings">The plugin's game settings when already read (<see cref="GameSettings.ReadFloats"/>).</param>
	public static Dictionary<uint, NpcStats> Read( PluginFile plugin, int playerLevel = 1, IReadOnlyDictionary<string, float> settings = null )
	{
		settings ??= GameSettings.ReadFloats( plugin );
		float Get( string name, float fallback ) => settings.TryGetValue( name, out var v ) ? v : fallback;
		var s = new Settings(
			Get( "fAttributeClassPrimaryBonus", 5.0f ), Get( "fAttributeClassSecondaryBonus", 5.0f ),
			Get( "fNPCAttributeHealthMult", 0.5f ), (int)Get( "iNPCBasePerLevelHealthMult", 4 ),
			(int)Get( "iLowLevelNPCMaxLevel", 3 ), Get( "fLowLevelNPCBaseHealthMult", 0.25f ),
			Get( "fNPCBaseMagickaMult", 0.2f ), Get( "fPCBaseMagickaMult", 0.5f ), Get( "fPCBaseHealthMult", 2.0f ),
			(uint)Get( "iClassCharactergenClass", 143590 ) );

		var races = ReadRaces( plugin );
		var classes = ReadClasses( plugin );
		var skills = ReadSkills( plugin );

		var result = new Dictionary<uint, NpcStats>();
		if ( plugin.FindTopGroup( NPC_ ) is not { } group ) return result;
		foreach ( var entry in plugin.Children( group ) )
		{
			if ( entry.IsGroup || entry.Record.IsDeleted ) continue;
			var record = plugin.ReadRecord( entry.Offset );
			if ( Load( record, playerLevel, races, classes, skills, s ) is { } npc )
				result[npc.FormId] = npc;
		}
		return result;
	}

	sealed record Settings( float ClassPrimaryBonus, float ClassSecondaryBonus, float NpcAttributeHealthMult, int NpcBasePerLevelHealthMult,
		int LowLevelNpcMaxLevel, float LowLevelNpcBaseHealthMult, float NpcBaseMagickaMult, float PcBaseMagickaMult, float PcBaseHealthMult,
		uint CharGenClass );

	static NpcStats Load( PluginRecord record, int playerLevel, Dictionary<uint, RaceStats> races, Dictionary<uint, ClassStats> classes,
		SkillStats?[] skillInfo, Settings s )
	{
		string editorId = null, name = null;
		var skills = new int[21];
		var attributes = new int[8];
		int health = 0;
		uint flags = 0;
		int spellPoints = 0, fatigue = 0, barterGold = 0, level = 1, calcMin = 0, calcMax = 0;
		int aggression = 0, confidence = 0, energy = 0, responsibility = 0, trainingSkill = 0, trainingLevel = 0;
		uint services = 0, cls = 0, race = 0, combatStyle = 0;
		var factions = new List<(uint Faction, int Rank)>();
		var packages = new List<uint>();
		var items = new List<(uint Item, int Count)>();

		foreach ( var sub in record.Subrecords )
		{
			var d = sub.Span;
			if ( sub.Type == EDID ) editorId = sub.AsString();
			else if ( sub.Type == FULL ) name = sub.AsString();
			else if ( sub.Type == DATA )
			{
				// TESNPC::Load: the chunk less GetDataSizeAdded (TESHealthForm 4 + TESAttributes 8) is either the old layout
				// (pad, 21 skills, pad: 0x17) or the 21 skill bytes; anything else is ignored (with a warning) and loads nothing.
				const int added = 12;
				int own = d.Length - added;
				int skillOffset;
				if ( own == 0x17 ) skillOffset = 1;
				else if ( own == 0x15 ) skillOffset = 0;
				else continue;
				for ( int i = 0; i < 21; i++ ) skills[i] = d[skillOffset + i];
				// TESForm::LoadData: after the form's own asSize bytes, TESHealthForm's u32 then TESAttributes' 8 bytes
				health = (int)BinaryPrimitives.ReadUInt32LittleEndian( d[own..] );
				for ( int i = 0; i < 8; i++ ) attributes[i] = d[own + 4 + i];
			}
			else if ( sub.Type == ACBS && d.Length >= 0x10 )
			{
				// ACTOR_BASE_DATA: flags i32, spell points u16, fatigue u16, barter gold u16, level i16, calc min u16, calc max u16
				flags = BinaryPrimitives.ReadUInt32LittleEndian( d );
				spellPoints = BinaryPrimitives.ReadUInt16LittleEndian( d[4..] );
				fatigue = BinaryPrimitives.ReadUInt16LittleEndian( d[6..] );
				barterGold = BinaryPrimitives.ReadUInt16LittleEndian( d[8..] );
				level = BinaryPrimitives.ReadInt16LittleEndian( d[10..] );
				calcMin = BinaryPrimitives.ReadUInt16LittleEndian( d[12..] );
				calcMax = BinaryPrimitives.ReadUInt16LittleEndian( d[14..] );
			}
			else if ( sub.Type == AIDT )
			{
				// AIDATA (0xC read): aggression, confidence, energy, responsibility, services u32, training skill, training level
				var ai = Padded( d, 12 );
				aggression = ai[0]; confidence = ai[1]; energy = ai[2]; responsibility = ai[3];
				services = BinaryPrimitives.ReadUInt32LittleEndian( ai[4..] );
				trainingSkill = ai[8]; trainingLevel = ai[9];
			}
			else if ( sub.Type == SNAM )
			{
				var f = Padded( d, 8 );
				SetFactionRank( factions, BinaryPrimitives.ReadUInt32LittleEndian( f ), (sbyte)f[4] );
			}
			else if ( sub.Type == PKID && d.Length >= 4 ) packages.Add( BinaryPrimitives.ReadUInt32LittleEndian( d ) );
			else if ( sub.Type == CNTO )
			{
				var c = Padded( d, 8 );
				AddObject( items, BinaryPrimitives.ReadUInt32LittleEndian( c ), BinaryPrimitives.ReadInt32LittleEndian( c[4..] ) );
			}
			else if ( sub.Type == CNAM && d.Length >= 4 ) cls = BinaryPrimitives.ReadUInt32LittleEndian( d );
			else if ( sub.Type == RNAM && d.Length >= 4 ) race = BinaryPrimitives.ReadUInt32LittleEndian( d );
			else if ( sub.Type == ZNAM && d.Length >= 4 ) combatStyle = BinaryPrimitives.ReadUInt32LittleEndian( d );
		}

		bool female = (flags & NpcStats.FlagFemale) != 0;
		bool autoCalc = (flags & NpcStats.FlagAutoCalc) != 0;
		bool pcLevel = (flags & NpcStats.FlagPcLevelOffset) != 0;

		// TESActorBaseData::GetLevel
		int actualLevel = level;
		if ( pcLevel )
		{
			short slevel = (short)(level + playerLevel);
			if ( calcMin > 0 && slevel < calcMin ) slevel = (short)calcMin;
			else if ( calcMax > 0 && slevel > calcMax ) slevel = (short)calcMax;
			else if ( slevel < 1 ) slevel = 1;
			actualLevel = slevel;
		}

		// TESNPC::InitItem runs InitValues for auto-calc NPCs; TESDataHandler::UpdateAutoCalcNPCs (after loading a game, on
		// level up, ...) runs it again for every NPC that levels with the player, auto-calc flag or not. So the stats the game
		// plays with are InitValues' for either flag.
		bool calculated = false;
		if ( (autoCalc || pcLevel) && races.TryGetValue( race, out var raceStats ) && classes.TryGetValue( cls, out var classStats ) )
		{
			calculated = true;
			InitValues( record.FormId, actualLevel, female, raceStats, classStats, skillInfo, s, attributes, skills,
				out var calcHealth, out var calcMagicka, out var calcFatigue );
			health = calcHealth;
			// SetSpellPoints / SetFatigue store into ACBS's u16 fields
			spellPoints = (ushort)calcMagicka;
			fatigue = (ushort)calcFatigue;
			services = classStats.Services;
			trainingSkill = classStats.TrainingSkill;
			trainingLevel = classStats.TrainingLevel;
		}

		// TESNPC::InitItem: the player's base fatigue, health and magicka are zeroed
		if ( record.FormId == 7 ) { fatigue = 0; health = 0; spellPoints = 0; }

		return new NpcStats( record.FormId, editorId, name, actualLevel, pcLevel, attributes, skills,
			health, spellPoints, fatigue, aggression, confidence, energy, responsibility,
			cls, race, combatStyle, female, autoCalc, flags, factions.ToArray(), packages.ToArray(), items.ToArray() )
		{
			BarterGold = barterGold, CalcMinLevel = calcMin, CalcMaxLevel = calcMax, RecordLevel = level, Calculated = calculated,
			ServiceFlags = services, TrainingSkill = trainingSkill, TrainingLevel = trainingLevel,
		};
	}

	/// <summary>TESActorBaseData::SetFactionRank, list order included (new entries at the head).</summary>
	static void SetFactionRank( List<(uint Faction, int Rank)> list, uint faction, sbyte rank )
	{
		if ( faction == 0 ) return;
		for ( int i = 0; i < list.Count; i++ )
		{
			if ( list[i].Faction != faction ) continue;
			// quirk: RemoveHead on the found node removes that entry
			if ( rank == -1 ) list.RemoveAt( i );
			else list[i] = (faction, rank);
			return;
		}
		// quirk, kept: a first entry with rank -1 is added as is
		list.Insert( 0, (faction, rank) );
	}

	/// <summary>TESContainer::AddObject (file form): a repeated object takes the new count, a new one goes at the head.</summary>
	static void AddObject( List<(uint Item, int Count)> list, uint item, int count )
	{
		for ( int i = 0; i < list.Count; i++ )
			if ( list[i].Item == item ) { list[i] = (item, count); return; }
		list.Insert( 0, (item, count) );
	}

	/// <summary>A chunk read into a zeroed buffer of the size the game reads (GetChunkData copies at most that much).</summary>
	static byte[] Padded( ReadOnlySpan<byte> data, int size )
	{
		var buffer = new byte[size];
		data[..Math.Min( data.Length, size )].CopyTo( buffer );
		return buffer;
	}

	/// <summary>fistp under the default rounding mode (round to nearest, ties to even): FastFloatToInt.</summary>
	static int FastFloatToInt( float f ) => (int)MathF.Round( f, MidpointRounding.ToEven );

	/// <summary>TESNPC::InitValues(false), PC 1.2 build (the double-precision constants).</summary>
	static void InitValues( uint formId, int level, bool female, RaceStats race, ClassStats cls, SkillStats?[] skillInfo, Settings s,
		int[] attributes, int[] skills, out int health, out int magicka, out int fatigue )
	{
		int icalcLevel = level - 1;
		bool isPC = formId == 7;
		// the player with iClassCharactergenClass as class skips the class terms
		bool useClass = !(isPC && s.CharGenClass == cls.FormId);

		for ( int attr = 0; attr < 8; attr++ )
		{
			// quirk: an NPC's Personality is left as DATA has it
			if ( attr == NpcStats.Personality && !isPC ) continue;
			float fvalue = female ? race.Female[attr] : race.Male[attr];
			if ( useClass )
			{
				if ( attr == cls.Primary ) fvalue += s.ClassPrimaryBonus;
				else if ( attr == cls.Secondary ) fvalue += s.ClassSecondaryBonus;
				for ( int skill = 0; skill < 21; skill++ )
				{
					if ( (skillInfo[skill]?.Attribute ?? -1) != attr ) continue;
					int eskill = skill + SkillStart;
					int igov = -1;
					for ( int k = 0; k < 7; k++ )
					{
						int major = cls.MajorSkills[k];
						if ( major == eskill && (skillInfo[major - SkillStart]?.Attribute ?? -1) == attr ) igov = 1;
					}
					double dLevel = igov == 1 ? icalcLevel : icalcLevel * 0.20000000298023224;
					fvalue = (float)(fvalue + dLevel);
				}
			}
			if ( fvalue > 100.0f ) fvalue = 100.0f;
			attributes[attr] = (byte)FastFloatToInt( fvalue );
		}

		float fLevel = icalcLevel;
		for ( int skill = 0; skill < 21; skill++ )
		{
			int eskill = skill + SkillStart;
			int igov = -1;
			if ( useClass )
				for ( int k = 0; k < 7; k++ )
					if ( cls.MajorSkills[k] == eskill ) igov = 1;
			float fvalue = igov == 1 ? fLevel + 25.0f : (float)(fLevel * 0.10000000149011612 + 5.0);
			if ( useClass && skillInfo[skill] is { } info && cls.Specialization == info.Specialization )
				fvalue = (fvalue + 5.0f) + fLevel * 0.5f;
			for ( int k = 0; k < 7; k++ )
				if ( race.SkillBonuses[k].Skill == eskill )
					fvalue += race.SkillBonuses[k].Bonus;
			if ( fvalue > 100.0f ) fvalue = 100.0f;
			skills[skill] = (byte)FastFloatToInt( fvalue );
		}

		bool endClass = cls.Primary == NpcStats.Endurance || cls.Secondary == NpcStats.Endurance;
		int str = attributes[NpcStats.Strength], end = attributes[NpcStats.Endurance];
		health = isPC
			? (int)(end * s.PcBaseHealthMult) // GamePlayFormulas::CalcPCBaseHealth
			: CalcNPCBaseHealth( str, end, icalcLevel, endClass, cls.Specialization, s );
		// GamePlayFormulas::CalculateMagicka( Intelligence, false ), 1.2: (int)(int × mult + (double)int)
		int intel = attributes[NpcStats.Intelligence];
		magicka = (int)(intel * (double)s.NpcBaseMagickaMult + intel);
		// Calc_ActorBaseFatigue: Strength + Willpower + Agility + Endurance (InitValues passes them in another order; a sum)
		fatigue = str + attributes[NpcStats.Willpower] + attributes[NpcStats.Agility] + end;
	}

	/// <summary>GamePlayFormulas::CalcNPCBaseHealth with CalcLowLevelNPCHealthMult.</summary>
	static int CalcNPCBaseHealth( int str, int end, int calcLevel, bool endClass, int spec, Settings s )
	{
		int ihealth = (int)((str + end) * s.NpcAttributeHealthMult);
		int levelMult = s.NpcBasePerLevelHealthMult;
		if ( endClass ) levelMult++;
		if ( spec == SpecCombat ) levelMult++;
		else if ( spec == SpecMagic ) levelMult--;
		ihealth += levelMult * calcLevel;
		float mult = 1.0f;
		if ( calcLevel < s.LowLevelNpcMaxLevel )
		{
			float max = s.LowLevelNpcMaxLevel;
			float ratio = calcLevel / max;
			float prod = ratio * (1.0f - s.LowLevelNpcBaseHealthMult);
			mult = s.LowLevelNpcBaseHealthMult + prod;
		}
		return (int)(ihealth * mult);
	}

	static IEnumerable<PluginRecord> Records( PluginFile plugin, uint type )
	{
		if ( plugin.FindTopGroup( type ) is not { } group ) yield break;
		foreach ( var entry in plugin.Children( group ) )
			if ( !entry.IsGroup && !entry.Record.IsDeleted )
				yield return plugin.ReadRecord( entry.Offset );
	}

	static Dictionary<uint, RaceStats> ReadRaces( PluginFile plugin )
	{
		var result = new Dictionary<uint, RaceStats>();
		foreach ( var record in Records( plugin, RACE ) )
		{
			var male = new byte[8];
			var female = new byte[8];
			var bonuses = new (int, int)[7];
			for ( int i = 0; i < 7; i++ ) bonuses[i] = (-1, 0);
			foreach ( var sub in record.Subrecords )
			{
				var d = sub.Span;
				if ( sub.Type == ATTR && d.Length >= 16 )
				{
					d[..8].CopyTo( male );
					d[8..16].CopyTo( female );
				}
				else if ( sub.Type == DATA )
				{
					// SKILL_BONUS[7]: skill (signed char actor value, -1 unused), bonus (signed char)
					for ( int i = 0; i < 7 && i * 2 + 1 < d.Length; i++ )
						bonuses[i] = ((sbyte)d[i * 2], (sbyte)d[i * 2 + 1]);
				}
			}
			result[record.FormId] = new RaceStats( male, female, bonuses );
		}
		return result;
	}

	static Dictionary<uint, ClassStats> ReadClasses( PluginFile plugin )
	{
		var result = new Dictionary<uint, ClassStats>();
		foreach ( var record in Records( plugin, CLAS ) )
		{
			if ( record.Find( DATA ) is not { } data ) continue;
			ReadOnlySpan<byte> d = Padded( data.Span, 0x34 );
			var majors = new int[7];
			for ( int i = 0; i < 7; i++ ) majors[i] = BinaryPrimitives.ReadInt32LittleEndian( d[(0x0C + i * 4)..] );
			result[record.FormId] = new ClassStats( record.FormId,
				BinaryPrimitives.ReadInt32LittleEndian( d ), BinaryPrimitives.ReadInt32LittleEndian( d[4..] ),
				BinaryPrimitives.ReadInt32LittleEndian( d[8..] ), majors,
				BinaryPrimitives.ReadUInt32LittleEndian( d[0x2C..] ), d[0x30], d[0x31] );
		}
		return result;
	}

	/// <summary>SKIL records by skill index: TESDataHandler keeps skill i at form ID 0x3D + i.</summary>
	static SkillStats?[] ReadSkills( PluginFile plugin )
	{
		var result = new SkillStats?[21];
		foreach ( var record in Records( plugin, SKIL ) )
		{
			uint index = record.FormId - 0x3D;
			if ( index >= 21 || record.Find( DATA ) is not { Data.Length: >= 12 } data ) continue;
			result[index] = new SkillStats( data.AsInt32( 4 ), data.AsInt32( 8 ) );
		}
		return result;
	}
}

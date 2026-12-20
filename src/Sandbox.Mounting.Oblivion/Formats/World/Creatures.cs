using System;
using System.Collections.Generic;
using System.Linq;
using Oblivion.Formats.Plugin;

namespace Oblivion.Formats.World;

/// <summary>
/// A CREA record as the game assembles it (TESObjectREFR::ReplaceModel, ModelLoader): MODL is the skeleton under Meshes\,
/// NIFZ the body part files relative to the skeleton's folder, KFFZ extra animations under the folder's SpecialAnims\,
/// BNAM the base scale.
/// </summary>
/// <param name="Combat">DATA's combat skill, which stands in for a creature's combat skills (Athletics among them).</param>
/// <param name="Speed">DATA's Speed attribute.</param>
/// <param name="Aggression">AIDT's aggression and confidence (0..100).</param>
/// <param name="Level">ACBS's level as the record holds it: the level, or with <paramref name="PcLevelOffset"/> the offset
/// from the player's (see <see cref="LevelAt"/> for the level the game plays at).</param>
/// <param name="CalcMinLevel">ACBS's calc min and max: the bounds on a player-levelled creature's level (0: none).</param>
/// <param name="Strength">DATA's Strength and Luck attributes.</param>
public sealed record CreatureRecord( uint FormId, string EditorId, string Name, string Skeleton, string[] Parts, string[] SpecialAnimations, float BaseScale,
	int Combat = 50, int Health = 0, int AttackDamage = 0, int Speed = 50, int Aggression = 0, int Confidence = 50,
	int Energy = 50, uint[] Packages = null,
	int Type = 0, int Stealth = 5, int Personality = 50, int Reach = 32, int Level = 1, bool PcLevelOffset = false,
	(uint Faction, int Rank)[] Factions = null, CreatureSound[] Sounds = null, uint SoundCreature = 0, bool OwnSounds = true,
	int CalcMinLevel = 0, int CalcMaxLevel = 0, int Strength = 50, int Luck = 50 )
{
	/// <summary>Creature type 5: a giant, whose reach doubles (fCombatGiantCreatureReachMult).</summary>
	public const int Giant = 5;

	/// <summary>
	/// TESActorBaseData::GetLevel: the record's level, or for a creature levelled with the player its offset plus the
	/// player's level, raised to calc min or lowered to calc max where they're set, else at least 1 (16-bit, as the game's).
	/// </summary>
	public int LevelAt( int playerLevel = 1 )
	{
		if ( !PcLevelOffset ) return Level;
		short level = (short)(Level + playerLevel);
		if ( CalcMinLevel > 0 && level < CalcMinLevel ) level = (short)CalcMinLevel;
		else if ( CalcMaxLevel > 0 && level > CalcMaxLevel ) level = (short)CalcMaxLevel;
		else if ( level < 1 ) level = 1;
		return level;
	}

	/// <summary>TESCreature::GetAttackDamage: DATA's attack damage, or for a creature levelled with the player damage +
	/// fCreatureCalcDamage × its level (at least 1), kept as a whole 16-bit number.</summary>
	public float BaseDamage( int playerLevel = 1, float calcDamage = 1 ) =>
		PcLevelOffset ? (ushort)(calcDamage * Math.Max( LevelAt( playerLevel ), 1 ) + AttackDamage) : AttackDamage;

	/// <summary>The skeleton's folder (archive path, lower case, ending in a backslash).</summary>
	public string Folder => Skeleton[..(Skeleton.LastIndexOf( '\\' ) + 1)];
}

public static class Creatures
{
	static readonly uint CREA = FourCC.Of( "CREA" ), MODL = FourCC.Of( "MODL" ), NIFZ = FourCC.Of( "NIFZ" ), KFFZ = FourCC.Of( "KFFZ" ),
		BNAM = FourCC.Of( "BNAM" ), FULL = FourCC.Of( "FULL" ),
		DATA = FourCC.Of( "DATA" ), AIDT = FourCC.Of( "AIDT" ), PKID = FourCC.Of( "PKID" ), RNAM = FourCC.Of( "RNAM" ),
		ACBS = FourCC.Of( "ACBS" ), SNAM = FourCC.Of( "SNAM" ), CSCR = FourCC.Of( "CSCR" ), FACT = FourCC.Of( "FACT" ), XNAM = FourCC.Of( "XNAM" );

	/// <summary>Each faction's reactions to others (FACT's XNAM: faction, modifier), by form ID.</summary>
	public static Dictionary<uint, Dictionary<uint, int>> ReadFactionReactions( PluginFile plugin )
	{
		var result = new Dictionary<uint, Dictionary<uint, int>>();
		if ( plugin.FindTopGroup( FACT ) is not { } group ) return result;
		foreach ( var entry in plugin.Children( group ) )
		{
			if ( entry.IsGroup || entry.Record.IsDeleted ) continue;
			var record = plugin.ReadRecord( entry.Offset );
			var reactions = new Dictionary<uint, int>();
			foreach ( var sub in record.Subrecords )
				if ( sub.Type == XNAM && sub.Data.Length >= 8 )
					reactions[BitConverter.ToUInt32( sub.Data.Span )] = BitConverter.ToInt32( sub.Data.Span[4..] );
			result[record.FormId] = reactions;
		}
		return result;
	}

	public static Dictionary<uint, CreatureRecord> Read( PluginFile plugin )
	{
		var result = new Dictionary<uint, CreatureRecord>();
		if ( plugin.FindTopGroup( CREA ) is not { } group )
			return result;
		foreach ( var entry in plugin.Children( group ) )
		{
			if ( entry.IsGroup || entry.Record.IsDeleted )
				continue;
			var record = plugin.ReadRecord( entry.Offset );
			var model = record.Find( MODL )?.AsString();
			if ( string.IsNullOrWhiteSpace( model ) )
				continue;
			var skeleton = ("meshes\\" + model.Replace( '/', '\\' ).TrimStart( '\\' )).ToLowerInvariant();
			var folder = skeleton[..(skeleton.LastIndexOf( '\\' ) + 1)];
			var parts = List( record.Find( NIFZ ) ).Select( p => folder + p ).ToArray();
			var special = List( record.Find( KFFZ ) ).Select( p => folder + "specialanims\\" + p ).ToArray();
			var scale = record.Find( BNAM ) is { Data.Length: >= 4 } b ? b.AsSingle() : 1f;
			// DATA: type, combat, magic, stealth, soul, unused, health (u16), unused (u16), attack damage (u16), then the eight
			// attributes (strength, intelligence, willpower, agility, speed, endurance, personality, luck); AIDT: aggression, confidence, …
			var data = record.Find( DATA ) is { Data.Length: >= 20 } d ? d.Span.ToArray() : null;
			var ai = record.Find( AIDT ) is { Data.Length: >= 2 } a ? a.Span.ToArray() : null;
			var acbs = record.Find( ACBS ) is { Data.Length: >= 12 } c ? c.Span.ToArray() : null;
			var sounds = Sounds.ReadCreatureSounds( record );
			result[record.FormId] = new CreatureRecord( record.FormId, record.EditorId, record.Find( FULL )?.AsString(), skeleton, parts, special, scale <= 0 ? 1 : scale,
				data?[1] ?? 50, data is null ? 0 : BitConverter.ToUInt16( data, 6 ), data is null ? 0 : BitConverter.ToUInt16( data, 10 ), data?[16] ?? 50,
				ai?[0] ?? 0, ai?[1] ?? 50, ai is { Length: >= 3 } ? ai[2] : 50,
				record.Subrecords.Where( s => s.Type == PKID && s.Data.Length >= 4 ).Select( s => BitConverter.ToUInt32( s.Data.Span ) ).ToArray(),
				data?[0] ?? 0, data?[3] ?? 5, data?[18] ?? 50,
				record.Find( RNAM ) is { Data.Length: >= 1 } reach ? reach.Data.Span[0] : 32, // TESCreature's default reach is 32
				// ACBS: flags (0x80 levels with the player), base spell points, fatigue, barter gold, level (or offset), calc min, max
				acbs is null ? 1 : BitConverter.ToInt16( acbs, 10 ), acbs is not null && (BitConverter.ToUInt32( acbs, 0 ) & 0x80) != 0,
				// SNAM: faction, rank (signed byte), unused
				record.Subrecords.Where( s => s.Type == SNAM && s.Data.Length >= 5 )
					.Select( s => (BitConverter.ToUInt32( s.Data.Span ), (int)(sbyte)s.Data.Span[4]) ).ToArray(),
				// sounds: its own (CSDT/CSDI/CSDC), or another creature's (CSCR) when it has none (TESCreature::PickCreatureSound
				// follows the sound creature until one has its own; the flag 0x100 marks a creature with its own)
				sounds,
				record.Find( CSCR ) is { Data.Length: >= 4 } cscr ? BitConverter.ToUInt32( cscr.Data.Span ) : 0,
				sounds.Length > 0 || record.Find( CSCR ) is null,
				acbs is { Length: >= 16 } ? BitConverter.ToUInt16( acbs, 12 ) : 0, acbs is { Length: >= 16 } ? BitConverter.ToUInt16( acbs, 14 ) : 0,
				data?[12] ?? 50, data?[19] ?? 50 );
		}
		return result;
	}

	/// <summary>A zero-separated name list subrecord, as lower-case archive-style paths.</summary>
	internal static IEnumerable<string> List( Subrecord? sub )
	{
		if ( sub is not { } s ) yield break;
		foreach ( var name in System.Text.Encoding.Latin1.GetString( s.Span ).Split( '\0', StringSplitOptions.RemoveEmptyEntries ) )
			if ( !string.IsNullOrWhiteSpace( name ) )
				yield return name.Trim().Replace( '/', '\\' ).ToLowerInvariant();
	}
}

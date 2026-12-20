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
public sealed record CreatureRecord( uint FormId, string EditorId, string Name, string Skeleton, string[] Parts, string[] SpecialAnimations, float BaseScale,
	int Combat = 50, int Health = 0, int AttackDamage = 0, int Speed = 50, int Aggression = 0, int Confidence = 50,
	int Energy = 50, uint[] Packages = null,
	int Type = 0, int Stealth = 5, int Personality = 50, int Reach = 32, int Level = 1, bool PcLevelOffset = false,
	(uint Faction, int Rank)[] Factions = null, CreatureSound[] Sounds = null, uint SoundCreature = 0, bool OwnSounds = true )
{
	/// <summary>Creature type 5: a giant, whose reach doubles (fCombatGiantCreatureReachMult).</summary>
	public const int Giant = 5;

	/// <summary>DATA's attack damage, or for a creature levelled with the player damage + fCreatureCalcDamage × level
	/// (TESCreature's calculated damage), at the player's level when it offsets from it.</summary>
	public float BaseDamage( int playerLevel = 1, float calcDamage = 1 ) =>
		PcLevelOffset ? AttackDamage + calcDamage * Math.Max( playerLevel + Level, 1 ) : AttackDamage;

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
			result[record.FormId] = new CreatureRecord( record.FormId, record.EditorId, record.Find( FULL )?.AsString(), skeleton, parts, special, scale <= 0 ? 1 : scale,
				data?[1] ?? 50, data is null ? 0 : BitConverter.ToUInt16( data, 6 ), data is null ? 0 : BitConverter.ToUInt16( data, 10 ), data?[16] ?? 50,
				ai?[0] ?? 0, ai?[1] ?? 50, ai is { Length: >= 3 } ? ai[2] : 50,
				record.Subrecords.Where( s => s.Type == PKID && s.Data.Length >= 4 ).Select( s => BitConverter.ToUInt32( s.Data.Span ) ).ToArray(),
				data?[0] ?? 0, data?[3] ?? 5, data?[18] ?? 50,
				record.Find( RNAM ) is { Data.Length: >= 1 } reach ? reach.Data.Span[0] : 32, // TESCreature's default reach is 32
				// ACBS: flags (0x80 levels with the player), base spell points, fatigue, barter gold, level (or offset)
				acbs is null ? 1 : BitConverter.ToInt16( acbs, 10 ), acbs is not null && (BitConverter.ToUInt32( acbs, 0 ) & 0x80) != 0,
				// SNAM: faction, rank (signed byte), unused
				record.Subrecords.Where( s => s.Type == SNAM && s.Data.Length >= 5 )
					.Select( s => (BitConverter.ToUInt32( s.Data.Span ), (int)(sbyte)s.Data.Span[4]) ).ToArray(),
				// sounds: its own (CSDT/CSDI/CSDC), or another creature's (CSCR) when it has none (TESCreature::PickCreatureSound
				// follows the sound creature until one has its own; the flag 0x100 marks a creature with its own)
				Sounds.ReadCreatureSounds( record ),
				record.Find( CSCR ) is { Data.Length: >= 4 } cscr ? BitConverter.ToUInt32( cscr.Data.Span ) : 0,
				Sounds.ReadCreatureSounds( record ).Length > 0 || record.Find( CSCR ) is null );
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

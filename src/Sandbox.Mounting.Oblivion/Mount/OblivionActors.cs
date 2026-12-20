using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Oblivion.Formats.World;

namespace Sandbox.Mounting.Oblivion;

/// <summary>
/// What a spawned creature's brain needs from the game data, looked up by form ID from the tag its prefab carries
/// (<c>oblivion_crea_XXXXXXXX</c>, or <c>oblivion_lvlc_XXXXXXXX</c> for a leveled list it picks a creature from).
/// Filled when the mount registers its models.
/// </summary>
static class OblivionActors
{
	public static readonly ConcurrentDictionary<uint, CreatureRecord> Creatures = new();
	public static readonly ConcurrentDictionary<uint, PackageRecord> Packages = new();
	public static readonly ConcurrentDictionary<uint, LeveledCreature> Leveled = new();
	/// <summary>The animated model of each creature, to swap in a leveled list's pick.</summary>
	public static readonly ConcurrentDictionary<uint, ActorModelLoader> AnimatedModels = new();
	public static IReadOnlyDictionary<string, float> Settings = new Dictionary<string, float>();
	/// <summary>Each faction's reactions to others, by form ID.</summary>
	public static IReadOnlyDictionary<uint, Dictionary<uint, int>> FactionReactions = new Dictionary<uint, Dictionary<uint, int>>();
	public static ActorMovement Movement = new( null );
	/// <summary>The sound records (SOUN), by form ID and by editor ID (animation "Sound:" keys name them).</summary>
	public static IReadOnlyDictionary<uint, SoundRecord> Sounds = new Dictionary<uint, SoundRecord>();
	public static IReadOnlyDictionary<string, SoundRecord> SoundsByEditorId = new Dictionary<string, SoundRecord>();

	public const string CreatureTagPrefix = "oblivion_crea_";
	public const string LeveledTagPrefix = "oblivion_lvlc_";

	public static string CreatureTag( uint formId ) => CreatureTagPrefix + formId.ToString( "x8" );
	public const string NpcTagPrefix = "oblivion_npc_";
	public static string NpcTag( uint formId ) => NpcTagPrefix + formId.ToString( "x8" );
	/// <summary>Characters' actor values for the AI (NPC_ records, auto-calculated ones computed), by form ID.</summary>
	public static readonly ConcurrentDictionary<uint, ActorStats> Characters = new();
	/// <summary>Characters' default outfits (Equipment.Outfit of their inventory, leveled lists resolved), by form ID.</summary>
	public static readonly ConcurrentDictionary<uint, (List<uint> Worn, WeaponRecord Weapon)> Outfits = new();
	public static ItemData Items = new();
	public static string LeveledTag( uint formId ) => LeveledTagPrefix + formId.ToString( "x8" );

	/// <summary>
	/// Forgets everything from the last mount (a remount registers it all again): the records, the settings and the
	/// caches built from them elsewhere (baked animations, sounds, sequences).
	/// </summary>
	public static void Reset()
	{
		Creatures.Clear();
		Packages.Clear();
		Leveled.Clear();
		AnimatedModels.Clear();
		Characters.Clear();
		Outfits.Clear();
		Settings = new Dictionary<string, float>();
		FactionReactions = new Dictionary<uint, Dictionary<uint, int>>();
		Movement = new( null );
		Sounds = new Dictionary<uint, SoundRecord>();
		SoundsByEditorId = new Dictionary<string, SoundRecord>();
		Items = new();
		ActorModels.Reset();
		ActorLocomotion.Reset();
		OblivionSounds.Reset();
		NpcModelLoader.Reset();
	}

	public static float Setting( string name, float fallback ) => Settings.TryGetValue( name, out var v ) ? v : fallback;

	/// <summary>The creature a leveled list gives, following nested lists (each entry equally likely here: the game also
	/// weighs entries by level, which a menu spawn has none of).</summary>
	public static CreatureRecord Pick( uint formId, Random random, int depth = 0 )
	{
		if ( Creatures.TryGetValue( formId, out var creature ) ) return creature;
		if ( depth > 8 || !Leveled.TryGetValue( formId, out var list ) || list.Entries.Length == 0 ) return null;
		return Pick( list.Entries[random.Next( list.Entries.Length )], random, depth + 1 );
	}

	/// <summary>Seconds a wandering actor waits at a point (AiFormulas::ComputeTimeTillNextWander), at full fatigue.</summary>
	public static float TimeTillNextWander( int energy, float fatiguePercent = 1 )
	{
		float level = energy * Setting( "fAIEngergyLevelMult", 1 ) + Setting( "fAIEnergyLevelBase", 0 );
		level *= Setting( "fFatigueBase", 1.25f ) - (1 - fatiguePercent) * Setting( "fFatigueMult", 0.5f );
		return Math.Max( (Setting( "fAIMaxWanderTime", 100 ) - level) * 0.5f, 0 );
	}
}

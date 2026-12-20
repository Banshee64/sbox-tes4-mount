namespace Oblivion.Formats.World;

/// <summary>
/// What the AI needs to know of an actor, whether creature or character: the game's actor values as GetActorValue gives
/// them for each. A creature's combat skill stands for its combat skills (athletics, blade, hand to hand…) and its
/// stealth skill for its stealth ones (sneak…), as TESCreature answers them; a character has its own skills.
/// </summary>
public sealed record ActorStats( uint FormId, string EditorId, string Name, bool IsCreature, int CreatureType, int Level,
	int Health, int Strength, int Speed, int Personality, int Luck, int Athletics, int HandToHand, int Sneak,
	int Aggression, int Confidence, int Energy, (uint Faction, int Rank)[] Factions, uint[] Packages,
	CreatureRecord Creature = null, NpcStats Npc = null )
{
	/// <summary>A creature's, at its level for this player level (TESActorBaseData::GetLevel).</summary>
	public static ActorStats From( CreatureRecord c, int playerLevel = 1 ) => c is null ? null : new ActorStats( c.FormId, c.EditorId, c.Name, true, c.Type,
		c.LevelAt( playerLevel ), c.Health, c.Strength, c.Speed, c.Personality, c.Luck, c.Combat, c.Combat, c.Stealth,
		c.Aggression, c.Confidence, c.Energy, c.Factions ?? [], c.Packages ?? [], c );

	public static ActorStats From( NpcStats n ) => n is null ? null : new ActorStats( n.FormId, n.EditorId, n.Name, false, 0, n.Level,
		n.Health, n.Attributes[0], n.Attributes[4], n.Attributes[6], n.Attributes[7],
		n.Skills[NpcStats.Athletics], n.Skills[NpcStats.HandToHand], n.Skills[NpcStats.Sneak],
		n.Aggression, n.Confidence, n.Energy, n.Factions ?? [], n.Packages ?? [], null, n );
}

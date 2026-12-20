namespace Oblivion.Formats.World;

/// <summary>
/// What the AI needs to know of an actor, whether creature or character: the game's actor values as GetActorValue gives
/// them for each. A creature's combat skill stands for its combat skills (athletics, blade, hand to hand…) and its
/// stealth skill for its stealth ones (sneak…), as TESCreature answers them; a character has its own skills.
/// </summary>
public sealed record ActorStats( uint FormId, string EditorId, string Name, bool IsCreature, int CreatureType, int Level,
	int Health, int Strength, int Speed, int Personality, int Luck, int Athletics, int HandToHand, int Sneak,
	int Aggression, int Confidence, int Energy, (uint Faction, int Rank)[] Factions, uint[] Packages,
	CreatureRecord Creature = null )
{
	public static ActorStats From( CreatureRecord c ) => c is null ? null : new ActorStats( c.FormId, c.EditorId, c.Name, true, c.Type, c.Level,
		c.Health, 50, c.Speed, c.Personality, 50, c.Combat, c.Combat, c.Stealth,
		c.Aggression, c.Confidence, c.Energy, c.Factions ?? [], c.Packages ?? [], c );
}

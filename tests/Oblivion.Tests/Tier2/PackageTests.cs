using System.Linq;
using Oblivion.Formats.World;
using Oblivion.Tests.Support;
using Xunit;
using Xunit.Abstractions;

namespace Oblivion.Tests.Tier2;

public class PackageTests( ITestOutputHelper output )
{
	/// <summary>The test creatures' wander packages: 512 indoors, 1500 outdoors, picked by IsInInterior (function 300).</summary>
	[SkippableFact]
	public void CreaturesWanderByInteriorOrExterior()
	{
		OblivionData.Require();
		var packages = PackageRecord.Read( OblivionData.Master );
		var creatures = Creatures.Read( OblivionData.Master ).Values.ToDictionary( c => c.EditorId );
		foreach ( var id in new[] { "CreatureRat", "CreatureWolfTimber", "CreatureMudCrab", "CreatureZombie1" } )
		{
			var list = creatures[id].Packages.Select( f => packages[f] ).ToList();
			output.WriteLine( $"{id} (energy {creatures[id].Energy}): " + string.Join( "; ", list.Select( p => $"{p.EditorId} type {p.Type} loc {p.LocationType} r{p.Radius} flags {p.Flags:X} swim {p.AllowSwimming}" ) ) );
			Assert.Equal( 2, list.Count );
			Assert.All( list, p => Assert.Equal( PackageRecord.Wander, p.Type ) );
			Assert.All( list, p => Assert.Equal( PackageRecord.LocationEditor, p.LocationType ) );
			float? Inside( Condition c ) => c.Function == Condition.IsInInterior ? 1 : null;
			float? Outside( Condition c ) => c.Function == Condition.IsInInterior ? 0 : null;
			Assert.Equal( 512, list.First( p => p.ConditionsHold( Inside ) ).Radius );
			Assert.Equal( 1500, list.First( p => p.ConditionsHold( Outside ) ).Radius );
		}
		var zombies = LeveledCreature.Read( OblivionData.Master ).Values.First( l => l.EditorId == "LL0ZombieVariant" );
		var byForm = creatures.Values.ToDictionary( c => c.FormId );
		Assert.Equal( new[] { "CreatureZombie1", "CreatureZombie2", "CreatureZombie3", "CreatureZombie4" },
			zombies.Entries.Select( f => byForm[f].EditorId ).OrderBy( n => n ) );
	}
}

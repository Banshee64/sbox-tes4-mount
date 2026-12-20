using System.Linq;
using Oblivion.Formats.Nif;
using Oblivion.Formats.World;
using Oblivion.Tests.Support;
using Xunit;
using Xunit.Abstractions;

namespace Oblivion.Tests.Tier2;

public class ActorCollisionTests( ITestOutputHelper output )
{
	/// <summary>The game's controller shapes: characters' default capsule; the test creatures' from their skeleton's BSBound.</summary>
	[SkippableFact]
	public void CreatureShapesFromTheirSkeletonBounds()
	{
		OblivionData.Require();
		var npc = ActorCollision.Build( null, 1, 0, defaultShape: true );
		Assert.False( npc.Quadruped );
		Assert.Equal( 20.25f, npc.Radius, 0.01f );
		Assert.Equal( 128f, npc.Height, 0.01f );

		var all = Creatures.Read( OblivionData.Master ).Values.ToDictionary( c => c.EditorId );
		foreach ( var id in new[] { "CreatureRat", "CreatureWolfTimber", "CreatureMudCrab", "CreatureZombie1" } )
		{
			var c = all[id];
			var skeleton = NifFile.Read( OblivionData.Archives.Read( c.Skeleton ) );
			var bound = skeleton.Blocks.OfType<NifExtraData>().FirstOrDefault( b => b.Type == "BSBound" );
			Assert.NotNull( bound );
			var shape = ActorCollision.Build( (bound.Center, bound.Extents), c.BaseScale, 0, false );
			output.WriteLine( $"{id} (scale {c.BaseScale}): BSBound centre {bound.Center} extents {bound.Extents} -> {(shape.Quadruped ? "quadruped" : "upright")}, radius {shape.Radius:0.0}, height {shape.Height:0.0}, " +
				string.Join( "; ", shape.Capsules.Select( k => $"{k.A}-{k.B} r{k.Radius:0.0}" ) ) );
			Assert.NotEmpty( shape.Capsules );
			Assert.All( shape.Capsules, k => Assert.True( k.Radius > 0 ) );
		}
	}
}

using System.Numerics;
using Oblivion.Formats.World;

namespace Oblivion.Tests.Tier1;

public class ReferenceOrientationTests
{
	static Vector3 Apply( float[] m, Vector3 v ) => new( m[0] * v.X + m[1] * v.Y + m[2] * v.Z, m[3] * v.X + m[4] * v.Y + m[5] * v.Z, m[6] * v.X + m[7] * v.Y + m[8] * v.Z );

	/// <summary>The game's Z angle is a heading: positive turns clockwise seen from above (east of north).</summary>
	[Fact]
	public void PositiveZAngleTurnsClockwise()
	{
		var north = Apply( PlacedReference.Orientation( new Vector3( 0, 0, MathF.PI / 2 ) ), Vector3.UnitY );
		Assert.Equal( 1, north.X, 4 );
		Assert.Equal( 0, north.Y, 4 );
	}

	/// <summary>Z applies first, then Y, then X (X·Y·Z for column vectors).</summary>
	[Fact]
	public void ZAppliesBeforeX()
	{
		var m = PlacedReference.Orientation( new Vector3( MathF.PI / 2, 0, MathF.PI / 2 ) );
		// +X → (Z by 90°) → −Y → (X by 90°, Gamebryo's sense) → −Z... check against applying the two in that order
		var z = PlacedReference.Orientation( new Vector3( 0, 0, MathF.PI / 2 ) );
		var x = PlacedReference.Orientation( new Vector3( MathF.PI / 2, 0, 0 ) );
		var expected = Apply( x, Apply( z, Vector3.UnitX ) );
		var actual = Apply( m, Vector3.UnitX );
		Assert.Equal( expected.X, actual.X, 4 );
		Assert.Equal( expected.Y, actual.Y, 4 );
		Assert.Equal( expected.Z, actual.Z, 4 );
	}
}

using System.Numerics;
using Oblivion.Formats.World;

namespace Oblivion.Tests.Tier1;

public class GameClockTests
{
	[Fact]
	public void AnHourPassesInTwoRealMinutesAtThirtyTimes()
	{
		var (hour, days) = GameClock.Advance( 12, 1, 120, 30 );
		Assert.Equal( 13f, hour, 4 );
		Assert.Equal( 1, days );
	}

	[Fact]
	public void PassingMidnightCountsADay()
	{
		// Calendar::Update: only past 24 does the day roll over
		var (hour, days) = GameClock.Advance( 23.5f, 1, 120, 30 );
		Assert.Equal( 0.5f, hour, 4 );
		Assert.Equal( 2, days );
		Assert.Equal( (24f, 1), GameClock.Advance( 24, 1, 0, 30 ) );
	}

	[Theory]
	[InlineData( 12f, "12:00" )]
	[InlineData( 6.5f, "06:30" )]
	[InlineData( 0f, "00:00" )]
	[InlineData( 23.999f, "00:00" )]
	public void HoursReadAsAClock( float hour, string text ) => Assert.Equal( text, GameClock.Format( hour ) );

	[Fact]
	public void RotationsTurnTheGamebryoWay()
	{
		// MakeZRotation(θ) applied to a column vector turns X towards −Y (clockwise seen from above)
		var v = SkyState.RotateZ( Vector3.UnitX, MathF.PI / 2 );
		Assert.True( Vector3.Distance( v, -Vector3.UnitY ) < 1e-5f, $"{v}" );
		// MakeXRotation(−90°) turns Y up to Z
		var up = SkyState.RotateX( Vector3.UnitY, -MathF.PI / 2 );
		Assert.True( Vector3.Distance( up, Vector3.UnitZ ) < 1e-5f, $"{up}" );
	}

	static readonly Climate TwoMoons = new( 1, "Test" ) { SunriseBegin = 36, SunriseEnd = 60, SunsetBegin = 96, SunsetEnd = 120, Moons = 0xC3 };

	[Fact]
	public void MoonsStartOverheadAndMoveAtTheirSpeed()
	{
		// After a load fPos = 90 + fSpeed × 60 × game hours since day 1 began
		Assert.Equal( 90f, MoonState.AngleAt( Moon.Masser, 0, 1 ), 3 );
		Assert.Equal( 180f, MoonState.AngleAt( Moon.Masser, 6, 1 ), 3 );   // 15° an hour
		Assert.Equal( 90f + 18 * 5, MoonState.AngleAt( Moon.Secunda, 5, 1 ), 3 ); // 18° an hour
		Assert.Equal( 90f, MoonState.AngleAt( Moon.Masser, 0, 2 ), 3 ); // a whole turn a day

		var masser = MoonState.At( Moon.Masser, TwoMoons, 0, 1, starsAlpha: 1 );
		Assert.Equal( 1f, masser.Alpha );
		Assert.Equal( 1f, masser.ShadowAlpha );
		// overhead, leaning fZOffset (35°) to the east, 512 out
		var expected = new Vector3( 512 * MathF.Sin( 35 * MathF.PI / 180 ), 0, 512 * MathF.Cos( 35 * MathF.PI / 180 ) );
		Assert.True( Vector3.Distance( masser.Center, expected ) < 0.01f, $"{masser.Center}" );
		Assert.Equal( 94f, masser.Right.Length(), 3 );
		Assert.True( Math.Abs( Vector3.Dot( masser.Right, masser.Center ) ) < 0.01f && Math.Abs( Vector3.Dot( masser.Up, masser.Center ) ) < 0.01f, "the quad faces the eye" );

		// Below the horizon: gone; fading in between fAngleFadeEnd and fAngleFadeStart (45°..55°)
		Assert.Equal( 0f, MoonState.At( Moon.Masser, TwoMoons, 12, 1, 0 ).Alpha );
		Assert.Equal( 1f, MoonState.At( Moon.Masser, TwoMoons, 22, 1, 1 ).Alpha, 3 ); // 90 + 330 = 420 → 60°: fully up
		var rising = MoonState.At( Moon.Masser, TwoMoons, 21 + 2f / 3, 1, 1 ); // 90 + 325 = 415 → 55°; 50° at 21:20
		Assert.InRange( rising.Angle, 54.9f, 55.1f );
		Assert.Equal( 1f, rising.Alpha, 3 );
		Assert.Equal( 0.5f, MoonState.At( Moon.Masser, TwoMoons, 21 + 1f / 3, 1, 1 ).Alpha, 3 );

		// The shadow never outshows the stars
		Assert.Equal( 0.25f, MoonState.At( Moon.Masser, TwoMoons, 0, 1, 0.25f ).ShadowAlpha );
	}

	[Fact]
	public void PhasesFollowTheDaysPassed()
	{
		// TNAM moons byte 0xC3: Masser and Secunda, 3 days a phase; GameDaysPassed mod 24 / 3, Full first
		Assert.Equal( MoonPhase.Full, MoonState.PhaseOn( TwoMoons, 1 ) );
		Assert.Equal( MoonPhase.ThreeQuartersWaning, MoonState.PhaseOn( TwoMoons, 3 ) );
		Assert.Equal( MoonPhase.New, MoonState.PhaseOn( TwoMoons, 12 ) );
		Assert.Equal( MoonPhase.Full, MoonState.PhaseOn( TwoMoons, 24 ) );
		Assert.Equal( "textures/sky/masser_three_wan.dds", MoonState.At( Moon.Masser, TwoMoons, 0, 3, 1 ).Texture );
		Assert.Null( MoonState.At( Moon.Secunda, TwoMoons, 0, 12, 1 ).Texture );
	}
}

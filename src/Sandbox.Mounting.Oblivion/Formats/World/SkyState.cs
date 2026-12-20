using System;
using System.Collections.Generic;

namespace Oblivion.Formats.World;

// s&box declares this in the global namespace, which would win over System.Numerics; pin it here.
using Vector3 = System.Numerics.Vector3;

/// <summary>
/// The sky at one game hour under one weather and climate, as Sky::UpdateColors, Sky::UpdateFog and Sun::Update work it
/// out, with Stars::Update and Moon::Update: the weather's colours blended between its four times of day, the fog
/// distances, where the sun is, how visible the stars are and where the moons are.
/// Colours are display values, 0-1, as the game uses them.
/// </summary>
public sealed class SkyState
{
	/// <summary>fDaytimeColorExtension: the colour transitions start this many hours before sunrise and end this many after sunset.</summary>
	public const float DaytimeColorExtension = 0.5f;
	/// <summary>fSunAlphaTransTime: the sun fades in over this many hours around sunrise begin, and out around sunset end.</summary>
	public const float SunAlphaTransTime = 2f;
	public const float SunXExtreme = -400f, SunYExtreme = 25f, SunZExtreme = -100f;
	/// <summary>fStarsRotateDays: the stars turn once in this many game days.</summary>
	public const float StarsRotateDays = 4f;

	public float Hour { get; private init; }
	public int DaysPassed { get; private init; }
	public Vector3[] Colors { get; private init; }
	public float FogNear { get; private init; }
	public float FogFar { get; private init; }

	/// <summary>Where the sun disc is drawn, relative to the camera (game axes: X east, Y north, Z up); null when it's down.</summary>
	public Vector3? SunDiscOffset { get; private init; }
	/// <summary>The direction the sunlight travels (unit length), as the game's directional light has it.</summary>
	public Vector3 SunlightDirection { get; private init; }
	/// <summary>The sun disc's and glare's alpha: the weather's sun glare by the fade around sunrise and sunset.</summary>
	public float SunAlpha { get; private init; }
	/// <summary>How visible the stars are, 0-1.</summary>
	public float StarsAlpha { get; private init; }
	/// <summary>The stars' turn about Z, radians, in Gamebryo's sense (<see cref="RotateZ"/>).</summary>
	public float StarsAngle { get; private init; }
	/// <summary>The climate's moons (Masser, then Secunda, as the game adds them).</summary>
	public IReadOnlyList<MoonState> Moons { get; private init; } = [];

	public Vector3 Color( WeatherColorType type ) => Colors[(int)type];

	/// <summary>How much of each time of day's colours the hour takes: sunrise, day, sunset, night.</summary>
	public static (float Sunrise, float Day, float Sunset, float Night) TimeWeights( Climate climate, float hour )
	{
		float begin = Math.Max( 0f, Climate.Hours( climate.SunriseBegin ) - DaytimeColorExtension );
		float sunriseEnd = Climate.Hours( climate.SunriseEnd );
		float sunsetBegin = Climate.Hours( climate.SunsetBegin );
		float end = Math.Min( 23.99f, Climate.Hours( climate.SunsetEnd ) + DaytimeColorExtension );

		if ( hour >= begin && hour <= sunriseEnd )
		{
			float half = (sunriseEnd - begin) / 2, middle = begin + half;
			if ( hour < middle ) { float w = 1 - (middle - hour) / half; return (w, 0, 0, 1 - w); }
			else { float w = 1 - (hour - middle) / half; return (w, 1 - w, 0, 0); }
		}
		if ( hour > sunriseEnd && hour < sunsetBegin )
			return (0, 1, 0, 0);
		if ( hour >= sunsetBegin && hour <= end )
		{
			float half = (end - sunsetBegin) / 2, middle = sunsetBegin + half;
			if ( hour < middle ) { float w = 1 - (middle - hour) / half; return (0, 1 - w, w, 0); }
			else { float w = 1 - (hour - middle) / half; return (0, 0, w, 1 - w); }
		}
		return (0, 0, 0, 1);
	}

	/// <param name="daysPassed">GameDaysPassed (1 on a new game), which turns the stars and moves and phases the moons.</param>
	public static SkyState At( Weather weather, Climate climate, float hour, int daysPassed = 1 )
	{
		var (sunrise, day, sunset, night) = TimeWeights( climate, hour );
		var colors = new Vector3[Weather.ColorTypes];
		for ( int t = 0; t < colors.Length; t++ )
		{
			var type = (WeatherColorType)t;
			colors[t] = Clamp( ToVector( weather.Color( type, WeatherTime.Sunrise ) ) * sunrise
				+ ToVector( weather.Color( type, WeatherTime.Day ) ) * day
				+ ToVector( weather.Color( type, WeatherTime.Sunset ) ) * sunset
				+ ToVector( weather.Color( type, WeatherTime.Night ) ) * night );
		}

		// Fog: night's distances by day's, by how far into the day the hour is
		float begin = Math.Max( 0f, Climate.Hours( climate.SunriseBegin ) - DaytimeColorExtension );
		float sunriseEnd = Climate.Hours( climate.SunriseEnd ), sunsetBegin = Climate.Hours( climate.SunsetBegin );
		float end = Math.Min( 23.99f, Climate.Hours( climate.SunsetEnd ) + DaytimeColorExtension );
		float dayBasis = hour >= begin && hour < sunriseEnd ? (hour - begin) / (sunriseEnd - begin)
			: hour >= sunriseEnd && hour <= sunsetBegin ? 1
			: hour > sunsetBegin && hour <= end ? (end - hour) / (end - sunsetBegin)
			: 0;

		// The sun (Sun::Update): it fades in over fSunAlphaTransTime around sunrise begin and out around sunset end, and
		// crosses the sky from east to west in between; through the night it swings back, below the horizon in effect
		// (its alpha is 0) but still steering the directional light, which then carries the weather's night Sunlight.
		float rise = Climate.Hours( climate.SunriseBegin ) - SunAlphaTransTime / 2;
		float riseEnd = Climate.Hours( climate.SunriseBegin ) + SunAlphaTransTime / 2;
		float setBegin = Climate.Hours( climate.SunsetEnd ) - SunAlphaTransTime / 2;
		float set = Climate.Hours( climate.SunsetEnd ) + SunAlphaTransTime / 2;
		float fade = !(rise <= hour) || !(set >= hour) ? 0
			: rise < hour && hour < riseEnd ? (hour - rise) / (riseEnd - rise)
			: setBegin < hour && hour < set ? 1 - (hour - setBegin) / (set - setBegin)
			: 1;
		float aim = 0;
		if ( rise < hour && hour < set )
			aim = (1 - (hour - rise) / (set - rise) * 2) * SunXExtreme;
		else if ( hour >= set )
			aim = ((hour - set) / (24 - (set - rise)) * 2 - 1) * SunXExtreme;
		else if ( hour <= rise )
			aim = ((hour + (24 - set)) / (24 - (set - rise)) * 2 - 1) * SunXExtreme;
		var disc = new Vector3( -aim, SunYExtreme, Math.Abs( SunXExtreme ) - Math.Abs( aim ) );
		var light = Vector3.Normalize( new Vector3( aim, SunYExtreme, SunZExtreme ) );
		// The disc's and glare's alpha: the weather's DATA sun glare (0-255) times the fade (GetWeatherData(WD_SUN_GLARE, fade, 0))
		float sunAlpha = weather.SunGlare / 255f * fade;

		// The stars (Stars::Update): out from sunrise colours begin to halfway through sunrise, back in from halfway
		// through sunset to sunset colours end
		float colorsBegin = Math.Max( 0f, Climate.Hours( climate.SunriseBegin ) - DaytimeColorExtension );
		float colorsEnd = Math.Min( 23.99f, Climate.Hours( climate.SunsetEnd ) + DaytimeColorExtension );
		float fadeIn = colorsEnd - (colorsEnd - sunsetBegin) * 0.5f;
		float fadeOut = sunriseEnd - (sunriseEnd - colorsBegin) * 0.5f;
		float stars = colorsBegin < hour && hour < fadeOut ? (fadeOut - hour) / (fadeOut - colorsBegin)
			: fadeOut <= hour && hour <= fadeIn ? 0
			: fadeIn < hour && hour < colorsEnd ? (hour - fadeIn) / (colorsEnd - fadeIn)
			: 1;
		// They turn about fStarsRotateXAxis/Y/Z (0, 0, 1) once every fStarsRotateDays (4) days
		float elapsed = daysPassed + hour / 24f;
		float starsAngle = (float)(elapsed % StarsRotateDays * Math.Tau / StarsRotateDays);

		var moons = new List<MoonState>();
		if ( (climate.Moons & 0x80) != 0 ) moons.Add( MoonState.At( Moon.Masser, climate, hour, daysPassed, stars ) );
		if ( (climate.Moons & 0x40) != 0 ) moons.Add( MoonState.At( Moon.Secunda, climate, hour, daysPassed, stars ) );

		return new SkyState
		{
			Hour = hour,
			DaysPassed = daysPassed,
			Colors = colors,
			FogNear = weather.FogNightNear * (1 - dayBasis) + weather.FogDayNear * dayBasis,
			FogFar = weather.FogNightFar * (1 - dayBasis) + weather.FogDayFar * dayBasis,
			SunDiscOffset = fade > 0 ? disc : null,
			SunlightDirection = light,
			SunAlpha = sunAlpha,
			StarsAlpha = stars,
			StarsAngle = starsAngle,
			Moons = moons,
		};
	}

	/// <summary>A rotation about Z as Gamebryo's NiMatrix3::MakeZRotation builds it (rows (c, s, 0), (−s, c, 0)), applied to a column vector.</summary>
	public static Vector3 RotateZ( Vector3 v, float angle )
	{
		float c = MathF.Cos( angle ), s = MathF.Sin( angle );
		return new Vector3( c * v.X + s * v.Y, -s * v.X + c * v.Y, v.Z );
	}

	/// <summary>A rotation about X as NiMatrix3::MakeXRotation builds it (rows (1, 0, 0), (0, c, s), (0, −s, c)).</summary>
	public static Vector3 RotateX( Vector3 v, float angle )
	{
		float c = MathF.Cos( angle ), s = MathF.Sin( angle );
		return new Vector3( v.X, c * v.Y + s * v.Z, -s * v.Y + c * v.Z );
	}

	static Vector3 ToVector( WeatherColor c ) => new( c.R / 255f, c.G / 255f, c.B / 255f );
	static Vector3 Clamp( Vector3 v ) => Vector3.Clamp( v, Vector3.Zero, Vector3.One );
}

/// <summary>
/// One of the moons' game settings (Sky.cpp: fMasserAngleFadeStart and the rest; the moon quad's half-size is iMasserSize /
/// iSecundaSize, 512 sky units out).
/// </summary>
public sealed record Moon( string Name, float AngleFadeStart, float AngleFadeEnd, float AngleShadowEarlyFade, float Speed, float ZOffset, int Size )
{
	public static readonly Moon Masser = new( "Masser", 55f, 45f, 0.5f, 0.25f, 35f, 94 );
	public static readonly Moon Secunda = new( "Secunda", 55f, 40f, 0.5f, 0.3f, 50f, 40 );
	public const float Distance = 512f;
}

/// <summary>Moon phases in the game's order (Moon::Phase).</summary>
public enum MoonPhase { Full, ThreeQuartersWaning, HalfWaning, OneQuarterWaning, New, OneQuarterWaxing, HalfWaxing, ThreeQuartersWaxing }

/// <summary>
/// A moon at one game time, as Moon::Update places it: its angle along its orbit, the quad it's drawn on, its alpha and its
/// shadow's (the dark disc that hides the stars behind the unlit part), and its phase's texture.
/// </summary>
public sealed class MoonState
{
	public Moon Moon { get; private init; }
	/// <summary>Degrees along the orbit: 0 and 180 at the horizon, 90 overhead (fPos).</summary>
	public float Angle { get; private init; }
	public Vector3 Center { get; private init; }
	/// <summary>The quad's half-extent vectors: towards its texture's right (u) and top (−v).</summary>
	public Vector3 Right { get; private init; }
	public Vector3 Up { get; private init; }
	public float Alpha { get; private init; }
	public float ShadowAlpha { get; private init; }
	public MoonPhase Phase { get; private init; }

	/// <summary>The phase's texture (textures/sky/&lt;moon&gt;_&lt;phase&gt;.dds), null at new moon, which has none.</summary>
	public string Texture => Phase switch
	{
		MoonPhase.Full => "full",
		MoonPhase.ThreeQuartersWaning => "three_wan",
		MoonPhase.HalfWaning => "half_wan",
		MoonPhase.OneQuarterWaning => "one_wan",
		MoonPhase.OneQuarterWaxing => "one_wax",
		MoonPhase.HalfWaxing => "half_wax",
		MoonPhase.ThreeQuartersWaxing => "three_wax",
		_ => null,
	} is { } name ? $"textures/sky/{Moon.Name.ToLowerInvariant()}_{name}.dds" : null;

	public const string ShadowTexture = "textures/sky/moonshadow.dds";

	/// <summary>
	/// Moon::UpdatePhase: GameDaysPassed mod (8 × the climate's phase length) / phase length, Full first; with no phase
	/// length the phase never changes from Full.
	/// </summary>
	public static MoonPhase PhaseOn( Climate climate, int daysPassed )
	{
		int length = climate.Moons & 0x3F;
		return length == 0 ? MoonPhase.Full : (MoonPhase)(Math.Max( daysPassed, 0 ) % (length * 8) / length);
	}

	/// <summary>
	/// Moon::Update's position: after a load the angle is 90° plus fSpeed × 60° for every game hour since day 1 began
	/// (fLastPosUpdate = −(GameDaysPassed − 1) × 24, fPos = 90), and it keeps moving at that rate.
	/// </summary>
	public static float AngleAt( Moon moon, float hour, int daysPassed )
	{
		double hours = (daysPassed - 1) * 24.0 + hour;
		double angle = (90 + moon.Speed * 60 * hours) % 360;
		return (float)(angle < 0 ? angle + 360 : angle);
	}

	public static MoonState At( Moon moon, Climate climate, float hour, int daysPassed, float starsAlpha )
	{
		float pos = AngleAt( moon, hour, daysPassed );

		// GetMoonVisibility and GetMoonShadowVisibility: up between the fade angles, faded linearly at either end
		float fall = 180 - moon.AngleFadeStart, fallEnd = 180 - moon.AngleFadeEnd;
		float alpha = pos > 180 ? 0
			: pos <= moon.AngleFadeStart && pos >= moon.AngleFadeEnd ? (pos - moon.AngleFadeEnd) / (moon.AngleFadeStart - moon.AngleFadeEnd)
			: pos >= fall && pos <= fallEnd ? (fallEnd - pos) / (fallEnd - fall)
			: pos > moon.AngleFadeStart && pos < fall ? 1 : 0;
		float rise = moon.AngleFadeEnd, riseStart = moon.AngleFadeEnd - moon.AngleShadowEarlyFade;
		float shadowFall = 180 - rise, shadowFallEnd = 180 - riseStart;
		float shadow = pos > 180 ? 0
			: pos <= rise && pos >= riseStart ? (pos - riseStart) / (rise - riseStart)
			: pos >= shadowFall && pos <= shadowFallEnd ? (shadowFallEnd - pos) / (shadowFallEnd - shadowFall)
			: pos > rise && pos < shadowFall ? 1 : 0;
		shadow = Math.Min( shadow, starsAlpha ); // the shadow never shows more than the stars it hides

		// The root turns by MakeXRotation(−fPos) × MakeZRotation(fZOffset); the quad sits 512 out along its Y, turned by
		// MakeXRotation(−90°) so its local X stays X and its local Y becomes Z
		const float rad = MathF.PI / 180;
		Vector3 Turn( Vector3 v ) => SkyState.RotateX( SkyState.RotateZ( v, moon.ZOffset * rad ), -pos * rad );
		return new MoonState
		{
			Moon = moon,
			Angle = pos,
			Center = Turn( new Vector3( 0, Moon.Distance, 0 ) ),
			Right = Turn( Vector3.UnitX ) * moon.Size,
			Up = Turn( Vector3.UnitZ ) * moon.Size,
			Alpha = alpha,
			ShadowAlpha = shadow,
			Phase = PhaseOn( climate, daysPassed ),
		};
	}
}

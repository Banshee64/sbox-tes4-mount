using System;

namespace Oblivion.Formats.World;

// s&box declares this in the global namespace, which would win over System.Numerics; pin it here.
using Vector3 = System.Numerics.Vector3;

/// <summary>
/// The sky at one game hour under one weather and climate, as Sky::UpdateColors, Sky::UpdateFog and Sun::Update work it
/// out: the weather's colours blended between its four times of day, the fog distances, and where the sun is.
/// Colours are display values, 0-1, as the game uses them.
/// </summary>
public sealed class SkyState
{
	/// <summary>fDaytimeColorExtension: the colour transitions start this many hours before sunrise and end this many after sunset.</summary>
	public const float DaytimeColorExtension = 0.5f;
	/// <summary>fSunAlphaTransTime: the sun fades in over this many hours around sunrise begin, and out around sunset end.</summary>
	public const float SunAlphaTransTime = 2f;
	public const float SunXExtreme = -400f, SunYExtreme = 25f, SunZExtreme = -100f;

	public float Hour { get; private init; }
	public Vector3[] Colors { get; private init; }
	public float FogNear { get; private init; }
	public float FogFar { get; private init; }

	/// <summary>Where the sun disc is drawn, relative to the camera (game axes: X east, Y north, Z up); null when it's down.</summary>
	public Vector3? SunDiscOffset { get; private init; }
	/// <summary>The direction the sunlight travels (unit length), as the game's directional light has it.</summary>
	public Vector3 SunlightDirection { get; private init; }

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

	public static SkyState At( Weather weather, Climate climate, float hour )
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

		// The sun crosses the sky between an hour before sunrise begins and an hour after sunset ends
		float rise = Climate.Hours( climate.SunriseBegin ) - SunAlphaTransTime / 2;
		float set = Climate.Hours( climate.SunsetEnd ) + SunAlphaTransTime / 2;
		Vector3? disc = null;
		var light = Vector3.Normalize( new Vector3( 0, SunYExtreme, SunZExtreme ) );
		if ( hour >= rise && hour <= set )
		{
			float t = (hour - rise) / (set - rise);
			float x = (1 - 2 * t) * SunXExtreme;
			disc = new Vector3( -x, SunYExtreme, -SunXExtreme - Math.Abs( x ) );
			light = Vector3.Normalize( new Vector3( x, SunYExtreme, SunZExtreme ) );
		}

		return new SkyState
		{
			Hour = hour,
			Colors = colors,
			FogNear = weather.FogNightNear * (1 - dayBasis) + weather.FogDayNear * dayBasis,
			FogFar = weather.FogNightFar * (1 - dayBasis) + weather.FogDayFar * dayBasis,
			SunDiscOffset = disc,
			SunlightDirection = light,
		};
	}

	static Vector3 ToVector( WeatherColor c ) => new( c.R / 255f, c.G / 255f, c.B / 255f );
	static Vector3 Clamp( Vector3 v ) => Vector3.Clamp( v, Vector3.Zero, Vector3.One );
}

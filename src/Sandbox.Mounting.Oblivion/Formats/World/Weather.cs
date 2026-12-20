using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using Oblivion.Formats.Plugin;

namespace Oblivion.Formats.World;

/// <summary>A colour as a WTHR record stores it: R, G, B bytes (and one unused).</summary>
public readonly record struct WeatherColor( byte R, byte G, byte B )
{
	public static WeatherColor From( ReadOnlySpan<byte> span ) => new( span[0], span[1], span[2] );
	public override string ToString() => $"{R},{G},{B}";
}

/// <summary>The weather colour types, in the order NAM0 stores them (TESWeather's colour enum).</summary>
public enum WeatherColorType
{
	SkyUpper, Fog, CloudsLower, Ambient, Sunlight, Sun, Stars, SkyLower, Horizon, CloudsUpper,
}

/// <summary>The times of day each weather colour is given for, in the order NAM0 stores them.</summary>
public enum WeatherTime { Sunrise, Day, Sunset, Night }

/// <summary>TESWeather's sound types (SNAM's second value).</summary>
public enum WeatherSoundType { Default, Precipitation, Wind, Thunder }

/// <summary>One SNAM of a weather: a sound and what it's for.</summary>
public readonly record struct WeatherSound( uint Sound, WeatherSoundType Type );

/// <summary>A WTHR record: a weather's colours by time of day, fog, cloud layers and HDR settings.</summary>
public sealed record Weather( uint FormId, string EditorId )
{
	public const int ColorTypes = 10, Times = 4;

	/// <summary>CNAM / DNAM: the lower and upper cloud layer textures, relative to <c>textures/</c> (TESWeather::Load puts
	/// CNAM in the lower layer and DNAM in the upper).</summary>
	public string CloudTextureLower { get; init; }
	public string CloudTextureUpper { get; init; }

	/// <summary>MODL: the precipitation model, if any.</summary>
	public string Model { get; init; }

	/// <summary>NAM0, [type × 4 + time].</summary>
	public WeatherColor[] Colors { get; init; } = new WeatherColor[ColorTypes * Times];

	/// <summary>FNAM: fog distances in game units.</summary>
	public float FogDayNear { get; init; }
	public float FogDayFar { get; init; }
	public float FogNightNear { get; init; }
	public float FogNightFar { get; init; }

	/// <summary>
	/// HNAM: eye adapt speed, blur radius, blur passes, emissive mult, target LUM, upper LUM clamp, bright scale,
	/// bright clamp, LUM ramp no tex, LUM ramp min, LUM ramp max, sunlight dimmer, grass dimmer, tree dimmer.
	/// </summary>
	public float[] Hdr { get; init; } = new float[14];

	/// <summary>DATA, byte by byte.</summary>
	public byte WindSpeed { get; init; }
	public byte CloudSpeedLower { get; init; }
	public byte CloudSpeedUpper { get; init; }
	public byte TransDelta { get; init; }
	public byte SunGlare { get; init; }
	public byte SunDamage { get; init; }
	/// <summary>DATA 6-9: where in the transition (÷255) rain fades in and out, and thunder fades in and out.</summary>
	public byte PrecipitationBegin { get; init; }
	public byte PrecipitationEnd { get; init; }
	public byte ThunderBegin { get; init; }
	public byte ThunderEnd { get; init; }
	/// <summary>DATA 10: thunder frequency (Sky::UpdateSound rolls Random() % (frequency × thunder sounds) == 0).</summary>
	public byte ThunderFrequency { get; init; }
	/// <summary>0x01 pleasant, 0x02 cloudy, 0x04 rainy, 0x08 snow.</summary>
	public byte Classification { get; init; }

	/// <summary>SNAM, in file order.</summary>
	public WeatherSound[] Sounds { get; init; } = [];

	public WeatherColor Color( WeatherColorType type, WeatherTime time ) => Colors[(int)type * Times + (int)time];

	public static string TexturePath( string texture ) =>
		string.IsNullOrEmpty( texture ) ? null : "textures/" + texture.Replace( '\\', '/' ).ToLowerInvariant();

	public static Weather Read( PluginRecord record )
	{
		var weather = new Weather( record.FormId, record.EditorId );
		var sounds = new List<WeatherSound>();
		foreach ( var sub in record.Subrecords )
		{
			var span = sub.Data.Span;
			if ( sub.Type == FourCC.CNAM ) weather = weather with { CloudTextureLower = sub.AsString() };
			else if ( sub.Type == FourCC.DNAM ) weather = weather with { CloudTextureUpper = sub.AsString() };
			else if ( sub.Type == FourCC.MODL ) weather = weather with { Model = sub.AsString() };
			else if ( sub.Type == FourCC.NAM0 && span.Length >= ColorTypes * Times * 4 )
			{
				var colors = new WeatherColor[ColorTypes * Times];
				for ( int i = 0; i < colors.Length; i++ )
					colors[i] = WeatherColor.From( span[(i * 4)..] );
				weather = weather with { Colors = colors };
			}
			else if ( sub.Type == FourCC.FNAM && span.Length >= 16 )
				weather = weather with { FogDayNear = F( span, 0 ), FogDayFar = F( span, 4 ), FogNightNear = F( span, 8 ), FogNightFar = F( span, 12 ) };
			else if ( sub.Type == FourCC.HNAM && span.Length >= 56 )
			{
				var hdr = new float[14];
				for ( int i = 0; i < hdr.Length; i++ )
					hdr[i] = F( span, i * 4 );
				weather = weather with { Hdr = hdr };
			}
			else if ( sub.Type == FourCC.DATA && span.Length >= 12 )
				weather = weather with
				{
					WindSpeed = span[0], CloudSpeedLower = span[1], CloudSpeedUpper = span[2], TransDelta = span[3],
					SunGlare = span[4], SunDamage = span[5], PrecipitationBegin = span[6], PrecipitationEnd = span[7],
					ThunderBegin = span[8], ThunderEnd = span[9], ThunderFrequency = span[10], Classification = span[11],
				};
			else if ( sub.Type == SNAM && span.Length >= 8 )
				sounds.Add( new WeatherSound( BinaryPrimitives.ReadUInt32LittleEndian( span ), (WeatherSoundType)BinaryPrimitives.ReadUInt32LittleEndian( span[4..] ) ) );
		}
		return weather with { Sounds = sounds.ToArray() };
	}

	static readonly uint SNAM = FourCC.Of( "SNAM" );

	static float F( ReadOnlySpan<byte> span, int offset ) => BinaryPrimitives.ReadSingleLittleEndian( span[offset..] );

	public static IReadOnlyDictionary<uint, Weather> ReadAll( PluginFile plugin )
	{
		var result = new Dictionary<uint, Weather>();
		if ( plugin.FindTopGroup( FourCC.WTHR ) is not { } top )
			return result;
		foreach ( var entry in plugin.Children( top ) )
		{
			if ( entry.IsGroup || entry.Record.Type != FourCC.WTHR )
				continue;
			var weather = Read( plugin.ReadRecord( entry.Offset ) );
			result[weather.FormId] = weather;
		}
		return result;
	}
}

/// <summary>A weather and its chance, as a climate or region lists them.</summary>
public readonly record struct WeatherChance( uint Weather, int Chance );

/// <summary>A CLMT record: which weathers a worldspace has, its sun and night sky, and when the sun rises and sets.</summary>
public sealed record Climate( uint FormId, string EditorId )
{
	public WeatherChance[] Weathers { get; init; } = [];
	public string SunTexture { get; init; }
	public string SunGlareTexture { get; init; }
	public string NightSkyModel { get; init; }

	/// <summary>TNAM, in units of 10 game minutes from midnight.</summary>
	public byte SunriseBegin { get; init; }
	public byte SunriseEnd { get; init; }
	public byte SunsetBegin { get; init; }
	public byte SunsetEnd { get; init; }
	public byte Volatility { get; init; }
	public byte Moons { get; init; }

	public static float Hours( byte units ) => units / 6f;

	public static Climate Read( PluginRecord record )
	{
		var climate = new Climate( record.FormId, record.EditorId );
		foreach ( var sub in record.Subrecords )
		{
			var span = sub.Data.Span;
			if ( sub.Type == FourCC.WLST )
			{
				var list = new WeatherChance[span.Length / 8];
				for ( int i = 0; i < list.Length; i++ )
					list[i] = new WeatherChance( BinaryPrimitives.ReadUInt32LittleEndian( span[(i * 8)..] ), BinaryPrimitives.ReadInt32LittleEndian( span[(i * 8 + 4)..] ) );
				climate = climate with { Weathers = list };
			}
			else if ( sub.Type == FourCC.FNAM ) climate = climate with { SunTexture = sub.AsString() };
			else if ( sub.Type == FourCC.GNAM ) climate = climate with { SunGlareTexture = sub.AsString() };
			else if ( sub.Type == FourCC.MODL ) climate = climate with { NightSkyModel = sub.AsString() };
			else if ( sub.Type == FourCC.TNAM && span.Length >= 6 )
				climate = climate with
				{
					SunriseBegin = span[0], SunriseEnd = span[1], SunsetBegin = span[2], SunsetEnd = span[3],
					Volatility = span[4], Moons = span[5],
				};
		}
		return climate;
	}

	public static IReadOnlyDictionary<uint, Climate> ReadAll( PluginFile plugin )
	{
		var result = new Dictionary<uint, Climate>();
		if ( plugin.FindTopGroup( FourCC.CLMT ) is not { } top )
			return result;
		foreach ( var entry in plugin.Children( top ) )
		{
			if ( entry.IsGroup || entry.Record.Type != FourCC.CLMT )
				continue;
			var climate = Read( plugin.ReadRecord( entry.Offset ) );
			result[climate.FormId] = climate;
		}
		return result;
	}
}

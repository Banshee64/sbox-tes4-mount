using Oblivion.Formats.World;
using Oblivion.Tests.Support;
using Xunit.Abstractions;

namespace Oblivion.Tests.Tier2;

[Trait( "Category", "Oblivion" )]
public class WeatherTests( ITestOutputHelper output )
{
	[SkippableFact]
	public void ClimatesNameWeathersThatExist()
	{
		OblivionData.Require();
		var weathers = Weather.ReadAll( OblivionData.Master );
		var climates = Climate.ReadAll( OblivionData.Master );
		output.WriteLine( $"{weathers.Count} weathers, {climates.Count} climates" );
		Assert.Equal( 37, weathers.Count );
		Assert.All( climates.Values, c => Assert.All( c.Weathers, w => Assert.True( weathers.ContainsKey( w.Weather ), $"{c.EditorId} names missing {w.Weather:X8}" ) ) );

		// DefaultClimate: always Clear; the sun rises 6:00-10:00 and sets 16:00-20:00
		var climate = climates[0x15F];
		Assert.Equal( "DefaultClimate", climate.EditorId );
		Assert.Equal( [new WeatherChance( 0x38EEE, 100 )], climate.Weathers );
		Assert.Equal( (6f, 10f, 16f, 20f), (Climate.Hours( climate.SunriseBegin ), Climate.Hours( climate.SunriseEnd ), Climate.Hours( climate.SunsetBegin ), Climate.Hours( climate.SunsetEnd )) );
		Assert.Equal( @"Sky\Sun.dds", climate.SunTexture );
	}

	[SkippableFact]
	public void ClearHasItsColoursFogAndClouds()
	{
		OblivionData.Require();
		var clear = Weather.ReadAll( OblivionData.Master )[0x38EEE];
		Assert.Equal( "Clear", clear.EditorId );
		Assert.Equal( @"Sky\CloudsClear02.dds", clear.CloudTextureLower );
		Assert.Equal( @"Sky\CloudsClear.dds", clear.CloudTextureUpper );
		Assert.Equal( new WeatherColor( 0x64, 0x8D, 0xBF ), clear.Color( WeatherColorType.SkyUpper, WeatherTime.Day ) );
		Assert.Equal( new WeatherColor( 0x64, 0x92, 0xBF ), clear.Color( WeatherColorType.Fog, WeatherTime.Day ) );
		Assert.Equal( (4096f, 170000f, 4096f, 130000f), (clear.FogDayNear, clear.FogDayFar, clear.FogNightNear, clear.FogNightFar) );
		Assert.Equal( (25, 42, 19, 1), (clear.WindSpeed, clear.CloudSpeedLower, clear.CloudSpeedUpper, clear.Classification) );
		Assert.Equal( 1.3f, clear.Hdr[11] ); // sunlight dimmer
		Assert.Equal( new WeatherColor( 94, 113, 151 ), clear.Color( WeatherColorType.Ambient, WeatherTime.Day ) );
		Assert.Equal( new WeatherColor( 255, 241, 223 ), clear.Color( WeatherColorType.Sunlight, WeatherTime.Day ) );
		Assert.Equal( new WeatherColor( 255, 183, 85 ), clear.Color( WeatherColorType.Sun, WeatherTime.Day ) );
		Assert.Equal( new WeatherColor( 152, 197, 241 ), clear.Color( WeatherColorType.SkyLower, WeatherTime.Day ) );
		Assert.Equal( new WeatherColor( 152, 189, 235 ), clear.Color( WeatherColorType.Horizon, WeatherTime.Day ) );
		foreach ( WeatherColorType type in Enum.GetValues<WeatherColorType>() )
			output.WriteLine( $"{type,-12} " + string.Join( "  ", Enum.GetValues<WeatherTime>().Select( t => $"{t}={clear.Color( type, t )}" ) ) );
	}
}

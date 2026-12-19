using Oblivion.Formats.World;
using Oblivion.Tests.Support;
using Xunit.Abstractions;

namespace Oblivion.Tests.Tier2;

[Trait( "Category", "Oblivion" )]
public class WaterTypeTests( ITestOutputHelper output )
{
	[SkippableFact]
	public void TamrielAndItsCellsUseWaterTypesThatExist()
	{
		OblivionData.Require();
		var types = WaterType.ReadAll( OblivionData.Master );
		var tamriel = OblivionData.Worlds.Single( w => w.FormId == WorldSpace.TamrielFormId );
		Assert.True( types.ContainsKey( tamriel.WaterFormId ), "Tamriel's water type is missing" );

		var own = OblivionData.Tamriel.Cells.Where( c => c.WaterTypeFormId != 0 ).ToList();
		output.WriteLine( $"{own.Count} Tamriel cells name their own water type" );
		Assert.All( own, c => Assert.True( types.ContainsKey( c.WaterTypeFormId ), $"cell {c.X},{c.Y} names missing water {c.WaterTypeFormId:X8}" ) );
		// DefaultWater, as WaterShaderData stores it: the values the water shader is fed
		var water = types[tamriel.WaterFormId];
		Assert.Equal( "DefaultWater", water.EditorId );
		Assert.Null( water.TexturePath );
		Assert.Equal( 100, water.Opacity );
		Assert.Equal( 0.15f, water.FresnelAmount );
		Assert.Equal( 0.9f, water.ReflectionAmount );
		Assert.Equal( 15f, water.SunPower );
		Assert.Equal( 0x1E1502u, water.ShallowColor );
		Assert.Equal( 0x352E20u, water.DeepColor );
		Assert.Equal( [0x18u, 0x84D0u, 0x84D1u], water.WeatherControl ); // day, night, underwater
		Assert.All( water.WeatherControl, id => Assert.True( types.ContainsKey( id ) ) );
	}

	/// <summary>DefaultWater's ripples, as the game's FFT ocean makes them: how far its normals tilt.</summary>
	[SkippableFact]
	public void DefaultWaterRipplesTilt()
	{
		OblivionData.Require();
		var types = WaterType.ReadAll( OblivionData.Master );
		var water = types[0x18];
		output.WriteLine( $"DefaultWater: wind {water.WindVelocity} at {water.WindDirection}°, amplitude {water.WaveAmplitude}, frequency {water.WaveFrequency}, scroll {water.ScrollSpeedX},{water.ScrollSpeedY}" );
		var waves = new WaterWaves( water );
		var rgba = new byte[WaterWaves.Size * WaterWaves.Size * 4];
		waves.Update( 10 );
		waves.Normals( rgba );
		var tilts = Enumerable.Range( 0, WaterWaves.Size * WaterWaves.Size ).Select( n => MathF.Acos( (rgba[n * 4 + 2] / 255f - 0.5f) * 2 ) * 180 / MathF.PI ).OrderBy( t => t ).ToArray();
		output.WriteLine( $"height range {waves.Heights.Min():0.####}..{waves.Heights.Max():0.####}; normal tilt median {tilts[tilts.Length / 2]:0.#}°, 90th {tilts[tilts.Length * 9 / 10]:0.#}°, max {tilts[^1]:0.#}°" );
		Assert.True( tilts[^1] > 0 );
	}
}

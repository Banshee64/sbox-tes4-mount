using System.Diagnostics;
using System.Reflection;
using Oblivion.Formats.World;
using Xunit.Abstractions;

namespace Oblivion.Tests.Tier1;

public class WaterWavesTests( ITestOutputHelper output )
{
	/// <summary>The butterfly passes are an unscaled inverse DFT, one direction at a time.</summary>
	[Fact]
	public void TheFftIsAnInverseDft()
	{
		const int n = WaterWaves.Size;
		var fft = typeof( WaterWaves ).GetMethod( "InverseFft", BindingFlags.NonPublic | BindingFlags.Static )!;
		var random = new Random( 3 );
		var re = new double[n * n];
		var im = new double[n * n];
		for ( int i = 0; i < re.Length; i++ ) { re[i] = random.NextDouble() - 0.5; im[i] = random.NextDouble() - 0.5; }
		var row = 5;
		var inRe = re[(row * n)..(row * n + n)];
		var inIm = im[(row * n)..(row * n + n)];
		fft.Invoke( null, [re, im, row * n, 1] );
		for ( int x = 0; x < n; x += 9 )
		{
			double sr = 0, si = 0;
			for ( int k = 0; k < n; k++ )
			{
				double a = 2 * Math.PI * k * x / n;
				sr += inRe[k] * Math.Cos( a ) - inIm[k] * Math.Sin( a );
				si += inRe[k] * Math.Sin( a ) + inIm[k] * Math.Cos( a );
			}
			Assert.Equal( sr, re[row * n + x], 6 );
			Assert.Equal( si, im[row * n + x], 6 );
		}
	}

	[Fact]
	public void DefaultWaterRipples()
	{
		var waves = new WaterWaves( 5, 100, 0.15f ); // DefaultWater's wind, direction and amplitude
		var rgba = new byte[WaterWaves.Size * WaterWaves.Size * 4];
		var watch = Stopwatch.StartNew();
		for ( int f = 0; f < 10; f++ ) { waves.Update( f * 0.05f ); waves.Normals( rgba ); }
		output.WriteLine( $"one frame: {watch.Elapsed.TotalMilliseconds / 10:0.00} ms" );
		Assert.Contains( waves.Heights, h => h != 0 );
	}
}

using System;

namespace Oblivion.Formats.World;

/// <summary>
/// The game's water ripples: WaterShaderHeightMap's FFT ocean, done on the CPU the way its shaders do it on the GPU, at
/// the default resolution (bUseWaterHiRes off, 128). A Phillips spectrum is built once from the water type's wind and
/// amplitude; each frame WATERHMAP000 advances it in time, 003/001 and 004/002 run the inverse FFT along rows then columns,
/// and 005 turns the heights into the normal map the water shader (WATER000.pso, stage 1) samples, tiled 3 times a cell.
/// Quirks kept as the game has them: the horizontal scramble (003) keeps only the real part of the spectrum (copying it
/// into the imaginary channel), the Gaussian sampler returns 1 - z for the lower half, and the normals are a Sobel of the
/// heights' absolute values.
/// </summary>
public sealed class WaterWaves
{
	public const int Size = 128;
	const int Log2Size = 7;
	/// <summary>The spectrum's wave number step, 2π/128 (the same at either resolution).</summary>
	const double Step = 0.04908738657832146;

	readonly float[] _h0 = new float[(Size + 1) * (Size + 1)]; // ppfRowsFC, [i][j], i the row (kx), j the column (ky)
	readonly float[] _omega = new float[Size * Size];          // ppfRowsF8, the dispersion sqrt(9.81 |k|)
	readonly double[] _re = new double[Size * Size], _im = new double[Size * Size];
	readonly float[] _heights = new float[Size * Size];

	public float[] Heights => _heights;

	public WaterWaves( WaterType type ) : this( type.WindVelocity, type.WindDirection, type.WaveAmplitude ) { }

	public WaterWaves( float windVelocity, float windDirection, float amplitude )
	{
		uint seed = 1; // the CRT's rand() before any srand
		int Rand() { seed = seed * 214013 + 2531011; return (int)((seed >> 16) & 0x7FFF); }

		for ( int i = 0; i <= Size; i++ )
		{
			float x = (float)((i - Size * 0.5) * Step);
			for ( int j = 0; j <= Size; j++ )
			{
				float y = (float)((j - Size * 0.5) * Step);
				float length = MathF.Sqrt( y * y + x * x );
				if ( i < Size && j < Size )
					_omega[i * Size + j] = MathF.Sqrt( length * 9.81f );
				float k = x != 0 || y != 0 ? MathF.Sqrt( Phillips( x, y, windVelocity, windDirection, amplitude ) ) : 0;
				float gauss = Gaussian( Rand() / 32767f );
				float phase = 2f * (Rand() / 32767f) * MathF.PI;
				_h0[i * (Size + 1) + j] = gauss * k * MathF.Sin( phase );
			}
		}
	}

	/// <summary>WaterShaderHeightMap::Phillips.</summary>
	public static float Phillips( float kx, float ky, float windVelocity, float windDirection, float amplitude )
	{
		double angle = windDirection * Math.PI / 180.0;
		float scale = amplitude / 100000f;
		float steep = (float)(windVelocity * windVelocity / 9.8100004196167);
		float rate = steep / 75f;
		float norm = kx * kx + ky * ky;
		float dot = MathF.Max( 0, (float)(Math.Cos( angle ) * kx + Math.Sin( angle ) * ky) );
		float weight = (float)(Math.Exp( -1.0 / (steep * steep * norm) ) * dot * dot * scale / ((double)norm * norm * norm));
		float falloff = MathF.Exp( -norm * rate * rate );
		return falloff * weight;
	}

	/// <summary>GetRandomSample(0, 1): the standard normal CDF table, by its first entry past the draw.</summary>
	static float Gaussian( float random )
	{
		bool lower = random < 0.5f;
		if ( lower ) random = 1 - random;
		int index = 0;
		while ( random > Table[index * 2 + 1] ) index++;
		float sample = Table[Math.Max( index - 1, 0 ) * 2];
		return lower ? 1 - sample : sample;
	}

	/// <summary>The game's wave clock from game seconds: ShaderTimer / 25 × the water type's wave frequency.</summary>
	public static float Time( double gameSeconds, float frequency ) => (float)(gameSeconds / 25.0 * frequency);

	/// <summary>The heights at a wave time (WATERHMAP000, then the two FFT directions).</summary>
	public void Update( float time )
	{
		// WATERHMAP000: h0(-k) e^(iwt) + conj(h0(k)) e^(-iwt), each h0 packed into both channels; 003 then keeps the real
		// part in both: (h0(-k) + h0(k)) (cos wt - sin wt) (1 + i)
		for ( int i = 0; i < Size; i++ )
			for ( int j = 0; j < Size; j++ )
			{
				float p = _h0[(Size - i) * (Size + 1) + (Size - j)], q = _h0[i * (Size + 1) + j];
				float angle = Wrap( _omega[i * Size + j] * time );
				float real = (p + q) * (MathF.Cos( angle ) - MathF.Sin( angle ));
				_re[i * Size + j] = real;
				_im[i * Size + j] = real;
			}

		for ( int i = 0; i < Size; i++ ) InverseFft( _re, _im, i * Size, 1 );   // along each row (the texture's u)
		for ( int j = 0; j < Size; j++ ) InverseFft( _re, _im, j, Size );        // along each column (v)
		for ( int n = 0; n < _heights.Length; n++ ) _heights[n] = (float)_re[n];
	}

	/// <summary>The shaders' sincos argument: frac(a / 2π + 0.5) × 2π - π.</summary>
	static float Wrap( float a )
	{
		float t = a * 0.159155f + 0.5f;
		return (t - MathF.Floor( t )) * 6.28319f - 3.14159f;
	}

	/// <summary>The twiddles e^(+πi m / half) of every stage, worked out once: stage s (half = 2^s) at [half - 1 + m].</summary>
	static readonly double[] TwiddleRe = Twiddles( Math.Cos ), TwiddleIm = Twiddles( Math.Sin );

	static double[] Twiddles( Func<double, double> f )
	{
		var table = new double[Size - 1];
		for ( int half = 1; half < Size; half <<= 1 )
		{
			double angle = Math.PI / half;
			for ( int m = 0; m < half; m++ ) table[half - 1 + m] = f( angle * m );
		}
		return table;
	}

	/// <summary>The butterfly passes: bit-reversed order, then radix-2 stages with twiddles e^(+2πi m / step), unscaled.</summary>
	static void InverseFft( double[] re, double[] im, int start, int stride )
	{
		for ( int i = 0, j = 0; i < Size; i++ )
		{
			if ( i < j )
			{
				int a = start + i * stride, b = start + j * stride;
				(re[a], re[b]) = (re[b], re[a]);
				(im[a], im[b]) = (im[b], im[a]);
			}
			int mask = Size >> 1;
			while ( mask >= 1 && (j & mask) != 0 ) { j ^= mask; mask >>= 1; }
			j |= mask;
		}
		for ( int stage = 0, half = 1; stage < Log2Size; stage++, half <<= 1 )
		{
			for ( int m = 0; m < half; m++ )
			{
				double wr = TwiddleRe[half - 1 + m], wi = TwiddleIm[half - 1 + m];
				for ( int i = m; i < Size; i += half * 2 )
				{
					int a = start + i * stride, b = start + (i + half) * stride;
					double tr = wr * re[b] - wi * im[b], ti = wr * im[b] + wi * re[b];
					re[b] = re[a] - tr; im[b] = im[a] - ti;
					re[a] += tr; im[a] += ti;
				}
			}
		}
	}

	/// <summary>
	/// WATERHMAP005: the normal map, RGBA8 (row by row, 128 rows): a Sobel (1.6 sides, 0.8 corners) of |height|, as
	/// normalize(-gx, gy, 1) × 0.5 + 0.5, alpha 1. The water shader takes it as a world normal unchanged.
	/// </summary>
	public void Normals( byte[] rgba )
	{
		float H( int x, int y ) => MathF.Abs( _heights[((y + Size) % Size) * Size + (x + Size) % Size] );
		for ( int y = 0; y < Size; y++ )
			for ( int x = 0; x < Size; x++ )
			{
				float gx = 1.6f * (H( x + 1, y ) - H( x - 1, y )) + 0.8f * (H( x + 1, y - 1 ) + H( x + 1, y + 1 ) - H( x - 1, y - 1 ) - H( x - 1, y + 1 ));
				float gy = 1.6f * (H( x, y + 1 ) - H( x, y - 1 )) + 0.8f * (H( x - 1, y + 1 ) + H( x + 1, y + 1 ) - H( x - 1, y - 1 ) - H( x + 1, y - 1 ));
				float nx = -gx, ny = gy, nz = 1;
				float inv = 1 / MathF.Sqrt( nx * nx + ny * ny + nz * nz );
				int o = (y * Size + x) * 4;
				rgba[o] = Byte( nx * inv );
				rgba[o + 1] = Byte( ny * inv );
				rgba[o + 2] = Byte( nz * inv );
				rgba[o + 3] = 255;
			}
	}

	static byte Byte( float n ) => (byte)Math.Clamp( (int)MathF.Round( (n * 0.5f + 0.5f) * 255 ), 0, 255 );

	/// <summary>g_afShaderSampleValues: (z, Φ(z)).</summary>
	static readonly float[] Table =
	[
		0.0f, 0.5f, 0.01f, 0.504f, 0.02f, 0.508f, 0.03f, 0.512f, 0.06f, 0.5239f, 0.08f, 0.5319f, 0.11f, 0.5438f, 0.13f, 0.5517f,
		0.16f, 0.5636f, 0.18f, 0.5714f, 0.21f, 0.5832f, 0.23f, 0.591f, 0.26f, 0.6026f, 0.28f, 0.6103f, 0.31f, 0.6217f,
		0.34f, 0.6331f, 0.36f, 0.6406f, 0.39f, 0.6517f, 0.42f, 0.6628f, 0.44f, 0.67f, 0.47f, 0.6808f, 0.5f, 0.6915f,
		0.53f, 0.7019f, 0.56f, 0.7123f, 0.59f, 0.7224f, 0.62f, 0.7324f, 0.65f, 0.7422f, 0.68f, 0.7517f, 0.71f, 0.7611f,
		0.74f, 0.7703f, 0.78f, 0.7823f, 0.81f, 0.791f, 0.85f, 0.8023f, 0.88f, 0.8106f, 0.92f, 0.8212f, 0.96f, 0.8315f,
		1.0f, 0.8413f, 1.04f, 0.8508f, 1.09f, 0.8621f, 1.13f, 0.8708f, 1.18f, 0.881f, 1.23f, 0.8907f, 1.29f, 0.9015f,
		1.35f, 0.9115f, 1.41f, 0.9207f, 1.48f, 0.9306f, 1.56f, 0.9406f, 1.65f, 0.9505f, 1.76f, 0.9608f, 1.89f, 0.9706f,
		2.06f, 0.9803f, 2.33f, 0.9901f, 99.0f, 1.0f,
	];
}

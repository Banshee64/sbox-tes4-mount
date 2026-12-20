// Ported from SpeedTreeRT (IDV) as reconstructed in tes4decomp-public; see THIRD_PARTY.md
using System;

namespace Oblivion.Formats.SpeedTree;

/// <summary>
/// CIdvRandom over Robert Davies' "newran" Random (LibRandom): a Park–Miller minimal standard generator (16807, Schrage's
/// method) shuffled through a 128-entry table. In SpeedTreeRT the seed and table are static, so every CIdvRandom (the tree
/// engine's, each branch's, the splines' statics, the leaf LOD dice, the LOD fuzziness) draws from one stream. One instance
/// of this class stands for that whole stream during one tree's computation: the engine reseeds it before generating, so
/// nothing drawn by earlier trees reaches the geometry.
/// </summary>
internal sealed class IdvRandom
{
	double _seed;
	readonly float[] _buffer = new float[128];

	/// <summary>Random::Raw: one Park–Miller step (MSVC long is 32-bit), returned as float(seed) * 4.656612875e-10f.</summary>
	float Raw()
	{
		int iseed = (int)_seed;
		int hi = iseed / 127773;
		int lo = iseed - hi * 127773;
		iseed = 16807 * lo - 2836 * hi;
		if ( iseed <= 0 )
			iseed += 2147483647;
		_seed = iseed;
		return (float)_seed * 4.656612875e-10f;
	}

	/// <summary>Random::Next: pick a table slot with one draw, return it and refill it with the next.</summary>
	float Next()
	{
		if ( _seed == 0 )
			throw new InvalidOperationException( "Random number generator not initialised" );
		int i = (int)(Raw() * 128);
		float f = _buffer[i];
		_buffer[i] = Raw();
		return f;
	}

	void SetLong( int seed )
	{
		_seed = seed;
		for ( int i = 0; i < 128; i++ )
			_buffer[i] = Raw();
	}

	/// <summary>CIdvRandom::Reseed(lSeed): seeds of 1 or less become 1.</summary>
	public void Reseed( int seed )
	{
		if ( seed <= 1 )
			seed = 1;
		SetLong( seed );
	}

	/// <summary>CIdvRandom::GetUniform: min + (max - min) * Next().</summary>
	public float GetUniform( float min, float max ) => min + (max - min) * Next();
}

/// <summary>
/// The MSVC C runtime's rand()/srand() (an LCG, RAND_MAX 32767), which SpeedTree's branch flares use through Random.h's
/// GetRandom so that flares do not disturb the main stream. The engine calls srand(flare seed) at the start of each compute.
/// </summary>
internal sealed class CrtRandom
{
	uint _holdrand = 1;

	public void Srand( uint seed ) => _holdrand = seed;

	public int Rand()
	{
		_holdrand = unchecked(_holdrand * 214013u + 2531011u);
		return (int)((_holdrand >> 16) & 0x7fff);
	}

	/// <summary>GetRandom(float, float): fMin + (float(rand()) / RAND_MAX) * (fMax - fMin).</summary>
	public float GetRandom( float min, float max )
	{
		float unit = (float)Rand() / 32767;
		float diff = max - min;
		return min + unit * diff;
	}
}

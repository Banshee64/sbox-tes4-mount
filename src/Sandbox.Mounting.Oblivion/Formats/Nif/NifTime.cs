using System;

namespace Oblivion.Formats.Nif;

/// <summary>
/// How a controller turns the application's clock into key time (NiTimeController::ComputeScaledTime): time × frequency +
/// phase, then looped, ping-ponged (reverse) or clamped to the key range [lo, hi], and mirrored when played backwards. An
/// APP_TIME controller (the usual) counts from the application's time zero, so every copy of a model is in step; an APP_INIT
/// one from when it started.
/// </summary>
public readonly record struct NifTiming( float Frequency, float Phase, float Lo, float Hi, int Cycle, bool Backwards, bool AppInit )
{
	public static NifTiming Of( NifTimeController c ) =>
		new( c.Frequency, c.Phase, c.Start, c.Stop, c.CycleType, c.PlayBackwards, c.AppInit );

	/// <summary>A controller sequence played from its start, looped or clamped by its own cycle type.</summary>
	public static NifTiming Of( NifControllerSequence s ) =>
		new( s.Frequency == 0 ? 1 : s.Frequency, s.Start, s.Start, s.Stop, (int)s.CycleType, false, true );

	public bool HasRange => Lo < Hi && Lo > -1e30f && Hi < 1e30f;

	/// <param name="appTime">Seconds since the application's (the game's) clock started.</param>
	/// <param name="sinceStart">Seconds since this copy of the model started animating (for APP_INIT controllers).</param>
	public float Scale( float appTime, float sinceStart )
	{
		float t = (AppInit ? sinceStart : appTime) * Frequency + Phase;
		if ( !HasRange )
			return Lo > Hi ? t : Math.Clamp( t, Lo, Hi );
		float span = Hi - Lo;
		switch ( Cycle )
		{
			case 0: // loop
				t = Lo + Mod( t - Lo, span );
				break;
			case 1: // reverse: Gamebryo folds the unshifted time over twice the span
			{
				float f = Mod( t, 2 * span );
				t = f > span ? 2 * span - f + Lo : f + Lo;
				break;
			}
		}
		t = Math.Clamp( t, Lo, Hi );
		return Backwards ? Hi - (t - Lo) : t;
	}

	static float Mod( float a, float b )
	{
		float r = a % b;
		return r < 0 ? r + b : r;
	}
}

/// <summary>A key-framed float (NiFloatInterpolator): its keys, else its pose value.</summary>
public sealed class NifFloatTrack
{
	public NifKeys<float> Keys = NifKeys<float>.Empty;
	public float Value;
	public bool HasValue => Keys.Keys.Length > 0 || Value > -1e30f;

	/// <summary>A B-spline instead of keys (NiBSpline(Comp)FloatInterpolator), with its data and control point count.</summary>
	public NifBSplineFloatInterpolator Spline;
	public NifBSplineData SplineData;
	public int SplinePoints;

	public float Sample( float t )
	{
		if ( Spline is { Handle: not 0xFFFF } b && SplineData is { } data && SplinePoints > 0 )
		{
			float u = b.Stop > b.Start ? Math.Clamp( (t - b.Start) / (b.Stop - b.Start), 0, 1 ) : 0;
			Span<float> weights = stackalloc float[4];
			int first = NifAnimation.CubicBasis( u, SplinePoints, weights );
			float value = 0;
			for ( int k = 0; k < 4; k++ )
			{
				int at = (int)b.Handle + first + k;
				float v = b.Compressed
					? (at < data.Compact.Length ? data.Compact[at] / 32767f * b.HalfRange + b.Offset : 0)
					: (at < data.Floats.Length ? data.Floats[at] : 0);
				value += weights[k] * v;
			}
			return value;
		}
		return Keys.Keys.Length > 0 ? NifAnimation.SampleFloat( Keys, t ) : Value;
	}

	public static NifFloatTrack From( NifFile nif, int interpolator ) => nif.Get<NifBlock>( interpolator ) switch
	{
		NifFloatInterpolator f => new NifFloatTrack { Value = f.Value, Keys = nif.Get<NifFloatData>( f.DataRef )?.Keys ?? NifKeys<float>.Empty },
		NifBSplineFloatInterpolator b => new NifFloatTrack
		{
			Value = b.Value, Spline = b, SplineData = nif.Get<NifBSplineData>( b.DataRef ),
			SplinePoints = nif.Get<NifBSplineBasis>( b.BasisRef )?.ControlPoints ?? 0,
		},
		_ => null,
	};
}

/// <summary>A key-framed point or colour (NiPoint3Interpolator): its keys, else its pose value.</summary>
public sealed class NifVectorTrack
{
	public NifKeys<System.Numerics.Vector3> Keys = NifKeys<System.Numerics.Vector3>.Empty;
	public System.Numerics.Vector3 Value;

	public System.Numerics.Vector3 Sample( float t ) => Keys.Keys.Length > 0 ? NifAnimation.SampleVector( Keys, t ) : Value;

	public static NifVectorTrack From( NifFile nif, int interpolator ) => nif.Get<NifBlock>( interpolator ) switch
	{
		NifPoint3Interpolator p => new NifVectorTrack { Value = p.Value, Keys = nif.Get<NifPosData>( p.DataRef )?.Keys ?? NifKeys<System.Numerics.Vector3>.Empty },
		_ => null,
	};
}

/// <summary>A key-framed flag (NiBoolInterpolator, NiVisData): step keys, else its pose value (2: none).</summary>
public sealed class NifBoolTrack
{
	public NifKeys<byte> Keys = NifKeys<byte>.Empty;
	public byte Value = 2;

	public bool Sample( float t )
	{
		var keys = Keys.Keys;
		if ( keys.Length == 0 ) return Value == 1;
		if ( t <= keys[0].Time ) return keys[0].Value != 0;
		int i = keys.Length - 1;
		while ( i > 0 && keys[i].Time > t ) i--;
		return keys[i].Value != 0;
	}

	public static NifBoolTrack From( NifFile nif, int interpolator ) => nif.Get<NifBlock>( interpolator ) switch
	{
		NifBoolInterpolator b => new NifBoolTrack { Value = b.Value, Keys = nif.Get<NifBoolData>( b.DataRef )?.Keys ?? NifKeys<byte>.Empty },
		_ => null,
	};
}

/// <summary>Colour keys (NiColorData), linear or stepped.</summary>
public static class NifColorKeys
{
	public static System.Numerics.Vector4 Sample( NifKeys<System.Numerics.Vector4> group, float t )
	{
		var keys = group.Keys;
		if ( keys.Length == 0 ) return System.Numerics.Vector4.One;
		if ( t <= keys[0].Time ) return keys[0].Value;
		if ( t >= keys[^1].Time ) return keys[^1].Value;
		int lo = 0, hi = keys.Length - 1;
		while ( hi - lo > 1 ) { int mid = (lo + hi) / 2; if ( keys[mid].Time <= t ) lo = mid; else hi = mid; }
		if ( group.Kind == 5 ) return keys[lo].Value;
		float span = keys[hi].Time - keys[lo].Time;
		return System.Numerics.Vector4.Lerp( keys[lo].Value, keys[hi].Value, span > 0 ? (t - keys[lo].Time) / span : 0 );
	}
}

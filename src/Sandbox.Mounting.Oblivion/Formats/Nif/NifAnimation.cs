using System;
using System.Collections.Generic;
using System.Linq;

namespace Oblivion.Formats.Nif;

using Quaternion = System.Numerics.Quaternion;
using Vector3 = System.Numerics.Vector3;

/// <summary>A bone pose: translation, rotation and uniform scale relative to its parent, each null where not animated.</summary>
public readonly record struct NifPose( Vector3? Translation, Quaternion? Rotation, float? Scale );

/// <summary>One node's animation in a sequence.</summary>
public abstract class NifTrack
{
	public abstract NifPose Sample( float time );
}

/// <summary>
/// A .kf file's NiControllerSequence as tracks per target node, sampled the way Gamebryo interpolates: linear keys lerp and
/// slerp, quadratic (Bezier) keys are cubic Hermite segments with the stored in/out tangents over the segment's normalised
/// time, TBC keys Kochanek-Bartels, Euler rotations are three float curves composed X, Y, Z (NiEulerRotKey), and B-spline
/// interpolators are open uniform cubic B-splines over the sequence's normalised time (NiBSplineBasis).
/// </summary>
public sealed class NifAnimation
{
	public string Name { get; private init; }
	public float Start { get; private init; }
	public float Stop { get; private init; }
	public float Duration => Stop - Start;
	/// <summary>0 loop, 1 reverse, 2 clamp.</summary>
	public uint CycleType { get; private init; }
	public (float Time, string Text)[] TextKeys { get; private init; } = [];
	public IReadOnlyDictionary<string, NifTrack> Tracks { get; private init; }
	/// <summary>
	/// The morph weights it drives (NiGeomMorpherController blocks): per geometry, by <see cref="MorphGeometryKey"/>, and
	/// morph frame name, a float track (the mud crab's eye stalks, the rat's bite).
	/// </summary>
	public IReadOnlyList<(string Geometry, string Frame, NifFloatTrack Track)> Morphs { get; private init; } = [];

	/// <summary>A geometry's name as morph tracks match it: lower case, without the ":0" shape index Max appends.</summary>
	public static string MorphGeometryKey( string name )
	{
		if ( string.IsNullOrEmpty( name ) ) return "";
		int colon = name.LastIndexOf( ':' );
		if ( colon > 0 && colon < name.Length - 1 && name[(colon + 1)..].All( char.IsDigit ) ) name = name[..colon];
		return name.Trim().ToLowerInvariant();
	}

	public static NifAnimation Read( NifFile file )
	{
		var sequence = file.Blocks.OfType<NifControllerSequence>().FirstOrDefault()
			?? throw new InvalidOperationException( "no NiControllerSequence" );
		var palette = file.Blocks.OfType<NifStringPalette>().FirstOrDefault();
		var tracks = new Dictionary<string, NifTrack>( StringComparer.OrdinalIgnoreCase );
		var morphs = new List<(string, string, NifFloatTrack)>();
		foreach ( var block in sequence.Blocks )
		{
			var blockPalette = file.Get<NifStringPalette>( block.PaletteRef ) ?? palette;
			var name = block.NodeName ?? blockPalette?.At( block.NodeNameOffset );
			if ( string.IsNullOrEmpty( name ) ) continue;
			int interpolator = block.InterpolatorRef;
			if ( (block.ControllerType ?? blockPalette?.At( block.ControllerTypeOffset )) == "NiGeomMorpherController" )
			{
				var frame = block.InterpolatorId ?? blockPalette?.At( block.InterpolatorIdOffset );
				if ( !string.IsNullOrEmpty( frame ) && NifFloatTrack.From( file, interpolator ) is { } weight )
					morphs.Add( (MorphGeometryKey( name ), frame, weight) );
				continue;
			}
			if ( interpolator < 0 && file.Get<NifKeyframeController>( block.ControllerRef ) is { } controller )
			{
				if ( controller.DataRef >= 0 && file.Get<NifTransformData>( controller.DataRef ) is { } old )
				{
					tracks[name] = new KeyTrack( old, null );
					continue;
				}
				interpolator = controller.InterpolatorRef;
			}
			NifTrack track = file.Get<NifBlock>( interpolator ) switch
			{
				NifTransformInterpolator t => new KeyTrack( file.Get<NifTransformData>( t.DataRef ), t ),
				NifBSplineTransformInterpolator b when file.Get<NifBSplineData>( b.DataRef ) is { } data && file.Get<NifBSplineBasis>( b.BasisRef ) is { } basis
					=> new BSplineTrack( b, data, basis.ControlPoints ),
				_ => null,
			};
			if ( track is not null ) tracks[name] = track;
		}
		return new NifAnimation
		{
			Name = sequence.Name,
			Start = sequence.Start,
			Stop = sequence.Stop,
			CycleType = sequence.CycleType,
			TextKeys = file.Get<NifTextKeys>( sequence.TextKeysRef )?.Keys ?? [],
			Tracks = tracks,
			Morphs = morphs,
		};
	}

	internal sealed class KeyTrack( NifTransformData data, NifTransformInterpolator pose ) : NifTrack
	{
		public override NifPose Sample( float time )
		{
			Vector3? translation = pose is null ? null : pose.Translation;
			Quaternion? rotation = pose is null ? null : pose.Rotation;
			float? scale = pose is null ? null : pose.Scale;
			if ( data is not null )
			{
				if ( data.TranslationKeys.Keys.Length > 0 ) translation = SampleVector( data.TranslationKeys, time );
				if ( data.EulerKeys is { } euler ) rotation = Euler( euler, time );
				else if ( data.RotationKeys.Length > 0 ) rotation = NifRotation.Sample( data.RotationKeys, data.RotationKind, time );
				if ( data.ScaleKeys.Keys.Length > 0 ) scale = SampleFloat( data.ScaleKeys, time );
			}
			// Gamebryo's "invalid" pose markers (-FLT_MAX) mean not animated
			if ( translation is { } t && t.X < -1e30f ) translation = null;
			if ( rotation is { } q && q.W < -1e30f ) rotation = null;
			if ( scale < -1e30f ) scale = null;
			return new NifPose( translation, rotation, scale );
		}
	}

	internal sealed class BSplineTrack( NifBSplineTransformInterpolator b, NifBSplineData data, int count ) : NifTrack
	{
		public override NifPose Sample( float time )
		{
			float u = b.Stop > b.Start ? Math.Clamp( (time - b.Start) / (b.Stop - b.Start), 0, 1 ) : 0;
			Vector3? translation = b.Translation.X < -1e30f ? null : b.Translation;
			Quaternion? rotation = b.Rotation.W < -1e30f ? null : b.Rotation;
			float? scale = b.Scale < -1e30f ? null : b.Scale;
			Span<float> value = stackalloc float[4];
			if ( b.TranslationHandle != NifBSplineTransformInterpolator.NoHandle )
			{
				Evaluate( u, b.TranslationHandle, 3, 0, value );
				translation = new Vector3( value[0], value[1], value[2] );
			}
			if ( b.RotationHandle != NifBSplineTransformInterpolator.NoHandle )
			{
				Evaluate( u, b.RotationHandle, 4, 2, value );
				rotation = Quaternion.Normalize( new Quaternion( value[1], value[2], value[3], value[0] ) );
			}
			if ( b.ScaleHandle != NifBSplineTransformInterpolator.NoHandle )
			{
				Evaluate( u, b.ScaleHandle, 1, 4, value );
				scale = value[0];
			}
			return new NifPose( translation, rotation, scale );
		}

		void Evaluate( float u, uint handle, int dimension, int scalar, Span<float> result )
		{
			Span<float> weights = stackalloc float[4];
			int first = CubicBasis( u, count, weights );
			result.Clear();
			for ( int k = 0; k < 4; k++ )
			{
				int at = (int)handle + (first + k) * dimension;
				for ( int d = 0; d < dimension; d++ )
				{
					float v = b.Compressed
						? (at + d < data.Compact.Length ? data.Compact[at + d] / 32767f * b.Scalars[scalar + 1] + b.Scalars[scalar] : 0)
						: (at + d < data.Floats.Length ? data.Floats[at + d] : 0);
					result[d] += weights[k] * v;
				}
			}
		}
	}

	/// <summary>
	/// The open uniform cubic B-spline basis at normalised time <paramref name="u"/> over <paramref name="count"/> control
	/// points (knots 0,0,0,0,1,…,n−3,n−3,n−3,n−3): the first of the four control points in play and their weights.
	/// </summary>
	public static int CubicBasis( float u, int count, Span<float> weights )
	{
		int spans = count - 3;
		if ( spans < 1 ) { weights.Clear(); weights[0] = 1; return 0; }
		float t = Math.Clamp( u, 0, 1 ) * spans;
		int span = Math.Min( (int)t, spans - 1 ); // knot span [span, span+1)
		float Knot( int i ) => Math.Clamp( i - 3, 0, spans );
		// Cox-de Boor for the 4 non-zero basis functions N[span..span+3] (control points span..span+3)
		Span<float> n = stackalloc float[4];
		Span<float> left = stackalloc float[4];
		Span<float> right = stackalloc float[4];
		int k = span + 3; // index of the knot at or below t in the full knot vector
		n[0] = 1;
		for ( int j = 1; j <= 3; j++ )
		{
			left[j] = t - Knot( k + 1 - j );
			right[j] = Knot( k + j ) - t;
			float saved = 0;
			for ( int r = 0; r < j; r++ )
			{
				float denominator = right[r + 1] + left[j - r];
				float temp = denominator == 0 ? 0 : n[r] / denominator;
				n[r] = saved + right[r + 1] * temp;
				saved = left[j - r] * temp;
			}
			n[j] = saved;
		}
		n.CopyTo( weights );
		return span;
	}

	static (int Index, float T) Segment<T>( NifKey<T>[] keys, float time )
	{
		if ( time <= keys[0].Time ) return (0, 0);
		if ( time >= keys[^1].Time ) return (keys.Length - 1, 0);
		int lo = 0, hi = keys.Length - 1;
		while ( hi - lo > 1 ) { int mid = (lo + hi) / 2; if ( keys[mid].Time <= time ) lo = mid; else hi = mid; }
		float span = keys[lo + 1].Time - keys[lo].Time;
		return (lo, span > 0 ? (time - keys[lo].Time) / span : 0);
	}

	internal static float SampleFloat( NifKeys<float> group, float time )
	{
		var keys = group.Keys;
		var (i, t) = Segment( keys, time );
		if ( i >= keys.Length - 1 || group.Kind == 5 ) return keys[i].Value;
		float p0 = keys[i].Value, p1 = keys[i + 1].Value;
		switch ( group.Kind )
		{
			case 2: return Hermite( p0, keys[i].Backward, p1, keys[i + 1].Forward, t );
			case 3:
			{
				var (out0, in1) = TcbTangents( keys, i, k => k.Value, ( a, b ) => a - b, ( a, f ) => a * f, ( a, b ) => a + b );
				return Hermite( p0, out0, p1, in1, t );
			}
			default: return p0 + (p1 - p0) * t;
		}
	}

	internal static Vector3 SampleVector( NifKeys<Vector3> group, float time )
	{
		var keys = group.Keys;
		var (i, t) = Segment( keys, time );
		if ( i >= keys.Length - 1 || group.Kind == 5 ) return keys[i].Value;
		Vector3 p0 = keys[i].Value, p1 = keys[i + 1].Value;
		switch ( group.Kind )
		{
			case 2: return Hermite( p0, keys[i].Backward, p1, keys[i + 1].Forward, t );
			case 3:
			{
				var (out0, in1) = TcbTangents( keys, i, k => k.Value, ( a, b ) => a - b, ( a, f ) => a * f, ( a, b ) => a + b );
				return Hermite( p0, out0, p1, in1, t );
			}
			default: return Vector3.Lerp( p0, p1, t );
		}
	}

	/// <summary>Gamebryo's Bezier segment: p0 + (out0 + (A + B t) t) t, A = 3(p1−p0) − (in1 + 2 out0), B = out0 + in1 − 2(p1−p0).</summary>
	static float Hermite( float p0, float out0, float p1, float in1, float t )
	{
		float d = p1 - p0, a = 3 * d - (in1 + 2 * out0), b = out0 + in1 - 2 * d;
		return p0 + (out0 + (a + b * t) * t) * t;
	}

	static Vector3 Hermite( Vector3 p0, Vector3 out0, Vector3 p1, Vector3 in1, float t )
	{
		Vector3 d = p1 - p0, a = 3 * d - (in1 + 2 * out0), b = out0 + in1 - 2 * d;
		return p0 + (out0 + (a + b * t) * t) * t;
	}

	/// <summary>Kochanek-Bartels tangents of a segment (out of key i, into key i+1), scaled for uneven key spacing.</summary>
	static (V Out, V In) TcbTangents<V>( NifKey<V>[] keys, int i, Func<NifKey<V>, V> value, Func<V, V, V> sub, Func<V, float, V> mul, Func<V, V, V> add )
	{
		V Tangent( int k, bool outgoing )
		{
			var key = keys[k];
			float tension = key.Tbc.X, continuity = key.Tbc.Y, bias = key.Tbc.Z;
			V prev = k > 0 ? sub( value( key ), value( keys[k - 1] ) ) : sub( value( keys[Math.Min( k + 1, keys.Length - 1 )] ), value( key ) );
			V next = k < keys.Length - 1 ? sub( value( keys[k + 1] ), value( key ) ) : prev;
			if ( k == 0 ) prev = next;
			float a = outgoing ? (1 - tension) * (1 + continuity) * (1 + bias) / 2 : (1 - tension) * (1 - continuity) * (1 + bias) / 2;
			float b = outgoing ? (1 - tension) * (1 - continuity) * (1 - bias) / 2 : (1 - tension) * (1 + continuity) * (1 - bias) / 2;
			V tangent = add( mul( prev, a ), mul( next, b ) );
			if ( k > 0 && k < keys.Length - 1 )
			{
				float dPrev = key.Time - keys[k - 1].Time, dNext = keys[k + 1].Time - key.Time;
				float scale = 2 * (outgoing ? dNext : dPrev) / (dPrev + dNext);
				tangent = mul( tangent, scale );
			}
			return tangent;
		}
		return (Tangent( i, true ), Tangent( i + 1, false ));
	}

	/// <summary>NiEulerRotKey: angles about X, Y, Z (radians) as one quaternion.</summary>
	internal static Quaternion Euler( NifKeys<float>[] axes, float time )
	{
		Span<float> angle = stackalloc float[3];
		for ( int i = 0; i < 3; i++ )
			angle[i] = axes[i].Keys.Length == 0 ? 0 : SampleFloat( axes[i], time );
		float s0 = MathF.Sin( angle[0] * 0.5f ), c0 = MathF.Cos( angle[0] * 0.5f );
		float s1 = MathF.Sin( angle[1] * 0.5f ), c1 = MathF.Cos( angle[1] * 0.5f );
		float s2 = MathF.Sin( angle[2] * 0.5f ), c2 = MathF.Cos( angle[2] * 0.5f );
		float w = c2 * c1 * c0 + s2 * s1 * s0;
		float x = c2 * c1 * s0 - s2 * s1 * c0;
		float y = c2 * s1 * c0 + s2 * c1 * s0;
		float z = -c2 * s1 * s0 + s2 * c1 * c0;
		return new Quaternion( x, y, z, w );
	}
}

/// <summary>
/// Quaternion rotation keys as Gamebryo interpolates them: linear keys slerp, step keys (5) hold the earlier key until the
/// next, and Bezier (2) and TCB (3) keys squad through intermediate quaternions computed once at load (NiBezRotKey,
/// NiTCBRotKey::FillDerivedVals).
/// </summary>
public static class NifRotation
{
	/// <summary>
	/// NiRotKey::FillDerivedVals and the Bezier/TCB ones: flips each key into the same hemisphere as the one before, clamps
	/// |w| to 1, and for kinds 2 and 3 sets each key's incoming and outgoing intermediate quaternions.
	/// </summary>
	public static void FillDerived( NifQuatKey[] keys, uint kind )
	{
		for ( int i = 0; i + 1 < keys.Length; i++ )
			if ( Quaternion.Dot( keys[i].Value, keys[i + 1].Value ) < 0 )
				keys[i + 1] = keys[i + 1] with { Value = -keys[i + 1].Value };
		for ( int i = 0; i < keys.Length; i++ )
			if ( keys[i].Value.W is < -1 or > 1 )
				keys[i] = keys[i] with { Value = keys[i].Value with { W = Math.Clamp( keys[i].Value.W, -1, 1 ) } };
		if ( keys.Length < 2 || kind is not (2 or 3) )
			return;

		int last = keys.Length - 1;
		var a = new Quaternion[keys.Length];
		var b = new Quaternion[keys.Length];
		for ( int i = 0; i <= last; i++ )
		{
			var previous = keys[Math.Max( i - 1, 0 )];
			var next = keys[Math.Min( i + 1, last )];
			if ( kind == 2 )
				a[i] = b[i] = Intermediate( previous.Value, keys[i].Value, next.Value );
			else
				(a[i], b[i]) = TcbIntermediates( previous, keys[i], next );
		}
		for ( int i = 0; i <= last; i++ )
			keys[i] = keys[i] with { Out = a[i], In = b[i] };
	}

	/// <summary>The rotation at <paramref name="time"/> (keys prepared by <see cref="FillDerived"/>).</summary>
	public static Quaternion Sample( NifQuatKey[] keys, uint kind, float time )
	{
		if ( time <= keys[0].Time || keys.Length == 1 ) return keys[0].Value;
		if ( time >= keys[^1].Time ) return keys[^1].Value;
		int lo = 0, hi = keys.Length - 1;
		while ( hi - lo > 1 ) { int mid = (lo + hi) / 2; if ( keys[mid].Time <= time ) lo = mid; else hi = mid; }
		float span = keys[lo + 1].Time - keys[lo].Time;
		float t = span > 0 ? (time - keys[lo].Time) / span : 0;
		var k0 = keys[lo];
		var k1 = keys[lo + 1];
		switch ( kind )
		{
			case 5: return t < 1 ? k0.Value : k1.Value;
			case 2 or 3: return Squad( t, k0.Value, k0.Out, k1.In, k1.Value );
			default:
			{
				var a = k0.Value;
				var b = k1.Value;
				if ( Quaternion.Dot( a, b ) < 0 ) b = -b;
				return Quaternion.Normalize( Quaternion.Slerp( a, b, t ) );
			}
		}
	}

	/// <summary>NiQuaternion::Squad: slerp(2t(1−t), slerp(t, p, q), slerp(t, a, b)).</summary>
	static Quaternion Squad( float t, Quaternion p, Quaternion a, Quaternion b, Quaternion q )
		=> Slerp( 2 * t * (1 - t), Slerp( t, p, q ), Slerp( t, a, b ) );

	/// <summary>
	/// NiQuaternion::Slerp: Jonathan Blow's counter-warped lerp, normalised, with no hemisphere flip (the squad arguments
	/// can be on opposite sides).
	/// </summary>
	static Quaternion Slerp( float t, Quaternion p, Quaternion q )
	{
		float cos = Quaternion.Dot( p, q );
		float warped = t <= 0.5f ? CounterWarp( t, cos ) : 1 - CounterWarp( 1 - t, cos );
		var result = new Quaternion(
			p.X + (q.X - p.X) * warped, p.Y + (q.Y - p.Y) * warped, p.Z + (q.Z - p.Z) * warped, p.W + (q.W - p.W) * warped );
		float length = result.Length();
		return length > 0 ? Scale( result, 1 / length ) : result;
	}

	static float CounterWarp( float t, float cos )
	{
		const float Attenuation = 0.82279687f, WorstCaseSlope = 0.58549219f;
		float factor = 1 - Attenuation * cos;
		float k = WorstCaseSlope * factor * factor;
		return t * (k * t * (2 * t - 3) + 1 + k);
	}

	static Quaternion UnitInverse( Quaternion q ) => new( -q.X, -q.Y, -q.Z, q.W );

	/// <summary>NiQuaternion::Log of a unit quaternion: (0, θ/sin θ · v).</summary>
	static Quaternion Log( Quaternion q )
	{
		float angle = q.W <= -1 ? MathF.PI : q.W < 1 ? MathF.Acos( q.W ) : 0;
		float sin = MathF.Sin( angle );
		float coefficient = MathF.Abs( sin ) < 0.001f ? 1 : angle / sin;
		return new Quaternion( q.X * coefficient, q.Y * coefficient, q.Z * coefficient, 0 );
	}

	/// <summary>NiQuaternion::Exp of a pure quaternion: (cos θ, sin θ/θ · v).</summary>
	static Quaternion Exp( Quaternion q )
	{
		float angle = MathF.Sqrt( q.X * q.X + q.Y * q.Y + q.Z * q.Z );
		float sin = MathF.Sin( angle ), cos = MathF.Cos( angle );
		float coefficient = MathF.Abs( sin ) < 0.001f ? 1 : sin / angle;
		return new Quaternion( q.X * coefficient, q.Y * coefficient, q.Z * coefficient, cos );
	}

	static Quaternion Scale( Quaternion q, float f ) => new( q.X * f, q.Y * f, q.Z * f, q.W * f );

	/// <summary>NiQuaternion::Intermediate: q1 · exp(−¼ (log(q1⁻¹ q0) + log(q1⁻¹ q2))).</summary>
	static Quaternion Intermediate( Quaternion q0, Quaternion q1, Quaternion q2 )
	{
		var inverse = UnitInverse( q1 );
		return q1 * Exp( Scale( Log( inverse * q0 ) + Log( inverse * q2 ), -0.25f ) );
	}

	/// <summary>NiTCBRotKey::CalculateDVals: the outgoing (A) and incoming (B) intermediates of a TCB key.</summary>
	static (Quaternion A, Quaternion B) TcbIntermediates( NifQuatKey previous, NifQuatKey key, NifQuatKey next )
	{
		var logPrevious = Log( UnitInverse( previous.Value ) * key.Value );
		var logNext = Log( UnitInverse( key.Value ) * next.Value );
		float tension = key.Tbc.X, continuity = key.Tbc.Y, bias = key.Tbc.Z;
		float inverse = 1 / (next.Time - previous.Time);
		float mt = 1 - tension, mc = 1 - continuity, pc = 1 + continuity, mb = 1 - bias, pb = 1 + bias;

		float adjust = (key.Time - previous.Time) * inverse;
		var tangentOut = Scale( logNext, adjust * mt * mc * mb ) + Scale( logPrevious, adjust * mt * pc * pb );
		var a = key.Value * Exp( Scale( tangentOut - logNext, 0.5f ) );

		adjust = (next.Time - key.Time) * inverse;
		var tangentIn = Scale( logNext, adjust * mt * pc * mb ) + Scale( logPrevious, adjust * mt * mc * pb );
		var b = key.Value * Exp( Scale( logPrevious - tangentIn, 0.5f ) );
		return (a, b);
	}
}

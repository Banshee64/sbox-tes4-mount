using System;

namespace Oblivion.Formats.Nif;

using Quaternion = System.Numerics.Quaternion;
using Vector3 = System.Numerics.Vector3;

/// <summary>
/// NiPathInterpolator: a node moved along a curve of position keys, at the pace of its percent keys (how far along the curve
/// it is at each time). With constant velocity the percentage is of the curve's arc length (each segment's length by
/// five-point Gauss-Legendre quadrature of its speed, inverted by Newton's method), else of key time; with follow the node
/// turns to face along the curve (its follow axis along the tangent), banking into turns where asked.
/// </summary>
public sealed class NifPathTrack : NifTrack
{
	readonly NifKeys<Vector3> _path;
	readonly NifKeys<float> _percent;
	readonly NifPathInterpolator _info;
	readonly float[] _partial; // arc length up to each key
	readonly float _maxCurvature;

	bool OpenCurve => (_info.Flags & 2) != 0;
	bool AllowFlip => (_info.Flags & 4) != 0;
	bool Bank => (_info.Flags & 8) != 0;
	bool ConstantVelocity => (_info.Flags & 16) != 0;
	bool Follow => (_info.Flags & 32) != 0;
	bool Flip => (_info.Flags & 64) != 0;

	public float TotalLength => _partial.Length > 0 ? _partial[^1] : 0;

	public static NifPathTrack From( NifFile nif, NifPathInterpolator info )
	{
		var path = nif.Get<NifPosData>( info.PathDataRef )?.Keys;
		var percent = nif.Get<NifFloatData>( info.PercentDataRef )?.Keys;
		if ( path is null || percent is null || path.Keys.Length < 2 || percent.Keys.Length == 0 )
			return null;
		return new NifPathTrack( path, percent, info );
	}

	NifPathTrack( NifKeys<Vector3> path, NifKeys<float> percent, NifPathInterpolator info )
	{
		_path = path;
		_percent = percent;
		_info = info;
		_partial = new float[path.Keys.Length];
		for ( int i = 1; i < _partial.Length; i++ )
			_partial[i] = _partial[i - 1] + Length( i - 1, 1 );
		// the path's greatest curvature, sampled (NiPosKey's curvature functions sample each segment the same way)
		for ( int i = 0; i + 1 < path.Keys.Length; i++ )
			for ( int s = 0; s <= 10; s++ )
			{
				var d1 = D1( i, s / 10f );
				float l = d1.Length();
				if ( l > 1e-6f ) _maxCurvature = MathF.Max( _maxCurvature, Vector3.Cross( d1, D2( i, s / 10f ) ).Length() / (l * l * l) );
			}
	}

	public override NifPose Sample( float time )
	{
		float pct = NifAnimation.SampleFloat( _percent, time );
		var (i, t) = Locate( pct );
		var position = Point( i, t );
		Quaternion? rotation = Follow ? Frame( i, t ) : null;
		return new NifPose( position, rotation, null );
	}

	(int Segment, float T) Locate( float pct )
	{
		var keys = _path.Keys;
		int last = keys.Length - 1;
		if ( !ConstantVelocity )
		{
			// the percentage is read as key time
			if ( pct <= keys[0].Time ) return (0, 0);
			if ( pct >= keys[last].Time ) return (last - 1, 1);
			int lo = 0;
			while ( lo < last - 1 && keys[lo + 1].Time <= pct ) lo++;
			float span = keys[lo + 1].Time - keys[lo].Time;
			return (lo, span > 0 ? (pct - keys[lo].Time) / span : 0);
		}
		if ( pct == 0 ) return (0, 0);
		if ( pct < 0 ) pct = pct % 1 + 1;
		if ( pct == 1 ) return (last - 1, 1);
		if ( pct > 1 ) pct %= 1;
		float length = pct * TotalLength;
		int seg = 0;
		while ( seg < last - 1 && length > _partial[seg + 1] ) seg++;
		float dist = length - _partial[seg];
		float segLength = _partial[seg + 1] - _partial[seg];
		float u = segLength > 0 ? dist / segLength : 0;
		for ( int k = 0; k < 32; k++ )
		{
			float diff = Length( seg, u ) - dist;
			if ( MathF.Abs( diff ) <= 1e-4f ) break;
			float speed = D1( seg, u ).Length();
			if ( speed < 1e-12f ) break;
			u -= diff / speed;
		}
		return (seg, u);
	}

	static readonly float[] Roots = [0.046910077f, 0.230765345f, 0.5f, 0.769234655f, 0.953089922f];
	static readonly float[] Weights = [0.118463442f, 0.239314335f, 0.284444444f, 0.239314335f, 0.118463442f];

	/// <summary>The arc length of segment <paramref name="i"/> from its start to normalised time <paramref name="u"/>.</summary>
	float Length( int i, float u )
	{
		float sum = 0;
		for ( int k = 0; k < 5; k++ ) sum += Weights[k] * D1( i, u * Roots[k] ).Length();
		return sum * u;
	}

	// Segment i as a cubic: p0 + (out0 + (A + B t) t) t (Bezier keys), else a line (linear and step keys)
	(Vector3 P0, Vector3 Out, Vector3 A, Vector3 B) Cubic( int i )
	{
		var k0 = _path.Keys[i];
		var k1 = _path.Keys[i + 1];
		if ( _path.Kind != 2 ) return (k0.Value, k1.Value - k0.Value, Vector3.Zero, Vector3.Zero);
		Vector3 d = k1.Value - k0.Value, out0 = k0.Backward, in1 = k1.Forward;
		return (k0.Value, out0, 3 * d - (in1 + 2 * out0), out0 + in1 - 2 * d);
	}

	Vector3 Point( int i, float t ) { var c = Cubic( i ); return c.P0 + (c.Out + (c.A + c.B * t) * t) * t; }
	Vector3 D1( int i, float t ) { var c = Cubic( i ); return c.Out + (2 * c.A + c.B * (3 * t)) * t; }
	Vector3 D2( int i, float t ) { var c = Cubic( i ); return 2 * c.A + c.B * (6 * t); }

	/// <summary>NiPosKey::CoordinateFrame: unit tangent, principal normal, binormal and curvature at a point.</summary>
	(Vector3 T, Vector3 N, Vector3 B, float K) CoordinateFrame( int i, float t )
	{
		var d1 = D1( i, t );
		var d2 = D2( i, t );
		float lengthSq = d1.LengthSquared();
		float length = MathF.Sqrt( lengthSq );
		if ( length < 1e-12f ) return (Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ, 0);
		var tangent = d1 / length;
		float curvature = Vector3.Cross( d1, d2 ).Length() / lengthSq;
		Vector3 normal;
		if ( MathF.Abs( curvature ) > 1e-6f )
			normal = lengthSq * d2 - Vector3.Dot( d1, d2 ) * d1;
		else
		{
			curvature = 0;
			normal = MathF.Abs( tangent.X ) > 1e-6f || MathF.Abs( tangent.Y ) > 1e-6f
				? new Vector3( tangent.Y, -tangent.X, 0 )
				: new Vector3( 0, -tangent.Z, tangent.Y );
		}
		normal = Vector3.Normalize( normal );
		return (tangent, normal, Vector3.Cross( tangent, normal ), curvature);
	}

	/// <summary>NiPathInterpolator::CalcRefFrame: the rotation that points the follow axis along the path.</summary>
	Quaternion Frame( int i, float t )
	{
		var (tangent, normal, binormal, curvature) = CoordinateFrame( i, t );
		int count = _path.Keys.Length;
		Vector3 c0, c1, c2;
		if ( AllowFlip )
		{
			float smoothing = _info.Smoothing;
			if ( smoothing != 0 )
			{
				if ( t >= 1 - smoothing )
				{
					int next = !OpenCurve && i + 1 == count - 1 ? 0 : i + 1;
					if ( next < count - 1 )
					{
						float a0 = (1 - t + smoothing) / (2 * smoothing), a1 = 1 - a0;
						var f0 = CoordinateFrame( i, 1 - smoothing );
						var f1 = CoordinateFrame( next, smoothing );
						normal = Vector3.Normalize( a0 * f0.N + a1 * f1.N );
						curvature = a0 * f0.K + a1 * f1.K;
						binormal = Vector3.Cross( tangent, normal );
					}
				}
				else if ( t <= smoothing )
				{
					int previous = !OpenCurve && i == 0 ? count - 1 : i;
					if ( previous >= 1 )
					{
						float a1 = (smoothing - t) / (2 * smoothing), a0 = 1 - a1;
						var f0 = CoordinateFrame( i, smoothing );
						var f1 = CoordinateFrame( previous - 1, 1 - smoothing );
						normal = Vector3.Normalize( a0 * f0.N + a1 * f1.N );
						curvature = a0 * f0.K + a1 * f1.K;
						binormal = Vector3.Cross( tangent, normal );
					}
				}
			}
			c0 = tangent; c1 = -normal; c2 = -binormal;
		}
		else
		{
			var up = Vector3.Cross( Vector3.UnitZ, tangent );
			up = up.LengthSquared() > 1e-12f ? Vector3.Normalize( up ) : Vector3.UnitY;
			c0 = tangent; c1 = up; c2 = Vector3.Cross( tangent, up );
		}
		if ( Flip ) { c0 = -tangent; c1 = -c1; }
		switch ( _info.FollowAxis )
		{
			case 1: (c0, c1) = (-c1, c0); break;
			case 2: (c0, c2) = (-c2, c0); break;
		}
		float[] m = [c0.X, c1.X, c2.X, c0.Y, c1.Y, c2.Y, c0.Z, c1.Z, c2.Z];
		if ( Bank )
		{
			float bank = _info.BankDirection * _info.MaxBankAngle;
			if ( curvature < _maxCurvature )
				bank *= 4 / MathF.PI * MathF.Atan( curvature / _maxCurvature );
			var b = NifModel.Transform.FromQuaternion( Quaternion.CreateFromAxisAngle( tangent, bank ) );
			m = (new NifModel.Transform( Vector3.Zero, b, 1 ) * new NifModel.Transform( Vector3.Zero, m, 1 )).R;
		}
		return new NifModel.Transform( Vector3.Zero, m, 1 ).Rotation;
	}
}

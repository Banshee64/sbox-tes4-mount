// Ported from SpeedTreeRT (IDV) as reconstructed in tes4decomp-public; see THIRD_PARTY.md
using System;

namespace Oblivion.Formats.SpeedTree;

/// <summary>
/// SpeedTree's vector library (LibVector: CVec3, CVec, CRotTransform, IdvFastMath) with its exact float arithmetic. Every
/// operation keeps the C++ term order, single precision throughout, so results round the same way. Two quirks matter:
/// <see cref="Vec3.Distance"/> and <see cref="Vec3.Magnitude"/> use the bit-hack square root (_idv_sqrt1), not sqrtf, while
/// <see cref="Vec3.Normalize"/> uses the real 1/sqrtf.
/// </summary>
internal static class IdvMath
{
	public const float Pi = 3.1415926535897932384626433832795f;
	public const float HalfPi = Pi * 0.5f;
	public const float TwoPi = 2.0f * Pi;

	/// <summary>_idv_sqrt1: halve the exponent bits. A rough approximation of sqrt, used by Distance and Magnitude.</summary>
	public static float Sqrt1( float value )
	{
		int i = (BitConverter.SingleToInt32Bits( value ) >> 1) + 0x1fc00000;
		return BitConverter.Int32BitsToSingle( i );
	}

	/// <summary>VectorSinD: sinf of degrees (the macro divides by 57.29578f).</summary>
	public static float SinD( float degrees ) => MathF.Sin( degrees / 57.29578f );

	/// <summary>VectorCosD: cosf of degrees.</summary>
	public static float CosD( float degrees ) => MathF.Cos( degrees / 57.29578f );

	public static float Rad2Deg( float radians ) => radians * 57.295779513082320876798154814105f;
	public static float Deg2Rad( float degrees ) => degrees / 57.295779513082320876798154814105f;

	/// <summary>VecInterpolate: start + (end - start) * percent.</summary>
	public static float Lerp( float start, float end, float percent ) => start + (end - start) * percent;
}

/// <summary>CVec3: three floats. <c>*</c> between two vectors is the cross product (as in SpeedTree), <c>^</c> the dot.</summary>
internal struct Vec3
{
	public float X, Y, Z;

	public Vec3( float x, float y, float z ) { X = x; Y = y; Z = z; }

	public float this[int i]
	{
		readonly get => i == 0 ? X : i == 1 ? Y : Z;
		set { if ( i == 0 ) X = value; else if ( i == 1 ) Y = value; else Z = value; }
	}

	public static Vec3 operator +( Vec3 a, Vec3 b ) => new( a.X + b.X, a.Y + b.Y, a.Z + b.Z );
	public static Vec3 operator -( Vec3 a, Vec3 b ) => new( a.X - b.X, a.Y - b.Y, a.Z - b.Z );
	public static Vec3 operator *( Vec3 a, float s ) => new( a.X * s, a.Y * s, a.Z * s );

	/// <summary>CVec3::operator*(CVec3): the cross product.</summary>
	public static Vec3 operator *( Vec3 a, Vec3 b ) => new(
		a.Y * b.Z - a.Z * b.Y,
		a.Z * b.X - a.X * b.Z,
		a.X * b.Y - a.Y * b.X );

	/// <summary>CVec3::operator^: the dot product.</summary>
	public static float operator ^( Vec3 a, Vec3 b ) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;

	/// <summary>Row vector times rotation (CVec3::operator*(CRotTransform)).</summary>
	public static Vec3 operator *( Vec3 v, RotTransform m ) => new(
		v.X * m.M00 + v.Y * m.M10 + v.Z * m.M20,
		v.X * m.M01 + v.Y * m.M11 + v.Z * m.M21,
		v.X * m.M02 + v.Y * m.M12 + v.Z * m.M22 );

	public readonly float Distance( Vec3 v ) => IdvMath.Sqrt1(
		((v.X - X) * (v.X - X)) +
		((v.Y - Y) * (v.Y - Y)) +
		((v.Z - Z) * (v.Z - Z)) );

	public readonly float Magnitude() => IdvMath.Sqrt1( X * X + Y * Y + Z * Z );

	public void Normalize()
	{
		float sumOfSquares = (X * X) + (Y * Y) + (Z * Z);
		float invSquareRoot = 1.0f / MathF.Sqrt( sumOfSquares );
		X *= invSquareRoot;
		Y *= invSquareRoot;
		Z *= invSquareRoot;
	}

	public readonly float AngleBetween( Vec3 v )
	{
		float dot = this ^ v;
		if ( dot < -1.0f ) dot = -1.0f;
		if ( dot > 1.0f ) dot = 1.0f;
		return MathF.Acos( dot );
	}

	public static Vec3 Lerp( Vec3 start, Vec3 end, float percent ) => start + (end - start) * percent;

	public readonly System.Numerics.Vector3 ToNumerics() => new( X, Y, Z );
}

/// <summary>CVec of size 2, as the Bezier splines use it. Its Magnitude is a real sqrtf.</summary>
internal struct Vec2
{
	public float X, Y;

	public Vec2( float x, float y ) { X = x; Y = y; }

	public static Vec2 operator +( Vec2 a, Vec2 b ) => new( a.X + b.X, a.Y + b.Y );
	public static Vec2 operator -( Vec2 a, Vec2 b ) => new( a.X - b.X, a.Y - b.Y );
	public static Vec2 operator *( Vec2 a, float s ) => new( a.X * s, a.Y * s );

	public void Normalize()
	{
		float temp = 0.0f;
		temp += X * X;
		temp += Y * Y;
		float magnitude = MathF.Sqrt( temp );
		if ( magnitude != 0.0f )
		{
			X /= magnitude;
			Y /= magnitude;
		}
	}
}

/// <summary>
/// CRotTransform: a 3×3 rotation, row-major (M[row][column]). The Rotate* functions premultiply (<c>this = R * this</c>),
/// RotateAxisFromIdentity overwrites.
/// </summary>
internal struct RotTransform
{
	public float M00, M01, M02, M10, M11, M12, M20, M21, M22;

	public static RotTransform Identity => new() { M00 = 1.0f, M11 = 1.0f, M22 = 1.0f };

	public static RotTransform operator *( RotTransform a, RotTransform b ) => new()
	{
		M00 = a.M00 * b.M00 + a.M01 * b.M10 + a.M02 * b.M20,
		M01 = a.M00 * b.M01 + a.M01 * b.M11 + a.M02 * b.M21,
		M02 = a.M00 * b.M02 + a.M01 * b.M12 + a.M02 * b.M22,
		M10 = a.M10 * b.M00 + a.M11 * b.M10 + a.M12 * b.M20,
		M11 = a.M10 * b.M01 + a.M11 * b.M11 + a.M12 * b.M21,
		M12 = a.M10 * b.M02 + a.M11 * b.M12 + a.M12 * b.M22,
		M20 = a.M20 * b.M00 + a.M21 * b.M10 + a.M22 * b.M20,
		M21 = a.M20 * b.M01 + a.M21 * b.M11 + a.M22 * b.M21,
		M22 = a.M20 * b.M02 + a.M21 * b.M12 + a.M22 * b.M22,
	};

	/// <summary>Rotation times column vector (CRotTransform::operator*(CVec3)).</summary>
	public static Vec3 operator *( RotTransform m, Vec3 v ) => new(
		m.M00 * v.X + m.M01 * v.Y + m.M02 * v.Z,
		m.M10 * v.X + m.M11 * v.Y + m.M12 * v.Z,
		m.M20 * v.X + m.M21 * v.Y + m.M22 * v.Z );

	public void RotateX( float angle )
	{
		float cosine = IdvMath.CosD( angle );
		float sine = IdvMath.SinD( angle );
		var r = new RotTransform { M00 = 1.0f, M11 = cosine, M12 = sine, M21 = -sine, M22 = cosine };
		this = r * this;
	}

	public void RotateY( float angle )
	{
		float cosine = IdvMath.CosD( angle );
		float sine = IdvMath.SinD( angle );
		var r = new RotTransform { M00 = cosine, M02 = -sine, M11 = 1.0f, M20 = sine, M22 = cosine };
		this = r * this;
	}

	public void RotateZ( float angle )
	{
		float cosine = IdvMath.CosD( angle );
		float sine = IdvMath.SinD( angle );
		var r = new RotTransform { M00 = cosine, M01 = sine, M10 = -sine, M11 = cosine, M22 = 1.0f };
		this = r * this;
	}

	public void RotateYZ( float yAngle, float zAngle )
	{
		float cosineY = IdvMath.CosD( yAngle );
		float sineY = IdvMath.SinD( yAngle );
		float cosineZ = IdvMath.CosD( zAngle );
		float sineZ = IdvMath.SinD( zAngle );
		var r = new RotTransform
		{
			M00 = cosineY * cosineZ, M01 = cosineY * sineZ, M02 = -sineY,
			M10 = -sineZ, M11 = cosineZ, M12 = 0.0f,
			M20 = sineY * cosineZ, M21 = sineY * sineZ, M22 = cosineY,
		};
		this = r * this;
	}

	public void RotateAxis( float angle, Vec3 axis )
	{
		var r = new RotTransform();
		r.RotateAxisFromIdentity( angle, axis );
		this = r * this;
	}

	public void RotateAxisFromIdentity( float angle, Vec3 axis )
	{
		float s = IdvMath.SinD( angle );
		float c = IdvMath.CosD( angle );
		float t = 1.0f - c;
		float x = axis.X, y = axis.Y, z = axis.Z;
		M00 = t * x * x + c;
		M01 = t * x * y + s * z;
		M02 = t * x * z - s * y;
		M10 = t * x * y - s * z;
		M11 = t * y * y + c;
		M12 = t * y * z + s * x;
		M20 = t * x * z + s * y;
		M21 = t * y * z - s * x;
		M22 = t * z * z + c;
	}
}

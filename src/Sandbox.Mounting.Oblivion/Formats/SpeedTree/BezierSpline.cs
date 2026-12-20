// Ported from SpeedTreeRT (IDV) as reconstructed in tes4decomp-public; see THIRD_PARTY.md
using System;
using System.Collections.Generic;
using System.Globalization;

namespace Oblivion.Formats.SpeedTree;

/// <summary>
/// CIdvBezierSpline (LibSpline): a 2D cubic Bezier curve given as text in the .spt ("BezierSpline min max variance { n
/// x y tx ty length ... }"), resampled to 500 evenly spaced points when parsed. Evaluate looks a value up, scales it into
/// [min, max] and then always adds a uniform random variance, so every evaluation of a parsed spline draws once from the
/// stream even when the variance is zero. A default-constructed spline (no points) evaluates to 0 without drawing.
/// </summary>
internal sealed class BezierSpline
{
	const int NumEvalPoints = 500;
	const float EvalPointSpacing = 1.0f / (NumEvalPoints - 1.0f);

	/// <summary>A default-constructed spline: Evaluate and ScaledVariance return 0 and draw nothing.</summary>
	public static readonly BezierSpline Empty = new();

	float _min = 0.0f, _max = 1.0f, _variance;
	readonly List<Vec2> _controlPoints = new();
	readonly List<Vec2> _controlPointTangents = new();
	readonly List<float> _controlPointTangentLengths = new();
	readonly List<Vec2> _splinePoints = new();
	Vec2[] _evenlySpacedPoints;

	/// <summary>The text the spline was parsed from.</summary>
	public string Source { get; private set; }

	/// <summary>True when the spline was resampled (it has control points) and so evaluates, drawing from the stream.</summary>
	public bool IsEvaluable => _evenlySpacedPoints is not null;

	BezierSpline() { }

	/// <summary>CIdvBezierSpline(const string&amp;): parse, then resample to 500 points.</summary>
	public static BezierSpline Parse( string text )
	{
		var spline = new BezierSpline { Source = text };
		spline.ParseText( text );
		// the C++ dereferences m_vControlPoints[0] here; a spline without points would crash, so it stays unevaluable
		if ( spline._controlPoints.Count > 0 )
			spline.CreateEvenlySpacedPoints( NumEvalPoints );
		return spline;
	}

	public float Evaluate( float percent, IdvRandom random )
	{
		float value = 0.0f;
		if ( _evenlySpacedPoints is not null )
		{
			int index = (int)(percent * (float)(NumEvalPoints - 1));
			if ( index == NumEvalPoints - 1 )
			{
				value = _evenlySpacedPoints[index].Y;
			}
			else
			{
				// out of range only for percents outside [0, 1], which the C++ would read past the table for
				index = Math.Clamp( index, 0, NumEvalPoints - 2 );
				float interpPercent = (percent - (index * EvalPointSpacing)) / EvalPointSpacing;
				value = IdvMath.Lerp( _evenlySpacedPoints[index].Y, _evenlySpacedPoints[index + 1].Y, interpPercent );
			}
			value = value * (_max - _min) + _min;
			value += random.GetUniform( -_variance, _variance );
		}
		return value;
	}

	public float ScaledVariance( float percent, IdvRandom random )
	{
		float value = 0.0f;
		if ( _evenlySpacedPoints is not null )
		{
			int closest = Math.Clamp( (int)(percent * (float)(NumEvalPoints - 1) + 0.5f), 0, NumEvalPoints - 1 );
			value = _evenlySpacedPoints[closest].Y;
			value = random.GetUniform( -_variance * value, _variance * value );
		}
		return value;
	}

	void ParseText( string text )
	{
		int position = 0;
		string token = NextToken( text, ref position );
		if ( token != "BezierSpline" )
			return;

		_min = (float)Atof( NextToken( text, ref position ) );
		_max = (float)Atof( NextToken( text, ref position ) );
		_variance = (float)Atof( NextToken( text, ref position ) );

		token = NextToken( text, ref position );
		if ( token.Length == 0 || token[0] != '{' )
			return;

		int numControlPoints = Atoi( NextToken( text, ref position ) );
		for ( int i = 0; i < numControlPoints; ++i )
		{
			var point = new Vec2( (float)Atof( NextToken( text, ref position ) ), (float)Atof( NextToken( text, ref position ) ) );
			var tangent = new Vec2( (float)Atof( NextToken( text, ref position ) ), (float)Atof( NextToken( text, ref position ) ) );
			float tangentLength = (float)Atof( NextToken( text, ref position ) );
			AddControlPoint( point, tangent, tangentLength );
		}
		// the last token should be '}', but it is ignored
	}

	void AddControlPoint( Vec2 point, Vec2 tangent, float tangentLength )
	{
		tangent.Normalize();
		if ( _controlPoints.Count > 0 )
		{
			int last = _controlPoints.Count - 1;
			_splinePoints.Add( _controlPoints[last] + (_controlPointTangents[last] * _controlPointTangentLengths[last]) );
			_splinePoints.Add( point - (tangent * tangentLength) );
		}
		_controlPoints.Add( point );
		_splinePoints.Add( point );
		_controlPointTangents.Add( tangent );
		_controlPointTangentLengths.Add( tangentLength );
	}

	void CreateEvenlySpacedPoints( int numPoints )
	{
		var rawPoints = new Vec2[numPoints];
		for ( int i = 0; i < numPoints; ++i )
			rawPoints[i] = EvaluateRawPoint( (float)i / (float)numPoints );

		_evenlySpacedPoints = new Vec2[numPoints];
		int index = 0;
		_evenlySpacedPoints[0] = _controlPoints[0];
		for ( int i = 1; i < numPoints - 1; ++i )
		{
			float percent = (float)i / (float)numPoints;
			for ( int j = index; j < numPoints - 1; ++j )
			{
				if ( percent >= rawPoints[j].X && percent < rawPoints[j + 1].X )
				{
					index = j;
					break;
				}
			}
			var output = new Vec2( percent, 0.0f );
			percent = (percent - rawPoints[index].X) / (rawPoints[index + 1].X - rawPoints[index].X);
			output.Y = IdvMath.Lerp( rawPoints[index].Y, rawPoints[index + 1].Y, percent );
			_evenlySpacedPoints[i] = output;
		}
		_evenlySpacedPoints[numPoints - 1] = _controlPoints[^1];
	}

	Vec2 EvaluateRawPoint( float percent )
	{
		var value = new Vec2( 0.0f, 0.0f );
		int size = _controlPoints.Count;
		if ( size > 1 )
		{
			percent = MathF.Max( 0.0f, percent );
			percent = MathF.Min( 1.0f, percent );
			percent *= size - 1;
			float fraction = percent - (float)(int)percent;
			bool determined = false;
			for ( int i = 0; i < size && !determined; ++i )
			{
				if ( i == size - 1 )
				{
					value = _controlPoints[i];
					determined = true;
				}
				else if ( percent >= (float)i && percent < (float)(i + 1) )
				{
					value = SplineInterpolate( _splinePoints[i * 3], _splinePoints[i * 3 + 1], _splinePoints[i * 3 + 2], _splinePoints[i * 3 + 3], fraction );
					determined = true;
				}
			}
		}
		return value;
	}

	static Vec2 SplineInterpolate( Vec2 v1, Vec2 v2, Vec2 v3, Vec2 v4, float x )
	{
		float c12x = IdvMath.Lerp( v1.X, v2.X, x ), c12y = IdvMath.Lerp( v1.Y, v2.Y, x );
		float c23x = IdvMath.Lerp( v2.X, v3.X, x ), c23y = IdvMath.Lerp( v2.Y, v3.Y, x );
		float c34x = IdvMath.Lerp( v3.X, v4.X, x ), c34y = IdvMath.Lerp( v3.Y, v4.Y, x );
		float c1223x = IdvMath.Lerp( c12x, c23x, x ), c1223y = IdvMath.Lerp( c12y, c23y, x );
		float c2334x = IdvMath.Lerp( c23x, c34x, x ), c2334y = IdvMath.Lerp( c23y, c34y, x );
		return new Vec2( IdvMath.Lerp( c1223x, c2334x, x ), IdvMath.Lerp( c1223y, c2334y, x ) );
	}

	/// <summary>NextToken: skip whitespace, then the next run of non-whitespace (sscanf "%s").</summary>
	static string NextToken( string text, ref int position )
	{
		while ( position < text.Length && IsSpace( text[position] ) )
			position++;
		int start = position;
		while ( position < text.Length && !IsSpace( text[position] ) )
			position++;
		return text.Substring( start, position - start );
	}

	static bool IsSpace( char c ) => c is ' ' or '\t' or '\n' or '\v' or '\f' or '\r';

	/// <summary>atof: the longest leading prefix that parses as a number, else 0.</summary>
	static double Atof( string token )
	{
		for ( int length = token.Length; length > 0; length-- )
		{
			if ( double.TryParse( token.AsSpan( 0, length ), NumberStyles.Float, CultureInfo.InvariantCulture, out double value ) )
				return value;
		}
		return 0.0;
	}

	/// <summary>atoi: the longest leading prefix that parses as an integer, else 0.</summary>
	static int Atoi( string token )
	{
		for ( int length = token.Length; length > 0; length-- )
		{
			if ( int.TryParse( token.AsSpan( 0, length ), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int value ) )
				return value;
		}
		return 0;
	}
}

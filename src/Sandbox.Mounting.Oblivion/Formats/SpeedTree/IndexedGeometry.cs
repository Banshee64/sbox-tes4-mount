// Ported from SpeedTreeRT (IDV) as reconstructed in tes4decomp-public; see THIRD_PARTY.md
using System;
using System.Collections.Generic;
using System.IO;

namespace Oblivion.Formats.SpeedTree;

/// <summary>
/// CIndexedGeometry: the vertex tables and per-LOD triangle strips of the branches (and, separately, the fronds). Vertex
/// attributes are appended through Add* calls, except texture coordinates, which are written at the vertex counter (the frond
/// engine revisits them), and normals, which the branch engine appends in a second pass. Counters are 16-bit as in the C++.
/// </summary>
internal sealed class IndexedGeometry
{
	readonly bool _retainTexCoords;
	readonly bool _textureFlip;
	readonly int _windStart, _windSpan;

	public bool VertexWeighting { get; }

	public readonly List<float> Coords = new();
	public readonly List<float> Normals = new();
	public readonly List<float> Tangents = new();
	public readonly List<float> Binormals = new();
	public readonly List<float> TexCoords0 = new();
	public readonly List<uint> Colors = new();
	public readonly List<float> WindWeights = new();
	public readonly List<byte> WindMatrixIndices = new();
	readonly List<byte> _texIndices0 = new();
	readonly List<float> _origTexCoords0 = new();

	// per LOD: the strips (null where DeleteLodStrip freed one) and their lengths
	List<List<ushort[]>> _strips = new();
	List<List<int>> _stripLengths = new();

	public ushort VertexCounter;
	ushort _stripCounter;

	public float TrunkWidth { get; private set; }
	public float TrunkLength { get; private set; }

	public IndexedGeometry( bool vertexWeighting, int windStart, int windSpan, bool textureFlip, bool retainTexCoords = false )
	{
		VertexWeighting = vertexWeighting;
		_windStart = windStart;
		_windSpan = windSpan;
		_textureFlip = textureFlip;
		_retainTexCoords = retainTexCoords;
	}

	public int NumLodLevels => _strips.Count;
	public ushort VertexCount => (ushort)(Coords.Count / 3);
	public int GetNumStrips( int lod ) => lod > -1 ? _strips[lod].Count : 0;
	public ushort[] GetStrip( int lod, int strip ) => _strips[lod][strip];
	public int GetStripLength( int lod, int strip ) => _stripLengths[lod][strip];

	public void SetTrunkDimensions( float diameter, float firstBranchHeight )
	{
		TrunkWidth = diameter;
		TrunkLength = firstBranchHeight;
	}

	public void SetNumLodLevels( int levels )
	{
		_strips = new List<List<ushort[]>>( levels );
		_stripLengths = new List<List<int>>( levels );
		for ( int i = 0; i < levels; i++ )
		{
			_strips.Add( new List<ushort[]>() );
			_stripLengths.Add( new List<int>() );
		}
	}

	public void ResetStripCounter( int lod ) => _stripCounter = 0;
	public void AdvanceStripCounter() => _stripCounter++;

	/// <summary>AddStrip: store at the strip counter, resizing the LOD's list to counter + 1 (which also truncates it).</summary>
	public void AddStrip( int lod, ushort[] strip, int length )
	{
		Resize( _strips[lod], _stripCounter + 1, null );
		Resize( _stripLengths[lod], _stripCounter + 1, 0 );
		_strips[lod][_stripCounter] = strip;
		_stripLengths[lod][_stripCounter] = length;
	}

	static void Resize<T>( List<T> list, int count, T fill )
	{
		if ( list.Count > count )
			list.RemoveRange( count, list.Count - count );
		while ( list.Count < count )
			list.Add( fill );
	}

	/// <summary>DeleteLodStrip: frees the strips of a LOD but keeps their slots and lengths.</summary>
	public void DeleteLodStrip( int lod )
	{
		for ( int i = 0; i < _strips[lod].Count; ++i )
			_strips[lod][i] = null;
	}

	public void AddVertexCoord( Vec3 coord )
	{
		Coords.Add( coord.X );
		Coords.Add( coord.Y );
		Coords.Add( coord.Z );
	}

	public void AddVertexNormal( Vec3 normal )
	{
		Normals.Add( normal.X );
		Normals.Add( normal.Y );
		Normals.Add( normal.Z );
	}

	public void AddVertexTangent( Vec3 tangent )
	{
		Tangents.Add( tangent.X );
		Tangents.Add( tangent.Y );
		Tangents.Add( tangent.Z );
	}

	public void AddVertexBinormal( Vec3 binormal )
	{
		Binormals.Add( binormal.X );
		Binormals.Add( binormal.Y );
		Binormals.Add( binormal.Z );
	}

	/// <summary>AddVertexColor: four floats packed as ColorFloatsToLong (r | g &lt;&lt; 8 | b &lt;&lt; 16 | 0xff000000).</summary>
	public void AddVertexColor( float r, float g, float b ) => Colors.Add( ColorFloatsToLong( r, g, b ) );

	public static uint ColorFloatsToLong( float r, float g, float b ) => unchecked(
		(uint)((int)(r * 255.0f) << 0) + (uint)((int)(g * 255.0f) << 8) + (uint)((int)(b * 255.0f) << 16) + 0xff000000u );

	/// <summary>AddVertexTexCoord0: written at the vertex counter, growing the table when the counter is at its end.</summary>
	public void AddVertexTexCoord0( float s, float t, int index = -1 )
	{
		int counter = VertexCounter;
		if ( counter == TexCoords0.Count / 2 )
		{
			TexCoords0.Add( 0.0f );
			TexCoords0.Add( 0.0f );
			if ( index > -1 && _retainTexCoords )
			{
				_texIndices0.Add( 0 );
				_origTexCoords0.Add( 0.0f );
				_origTexCoords0.Add( 0.0f );
			}
		}
		if ( index > -1 && _retainTexCoords )
		{
			_texIndices0[counter] = (byte)index;
			_origTexCoords0[counter * 2] = s;
			_origTexCoords0[counter * 2 + 1] = t;
		}
		TexCoords0[counter * 2] = s;
		TexCoords0[counter * 2 + 1] = _textureFlip ? -t : t;
	}

	/// <summary>AddVertexWind: the stored weight is 1 - weight; the group is folded into [start, start + span).</summary>
	public void AddVertexWind( float windWeight, byte windMatrixIndex )
	{
		windWeight = 1.0f - windWeight;
		windMatrixIndex = (byte)(_windStart + (uint)windMatrixIndex % (uint)_windSpan);
		WindWeights.Add( windWeight );
		WindMatrixIndices.Add( windMatrixIndex );
	}

	public Vec3 GetVertexCoord( int index ) => new( Coords[index * 3], Coords[index * 3 + 1], Coords[index * 3 + 2] );
	public float GetTexCoordS( int index ) => TexCoords0[index * 2];

	/// <summary>ChangeTexCoord: remap a retained frond texture coordinate into a composite map rectangle.</summary>
	public void ChangeTexCoord( byte changedMapIndex, float[] newTexCoords )
	{
		int counter = VertexCounter;
		if ( changedMapIndex == _texIndices0[counter] )
		{
			float s = IdvMath.Lerp( newTexCoords[2], newTexCoords[0], _origTexCoords0[counter * 2] );
			float t = IdvMath.Lerp( newTexCoords[5], newTexCoords[1], _origTexCoords0[counter * 2 + 1] );
			if ( _textureFlip )
				t = -t;
			AddVertexTexCoord0( s, t );
		}
	}

	/// <summary>
	/// CombineStrips: join each LOD's strips into one with degenerate bridges (the last index of a strip, then the first of
	/// the next; with face-order toggling an odd-length strip repeats its last index twice).
	/// </summary>
	public void CombineStrips( bool toggleFaceOrdering )
	{
		if ( VertexCount == 0 )
			return;

		int levels = NumLodLevels;
		var compositeStrips = new List<List<ushort[]>>( levels );
		var compositeLengths = new List<List<int>>( levels );
		for ( int lod = 0; lod < levels; ++lod )
		{
			var strips = _strips[lod];
			var lengths = _stripLengths[lod];
			int numStrips = strips.Count;
			for ( int i = 0; i < numStrips; i++ )
			{
				if ( strips[i] is null && lengths[i] > 0 )
					throw new InvalidDataException( "SpeedTree: a freed branch strip survived the LOD rebuild" );
			}

			int compositeLength = 0;
			for ( int i = 0; i < numStrips; ++i )
				compositeLength += lengths[i];

			if ( compositeLength > 0 )
			{
				if ( toggleFaceOrdering )
				{
					for ( int i = 0; i < numStrips - 1; ++i )
						compositeLength += lengths[i] % 2 == 0 ? 2 : 3;
				}
				else
				{
					compositeLength += 2 * Math.Max( numStrips - 1, 0 );
				}

				var composite = new ushort[compositeLength];
				int pointer = 0;
				for ( int i = 0; i < numStrips; ++i )
				{
					int length = lengths[i];
					Array.Copy( strips[i] ?? [], 0, composite, pointer, length );
					pointer += length;
					if ( i < numStrips - 1 )
					{
						ushort last = strips[i][length - 1];
						composite[pointer++] = last;
						if ( toggleFaceOrdering && length % 2 != 0 )
							composite[pointer++] = last;
						composite[pointer++] = strips[i + 1][0];
					}
				}
				compositeStrips.Add( new List<ushort[]> { composite } );
				compositeLengths.Add( new List<int> { compositeLength } );
			}
			else
			{
				compositeStrips.Add( new List<ushort[]>() );
				compositeLengths.Add( new List<int>() );
			}
		}
		_strips = compositeStrips;
		_stripLengths = compositeLengths;
	}
}

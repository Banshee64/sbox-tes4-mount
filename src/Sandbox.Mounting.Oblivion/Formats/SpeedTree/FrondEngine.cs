// Ported from SpeedTreeRT (IDV) as reconstructed in tes4decomp-public; see THIRD_PARTY.md
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Oblivion.Formats.SpeedTree;

/// <summary>SFrondTexture: one frond map.</summary>
internal sealed class SptFrondTexture
{
	public string Filename = "";
	public float AspectRatio = 0.5f;
	public float SizeScale = 1.0f;
	public float MinAngleOffset;
	public float MaxAngleOffset;
}

/// <summary>The frond parameters of an .spt (the parsed half of CFrondEngine).</summary>
internal sealed class SptFrondInfo
{
	public const int TypeBlades = 0, TypeExtrusion = 1;

	public int Level = 1;
	public int Type = TypeExtrusion;
	public int NumBlades = 2;
	public BezierSpline Profile = BezierSpline.Parse( "BezierSpline 0.0 1.0 0.0 { 3 0 0.00138887 0.337009 0.941501 0.132767 0.493215 0.998903 1 0.00102074 0.23702 1 -6.24607e-008 0.307222 -0.951638 0.126974 }" );
	public int ProfileSegments = 4;
	public bool Enabled;
	public List<SptFrondTexture> Textures = new();
	public int NumLodLevels = 4;
	public float MaxSurfaceAreaPercent = 1.0f;
	public float MinSurfaceAreaPercent = 0.0f;
	public float ReductionFuzziness = 0.0f;
	public float LargeRetentionPercent = 0.05f;
	public int MinLengthSegments = 2;
	public int MinCrossSegments = 1;

	/// <summary>CFrondEngine::Parse.</summary>
	public void Parse( SptReader reader )
	{
		int token = reader.ParseToken();
		do
		{
			switch ( token )
			{
				case SptToken.FrondLevel: Level = reader.ParseInt(); break;
				case SptToken.FrondType: Type = reader.ParseInt(); break;
				case SptToken.FrondNumBlades: NumBlades = reader.ParseInt(); break;
				case SptToken.FrondProfile: Profile = reader.ParseSpline(); break;
				case SptToken.FrondProfileSegments: ProfileSegments = reader.ParseInt(); break;
				case SptToken.FrondEnabled: Enabled = reader.ParseBool(); break;
				case SptToken.FrondNumLodLevels: NumLodLevels = reader.ParseInt(); break;
				case SptToken.FrondMaxSurfaceAreaPercent: MaxSurfaceAreaPercent = reader.ParseFloat(); break;
				case SptToken.FrondMinSurfaceAreaPercent: MinSurfaceAreaPercent = reader.ParseFloat(); break;
				case SptToken.FrondReductionFuzziness: ReductionFuzziness = reader.ParseFloat(); break;
				case SptToken.FrondLargeFrondPercent: LargeRetentionPercent = reader.ParseFloat(); break;
				case SptToken.FrondMinLengthSegments: MinLengthSegments = reader.ParseInt(); break;
				case SptToken.FrondMinCrossSegments: MinCrossSegments = reader.ParseInt(); break;
				case SptToken.FrondNumTextures:
				{
					Textures = new List<SptFrondTexture>();
					int count = reader.ParseInt();
					for ( int i = 0; i < count; ++i )
					{
						var frond = new SptFrondTexture();
						reader.ParseToken(); // File_BeginFrondTexture
						int textureToken = reader.ParseToken();
						do
						{
							switch ( textureToken )
							{
								case SptToken.FrondTextureFilename: frond.Filename = SptReader.NoPath( reader.ParseString() ); break;
								case SptToken.FrondTextureAspectRatio: frond.AspectRatio = reader.ParseFloat(); break;
								case SptToken.FrondTextureSizeScale: frond.SizeScale = reader.ParseFloat(); break;
								case SptToken.FrondTextureMinAngleOffset: frond.MinAngleOffset = reader.ParseFloat(); break;
								case SptToken.FrondTextureMaxAngleOffset: frond.MaxAngleOffset = reader.ParseFloat(); break;
								default: throw new InvalidDataException( $"SpeedTree: malformed frond texture information (token {textureToken})" );
							}
							textureToken = reader.ParseToken();
						} while ( textureToken != SptToken.EndFrondTexture );
						Textures.Add( frond );
					}
					break;
				}
				default: throw new InvalidDataException( $"SpeedTree: malformed frond info (token {token})" );
			}
			token = reader.ParseToken();
		} while ( token != SptToken.EndFrondInfo );
	}
}

/// <summary>
/// CFrondEngine's compute half: frond-level branches leave "guides" (center lines) instead of geometry; after the branches
/// these are sorted into LODs by surface area and turned into blades (crossed quads) or extrusions (a profile swept along
/// the guide). Oblivion computes fronds but never draws them; the guide setup still draws from the random stream while the
/// branches grow, so it has to run for the branches and leaves to come out right.
/// </summary>
internal sealed class FrondEngine
{
	const float RepeatPreventionFactor = 0.999f;
	const float StabilityThreshold = 0.1f;

	sealed class FrondVertex
	{
		public Vec3 Pos;
		public RotTransform Trans;
		public float CrossSectionWeight;
		public int WindGroup;
	}

	sealed class FrondGuide
	{
		public List<FrondVertex> Vertices = new();
		public float Length;
		public float Radius;
		public byte FrondMapIndex;
		public float OffsetAngle;
		public float SurfaceArea;
		public float FuzzySurfaceArea;
		public int VertexStartIndex;
		public int VerticesPerGuideVertex;

		public FrondGuide Clone() => (FrondGuide)MemberwiseClone();
	}

	readonly SptFrondInfo _info;
	readonly List<FrondGuide> _guides = new();
	readonly List<List<FrondGuide>> _guideLods = new();
	IndexedGeometry _geometry;

	public FrondEngine( SptFrondInfo info ) { _info = info; }

	public bool Enabled => _info.Enabled;
	public int Level => _info.Level;

	public void StartGuide() => _guides.Add( new FrondGuide() );

	public void AddGuideVertex( Vec3 pos, RotTransform trans, float crossSectionWeight, int windGroup ) =>
		_guides[^1].Vertices.Add( new FrondVertex { Pos = pos, Trans = trans, CrossSectionWeight = crossSectionWeight, WindGroup = windGroup } );

	/// <summary>CFrondEngine::EndGuide: length, frond map (random), radius and offset angle (random) of the finished guide.</summary>
	public void EndGuide( float lodSizeScalar, IdvRandom random )
	{
		var guide = _guides[^1];
		int i;
		for ( i = 0; i < guide.Vertices.Count - 1; ++i )
			guide.Length += guide.Vertices[i].Pos.Distance( guide.Vertices[i + 1].Pos );

		var textures = _info.Textures;
		if ( textures.Count == 0 )
		{
			// the C++ writes m_vGuides[i] (i = the guide's last vertex index): a map index of 0 into some guide, harmless
			// since every map index is 0 without textures
			if ( i < _guides.Count )
				_guides[i].FrondMapIndex = 0;
			guide.Radius = guide.Length * 0.5f;
			guide.OffsetAngle = 0.0f;
		}
		else
		{
			guide.FrondMapIndex = (byte)((uint)random.GetUniform( 0.0f, 100000.0f ) % (uint)textures.Count);
			guide.Radius = guide.Length * textures[guide.FrondMapIndex].AspectRatio * 0.5f;
			guide.Radius *= textures[guide.FrondMapIndex].SizeScale;
			guide.OffsetAngle = random.GetUniform( textures[guide.FrondMapIndex].MinAngleOffset, textures[guide.FrondMapIndex].MaxAngleOffset );
			if ( _guides.Count % 2 == 1 )
				guide.OffsetAngle *= -1.0f;
		}
		guide.SurfaceArea = guide.Length * lodSizeScalar;
	}

	/// <summary>CFrondEngine::Compute.</summary>
	public void Compute( IndexedGeometry geometry, IdvRandom random )
	{
		_geometry = geometry;
		BuildGuideLods( random );

		int vertices = 0;
		var top = _guideLods.Count > 0 ? _guideLods[0] : new List<FrondGuide>();
		foreach ( var guide in top )
		{
			vertices += _info.Type switch
			{
				SptFrondInfo.TypeBlades => guide.Vertices.Count * 2 * _info.NumBlades,
				SptFrondInfo.TypeExtrusion => guide.Vertices.Count * ((_info.ProfileSegments * 2) - 1),
				_ => throw new InvalidDataException( "SpeedTree: default reached in CFrondEngine::Compute()" ),
			};
		}
		if ( vertices > ushort.MaxValue )
			throw new InvalidDataException( $"SpeedTree: frond vertices exceed {ushort.MaxValue}" );

		geometry.SetNumLodLevels( _info.NumLodLevels );
		switch ( _info.Type )
		{
			case SptFrondInfo.TypeBlades:
				foreach ( var guide in top )
					BuildBladeVertices( guide );
				for ( int m = 0; m < _guideLods.Count; ++m )
				{
					geometry.ResetStripCounter( m );
					for ( int k = 0; k < _guideLods[m].Count; ++k )
						ComputeBlade( m, top[k].VertexStartIndex, _guideLods[m][k] );
				}
				break;
			case SptFrondInfo.TypeExtrusion:
				foreach ( var guide in top )
					BuildExtrusionVertices( guide );
				for ( int l = 0; l < _guideLods.Count; ++l )
				{
					geometry.ResetStripCounter( l );
					for ( int k = 0; k < _guideLods[l].Count; ++k )
					{
						_guideLods[l][k].VerticesPerGuideVertex = top[k].VerticesPerGuideVertex;
						ComputeExtrusion( l, top[k].VertexStartIndex, _guideLods[l][k] );
					}
				}
				break;
			default:
				throw new InvalidDataException( "SpeedTree: default reached in CFrondEngine::Compute()" );
		}
	}

	void BuildBladeVertices( FrondGuide guide )
	{
		var geometry = _geometry;
		float angleBetween = 180.0f / _info.NumBlades;
		guide.VertexStartIndex = geometry.VertexCounter;
		guide.VerticesPerGuideVertex = 2;
		int size = guide.Vertices.Count;
		for ( int k = 0; k < _info.NumBlades; ++k )
		{
			int localStart = geometry.VertexCounter;
			var rightDirections = new List<Vec3>();
			for ( int i = 0; i < size; ++i )
			{
				var trans = i < size - 1 ? guide.Vertices[i].Trans : guide.Vertices[i - 1].Trans;
				trans.RotateX( angleBetween * k + guide.OffsetAngle );

				var rightDir = new Vec3( 0.0f, 1.0f, 0.0f ) * trans;
				rightDirections.Add( rightDir );

				var normal = i == 0 ? guide.Vertices[i + 1].Pos - guide.Vertices[0].Pos : guide.Vertices[i].Pos - guide.Vertices[0].Pos;
				normal.Normalize();

				Vec3 right, left;
				var pos = guide.Vertices[i].Pos;
				if ( i == size - 1 && size > 0 )
				{
					right = pos + rightDirections[i - 1] * guide.Radius;
					left = pos - rightDirections[i - 1] * guide.Radius;
				}
				else if ( i > 0 && i < size - 1 )
				{
					var temp = pos + rightDirections[i - 1] * guide.Radius;
					right = pos + rightDir * guide.Radius;
					right = (right + temp) * 0.5f;
					temp = pos - rightDirections[i - 1] * guide.Radius;
					left = pos - rightDir * guide.Radius;
					left = (left + temp) * 0.5f;
				}
				else
				{
					right = pos + rightDir * guide.Radius;
					left = pos - rightDir * guide.Radius;
				}

				float lengthPercent = (float)i / (size - 1.0f);
				AddBladeVertex( right, 1.0f, lengthPercent, guide, normal, rightDir, i );
				AddBladeVertex( left, 0.0f, lengthPercent, guide, normal, rightDir, i );
			}

			// lengths for the "unpinched" t coordinates
			float rightLength = 0.0f, leftLength = 0.0f;
			var rightLengths = new List<float>();
			var leftLengths = new List<float>();
			for ( int i = 0; i < size - 1; ++i )
			{
				rightLength += geometry.GetVertexCoord( i * 2 + 0 + guide.VertexStartIndex ).Distance( geometry.GetVertexCoord( i * 2 + 2 + guide.VertexStartIndex ) );
				rightLengths.Add( rightLength );
				leftLength += geometry.GetVertexCoord( i * 2 + 1 + guide.VertexStartIndex ).Distance( geometry.GetVertexCoord( i * 2 + 3 + guide.VertexStartIndex ) );
				leftLengths.Add( leftLength );
			}

			// the C++ reads from the guide's start (not this blade's), as here
			geometry.VertexCounter = (ushort)(localStart + 2);
			for ( int i = 1; i < size - 1; ++i )
			{
				float s = geometry.GetTexCoordS( i * 2 + 0 + guide.VertexStartIndex );
				geometry.AddVertexTexCoord0( s, RepeatPreventionFactor * (rightLengths[i - 1] / rightLength ), guide.FrondMapIndex );
				geometry.VertexCounter++;
				s = geometry.GetTexCoordS( i * 2 + 1 + guide.VertexStartIndex );
				geometry.AddVertexTexCoord0( s, RepeatPreventionFactor * (leftLengths[i - 1] / leftLength), guide.FrondMapIndex );
				geometry.VertexCounter++;
			}
			geometry.VertexCounter++;
			geometry.VertexCounter++;
		}
	}

	void AddBladeVertex( Vec3 position, float s, float t, FrondGuide guide, Vec3 normal, Vec3 rightDir, int i )
	{
		var geometry = _geometry;
		geometry.AddVertexCoord( position );
		geometry.AddVertexTexCoord0( s, t, guide.FrondMapIndex );
		// not in the 1.6.0 SDK: frond vertices always get white, a normal and tangent space
		geometry.AddVertexColor( 1.0f, 1.0f, 1.0f );
		geometry.AddVertexNormal( normal );
		geometry.AddVertexTangent( rightDir );
		var binormal = rightDir * normal;
		if ( binormal.Magnitude() < StabilityThreshold )
			binormal = normal;
		else
			binormal.Normalize();
		geometry.AddVertexBinormal( binormal );
		if ( geometry.VertexWeighting )
			geometry.AddVertexWind( guide.Vertices[i].CrossSectionWeight, (byte)guide.Vertices[i].WindGroup );
		geometry.VertexCounter++;
	}

	void ComputeBlade( int lod, int start, FrondGuide guide )
	{
		int count = guide.Vertices.Count;
		for ( int k = 0; k < _info.NumBlades; ++k )
		{
			ushort indexCount = (ushort)(count * 2);
			var strip = new ushort[indexCount];
			int vertexIndex = 0;
			for ( int i = 0; i < count * 2; ++i )
				strip[vertexIndex++] = (ushort)(start + (k * 2 * count) + i);
			_geometry.AddStrip( lod, strip, indexCount );
			_geometry.AdvanceStripCounter();
		}
	}

	void BuildExtrusionVertices( FrondGuide guide )
	{
		var geometry = _geometry;
		var profile = new List<Vec3>();
		var normals = new List<Vec3>();
		BuildProfileVectors( guide, profile, normals );

		guide.VerticesPerGuideVertex = profile.Count;
		guide.VertexStartIndex = geometry.VertexCounter;
		int size = guide.Vertices.Count;
		int perGuide = guide.VerticesPerGuideVertex;

		for ( int i = 0; i < size; ++i )
		{
			float t = (float)i / (size - 1.0f);
			for ( int j = 0; j < perGuide; ++j )
			{
				float s = j / (perGuide - 1.0f);
				var trans = guide.Vertices[i].Trans;
				var previousTrans = i != 0 ? guide.Vertices[i - 1].Trans : trans;
				trans.RotateX( guide.OffsetAngle );
				previousTrans.RotateX( guide.OffsetAngle );
				Vec3 pos1 = profile[j] * trans, pos2 = profile[j] * previousTrans;
				var pos = guide.Vertices[i].Pos + ((pos1 + pos2) * 0.5f);
				var tangent = pos1 + pos2;
				tangent.Normalize();
				geometry.AddVertexCoord( pos );
				geometry.AddVertexTexCoord0( s, t, guide.FrondMapIndex );

				Vec3 normal1 = normals[j] * trans, normal2 = normals[j] * previousTrans;
				var normal = (normal1 + normal2) * 0.5f;
				normal.Normalize();
				geometry.AddVertexColor( 1.0f, 1.0f, 1.0f );
				geometry.AddVertexNormal( normal );
				geometry.AddVertexTangent( tangent );
				var binormal = normal * tangent;
				binormal.Normalize();
				geometry.AddVertexBinormal( binormal );
				if ( geometry.VertexWeighting )
					geometry.AddVertexWind( guide.Vertices[i].CrossSectionWeight, (byte)guide.Vertices[i].WindGroup );
				geometry.VertexCounter++;
			}
		}

		var lengths = new List<float>();
		var runningLengths = new List<List<float>>();
		for ( int i = 0; i < perGuide; ++i )
		{
			float length = 0.0f;
			var running = new List<float> { 0.0f };
			for ( int j = 1; j < size; ++j )
			{
				int thisIndex = guide.VertexStartIndex + (j * perGuide) + i;
				int prevIndex = guide.VertexStartIndex + ((j - 1) * perGuide) + i;
				length += geometry.GetVertexCoord( thisIndex ).Distance( geometry.GetVertexCoord( prevIndex ) );
				running.Add( length );
			}
			runningLengths.Add( running );
			lengths.Add( length );
		}

		for ( int i = 0; i < perGuide; ++i )
		{
			for ( int j = 1; j < size; ++j )
			{
				ushort thisIndex = (ushort)(guide.VertexStartIndex + (j * perGuide) + i);
				geometry.VertexCounter = thisIndex;
				float s = geometry.GetTexCoordS( thisIndex );
				geometry.AddVertexTexCoord0( s, RepeatPreventionFactor * (runningLengths[i][j] / lengths[i]), guide.FrondMapIndex );
				geometry.VertexCounter++;
			}
		}
	}

	void ComputeExtrusion( int lod, int start, FrondGuide guide )
	{
		float lodPercent = _info.NumLodLevels == 1 ? 1.0f : 1.0f - (lod / (_info.NumLodLevels - 1.0f));
		int size = guide.Vertices.Count;
		int perGuide = guide.VerticesPerGuideVertex;
		int numLengthVertices = (int)IdvMath.Lerp( (float)(_info.MinLengthSegments + 1), (float)size, lodPercent );
		float lengthStep = size / (float)(numLengthVertices - 1);
		int numCrossVertices = (int)IdvMath.Lerp( (float)((_info.MinCrossSegments * 2) + 1), (float)perGuide, lodPercent );
		float crossStep = perGuide / (float)(numCrossVertices - 1);

		int segments = numLengthVertices - 1;
		int indexCount = (segments * (numCrossVertices * 2 + 1)) - 1;
		var strip = new ushort[Math.Max( indexCount, 0 )];
		int vertexIndex = 0;
		for ( int i = 0; i < numLengthVertices - 1; ++i )
		{
			int thisLengthIndex = (int)(i * lengthStep);
			int nextLengthIndex = (int)((i + 1) * lengthStep);
			if ( i == numLengthVertices - 2 || nextLengthIndex > size - 1 )
				nextLengthIndex = size - 1;
			int skipFactor = nextLengthIndex - thisLengthIndex;
			int nBase = thisLengthIndex * perGuide;
			for ( int n = 0; n < numCrossVertices; ++n )
			{
				int j = i % 2 == 0 ? n : numCrossVertices - 1 - n;
				uint thisCrossVertex = (uint)(j * crossStep);
				if ( j == numCrossVertices - 1 )
					thisCrossVertex = (uint)(perGuide - 1);
				if ( thisCrossVertex > perGuide - 1 )
					thisCrossVertex = (uint)(perGuide - 1);
				strip[vertexIndex++] = (ushort)(start + nBase + thisCrossVertex);
				strip[vertexIndex++] = (ushort)(start + nBase + thisCrossVertex + (skipFactor * perGuide));
			}
			// repeat this vertex so the segments of one frond join
			if ( i < numLengthVertices - 2 )
			{
				strip[vertexIndex] = strip[vertexIndex - 1];
				++vertexIndex;
			}
		}
		_geometry.AddStrip( lod, strip, (ushort)indexCount );
		_geometry.AdvanceStripCounter();
	}

	void BuildProfileVectors( FrondGuide guide, List<Vec3> profile, List<Vec3> normals )
	{
		// the C++ evaluates the profile spline through its own static CIdvRandom; with the stock profile (variance 0) the
		// draws change nothing, but they still advance the shared stream
		var random = _random;
		float adjust = _info.Profile.Evaluate( 0.0f, random ) * guide.Radius;
		int segments = _info.ProfileSegments;
		for ( int i = 0; i < segments; ++i )
		{
			float percent = 1.0f - (i / (segments - 1.0f));
			var vertex = new Vec3( 0.0f, -percent * guide.Radius, (_info.Profile.Evaluate( percent, random ) * guide.Radius) - adjust );
			profile.Add( vertex );
		}
		for ( int j = segments - 2; j >= 0; --j )
		{
			var vertex = profile[j];
			vertex.Y *= -1.0f;
			profile.Add( vertex );
		}

		for ( int i = 0; i < profile.Count; ++i )
		{
			float angle;
			if ( i == segments - 1 )
			{
				angle = IdvMath.HalfPi;
			}
			else if ( i == 0 )
			{
				float nextAngle = MathF.Atan2( profile[i + 1].Z - profile[i].Z, profile[i + 1].Y - profile[i].Y );
				angle = nextAngle + IdvMath.HalfPi;
			}
			else if ( i == profile.Count - 1 )
			{
				float previousAngle = MathF.Atan2( profile[i].Z - profile[i - 1].Z, profile[i].Y - profile[i - 1].Y );
				angle = previousAngle + IdvMath.HalfPi;
			}
			else
			{
				float nextAngle = MathF.Atan2( profile[i + 1].Z - profile[i].Z, profile[i + 1].Y - profile[i].Y );
				float previousAngle = MathF.Atan2( profile[i].Z - profile[i - 1].Z, profile[i].Y - profile[i - 1].Y );
				angle = (0.5f * (previousAngle + nextAngle)) + IdvMath.HalfPi;
			}
			var normal = new Vec3( 0.0f, MathF.Cos( angle ), MathF.Sin( angle ) );
			normal.Normalize();
			normals.Add( normal );
		}
	}

	IdvRandom _random;

	/// <summary>CFrondEngine::BuildGuideLods: like the branch LODs, by surface area (frond fuzziness uses the squared largest area).</summary>
	void BuildGuideLods( IdvRandom random )
	{
		_random = random;
		float totalArea = 0.0f;
		float largestArea = 0.0f;
		for ( int i = 0; i < _guides.Count; ++i )
		{
			totalArea += _guides[i].SurfaceArea;
			if ( _guides[i].SurfaceArea > largestArea )
				largestArea = _guides[i].SurfaceArea;
		}

		float squaredArea = largestArea * largestArea;
		float savePercent = 1.0f - _info.LargeRetentionPercent;
		var saved = new List<FrondGuide>();
		for ( int i = 0; i < _guides.Count; ++i )
		{
			float area = _guides[i].SurfaceArea;
			if ( area > largestArea * savePercent )
			{
				saved.Add( _guides[i] );
				_guides.RemoveAt( i-- );
			}
			else
			{
				float fuzziness = random.GetUniform( 0.0f, _info.ReductionFuzziness ), oneMinusFuzziness = 1.0f - fuzziness;
				area = (oneMinusFuzziness * area) + (fuzziness * squaredArea);
				_guides[i].FuzzySurfaceArea = area;
			}
		}

		var sorted = _guides.OrderByDescending( g => g.FuzzySurfaceArea ).ToList();
		saved = saved.OrderByDescending( g => g.FuzzySurfaceArea ).ToList();
		for ( int i = 0; i < saved.Count; ++i )
			sorted.Insert( 0, saved[i] );
		_guides.Clear();
		_guides.AddRange( sorted );

		for ( int i = 0; i < _info.NumLodLevels; ++i )
		{
			float percent = _info.NumLodLevels == 1
				? _info.MaxSurfaceAreaPercent
				: IdvMath.Lerp( _info.MaxSurfaceAreaPercent, _info.MinSurfaceAreaPercent, i / (float)(_info.NumLodLevels - 1) );
			float targetVolume = percent * totalArea;
			float lodArea = 0.0f;
			var lodLevel = new List<FrondGuide>();
			if ( targetVolume > 0.0f )
			{
				// copies, as the C++ vectors hold SFrondGuide by value
				for ( int j = 0; j < _guides.Count && lodArea <= targetVolume; ++j )
				{
					lodArea += _guides[j].SurfaceArea;
					lodLevel.Add( _guides[j].Clone() );
				}
			}
			_guideLods.Add( lodLevel );
		}
	}

	/// <summary>
	/// CFrondEngine::SetTextureCoords: remap every frond vertex of one frond map into its composite map rectangle (T flipped
	/// first when texture flip is on).
	/// </summary>
	public void SetTextureCoords( IndexedGeometry geometry, int frondMapIndex, ReadOnlySpan<float> texCoords, bool flip )
	{
		var coords = texCoords.Slice( 0, 8 ).ToArray();
		if ( flip )
			for ( int i = 1; i < 8; i += 2 )
				coords[i] = -coords[i];
		byte index = (byte)frondMapIndex;
		geometry.VertexCounter = 0;
		for ( int i = 0; i < geometry.VertexCount; ++i )
		{
			geometry.ChangeTexCoord( index, coords );
			geometry.VertexCounter++;
		}
	}
}

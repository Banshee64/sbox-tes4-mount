// Ported from SpeedTreeRT (IDV) as reconstructed in tes4decomp-public; see THIRD_PARTY.md
using System;
using System.Collections.Generic;
using System.IO;

namespace Oblivion.Formats.SpeedTree;

using Vector3 = System.Numerics.Vector3;

/// <summary>
/// A parsed SpeedTree 1.x parameter file (.spt): the description SpeedTreeRT grows a tree from. The layout is token-tagged:
/// <c>1000 "__IdvSpt_02_"</c>, the original blocks (tree, leaf and wind info) up to <c>1001</c>, an optional stored leaf
/// cluster, then the newer blocks appended for backward compatibility (lighting, LOD, wind level, texture coordinates,
/// collision, fronds, texture controls, flares, shadow projection, user data, ...), read until a token no block claims or the
/// end of the data, exactly as CSpeedTreeRT::LoadTree does. Use <see cref="Compute"/> to generate the geometry.
/// </summary>
public sealed class SpeedTreeFile
{
	public const string Header = "__IdvSpt_02_";

	// SIdvTreeInfo
	public string BranchTextureFilename { get; private set; } = "";
	public float Far { get; private set; } = 1100.0f;
	public float Near { get; private set; } = 100.0f;
	/// <summary>The seed stored in the file (SIdvTreeInfo::m_nSeed), used when the compute seed is 1.</summary>
	public int Seed { get; private set; } = 1200;
	public float Size { get; private set; } = 50.0f;
	public float SizeVariance { get; private set; }
	public int FlareSeed { get; private set; } = 444;

	internal List<SptBranchLevel> BranchLevels { get; } = new();
	public int BranchLevelCount => BranchLevels.Count;
	internal SptLeafInfo LeafInfo { get; } = new();
	internal SptWindInfo WindInfo { get; } = new();
	internal SptFrondInfo Fronds { get; } = new();

	/// <summary>Leaf LODs stored in the file (a leaf cluster); when present the engine uses them instead of growing leaves.</summary>
	internal List<List<BillboardLeaf>> StoredLeafLods { get; private set; }

	// CTreeEngine LOD settings
	internal int NumBranchLodLevels { get; private set; } = 6;
	internal float MinBranchVolumePercent { get; private set; } = 0.5f;
	internal float MaxBranchVolumePercent { get; private set; } = 1.0f;
	internal float LeafReductionPercentage { get; private set; } = 0.3f;
	internal float BranchReductionFuzziness { get; private set; }
	internal float LargeBranchPercent { get; private set; } = 0.05f;
	internal int BranchesWeightLevel { get; private set; } = 1;

	// CSpeedTreeRT settings
	public int LeafLodMethod { get; private set; } = 1;
	public float LeafLodTransitionRadius { get; private set; } = 0.07f;
	public float LeafLodCurveExponent { get; private set; } = 0.7f;
	public float LeafTransitionFactor { get; private set; }
	public float LeafSizeIncreaseFactor { get; private set; } = 0.5f;
	public float SpeedWindRockScalar { get; private set; } = 1.0f;
	public float SpeedWindRustleScalar { get; private set; } = 1.0f;
	/// <summary>
	/// The file's PropagateFlexibility token, if it has one. SpeedTreeRT keeps this in a static (CIdvBranch::m_bPropagateFlexibility)
	/// that a file only changes when it carries the token; here a file without it computes as false.
	/// </summary>
	public bool? PropagateFlexibility { get; private set; }

	// lighting (CLightingEngine): read for completeness, the game overrides the methods to dynamic
	public int BranchLightingMethod { get; private set; }
	public int LeafLightingMethod { get; private set; }
	public int FrondLightingMethod { get; private set; }
	public int StaticLightingStyle { get; private set; }
	public float LeafLightingAdjustment { get; private set; }
	public float[] BranchMaterial { get; private set; }
	public float[] LeafMaterial { get; private set; }
	public float[] FrondMaterial { get; private set; }

	// texture coordinates (SEmbeddedTexCoords)
	internal bool HasEmbeddedTexCoords { get; private set; }
	/// <summary>Composite leaf map texture coordinates per leaf map: 8 floats (four s,t corners) each.</summary>
	public float[] EmbeddedLeafTexCoords { get; private set; } = [];
	public float[] EmbeddedBillboardTexCoords { get; private set; } = [];
	public float[] EmbeddedFrondTexCoords { get; private set; } = [];
	public float[] ShadowTexCoords { get; private set; } = new float[8];
	public string CompositeFilename { get; private set; }
	public bool HorizontalBillboard { get; private set; }
	public bool Billboard360 { get; private set; }

	public IReadOnlyList<SptCollisionObject> CollisionObjects { get; private set; } = [];
	public string SelfShadowFilename { get; private set; }
	public Vector3 ShadowRight { get; private set; }
	public Vector3 ShadowUp { get; private set; }
	public Vector3 ShadowOut { get; private set; }
	public string UserData { get; private set; }

	/// <summary>Bytes the parser consumed, including the token that ended it (LoadTree reads one token past the last block).</summary>
	public int BytesConsumed { get; private set; }
	public int Length { get; private set; }
	/// <summary>The token that stopped LoadTree's block loop when it did not stop at the end of the data.</summary>
	public int? StopToken { get; private set; }

	public IReadOnlyList<string> LeafTextureFilenames
	{
		get
		{
			var names = new string[LeafInfo.Textures.Count];
			for ( int i = 0; i < names.Length; i++ ) names[i] = LeafInfo.Textures[i].Filename;
			return names;
		}
	}

	public IReadOnlyList<string> FrondTextureFilenames
	{
		get
		{
			var names = new string[Fronds.Textures.Count];
			for ( int i = 0; i < names.Length; i++ ) names[i] = Fronds.Textures[i].Filename;
			return names;
		}
	}

	public bool FrondsEnabled => Fronds.Enabled;

	SpeedTreeFile() { }

	/// <summary>Parses an .spt (CSpeedTreeRT::LoadTree). Throws <see cref="InvalidDataException"/> where SpeedTreeRT throws.</summary>
	public static SpeedTreeFile Load( ReadOnlySpan<byte> data )
	{
		var file = new SpeedTreeFile { Length = data.Length };
		var reader = new SptReader( data );
		file.ParseEngine( reader );

		if ( !reader.EndOfFile )
		{
			bool endOfFile = false;
			int token = reader.ParseToken();
			do
			{
				switch ( token )
				{
					case SptToken.BeginLightingInfo: file.ParseLighting( reader ); break;
					case SptToken.BeginLodInfo: file.ParseLodInfo( reader ); break;
					case SptToken.BeginNewWindInfo: file.ParseNewWindInfo( reader ); break;
					case SptToken.BeginTextureCoordInfo: file.ParseTextureCoordInfo( reader ); break;
					case SptToken.BeginCollisionInfo: file.ParseCollisionObjects( reader ); break;
					case SptToken.BeginFrondInfo: file.Fronds.Parse( reader ); break;
					case SptToken.BeginTextureControls: file.ParseTextureControls( reader ); break;
					case SptToken.BeginFlareInfo: file.ParseFlareInfo( reader ); break;
					case SptToken.FlareSeed: file.FlareSeed = reader.ParseInt(); break;
					case SptToken.LeafTransitionFactor: file.LeafTransitionFactor = reader.ParseFloat(); break;
					case SptToken.BeginShadowProjectionInfo: file.ParseShadowProjection( reader ); break;
					case SptToken.BeginUserData: file.ParseUserData( reader ); break;
					case SptToken.BeginSupplementalTexCoordInfo: file.ParseSupplementalTexCoordInfo( reader ); break;
					case SptToken.SpeedWindRockScalar: file.SpeedWindRockScalar = reader.ParseFloat(); break;
					case SptToken.SpeedWindRustleScalar: file.SpeedWindRustleScalar = reader.ParseFloat(); break;
					case SptToken.PropagateFlexibility: file.PropagateFlexibility = reader.ParseBool(); break;
					default:
						endOfFile = true;
						file.StopToken = token;
						break;
				}
				// LoadTree reads the next token even after an unknown one ended the loop
				if ( reader.EndOfFile )
					endOfFile = true;
				else
					token = reader.ParseToken();
			} while ( !endOfFile );
		}

		// the obsolete smooth_2 leaf LOD method
		if ( file.LeafLodMethod == 2 )
		{
			file.LeafLodMethod = 1;
			file.LeafTransitionFactor = 0.5f;
		}

		file.BytesConsumed = reader.Position;
		return file;
	}

	static InvalidDataException Malformed( string what ) => new( $"SpeedTree: {what}" );

	/// <summary>CTreeEngine::Parse.</summary>
	void ParseEngine( SptReader reader )
	{
		if ( reader.ParseToken() != SptToken.BeginFile )
			throw Malformed( "missing begin_file token" );
		if ( reader.ParseString() != Header )
			throw Malformed( "not a valid SpeedTree SPT file" );

		int token = reader.ParseToken();
		do
		{
			switch ( token )
			{
				case SptToken.BeginTreeInfo: ParseTreeInfo( reader ); break;
				case SptToken.BeginGeneralLeafInfo: LeafInfo.Parse( reader ); break;
				case SptToken.BeginWindInfo: WindInfo.Parse( reader ); break;
				default: throw Malformed( $"malformed SpeedTree SPT file (token {token})" );
			}
			token = reader.ParseToken();
		} while ( token != SptToken.EndFile );

		if ( !reader.EndOfFile && reader.PeekToken() == SptToken.BeginLeafCluster )
		{
			reader.ParseToken();
			ParseLeafCluster( reader );
		}
	}

	void ParseTreeInfo( SptReader reader )
	{
		int token = reader.ParseToken();
		do
		{
			switch ( token )
			{
				case SptToken.TreeBranchTexture: BranchTextureFilename = SptReader.NoPath( reader.ParseString() ); break;
				case SptToken.TreeRandomSeed:
				{
					// CTreeEngine::SetSeed: 0 picks a random seed, 1 keeps the current one
					int seed = reader.ParseInt();
					if ( seed != 0 && seed != 1 )
						Seed = seed;
					break;
				}
				case SptToken.TreeNear: Near = reader.ParseFloat(); break;
				case SptToken.TreeFar: Far = reader.ParseFloat(); break;
				case SptToken.TreeRenderStyle: reader.ParseInt(); break;
				case SptToken.TreeLod: reader.ParseBool(); break;
				case SptToken.TreeSize: Size = reader.ParseFloat(); break;
				case SptToken.TreeSizeVariance: SizeVariance = reader.ParseFloat(); break;
				case SptToken.BeginBranchInfo: ParseBranchInfo( reader ); break;
				default: throw Malformed( $"malformed general tree information (token {token})" );
			}
			token = reader.ParseToken();
		} while ( token != SptToken.EndTreeInfo );
	}

	void ParseBranchInfo( SptReader reader )
	{
		BranchLevels.Clear();
		int count = reader.ParseInt();
		for ( int i = 0; i < count; ++i )
			BranchLevels.Add( SptBranchLevel.Parse( reader ) );
		if ( reader.ParseToken() != SptToken.EndBranchInfo )
			throw Malformed( "malformed branch data" );
	}

	void ParseLeafCluster( SptReader reader )
	{
		int numLeafLodLevels = reader.ParseInt();
		LeafInfo.NumLeafLodLevels = numLeafLodLevels;
		var lods = new List<List<BillboardLeaf>>();
		for ( int i = 0; i < numLeafLodLevels; i++ ) lods.Add( new List<BillboardLeaf>() );

		int leafLod = 0;
		int token = reader.ParseToken();
		while ( token != SptToken.EndLeafCluster )
		{
			if ( leafLod >= numLeafLodLevels )
				throw Malformed( "too many leaf lod levels" );
			if ( token != SptToken.BeginLeafLodLevel )
				throw Malformed( "malformed leaf lod data" );
			token = reader.ParseToken();
			while ( token != SptToken.EndLeafLodLevel )
			{
				if ( token != SptToken.BeginBillboardLeaf )
					throw Malformed( "malformed leaf lod data" );
				lods[leafLod].Add( BillboardLeaf.Parse( reader ) );
				token = reader.ParseToken();
			}
			++leafLod;
			token = reader.ParseToken();
		}
		StoredLeafLods = lods;
	}

	void ParseLighting( SptReader reader )
	{
		int token = reader.ParseToken();
		do
		{
			switch ( token )
			{
				case SptToken.BranchLightingMethod: BranchLightingMethod = reader.ParseInt(); break;
				case SptToken.BranchMaterial: BranchMaterial = ReadFloats( reader, 13 ); break;
				case SptToken.LeafLightingMethod: LeafLightingMethod = reader.ParseInt(); break;
				case SptToken.LeafMaterial: LeafMaterial = ReadFloats( reader, 13 ); break;
				case SptToken.LeafLightingAdjustment: LeafLightingAdjustment = reader.ParseFloat(); break;
				case SptToken.StaticLightingStyle: StaticLightingStyle = reader.ParseInt(); break;
				case SptToken.FrondLightingMethod: FrondLightingMethod = reader.ParseInt(); break;
				case SptToken.FrondMaterial: FrondMaterial = ReadFloats( reader, 13 ); break;
				default: throw Malformed( $"malformed lighting information (token {token})" );
			}
			token = reader.ParseToken();
		} while ( token != SptToken.EndLightingInfo );
	}

	static float[] ReadFloats( SptReader reader, int count )
	{
		var values = new float[count];
		for ( int i = 0; i < count; i++ ) values[i] = reader.ParseFloat();
		return values;
	}

	/// <summary>CSpeedTreeRT::ParseLodInfo.</summary>
	void ParseLodInfo( SptReader reader )
	{
		int token = reader.ParseToken();
		do
		{
			switch ( token )
			{
				case SptToken.LeafTransitionMethod: LeafLodMethod = reader.ParseInt(); break;
				case SptToken.LeafTransitionRadius: LeafLodTransitionRadius = reader.ParseFloat(); break;
				case SptToken.LeafCurveExponent: LeafLodCurveExponent = reader.ParseFloat(); break;
				case SptToken.LeafSizeIncreaseFactor: LeafSizeIncreaseFactor = reader.ParseFloat(); break;
				case SptToken.BeginEngineLodInfo: ParseEngineLodInfo( reader ); break;
				default: throw Malformed( $"malformed lod info (token {token})" );
			}
			if ( reader.EndOfFile )
				throw Malformed( "premature end of file reached parsing new lod info" );
			token = reader.ParseToken();
		} while ( token != SptToken.EndLodInfo );
	}

	/// <summary>CTreeEngine::ParseLodInfo.</summary>
	void ParseEngineLodInfo( SptReader reader )
	{
		int token = reader.ParseToken();
		do
		{
			switch ( token )
			{
				case SptToken.BranchNumLods: NumBranchLodLevels = reader.ParseInt(); break;
				case SptToken.BranchMinVolumePercent: MinBranchVolumePercent = reader.ParseFloat(); break;
				case SptToken.LeafReductionFactor:
					LeafReductionPercentage = reader.ParseFloat();
					if ( LeafReductionPercentage == 0.0f )
						LeafReductionPercentage = 0.1f;
					break;
				case SptToken.LeafNumLods: LeafInfo.NumLeafLodLevels = reader.ParseInt(); break;
				case SptToken.BranchMaxVolumePercent: MaxBranchVolumePercent = reader.ParseFloat(); break;
				case SptToken.BranchReductionFuzziness: BranchReductionFuzziness = reader.ParseFloat(); break;
				case SptToken.LargeBranchPercent: LargeBranchPercent = reader.ParseFloat(); break;
				default: throw Malformed( $"malformed engine lod data (token {token})" );
			}
			token = reader.ParseToken();
		} while ( token != SptToken.EndEngineLodInfo );
	}

	void ParseNewWindInfo( SptReader reader )
	{
		int token = reader.ParseToken();
		do
		{
			if ( token != SptToken.WindLevel )
				throw Malformed( $"malformed new wind info (token {token})" );
			BranchesWeightLevel = reader.ParseInt();
			if ( reader.EndOfFile )
				throw Malformed( "premature end of file reached parsing new wind info" );
			token = reader.ParseToken();
		} while ( token != SptToken.EndNewWindInfo );
	}

	/// <summary>CSpeedTreeRT::ParseTextureCoordInfo. Billboard T coordinates are stored flipped when texture flip is on.</summary>
	void ParseTextureCoordInfo( SptReader reader )
	{
		HasEmbeddedTexCoords = true;
		int token = reader.ParseToken();
		do
		{
			switch ( token )
			{
				case SptToken.LeafTextureCoords: EmbeddedLeafTexCoords = ReadMaps( reader ); break;
				case SptToken.BillboardTextureCoords: EmbeddedBillboardTexCoords = ReadMaps( reader ); break;
				case SptToken.FrondTextureCoords: EmbeddedFrondTexCoords = ReadMaps( reader ); break;
				case SptToken.CompositeFilename: CompositeFilename = SptReader.NoPath( reader.ParseString() ); break;
				case SptToken.HorizontalBillboard: HorizontalBillboard = reader.ParseBool(); break;
				case SptToken.Billboard360: Billboard360 = reader.ParseBool(); break;
				default: throw Malformed( $"malformed texture coord info (token {token})" );
			}
			if ( reader.EndOfFile )
				throw Malformed( "premature end of file reached parsing texture coordinate info" );
			token = reader.ParseToken();
		} while ( token != SptToken.EndTextureCoordInfo );
	}

	static float[] ReadMaps( SptReader reader )
	{
		int count = reader.ParseInt();
		return count > 0 ? ReadFloats( reader, count * 8 ) : [];
	}

	void ParseCollisionObjects( SptReader reader )
	{
		var objects = new List<SptCollisionObject>();
		int token = reader.ParseToken();
		do
		{
			var type = token switch
			{
				SptToken.CollisionSphere => SptCollisionType.Sphere,
				SptToken.CollisionCylinder => SptCollisionType.Cylinder,
				SptToken.CollisionBox => SptCollisionType.Box,
				_ => throw Malformed( $"malformed collision object info (token {token})" ),
			};
			var position = reader.ParseVector3().ToNumerics();
			var dimensions = Vector3.Zero;
			dimensions.X = reader.ParseFloat();
			if ( type != SptCollisionType.Sphere ) dimensions.Y = reader.ParseFloat();
			if ( type == SptCollisionType.Box ) dimensions.Z = reader.ParseFloat();
			objects.Add( new SptCollisionObject( type, position, dimensions ) );
			if ( reader.EndOfFile )
				throw Malformed( "premature end of file reached parsing collision object info" );
			token = reader.ParseToken();
		} while ( token != SptToken.EndCollisionInfo );
		CollisionObjects = objects;
	}

	void ParseTextureControls( SptReader reader )
	{
		foreach ( var level in BranchLevels )
		{
			if ( reader.ParseToken() != SptToken.TextureOffset )
				throw Malformed( "malformed texture controls" );
			level.RandomTCoordOffset = reader.ParseBool();
			if ( reader.ParseToken() != SptToken.TextureTwist )
				throw Malformed( "malformed texture controls" );
			level.Twist = reader.ParseFloat();
		}
		if ( reader.ParseToken() != SptToken.EndTextureControls )
			throw Malformed( "malformed texture controls" );
	}

	void ParseFlareInfo( SptReader reader )
	{
		float Expect( int token )
		{
			if ( reader.ParseToken() != token )
				throw Malformed( "malformed flare info" );
			return reader.ParseFloat();
		}

		foreach ( var level in BranchLevels )
		{
			level.SegmentPackingExponent = Expect( SptToken.FlareSegmentPackingExponent );
			if ( reader.ParseToken() != SptToken.FlareNumFlares )
				throw Malformed( "malformed flare info" );
			level.NumFlares = reader.ParseInt();
			level.FlareBalance = Expect( SptToken.FlareBalance );
			level.RadialInfluence = Expect( SptToken.FlareRadialInfluence );
			level.RadialInfluenceVariance = Expect( SptToken.FlareRadialInfluenceVariance );
			level.RadialExponent = Expect( SptToken.FlareRadialExponent );
			level.RadialDistance = Expect( SptToken.FlareRadialDistance );
			level.RadialVariance = Expect( SptToken.FlareRadialDistanceVariance );
			level.LengthDistance = Expect( SptToken.FlareLengthDistance );
			level.LengthVariance = Expect( SptToken.FlareLengthDistanceVariance );
			level.LengthExponent = Expect( SptToken.FlareLengthExponent );
		}
		if ( reader.ParseToken() != SptToken.EndFlareInfo )
			throw Malformed( "malformed flare info" );
	}

	void ParseShadowProjection( SptReader reader )
	{
		int token = reader.ParseToken();
		do
		{
			switch ( token )
			{
				case SptToken.ShadowRightVector: ShadowRight = reader.ParseVector3().ToNumerics(); break;
				case SptToken.ShadowUpVector: ShadowUp = reader.ParseVector3().ToNumerics(); break;
				case SptToken.ShadowOutVector: ShadowOut = reader.ParseVector3().ToNumerics(); break;
				case SptToken.ShadowMap: SelfShadowFilename = SptReader.NoPath( reader.ParseString() ); break;
				default: throw Malformed( $"malformed shadow projection info (token {token})" );
			}
			token = reader.ParseToken();
		} while ( token != SptToken.EndShadowProjectionInfo );
	}

	void ParseUserData( SptReader reader )
	{
		// unknown tokens are skipped without reading a value, as the C++ does
		int token = reader.ParseToken();
		do
		{
			if ( token == SptToken.UserData )
				UserData = reader.ParseString();
			token = reader.ParseToken();
		} while ( token != SptToken.EndUserData );
	}

	/// <summary>
	/// CSpeedTreeRT::ParseSupplementalTexCoordInfo. Read only when the file had a texture coordinate block before it; otherwise
	/// SpeedTreeRT skips nothing and resumes the block loop on the block's own fields (no vanilla file does that).
	/// </summary>
	void ParseSupplementalTexCoordInfo( SptReader reader )
	{
		if ( !HasEmbeddedTexCoords )
			return;
		int token = reader.ParseToken();
		do
		{
			switch ( token )
			{
				case SptToken.SupplementalCompositeFilename: CompositeFilename = SptReader.NoPath( reader.ParseString() ); break;
				case SptToken.SupplementalHorizontalBillboard: HorizontalBillboard = reader.ParseBool(); break;
				case SptToken.Supplemental360Billboard: Billboard360 = reader.ParseBool(); break;
				case SptToken.SupplementalShadowTexCoords: ShadowTexCoords = ReadFloats( reader, 8 ); break;
				default: throw Malformed( $"malformed texture coord info (token {token})" );
			}
			if ( reader.EndOfFile )
				throw Malformed( "premature end of file reached parsing texture coordinate info" );
			token = reader.ParseToken();
		} while ( token != SptToken.EndSupplementalTexCoordInfo );
	}

	/// <summary>Grows the tree: <see cref="SpeedTreeGenerator"/> with these settings.</summary>
	public SpeedTreeGeometry Compute( SpeedTreeSettings settings ) => SpeedTreeGenerator.Compute( this, settings );
}

public enum SptCollisionType { Sphere = 1, Cylinder = 2, Box = 3 }

/// <summary>A collision shape stored in the .spt: sphere (radius), cylinder (radius, height) or box (x, y, z).</summary>
public sealed record SptCollisionObject( SptCollisionType Type, Vector3 Position, Vector3 Dimensions );

/// <summary>SIdvBranchInfo: the parameters of one branch level (0 = trunk).</summary>
internal sealed class SptBranchLevel
{
	// SIdvBranchInfo's constructor makes these six default (empty) splines; the other three stay NULL until parsed
	public BezierSpline Disturbance, Gravity = BezierSpline.Empty, Flexibility = BezierSpline.Empty, FlexibilityScale,
		Length = BezierSpline.Empty, Radius = BezierSpline.Empty, RadiusScale = BezierSpline.Empty, StartAngle = BezierSpline.Empty,
		AngleProfile;

	public int CrossSectionSegments = 6, Segments = 3;
	public float FirstBranch = 0.3f, LastBranch = 1.0f, Frequency = 0.3f;
	public float STile = 1.0f, TTile = 1.0f;
	public bool STileAbsolute = true, TTileAbsolute, RandomTCoordOffset;
	public float Twist;
	public float SegmentPackingExponent = 1.0f;
	public int NumFlares;
	public float FlareBalance = 1.0f, RadialInfluence = 30.0f, RadialInfluenceVariance = 10.0f, RadialExponent = 1.0f,
		RadialDistance = 0.5f, RadialVariance = 0.25f, LengthDistance = 0.3f, LengthVariance = 0.1f, LengthExponent = 1.0f;

	/// <summary>True when the splines SpeedTreeRT leaves NULL by default (disturbance, flexibility scale, angle profile) were set.</summary>
	public bool HasAllSplines => Disturbance is not null && FlexibilityScale is not null && AngleProfile is not null;

	/// <summary>SIdvBranchInfo::Parse.</summary>
	public static SptBranchLevel Parse( SptReader reader )
	{
		var info = new SptBranchLevel();
		if ( reader.ParseToken() != SptToken.BeginBranchLevel )
			throw new InvalidDataException( "SpeedTree: malformed branch data" );
		int token = reader.ParseToken();
		do
		{
			switch ( token )
			{
				case SptToken.BranchDisturbance: info.Disturbance = reader.ParseSpline(); break;
				case SptToken.BranchEndAngle: info.Gravity = reader.ParseSpline(); break;
				case SptToken.BranchFlexibility: info.Flexibility = reader.ParseSpline(); break;
				case SptToken.BranchFlexibilityScale: info.FlexibilityScale = reader.ParseSpline(); break;
				case SptToken.BranchAngleProfile: info.AngleProfile = reader.ParseSpline(); break;
				case SptToken.BranchLength: info.Length = reader.ParseSpline(); break;
				case SptToken.BranchRadius: info.Radius = reader.ParseSpline(); break;
				case SptToken.BranchRadiusScale: info.RadiusScale = reader.ParseSpline(); break;
				case SptToken.BranchStartAngle: info.StartAngle = reader.ParseSpline(); break;
				case SptToken.BranchCrossSectionSegments: info.CrossSectionSegments = reader.ParseInt(); break;
				case SptToken.BranchSegments: info.Segments = reader.ParseInt(); break;
				case SptToken.BranchFirstBranch: info.FirstBranch = reader.ParseFloat(); break;
				case SptToken.BranchLastBranch: info.LastBranch = reader.ParseFloat(); break;
				case SptToken.BranchFrequency: info.Frequency = reader.ParseFloat(); break;
				case SptToken.BranchSTile: info.STile = reader.ParseFloat(); break;
				case SptToken.BranchTTile: info.TTile = reader.ParseFloat(); break;
				case SptToken.BranchSTileAbsolute: info.STileAbsolute = reader.ParseBool(); break;
				case SptToken.BranchTTileAbsolute: info.TTileAbsolute = reader.ParseBool(); break;
				default: throw new InvalidDataException( $"SpeedTree: malformed general branch information (token {token})" );
			}
			token = reader.ParseToken();
		} while ( token != SptToken.EndBranchLevel );
		return info;
	}
}

/// <summary>SIdvLeafTexture: one leaf map and how big its leaves are.</summary>
internal sealed class SptLeafTexture
{
	public bool Blossom;
	public Vec3 Color = new( 0.8f, 0.8f, 0.8f );
	public float ColorVariance = 0.2f;
	public string Filename = "";
	public Vec3 Origin = new( 0.5f, 1.0f, 0.0f );
	public Vec3 Size = new( 0.12f, 0.12f, 0.0f );
	public Vec3 SizeUsed = new( 10.0f, 10.0f, 0.0f );

	public SptLeafTexture Clone() => (SptLeafTexture)MemberwiseClone();
}

/// <summary>SIdvLeafInfo: the general leaf settings and the leaf maps.</summary>
internal sealed class SptLeafInfo
{
	public const int CollisionNone = 0, CollisionBranch = 1, CollisionTree = 2;

	public bool Dimming = true;
	public float DimmingScalar = 1.0f;
	public int CollisionType = CollisionTree;
	public List<SptLeafTexture> Textures = new();
	public float SpacingTolerance = 0.5f;
	public float BlossomDistance = 0.75f;
	public float BlossomWeighting = 0.8f;
	public int BlossomLevel = 1;
	public int NumRockingGroups = 3;
	public int NumLeafLodLevels = 4;

	public void Parse( SptReader reader )
	{
		int token = reader.ParseToken();
		do
		{
			switch ( token )
			{
				case SptToken.LeafBlossomDistance: BlossomDistance = reader.ParseFloat(); break;
				case SptToken.LeafBlossomLevel: BlossomLevel = reader.ParseInt(); break;
				case SptToken.LeafBlossomWeighting: BlossomWeighting = reader.ParseFloat(); break;
				case SptToken.LeafColorShift: reader.ParseBool(); break;
				case SptToken.LeafColorShiftScalar: reader.ParseFloat(); break;
				case SptToken.LeafDimming: Dimming = reader.ParseBool(); break;
				case SptToken.LeafDimmingScalar: DimmingScalar = reader.ParseFloat(); break;
				case SptToken.LeafLightScalar: reader.ParseFloat(); break;
				case SptToken.LeafLit: reader.ParseBool(); break;
				case SptToken.LeafSpacingTolerance: SpacingTolerance = reader.ParseFloat(); break;
				case SptToken.LeafCollisionDetection: CollisionType = reader.ParseInt(); break;
				case SptToken.BeginSingleLeafInfo:
				{
					reader.ParseToken(); // File_LeafLevelCount
					int count = reader.ParseInt();
					Textures = new List<SptLeafTexture>( count );
					for ( int i = 0; i < count; ++i )
					{
						var leaf = new SptLeafTexture();
						reader.ParseToken(); // File_BeginLeafLevel
						int leafToken = reader.ParseToken();
						do
						{
							switch ( leafToken )
							{
								case SptToken.LeafBlossom: leaf.Blossom = reader.ParseBool(); break;
								case SptToken.LeafColor: leaf.Color = reader.ParseVector3(); break;
								case SptToken.LeafColorVariance: leaf.ColorVariance = reader.ParseFloat(); break;
								case SptToken.LeafFilename: leaf.Filename = SptReader.NoPath( reader.ParseString() ); break;
								case SptToken.LeafOrigin: leaf.Origin = reader.ParseVector3(); break;
								case SptToken.LeafSize: leaf.Size = reader.ParseVector3(); break;
								case SptToken.LeafSizeUsed: leaf.SizeUsed = reader.ParseVector3(); break;
								case SptToken.LeafRatio: reader.ParseFloat(); break;
								default: throw new InvalidDataException( $"SpeedTree: malformed single leaf information (token {leafToken})" );
							}
							leafToken = reader.ParseToken();
						} while ( leafToken != SptToken.EndLeafLevel );
						Textures.Add( leaf );
					}
					reader.ParseToken(); // File_EndSingleLeafInfo
					break;
				}
				default: throw new InvalidDataException( $"SpeedTree: malformed general leaf information (token {token})" );
			}
			token = reader.ParseToken();
		} while ( token != SptToken.EndGeneralLeafInfo );
	}
}

/// <summary>SIdvWindInfo: only the leaf factors and strength survive; the rest is read and dropped.</summary>
internal sealed class SptWindInfo
{
	public Vec3 LeafFactors = new( 0.5f, 0.5f, 0.0f );
	public Vec3 LeafOscillation;
	public float Strength;

	public void Parse( SptReader reader )
	{
		int token = reader.ParseToken();
		do
		{
			switch ( token )
			{
				case SptToken.WindDirection: reader.ParseVector3(); break;
				case SptToken.WindBranchOscillation: reader.ParseVector3(); break;
				case SptToken.WindLeafOscillation: LeafOscillation = reader.ParseVector3(); break;
				case SptToken.WindBranchFactors: reader.ParseVector3(); break;
				case SptToken.WindLeafFactors: LeafFactors = reader.ParseVector3(); break;
				case SptToken.WindStrength: Strength = reader.ParseFloat(); break;
				case SptToken.WindEnabled: reader.ParseBool(); break;
				default: throw new InvalidDataException( $"SpeedTree: malformed general wind information (token {token})" );
			}
			token = reader.ParseToken();
		} while ( token != SptToken.EndWindInfo );
	}
}

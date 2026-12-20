// Ported from SpeedTreeRT (IDV) as reconstructed in tes4decomp-public; see THIRD_PARTY.md
using System;
using System.Collections.Generic;
using System.Linq;

namespace Oblivion.Formats.SpeedTree;

/// <summary>SIdvBranchVertex: a point on a branch's center line before it is skinned.</summary>
internal struct BranchVertex
{
	public Vec3 Direction;
	public Vec3 Pos;
	public float Radius;
	public RotTransform Trans;
	public float RunningLength;
	public float WindWeight;
}

/// <summary>SIdvBranchFlare: a bulge at a trunk's base.</summary>
internal struct BranchFlare
{
	public float Angle, RadialInfluence, RadialExponent, LengthInfluence, LengthExponent, Distance;

	public readonly float DistanceAt( float inputAngle, float inputProgress )
	{
		float distance = 0.0f;
		float testAngle = Angle;
		float angleDifference = MathF.Abs( inputAngle - testAngle );
		if ( angleDifference > IdvMath.Pi )
		{
			if ( inputAngle < testAngle )
				inputAngle += IdvMath.TwoPi;
			else
				testAngle += IdvMath.TwoPi;
		}
		angleDifference = MathF.Abs( inputAngle - testAngle );
		if ( angleDifference < RadialInfluence )
		{
			float progressDifference = LengthInfluence - inputProgress;
			if ( progressDifference > 0.0f )
			{
				float radialContribution = 1.0f - (angleDifference / RadialInfluence);
				radialContribution = MathF.Pow( radialContribution, RadialExponent );
				float verticalContribution = progressDifference / LengthInfluence;
				verticalContribution = MathF.Pow( verticalContribution, LengthExponent );
				distance = Distance * radialContribution * verticalContribution;
			}
		}
		return distance;
	}
}

/// <summary>CIdvBranch: one branch (or the trunk) and its children.</summary>
internal sealed class Branch
{
	public readonly Branch Parent;
	public float PercentOfParent;
	public BranchVertex[] Vertices;
	public int VertexCount = -1;
	public ushort CrossSectionSegments;
	public int StartingOffset = -1;
	public float Volume;
	public float FuzzyVolume;
	public readonly List<Branch> Children = new();
	public readonly List<BranchFlare> Flares = new();

	public Branch( Branch parent ) { Parent = parent; }
}

/// <summary>
/// CTreeEngine and the static state of CIdvBranch, for one computation: grows the branches recursively (branches become buds
/// at the last level, buds become leaves), skins them into <see cref="IndexedGeometry"/>, collects frond guides, then builds
/// the discrete branch LODs and the leaf LODs. All randomness comes from the shared <see cref="IdvRandom"/> stream, plus the
/// C runtime rand() for flares.
/// </summary>
internal sealed class TreeEngine
{
	static readonly Vec3 Out = new( 1.0f, 0.0f, 0.0f );
	static readonly Vec3 Down = new( 0.0f, 0.0f, -1.0f );
	const float InverseOf90 = 1.0f / 90.0f;
	const float ParentRadiusFactor = 0.85f;

	readonly IdvRandom _random;
	readonly CrtRandom _crt;
	readonly IReadOnlyList<SptBranchLevel> _branchInfo;
	readonly SptLeafInfo _leafInfo;
	readonly List<SptLeafTexture> _leafTextures;
	readonly float _branchDimmingScalar;
	readonly float _leafDimmingScalar;
	readonly FrondEngine _frondEngine;

	// CIdvBranch statics
	readonly int _weightLevel;
	int _roundRobinWindLevel;
	readonly bool _computeLeaves;
	readonly bool _propagateFlexibility;
	readonly List<int> _blossoms = new();
	readonly List<int> _nonBlossoms = new();
	readonly List<BillboardLeaf> _localLeaves = new();

	public readonly IndexedGeometry BranchGeometry;
	public readonly List<BillboardLeaf> BillboardLeaves = new();
	public Branch Trunk { get; private set; }

	public TreeEngine( IdvRandom random, CrtRandom crt, IReadOnlyList<SptBranchLevel> branchInfo, SptLeafInfo leafInfo,
		List<SptLeafTexture> leafTextures, float branchDimmingScalar, float leafDimmingScalar, int weightLevel, bool computeLeaves,
		bool propagateFlexibility, FrondEngine frondEngine, IndexedGeometry branchGeometry )
	{
		_random = random;
		_crt = crt;
		_branchInfo = branchInfo;
		_leafInfo = leafInfo;
		_leafTextures = leafTextures;
		_branchDimmingScalar = branchDimmingScalar;
		_leafDimmingScalar = leafDimmingScalar;
		_weightLevel = weightLevel;
		_computeLeaves = computeLeaves;
		_propagateFlexibility = propagateFlexibility;
		_frondEngine = frondEngine;
		BranchGeometry = branchGeometry;
	}

	/// <summary>The trunk call of CTreeEngine::Compute (after the seed, size, srand and leaf size setup).</summary>
	public void ComputeTrunk( int seed, float treeSize )
	{
		Trunk = new Branch( null );
		_roundRobinWindLevel = seed;
		ComputeBranch( Trunk, unchecked((uint)seed), treeSize, 0, new Vec3( 0.0f, 0.0f, 0.0f ), 0.0f, 0.0f, RotTransform.Identity,
			new Vec3( 0.0f, 0.0f, 1.0f ), 1.0f, seed, -1.0f );
	}

	/// <summary>CIdvBranch::Compute.</summary>
	void ComputeBranch( Branch branch, uint seed, float size, int level, Vec3 basePos, float percentOfParent,
		float combinedPercentOfParent, RotTransform baseTransform, Vec3 zAxis, float windWeight, int windGroup, float parentRadius )
	{
		var geometry = BranchGeometry;
		bool frond = _frondEngine.Enabled && level >= _frondEngine.Level;

		if ( level == _weightLevel )
			windGroup = _roundRobinWindLevel++;

		if ( level == 0 )
			BuildBlossomVectors();

		var info = _branchInfo[level];
		if ( !frond )
			branch.StartingOffset = geometry.VertexCounter;
		branch.PercentOfParent = percentOfParent;

		if ( !frond )
			ComputeFlareEntries( branch, info );

		float length = info.Length.Evaluate( percentOfParent, _random ) * size;
		float azimuth = _random.GetUniform( -180.0f, 180.0f );
		float startAngle = info.StartAngle.Evaluate( percentOfParent, _random );
		float gravity = info.Gravity.Evaluate( percentOfParent, _random );
		float radius = info.Radius.Evaluate( percentOfParent, _random ) * size;
		float flexibility = info.Flexibility.Evaluate( percentOfParent, _random );
		branch.CrossSectionSegments = (ushort)info.CrossSectionSegments;

		// "(fAzimuth + 180.0f / 360.0f)": the C++ precedence makes this azimuth + 0.5
		float tileOffset = info.RandomTCoordOffset ? ((azimuth + 180.0f / 360.0f) + percentOfParent) : 0.0f;
		var tile = new Vec3(
			info.STileAbsolute ? info.STile : info.STile * radius * IdvMath.TwoPi,
			info.TTileAbsolute ? info.TTile : info.TTile * (length / size),
			(seed + (uint)branch.Children.Count) % 2 == 0 ? info.Twist : -info.Twist );

		var radiusScale = info.RadiusScale;
		var disturbance = info.Disturbance ?? BezierSpline.Empty;
		var flexibilityScale = info.FlexibilityScale ?? BezierSpline.Empty;
		var angleProfile = info.AngleProfile ?? BezierSpline.Empty;

		float firstRadius = radius * radiusScale.Evaluate( 0.0f, _random );
		if ( parentRadius > 0.0f && firstRadius > parentRadius * ParentRadiusFactor )
			radius = firstRadius = parentRadius * ParentRadiusFactor;

		branch.VertexCount = info.Segments + 1;
		if ( branch.VertexCount < 2 )
			return;

		var vertices = branch.Vertices = new BranchVertex[branch.VertexCount];
		for ( int i = 0; i < vertices.Length; i++ ) vertices[i].Trans = RotTransform.Identity;

		if ( !frond )
		{
			int segs = info.CrossSectionSegments;
			ushort indexCount = (ushort)((branch.VertexCount - 1) * (2 + 2 * (segs + 1)));
			var strip = new ushort[indexCount];
			ushort start = geometry.VertexCounter;
			int vertexIndex = 0, index2 = 0;
			for ( int i = 0; i < branch.VertexCount - 1; ++i )
			{
				int loopAround = index2;
				for ( int j = 0; j < segs + 1; ++j )
				{
					strip[vertexIndex++] = (ushort)(start + (segs + 1) + index2);
					strip[vertexIndex++] = (ushort)(start + index2);
					index2++;
				}
				strip[vertexIndex++] = (ushort)(start + (segs + 1) + loopAround);
				strip[vertexIndex++] = (ushort)(start + (segs + 1) + loopAround);
			}
			geometry.AddStrip( 0, strip, indexCount );
			geometry.AdvanceStripCounter();
		}

		// the first vertex
		ref var last = ref vertices[0];
		last.Pos = basePos;
		float azimuthDisturbance = disturbance.ScaledVariance( 0.0f, _random );
		float pitchDisturbance = disturbance.ScaledVariance( 0.0f, _random );
		last.Trans = baseTransform;
		var rotAxis = baseTransform * zAxis;
		last.Trans.RotateAxis( azimuth, rotAxis );
		last.Trans.RotateYZ( startAngle + pitchDisturbance, azimuthDisturbance );
		last.Direction = Out * last.Trans;
		last.Radius = radius * radiusScale.Evaluate( 0.0f, _random );
		float vertexFlexibility = flexibility * (flexibilityScale.Evaluate( 0.0f, _random ));

		// gravity
		float gravityAngle = IdvMath.Rad2Deg( last.Direction.AngleBetween( Down ) );
		float facingFactor = 1.0f - InverseOf90 * (MathF.Abs( 90.0f - gravityAngle ));
		var adjustmentAxis = last.Direction * Down;
		adjustmentAxis.Normalize();
		float gravityProfile = -1.0f * ((angleProfile.Evaluate( 0.0f, _random ) - 0.5f) * 2.0f);
		var transformAdjustment = new RotTransform();
		transformAdjustment.RotateAxisFromIdentity( gravityProfile * gravity * gravityAngle * facingFactor, adjustmentAxis );
		last.Trans = last.Trans * transformAdjustment;
		last.Direction = Out * last.Trans;

		if ( level == 0 )
			geometry.SetTrunkDimensions( last.Radius * 2.0f, info.FirstBranch * length );

		float crossSectionWeight = windWeight;
		if ( level <= _weightLevel )
			crossSectionWeight = last.WindWeight = ComputeVertexWeight( level, 0.0f, vertexFlexibility );
		else if ( _propagateFlexibility )
			crossSectionWeight = last.WindWeight = ComputeHighLevelVertexWeight( windWeight, vertexFlexibility );

		if ( !frond )
		{
			BuildCrossSection( branch, vertices[0], 0.0f, level != 0 ? combinedPercentOfParent : 0.0f, branch.CrossSectionSegments, tile,
				crossSectionWeight, windGroup, tileOffset, level );
		}
		else
		{
			_frondEngine.StartGuide();
			_frondEngine.AddGuideVertex( vertices[0].Pos, vertices[0].Trans, crossSectionWeight, windGroup );
		}

		float runningLength = 0.0f;
		vertices[0].RunningLength = 0.0f;

		for ( int i = 1; i < branch.VertexCount; ++i )
		{
			ref var previous = ref vertices[i - 1];
			ref var vertex = ref vertices[i];

			float linearProgress = i / (float)(branch.VertexCount - 1);
			float progress = MathF.Pow( linearProgress, info.SegmentPackingExponent );
			float segmentLength = (progress * length) - runningLength;

			vertex.Radius = radius * radiusScale.Evaluate( progress, _random );
			float localVertexFlexibility = flexibility * (flexibilityScale.Evaluate( progress, _random ));

			vertex.Trans = previous.Trans;
			vertex.Direction = Out * vertex.Trans;

			float localGravityAngle = IdvMath.Rad2Deg( vertex.Direction.AngleBetween( Down ) );
			float localFacingFactor = (1.0f - InverseOf90 * (MathF.Abs( 90.0f - localGravityAngle )));
			var thisAdjustmentAxis = vertex.Direction * Down;
			thisAdjustmentAxis.Normalize();
			float localGravityProfile = -1.0f * ((angleProfile.Evaluate( progress, _random ) - 0.5f) * 2.0f);
			transformAdjustment.RotateAxisFromIdentity( localGravityProfile * gravity * localGravityAngle * localFacingFactor, thisAdjustmentAxis );
			vertex.Trans = vertex.Trans * transformAdjustment;

			float localAzimuthDisturbance = disturbance.ScaledVariance( progress, _random );
			float localPitchDisturbance = disturbance.ScaledVariance( progress, _random );
			vertex.Trans.RotateYZ( localPitchDisturbance, localAzimuthDisturbance );
			vertex.Direction = Out * vertex.Trans;

			vertex.Pos = previous.Pos + (previous.Direction * segmentLength);

			float localCrossSectionWeight = windWeight;
			if ( level <= _weightLevel )
				localCrossSectionWeight = vertex.WindWeight = ComputeVertexWeight( level, progress, localVertexFlexibility );
			else if ( _propagateFlexibility )
				localCrossSectionWeight = vertex.WindWeight = ComputeHighLevelVertexWeight( windWeight, localVertexFlexibility );

			if ( !frond )
			{
				float combined = level == 0
					? (info.FirstBranch > progress ? 1.0f : info.FirstBranch * -1.0f / (1.0f - info.FirstBranch))
					: combinedPercentOfParent;
				BuildCrossSection( branch, vertex, progress, combined, branch.CrossSectionSegments, tile, localCrossSectionWeight, windGroup, tileOffset, level );
			}
			else
			{
				_frondEngine.AddGuideVertex( vertex.Pos, vertex.Trans, localCrossSectionWeight, windGroup );
			}

			runningLength += segmentLength;
			vertex.RunningLength = runningLength;
		}

		if ( frond )
		{
			_frondEngine.EndGuide( firstRadius, _random );
		}
		else
		{
			geometry.VertexCounter = (ushort)branch.StartingOffset;
			ComputeBranchNormals( branch );
		}

		// children: branches, or buds at the last level
		int numChildBranches = (int)((info.Frequency / size) * length);
		++level;
		bool childrenAreBuds = level >= _branchInfo.Count - 1;
		if ( !childrenAreBuds || _computeLeaves )
		{
			for ( int i = 0; i < numChildBranches; ++i )
			{
				// reseeded so EstimateCompute can predict the tree's size (normal branches only, not buds)
				if ( !childrenAreBuds )
				{
					seed += 3;
					_random.Reseed( unchecked((int)seed) );
				}

				// at least one branch (the first) grows near the end of the parent
				float percent;
				if ( !childrenAreBuds && i == 0 )
					percent = _random.GetUniform( IdvMath.Lerp( info.FirstBranch, info.LastBranch, 0.85f ), IdvMath.Lerp( info.FirstBranch, info.LastBranch, 0.95f ) );
				else
					percent = _random.GetUniform( info.FirstBranch, info.LastBranch );

				var (preVertexIndex, betweenPercent) = FillBranch( branch, percent * length );

				float weightAtChild = windWeight;
				if ( level - 1 == _weightLevel || _propagateFlexibility )
					weightAtChild = IdvMath.Lerp( vertices[preVertexIndex].WindWeight, vertices[preVertexIndex + 1].WindWeight, betweenPercent );

				if ( !childrenAreBuds )
				{
					_random.Reseed( unchecked((int)seed) );
					_random.GetUniform( 0.0f, 100.0f );
				}

				var pos = Vec3.Lerp( vertices[preVertexIndex].Pos, vertices[preVertexIndex + 1].Pos, betweenPercent );
				float profilePercent = 1.0f;
				if ( info.LastBranch != info.FirstBranch )
					profilePercent = (percent - info.FirstBranch) / (info.LastBranch - info.FirstBranch);

				if ( childrenAreBuds )
				{
					ComputeBud( branch, size, level, pos, profilePercent, vertices[preVertexIndex].Trans, vertices[preVertexIndex].Direction,
						weightAtChild, windGroup );
				}
				else
				{
					float radiusOfParentAtBranch = IdvMath.Lerp( vertices[preVertexIndex].Radius, vertices[preVertexIndex + 1].Radius, betweenPercent );
					var child = new Branch( branch );
					float combined = combinedPercentOfParent + (1.0f - combinedPercentOfParent) * profilePercent;
					if ( level <= 1 )
						combined = combined * combined;
					ComputeBranch( child, seed, size, level, pos, profilePercent, combined, vertices[preVertexIndex].Trans,
						vertices[preVertexIndex].Direction, weightAtChild, windGroup, radiusOfParentAtBranch );
					if ( !_frondEngine.Enabled || level < _frondEngine.Level )
						branch.Children.Add( child );
				}
			}
		}

		if ( childrenAreBuds )
			_localLeaves.Clear();
		ComputeVolume( branch );
	}

	/// <summary>
	/// CIdvBranch::ComputeBud: a two-vertex stub off the parent at a fixed 60° start angle whose tip becomes a leaf. (Oblivion
	/// sets minimum and maximum bud angles from the TREE record, but this build of ComputeBud does not read them.)
	/// </summary>
	void ComputeBud( Branch parent, float size, int level, Vec3 basePos, float percentOfParent, RotTransform baseTransform, Vec3 zAxis,
		float windWeight, int windGroup )
	{
		var info = _branchInfo[level];
		const float startAngle = 60.0f;
		float length = info.Length.Evaluate( percentOfParent, _random ) * size;
		float segmentLength = length / info.Segments > 0.01 ? length / info.Segments : 0.01f;
		float azimuth = _random.GetUniform( -180.0f, 180.0f );
		var rotAxis = baseTransform * zAxis;

		var firstPos = basePos;
		var firstTrans = baseTransform;
		firstTrans.RotateAxis( azimuth, rotAxis );
		firstTrans.RotateY( startAngle );
		var firstDirection = Out * firstTrans;

		var leafPos = firstPos + (firstDirection * segmentLength);

		var normal = leafPos - firstPos;
		normal.Normalize();

		Vec3 parentDir;
		if ( parent is null || parent.VertexCount == 0 )
		{
			parentDir = normal;
		}
		else
		{
			var basePosition = parent.Vertices[0].Pos;
			// back up to the dimming level if necessary
			if ( _leafInfo.BlossomLevel != 0 )
			{
				int levels = 0;
				var walk = parent;
				while ( walk is not null && levels < _leafInfo.BlossomLevel )
				{
					walk = walk.Parent;
					levels++;
				}
				if ( walk is not null )
					basePosition = walk.Vertices[0].Pos;
			}
			parentDir = leafPos - basePosition;
		}
		parentDir.Normalize();

		MakeLeaf( leafPos, percentOfParent, parent, normal, parentDir, windWeight, windGroup );
	}

	/// <summary>CIdvBranch::BuildBlossomVectors: leaf map indices (texture * 2 and its mirror) split by blossom flag.</summary>
	void BuildBlossomVectors()
	{
		_blossoms.Clear();
		_nonBlossoms.Clear();
		for ( int i = 0; i < _leafTextures.Count; ++i )
		{
			var target = _leafTextures[i].Blossom ? _blossoms : _nonBlossoms;
			target.Add( i * 2 );
			target.Add( i * 2 + 1 );
		}
	}

	/// <summary>
	/// CIdvBranch::IsBlossom. The level walk only runs when the blossom level is 0 (<c>if (!m_nBlossomLevel)</c>), which looks
	/// inverted but is what the reconstruction has; kept as is. The random draw only happens past the blossom distance.
	/// </summary>
	bool IsBlossom( Branch parent, float percentOfParent )
	{
		float testPercent = percentOfParent;
		if ( _leafInfo.BlossomLevel == 0 )
		{
			int levels = 1;
			var walk = parent;
			while ( walk is not null && walk.Parent is not null && levels < _leafInfo.BlossomLevel )
			{
				walk = walk.Parent;
				levels++;
			}
			if ( walk is not null )
				testPercent = walk.PercentOfParent;
		}
		return testPercent > _leafInfo.BlossomDistance && _random.GetUniform( 0.0f, 1.0f ) <= _leafInfo.BlossomWeighting;
	}

	/// <summary>CIdvBranch::MakeLeaf.</summary>
	void MakeLeaf( Vec3 pos, float percent, Branch parent, Vec3 normal, Vec3 parentDir, float windWeight, int windGroup )
	{
		if ( _leafTextures.Count == 0 )
			return;

		int textureIndex;
		bool isBlossom = _blossoms.Count != 0 && IsBlossom( parent, percent );
		if ( isBlossom )
		{
			int index = 0;
			if ( _blossoms.Count > 1 )
				index = (int)((uint)_random.GetUniform( 0.0f, 100000.0f ) % (uint)_blossoms.Count);
			textureIndex = _blossoms[index];
		}
		else
		{
			if ( _nonBlossoms.Count > 1 )
			{
				float random = _random.GetUniform( 0.0f, 1000000.0f );
				int index = (int)((uint)random % (uint)_nonBlossoms.Count);
				textureIndex = _nonBlossoms[index];
			}
			else if ( _nonBlossoms.Count == 0 )
				return;
			else
				textureIndex = _nonBlossoms[0];
		}

		bool valid = _leafInfo.CollisionType switch
		{
			SptLeafInfo.CollisionBranch => RoomForLeaf( pos, textureIndex / 2, _localLeaves ),
			SptLeafInfo.CollisionTree => RoomForLeaf( pos, textureIndex / 2, BillboardLeaves ),
			_ => true,
		};
		if ( !valid )
			return;

		float colorScale = 1.0f;
		if ( _leafInfo.Dimming )
		{
			float cumulativePercent = LeafVertexColorHelp( parent );
			float dimPercent = (1.0f - cumulativePercent) * percent + cumulativePercent;
			dimPercent = dimPercent * dimPercent * dimPercent;
			colorScale = IdvMath.Lerp( dimPercent, 1.0f, 1.0f - _leafDimmingScalar );
		}

		var leaf = new BillboardLeaf( pos, (short)(255.0f * colorScale),
			(int)_random.GetUniform( 0.0f, 10000.0f ) % _leafInfo.NumRockingGroups, windWeight, windGroup );
		BillboardLeaves.Add( leaf );
		if ( _leafInfo.CollisionType == SptLeafInfo.CollisionBranch )
			_localLeaves.Add( leaf );

		var texture = _leafTextures[textureIndex / 2];
		leaf.TextureIndex = (byte)textureIndex;

		// the color variance perturbs the normal (for dynamic lighting)
		Vec3 adjustedNormal;
		if ( normal.Magnitude() < 0.0001 )
			adjustedNormal = parentDir;
		else
			adjustedNormal = Vec3.Lerp( parentDir, normal, texture.ColorVariance );
		adjustedNormal.Normalize();
		leaf.Normal = adjustedNormal;

		// bump mapping: the tangent is the normal, so the binormal (their cross product, normalized) is NaN, as in the game
		var tangent = adjustedNormal;
		leaf.Tangent = tangent;
		var binormal = tangent * adjustedNormal;
		binormal.Normalize();
		leaf.Binormal = binormal;

		// the color itself (for static lighting)
		float offset = _random.GetUniform( -texture.ColorVariance, texture.ColorVariance );
		leaf.SetColor( new Vec3( texture.Color.X + offset, texture.Color.Y + offset, texture.Color.Z + offset ) );
	}

	static float LeafVertexColorHelp( Branch branch )
	{
		if ( branch is not null && branch.Parent is not null )
		{
			float start = LeafVertexColorHelp( branch.Parent );
			return start + (1.0f - start) * branch.PercentOfParent;
		}
		return 0.0f;
	}

	/// <summary>CIdvBranch::RoomForLeaf: no other leaf within the larger leaf side (times the spacing tolerance) on every axis.</summary>
	bool RoomForLeaf( Vec3 pos, int textureIndex, List<BillboardLeaf> leaves )
	{
		if ( _leafTextures.Count == 0 )
			return false;
		var texture = _leafTextures[textureIndex];
		float largerSide = texture.SizeUsed.X > texture.SizeUsed.Y ? texture.SizeUsed.X : texture.SizeUsed.Y;
		largerSide *= _leafInfo.SpacingTolerance;
		for ( int i = 0; i < leaves.Count; ++i )
		{
			var other = leaves[i].Position;
			if ( ((pos.X < other.X + largerSide) && (pos.X > other.X - largerSide)) &&
				 ((pos.Y < other.Y + largerSide) && (pos.Y > other.Y - largerSide)) &&
				 ((pos.Z < other.Z + largerSide) && (pos.Z > other.Z - largerSide)) )
				return false;
		}
		return true;
	}

	/// <summary>CIdvBranch::BuildCrossSection: one ring of vertices around a branch vertex.</summary>
	void BuildCrossSection( Branch branch, in BranchVertex vertex, float branchProgress, float combinedBranchProgress, int segments,
		Vec3 tile, float windWeight, int windGroup, float tileOffset, int level )
	{
		var geometry = BranchGeometry;
		float progress = 0.0f;
		float progressInc = 1.0f / segments;

		// not in the 1.6.0 SDK: branches darken toward the trunk like dimmed leaves (the trunk quadratically)
		float dimPercent = combinedBranchProgress + (1.0f - combinedBranchProgress) * branchProgress;
		if ( level == 0 )
			dimPercent = dimPercent * dimPercent;
		float colorValue = _branchDimmingScalar * dimPercent + (1.0f - _branchDimmingScalar);

		ref readonly var trans = ref vertex.Trans;
		for ( int i = 0; i <= segments; ++i )
		{
			float angle = IdvMath.TwoPi * progress;

			float s = progress * tile.X;
			s += tile.Z * branchProgress;
			float t = (branchProgress + tileOffset) * tile.Y;
			geometry.AddVertexTexCoord0( s, t );

			float cosine = MathF.Cos( angle );
			float sine = MathF.Sin( angle );
			var normal = new Vec3(
				cosine * trans.M10 + sine * trans.M20,
				cosine * trans.M11 + sine * trans.M21,
				cosine * trans.M12 + sine * trans.M22 );

			cosine = MathF.Cos( angle + IdvMath.HalfPi );
			sine = MathF.Sin( angle + IdvMath.HalfPi );
			var tangent = new Vec3(
				cosine * trans.M10 + sine * trans.M20,
				cosine * trans.M11 + sine * trans.M21,
				cosine * trans.M12 + sine * trans.M22 );
			geometry.AddVertexTangent( tangent );
			geometry.AddVertexBinormal( tangent * normal );

			float flareAdjust = 1.0f, flareAdditions = 0.0f;
			for ( int j = 0; j < branch.Flares.Count; ++j )
				flareAdditions += branch.Flares[j].DistanceAt( angle, branchProgress );
			flareAdjust += flareAdditions;

			var position = new Vec3(
				vertex.Pos.X + (normal.X * vertex.Radius),
				vertex.Pos.Y + (normal.Y * vertex.Radius),
				vertex.Pos.Z + (normal.Z * vertex.Radius) );
			if ( flareAdjust != 1.0f )
			{
				var flared = new Vec3(
					vertex.Pos.X + (normal.X * vertex.Radius * flareAdjust),
					vertex.Pos.Y + (normal.Y * vertex.Radius * flareAdjust),
					vertex.Pos.Z + (normal.Z * vertex.Radius * flareAdjust) );
				position = flared;
			}
			geometry.AddVertexCoord( position );
			geometry.AddVertexColor( colorValue, colorValue, colorValue );

			if ( geometry.VertexWeighting )
				geometry.AddVertexWind( windWeight, (byte)windGroup );

			geometry.VertexCounter++;
			progress += progressInc;
		}
	}

	/// <summary>CIdvBranch::ComputeVertexWeight.</summary>
	float ComputeVertexWeight( int level, float progress, float flexibility )
	{
		float weight = 1.0f;
		if ( level == _weightLevel )
			weight -= progress * flexibility;
		return weight;
	}

	static float ComputeHighLevelVertexWeight( float baseWeight, float flexibility ) => IdvMath.Lerp( baseWeight, 0.0f, flexibility );

	/// <summary>CIdvBranch::ComputeVolume: the sum over segments of length * (r1 + r2) (a cross-sectional area, really).</summary>
	static void ComputeVolume( Branch branch )
	{
		if ( branch.Vertices is not null && branch.VertexCount > 1 )
		{
			branch.Volume = 0.0f;
			for ( int i = 0; i < branch.VertexCount - 1; ++i )
			{
				ref var v1 = ref branch.Vertices[i];
				ref var v2 = ref branch.Vertices[i + 1];
				float distance = v1.Pos.Distance( v2.Pos );
				branch.Volume += distance * (v1.Radius + v2.Radius);
			}
		}
	}

	/// <summary>
	/// CIdvBranch::FillBranch: the parent vertex just before the child's growth position, and the fraction toward the next.
	/// A position beyond the last vertex keeps vertex 0 (and extrapolates), as in the C++.
	/// </summary>
	static (int PreVertexIndex, float Percent) FillBranch( Branch branch, float childGrowthPos )
	{
		int pre = 0;
		float percent = 0.0f;
		if ( branch.Vertices is not null && branch.VertexCount >= 2 )
		{
			for ( int i = 1; i < branch.VertexCount; ++i )
			{
				if ( childGrowthPos < branch.Vertices[i].RunningLength )
				{
					pre = i - 1;
					break;
				}
			}
			percent = (childGrowthPos - branch.Vertices[pre].RunningLength) /
				(branch.Vertices[pre + 1].RunningLength - branch.Vertices[pre].RunningLength);
		}
		return (pre, percent);
	}

	/// <summary>CIdvBranch::ComputeFlareEntries, from the C runtime's rand() so the main stream is undisturbed.</summary>
	void ComputeFlareEntries( Branch branch, SptBranchLevel info )
	{
		if ( info.NumFlares == 0 )
			return;
		float initialAngle = _crt.GetRandom( 0.0f, IdvMath.TwoPi );
		float balanceAngle = IdvMath.TwoPi / (info.NumFlares);
		for ( int i = 0; i < info.NumFlares; ++i )
		{
			var flare = new BranchFlare { RadialExponent = 1.0f, LengthExponent = 1.0f };
			flare.Angle = initialAngle + (i * _crt.GetRandom( info.FlareBalance * balanceAngle, balanceAngle ));
			if ( flare.Angle > IdvMath.TwoPi )
				flare.Angle -= IdvMath.TwoPi;
			flare.RadialExponent = info.RadialExponent;
			flare.LengthExponent = info.LengthExponent;
			flare.RadialInfluence = IdvMath.Deg2Rad( _crt.GetRandom( info.RadialInfluence - info.RadialInfluenceVariance, info.RadialInfluence + info.RadialInfluenceVariance ) );
			flare.LengthInfluence = _crt.GetRandom( info.LengthDistance - info.LengthVariance, info.LengthDistance + info.LengthVariance );
			flare.Distance = _crt.GetRandom( info.RadialDistance - info.RadialVariance, info.RadialDistance + info.RadialVariance );
			branch.Flares.Add( flare );
		}
	}

	/// <summary>
	/// CIdvBranch::ComputeBranchNormals: per vertex, (ring neighbour difference) × (lengthwise neighbour difference), both
	/// normalized; appended in vertex order after the branch's rings. Where a ring collapses (radius 0) this is NaN.
	/// </summary>
	void ComputeBranchNormals( Branch branch )
	{
		var geometry = BranchGeometry;
		int segments = branch.CrossSectionSegments;
		for ( int i = 0; i < branch.VertexCount; ++i )
		{
			int nBase = i * (segments + 1);
			for ( int j = 0; j <= segments; ++j )
			{
				int horizPrev = j == 0 ? nBase + segments - 1 : nBase + j - 1;
				int horizNext = j == segments ? nBase + 1 : nBase + j + 1;
				horizPrev += branch.StartingOffset;
				horizNext += branch.StartingOffset;
				var hp = geometry.GetVertexCoord( horizPrev );
				var hn = geometry.GetVertexCoord( horizNext );
				var horiz = new Vec3( hn.X - hp.X, hn.Y - hp.Y, hn.Z - hp.Z );
				horiz.Normalize();

				int vertPrev = i == 0 ? nBase + j : ((i - 1) * (segments + 1)) + j;
				int vertNext = i == branch.VertexCount - 1 ? nBase + j : ((i + 1) * (segments + 1)) + j;
				vertPrev += branch.StartingOffset;
				vertNext += branch.StartingOffset;
				var vp = geometry.GetVertexCoord( vertPrev );
				var vn = geometry.GetVertexCoord( vertNext );
				var vert = new Vec3( vn.X - vp.X, vn.Y - vp.Y, vn.Z - vp.Z );
				vert.Normalize();

				geometry.AddVertexNormal( horiz * vert );
				geometry.VertexCounter++;
			}
		}
	}

	/// <summary>CIdvBranch::ComputeLod: the branch's strip again (every branch LOD shares one vertex table).</summary>
	static void ComputeLod( Branch branch, int lod, IndexedGeometry geometry )
	{
		int segments = branch.CrossSectionSegments;
		if ( segments < 2 )
			return;
		int targetCrossSection = segments;
		float crossSectionStep = targetCrossSection == 0 ? 1.0f : (float)segments / targetCrossSection;
		int targetVertexCount = branch.VertexCount;
		int indexCount = (targetVertexCount - 1) * (2 + 2 * (targetCrossSection + 1));
		var strip = new ushort[indexCount];
		geometry.AddStrip( lod, strip, (ushort)indexCount );
		int index = 0;
		float crossSectionIndex = 0.0f;
		int offset = branch.StartingOffset;
		for ( int i = 0; i < targetVertexCount - 1; ++i )
		{
			int loopAround = (int)crossSectionIndex;
			strip[index++] = (ushort)(offset + (segments + 1) + (int)crossSectionIndex);
			strip[index++] = (ushort)(offset + (int)crossSectionIndex);
			crossSectionIndex += crossSectionStep;
			for ( int j = 1; j < targetCrossSection; ++j )
			{
				strip[index++] = (ushort)(offset + (segments + 1) + (int)crossSectionIndex);
				strip[index++] = (ushort)(offset + (int)crossSectionIndex);
				crossSectionIndex += crossSectionStep;
			}
			strip[index++] = (ushort)(offset + (segments + 1) + loopAround + segments);
			strip[index++] = (ushort)(offset + loopAround + segments);
			crossSectionIndex = (float)(loopAround + (segments + 1));
			strip[index++] = (ushort)(offset + (segments + 1) + loopAround);
			strip[index++] = (ushort)(offset + (segments + 1) + loopAround);
		}
		geometry.AdvanceStripCounter();
	}

	static void BuildBranchVector( Branch branch, List<Branch> all )
	{
		all.Add( branch );
		foreach ( var child in branch.Children )
			BuildBranchVector( child, all );
	}

	/// <summary>
	/// CTreeEngine::BuildBranchLods: drop the smallest branches first. Branches above (1 - large percent) of the largest are
	/// kept at every level; the rest get a fuzzy volume and are sorted largest first. Each LOD takes branches in that order
	/// until their volume reaches a target between the max and min volume percents. (std::sort is not stable; ties here keep
	/// their tree order, which can differ from MSVC's introsort for equal volumes.)
	/// </summary>
	public void BuildBranchLods( int numBranchLodLevels, float maxVolumePercent, float minVolumePercent, float fuzziness, float largeBranchPercent )
	{
		var geometry = BranchGeometry;
		var all = new List<Branch>();
		if ( Trunk is not null && geometry.VertexCount > 0 )
			BuildBranchVector( Trunk, all );

		float totalVolume = 0.0f;
		float largestVolume = 0.0f;
		for ( int i = 0; i < all.Count; ++i )
		{
			float volume = all[i].Volume;
			totalVolume += volume;
			if ( volume > largestVolume )
				largestVolume = volume;
		}

		float savePercent = 1.0f - largeBranchPercent;
		var saved = new List<Branch>();
		for ( int i = 0; i < all.Count; ++i )
		{
			float volume = all[i].Volume;
			if ( volume > largestVolume * savePercent )
			{
				saved.Add( all[i] );
				all.RemoveAt( i-- );
			}
			else
			{
				float fuzz = _random.GetUniform( 0.0f, fuzziness ), oneMinusFuzziness = 1.0f - fuzz;
				volume = (oneMinusFuzziness * volume) + (fuzz * largestVolume);
				volume = MathF.Max( volume, 0.0f );
				all[i].FuzzyVolume = volume;
			}
		}

		all = all.OrderByDescending( b => b.FuzzyVolume ).ToList();
		saved = saved.OrderByDescending( b => b.FuzzyVolume ).ToList();
		for ( int i = 0; i < saved.Count; ++i )
			all.Insert( 0, saved[i] );

		for ( int lod = 0; lod < numBranchLodLevels; ++lod )
		{
			if ( lod == 0 )
				geometry.DeleteLodStrip( 0 );

			float percent = numBranchLodLevels < 2 ? 1.0f : IdvMath.Lerp( maxVolumePercent, minVolumePercent, lod / (float)(numBranchLodLevels - 1) );
			float targetVolume = percent * totalVolume;

			int branchCount = 0;
			float lodVolume = 0.0f;
			for ( int j = 0; j < all.Count && lodVolume < targetVolume; ++j )
			{
				lodVolume += all[j].Volume;
				branchCount++;
			}

			geometry.ResetStripCounter( lod );
			if ( lod == 0 && branchCount == 0 )
				geometry.AddStrip( 0, null, 0 );
			else
				for ( int k = 0; k < branchCount; ++k )
					ComputeLod( all[k], lod, geometry );
		}
	}
}

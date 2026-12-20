// Ported from SpeedTreeRT (IDV) as reconstructed in tes4decomp-public; see THIRD_PARTY.md
using System;
using System.Collections.Generic;

namespace Oblivion.Formats.SpeedTree;

using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

/// <summary>
/// What the game sets on a CSpeedTreeRT before Compute (BSTreeManager's constructor, BSTreeModel::InitFromBase and
/// ApplyBaseObject). The defaults are Oblivion's; <see cref="ForTree"/> fills in the TREE record's values.
/// </summary>
public sealed class SpeedTreeSettings
{
	/// <summary>
	/// The seed passed to Compute (TESObjectREFR::GetSeed). 1 keeps the file's seed. 0 makes SpeedTreeRT pick a time-based
	/// random seed, which cannot be reproduced; here 0 also keeps the file's seed.
	/// </summary>
	public uint Seed { get; init; } = 1;

	/// <summary>fTreeSizeConversion (BSTreeManager, default 10): the file's size and size variance are multiplied by it.</summary>
	public float SizeConversion { get; init; } = 10.0f;

	/// <summary>The TREE record's branch dimming (0..1; other values are ignored, as by the game).</summary>
	public float BranchDimming { get; init; } = -1.0f;

	/// <summary>The TREE record's leaf dimming (0..1; other values leave the file's dimming scalar).</summary>
	public float LeafDimming { get; init; } = -1.0f;

	/// <summary>The TREE record's leaf angles. SpeedTreeRT stores them but this build's ComputeBud never reads them.</summary>
	public float MinimumBudAngle { get; init; } = -1.0f;
	public float MaximumBudAngle { get; init; } = -1.0f;

	/// <summary>CSpeedTreeRT::SetTextureFlip (true in Oblivion): stored T coordinates are negated.</summary>
	public bool TextureFlip { get; init; } = true;

	/// <summary>Leaf rocking groups; null for the game's rule (2 with up to three leaf maps, else 1).</summary>
	public int? LeafRockingGroups { get; init; }

	/// <summary>The wind matrix range the geometry's wind groups fold into (SetLocalMatrices(0, 4)).</summary>
	public int WindMatrixStart { get; init; } = 0;
	public int WindMatrixSpan { get; init; } = 4;

	/// <summary>The value SpeedTreeRT uses for the branch dimming scalar when the record's is out of range (it is left unset there).</summary>
	public const float DefaultBranchDimming = 0.0f;

	public static SpeedTreeSettings ForTree( uint seed, float branchDimming, float leafDimming, float minimumLeafAngle, float maximumLeafAngle ) => new()
	{
		Seed = seed,
		BranchDimming = branchDimming,
		LeafDimming = leafDimming,
		MinimumBudAngle = minimumLeafAngle,
		MaximumBudAngle = maximumLeafAngle,
	};
}

/// <summary>The geometry of one computed tree (SpeedTree units: Oblivion units, Z up, the tree's base at the origin).</summary>
public sealed class SpeedTreeGeometry
{
	/// <summary>The seed the tree was grown from (after SetSeed's 0/1 rules).</summary>
	public int Seed { get; init; }
	/// <summary>The size drawn from [size - variance, size + variance] (after the size conversion).</summary>
	public float TreeSize { get; init; }
	public SpeedTreeMesh Branches { get; init; }
	/// <summary>Frond geometry. Oblivion computes it but never draws it.</summary>
	public SpeedTreeMesh Fronds { get; init; }
	public SpeedTreeLeaves Leaves { get; init; }
	public SpeedTreeTextures Textures { get; init; }
	/// <summary>The extents of branches, fronds and leaves (leaves padded by their longest corner distance), as Compute stores them.</summary>
	public Vector3 BoundsMin { get; init; }
	public Vector3 BoundsMax { get; init; }
	/// <summary>Twice the largest horizontal corner distance of the bounds (STS_BB_SIZE).</summary>
	public float BillboardSize { get; init; }
	/// <summary>Trunk base diameter and first-branch height (GetTrunkWidth/GetTrunkLength).</summary>
	public float TrunkWidth { get; init; }
	public float TrunkLength { get; init; }
}

/// <summary>GetTextures: file names without paths, as stored in the .spt.</summary>
public sealed class SpeedTreeTextures
{
	public string Branch { get; init; }
	public IReadOnlyList<string> Leaves { get; init; }
	public IReadOnlyList<string> Fronds { get; init; }
	public string SelfShadow { get; init; }
	public string Composite { get; init; }
}

/// <summary>
/// Indexed branch or frond geometry: one vertex table shared by every discrete LOD, each LOD one composite triangle strip
/// (as Compute with composite strips leaves it) plus the same as a triangle list.
/// </summary>
public sealed class SpeedTreeMesh
{
	public Vector3[] Positions { get; init; }
	/// <summary>Normals. For branches, NaN normals (collapsed rings) are replaced by +Z, as BSTreeModel does.</summary>
	public Vector3[] Normals { get; init; }
	public Vector3[] Tangents { get; init; }
	public Vector3[] Binormals { get; init; }
	/// <summary>Texture coordinates; T is negated when texture flip is on (Oblivion).</summary>
	public Vector2[] TexCoords { get; init; }
	/// <summary>Packed colors 0xAABBGGRR (r in the low byte). Branches are gray: the dimming value in each channel.</summary>
	public uint[] Colors { get; init; }
	/// <summary>Wind weight per vertex (0 = rigid), as SpeedTree hands it out (1 - computed weight).</summary>
	public float[] WindWeights { get; init; }
	public byte[] WindMatrixIndices { get; init; }
	public IReadOnlyList<SpeedTreeMeshLod> Lods { get; init; }

	public int VertexCount => Positions.Length;

	/// <summary>The value BSTreeModel feeds the branch shader in the wind vector's z: the green byte of the color / 255.</summary>
	public float GetDimming( int vertex ) => ((Colors[vertex] >> 8) & 0xff) / 255.0f;
}

public sealed class SpeedTreeMeshLod
{
	/// <summary>The composite strip (empty when the LOD has no geometry).</summary>
	public ushort[] Strip { get; init; }
	/// <summary>The strip as a triangle list: degenerate triangles dropped, odd triangles swapped to keep the winding.</summary>
	public int[] Triangles { get; init; }
	public int TriangleCount => Triangles.Length / 3;
}

/// <summary>
/// The leaves: per LOD the leaf cards (a center, a cluster, a color, a normal, wind data) plus the tables the leaf shader
/// places the four corners of every card from. Cards are camera-facing in the game: the corner offsets lie in the YZ plane
/// (x = 0) and the shader rotates them toward the camera.
/// </summary>
public sealed class SpeedTreeLeaves
{
	/// <summary>Leaf maps in the file (each also has an S-mirrored copy, so leaf map indices run to twice this).</summary>
	public int TextureCount { get; init; }
	public int RockingGroups { get; init; }
	/// <summary>
	/// GetLeafBillboardTable: the corner table of LOD 0, 4 floats (x, y, z, 0) per corner, 4 corners per cluster, cluster =
	/// leaf map index * rocking groups + angle index. The game uploads this one table and scales it per LOD by the size
	/// adjustment in the wind vector's w.
	/// </summary>
	public float[] BillboardTable => BillboardTables.Count > 0 ? BillboardTables[0] : [];
	/// <summary>The corner table computed for each LOD (CLeafGeometry::Update, already scaled by that LOD's size).</summary>
	public IReadOnlyList<float[]> BillboardTables { get; init; }
	/// <summary>Texture coordinates per leaf map index: 8 floats (four s, t corners); embedded composite coordinates are T-flipped.</summary>
	public float[] TexCoordTable { get; init; }
	/// <summary>GetLeafLodSizeAdjustments: 1 + leaf size increase factor * LOD.</summary>
	public float[] LodSizeAdjustments { get; init; }
	/// <summary>BSTreeModel's flip: when any two leaf textures differ, card vertex k takes T from corner 3 - k.</summary>
	public bool FlipCardT { get; init; }
	public IReadOnlyList<SpeedTreeLeafLod> Lods { get; init; }

	/// <summary>A corner offset of a cluster from LOD <paramref name="lod"/>'s table.</summary>
	public Vector3 GetCorner( int lod, int cluster, int corner )
	{
		var table = BillboardTables[lod];
		int i = (cluster * 4 + corner) * 4;
		return new Vector3( table[i], table[i + 1], table[i + 2] );
	}

	/// <summary>
	/// The leaf vertex stream BSTreeModel::CreateLeafGeometry uploads for one LOD: four vertices per card at its center, the
	/// card normal, texture coordinates, and the wind vector (wind weight, wind matrix * 4, corner index + alpha, LOD size)
	/// from which the shader picks the corner (cluster * 4 + (k + 2) % 4) in the billboard table; six indices per card.
	/// </summary>
	public SpeedTreeLeafCards BuildCards( int lod )
	{
		var leaves = Lods[lod];
		int count = leaves.Count;
		var cards = new SpeedTreeLeafCards
		{
			Positions = new Vector3[count * 4],
			Normals = new Vector3[count * 4],
			TexCoords = new Vector2[count * 4],
			WindInfo = new Vector4[count * 4],
			Indices = new ushort[count * 6],
		};
		float size = LodSizeAdjustments[lod];
		for ( int i = 0; i < count; i++ )
		{
			int v = i * 4;
			float alpha = ((leaves.Colors[i] >> 8) & 0xff) / 255.0f;
			if ( alpha >= 1.0f )
				alpha = 0.99f;
			int tc = leaves.LeafMapIndices[i] * 8;
			for ( int k = 0; k < 4; k++ )
			{
				cards.Positions[v + k] = leaves.Centers[i];
				cards.Normals[v + k] = leaves.Normals[i];
				cards.TexCoords[v + k] = FlipCardT
					? new Vector2( TexCoordTable[tc + k * 2], TexCoordTable[tc + (3 - k) * 2 + 1] )
					: new Vector2( TexCoordTable[tc + k * 2], TexCoordTable[tc + k * 2 + 1] );
				float corner = (float)(leaves.ClusterIndices[i] * 4 + (k + 2) % 4) + alpha;
				cards.WindInfo[v + k] = new Vector4( leaves.WindWeights[i], (float)(leaves.WindMatrixIndices[i] * 4), corner, size );
			}
			int n = i * 6;
			cards.Indices[n] = (ushort)(v + 3);
			cards.Indices[n + 1] = (ushort)(v + 1);
			cards.Indices[n + 2] = (ushort)(v + 2);
			cards.Indices[n + 3] = (ushort)v;
			cards.Indices[n + 4] = (ushort)(v + 1);
			cards.Indices[n + 5] = (ushort)(v + 3);
		}
		return cards;
	}
}

/// <summary>One leaf LOD (CSpeedTreeRT::SGeometry::SLeaf), one entry per card.</summary>
public sealed class SpeedTreeLeafLod
{
	public int Count => Centers.Length;
	public Vector3[] Centers { get; init; }
	public Vector3[] Normals { get; init; }
	public Vector3[] Tangents { get; init; }
	/// <summary>Binormals: NaN in SpeedTreeRT (the cross product of the normal with itself, normalized). The game ignores them.</summary>
	public Vector3[] Binormals { get; init; }
	/// <summary>Packed 0xAABBGGRR leaf colors (dimmed and varied).</summary>
	public uint[] Colors { get; init; }
	/// <summary>Leaf map index: leaf texture * 2, +1 for the S-mirrored copy. Indexes <see cref="SpeedTreeLeaves.TexCoordTable"/>.</summary>
	public byte[] LeafMapIndices { get; init; }
	/// <summary>Leaf map index * rocking groups + angle index: the card's corner set in the billboard table.</summary>
	public byte[] ClusterIndices { get; init; }
	public byte[] AngleIndices { get; init; }
	public float[] WindWeights { get; init; }
	public byte[] WindMatrixIndices { get; init; }
}

/// <summary>The leaf vertex stream of one LOD as the game builds it (see <see cref="SpeedTreeLeaves.BuildCards"/>).</summary>
public sealed class SpeedTreeLeafCards
{
	public Vector3[] Positions { get; init; }
	public Vector3[] Normals { get; init; }
	public Vector2[] TexCoords { get; init; }
	public Vector4[] WindInfo { get; init; }
	public ushort[] Indices { get; init; }
}

/// <summary>
/// CSpeedTreeRT::Compute as Oblivion drives it: CTreeEngine::Compute (seed, size, branches, buds, leaves, branch LODs, leaf
/// LODs), CFrondEngine::Compute, the leaf tables (SIdvLeafInfo::InitTables, CLeafGeometry::Init/Update) with the embedded
/// composite texture coordinates, composite strips, and extents.
/// </summary>
public static class SpeedTreeGenerator
{
	public static SpeedTreeGeometry Compute( SpeedTreeFile file, SpeedTreeSettings settings )
	{
		settings ??= new SpeedTreeSettings();
		var random = new IdvRandom();
		var crt = new CrtRandom();

		// the leaf info the engine works on (Compute rewrites the leaf sizes)
		var textures = new List<SptLeafTexture>( file.LeafInfo.Textures.Count );
		foreach ( var texture in file.LeafInfo.Textures ) textures.Add( texture.Clone() );
		var leafInfo = file.LeafInfo;
		int rockingGroups = settings.LeafRockingGroups ?? (textures.Count <= 3 ? 2 : 1);
		if ( rockingGroups == 0 ) rockingGroups = 1;
		var effectiveLeafInfo = new SptLeafInfo
		{
			Dimming = leafInfo.Dimming,
			DimmingScalar = settings.LeafDimming is >= 0.0f and <= 1.0f ? settings.LeafDimming : leafInfo.DimmingScalar,
			CollisionType = leafInfo.CollisionType,
			Textures = textures,
			SpacingTolerance = leafInfo.SpacingTolerance,
			BlossomDistance = leafInfo.BlossomDistance,
			BlossomWeighting = leafInfo.BlossomWeighting,
			BlossomLevel = leafInfo.BlossomLevel,
			NumRockingGroups = rockingGroups,
			NumLeafLodLevels = leafInfo.NumLeafLodLevels,
		};
		float branchDimming = settings.BranchDimming is >= 0.0f and <= 1.0f ? settings.BranchDimming : SpeedTreeSettings.DefaultBranchDimming;

		// SetTreeSize (only for sizes above 0)
		float size = file.Size, sizeVariance = file.SizeVariance;
		if ( file.Size * settings.SizeConversion > 0.0f )
		{
			size = file.Size * settings.SizeConversion;
			sizeVariance = file.SizeVariance * settings.SizeConversion;
		}

		// CTreeEngine::SetSeed
		int seed = settings.Seed > 1 ? unchecked((int)settings.Seed) : file.Seed;

		bool textureFlip = settings.TextureFlip;
		var branchGeometry = new IndexedGeometry( true, settings.WindMatrixStart, settings.WindMatrixSpan, textureFlip );
		var frondGeometry = new IndexedGeometry( true, settings.WindMatrixStart, settings.WindMatrixSpan, textureFlip, retainTexCoords: true );
		var frondEngine = new FrondEngine( file.Fronds );

		// CTreeEngine::Compute
		bool computeLeaves = file.StoredLeafLods is null;
		random.Reseed( seed );
		float treeSize = random.GetUniform( size - sizeVariance, size + sizeVariance );
		crt.Srand( unchecked((uint)file.FlareSeed) );
		if ( size > 0.0f )
		{
			foreach ( var texture in textures )
			{
				texture.SizeUsed.X = size * texture.Size.X;
				texture.SizeUsed.Y = size * texture.Size.Y;
			}
		}
		random.Reseed( seed );
		branchGeometry.SetNumLodLevels( file.NumBranchLodLevels );
		branchGeometry.ResetStripCounter( 0 );

		var engine = new TreeEngine( random, crt, file.BranchLevels, effectiveLeafInfo, textures, branchDimming, effectiveLeafInfo.DimmingScalar,
			file.BranchesWeightLevel, computeLeaves, file.PropagateFlexibility ?? false, frondEngine, branchGeometry );
		engine.ComputeTrunk( seed, treeSize );
		engine.BuildBranchLods( file.NumBranchLodLevels, file.MaxBranchVolumePercent, file.MinBranchVolumePercent,
			file.BranchReductionFuzziness, file.LargeBranchPercent );

		int numLeafLods = effectiveLeafInfo.NumLeafLodLevels;
		var leafLods = new List<List<BillboardLeaf>>();
		if ( computeLeaves )
		{
			// CTreeEngine::BuildLeafLods
			float largestLeaf = -1.0f;
			foreach ( var texture in textures )
			{
				float largestSide = texture.SizeUsed.X > texture.SizeUsed.Y ? texture.SizeUsed.X : texture.SizeUsed.Y;
				if ( largestSide * effectiveLeafInfo.SpacingTolerance > largestLeaf )
					largestLeaf = largestSide * effectiveLeafInfo.SpacingTolerance;
			}
			if ( largestLeaf == -1.0f )
				largestLeaf = 10.0f;
			if ( numLeafLods > 0 )
			{
				leafLods.Add( engine.BillboardLeaves );
				for ( int j = 1; j < numLeafLods; ++j )
				{
					float sizeMultiplier = 1.0f + file.LeafSizeIncreaseFactor * (float)j;
					var lod = new LeafLodEngine( textures, largestLeaf * 10.0f, file.LeafReductionPercentage, sizeMultiplier );
					leafLods.Add( lod.ComputeNextLevel( leafLods[j - 1], random ) );
				}
			}
		}
		else
		{
			foreach ( var stored in file.StoredLeafLods )
			{
				var copy = new List<BillboardLeaf>( stored.Count );
				foreach ( var leaf in stored ) copy.Add( leaf.Clone() );
				leafLods.Add( copy );
			}
		}

		// CFrondEngine::Compute
		frondEngine.Compute( frondGeometry, random );

		// SIdvLeafInfo::InitTables (its time offsets only feed leaf rocking, which the game does on the GPU)
		int numTextures = textures.Count;
		var texCoordTable = new float[4 * 2 * 2 * numTextures];
		for ( int i = 0; i < 2 * numTextures; ++i )
			((ReadOnlySpan<float>)[0.0f, 1.0f, 1.0f, 1.0f, 1.0f, 0.0f, 0.0f, 0.0f]).CopyTo( texCoordTable.AsSpan( i * 8 ) );

		// embedded composite coordinates: CLeafGeometry::SetTextureCoords and CFrondEngine::SetTextureCoords
		if ( file.HasEmbeddedTexCoords )
		{
			float sign = textureFlip ? -1.0f : 1.0f;
			var leafCoords = file.EmbeddedLeafTexCoords;
			for ( int i = 0; i < leafCoords.Length / 8 && i < numTextures; ++i )
			{
				var tc = leafCoords.AsSpan( i * 8, 8 );
				var entry = texCoordTable.AsSpan( (i * 2) * 8, 8 );
				entry[0] = tc[0]; entry[1] = sign * tc[1]; entry[2] = tc[2]; entry[3] = sign * tc[3];
				entry[4] = tc[4]; entry[5] = sign * tc[5]; entry[6] = tc[6]; entry[7] = sign * tc[7];
				entry = texCoordTable.AsSpan( (i * 2 + 1) * 8, 8 );
				entry[0] = tc[2]; entry[1] = sign * tc[1]; entry[2] = tc[0]; entry[3] = sign * tc[3];
				entry[4] = tc[6]; entry[5] = sign * tc[5]; entry[6] = tc[4]; entry[7] = sign * tc[7];
			}
			var frondCoords = file.EmbeddedFrondTexCoords;
			for ( int i = 0; i < frondCoords.Length / 8; ++i )
				frondEngine.SetTextureCoords( frondGeometry, i, frondCoords.AsSpan( i * 8, 8 ), textureFlip );
		}

		branchGeometry.CombineStrips( false );
		frondGeometry.CombineStrips( false );

		// CLeafGeometry::Update for every LOD (Oblivion's build stores the quads as laid out, without billboarding)
		var billboardTables = new List<float[]>( numLeafLods );
		for ( int lod = 0; lod < numLeafLods; lod++ )
			billboardTables.Add( BuildBillboardTable( textures, rockingGroups, lod, file.LeafSizeIncreaseFactor ) );

		var lodSizes = new float[numLeafLods];
		for ( int i = 0; i < numLeafLods; ++i )
			lodSizes[i] = 1.0f + file.LeafSizeIncreaseFactor * (float)i;

		var leafOutput = new List<SpeedTreeLeafLod>( leafLods.Count );
		for ( int lod = 0; lod < numLeafLods && lod < leafLods.Count; lod++ )
			leafOutput.Add( BuildLeafLod( leafLods[lod], rockingGroups, settings ) );

		bool flipCardT = false;
		for ( int i = 0; i < numTextures; i++ )
			for ( int j = i + 1; j < numTextures; j++ )
				if ( !string.Equals( textures[i].Filename, textures[j].Filename, StringComparison.Ordinal ) )
					flipCardT = true;

		// extents: branches, leaves (padded by their longest corner distance), fronds
		var min = new Vec3( float.MaxValue, float.MaxValue, float.MaxValue );
		var max = new Vec3( -float.MaxValue, -float.MaxValue, -float.MaxValue );
		void Include( Vec3 p )
		{
			if ( p.X < min.X ) min.X = p.X;
			if ( p.Y < min.Y ) min.Y = p.Y;
			if ( p.Z < min.Z ) min.Z = p.Z;
			if ( p.X > max.X ) max.X = p.X;
			if ( p.Y > max.Y ) max.Y = p.Y;
			if ( p.Z > max.Z ) max.Z = p.Z;
		}
		for ( int i = 0; i < branchGeometry.VertexCount; i++ ) Include( branchGeometry.GetVertexCoord( i ) );
		var longestDiagonal = new float[numTextures];
		for ( int i = 0; i < numTextures; ++i )
		{
			var dimensions = textures[i].SizeUsed;
			var scaledOrigin = new Vec3( textures[i].Origin.X * dimensions.X, textures[i].Origin.Y * dimensions.Y, 0.0f );
			float longest = 0.0f;
			foreach ( var corner in (ReadOnlySpan<Vec3>)[new( 0.0f, 0.0f, 0.0f ), new( dimensions.X, 0.0f, 0.0f ), new( dimensions.X, dimensions.Y, 0.0f ), new( 0.0f, dimensions.Y, 0.0f )] )
				if ( scaledOrigin.Distance( corner ) > longest )
					longest = scaledOrigin.Distance( corner );
			longestDiagonal[i] = longest;
		}
		for ( int lod = 0; lod < numLeafLods && lod < leafLods.Count; lod++ )
		{
			foreach ( var leaf in leafLods[lod] )
			{
				var c = leaf.Position;
				float side = longestDiagonal[leaf.TextureIndex / 2];
				Include( new Vec3( c.X + side, c.Y, c.Z ) );
				Include( new Vec3( c.X - side, c.Y, c.Z ) );
				Include( new Vec3( c.X, c.Y + side, c.Z ) );
				Include( new Vec3( c.X, c.Y - side, c.Z ) );
				Include( new Vec3( c.X, c.Y, c.Z + side ) );
				Include( new Vec3( c.X, c.Y, c.Z - side ) );
			}
		}
		for ( int i = 0; i < frondGeometry.VertexCount; i++ ) Include( frondGeometry.GetVertexCoord( i ) );

		var origin = new Vec3( 0.0f, 0.0f, 0.0f );
		float dimension = origin.Distance( new Vec3( min.X, min.Y, 0.0f ) );
		dimension = MathF.Max( dimension, origin.Distance( new Vec3( min.X, max.Y, 0.0f ) ) );
		dimension = MathF.Max( dimension, origin.Distance( new Vec3( max.X, min.Y, 0.0f ) ) );
		dimension = MathF.Max( dimension, origin.Distance( new Vec3( max.X, max.Y, 0.0f ) ) );

		return new SpeedTreeGeometry
		{
			Seed = seed,
			TreeSize = treeSize,
			Branches = BuildMesh( branchGeometry, replaceNaNNormals: true ),
			Fronds = BuildMesh( frondGeometry, replaceNaNNormals: false ),
			Leaves = new SpeedTreeLeaves
			{
				TextureCount = numTextures,
				RockingGroups = rockingGroups,
				BillboardTables = billboardTables,
				TexCoordTable = texCoordTable,
				LodSizeAdjustments = lodSizes,
				FlipCardT = flipCardT,
				Lods = leafOutput,
			},
			Textures = new SpeedTreeTextures
			{
				Branch = file.BranchTextureFilename,
				Leaves = file.LeafTextureFilenames,
				Fronds = file.FrondTextureFilenames,
				SelfShadow = file.SelfShadowFilename,
				Composite = file.HasEmbeddedTexCoords ? file.CompositeFilename : null,
			},
			BoundsMin = min.ToNumerics(),
			BoundsMax = max.ToNumerics(),
			BillboardSize = dimension * 2.0f,
			TrunkWidth = branchGeometry.TrunkWidth,
			TrunkLength = branchGeometry.TrunkLength,
		};
	}

	/// <summary>CLeafGeometry::Update's corner table for one LOD: per leaf map index and rocking group, four corners (x, y, z, 0).</summary>
	static float[] BuildBillboardTable( List<SptLeafTexture> textures, int rockingGroups, int lod, float sizeIncreaseFactor )
	{
		var table = new float[textures.Count * 2 * rockingGroups * 16];
		float sizeMultiplier = 1.0f;
		if ( lod > 0 )
			sizeMultiplier = 1.0f + sizeIncreaseFactor * (float)lod;
		for ( int i = 0; i < textures.Count * 2; ++i )
		{
			var origin = textures[i / 2].Origin;
			if ( i % 2 == 0 ) // the mirrored leaf flips the origin's x
				origin.X = 1.0f - origin.X;
			var size = textures[i / 2].SizeUsed;
			var p1 = new Vec3( 0.0f, sizeMultiplier * (1.0f - origin.X) * size.X, sizeMultiplier * (1.0f - origin.Y) * size.Y );
			var p2 = new Vec3( 0.0f, sizeMultiplier * -(origin.X * size.X), p1.Z );
			var p3 = new Vec3( 0.0f, p2.Y, sizeMultiplier * -(origin.Y * size.Y) );
			var p4 = new Vec3( 0.0f, p1.Y, p3.Z );
			for ( int j = 0; j < rockingGroups; ++j )
			{
				int at = i * (rockingGroups * 16) + j * 16;
				foreach ( var corner in (ReadOnlySpan<Vec3>)[p1, p2, p3, p4] )
				{
					table[at] = corner.X;
					table[at + 1] = corner.Y;
					table[at + 2] = corner.Z;
					at += 4;
				}
			}
		}
		return table;
	}

	/// <summary>CLeafGeometry::InitLods for one LOD.</summary>
	static SpeedTreeLeafLod BuildLeafLod( List<BillboardLeaf> leaves, int rockingGroups, SpeedTreeSettings settings )
	{
		int count = leaves.Count;
		var lod = new SpeedTreeLeafLod
		{
			Centers = new Vector3[count],
			Normals = new Vector3[count],
			Tangents = new Vector3[count],
			Binormals = new Vector3[count],
			Colors = new uint[count],
			LeafMapIndices = new byte[count],
			ClusterIndices = new byte[count],
			AngleIndices = new byte[count],
			WindWeights = new float[count],
			WindMatrixIndices = new byte[count],
		};
		for ( int i = 0; i < count; i++ )
		{
			var leaf = leaves[i];
			lod.Centers[i] = leaf.Position.ToNumerics();
			lod.Normals[i] = leaf.Normal.ToNumerics();
			lod.Tangents[i] = leaf.Tangent.ToNumerics();
			lod.Binormals[i] = leaf.Binormal.ToNumerics();
			lod.Colors[i] = leaf.Color;
			lod.LeafMapIndices[i] = leaf.TextureIndex;
			lod.ClusterIndices[i] = (byte)(leaf.TextureIndex * rockingGroups + leaf.AngleIndex);
			lod.AngleIndices[i] = leaf.AngleIndex;
			lod.WindWeights[i] = 1.0f - leaf.WindWeight;
			lod.WindMatrixIndices[i] = (byte)((byte)settings.WindMatrixStart + leaf.WindGroupByte % (byte)settings.WindMatrixSpan);
		}
		return lod;
	}

	static SpeedTreeMesh BuildMesh( IndexedGeometry geometry, bool replaceNaNNormals )
	{
		int count = geometry.VertexCount;
		var positions = new Vector3[count];
		var normals = new Vector3[count];
		var tangents = new Vector3[count];
		var binormals = new Vector3[count];
		var texCoords = new Vector2[count];
		for ( int i = 0; i < count; i++ )
		{
			positions[i] = new Vector3( geometry.Coords[i * 3], geometry.Coords[i * 3 + 1], geometry.Coords[i * 3 + 2] );
			if ( i * 3 + 2 < geometry.Normals.Count )
				normals[i] = new Vector3( geometry.Normals[i * 3], geometry.Normals[i * 3 + 1], geometry.Normals[i * 3 + 2] );
			if ( replaceNaNNormals && (float.IsNaN( normals[i].X ) || float.IsNaN( normals[i].Y ) || float.IsNaN( normals[i].Z )) )
				normals[i] = Vector3.UnitZ;
			if ( i * 3 + 2 < geometry.Tangents.Count )
				tangents[i] = new Vector3( geometry.Tangents[i * 3], geometry.Tangents[i * 3 + 1], geometry.Tangents[i * 3 + 2] );
			if ( i * 3 + 2 < geometry.Binormals.Count )
				binormals[i] = new Vector3( geometry.Binormals[i * 3], geometry.Binormals[i * 3 + 1], geometry.Binormals[i * 3 + 2] );
			if ( i * 2 + 1 < geometry.TexCoords0.Count )
				texCoords[i] = new Vector2( geometry.TexCoords0[i * 2], geometry.TexCoords0[i * 2 + 1] );
		}

		var lods = new List<SpeedTreeMeshLod>( geometry.NumLodLevels );
		for ( int lod = 0; lod < geometry.NumLodLevels; lod++ )
		{
			ushort[] strip = [];
			if ( geometry.GetNumStrips( lod ) > 0 )
			{
				int length = geometry.GetStripLength( lod, 0 );
				strip = geometry.GetStrip( lod, 0 ).AsSpan( 0, length ).ToArray();
			}
			lods.Add( new SpeedTreeMeshLod { Strip = strip, Triangles = StripToTriangles( strip ) } );
		}

		return new SpeedTreeMesh
		{
			Positions = positions,
			Normals = normals,
			Tangents = tangents,
			Binormals = binormals,
			TexCoords = texCoords,
			Colors = geometry.Colors.ToArray(),
			WindWeights = geometry.WindWeights.ToArray(),
			WindMatrixIndices = geometry.WindMatrixIndices.ToArray(),
			Lods = lods,
		};
	}

	/// <summary>A triangle strip as a list: triangle i is (s[i], s[i+1], s[i+2]), odd ones swapped; degenerate ones dropped.</summary>
	public static int[] StripToTriangles( ReadOnlySpan<ushort> strip )
	{
		var triangles = new List<int>( Math.Max( strip.Length - 2, 0 ) * 3 );
		for ( int i = 0; i + 2 < strip.Length; i++ )
		{
			int a = strip[i], b = strip[i + 1], c = strip[i + 2];
			if ( a == b || b == c || a == c )
				continue;
			if ( (i & 1) == 0 )
			{
				triangles.Add( a );
				triangles.Add( b );
			}
			else
			{
				triangles.Add( b );
				triangles.Add( a );
			}
			triangles.Add( c );
		}
		return triangles.ToArray();
	}
}

// Ported from SpeedTreeRT (IDV) as reconstructed in tes4decomp-public; see THIRD_PARTY.md
namespace Oblivion.Formats.SpeedTree;

/// <summary>The .spt block and field tokens (EFileToken in FileAccess.h). Each block starts at a round thousand.</summary>
internal static class SptToken
{
	public const int BeginFile = 1000, EndFile = 1001, BeginTreeInfo = 1002, EndTreeInfo = 1003,
		BeginGeneralLeafInfo = 1004, EndGeneralLeafInfo = 1005, LeafLevelCount = 1006, BeginLeafLevel = 1007, EndLeafLevel = 1008,
		BeginSingleLeafInfo = 1009, EndSingleLeafInfo = 1010, BeginWindInfo = 1011, EndWindInfo = 1012, BranchLevelCount = 1013,
		BeginBranchInfo = 1014, EndBranchInfo = 1015, BeginBranchLevel = 1016, EndBranchLevel = 1017, String = 1018;

	public const int TreeBranchTexture = 2000, TreeFar = 2001, TreeLod = 2002, TreeNear = 2003, TreeRenderStyle = 2004,
		TreeRandomSeed = 2005, TreeSize = 2006, TreeSizeVariance = 2007;

	public const int LeafBlossomDistance = 3000, LeafBlossomLevel = 3001, LeafBlossomWeighting = 3002, LeafColorShift = 3003,
		LeafColorShiftScalar = 3004, LeafLightScalar = 3005, LeafLit = 3006, LeafSpacingTolerance = 3007,
		LeafCollisionDetection = 3008, LeafDimming = 3009, LeafDimmingScalar = 3010;

	public const int LeafBlossom = 4000, LeafColor = 4001, LeafColorVariance = 4002, LeafFilename = 4003, LeafOrigin = 4004,
		LeafSize = 4005, LeafSizeUsed = 4006, LeafRatio = 4007;

	public const int WindDirection = 5000, WindBranchOscillation = 5001, WindLeafOscillation = 5002, WindBranchFactors = 5003,
		WindLeafFactors = 5004, WindStrength = 5005, WindEnabled = 5006;

	public const int BranchDisturbance = 6000, BranchEndAngle = 6001, BranchFlexibility = 6002, BranchFlexibilityScale = 6003,
		BranchLength = 6004, BranchRadius = 6005, BranchRadiusScale = 6006, BranchStartAngle = 6007,
		BranchCrossSectionSegments = 6008, BranchSegments = 6009, BranchFirstBranch = 6010, BranchLastBranch = 6011,
		BranchFrequency = 6012, BranchSTile = 6013, BranchTTile = 6014, BranchSTileAbsolute = 6015, BranchTTileAbsolute = 6016,
		BranchAngleProfile = 6017;

	public const int BeginLeafCluster = 7000, EndLeafCluster = 7001, BeginLeafLodLevel = 7002, EndLeafLodLevel = 7003,
		BeginBillboardLeaf = 7004, EndBillboardLeaf = 7005, BillboardLeafColor = 7006, BillboardLeafAngleIndex = 7007,
		BillboardLeafColorScale = 7008, BillboardLeafFrequencyScalar = 7009, BillboardLeafNormal = 7010,
		BillboardLeafTextureIndex = 7011, BillboardLeafWindWeight = 7012, BillboardLeafWindGroup = 7013,
		BillboardLeafBranchPercent = 7014, BillboardLeafPos = 7015, BillboardLeafTimeOffset = 7016;

	public const int BeginLightingInfo = 8000, EndLightingInfo = 8001, BranchLightingMethod = 8002, BranchMaterial = 8003,
		LeafLightingMethod = 8004, LeafMaterial = 8005, LeafLightingAdjustment = 8006, StaticLightingStyle = 8007,
		FrondLightingMethod = 8008, FrondMaterial = 8009;

	public const int BeginLodInfo = 9000, EndLodInfo = 9001, LeafTransitionMethod = 9002, LeafTransitionRadius = 9003,
		LeafCurveExponent = 9004, BeginEngineLodInfo = 9005, EndEngineLodInfo = 9006, BranchNumLods = 9007,
		BranchMinVolumePercent = 9008, LeafSizeIncreaseFactor = 9009, LeafReductionFactor = 9010, LeafNumLods = 9011,
		BranchMaxVolumePercent = 9012, BranchReductionFuzziness = 9013, LargeBranchPercent = 9014;

	public const int BeginTextureCoordInfo = 10000, EndTextureCoordInfo = 10001, LeafTextureCoords = 10002,
		BillboardTextureCoords = 10003, FrondTextureCoords = 10004, CompositeFilename = 10005, HorizontalBillboard = 10006,
		Billboard360 = 10007;

	public const int BeginNewWindInfo = 11000, EndNewWindInfo = 11001, WindLevel = 11002;

	public const int BeginCollisionInfo = 12000, EndCollisionInfo = 12001, CollisionSphere = 12002, CollisionCylinder = 12003,
		CollisionBox = 12004;

	public const int BeginFrondInfo = 13000, EndFrondInfo = 13001, FrondLevel = 13002, FrondType = 13003, FrondNumBlades = 13004,
		FrondProfile = 13005, FrondProfileSegments = 13006, FrondEnabled = 13007, FrondNumTextures = 13008,
		FrondNumLodLevels = 13009, FrondMaxSurfaceAreaPercent = 13010, FrondMinSurfaceAreaPercent = 13011,
		FrondReductionFuzziness = 13012, FrondLargeFrondPercent = 13013;

	public const int BeginFrondTexture = 14000, EndFrondTexture = 14001, FrondTextureFilename = 14002,
		FrondTextureAspectRatio = 14003, FrondTextureSizeScale = 14004, FrondTextureMinAngleOffset = 14005,
		FrondTextureMaxAngleOffset = 14006, FrondMinLengthSegments = 14007, FrondMinCrossSegments = 14008;

	public const int BeginTextureControls = 15000, EndTextureControls = 15001, TextureOffset = 15002, TextureTwist = 15003;

	public const int BeginFlareInfo = 16000, EndFlareInfo = 16001, FlareSegmentPackingExponent = 16002, FlareNumFlares = 16003,
		FlareBalance = 16004, FlareRadialInfluence = 16005, FlareRadialInfluenceVariance = 16006, FlareRadialExponent = 16007,
		FlareRadialDistance = 16008, FlareRadialDistanceVariance = 16009, FlareLengthDistance = 16010,
		FlareLengthDistanceVariance = 16011, FlareLengthExponent = 16012, FlareSeed = 16013, LeafTransitionFactor = 16014;

	public const int BeginShadowProjectionInfo = 18000, EndShadowProjectionInfo = 18001, ShadowRightVector = 18002,
		ShadowUpVector = 18003, ShadowOutVector = 18004, ShadowMap = 18005;

	public const int BeginUserData = 19000, EndUserData = 19001, UserData = 19002;

	public const int BeginSupplementalTexCoordInfo = 20000, EndSupplementalTexCoordInfo = 20001,
		SupplementalCompositeFilename = 20002, SupplementalHorizontalBillboard = 20003, Supplemental360Billboard = 20004,
		SupplementalShadowTexCoords = 20005;

	public const int SpeedWindRockScalar = 21000, SpeedWindRustleScalar = 21001;

	public const int PropagateFlexibility = 22000;
}

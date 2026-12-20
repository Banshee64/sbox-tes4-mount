namespace Oblivion.Formats.Nif;

using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

/// <summary>
/// NiTimeController: the controller chain link (<see cref="Next"/>), its flags (bit 0 APP_INIT, bits 1-2 the cycle type, bit 3
/// active, bit 4 play backwards, bit 5 manager controlled), how fast and from where it plays, its key range and its target.
/// </summary>
public class NifTimeController : NifBlock
{
	public int Next { get; internal set; } = -1;
	public ushort ControllerFlags { get; internal set; }
	public float Frequency { get; internal set; } = 1;
	public float Phase { get; internal set; }
	public float Start { get; internal set; }
	public float Stop { get; internal set; }
	public int Target { get; internal set; } = -1;

	/// <summary>0 loop, 1 reverse, 2 clamp.</summary>
	public int CycleType => (ControllerFlags >> 1) & 3;
	public bool AppInit => (ControllerFlags & 1) != 0;
	public bool Active => (ControllerFlags & 8) != 0;
	public bool PlayBackwards => (ControllerFlags & 0x10) != 0;
	public bool ManagerControlled => (ControllerFlags & 0x20) != 0;
}

/// <summary>An NiSingleInterpController: a time controller that reads one interpolator.</summary>
public class NifInterpController : NifTimeController
{
	public int InterpolatorRef { get; internal set; } = -1;
}

/// <summary>A pre-interpolator NiKeyframeController (its data directly), or one with an interpolator; also NiTransformController.</summary>
public sealed class NifKeyframeController : NifInterpController
{
	public int DataRef { get; internal set; } = -1;
}

/// <summary>NiTextureTransformController: which texture slot's transform it drives, and which member (0 translate u, 1 translate v, 2 rotate, 3 scale u, 4 scale v).</summary>
public sealed class NifTextureTransformController : NifInterpController
{
	public bool ShaderMap { get; internal set; }
	public uint Slot { get; internal set; }
	public uint Operation { get; internal set; }
}

/// <summary>NiFlipController: swaps a texture slot's source through <see cref="Sources"/> by its float interpolator.</summary>
public sealed class NifFlipController : NifInterpController
{
	public uint Slot { get; internal set; }
	public int[] Sources { get; internal set; } = [];
}

/// <summary>NiMaterialColorController: 0 ambient, 1 diffuse, 2 specular, 3 self-illumination (emissive).</summary>
public sealed class NifMaterialColorController : NifInterpController
{
	public ushort TargetColor { get; internal set; }
}

/// <summary>
/// NiGeomMorpherController: blends its geometry's NiMorphData frames, each weighted by its own interpolator (a float track)
/// over the controller's time (the mud crab's eye stalks, ship masts swaying).
/// </summary>
public sealed class NifGeomMorpherController : NifInterpController
{
	public int DataRef { get; internal set; } = -1;
	public bool AlwaysUpdate { get; internal set; }
	public int[] Interpolators { get; internal set; } = [];
}

/// <summary>
/// NiMorphData: vertex frames. Frame 0 is the base shape; relative frames after it are offsets added at their weights,
/// otherwise every frame is a whole shape and the result is their weighted sum (NiGeomMorpherController::Update).
/// </summary>
public sealed class NifMorphData : NifBlock
{
	public bool Relative { get; internal set; }
	public (string Name, Vector3[] Vertices)[] Morphs { get; internal set; } = [];
}

/// <summary>NiMultiTargetTransformController: the nodes a controller manager's transform sequences drive.</summary>
public sealed class NifMultiTargetTransformController : NifTimeController
{
	public int[] Targets { get; internal set; } = [];
}

/// <summary>NiControllerManager: the sequences a model carries (doors' Open/Close, candles' Idle).</summary>
public sealed class NifControllerManager : NifTimeController
{
	public bool Cumulative { get; internal set; }
	public int[] Sequences { get; internal set; } = [];
	public int ObjectPalette { get; internal set; } = -1;
}

/// <summary>An NiPSysModifierCtlr: a controller on a particle system that drives the named modifier's parameter.</summary>
public class NifPSysModifierController : NifInterpController
{
	public string ModifierName { get; internal set; }
}

/// <summary>NiPSysEmitterCtlr: the birth rate (its float interpolator) and the emitter-active track (a bool interpolator).</summary>
public sealed class NifPSysEmitterController : NifPSysModifierController
{
	public int VisibilityInterpolatorRef { get; internal set; } = -1;
}

/// <summary>NiFloatInterpolator: a pose value, used where it has no data, and its keys.</summary>
public sealed class NifFloatInterpolator : NifBlock
{
	public float Value { get; internal set; }
	public int DataRef { get; internal set; } = -1;
}

/// <summary>NiBoolInterpolator (and NiBoolTimelineInterpolator): a pose value (2: invalid) and its keys.</summary>
public sealed class NifBoolInterpolator : NifBlock
{
	public byte Value { get; internal set; }
	public int DataRef { get; internal set; } = -1;
}

/// <summary>NiPoint3Interpolator: a pose value and its keys.</summary>
public sealed class NifPoint3Interpolator : NifBlock
{
	public Vector3 Value { get; internal set; }
	public int DataRef { get; internal set; } = -1;
}

/// <summary>
/// NiPathInterpolator: moves along a position-key path at the pace its percent keys give (fraction of the path's length
/// over time), optionally turning to follow it (see <see cref="NifPathTrack"/>).
/// </summary>
public sealed class NifPathInterpolator : NifBlock
{
	/// <summary>0x2 open curve, 0x4 allow flip, 0x8 bank, 0x10 constant velocity, 0x20 follow, 0x40 flip.</summary>
	public ushort Flags { get; internal set; }
	public int BankDirection { get; internal set; } = 1;
	public float MaxBankAngle { get; internal set; }
	public float Smoothing { get; internal set; }
	public short FollowAxis { get; internal set; }
	public int PathDataRef { get; internal set; } = -1;
	public int PercentDataRef { get; internal set; } = -1;
}

/// <summary>NiFloatData: float keys.</summary>
public sealed class NifFloatData : NifBlock
{
	public NifKeys<float> Keys { get; internal set; } = NifKeys<float>.Empty;
}

/// <summary>NiPosData: point keys.</summary>
public sealed class NifPosData : NifBlock
{
	public NifKeys<Vector3> Keys { get; internal set; } = NifKeys<Vector3>.Empty;
}

/// <summary>NiColorData: RGBA keys.</summary>
public sealed class NifColorData : NifBlock
{
	public NifKeys<Vector4> Keys { get; internal set; } = NifKeys<Vector4>.Empty;
}

/// <summary>NiBoolData (and NiVisData): byte keys, nonzero true.</summary>
public sealed class NifBoolData : NifBlock
{
	public NifKeys<byte> Keys { get; internal set; } = NifKeys<byte>.Empty;
}

/// <summary>A texture slot's NiTextureTransform: translation, scale, rotation (radians), method (0 Maya, 1 Max) and centre.</summary>
public readonly record struct NifTextureTransform( Vector2 Translation, Vector2 Scale, float Rotation, uint Method, Vector2 Center )
{
	public static NifTextureTransform Identity => new( Vector2.Zero, Vector2.One, 0, 0, new Vector2( 0.5f, 0.5f ) );
}

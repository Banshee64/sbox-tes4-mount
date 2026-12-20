namespace Oblivion.Formats.Nif;

using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

/// <summary>NiParticleSystem: an NiParticles geometry (its properties say how particles are drawn), its data and its modifiers.</summary>
public sealed class NifParticleSystem : NifAVObject
{
	public int DataRef { get; internal set; } = -1;
	/// <summary>Particles live in world space (their positions don't follow the system's node once emitted).</summary>
	public bool WorldSpace { get; internal set; } = true;
	public int[] Modifiers { get; internal set; } = [];
}

/// <summary>NiPSysData: how many particles the system holds at most (its vertex count), and whether it keeps rotations.</summary>
public sealed class NifPSysData : NifBlock
{
	public int MaxParticles { get; internal set; }
	public bool HasRotationAngles { get; internal set; }
	public bool HasRotationSpeeds { get; internal set; }
	public bool HasSizes { get; internal set; }
	public bool HasColors { get; internal set; }
	/// <summary>NiMeshPSysData: the node whose children are the meshes drawn as the particles, else -1 (sprite particles).</summary>
	public int ParticleMeshes { get; internal set; } = -1;
}

/// <summary>NiPSysMeshUpdateModifier: the meshes mesh particles are drawn with, updated by particle age (read, not simulated).</summary>
public sealed class NifPSysMeshUpdateModifier : NifPSysModifier
{
	public int[] Meshes { get; internal set; } = [];
}

/// <summary>An NiPSysModifier: its name (controllers find it by name), the order it runs in, its system and whether it's active.</summary>
public class NifPSysModifier : NifBlock
{
	/// <summary>0 kill old particles, 1000 emitter, 2000 spawn, 3000 general, 4000 force, 5000 collider, 6000 position, 7000 bound.</summary>
	public uint Order { get; internal set; }
	public int Target { get; internal set; } = -1;
	public bool Active { get; internal set; } = true;
}

/// <summary>
/// An NiPSysEmitter: each new particle's speed and direction (declination from +Z, planar angle about it, each with a
/// variation), colour, radius and life span.
/// </summary>
public class NifPSysEmitter : NifPSysModifier
{
	public float Speed { get; internal set; }
	public float SpeedVariation { get; internal set; }
	public float Declination { get; internal set; }
	public float DeclinationVariation { get; internal set; }
	public float PlanarAngle { get; internal set; }
	public float PlanarAngleVariation { get; internal set; }
	public Vector4 InitialColor { get; internal set; } = Vector4.One;
	public float InitialRadius { get; internal set; } = 1;
	public float RadiusVariation { get; internal set; }
	public float LifeSpan { get; internal set; }
	public float LifeSpanVariation { get; internal set; }
}

/// <summary>An NiPSysVolumeEmitter: the node whose space the volume is in; <see cref="Kind"/> 0 box, 1 cylinder, 2 sphere.</summary>
public sealed class NifPSysVolumeEmitter : NifPSysEmitter
{
	public int EmitterObject { get; internal set; } = -1;
	public int Kind { get; internal set; }
	/// <summary>Box: width (x), height (y), depth (z). Cylinder: radius, height. Sphere: radius.</summary>
	public float Width { get; internal set; }
	public float Height { get; internal set; }
	public float Depth { get; internal set; }
	public float Radius { get; internal set; }
}

/// <summary>NiPSysMeshEmitter: emits from the vertices or faces of other shapes (read, not simulated).</summary>
public sealed class NifPSysMeshEmitter : NifPSysEmitter
{
	public int[] Meshes { get; internal set; } = [];
	public uint VelocityType { get; internal set; }
	public uint EmissionType { get; internal set; }
	public Vector3 EmissionAxis { get; internal set; }
}

public sealed class NifPSysAgeDeathModifier : NifPSysModifier
{
	public bool SpawnOnDeath { get; internal set; }
	public int SpawnModifier { get; internal set; } = -1;
}

public sealed class NifPSysSpawnModifier : NifPSysModifier
{
	public ushort Generations { get; internal set; }
	public float Percentage { get; internal set; } = 1;
	public ushort MinCount { get; internal set; } = 1;
	public ushort MaxCount { get; internal set; } = 1;
	public float SpeedVariation { get; internal set; }
	public float DirectionVariation { get; internal set; }
	public float LifeSpan { get; internal set; }
	public float LifeSpanVariation { get; internal set; }
}

/// <summary>NiPSysGravityModifier: a force along an axis in its object's space (force type 0 planar, 1 spherical) with turbulence.</summary>
public sealed class NifPSysGravityModifier : NifPSysModifier
{
	public int GravityObject { get; internal set; } = -1;
	public Vector3 Axis { get; internal set; } = Vector3.UnitX;
	public float Decay { get; internal set; }
	public float Strength { get; internal set; } = 1;
	public uint ForceType { get; internal set; }
	public float Turbulence { get; internal set; }
	public float TurbulenceScale { get; internal set; } = 1;
}

public sealed class NifPSysGrowFadeModifier : NifPSysModifier
{
	public float GrowTime { get; internal set; }
	public ushort GrowGeneration { get; internal set; }
	public float FadeTime { get; internal set; }
	public ushort FadeGeneration { get; internal set; }
}

public sealed class NifPSysColorModifier : NifPSysModifier
{
	public int DataRef { get; internal set; } = -1;
}

public sealed class NifPSysRotationModifier : NifPSysModifier
{
	public float Speed { get; internal set; }
	public float SpeedVariation { get; internal set; }
	public float Angle { get; internal set; }
	public float AngleVariation { get; internal set; }
	public bool RandomSpeedSign { get; internal set; }
	public bool RandomAxis { get; internal set; } = true;
	public Vector3 Axis { get; internal set; } = Vector3.UnitX;
}

public sealed class NifPSysDragModifier : NifPSysModifier
{
	public int DragObject { get; internal set; } = -1;
	public Vector3 Axis { get; internal set; } = Vector3.UnitX;
	public float Percentage { get; internal set; } = 0.05f;
	public float Range { get; internal set; } = float.MaxValue;
	public float RangeFalloff { get; internal set; } = float.MaxValue;
}

public sealed class NifPSysColliderManager : NifPSysModifier
{
	public int Collider { get; internal set; } = -1;
}

/// <summary>NiPSysPlanarCollider (or a spherical one, <see cref="Spherical"/>): bounces or kills particles at a plane in its object's space.</summary>
public sealed class NifPSysCollider : NifBlock
{
	public bool Spherical { get; internal set; }
	public float Bounce { get; internal set; } = 1;
	public bool SpawnOnCollide { get; internal set; }
	public bool DieOnCollide { get; internal set; }
	public int SpawnModifier { get; internal set; } = -1;
	public int Next { get; internal set; } = -1;
	public int ColliderObject { get; internal set; } = -1;
	public float Width { get; internal set; }
	public float Height { get; internal set; }
	public Vector3 XAxis { get; internal set; }
	public Vector3 YAxis { get; internal set; }
	public float Radius { get; internal set; }
}

/// <summary>BSParentVelocityModifier: Bethesda's — particles take on their parent's motion, damped (read, not simulated).</summary>
public sealed class NifPSysParentVelocityModifier : NifPSysModifier
{
	public float Damping { get; internal set; }
}

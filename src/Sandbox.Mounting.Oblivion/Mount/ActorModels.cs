using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Oblivion.Formats.Nif;
using Sandbox;

namespace Sandbox.Mounting.Oblivion;

using NifTransform = global::Oblivion.Formats.Nif.NifModel.Transform;

/// <summary>A skinned object vertex: the object shader's layout plus four bone indices and weights (s&amp;box skins in its compute pass).</summary>
[StructLayout( LayoutKind.Sequential )]
struct SkinnedVertex
{
	[VertexLayout.Position] public Vector3 Position;
	[VertexLayout.Normal] public Vector3 Normal;
	[VertexLayout.Tangent] public Vector4 Tangent;
	[VertexLayout.TexCoord( 0 )] public Vector2 TexCoord;
	[VertexLayout.Color] public Color32 Color;
	[VertexLayout.BlendIndices] public Color32 BlendIndices;
	[VertexLayout.BlendWeight] public Color32 BlendWeights;
}

/// <summary>A creature or character decoded for building: its skeleton, skinned parts and baked animations.</summary>
sealed class PreparedActor
{
	public sealed record Bone( string Name, string Parent, Vector3 Position, Rotation Rotation );
	public sealed record Part( PreparedModel.Part Material, SkinnedVertex[] Vertices, List<(string Name, MorphDelta[] Deltas)> Morphs = null );
	/// <summary>A baked sequence; <paramref name="MoveSpeed"/> is how fast its accumulation root travels across the ground
	/// (s&amp;box units a second), which the game matches its playback rate to.</summary>
	public sealed record Animation( string Name, float FrameRate, bool Looping, Transform[][] Frames, float MoveSpeed = 0,
		float Duration = 0, (float Time, string Text)[] TextKeys = null, Dictionary<string, float[]> Morphs = null );
	/// <summary>A ragdoll body on a bone: its mass, and its Havok shapes in the bone's space (s&amp;box units).</summary>
	public sealed record Body( string Bone, Transform Pose, float Mass, List<Capsule> Capsules, List<Sphere> Spheres, List<(Vector3 Half, Transform At)> Boxes, List<Vector3[]> Hulls );
	/// <summary>A joint between bodies A (the child) and B, each frame in its bone's space: Z the twist or hinge axis, X the
	/// plane or zero-angle axis. Angles in degrees, the game's.</summary>
	public sealed record Joint( int A, int B, Transform FrameA, Transform FrameB, bool Hinge, float Swing, float TwistMin, float TwistMax );

	public string Name;
	public List<Bone> Bones = new();
	public List<Part> Parts = new();
	public List<Animation> Animations = new();
	public List<Body> Bodies = new();
	public List<Joint> Joints = new();
	public NifCollision Hull;
	/// <summary>Model-space centres of the eyes and the mouth, for the faceposer's eyes/mouth attachments; empty for creatures.</summary>
	public List<Vector3> Eyes = new();
	public Vector3? Mouth;
	/// <summary>The skeleton NIF it was built on and its named nodes (bind pose), for baking animations onto it.</summary>
	public string SkeletonPath;
	public Dictionary<string, NifNode> Nodes;

	/// <summary>The same body (shared, not copied) with these animations: an actor's animated model beside its ragdoll one.</summary>
	public PreparedActor WithAnimations( List<Animation> animations ) => new()
	{
		Name = Name, Bones = Bones, Parts = Parts, Animations = animations, Bodies = Bodies, Joints = Joints, Hull = Hull,
		Eyes = Eyes, Mouth = Mouth, SkeletonPath = SkeletonPath, Nodes = Nodes,
	};
}

/// <summary>
/// Builds creatures and characters the way the game assembles them: a skeleton NIF gives the bones (its nodes, bind pose),
/// each body part NIF is skinned to the skeleton's bones by name (a rigid part goes to the nearest bone above it), and .kf
/// sequences are baked at a fixed rate into frames of bone transforms relative to their parents.
/// </summary>
static class ActorModels
{
	public const float FrameRate = 30;
	const string AccumRoot = "Bip01";

	/// <summary>
	/// A part to attach: its NIF; optionally a texture rule (the texture for a shape, or null to keep its own: race skin,
	/// hair and eye textures); and optionally the bone a rigid part goes under, with a rotation (face parts: Bip01 Head, Y −90°).
	/// </summary>
	public readonly record struct PartSource( string Path, Func<NifMeshPart, string> Texture = null, string AttachBone = null, float[] AttachRotation = null,
		System.Numerics.Vector3? HairTint = null, Func<NifFile, FaceShapes> Morph = null, string FaceTint = null, string NormalMap = null,
		string Feature = null );

	/// <summary>A FaceGen part's facial shapes: per shape, an offset per vertex of <paramref name="Data"/>, in the NIF's space.</summary>
	public sealed record FaceShapes( NifGeometryData Data, List<(string Name, System.Numerics.Vector3[] Offsets)> Shapes );

	/// <summary>Baked animations by skeleton and file: characters share theirs. Kept while the mount is: a remount clears it.</summary>
	static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<PreparedActor.Animation>> _animations = new();

	/// <summary>Forgets the last mount's baked animations.</summary>
	public static void Reset() => _animations.Clear();

	public static PreparedActor Prepare( OblivionMount mount, string name, string skeletonPath, IEnumerable<PartSource> parts, IEnumerable<(string Name, string Path)> animations ) =>
		WithAnimations( mount, PrepareBody( mount, name, skeletonPath, parts ), animations );

	/// <summary>An actor's skeleton, skinned parts and ragdoll, without animations.</summary>
	public static PreparedActor PrepareBody( OblivionMount mount, string name, string skeletonPath, IEnumerable<PartSource> parts )
	{
		var skeletonNif = NifFile.Read( mount.Archives.Read( skeletonPath ) );
		var skeleton = NifModel.NamedNodeWorlds( skeletonNif );
		var actor = new PreparedActor { Name = name };

		// Bones: the skeleton's nodes in tree order, with their bind pose in model space and their local transform
		var byIndex = skeletonNif.Blocks.ToDictionary( b => b.Index );
		var childSet = new HashSet<int>( skeletonNif.Blocks.OfType<NifNode>().SelectMany( n => n.Children ) );
		var root = skeletonNif.Blocks.OfType<NifNode>().First( n => !childSet.Contains( n.Index ) );
		var boneIndex = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
		void AddBones( NifNode node, string parent, int depth )
		{
			if ( depth > 64 || string.IsNullOrEmpty( node.Name ) || boneIndex.ContainsKey( node.Name ) || actor.Bones.Count >= 255 ) return;
			var world = skeleton[node.Name];
			boneIndex[node.Name] = actor.Bones.Count;
			actor.Bones.Add( new PreparedActor.Bone( node.Name, parent, OblivionUnits.ToSbox( world.Translation ), ToRotation( world.Rotation ) ) );
			foreach ( int child in node.Children )
				if ( byIndex.GetValueOrDefault( child ) is NifNode next )
					AddBones( next, node.Name, depth + 1 );
		}
		AddBones( root, null, 0 );

		// Parts: skinned to the skeleton by bone name; rigid ones follow their nearest bone
		var points = new List<System.Numerics.Vector3>();
		foreach ( var source in parts )
		{
			if ( !mount.Archives.TryGet( source.Path, out _ ) ) continue;
			NifFile partNif;
			try { partNif = NifFile.Read( mount.Archives.Read( source.Path ) ); }
			catch ( Exception e ) { Log( $"{name}: part {source.Path}: {e.Message}" ); continue; }
			var faceShapes = source.Morph?.Invoke( partNif ); // FaceGen's geometry morph, on the NIF's own vertices; its facial shapes
			var model = NifModel.Build( partNif, skeleton );
			var animatedShapes = AnimatedMorphs( partNif ); // the geometry's own morph frames, which the .kf files drive
			Dictionary<string, NifTransform> ownNodes = null;
			// a rigid part's root goes under the bone given, or the one its "Prn" names (BipedAnim::AttachToParent)
			var parentBone = source.AttachBone is { } given && boneIndex.ContainsKey( given ) ? given
				: partNif.ParentBone is { } prn && boneIndex.ContainsKey( prn ) ? prn : null;
			var attach = parentBone is not null && source.AttachRotation is { } rotation
				? skeleton[parentBone] * new NifTransform( System.Numerics.Vector3.Zero, rotation, 1 )
				: parentBone is not null ? skeleton[parentBone] : (NifTransform?)null;
			foreach ( var part in model.Parts )
			{
				byte[] map;
				if ( part.Bones is not null )
					map = part.Bones.Select( b => (byte)boneIndex.GetValueOrDefault( b, 0 ) ).ToArray();
				else
				{
					// rigid: under its Prn bone, or moved from the part file's pose of its nearest bone to the skeleton's
					ownNodes ??= NifModel.NamedNodeWorlds( partNif );
					var bone = parentBone ?? part.Ancestors.Reverse().FirstOrDefault( a => boneIndex.ContainsKey( a ) );
					int index = bone is null ? 0 : boneIndex[bone];
					NifTransform? moveBy = attach is { } a ? a
						: bone is not null && ownNodes.TryGetValue( bone, out var own ) ? skeleton[bone] * own.Inverse() : null;
					if ( moveBy is { } move )
					{
						for ( int i = 0; i < part.Positions.Length; i++ )
						{
							part.Positions[i] = move.Point( part.Positions[i] );
							if ( part.Normals[i].LengthSquared() > 0 ) part.Normals[i] = System.Numerics.Vector3.Normalize( move.Direction( part.Normals[i] ) );
						}
					}
					part.Bones = [bone ?? root.Name];
					part.Influences = Enumerable.Repeat( new (byte, float)[] { (0, 1f) }, part.Positions.Length ).ToArray();
					map = [(byte)index];
				}
				if ( source.Texture?.Invoke( part ) is { } texture ) part.Texture = texture;
				var prepared = CellObjects.PreparePart( mount, part );
				if ( source.FaceTint is { } face && mount.Archives.TryGet( face, out _ ) ) prepared.FaceTint = face;
				if ( source.NormalMap is { } normal && mount.Archives.TryGet( normal, out _ ) ) prepared.NormalMap = normal;
				if ( source.HairTint is { } tint )
				{
					prepared.HairTint = tint;
					var layer = part.Texture is { } t ? t[..^System.IO.Path.GetExtension( t ).Length] + "_hl.dds" : null;
					prepared.HairLayer = layer is not null && mount.Archives.TryGet( layer, out _ ) ? layer : null;
				}
				var vertices = new SkinnedVertex[prepared.Vertices.Length];
				var indices = new byte[4];
				var weights = new byte[4];
				for ( int i = 0; i < vertices.Length; i++ )
				{
					var v = prepared.Vertices[i];
					var influences = part.Influences[i];
					Array.Clear( indices );
					Array.Clear( weights );
					int total = 0;
					for ( int k = 0; k < influences.Length && k < 4; k++ )
					{
						indices[k] = map[influences[k].Bone];
						weights[k] = (byte)Math.Clamp( (int)MathF.Round( influences[k].Weight * 255 ), 0, 255 );
						total += weights[k];
					}
					weights[0] = (byte)Math.Clamp( weights[0] + 255 - total, 0, 255 ); // sum to exactly 255
					vertices[i] = new SkinnedVertex
					{
						Position = v.Position, Normal = v.Normal, Tangent = v.Tangent, TexCoord = v.TexCoord, Color = v.Color,
						BlendIndices = new Color32( indices[0], indices[1], indices[2], indices[3] ),
						BlendWeights = new Color32( weights[0], weights[1], weights[2], weights[3] ),
					};
				}
				// where the eyes and mouth are, for the faceposer's close-up and handles
				if ( vertices.Length > 0 && source.Feature is "eye" or "mouth" )
				{
					var centre = Vector3.Zero;
					foreach ( var v in vertices ) centre += v.Position;
					centre /= vertices.Length;
					if ( source.Feature == "eye" ) actor.Eyes.Add( centre ); else actor.Mouth = centre;
				}
				actor.Parts.Add( new PreparedActor.Part( prepared, vertices,
					CombineMorphs( faceShapes is not null && part.Data == faceShapes.Data ? Morphs( faceShapes, part.Data.Vertices, vertices ) : null,
						part.Data is not null && animatedShapes.TryGetValue( part.Data, out var ownShapes ) ? Morphs( ownShapes, part.Data.Vertices, vertices ) : null ) ) );
				points.AddRange( part.Positions );
			}
		}

		// The skeleton's Havok ragdoll: a body per bone that has one, the game's ragdoll and limited hinge constraints
		AddRagdoll( actor, skeletonNif, boneIndex );

		// A hull around the bind pose, so a spawned actor rests on the ground
		if ( points.Count >= 4 )
		{
			actor.Hull = new NifCollision();
			var min = points.Aggregate( System.Numerics.Vector3.Min );
			var max = points.Aggregate( System.Numerics.Vector3.Max );
			actor.Hull.Boxes.Add( ((min + max) / 2, (max - min) / 2, System.Numerics.Quaternion.Identity) );
		}

		// the skeleton's named nodes, for baking animations onto it
		actor.SkeletonPath = skeletonPath;
		actor.Nodes = new Dictionary<string, NifNode>( StringComparer.OrdinalIgnoreCase );
		foreach ( var node in skeletonNif.Blocks.OfType<NifNode>() )
			if ( node.Name is { Length: > 0 } ) actor.Nodes.TryAdd( node.Name, node );
		return actor;
	}

	/// <summary>The body with these animations baked onto its skeleton: each .kf sampled at FrameRate, bones it doesn't drive
	/// held at their bind pose. The body itself is shared, not changed.</summary>
	public static PreparedActor WithAnimations( OblivionMount mount, PreparedActor body, IEnumerable<(string Name, string Path)> animations )
	{
		var baked = new List<PreparedActor.Animation>();
		var bones = string.Join( "|", body.Bones.Select( b => b.Name ) ).GetHashCode();
		foreach ( var (animationName, path) in animations )
		{
			if ( !mount.Archives.TryGet( path, out _ ) ) continue;
			var key = $"{body.SkeletonPath}|{bones}|{path}|{animationName}";
			var animation = _animations.GetOrAdd( key, _ => new Lazy<PreparedActor.Animation>( () => Bake( mount, body, body.Nodes, animationName, path, body.Name ) ) ).Value;
			if ( animation is not null ) baked.Add( animation );
		}
		return body.WithAnimations( baked );
	}

	/// <summary>Bones whose bodies aren't limbs: the sheath and quiver placeholders hang off the pelvis with nothing drawn.</summary>
	static bool Limb( string bone ) => !bone.Contains( "Weapon", StringComparison.OrdinalIgnoreCase ) && !bone.Contains( "Quiver", StringComparison.OrdinalIgnoreCase )
		&& !bone.Contains( "Shield", StringComparison.OrdinalIgnoreCase ) && !bone.Contains( "Torch", StringComparison.OrdinalIgnoreCase );

	static void AddRagdoll( PreparedActor actor, NifFile skeletonNif, Dictionary<string, int> boneIndex )
	{
		var ragdoll = NifModel.Ragdoll( skeletonNif );
		var bodies = new Dictionary<string, (int Index, NifTransform Offset)>( StringComparer.OrdinalIgnoreCase );
		foreach ( var body in ragdoll.Bodies )
		{
			if ( !boneIndex.TryGetValue( body.Bone, out int b ) || body.Shapes.IsEmpty || !Limb( body.Bone ) ) continue;
			var offset = body.Offset;
			System.Numerics.Vector3 At( System.Numerics.Vector3 p ) => offset.Point( p ) * OblivionUnits.Scale;
			var shapes = body.Shapes;
			var bone = actor.Bones[b];
			bodies[body.Bone] = (actor.Bodies.Count, offset);
			actor.Bodies.Add( new PreparedActor.Body( body.Bone, new Transform( bone.Position, bone.Rotation ), body.Mass,
				shapes.Capsules.Select( c => new Capsule( ToVector( At( c.A ) ), ToVector( At( c.B ) ), c.Radius * OblivionUnits.Scale ) ).ToList(),
				shapes.Spheres.Select( c => new Sphere( ToVector( At( c.Center ) ), c.Radius * OblivionUnits.Scale ) ).ToList(),
				shapes.Boxes.Select( c => (ToVector( c.HalfExtents * OblivionUnits.Scale ), new Transform( ToVector( At( c.Center ) ), ToRotation( offset.Rotation * c.Rotation ) )) ).ToList(),
				shapes.Hulls.Select( h => h.Select( p => ToVector( At( p ) ) ).ToArray() ).ToList() ) );
		}
		foreach ( var joint in ragdoll.Joints )
		{
			if ( !bodies.TryGetValue( joint.BoneA, out var a ) || !bodies.TryGetValue( joint.BoneB, out var b ) ) continue;
			var c = joint.Constraint;
			// a limited hinge's B side stores its second perpendicular: the zero-angle axis is it crossed with the axle
			var planeB = c.Hinge ? System.Numerics.Vector3.Cross( c.PlaneB, c.AxisB ) : c.PlaneB;
			actor.Joints.Add( new PreparedActor.Joint( a.Index, b.Index, Frame( a.Offset, c.PivotA, c.AxisA, c.PlaneA ), Frame( b.Offset, c.PivotB, c.AxisB, planeB ),
				c.Hinge, c.ConeMax * (180 / MathF.PI), c.TwistMin * (180 / MathF.PI), c.TwistMax * (180 / MathF.PI) ) );
		}
	}

	/// <summary>A constraint side as an s&amp;box joint frame in its bone's space: Z along the axis, X along the plane axis.</summary>
	static Transform Frame( NifTransform offset, System.Numerics.Vector3 pivot, System.Numerics.Vector3 axis, System.Numerics.Vector3 plane )
	{
		var z = System.Numerics.Vector3.Normalize( offset.Direction( axis ) );
		var x = offset.Direction( plane );
		x = System.Numerics.Vector3.Normalize( x - z * System.Numerics.Vector3.Dot( x, z ) );
		return new Transform( ToVector( offset.Point( pivot * NifModel.HavokScale ) * OblivionUnits.Scale ), Rotation.LookAt( ToVector( x ), ToVector( z ) ) );
	}

	static Vector3 ToVector( System.Numerics.Vector3 v ) => new( v.X, v.Y, v.Z );

	/// <summary>
	/// The skeleton's accumulation root: the node whose "X NonAccum" child holds the body, Bip01 in most skeletons but Bip02
	/// in the horse's (its .kf files also carry a rider's Bip01, which isn't the horse's root).
	/// </summary>
	static string AccumulationRoot( Dictionary<string, NifNode> nodes )
	{
		foreach ( var name in nodes.Keys )
			if ( name.EndsWith( " NonAccum", StringComparison.OrdinalIgnoreCase ) && nodes.ContainsKey( name[..^9] ) )
				return name[..^9];
		return AccumRoot;
	}

	static PreparedActor.Animation Bake( OblivionMount mount, PreparedActor actor, Dictionary<string, NifNode> nodes, string animationName, string path, string name )
	{
		{
			try
			{
				var animation = NifAnimation.Read( NifFile.Read( mount.Archives.Read( path ) ) );
				var accumRoot = AccumulationRoot( nodes );
				int frames = Math.Max( 2, (int)MathF.Ceiling( animation.Duration * FrameRate ) + 1 );
				// per bone, once: its bind pose, its track, and whether it's the accumulation root
				int boneCount = actor.Bones.Count;
				var bindT = new System.Numerics.Vector3[boneCount];
				var bindQ = new System.Numerics.Quaternion[boneCount];
				var bindS = new float[boneCount];
				var tracks = new NifTrack[boneCount];
				var isRoot = new bool[boneCount];
				for ( int b = 0; b < boneCount; b++ )
				{
					var bone = actor.Bones[b];
					var bind = nodes[bone.Name];
					bindT[b] = bind.Translation;
					bindQ[b] = new NifTransform( default, bind.Rotation, 1 ).Rotation;
					bindS[b] = bind.Scale == 0 ? 1 : bind.Scale;
					tracks[b] = animation.Tracks.GetValueOrDefault( bone.Name );
					isRoot[b] = b == 0 || string.Equals( bone.Name, accumRoot, StringComparison.OrdinalIgnoreCase );
				}
				var baked = new Transform[frames][];
				for ( int f = 0; f < frames; f++ )
				{
					float time = animation.Start + Math.Min( f / FrameRate, animation.Duration );
					var frame = baked[f] = new Transform[boneCount];
					for ( int b = 0; b < boneCount; b++ )
					{
						var t = bindT[b];
						var q = bindQ[b];
						float s = bindS[b];
						if ( tracks[b] is { } track )
						{
							var pose = track.Sample( time );
							t = pose.Translation ?? t;
							q = pose.Rotation ?? q;
							s = pose.Scale ?? s;
						}
						// Bip01 is the accumulation root: its horizontal travel is root motion the game moves the reference by
						if ( isRoot[b] )
							t = new System.Numerics.Vector3( bindT[b].X, bindT[b].Y, t.Z );
						frame[b] = new Transform( OblivionUnits.ToSbox( t ), new Rotation( q.X, q.Y, q.Z, q.W ), s );
					}
				}
				// the root's horizontal travel over the sequence: the movement speed it was animated at
				float moveSpeed = 0;
				if ( animation.Duration > 0 && animation.Tracks.TryGetValue( accumRoot, out var rootTrack ) )
				{
					var from = rootTrack.Sample( animation.Start ).Translation;
					var to = rootTrack.Sample( animation.Start + animation.Duration ).Translation;
					if ( from is { } a && to is { } b )
						moveSpeed = new System.Numerics.Vector2( b.X - a.X, b.Y - a.Y ).Length() / animation.Duration * OblivionUnits.Scale;
				}
				// text keys relative to the sequence's start: "Hit" is when an attack lands, "Sound: X" plays a sound
				var keys = animation.TextKeys.Select( k => (k.Time - animation.Start, k.Text) ).ToArray();
				// morph weights per frame, for the morphs the model has
				Dictionary<string, float[]> morphWeights = null;
				foreach ( var (geometry, frame, track) in animation.Morphs )
				{
					var weights = new float[frames];
					bool any = false;
					for ( int f = 0; f < frames; f++ )
					{
						weights[f] = track.Sample( animation.Start + Math.Min( f / FrameRate, animation.Duration ) );
						any |= weights[f] != 0;
					}
					(morphWeights ??= new( StringComparer.OrdinalIgnoreCase ))[MorphName( geometry, frame )] = any ? weights : null;
				}
				return new PreparedActor.Animation( animationName, FrameRate, animation.CycleType == 0, baked, moveSpeed, animation.Duration, keys, morphWeights );
			}
			catch ( Exception e ) { Log( $"{name}: animation {path}: {e.Message}" ); return null; }
		}
	}

	/// <summary>
	/// A part file's morphing geometry (NiGeomMorpherController on a shape): its frames after the base, as offsets (relative
	/// frames as they are; absolute ones less the base), named "geometry|frame" the way the .kf morph tracks address them.
	/// </summary>
	static Dictionary<NifGeometryData, FaceShapes> AnimatedMorphs( NifFile nif )
	{
		var result = new Dictionary<NifGeometryData, FaceShapes>();
		foreach ( var controller in nif.Blocks.OfType<NifGeomMorpherController>() )
		{
			if ( nif.Get<NifGeometry>( controller.Target ) is not { } shape || nif.Get<NifGeometryData>( shape.DataRef ) is not { } data ) continue;
			if ( nif.Get<NifMorphData>( controller.DataRef ) is not { Morphs.Length: > 1 } morphs ) continue;
			var key = NifAnimation.MorphGeometryKey( shape.Name );
			var shapes = new List<(string, System.Numerics.Vector3[])>();
			var base0 = morphs.Morphs[0].Vertices;
			for ( int m = 1; m < morphs.Morphs.Length; m++ )
			{
				var frame = morphs.Morphs[m];
				var offsets = morphs.Relative ? frame.Vertices
					: frame.Vertices.Select( ( v, i ) => i < base0.Length ? v - base0[i] : System.Numerics.Vector3.Zero ).ToArray();
				shapes.Add( (MorphName( key, frame.Name ), offsets) );
			}
			result[data] = new FaceShapes( data, shapes );
		}
		return result;
	}

	/// <summary>A morph driven by animation, as named on the model: its geometry key and frame.</summary>
	public static string MorphName( string geometryKey, string frame ) => $"{geometryKey}|{frame.Trim().ToLowerInvariant()}";

	static List<(string, MorphDelta[])> CombineMorphs( List<(string, MorphDelta[])> a, List<(string, MorphDelta[])> b ) =>
		a is null ? b : b is null ? a : a.Concat( b ).ToList();

	/// <summary>
	/// A part's facial shapes as morphs on its model vertices. Everything from the NIF's vertices to the model's is affine
	/// (node transforms, attaching under a bone, units), so it's recovered by a least-squares fit of the one onto the other,
	/// and its linear part carries the offsets.
	/// </summary>
	static List<(string, MorphDelta[])> Morphs( FaceShapes shapes, System.Numerics.Vector3[] local, SkinnedVertex[] vertices )
	{
		int n = Math.Min( local.Length, vertices.Length );
		if ( n < 4 ) return null;
		var lc = System.Numerics.Vector3.Zero; var fc = Vector3.Zero;
		for ( int i = 0; i < n; i++ ) { lc += local[i]; fc += vertices[i].Position; }
		lc /= n; fc /= n;
		// A = (Σ y xᵀ)(Σ x xᵀ)⁻¹ on centred points
		double[,] xx = new double[3, 3], yx = new double[3, 3];
		for ( int i = 0; i < n; i++ )
		{
			var x = local[i] - lc; var y = vertices[i].Position - fc;
			double[] xv = { x.X, x.Y, x.Z }, yv = { y.x, y.y, y.z };
			for ( int r = 0; r < 3; r++ ) for ( int c = 0; c < 3; c++ ) { xx[r, c] += xv[r] * xv[c]; yx[r, c] += yv[r] * xv[c]; }
		}
		double det = xx[0, 0] * (xx[1, 1] * xx[2, 2] - xx[1, 2] * xx[2, 1]) - xx[0, 1] * (xx[1, 0] * xx[2, 2] - xx[1, 2] * xx[2, 0]) + xx[0, 2] * (xx[1, 0] * xx[2, 1] - xx[1, 1] * xx[2, 0]);
		double scale = (xx[0, 0] + xx[1, 1] + xx[2, 2]) / 3;
		if ( !(Math.Abs( det ) > 1e-9 * scale * scale * scale) ) return null; // flat: no unique fit
		var inv = new double[3, 3];
		for ( int r = 0; r < 3; r++ ) for ( int c = 0; c < 3; c++ )
		{
			int r1 = (c + 1) % 3, r2 = (c + 2) % 3, c1 = (r + 1) % 3, c2 = (r + 2) % 3;
			inv[r, c] = (xx[r1, c1] * xx[r2, c2] - xx[r1, c2] * xx[r2, c1]) / det;
		}
		var a = new double[3, 3];
		for ( int r = 0; r < 3; r++ ) for ( int c = 0; c < 3; c++ ) for ( int k = 0; k < 3; k++ ) a[r, c] += yx[r, k] * inv[k, c];
		var result = new List<(string, MorphDelta[])>();
		foreach ( var (name, offsets) in shapes.Shapes )
		{
			var deltas = new List<MorphDelta>();
			for ( int i = 0; i < Math.Min( n, offsets.Length ); i++ )
			{
				var d = offsets[i];
				if ( d.LengthSquared() < 1e-10f ) continue;
				var m = new Vector3( (float)(a[0, 0] * d.X + a[0, 1] * d.Y + a[0, 2] * d.Z), (float)(a[1, 0] * d.X + a[1, 1] * d.Y + a[1, 2] * d.Z), (float)(a[2, 0] * d.X + a[2, 1] * d.Y + a[2, 2] * d.Z) );
				deltas.Add( new MorphDelta( i, m, Vector3.Zero ) );
			}
			if ( deltas.Count > 0 ) result.Add( (name, deltas.ToArray()) );
		}
		return result.Count > 0 ? result : null;
	}

	/// <summary>Builds a prepared actor as a model (main thread): with its ragdoll when it has one, else a box to rest on.</summary>
	public static Model Build( OblivionMount mount, PreparedActor actor, string resourceName )
	{
		var builder = Model.Builder.WithName( resourceName );
		Vector3 viewMin = new( float.MaxValue ), viewMax = new( float.MinValue );
		// Oblivion's biped names with underscores (Bip01_L_Hand, Bip01_L_Finger01): the sandbox's finger poser knows that scheme
		static string Bone( string name ) => name?.Replace( ' ', '_' );
		foreach ( var bone in actor.Bones )
			builder.AddBone( Bone( bone.Name ), bone.Position, bone.Rotation, Bone( bone.Parent ) );
		// eyes and mouth on the head, facing the way the face does: the faceposer frames its close-up and handles by them
		var headBone = actor.Bones.FirstOrDefault( b => b.Name == "Bip01 Head" );
		string faceLog = OblivionLog.DebugEnabled && (actor.Eyes.Count > 0 || actor.Mouth is not null)
			? $"{actor.Eyes.Count} eyes, mouth {actor.Mouth?.ToString() ?? "none"}, head bone {(headBone is null ? "missing" : headBone.Position.ToString())}"
			: null;
		if ( actor.Eyes.Count == 2 && actor.Mouth is { } mouthAt && headBone is { } head )
		{
			var eyesAt = (actor.Eyes[0] + actor.Eyes[1]) * 0.5f;
			var facing = (eyesAt - head.Position).WithZ( 0 );
			if ( facing.Length > 0.01f )
			{
				// relative to the bone (ModelAttachments: its model-space transform is the bone's, applied to this)
				var headFrame = new Transform( head.Position, head.Rotation );
				var rotation = Rotation.LookAt( facing.Normal, Vector3.Up );
				var eyes = headFrame.ToLocal( new Transform( eyesAt, rotation ) );
				var mouth = headFrame.ToLocal( new Transform( mouthAt, rotation ) );
				builder.AddAttachment( "eyes", eyes.Position, eyes.Rotation, Bone( head.Name ) );
				builder.AddAttachment( "mouth", mouth.Position, mouth.Rotation, Bone( head.Name ) );
				if ( faceLog is not null ) faceLog += $"; eyes at {eyesAt}, mouth at {mouthAt}, facing {facing.Normal}";
			}
		}
		foreach ( var part in actor.Parts )
		{
			var mesh = new Mesh( CellObjects.GetMaterial( mount, part.Material, skinned: true ) );
			mesh.CreateVertexBuffer( part.Vertices.Length, part.Vertices );
			mesh.CreateIndexBuffer( part.Material.Indices.Length, part.Material.Indices );
			mesh.Bounds = part.Material.Bounds;
			if ( part.Morphs is not null )
				foreach ( var (morph, deltas) in part.Morphs ) mesh.AddMorph( morph, deltas );
			builder.AddMesh( mesh );
			viewMin = Vector3.Min( viewMin, part.Material.Bounds.Mins ); viewMax = Vector3.Max( viewMax, part.Material.Bounds.Maxs );
		}
		foreach ( var animation in actor.Animations )
		{
			var output = builder.AddAnimation( animation.Name, animation.FrameRate ).WithLooping( animation.Looping );
			foreach ( var frame in animation.Frames )
				output.AddFrame( frame.AsSpan() );
		}
		if ( actor.Bodies.Count > 1 )
		{
			var surface = Surface.FindByName( "flesh" );
			foreach ( var body in actor.Bodies )
			{
				var output = builder.AddBody( Math.Max( body.Mass, 0.5f ), surface, Bone( body.Bone ) ).SetBindPose( body.Pose );
				foreach ( var capsule in body.Capsules ) output.AddCapsule( capsule );
				foreach ( var sphere in body.Spheres ) output.AddSphere( sphere );
				foreach ( var (half, at) in body.Boxes ) output.AddBox( half, at );
				foreach ( var hull in body.Hulls )
				{
					output.AddHull( hull.AsSpan(), null, null );
					// A ragdoll body whose only shape is a hull (the sheep's head, the boar's calves) came out without mass in
					// s&box: it ignored gravity and dragged the rest of the ragdoll along on its momentum. A box around the
					// hull's points gives it a solid shape (and a sound mass) either way; the hull still collides as itself.
					var min = hull[0]; var max = hull[0];
					foreach ( var p in hull ) { min = Vector3.Min( min, p ); max = Vector3.Max( max, p ); }
					var half = (max - min) * 0.5f;
					if ( half.x > 0.01f && half.y > 0.01f && half.z > 0.01f ) output.AddBox( half, new Transform( (min + max) * 0.5f ) );
				}
			}
			foreach ( var joint in actor.Joints )
			{
				if ( joint.Hinge )
					// Havok measures the child against its parent; s&box the parent against the child
					builder.AddHingeJoint( joint.A, joint.B, joint.FrameA, joint.FrameB, false ).WithTwistLimit( -joint.TwistMax, -joint.TwistMin );
				else
					builder.AddBallJoint( joint.A, joint.B, joint.FrameA, joint.FrameB, false ).WithSwingLimit( joint.Swing ).WithTwistLimit( joint.TwistMin, joint.TwistMax );
			}
		}
		else if ( actor.Hull is { } hull )
			foreach ( var (center, half, _) in hull.Boxes )
				builder.AddCollisionBox( new Vector3( half.X, half.Y, half.Z ) * OblivionUnits.Scale, OblivionUnits.ToSbox( center ) );
		// square across the ground: the sandbox's spawner turns a prefab 90° when it's deeper than it is wide
		// (EntitySpawner.GetYawCorrection), which robes and capes can make a character
		if ( viewMin.x <= viewMax.x )
		{
			float r = Math.Max( Math.Max( -viewMin.x, viewMax.x ), Math.Max( -viewMin.y, viewMax.y ) );
			builder.WithViewBounds( new BBox( new Vector3( -r, -r, viewMin.z ), new Vector3( r, r, viewMax.z ) ) );
		}
		var model = builder.Create();
		ActorLocomotion.Register( resourceName, actor.Animations.ToDictionary( a => a.Name, a => a.MoveSpeed, StringComparer.OrdinalIgnoreCase ) );
		var modelMorphs = new HashSet<string>( actor.Parts.Where( p => p.Morphs is not null ).SelectMany( p => p.Morphs.Select( m => m.Name ) ), StringComparer.OrdinalIgnoreCase );
		ActorLocomotion.RegisterSequences( resourceName, actor.Animations.ToDictionary( a => a.Name, a => new ActorSequence( a.Duration, a.TextKeys ?? [],
			a.Morphs?.Where( m => modelMorphs.Contains( m.Key ) ).ToDictionary( m => m.Key, m => m.Value, StringComparer.OrdinalIgnoreCase ), a.FrameRate ), StringComparer.OrdinalIgnoreCase ),
			modelMorphs.Where( m => m.Contains( '|' ) ).ToArray() );
		if ( faceLog is not null )
			OblivionLog.Debug( $"{resourceName}: face {faceLog}; attachments read back: eyes {model.Attachments.GetTransform( "eyes" )?.Position.ToString() ?? "none"}, mouth {model.Attachments.GetTransform( "mouth" )?.Position.ToString() ?? "none"} ({model.Attachments.Count} in all)" );
		return model;
	}

	static Rotation ToRotation( System.Numerics.Quaternion q ) => new( q.X, q.Y, q.Z, q.W );

	static void Log( string message ) => OblivionLog.Info( message );
}

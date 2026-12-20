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
	public sealed record Bone( string Name, string Parent, Vector3 Position, Rotation Rotation, Transform Local );
	public sealed record Part( PreparedModel.Part Material, SkinnedVertex[] Vertices );
	public sealed record Animation( string Name, float FrameRate, bool Looping, Transform[][] Frames );

	public string Name;
	public List<Bone> Bones = new();
	public List<Part> Parts = new();
	public List<Animation> Animations = new();
	public NifCollision Hull;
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
	public readonly record struct PartSource( string Path, Func<NifMeshPart, string> Texture = null, string AttachBone = null, float[] AttachRotation = null );

	/// <summary>Baked animations by skeleton and file: characters share theirs.</summary>
	static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<PreparedActor.Animation>> _animations = new();

	public static PreparedActor Prepare( OblivionMount mount, string name, string skeletonPath, IEnumerable<PartSource> parts, IEnumerable<(string Name, string Path)> animations )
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
			var local = new NifTransform( node.Translation, node.Rotation, node.Scale );
			boneIndex[node.Name] = actor.Bones.Count;
			actor.Bones.Add( new PreparedActor.Bone( node.Name, parent, OblivionUnits.ToSbox( world.Translation ), ToRotation( world.Rotation ), ToTransform( local ) ) );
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
			var model = NifModel.Build( partNif, skeleton );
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
				actor.Parts.Add( new PreparedActor.Part( prepared, vertices ) );
				points.AddRange( part.Positions );
			}
		}

		// A hull around the bind pose, so a spawned actor rests on the ground
		if ( points.Count >= 4 )
		{
			actor.Hull = new NifCollision();
			var min = points.Aggregate( System.Numerics.Vector3.Min );
			var max = points.Aggregate( System.Numerics.Vector3.Max );
			actor.Hull.Boxes.Add( ((min + max) / 2, (max - min) / 2, System.Numerics.Quaternion.Identity) );
		}

		// Animations: each .kf sampled at FrameRate, bones it doesn't drive held at their bind pose
		var nodes = new Dictionary<string, NifNode>( StringComparer.OrdinalIgnoreCase );
		foreach ( var node in skeletonNif.Blocks.OfType<NifNode>() )
			if ( node.Name is { Length: > 0 } ) nodes.TryAdd( node.Name, node );
		var bones = string.Join( "|", actor.Bones.Select( b => b.Name ) ).GetHashCode();
		foreach ( var (animationName, path) in animations )
		{
			if ( !mount.Archives.TryGet( path, out _ ) ) continue;
			var key = $"{skeletonPath}|{bones}|{path}|{animationName}";
			var baked = _animations.GetOrAdd( key, _ => new Lazy<PreparedActor.Animation>( () => Bake( mount, actor, nodes, animationName, path, name ) ) ).Value;
			if ( baked is not null ) actor.Animations.Add( baked );
		}
		return actor;
	}

	static PreparedActor.Animation Bake( OblivionMount mount, PreparedActor actor, Dictionary<string, NifNode> nodes, string animationName, string path, string name )
	{
		{
			try
			{
				var animation = NifAnimation.Read( NifFile.Read( mount.Archives.Read( path ) ) );
				int frames = Math.Max( 2, (int)MathF.Ceiling( animation.Duration * FrameRate ) + 1 );
				var baked = new Transform[frames][];
				for ( int f = 0; f < frames; f++ )
				{
					float time = animation.Start + Math.Min( f / FrameRate, animation.Duration );
					var frame = baked[f] = new Transform[actor.Bones.Count];
					for ( int b = 0; b < actor.Bones.Count; b++ )
					{
						var bone = actor.Bones[b];
						var bind = nodes[bone.Name];
						var t = bind.Translation;
						var q = new NifTransform( default, bind.Rotation, 1 ).Rotation;
						float s = bind.Scale == 0 ? 1 : bind.Scale;
						if ( animation.Tracks.TryGetValue( bone.Name, out var track ) )
						{
							var pose = track.Sample( time );
							t = pose.Translation ?? t;
							q = pose.Rotation ?? q;
							s = pose.Scale ?? s;
						}
						// Bip01 is the accumulation root: its horizontal travel is root motion the game moves the reference by
						if ( b == 0 || string.Equals( bone.Name, AccumRoot, StringComparison.OrdinalIgnoreCase ) )
							t = new System.Numerics.Vector3( bind.Translation.X, bind.Translation.Y, t.Z );
						frame[b] = new Transform( OblivionUnits.ToSbox( t ), new Rotation( q.X, q.Y, q.Z, q.W ), s );
					}
				}
				return new PreparedActor.Animation( animationName, FrameRate, animation.CycleType == 0, baked );
			}
			catch ( Exception e ) { Log( $"{name}: animation {path}: {e.Message}" ); return null; }
		}
	}

	/// <summary>Builds a prepared actor as a model (main thread).</summary>
	public static Model Build( OblivionMount mount, PreparedActor actor, string resourceName )
	{
		var builder = Model.Builder.WithName( resourceName );
		foreach ( var bone in actor.Bones )
			builder.AddBone( bone.Name, bone.Position, bone.Rotation, bone.Parent );
		foreach ( var part in actor.Parts )
		{
			var mesh = new Mesh( CellObjects.GetMaterial( mount, part.Material ) );
			mesh.CreateVertexBuffer( part.Vertices.Length, part.Vertices );
			mesh.CreateIndexBuffer( part.Material.Indices.Length, part.Material.Indices );
			mesh.Bounds = part.Material.Bounds;
			builder.AddMesh( mesh );
		}
		foreach ( var animation in actor.Animations )
		{
			var output = builder.AddAnimation( animation.Name, animation.FrameRate ).WithLooping( animation.Looping );
			foreach ( var frame in animation.Frames )
				output.AddFrame( frame.AsSpan() );
		}
		if ( actor.Hull is { } hull )
			foreach ( var (center, half, _) in hull.Boxes )
				builder.AddCollisionBox( new Vector3( half.X, half.Y, half.Z ) * OblivionUnits.Scale, OblivionUnits.ToSbox( center ) );
		return builder.Create();
	}

	static Rotation ToRotation( System.Numerics.Quaternion q ) => new( q.X, q.Y, q.Z, q.W );

	static Transform ToTransform( NifTransform t )
	{
		var q = t.Rotation;
		return new Transform( OblivionUnits.ToSbox( t.Translation ), new Rotation( q.X, q.Y, q.Z, q.W ), t.Scale );
	}

	static void Log( string message ) => Sandbox.Internal.GlobalGameNamespace.Log.Warning( $"Oblivion: {message}" );
}

using System;
using System.Collections.Generic;
using System.Linq;

namespace Oblivion.Formats.Nif;

using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;
using Quaternion = System.Numerics.Quaternion;

/// <summary>One drawable piece of a model: triangles in model space (game units) with what the game draws them with.</summary>
public sealed class NifMeshPart
{
	public string Name;
	/// <summary>The geometry its vertices came from, one for one.</summary>
	public NifGeometryData Data;
	public Vector3[] Positions;
	public Vector3[] Normals;
	public Vector2[] Uvs;
	/// <summary>Vertex colours (linear 0..1 as stored, i.e. display values), or empty.</summary>
	public Vector4[] Colors;
	public int[] Indices;

	/// <summary>The base texture's archive path (lower case, under <c>textures\</c>), or null.</summary>
	public string Texture;
	public Vector3 Diffuse = Vector3.One;
	public Vector3 Emissive;
	public float Alpha = 1;
	/// <summary>Vertex colours multiply the lit colour (NiVertexColorProperty source ambient-diffuse, the default).</summary>
	public bool VertexColors = true;
	public bool AlphaBlend;
	public bool AlphaTest;
	public byte AlphaThreshold;
	public bool TwoSided;
	/// <summary>Depth is written (NiZBufferProperty's write bit; Gamebryo's default when there is none).</summary>
	public bool DepthWrite = true;

	/// <summary>Its NiMaterialProperty's name ("skin" marks a body shape the race's skin texture replaces).</summary>
	public string MaterialName;

	/// <summary>The NiAlphaProperty's blend factors (Gamebryo's AlphaFunction: 0 one, 1 zero, 6 source alpha, 7 inverse source alpha…).</summary>
	public int BlendSource = 6, BlendDestination = 7;
	/// <summary>Blended as source alpha onto the destination unchanged (SRCALPHA, ONE): fire, waterfalls, glows.</summary>
	public bool Additive => AlphaBlend && BlendDestination == 0;
	/// <summary>NiVertexColorProperty: vertex colours as 0 nothing, 1 emissive, 2 ambient and diffuse; lighting 0 emissive only, 1 all.</summary>
	public uint VertexMode = 2, LightingMode = 1;

	/// <summary>The block indices of the NiTexturingProperty and NiMaterialProperty in force (-1 when none), for animating them.</summary>
	public int TexturingProperty = -1, MaterialProperty = -1;
	/// <summary>The node (block index) whose space the part is in when the model is split at moving nodes, else -1 (the root's).</summary>
	public int Pivot = -1;

	/// <summary>The names of the nodes above this part, root first (for attaching a rigid part to a skeleton's bone).</summary>
	public string[] Ancestors = [];

	/// <summary>For a skinned part, the bones it's bound to (node names); positions and normals are then in the bind pose.</summary>
	public string[] Bones;
	/// <summary>Per vertex, up to four (index into <see cref="Bones"/>, weight) with weights summing to 1.</summary>
	public (byte Bone, float Weight)[][] Influences;
}

/// <summary>A ragdoll body: the node it moves, its offset from that node, its mass and friction, its shapes in its own space.</summary>
public sealed record NifRagdollBody( string Bone, NifModel.Transform Offset, float Mass, float Friction, NifCollision Shapes );

/// <summary>A constraint between two ragdoll bodies, named by their nodes: entity A first.</summary>
public sealed record NifRagdollJoint( string BoneA, string BoneB, NifConstraint Constraint );

public sealed record NifRagdoll( List<NifRagdollBody> Bodies, List<NifRagdollJoint> Joints );

/// <summary>Collision for a model, in model space (game units): triangle meshes and convex pieces.</summary>
public sealed class NifCollision
{
	public readonly List<(Vector3[] Positions, int[] Indices)> Meshes = new();
	public readonly List<Vector3[]> Hulls = new();
	public readonly List<(Vector3 Center, Vector3 HalfExtents, Quaternion Rotation)> Boxes = new();
	public readonly List<(Vector3 Center, float Radius)> Spheres = new();
	public readonly List<(Vector3 A, Vector3 B, float Radius)> Capsules = new();
	public bool IsEmpty => Meshes.Count == 0 && Hulls.Count == 0 && Boxes.Count == 0 && Spheres.Count == 0 && Capsules.Count == 0;
}

/// <summary>
/// A NIF flattened the way the game shows it: every visible NiTriShape/NiTriStrips under the root, moved into model space by
/// its nodes' transforms and given the properties in force along its path (Gamebryo properties apply to a node's whole
/// subtree unless a nearer one of the same type overrides them), and every bhk collision shape under the root. Nodes
/// named EditorMarker are removed, as the game removes them (GlobalFunc's editor marker culling), and so are hidden ones.
/// </summary>
public sealed class NifModel
{
	/// <summary>Game units per Havok unit (the game's hkFactor, 0.142876729, inverted).</summary>
	public const float HavokScale = 1f / 0.142876729f;

	public readonly List<NifMeshPart> Parts = new();
	public readonly NifCollision Collision = new();

	/// <summary>Havok layers that don't block: water, triggers, non-collidable, cloud traps, portals and the like.</summary>
	static bool Solid( byte layer ) => layer is not (11 or 12 or 15 or 16 or 18 or 19 or 24 or 25 or 26 or 27);

	/// <summary>
	/// Flattens a NIF. Skinned shapes are posed by their bones (Σ weight × bone world × bone's skin transform × vertex, as
	/// Gamebryo skins), the bone worlds taken from <paramref name="skeleton"/> by node name where given (the skeleton a
	/// creature or character part is attached to), else from the file's own nodes.
	/// </summary>
	public static NifModel Build( NifFile nif, IReadOnlyDictionary<string, Transform> skeleton = null ) => Build( nif, skeleton, null );

	/// <summary>
	/// Flattens a NIF split at <paramref name="pivots"/> (nodes that move on their own): each shape under one is kept in the
	/// nearest such node's space and marked with it (<see cref="NifMeshPart.Pivot"/>), and a pivot shows even when its rest
	/// flags hide it (its animation decides). Collision stays in the root's space at rest.
	/// </summary>
	public static NifModel Build( NifFile nif, IReadOnlyDictionary<string, Transform> skeleton, IReadOnlySet<int> pivots )
	{
		var model = new NifModel { _skeleton = skeleton, _pivots = pivots };
		var byIndex = new Dictionary<int, NifBlock>();
		foreach ( var block in nif.Blocks )
			byIndex[block.Index] = block;

		// The roots: avobjects no node lists as a child (Oblivion's files have one, block 0)
		var children = new HashSet<int>();
		foreach ( var node in nif.Blocks.OfType<NifNode>() )
			foreach ( int child in node.Children )
				children.Add( child );
		foreach ( var root in nif.Blocks.OfType<NifAVObject>().Where( b => !children.Contains( b.Index ) ).Take( 1 ) )
		{
			model._worlds = NodeWorlds( byIndex, root );
			model.Walk( byIndex, root, Transform.Identity, Transform.Identity, -1, new Dictionary<string, NifProperty>(), 0, isRoot: true, [] );
		}
		return model;
	}

	IReadOnlyDictionary<string, Transform> _skeleton;
	IReadOnlySet<int> _pivots;
	Dictionary<int, Transform> _worlds = new();

	/// <summary>Every node's transform in the file's root space, by block index.</summary>
	public static Dictionary<int, Transform> NodeWorlds( Dictionary<int, NifBlock> blocks, NifAVObject root )
	{
		var worlds = new Dictionary<int, Transform>();
		void Visit( NifAVObject obj, Transform parent, int depth )
		{
			if ( depth > 64 || worlds.ContainsKey( obj.Index ) ) return;
			var world = parent * new Transform( obj.Translation, obj.Rotation, obj.Scale );
			worlds[obj.Index] = world;
			if ( obj is NifNode node )
				foreach ( int child in node.Children )
					if ( blocks.TryGetValue( child, out var next ) && next is NifAVObject av )
						Visit( av, world, depth + 1 );
		}
		Visit( root, Transform.Identity, 0 );
		return worlds;
	}

	/// <summary>
	/// The Havok ragdoll a skeleton carries: each node's rigid body (its shapes in the body's own space, game units, and the
	/// body's offset from its node, set by bhkRigidBodyT), and each ragdoll or limited hinge constraint between two of them,
	/// entity A (the body carrying it, the child) first.
	/// </summary>
	public static NifRagdoll Ragdoll( NifFile nif )
	{
		var blocks = nif.Blocks.ToDictionary( b => b.Index );
		var bodies = new List<NifRagdollBody>();
		var byBody = new Dictionary<int, string>();
		foreach ( var node in nif.Blocks.OfType<NifNode>() )
		{
			if ( node.Collision < 0 || string.IsNullOrEmpty( node.Name ) || !blocks.TryGetValue( node.Collision, out var c ) || c is not NifCollisionObject collision
				|| !blocks.TryGetValue( collision.Body, out var b ) || b is not NifRigidBody body || byBody.ContainsKey( collision.Body ) )
				continue;
			var offset = body.Transformed
				? new Transform( new Vector3( body.Translation.X, body.Translation.Y, body.Translation.Z ) * HavokScale,
					Transform.FromQuaternion( new Quaternion( body.Rotation.X, body.Rotation.Y, body.Rotation.Z, body.Rotation.W ) ), 1 )
				: Transform.Identity;
			var shapes = new NifModel();
			shapes.AddShape( blocks, body.Shape, Transform.Identity, 0 );
			bodies.Add( new NifRagdollBody( node.Name, offset, body.Mass, body.Friction, shapes.Collision ) );
			byBody[collision.Body] = node.Name;
		}
		var joints = new List<NifRagdollJoint>();
		foreach ( var (index, bone) in byBody )
			foreach ( int constraint in ((NifRigidBody)blocks[index]).Constraints )
				if ( blocks.TryGetValue( constraint, out var k ) && k is NifConstraint joint
					&& byBody.TryGetValue( joint.EntityA, out var a ) && byBody.TryGetValue( joint.EntityB, out var other ) && a != other )
					joints.Add( new NifRagdollJoint( a, other, joint ) );
		return new NifRagdoll( bodies, joints.DistinctBy( j => j.Constraint.Index ).ToList() );
	}

	/// <summary>A NIF's nodes by name, in its root space (a skeleton's bind pose).</summary>
	public static Dictionary<string, Transform> NamedNodeWorlds( NifFile nif )
	{
		var byIndex = nif.Blocks.ToDictionary( b => b.Index );
		var children = new HashSet<int>( nif.Blocks.OfType<NifNode>().SelectMany( n => n.Children ) );
		var result = new Dictionary<string, Transform>( StringComparer.OrdinalIgnoreCase );
		if ( nif.Blocks.OfType<NifAVObject>().FirstOrDefault( b => !children.Contains( b.Index ) ) is not { } root )
			return result;
		foreach ( var (index, world) in NodeWorlds( byIndex, root ) )
			if ( byIndex[index] is NifNode { Name: { Length: > 0 } name } )
				result.TryAdd( name, world );
		return result;
	}

	void Walk( Dictionary<int, NifBlock> blocks, NifAVObject obj, Transform parent, Transform drawParent, int pivot, Dictionary<string, NifProperty> inherited, int depth, bool isRoot, string[] ancestors )
	{
		if ( depth > 64 || string.Equals( obj.Name, "EditorMarker", StringComparison.OrdinalIgnoreCase ) )
			return;
		var local = new Transform( obj.Translation, obj.Rotation, obj.Scale );
		var world = parent * local;
		// shapes are drawn in the space of the nearest moving node (the root's when there is none)
		bool isPivot = _pivots is not null && _pivots.Contains( obj.Index );
		var draw = isPivot ? Transform.Identity : drawParent * local;
		if ( isPivot ) pivot = obj.Index;

		if ( obj.Collision >= 0 && blocks.TryGetValue( obj.Collision, out var c ) && c is NifCollisionObject collision
			&& blocks.TryGetValue( collision.Body, out var b ) && b is NifRigidBody body && Solid( body.Layer ) )
		{
			var bodyTransform = world;
			if ( body.Transformed )
				bodyTransform = world * new Transform( new Vector3( body.Translation.X, body.Translation.Y, body.Translation.Z ) * HavokScale,
					Transform.FromQuaternion( new Quaternion( body.Rotation.X, body.Rotation.Y, body.Rotation.Z, body.Rotation.W ) ), 1 );
			AddShape( blocks, body.Shape, bodyTransform, 0 );
		}

		// The root's hidden flag doesn't hide the model (BSFadeNode roots of some statics carry it); deeper ones do
		if ( obj.Hidden && !isRoot && !isPivot )
			return;

		var properties = inherited;
		if ( obj.Properties.Length > 0 )
		{
			properties = new Dictionary<string, NifProperty>( inherited );
			foreach ( int index in obj.Properties )
				if ( blocks.TryGetValue( index, out var p ) && p is NifProperty property )
					properties[property.Type] = property;
		}

		switch ( obj )
		{
			case NifNode node:
				string[] below = null; // the children's ancestors, shared by them all
				foreach ( int child in node.Children )
					if ( blocks.TryGetValue( child, out var next ) && next is NifAVObject av )
						Walk( blocks, av, world, draw, pivot, properties, depth + 1, false, below ??= [.. ancestors, node.Name ?? ""] );
				break;
			case NifGeometry geometry when blocks.TryGetValue( geometry.DataRef, out var d ) && d is NifGeometryData data:
				int before = Parts.Count;
				AddPart( blocks, geometry, data, _pivots is null ? world : draw, properties );
				if ( Parts.Count > before )
				{
					Parts[^1].Ancestors = ancestors;
					Parts[^1].Pivot = pivot;
				}
				break;
		}
	}

	/// <summary>
	/// Poses a skinned part's vertices by its bones and keeps each vertex's four strongest influences. Vertices no bone
	/// moves stay where <paramref name="world"/> puts them.
	/// </summary>
	void Skin( NifMeshPart part, Dictionary<int, NifBlock> blocks, NifSkinInstance skin, NifSkinData skinData, NifGeometryData data, Transform world )
	{
		int bones = skin.Bones.Length, count = data.Vertices.Length;
		part.Bones = new string[bones];
		var transforms = new Transform[bones];
		for ( int i = 0; i < bones; i++ )
		{
			var node = blocks.GetValueOrDefault( skin.Bones[i] ) as NifAVObject;
			part.Bones[i] = node?.Name ?? $"bone{i}";
			var boneWorld = _skeleton is not null && node?.Name is { } name && _skeleton.TryGetValue( name, out var fromSkeleton )
				? fromSkeleton
				: node is not null && _worlds.TryGetValue( node.Index, out var own ) ? own : Transform.Identity;
			var bind = skinData.Bones[i].Transform;
			transforms[i] = boneWorld * new Transform( bind.Translation, bind.Rotation, bind.Scale );
		}

		// Σ weight × bone transform × vertex over every influence (normalised by the total below), and the four strongest
		// influences of each vertex, strongest first (ties keep bone order), in flat arrays
		bool normals = data.Normals.Length == count;
		var positions = part.Positions;
		var normalSums = part.Normals;
		var totals = new float[count];
		var topBones = new byte[count * 4];
		var topWeights = new float[count * 4];
		var used = new byte[count];
		for ( int b = 0; b < bones; b++ )
		{
			var transform = transforms[b];
			foreach ( var (vertex, weight) in skinData.Bones[b].Weights )
			{
				if ( vertex >= count || !(weight > 0) ) continue;
				totals[vertex] += weight;
				positions[vertex] += transform.Point( data.Vertices[vertex] ) * weight;
				if ( normals ) normalSums[vertex] += transform.Direction( data.Normals[vertex] ) * weight;

				int at = vertex * 4, n = used[vertex], slot = n;
				while ( slot > 0 && topWeights[at + slot - 1] < weight ) slot--;
				if ( slot >= 4 ) continue;
				for ( int k = Math.Min( n, 3 ); k > slot; k-- )
				{
					topBones[at + k] = topBones[at + k - 1];
					topWeights[at + k] = topWeights[at + k - 1];
				}
				topBones[at + slot] = (byte)b;
				topWeights[at + slot] = weight;
				if ( n < 4 ) used[vertex] = (byte)(n + 1);
			}
		}

		part.Influences = new (byte, float)[count][];
		for ( int v = 0; v < count; v++ )
		{
			if ( used[v] == 0 )
			{
				part.Influences[v] = [(0, 1f)];
				positions[v] = world.Point( data.Vertices[v] );
				if ( normals ) normalSums[v] = Vector3.Normalize( world.Direction( data.Normals[v] ) );
				continue;
			}
			positions[v] /= totals[v];
			if ( normals )
				normalSums[v] = normalSums[v].LengthSquared() > 0 ? Vector3.Normalize( normalSums[v] ) : Vector3.Normalize( world.Direction( data.Normals[v] ) );
			int at = v * 4, k = used[v];
			float sum = 0;
			for ( int i = 0; i < k; i++ ) sum += topWeights[at + i];
			var influences = new (byte, float)[k];
			for ( int i = 0; i < k; i++ ) influences[i] = (topBones[at + i], topWeights[at + i] / sum);
			part.Influences[v] = influences;
		}
	}

	void AddPart( Dictionary<int, NifBlock> blocks, NifGeometry geometry, NifGeometryData data, Transform world, Dictionary<string, NifProperty> properties )
	{
		if ( data.Vertices.Length == 0 || data.Indices.Length == 0 )
			return;
		int count = data.Vertices.Length;
		var part = new NifMeshPart
		{
			Data = data,
			Name = geometry.Name,
			Positions = new Vector3[count],
			Normals = new Vector3[count],
			Colors = data.Colors,
			Indices = data.Indices,
		};
		if ( blocks.GetValueOrDefault( geometry.SkinInstanceRef ) is NifSkinInstance skin && blocks.GetValueOrDefault( skin.DataRef ) is NifSkinData skinData
			&& skinData.Bones.Length == skin.Bones.Length && skin.Bones.Length is > 0 and <= 255 )
			Skin( part, blocks, skin, skinData, data, world ); // posed by its bones: the rigid pass below would be overwritten
		else
		{
			bool normals = data.Normals.Length == count;
			for ( int v = 0; v < count; v++ )
			{
				part.Positions[v] = world.Point( data.Vertices[v] );
				if ( normals ) part.Normals[v] = Vector3.Normalize( world.Direction( data.Normals[v] ) );
			}
		}

		ApplyProperties( part, blocks.GetValueOrDefault, properties, data );

		// A mirroring transform turns the triangles inside out: flip their winding back
		if ( world.Determinant < 0 )
		{
			var flipped = (int[])part.Indices.Clone();
			for ( int i = 0; i + 2 < flipped.Length; i += 3 )
				(flipped[i + 1], flipped[i + 2]) = (flipped[i + 2], flipped[i + 1]);
			part.Indices = flipped;
		}
		Parts.Add( part );
	}

	/// <summary>
	/// Sets a part's surface from the properties in force on it (texturing, material, vertex colour, alpha, z-buffer,
	/// stencil); with no geometry (a particle system's) only the surface.
	/// </summary>
	public static void ApplyProperties( NifMeshPart part, Func<int, NifBlock> get, IReadOnlyDictionary<string, NifProperty> properties, NifGeometryData data )
	{
		if ( properties.GetValueOrDefault( "NiTexturingProperty" ) is NifTexturing texturing )
		{
			part.TexturingProperty = texturing.Index;
			if ( data is not null && texturing.BaseUvSet < data.UvSets.Length )
				part.Uvs = data.UvSets[texturing.BaseUvSet];
			if ( get( texturing.BaseSource ) is NifSourceTexture source )
				part.Texture = TexturePath( source.FileName );
		}
		if ( data is not null )
			part.Uvs ??= data.UvSets.Length > 0 ? data.UvSets[0] : new Vector2[data.Vertices.Length];

		if ( properties.GetValueOrDefault( "NiMaterialProperty" ) is NifMaterial material )
		{
			part.MaterialName = material.Name;
			part.MaterialProperty = material.Index;
			part.Diffuse = material.Diffuse;
			part.Emissive = material.Emissive;
			part.Alpha = material.Alpha;
		}
		if ( properties.GetValueOrDefault( "NiVertexColorProperty" ) is NifVertexColorProperty vertexColor )
		{
			part.VertexColors = vertexColor.VertexMode == 2;
			part.VertexMode = vertexColor.VertexMode;
			part.LightingMode = vertexColor.LightingMode;
		}
		if ( properties.GetValueOrDefault( "NiAlphaProperty" ) is NifAlpha alpha )
		{
			part.AlphaBlend = (alpha.Flags & 1) != 0;
			part.AlphaTest = (alpha.Flags & 0x200) != 0;
			part.AlphaThreshold = alpha.Threshold;
			part.BlendSource = (alpha.Flags >> 1) & 0xF;
			part.BlendDestination = (alpha.Flags >> 5) & 0xF;
		}
		if ( properties.GetValueOrDefault( "NiZBufferProperty" ) is NifZBuffer zbuffer )
			part.DepthWrite = zbuffer.Write;
		if ( properties.GetValueOrDefault( "NiStencilProperty" ) is NifStencil stencil )
			part.TwoSided = stencil.TwoSided;

	}

	/// <summary>The archive path of a texture a NIF names: lower case, backslashes, under <c>textures\</c>.</summary>
	public static string TexturePath( string name )
	{
		if ( string.IsNullOrWhiteSpace( name ) )
			return null;
		var path = name.Replace( '/', '\\' ).TrimStart( '\\' ).ToLowerInvariant();
		int at = path.IndexOf( "textures\\", StringComparison.Ordinal );
		return at >= 0 ? path[at..] : "textures\\" + path;
	}

	void AddShape( Dictionary<int, NifBlock> blocks, int index, Transform transform, int depth )
	{
		if ( depth > 16 || !blocks.TryGetValue( index, out var block ) )
			return;
		switch ( block )
		{
			case NifShapeContainer { Type: "bhkMoppBvTreeShape" or "bhkListShape" } container:
				foreach ( int child in container.Shapes )
					AddShape( blocks, child, transform, depth + 1 );
				break;

			case NifShapeContainer { Transform: { } m } container:
				// hkTransform, column by column: rotation columns, then the translation (Havok units)
				var rotation = new[] { m[0], m[4], m[8], m[1], m[5], m[9], m[2], m[6], m[10] };
				var local = new Transform( new Vector3( m[12], m[13], m[14] ) * HavokScale, rotation, 1 );
				foreach ( int child in container.Shapes )
					AddShape( blocks, child, transform * local, depth + 1 );
				break;

			case NifTriStripsShape strips:
				// The strips' NiTriStripsData are in the node's space, in game units
				foreach ( int dataIndex in strips.Data )
					if ( blocks.TryGetValue( dataIndex, out var d ) && d is NifGeometryData data && data.Indices.Length > 0 )
						Collision.Meshes.Add( (data.Vertices.Select( transform.Point ).ToArray(), data.Indices) );
				break;

			case NifConvexShape convex when convex.Vertices.Length >= 4:
				Collision.Hulls.Add( convex.Vertices.Select( v => transform.Point( new Vector3( v.X, v.Y, v.Z ) * HavokScale ) ).ToArray() );
				break;

			case NifPrimitiveShape { Type: "bhkBoxShape" } box:
				Collision.Boxes.Add( (transform.Point( Vector3.Zero ), box.Dimensions * HavokScale * transform.Scale, transform.Rotation) );
				break;

			case NifPrimitiveShape { Type: "bhkSphereShape" } sphere:
				Collision.Spheres.Add( (transform.Point( Vector3.Zero ), sphere.Radius * HavokScale * transform.Scale) );
				break;

			case NifPrimitiveShape { Type: "bhkCapsuleShape" } capsule:
				Collision.Capsules.Add( (transform.Point( capsule.First * HavokScale ), transform.Point( capsule.Second * HavokScale ), capsule.Radius * HavokScale * transform.Scale) );
				break;
		}
	}

	/// <summary>A Gamebryo transform: p' = R·(s·p) + t, R row-major acting on column vectors.</summary>
	public readonly struct Transform
	{
		public readonly Vector3 Translation;
		public readonly float[] R;
		public readonly float Scale;

		/// <summary>The identity rotation, shared: transforms never modify their rotation arrays.</summary>
		static readonly float[] IdentityRotation = [1, 0, 0, 0, 1, 0, 0, 0, 1];

		public static Transform Identity => new( Vector3.Zero, IdentityRotation, 1 );

		public Transform( Vector3 translation, float[] rotation, float scale )
		{
			Translation = translation;
			R = rotation is { Length: 9 } ? rotation : IdentityRotation;
			Scale = scale == 0 ? 1 : scale;
		}

		public Vector3 Direction( Vector3 v ) => new(
			R[0] * v.X + R[1] * v.Y + R[2] * v.Z,
			R[3] * v.X + R[4] * v.Y + R[5] * v.Z,
			R[6] * v.X + R[7] * v.Y + R[8] * v.Z );

		public Vector3 Point( Vector3 p ) => Direction( p * Scale ) + Translation;

		/// <summary>The inverse, for a rotation that is orthonormal.</summary>
		public Transform Inverse()
		{
			var r = new[] { R[0], R[3], R[6], R[1], R[4], R[7], R[2], R[5], R[8] };
			var inverse = new Transform( Vector3.Zero, r, 1 / Scale );
			var t = inverse.Direction( Translation ) / Scale;
			return new Transform( -t, r, 1 / Scale );
		}

		public float Determinant => R[0] * (R[4] * R[8] - R[5] * R[7]) - R[1] * (R[3] * R[8] - R[5] * R[6]) + R[2] * (R[3] * R[7] - R[4] * R[6]);

		/// <summary>NiTransform composition: this applied after <paramref name="b"/>.</summary>
		public static Transform operator *( Transform a, Transform b )
		{
			float[] r;
			if ( ReferenceEquals( b.R, IdentityRotation ) ) r = a.R;
			else if ( ReferenceEquals( a.R, IdentityRotation ) ) r = b.R;
			else
			{
				r = new float[9];
				for ( int i = 0; i < 3; i++ )
					for ( int j = 0; j < 3; j++ )
						r[i * 3 + j] = a.R[i * 3] * b.R[j] + a.R[i * 3 + 1] * b.R[3 + j] + a.R[i * 3 + 2] * b.R[6 + j];
			}
			return new Transform( a.Point( b.Translation ), r, a.Scale * b.Scale );
		}

		/// <summary>The rotation as a quaternion (for column vectors).</summary>
		public Quaternion Rotation
		{
			get
			{
				// System.Numerics matrices are row-vector, so feed it the transpose
				var m = new System.Numerics.Matrix4x4(
					R[0], R[3], R[6], 0,
					R[1], R[4], R[7], 0,
					R[2], R[5], R[8], 0,
					0, 0, 0, 1 );
				return Quaternion.Normalize( Quaternion.CreateFromRotationMatrix( m ) );
			}
		}

		public static float[] FromQuaternion( Quaternion q )
		{
			// The column-vector matrix of q: transpose of System.Numerics' row-vector one
			var m = System.Numerics.Matrix4x4.CreateFromQuaternion( Quaternion.Normalize( q ) );
			return [m.M11, m.M21, m.M31, m.M12, m.M22, m.M32, m.M13, m.M23, m.M33];
		}
	}
}

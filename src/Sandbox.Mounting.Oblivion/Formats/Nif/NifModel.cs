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
}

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

	public static NifModel Build( NifFile nif )
	{
		var model = new NifModel();
		var byIndex = new Dictionary<int, NifBlock>();
		foreach ( var block in nif.Blocks )
			byIndex[block.Index] = block;

		// The roots: avobjects no node lists as a child (Oblivion's files have one, block 0)
		var children = new HashSet<int>();
		foreach ( var node in nif.Blocks.OfType<NifNode>() )
			foreach ( int child in node.Children )
				children.Add( child );
		foreach ( var root in nif.Blocks.OfType<NifAVObject>().Where( b => !children.Contains( b.Index ) ).Take( 1 ) )
			model.Walk( byIndex, root, Transform.Identity, new Dictionary<string, NifProperty>(), 0, isRoot: true );
		return model;
	}

	void Walk( Dictionary<int, NifBlock> blocks, NifAVObject obj, Transform parent, Dictionary<string, NifProperty> inherited, int depth, bool isRoot )
	{
		if ( depth > 64 || string.Equals( obj.Name, "EditorMarker", StringComparison.OrdinalIgnoreCase ) )
			return;
		var world = parent * new Transform( obj.Translation, obj.Rotation, obj.Scale );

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
		if ( obj.Hidden && !isRoot )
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
				foreach ( int child in node.Children )
					if ( blocks.TryGetValue( child, out var next ) && next is NifAVObject av )
						Walk( blocks, av, world, properties, depth + 1, false );
				break;
			case NifGeometry geometry when blocks.TryGetValue( geometry.DataRef, out var d ) && d is NifGeometryData data:
				AddPart( blocks, geometry, data, world, properties );
				break;
		}
	}

	void AddPart( Dictionary<int, NifBlock> blocks, NifGeometry geometry, NifGeometryData data, Transform world, Dictionary<string, NifProperty> properties )
	{
		if ( data.Vertices.Length == 0 || data.Indices.Length == 0 )
			return;
		var part = new NifMeshPart
		{
			Name = geometry.Name,
			Positions = data.Vertices.Select( world.Point ).ToArray(),
			Normals = data.Normals.Length == data.Vertices.Length
				? data.Normals.Select( n => Vector3.Normalize( world.Direction( n ) ) ).ToArray()
				: new Vector3[data.Vertices.Length],
			Colors = data.Colors,
			Indices = data.Indices,
		};

		if ( properties.GetValueOrDefault( "NiTexturingProperty" ) is NifTexturing texturing )
		{
			if ( texturing.BaseUvSet < data.UvSets.Length )
				part.Uvs = data.UvSets[texturing.BaseUvSet];
			if ( blocks.TryGetValue( texturing.BaseSource, out var s ) && s is NifSourceTexture source )
				part.Texture = TexturePath( source.FileName );
		}
		part.Uvs ??= data.UvSets.Length > 0 ? data.UvSets[0] : new Vector2[data.Vertices.Length];

		if ( properties.GetValueOrDefault( "NiMaterialProperty" ) is NifMaterial material )
		{
			part.Diffuse = material.Diffuse;
			part.Emissive = material.Emissive;
			part.Alpha = material.Alpha;
		}
		if ( properties.GetValueOrDefault( "NiVertexColorProperty" ) is NifVertexColorProperty vertexColor )
			part.VertexColors = vertexColor.VertexMode == 2;
		if ( properties.GetValueOrDefault( "NiAlphaProperty" ) is NifAlpha alpha )
		{
			part.AlphaBlend = (alpha.Flags & 1) != 0;
			part.AlphaTest = (alpha.Flags & 0x200) != 0;
			part.AlphaThreshold = alpha.Threshold;
		}
		if ( properties.GetValueOrDefault( "NiZBufferProperty" ) is NifZBuffer zbuffer )
			part.DepthWrite = zbuffer.Write;
		if ( properties.GetValueOrDefault( "NiStencilProperty" ) is NifStencil stencil )
			part.TwoSided = stencil.TwoSided;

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

		public static Transform Identity => new( Vector3.Zero, [1, 0, 0, 0, 1, 0, 0, 0, 1], 1 );

		public Transform( Vector3 translation, float[] rotation, float scale )
		{
			Translation = translation;
			R = rotation is { Length: 9 } ? rotation : [1, 0, 0, 0, 1, 0, 0, 0, 1];
			Scale = scale == 0 ? 1 : scale;
		}

		public Vector3 Direction( Vector3 v ) => new(
			R[0] * v.X + R[1] * v.Y + R[2] * v.Z,
			R[3] * v.X + R[4] * v.Y + R[5] * v.Z,
			R[6] * v.X + R[7] * v.Y + R[8] * v.Z );

		public Vector3 Point( Vector3 p ) => Direction( p * Scale ) + Translation;

		public float Determinant => R[0] * (R[4] * R[8] - R[5] * R[7]) - R[1] * (R[3] * R[8] - R[5] * R[6]) + R[2] * (R[3] * R[7] - R[4] * R[6]);

		/// <summary>NiTransform composition: this applied after <paramref name="b"/>.</summary>
		public static Transform operator *( Transform a, Transform b )
		{
			var r = new float[9];
			for ( int i = 0; i < 3; i++ )
				for ( int j = 0; j < 3; j++ )
					r[i * 3 + j] = a.R[i * 3] * b.R[j] + a.R[i * 3 + 1] * b.R[3 + j] + a.R[i * 3 + 2] * b.R[6 + j];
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

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Oblivion.Formats.Nif;
using Oblivion.Formats.World;
using Sandbox;

namespace Sandbox.Mounting.Oblivion;

using NVector2 = System.Numerics.Vector2;
using NVector3 = System.Numerics.Vector3;

/// <summary>An object vertex, as Assets/shaders/oblivion/object.shader reads it.</summary>
[StructLayout( LayoutKind.Sequential )]
struct ObjectVertex
{
	[VertexLayout.Position] public Vector3 Position;
	[VertexLayout.Normal] public Vector3 Normal;
	[VertexLayout.Tangent] public Vector4 Tangent;
	[VertexLayout.TexCoord( 0 )] public Vector2 TexCoord;
	[VertexLayout.Color] public Color32 Color;
}

/// <summary>A model decoded off the main thread: its parts in s&amp;box units and its collision, ready to become a Model.</summary>
sealed class PreparedModel
{
	public sealed class Part
	{
		public ObjectVertex[] Vertices;
		public int[] Indices;
		public BBox Bounds;
		public string Texture;
		public string NormalMap;
		public bool VertexColors, AlphaTest, AlphaBlend, TwoSided;
		public float AlphaReference, Alpha;
	}

	public string Path;
	public List<Part> Parts = new();
	public NifCollision Collision;
	public bool HasCollision => Collision is { IsEmpty: false };
	public bool IsEmpty => Parts.Count == 0 && !HasCollision;
}

/// <summary>The references of one cell to place, each with its prepared model.</summary>
sealed class PreparedObjects
{
	public List<(PlacedReference Reference, BaseObject Base, PreparedModel Model)> Items = new();
}

/// <summary>
/// Placed objects (REFRs) of exterior cells: read and decoded on worker threads (<see cref="Prepare"/>), turned into
/// GameObjects under their cell on the main thread a few at a time (<see cref="Spawn"/>). Models are decoded once per
/// path and built into one Model each, shared by every reference that places them.
/// </summary>
static class CellObjects
{
	/// <summary>Tag on every placed object.</summary>
	public const string ObjectTag = "oblivion_object";

	static readonly ConcurrentDictionary<string, Lazy<PreparedModel>> _prepared = new( StringComparer.Ordinal );
	static readonly Dictionary<string, Model> _models = new( StringComparer.Ordinal );
	static readonly Dictionary<string, Material> _materials = new( StringComparer.Ordinal );
	static BaseObjects _baseObjects;
	static readonly Dictionary<uint, PersistentReferences> _persistent = new();
	static readonly object _indexLock = new();

	public static int ModelCount => _models.Count;
	public static int MaterialCount => _materials.Count;

	public static void Release()
	{
		_prepared.Clear();
		_models.Clear();
		_materials.Clear();
		lock ( _indexLock )
		{
			_baseObjects = null;
			_persistent.Clear();
		}
	}

	static (BaseObjects Bases, PersistentReferences Persistent) Index( OblivionMount mount, WorldCells cells )
	{
		lock ( _indexLock )
		{
			_baseObjects ??= BaseObjects.Read( mount.Master );
			if ( !_persistent.TryGetValue( cells.World.FormId, out var persistent ) )
				_persistent[cells.World.FormId] = persistent = PersistentReferences.Read( mount.Master, cells );
			return (_baseObjects, persistent);
		}
	}

	/// <summary>Reads a cell's references and decodes the models they need (any thread).</summary>
	public static PreparedObjects Prepare( OblivionMount mount, WorldCells cells, CellEntry cell )
	{
		var (bases, persistent) = Index( mount, cells );
		var references = new List<PlacedReference>();
		references.AddRange( CellReferences.Read( mount.Master, cell.TemporaryGroupOffset ) );
		references.AddRange( CellReferences.Read( mount.Master, cell.VisibleDistantGroupOffset ) );
		references.AddRange( persistent.In( cell.X, cell.Y ) );

		var result = new PreparedObjects();
		foreach ( var reference in references )
		{
			if ( !bases.TryGet( reference.BaseFormId, out var baseObject ) || baseObject.Kind == BaseKind.Tree || baseObject.IsMarker )
				continue; // trees are SpeedTree (.spt), not NIF; markers are editor-only
			if ( !persistent.StartsEnabled( reference ) )
				continue;
			var model = GetPrepared( mount, baseObject.Model );
			if ( model is null || model.IsEmpty )
				continue;
			result.Items.Add( (reference, baseObject, model) );
		}
		return result;
	}

	/// <summary>
	/// Every distant object of a worldspace by cell, from its DistantLOD .lod files: each with its base's _far.nif model, the
	/// only model the game draws for one (none when the base has no _far model). Trees are left to SpeedTree (any thread).
	/// </summary>
	public static Dictionary<(int X, int Y), List<(DistantInstance Instance, BaseObject Base, PreparedModel Model)>> PrepareDistant( OblivionMount mount, WorldCells cells )
	{
		var (bases, _) = Index( mount, cells );
		var result = new Dictionary<(int X, int Y), List<(DistantInstance, BaseObject, PreparedModel)>>();
		foreach ( var cell in cells.Cells )
		{
			var path = DistantLod.PathFor( cells.World.EditorId, cell.X, cell.Y );
			if ( !mount.Archives.TryGet( path, out _ ) )
				continue;
			List<DistantInstance> instances;
			try { instances = DistantLod.Read( mount.Archives.Read( path ) ); }
			catch ( Exception e ) { Sandbox.Internal.GlobalGameNamespace.Log.Warning( $"Oblivion: {path}: {e.Message}" ); continue; }
			foreach ( var instance in instances )
			{
				if ( !bases.TryGet( instance.BaseFormId, out var baseObject ) || baseObject.Kind == BaseKind.Tree || baseObject.Model is null )
					continue;
				var far = DistantLod.FarModel( baseObject.Model );
				var model = far is null ? null : GetPrepared( mount, far );
				if ( model is null || model.Parts.Count == 0 )
					continue;
				if ( !result.TryGetValue( (cell.X, cell.Y), out var list ) )
					result[(cell.X, cell.Y)] = list = new();
				list.Add( (instance, baseObject, model) );
			}
		}
		return result;
	}

	static PreparedModel GetPrepared( OblivionMount mount, string model )
	{
		var path = "meshes\\" + model.ToLowerInvariant();
		return _prepared.GetOrAdd( path, p => new Lazy<PreparedModel>( () => PrepareModel( mount, p ) ) ).Value;
	}

	static PreparedModel PrepareModel( OblivionMount mount, string path )
	{
		try
		{
			if ( !mount.Archives.TryGet( path, out _ ) )
				return null;
			var nif = NifFile.Read( mount.Archives.Read( path ) );
			var model = NifModel.Build( nif );
			var prepared = new PreparedModel { Path = path, Collision = model.Collision };
			foreach ( var part in model.Parts )
				prepared.Parts.Add( PreparePart( mount, part ) );
			return prepared;
		}
		catch ( Exception e )
		{
			Sandbox.Internal.GlobalGameNamespace.Log.Warning( $"Oblivion: {path}: {e.Message}" );
			return null;
		}
	}

	static PreparedModel.Part PreparePart( OblivionMount mount, NifMeshPart part )
	{
		int count = part.Positions.Length;
		var tangents = Tangents( part );
		var vertices = new ObjectVertex[count];
		bool colors = part.Colors.Length == count;
		for ( int i = 0; i < count; i++ )
		{
			var c = colors ? part.Colors[i] : System.Numerics.Vector4.One;
			vertices[i] = new ObjectVertex
			{
				Position = OblivionUnits.ToSbox( part.Positions[i] ),
				Normal = new Vector3( part.Normals[i].X, part.Normals[i].Y, part.Normals[i].Z ),
				Tangent = tangents[i],
				TexCoord = i < part.Uvs.Length ? new Vector2( part.Uvs[i].X, part.Uvs[i].Y ) : default,
				Color = new Color32( Byte( c.X ), Byte( c.Y ), Byte( c.Z ), Byte( c.W ) ),
			};
		}

		string normalMap = null;
		if ( part.Texture is { } texture && texture.EndsWith( ".dds", StringComparison.Ordinal ) )
		{
			var candidate = texture[..^4] + "_n.dds";
			if ( mount.Archives.TryGet( candidate, out _ ) )
				normalMap = candidate;
		}

		return new PreparedModel.Part
		{
			Vertices = vertices,
			Indices = part.Indices,
			Bounds = BBox.FromPoints( vertices.Select( v => v.Position ) ),
			Texture = part.Texture is { } t && mount.Archives.TryGet( t, out _ ) ? t : null,
			NormalMap = normalMap,
			VertexColors = part.VertexColors && colors,
			// A blended part that writes depth (Gamebryo's default, the thatch eaves' stacked layers) can't be drawn so in
			// s&box, whose translucent surfaces never write depth: draw it as a cutout at the engine's default cutoff instead
			AlphaTest = part.AlphaTest || (part.AlphaBlend && part.DepthWrite),
			AlphaBlend = part.AlphaBlend && !part.AlphaTest && !part.DepthWrite,
			AlphaReference = part.AlphaTest ? part.AlphaThreshold / 255f : 0.5f,
			Alpha = part.Alpha,
			TwoSided = part.TwoSided,
		};
	}

	static byte Byte( float v ) => (byte)Math.Clamp( (int)MathF.Round( v * 255 ), 0, 255 );

	/// <summary>Per-vertex tangents from the UVs (+u, with the handedness of +v in w), accumulated over the triangles.</summary>
	static Vector4[] Tangents( NifMeshPart part )
	{
		int count = part.Positions.Length;
		var tu = new NVector3[count];
		var tv = new NVector3[count];
		if ( part.Uvs.Length == count )
		{
			for ( int t = 0; t + 2 < part.Indices.Length; t += 3 )
			{
				int a = part.Indices[t], b = part.Indices[t + 1], c = part.Indices[t + 2];
				if ( a >= count || b >= count || c >= count ) continue;
				NVector3 e1 = part.Positions[b] - part.Positions[a], e2 = part.Positions[c] - part.Positions[a];
				NVector2 d1 = part.Uvs[b] - part.Uvs[a], d2 = part.Uvs[c] - part.Uvs[a];
				float det = d1.X * d2.Y - d2.X * d1.Y;
				if ( MathF.Abs( det ) < 1e-12f ) continue;
				float r = 1 / det;
				var u = (e1 * d2.Y - e2 * d1.Y) * r;
				var v = (e2 * d1.X - e1 * d2.X) * r;
				tu[a] += u; tu[b] += u; tu[c] += u;
				tv[a] += v; tv[b] += v; tv[c] += v;
			}
		}

		var result = new Vector4[count];
		for ( int i = 0; i < count; i++ )
		{
			var n = part.Normals[i];
			var t = tu[i] - n * NVector3.Dot( n, tu[i] );
			if ( t.LengthSquared() < 1e-12f )
				t = MathF.Abs( n.X ) < 0.9f ? NVector3.Cross( n, NVector3.UnitX ) : NVector3.Cross( n, NVector3.UnitY );
			t = NVector3.Normalize( t );
			float w = NVector3.Dot( NVector3.Cross( n, t ), tv[i] ) < 0 ? -1 : 1;
			result[i] = new Vector4( t.X, t.Y, t.Z, w );
		}
		return result;
	}

	/// <summary>Places one prepared reference under its cell (main thread).</summary>
	public static GameObject Spawn( OblivionMount mount, PlacedReference reference, BaseObject baseObject, PreparedModel prepared, GameObject cell )
	{
		var model = GetModel( mount, prepared );
		if ( model is null )
			return null;

		var go = new GameObject( cell, true, baseObject.EditorId ?? baseObject.FormId.ToString( "X8" ) );
		go.Flags |= GameObjectFlags.NotSaved | GameObjectFlags.NotNetworked;
		go.Tags.Add( ObjectTag );
		var q = new NifModel.Transform( NVector3.Zero, PlacedReference.Orientation( reference.Angles ), 1 ).Rotation;
		go.WorldTransform = new Transform( OblivionUnits.ToSbox( reference.Position ), new Rotation( q.X, q.Y, q.Z, q.W ), reference.Scale );

		if ( prepared.Parts.Count > 0 )
			go.AddComponent<ModelRenderer>().Model = model;
		if ( prepared.HasCollision )
		{
			var collider = go.AddComponent<ModelCollider>();
			collider.Model = model;
			collider.Static = true;
		}
		return go;
	}

	/// <summary>Tag on every distant object.</summary>
	public const string DistantTag = "oblivion_distant_object";

	/// <summary>Places one distant object (its _far model, no collision) under its distant cell (main thread).</summary>
	public static GameObject SpawnDistant( OblivionMount mount, DistantInstance instance, BaseObject baseObject, PreparedModel prepared, GameObject cell )
	{
		var model = GetModel( mount, prepared );
		if ( model is null )
			return null;
		var go = new GameObject( cell, true, (baseObject.EditorId ?? baseObject.FormId.ToString( "X8" )) + " (far)" );
		go.Flags |= GameObjectFlags.NotSaved | GameObjectFlags.NotNetworked;
		go.Tags.Add( DistantTag );
		var q = new NifModel.Transform( NVector3.Zero, PlacedReference.Orientation( instance.Angles ), 1 ).Rotation;
		go.WorldTransform = new Transform( OblivionUnits.ToSbox( instance.Position ), new Rotation( q.X, q.Y, q.Z, q.W ), instance.Scale );
		go.AddComponent<ModelRenderer>().Model = model;
		return go;
	}

	static Model GetModel( OblivionMount mount, PreparedModel prepared )
	{
		if ( _models.TryGetValue( prepared.Path, out var existing ) )
			return existing;

		var builder = Model.Builder.WithName( $"oblivion/{prepared.Path.Replace( '\\', '/' )}.vmdl" );
		foreach ( var part in prepared.Parts )
		{
			var mesh = new Mesh( GetMaterial( mount, part ) );
			mesh.CreateVertexBuffer( part.Vertices.Length, part.Vertices );
			mesh.CreateIndexBuffer( part.Indices.Length, part.Indices );
			mesh.Bounds = part.Bounds;
			builder.AddMesh( mesh );
		}

		if ( prepared.Collision is { } collision )
		{
			const float s = OblivionUnits.Scale;
			foreach ( var (positions, indices) in collision.Meshes )
				builder.AddCollisionMesh( positions.Select( OblivionUnits.ToSbox ).ToArray(), indices );
			foreach ( var hull in collision.Hulls )
				builder.AddCollisionHull( hull.Select( OblivionUnits.ToSbox ).ToArray() );
			foreach ( var (center, half, rotation) in collision.Boxes )
				builder.AddCollisionBox( new Vector3( half.X, half.Y, half.Z ) * s, OblivionUnits.ToSbox( center ), new Rotation( rotation.X, rotation.Y, rotation.Z, rotation.W ) );
			foreach ( var (center, radius) in collision.Spheres )
				builder.AddCollisionSphere( radius * s, OblivionUnits.ToSbox( center ) );
			foreach ( var (a, b, radius) in collision.Capsules )
				builder.AddCollisionCapsule( OblivionUnits.ToSbox( a ), OblivionUnits.ToSbox( b ), radius * s );
		}

		var model = builder.Create();
		_models[prepared.Path] = model;
		return model;
	}

	static Material GetMaterial( OblivionMount mount, PreparedModel.Part part )
	{
		var key = $"{part.Texture}|{part.NormalMap}|{part.VertexColors}|{part.AlphaTest}:{part.AlphaReference:F3}|{part.AlphaBlend}:{part.Alpha:F3}|{part.TwoSided}";
		if ( _materials.TryGetValue( key, out var existing ) )
			return existing;

		var material = Material.Create( $"oblivion/object/{_materials.Count}_{System.IO.Path.GetFileNameWithoutExtension( part.Texture ?? "none" )}", "shaders/oblivion/object.shader" );
		if ( part.Texture is { } texture && mount.GetTexture( texture ) is { } color )
			material.Set( "Color", color );
		else
			material.Set( "Color", Texture.White );
		if ( part.NormalMap is { } normalPath && mount.GetTexture( normalPath ) is { } normal )
		{
			material.Set( "Normal", normal );
			material.Set( "HasNormal", true );
		}
		material.Set( "UseVertexColors", part.VertexColors );
		material.Set( "MaterialAlpha", part.Alpha );
		material.Set( "AlphaTestReference", part.AlphaReference );
		material.SetFeature( "F_ALPHA_TEST", part.AlphaTest ? 1 : 0 );
		material.SetFeature( "F_TRANSLUCENT", part.AlphaBlend ? 1 : 0 );
		material.SetFeature( "F_RENDER_BACKFACES", part.TwoSided ? 1 : 0 );
		_materials[key] = material;
		return material;
	}
}

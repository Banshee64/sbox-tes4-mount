using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Oblivion.Formats.Nif;
using Oblivion.Formats.SpeedTree;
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

/// <summary>A SpeedTree leaf card vertex, as Assets/shaders/oblivion/tree_leaves.shader reads it.</summary>
[StructLayout( LayoutKind.Sequential )]
struct TreeLeafVertex
{
	[VertexLayout.Position] public Vector3 Position;
	[VertexLayout.Normal] public Vector3 Normal;
	[VertexLayout.TexCoord( 0 )] public Vector2 TexCoord;
	[VertexLayout.TexCoord( 1 )] public Vector2 Corner;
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
		/// <summary>Hair (actor.shader's hair mode): the NPC's HCLR tint as display values, and the _hl layer map.</summary>
		public System.Numerics.Vector3? HairTint;
		public string HairLayer;
		/// <summary>The NPC's cached FaceGen face map (textures\faces\oblivion.esm\&lt;form&gt;_&lt;part&gt;.dds), a ×2 modulation.</summary>
		public string FaceTint;
		/// <summary>
		/// The NiAlphaProperty's SRCALPHA/ONE blend (fire, falling water, glows); lit by its emissive colour alone (an
		/// NiVertexColorProperty lighting mode of emissive only), vertex colours standing in for that colour (vertex mode 1).
		/// </summary>
		public bool Additive, Unlit, EmissiveVertexColors;
		/// <summary>Under a weapon's "Scb" node: the scabbard, which the game moves onto the sheath bone for good (BipedAnim).</summary>
		public bool Scabbard;
		/// <summary>The NiMaterialProperty's emissive colour (kept for unlit and animated parts only).</summary>
		public System.Numerics.Vector3 Emissive;
		/// <summary>Where its texturing or material property is animated: the model and properties (one material each), and their animation.</summary>
		public string AnimatedKey;
		public NifScene.TextureAnimation TextureAnimation;
		public NifScene.MaterialAnimation MaterialAnimation;
	}

	/// <summary>A tree's leaf cards: one mesh for the tree's leaf texture.</summary>
	public sealed class LeafPart
	{
		public TreeLeafVertex[] Vertices;
		public int[] Indices;
		public BBox Bounds;
		public string Texture;
	}

	public string Path;
	public List<Part> Parts = new();
	public List<LeafPart> Leaves = new();
	public NifCollision Collision;
	/// <summary>The collision's meshes and hulls already in s&amp;box units (made on the worker that decoded the model).</summary>
	public (Vector3[] Positions, int[] Indices)[] CollisionMeshes;
	public Vector3[][] CollisionHulls;
	/// <summary>Its controllers and particle systems, when it has any that run (placed copies animate; browsing shows it at rest).</summary>
	public PreparedAnimation Animation;
	/// <summary>
	/// Its vertex and collision data were dropped once its Model was built (placed copies share the Model); browsing a
	/// stripped model decodes it again through <see cref="Redecode"/>.
	/// </summary>
	public bool Stripped;
	public Func<PreparedModel> Redecode;
	bool _hadCollision;
	public bool HasCollision => _hadCollision || Collision is { IsEmpty: false };

	/// <summary>Sets the collision and converts its meshes and hulls to s&amp;box units (any thread).</summary>
	public void SetCollision( NifCollision collision )
	{
		Collision = collision;
		if ( collision is null ) return;
		CollisionMeshes = collision.Meshes.Select( m => (m.Positions.Select( OblivionUnits.ToSbox ).ToArray(), m.Indices) ).ToArray();
		CollisionHulls = collision.Hulls.Select( h => h.Select( OblivionUnits.ToSbox ).ToArray() ).ToArray();
	}

	/// <summary>Drops what only building the Model needed, keeping what placing it reads (main thread, after the build).</summary>
	public void Strip()
	{
		if ( Stripped || Animation is not null ) return;
		_hadCollision = HasCollision;
		foreach ( var part in Parts ) { part.Vertices = null; part.Indices = null; }
		foreach ( var leaves in Leaves ) { leaves.Vertices = null; leaves.Indices = null; }
		Collision = null;
		CollisionMeshes = null;
		CollisionHulls = null;
		Stripped = true;
	}
	public bool IsEmpty => Parts.Count == 0 && Leaves.Count == 0 && !HasCollision && (Animation is null || Animation.Particles.Count == 0);
	public bool IsDrawn => Parts.Count > 0 || Leaves.Count > 0;
}

/// <summary>The references of one cell to place, each with its prepared model.</summary>
sealed class PreparedObjects
{
	public List<(PlacedReference Reference, BaseObject Base, PreparedModel Model)> Items = new();
	/// <summary>The references that carry a sound (SOUN markers, ACTI/LIGH/DOOR with their sound), for <see cref="WorldSounds"/>.</summary>
	public List<(PlacedReference Reference, SoundSource Source, SoundRecord Sound)> Sounds = new();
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
	static readonly ConcurrentDictionary<uint, Lazy<Dictionary<(int X, int Y), List<DistantInstance>>>> _distantLod = new();
	static readonly Dictionary<string, Model> _models = new( StringComparer.Ordinal );
	static readonly Dictionary<string, Material> _materials = new( StringComparer.Ordinal );
	static BaseObjects _baseObjects;
	static Dictionary<uint, SoundSource> _soundSources;
	static Dictionary<uint, TreeRecord> _trees;
	static readonly Dictionary<uint, PersistentReferences> _persistent = new();
	static readonly object _indexLock = new();

	public static int ModelCount => _models.Count;
	public static int MaterialCount => _materials.Count;

	/// <summary>Every cache, as the mount shuts down.</summary>
	public static void Release()
	{
		ReleaseWorld();
		lock ( _indexLock )
		{
			_baseObjects = null;
			_soundSources = null;
			_trees = null;
		}
	}

	/// <summary>
	/// The world's caches, once no world is streaming (the last terrain streamer went): prepared models, built models and
	/// materials, animated materials, the particle pool and the per-world reference and LOD indexes. Anything still placed
	/// keeps its own references; the base-record indexes stay, as browsing uses them too.
	/// </summary>
	public static void ReleaseWorld()
	{
		_prepared.Clear();
		_distantLod.Clear();
		_models.Clear();
		_materials.Clear();
		AnimatedMaterials.Release();
		OblivionNifAnimator.Release();
		lock ( _indexLock )
			_persistent.Clear();
	}

	/// <summary>Oblivion.esm's TREE records, read once (any thread; shared with <see cref="DistantTrees"/>).</summary>
	public static Dictionary<uint, TreeRecord> TreesOf( OblivionMount mount )
	{
		lock ( _indexLock )
			return _trees ??= Trees.Read( mount.Master );
	}

	/// <summary>
	/// Every cell's distant instances from the worldspace's DistantLOD .lod files, read once for both distant objects and
	/// distant trees (any thread).
	/// </summary>
	public static Dictionary<(int X, int Y), List<DistantInstance>> DistantInstancesOf( OblivionMount mount, WorldCells cells ) =>
		_distantLod.GetOrAdd( cells.World.FormId, id => new Lazy<Dictionary<(int X, int Y), List<DistantInstance>>>( () =>
		{
			var result = new Dictionary<(int X, int Y), List<DistantInstance>>();
			foreach ( var cell in cells.Cells )
			{
				var path = DistantLod.PathFor( cells.World.EditorId, cell.X, cell.Y );
				if ( !mount.Archives.TryGet( path, out _ ) )
					continue;
				try { result[(cell.X, cell.Y)] = DistantLod.Read( mount.Archives.Read( path ) ); }
				catch ( Exception e ) { OblivionLog.Error( path, e ); }
			}
			return result;
		} ) ).Value;

	static (BaseObjects Bases, PersistentReferences Persistent) Index( OblivionMount mount, WorldCells cells )
	{
		lock ( _indexLock )
		{
			_baseObjects ??= BaseObjects.Read( mount.Master );
			_trees ??= Trees.Read( mount.Master );
			if ( !_persistent.TryGetValue( cells.World.FormId, out var persistent ) )
				_persistent[cells.World.FormId] = persistent = PersistentReferences.Read( mount.Master, cells );
			return (_baseObjects, persistent);
		}
	}

	/// <summary>Reads a cell's references and decodes the models they need (any thread); stops when <paramref name="token"/> is cancelled.</summary>
	public static PreparedObjects Prepare( OblivionMount mount, WorldCells cells, CellEntry cell, System.Threading.CancellationToken token = default )
	{
		var (bases, persistent) = Index( mount, cells );
		var references = new List<PlacedReference>();
		references.AddRange( CellReferences.Read( mount.Master, cell.TemporaryGroupOffset ) );
		references.AddRange( CellReferences.Read( mount.Master, cell.VisibleDistantGroupOffset ) );
		references.AddRange( persistent.In( cell.X, cell.Y ) );

		Dictionary<uint, SoundSource> soundSources;
		lock ( _indexLock ) soundSources = _soundSources ??= SoundSources.Read( mount.Master );

		var result = new PreparedObjects();
		foreach ( var reference in references )
		{
			token.ThrowIfCancellationRequested();
			if ( soundSources.TryGetValue( reference.BaseFormId, out var source ) && persistent.StartsEnabled( reference )
				&& OblivionActors.Sounds.TryGetValue( source.Sound, out var sound ) )
				result.Sounds.Add( (reference, source, sound) );
			if ( !bases.TryGet( reference.BaseFormId, out var baseObject ) || baseObject.IsMarker )
				continue; // markers are editor-only
			if ( !persistent.StartsEnabled( reference ) )
				continue;
			PreparedModel model;
			if ( baseObject.Kind == BaseKind.Tree )
			{
				TreeRecord tree;
				lock ( _indexLock ) _trees.TryGetValue( reference.BaseFormId, out tree );
				model = tree is null ? null : GetPreparedTree( mount, tree, tree.SeedFor( reference.SeedIndex, reference.FormId ) );
			}
			else
				model = GetPrepared( mount, baseObject.Model );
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
		foreach ( var (key, instances) in DistantInstancesOf( mount, cells ) )
		{
			foreach ( var instance in instances )
			{
				if ( !bases.TryGet( instance.BaseFormId, out var baseObject ) || baseObject.Kind == BaseKind.Tree || baseObject.Model is null )
					continue;
				var far = DistantLod.FarModel( baseObject.Model );
				var model = far is null ? null : GetPrepared( mount, far );
				if ( model is null || model.Parts.Count == 0 )
					continue;
				if ( !result.TryGetValue( key, out var list ) )
					result[key] = list = new();
				list.Add( (instance, baseObject, model) );
			}
		}
		return result;
	}

	static PreparedModel GetPrepared( OblivionMount mount, string model )
	{
		return GetPreparedPath( mount, "meshes\\" + model.ToLowerInvariant() );
	}

	/// <summary>A tree grown from its SpeedTree file with one seed (SpeedTreeRT as the game drives it), decoded once per tree and seed.</summary>
	static PreparedModel GetPreparedTree( OblivionMount mount, TreeRecord tree, uint seed )
	{
		var key = $"{tree.SpeedTreePath}#{seed}";
		return _prepared.GetOrAdd( key, k => new Lazy<PreparedModel>( () => WithRedecode( PrepareTree( mount, tree, seed, k ), () => PrepareTree( mount, tree, seed, k ) ) ) ).Value;
	}

	static PreparedModel PrepareTree( OblivionMount mount, TreeRecord tree, uint seed, string key )
	{
		try
		{
			if ( !mount.Archives.TryGet( tree.SpeedTreePath, out _ ) )
				return null;
			var file = SpeedTreeFile.Load( mount.Archives.Read( tree.SpeedTreePath ) );
			var geometry = file.Compute( SpeedTreeSettings.ForTree( seed, tree.BranchDimming, tree.LeafDimming, tree.MinimumLeafAngle, tree.MaximumLeafAngle ) );
			var prepared = new PreparedModel { Path = key };

			// Branches: LOD 0 of the shared vertex table; the bark times the branch dimming (the game's STB shaders multiply
			// the texture by it), lit through the bark's normal map
			var branches = geometry.Branches;
			if ( branches is { VertexCount: > 0 } && branches.Lods.Count > 0 && branches.Lods[0].Triangles.Length > 0 )
			{
				int count = branches.VertexCount;
				var vertices = new ObjectVertex[count];
				for ( int i = 0; i < count; i++ )
				{
					var n = branches.Normals[i];
					var t = i < branches.Tangents?.Length ? branches.Tangents[i] : NVector3.UnitX;
					var b = i < branches.Binormals?.Length ? branches.Binormals[i] : NVector3.UnitY;
					float w = NVector3.Dot( NVector3.Cross( n, t ), b ) < 0 ? -1 : 1;
					if ( !float.IsFinite( w ) ) w = 1;
					byte dim = (byte)(branches.Colors[i] & 0xff);
					vertices[i] = new ObjectVertex
					{
						Position = OblivionUnits.ToSbox( branches.Positions[i] ),
						Normal = new Vector3( n.X, n.Y, n.Z ),
						Tangent = new Vector4( t.X, t.Y, t.Z, w ),
						TexCoord = new Vector2( branches.TexCoords[i].X, branches.TexCoords[i].Y ),
						Color = new Color32( dim, dim, dim, 255 ),
					};
				}
				var indices = branches.Lods[0].Triangles;
				string bark = geometry.Textures.Branch is { Length: > 0 } name
					? "textures\\trees\\branches\\" + System.IO.Path.ChangeExtension( name, ".dds" ).ToLowerInvariant()
					: null;
				string barkNormal = bark is null ? null : bark[..^4] + "_n.dds";
				var part = new PreparedModel.Part
				{
					Vertices = vertices,
					Indices = indices,
					Bounds = BBox.FromPoints( indices.Select( i => vertices[i].Position ) ),
					Texture = bark is not null && mount.Archives.TryGet( bark, out _ ) ? bark : null,
					NormalMap = barkNormal is not null && mount.Archives.TryGet( barkNormal, out _ ) ? barkNormal : null,
					VertexColors = true,
					Alpha = 1,
				};
				mount.PrefetchDds( part.Texture );
				mount.PrefetchDds( part.NormalMap );
				prepared.Parts.Add( part );
			}

			// Leaves: LOD 0's cards as the game uploads them (BSTreeModel::CreateLeafGeometry), each vertex given its corner
			// from the billboard table so the shader only has to turn it to the camera
			var leaves = geometry.Leaves;
			if ( leaves is { Lods.Count: > 0 } && leaves.Lods[0].Count > 0 && tree.LeafTexture is { } leafTexture && mount.Archives.TryGet( leafTexture, out _ ) )
			{
				var cards = leaves.BuildCards( 0 );
				var vertices = new TreeLeafVertex[cards.Positions.Length];
				float reach = 0;
				for ( int i = 0; i < vertices.Length; i++ )
				{
					var info = cards.WindInfo[i];
					int corner = (int)MathF.Floor( info.Z );
					float dim = info.Z - corner;
					int at = corner * 4;
					var offset = new Vector2( leaves.BillboardTable[at + 1], leaves.BillboardTable[at + 2] ) * info.W * OblivionUnits.Scale;
					reach = MathF.Max( reach, offset.Length );
					var n = cards.Normals[i];
					vertices[i] = new TreeLeafVertex
					{
						Position = OblivionUnits.ToSbox( cards.Positions[i] ),
						Normal = new Vector3( n.X, n.Y, n.Z ),
						TexCoord = new Vector2( cards.TexCoords[i].X, cards.TexCoords[i].Y ),
						Corner = offset,
						Color = new Color32( Byte( dim ), Byte( dim ), Byte( dim ), 255 ),
					};
				}
				var bounds = BBox.FromPoints( vertices.Select( v => v.Position ) );
				prepared.Leaves.Add( new PreparedModel.LeafPart
				{
					Vertices = vertices,
					Indices = cards.Indices.Select( i => (int)i ).ToArray(),
					Bounds = new BBox( bounds.Mins - reach, bounds.Maxs + reach ),
					Texture = leafTexture,
				} );
				mount.PrefetchDds( leafTexture );
			}
			// Collision (BSTreeModel::InitFromBase): the tree's collision model when it has one, else for a trunk over 64 units
			// bhkUtilFunctions::CreateTree( trunk height, trunk width / 2 ): taken as an upright capsule up the trunk
			if ( mount.Archives.TryGet( tree.CollisionModel, out _ ) )
				prepared.SetCollision( NifModel.Build( NifFile.Read( mount.Archives.Read( tree.CollisionModel ) ) ).Collision );
			else if ( geometry.TrunkLength > 64 && geometry.TrunkWidth > 0 )
			{
				float radius = geometry.TrunkWidth * 0.5f;
				var collision = new NifCollision();
				collision.Capsules.Add( (new NVector3( 0, 0, radius ), new NVector3( 0, 0, MathF.Max( geometry.TrunkLength - radius, radius ) ), radius) );
				prepared.SetCollision( collision );
			}
			return prepared;
		}
		catch ( Exception e )
		{
			OblivionLog.Error( $"tree {tree.EditorId} ({key})", e );
			return null;
		}
	}

	static PreparedModel PrepareModel( OblivionMount mount, string path )
	{
		try
		{
			if ( !mount.Archives.TryGet( path, out _ ) )
				return null;
			var nif = NifFile.Read( mount.Archives.Read( path ) );
			var model = NifModel.Build( nif );
			var prepared = new PreparedModel { Path = path };
			prepared.SetCollision( model.Collision );
			foreach ( var part in model.Parts )
				prepared.Parts.Add( PreparePart( mount, part ) );
			if ( NifScene.Build( nif ) is { IsAnimated: true } scene )
				prepared.Animation = PrepareAnimation( mount, path, nif, scene );
			return prepared;
		}
		catch ( Exception e )
		{
			OblivionLog.Error( path, e );
			return null;
		}
	}

	/// <summary>
	/// A model's animated side: its shapes again, split at the nodes that move, the parts whose texturing or material is
	/// animated given materials of their own, and its particle systems' surfaces (any thread).
	/// </summary>
	static PreparedAnimation PrepareAnimation( OblivionMount mount, string path, NifFile nif, NifScene scene )
	{
		var animation = new PreparedAnimation { Scene = scene };
		foreach ( var part in NifModel.Build( nif, null, scene.Pivots ).Parts )
		{
			var prepared = PreparePart( mount, part, animated: true );
			Animate( mount, prepared, path, scene, part );
			if ( part.Pivot < 0 )
				animation.Static.Add( prepared );
			else
			{
				if ( !animation.Pivots.TryGetValue( part.Pivot, out var list ) )
					animation.Pivots[part.Pivot] = list = new();
				list.Add( prepared );
			}
		}
		foreach ( var system in scene.ParticleSystems )
		{
			var surface = new NifMeshPart();
			NifModel.ApplyProperties( surface, nif.Get<NifBlock>, scene.PropertiesOf( system.Index ), null );
			var prepared = new PreparedModel.Part();
			ApplySurface( mount, surface, prepared, animated: true );
			// particles are never cut out for writing depth: blended, they're drawn blended
			prepared.AlphaTest = surface.AlphaTest;
			prepared.AlphaBlend = surface.AlphaBlend && !prepared.Additive;
			prepared.TwoSided = true;
			Animate( mount, prepared, path, scene, surface );
			animation.Particles.Add( (system, prepared) );
		}
		return animation;
	}

	static void Animate( OblivionMount mount, PreparedModel.Part prepared, string path, NifScene scene, NifMeshPart part )
	{
		prepared.TextureAnimation = scene.Textures.FirstOrDefault( t => t.Property == part.TexturingProperty );
		if ( prepared.TextureAnimation?.Flip is { } flip )
			foreach ( var source in flip.Sources )
				if ( source is not null && mount.Archives.TryGet( source, out _ ) )
					mount.PrefetchDds( source );
		prepared.MaterialAnimation = scene.Materials.FirstOrDefault( m => m.Property == part.MaterialProperty );
		if ( prepared.TextureAnimation is not null || prepared.MaterialAnimation is not null )
			prepared.AnimatedKey = $"{path}|{prepared.TextureAnimation?.Property}|{prepared.MaterialAnimation?.Property}";
	}

	/// <summary>A part's surface from its NIF properties: texture and normal map, vertex colours, blending and lighting.</summary>
	static void ApplySurface( OblivionMount mount, NifMeshPart part, PreparedModel.Part prepared, bool animated )
	{
		string normalMap = null;
		if ( part.Texture is { } texture && texture.EndsWith( ".dds", StringComparison.Ordinal ) )
		{
			var candidate = texture[..^4] + "_n.dds";
			if ( mount.Archives.TryGet( candidate, out _ ) )
				normalMap = candidate;
		}
		prepared.Texture = part.Texture is { } t && mount.Archives.TryGet( t, out _ ) ? t : null;
		prepared.NormalMap = normalMap;
		// decoded here, off the main thread, which then only uploads them
		mount.PrefetchDds( prepared.Texture );
		mount.PrefetchDds( prepared.NormalMap );
		prepared.VertexColors = part.VertexColors && part.Colors?.Length == part.Positions?.Length;
		// A blended part that writes depth (Gamebryo's default, the thatch eaves' stacked layers) can't be drawn so in
		// s&box, whose translucent surfaces never write depth: draw it as a cutout at the engine's default cutoff instead.
		// An additive part needs no depth order, so it stays blended.
		prepared.Additive = part.Additive;
		prepared.AlphaTest = part.AlphaTest || (part.AlphaBlend && part.DepthWrite && !part.Additive);
		prepared.AlphaBlend = part.AlphaBlend && !part.AlphaTest && !part.DepthWrite && !part.Additive;
		prepared.AlphaReference = part.AlphaTest ? part.AlphaThreshold / 255f : 0.5f;
		prepared.Alpha = part.Alpha;
		prepared.TwoSided = part.TwoSided;
		prepared.Unlit = part.LightingMode == 0;
		// The emissive colour is honoured where the part is unlit or animated (the static world keeps its look)
		bool emissive = prepared.Unlit || animated;
		prepared.Emissive = emissive ? part.Emissive : default;
		prepared.EmissiveVertexColors = emissive && part.VertexMode == 1 && part.Colors?.Length > 0;
	}

	internal static PreparedModel.Part PreparePart( OblivionMount mount, NifMeshPart part, bool animated = false )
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

		var prepared = new PreparedModel.Part
		{
			Vertices = vertices,
			Indices = part.Indices,
			Bounds = BBox.FromPoints( vertices.Select( v => v.Position ) ),
			Scabbard = IsScabbard( part.Name ) || Array.Exists( part.Ancestors, IsScabbard ),
		};
		ApplySurface( mount, part, prepared, animated );
		// An untextured part without vertex colours is its material's diffuse colour (Gamebryo lights the material's diffuse
		// when no vertex colours replace it): the black planes behind grates and doorways (material "black", diffuse 0)
		if ( prepared.Texture is null && !colors && part.Diffuse != System.Numerics.Vector3.One )
		{
			var d = new Color32( Byte( part.Diffuse.X ), Byte( part.Diffuse.Y ), Byte( part.Diffuse.Z ), 255 );
			for ( int i = 0; i < count; i++ ) vertices[i].Color = d;
			prepared.VertexColors = true;
		}
		return prepared;
	}

	static bool IsScabbard( string name ) => string.Equals( name, "Scb", StringComparison.OrdinalIgnoreCase );

	/// <summary>
	/// A weapon's two models (main thread): the weapon without its scabbard, and the scabbard ("Scb") alone or null, which
	/// the game re-parents to the sheath bone when it attaches the weapon (BipedAnim, RemoveScabard), so it stays there
	/// while the weapon is drawn. Built once per weapon and shared; drawn only, no collision.
	/// </summary>
	public static (Model Weapon, Model Scabbard) BuildWeaponModels( OblivionMount mount, PreparedModel prepared )
	{
		var key = prepared.Path;
		if ( !_models.TryGetValue( key + "#weapon", out var weapon ) )
		{
			var parts = prepared.Parts.Where( p => !p.Scabbard ).ToList();
			var scabbard = prepared.Parts.Where( p => p.Scabbard ).ToList();
			weapon = parts.Count == 0 ? null : BuildModel( mount, new PreparedModel { Path = key, Parts = parts }, $"oblivion/{key.Replace( '\\', '/' )}_weapon.vmdl" );
			_models[key + "#weapon"] = weapon;
			_models[key + "#scabbard"] = scabbard.Count == 0 ? null : BuildModel( mount, new PreparedModel { Path = key, Parts = scabbard }, $"oblivion/{key.Replace( '\\', '/' )}_scabbard.vmdl" );
		}
		return (weapon, _models[key + "#scabbard"]);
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
		var model = prepared.Animation is null ? GetModel( mount, prepared ) : null;
		if ( model is null && prepared.Animation is null )
			return null;

		var go = new GameObject( cell, true, baseObject.EditorId ?? baseObject.FormId.ToString( "X8" ) );
		go.Flags |= GameObjectFlags.NotSaved | GameObjectFlags.NotNetworked;
		go.Tags.Add( ObjectTag );
		var q = new NifModel.Transform( NVector3.Zero, PlacedReference.Orientation( reference.Angles ), 1 ).Rotation;
		go.WorldTransform = new Transform( OblivionUnits.ToSbox( reference.Position ), new Rotation( q.X, q.Y, q.Z, q.W ), reference.Scale );

		if ( prepared.Animation is { } animation )
		{
			// the parts that never move in one shared model (with the collision), the rest hung under the animator
			if ( animation.Static.Count > 0 || prepared.HasCollision )
			{
				var still = GetPartsModel( mount, prepared.Path + "#static", animation.Static, prepared.Collision );
				if ( animation.Static.Count > 0 )
					go.AddComponent<ModelRenderer>().Model = still;
				if ( prepared.HasCollision )
				{
					var stillCollider = go.AddComponent<ModelCollider>();
					stillCollider.Model = still;
					stillCollider.Static = true;
				}
			}
			var animator = StreamerWatcher.AddHidden<OblivionNifAnimator>( go );
			animator.Setup( mount, prepared, ( key, parts ) => GetPartsModel( mount, key, parts, null ), part => GetMaterial( mount, part, particle: true ), (int)reference.FormId );
			return go;
		}

		if ( prepared.IsDrawn )
			go.AddComponent<ModelRenderer>().Model = model;
		if ( prepared.HasCollision )
		{
			var collider = go.AddComponent<ModelCollider>();
			collider.Model = model;
			collider.Static = true;
		}
		return go;
	}

	/// <summary>A shared model of some of a prepared model's parts (and collision), built once per key (main thread).</summary>
	static Model GetPartsModel( OblivionMount mount, string key, List<PreparedModel.Part> parts, NifCollision collision )
	{
		if ( _models.TryGetValue( key, out var existing ) )
			return existing;
		var subset = new PreparedModel { Path = key, Parts = parts };
		subset.SetCollision( collision );
		var model = BuildModel( mount, subset, $"oblivion/{key.Replace( '\\', '/' ).Replace( '#', '_' )}.vmdl" );
		_models[key] = model;
		return model;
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

	/// <summary>A model in the archives decoded for browsing (any thread): null when it can't be read or draws nothing.</summary>
	public static PreparedModel PrepareForBrowsing( OblivionMount mount, string archivePath ) =>
		Full( GetPreparedPath( mount, archivePath ) ) is { IsDrawn: true } model ? model : null;

	/// <summary>A TREE grown with its first seed, for browsing (any thread).</summary>
	public static PreparedModel PrepareTreeForBrowsing( OblivionMount mount, TreeRecord tree ) =>
		Full( GetPreparedTree( mount, tree, tree.Seeds.Length > 0 ? tree.Seeds[0] : 0 ) ) is { IsDrawn: true } model ? model : null;

	/// <summary>A prepared model with its vertex data: decoded again (uncached) when the world's copy was stripped.</summary>
	static PreparedModel Full( PreparedModel prepared ) => prepared is { Stripped: true } ? prepared.Redecode?.Invoke() : prepared;

	/// <summary>
	/// Builds a prepared model as a mounted resource named <paramref name="name"/> (main thread). One the game gives no
	/// collision gets a convex hull around what it draws, so a prop spawned from it rests on the ground instead of falling
	/// through (placed in the world it keeps none, as in the game).
	/// </summary>
	public static Model BuildForBrowsing( OblivionMount mount, PreparedModel prepared, string name )
	{
		// stripped between its decode and now (a world cell built the same model): decode it again
		if ( prepared.Stripped && (prepared = Full( prepared )) is null )
			return null;
		if ( prepared.HasCollision )
			return BuildModel( mount, prepared, name );
		var points = prepared.Parts.SelectMany( p => p.Indices.Select( i => p.Vertices[i].Position ) )
			.Concat( prepared.Leaves.SelectMany( l => l.Vertices.Select( v => v.Position ) ) )
			.Distinct().ToArray();
		return BuildModel( mount, prepared, name, points.Length >= 4 ? points : null );
	}

	static PreparedModel GetPreparedPath( OblivionMount mount, string archivePath ) =>
		_prepared.GetOrAdd( archivePath, p => new Lazy<PreparedModel>( () => WithRedecode( PrepareModel( mount, p ), () => PrepareModel( mount, p ) ) ) ).Value;

	static PreparedModel WithRedecode( PreparedModel prepared, Func<PreparedModel> redecode )
	{
		if ( prepared is not null ) prepared.Redecode = redecode;
		return prepared;
	}

	static Model GetModel( OblivionMount mount, PreparedModel prepared )
	{
		if ( _models.TryGetValue( prepared.Path, out var existing ) )
			return existing;
		// stripped, but its Model went with the world's caches (another streamer was destroyed while this one held it):
		// decode it again rather than drawing nothing
		var key = prepared.Path;
		if ( prepared.Stripped && (prepared = prepared.Redecode?.Invoke()) is null )
			return null;
		var model = BuildModel( mount, prepared, $"oblivion/{key.Replace( '\\', '/' )}.vmdl" );
		_models[key] = model;
		prepared.Strip(); // placed copies only need the Model now
		return model;
	}

	static Model BuildModel( OblivionMount mount, PreparedModel prepared, string name, Vector3[] fallbackHull = null )
	{
		var builder = Model.Builder.WithName( name );
		foreach ( var part in prepared.Parts )
		{
			var mesh = new Mesh( GetMaterial( mount, part ) );
			mesh.CreateVertexBuffer( part.Vertices.Length, part.Vertices );
			mesh.CreateIndexBuffer( part.Indices.Length, part.Indices );
			mesh.Bounds = part.Bounds;
			builder.AddMesh( mesh );
		}
		foreach ( var leaves in prepared.Leaves )
		{
			var mesh = new Mesh( GetLeafMaterial( mount, leaves.Texture ) );
			mesh.CreateVertexBuffer( leaves.Vertices.Length, leaves.Vertices );
			mesh.CreateIndexBuffer( leaves.Indices.Length, leaves.Indices );
			mesh.Bounds = leaves.Bounds;
			builder.AddMesh( mesh );
		}

		if ( prepared.Collision is { } collision )
		{
			const float s = OblivionUnits.Scale;
			foreach ( var (positions, indices) in prepared.CollisionMeshes ?? collision.Meshes.Select( m => (m.Positions.Select( OblivionUnits.ToSbox ).ToArray(), m.Indices) ).ToArray() )
				builder.AddCollisionMesh( positions, indices );
			foreach ( var hull in prepared.CollisionHulls ?? collision.Hulls.Select( h => h.Select( OblivionUnits.ToSbox ).ToArray() ).ToArray() )
				builder.AddCollisionHull( hull );
			foreach ( var (center, half, rotation) in collision.Boxes )
				builder.AddCollisionBox( new Vector3( half.X, half.Y, half.Z ) * s, OblivionUnits.ToSbox( center ), new Rotation( rotation.X, rotation.Y, rotation.Z, rotation.W ) );
			foreach ( var (center, radius) in collision.Spheres )
				builder.AddCollisionSphere( radius * s, OblivionUnits.ToSbox( center ) );
			foreach ( var (a, b, radius) in collision.Capsules )
				builder.AddCollisionCapsule( OblivionUnits.ToSbox( a ), OblivionUnits.ToSbox( b ), radius * s );
		}

		if ( fallbackHull is not null )
			builder.AddCollisionHull( fallbackHull );
		return builder.Create();
	}

	static Material GetLeafMaterial( OblivionMount mount, string texture )
	{
		var key = "leaves|" + texture;
		if ( _materials.TryGetValue( key, out var existing ) )
			return existing;
		var material = Material.Create( $"oblivion/tree_leaves/{_materials.Count}_{System.IO.Path.GetFileNameWithoutExtension( texture )}", "shaders/oblivion/tree_leaves.shader" );
		material.Set( "Color", mount.GetTexture( texture ) ?? Texture.White );
		material.Set( "AlphaTestReference", 0.5f );
		material.SetFeature( "F_ALPHA_TEST", 1 );
		material.SetFeature( "F_RENDER_BACKFACES", 1 );
		_materials[key] = material;
		return material;
	}

	/// <summary>A part's material: object.shader, or for a skinned part actor.shader (the engine's vertex path, which skins).</summary>
	internal static Material GetMaterial( OblivionMount mount, PreparedModel.Part part, bool skinned = false, bool particle = false )
	{
		ThreadCheck.MainOnly( "GetMaterial" );
		var key = $"{part.Texture}|{part.NormalMap}|{part.VertexColors}|{part.AlphaTest}:{part.AlphaReference:F3}|{part.AlphaBlend}:{part.Alpha:F3}|{part.TwoSided}|{skinned}|{part.HairTint}|{part.HairLayer}|{part.FaceTint}"
			+ $"|{part.Additive}|{part.Unlit}|{part.EmissiveVertexColors}|{part.Emissive}|{particle}|{part.AnimatedKey}";
		if ( _materials.TryGetValue( key, out var existing ) )
			return existing;

		string kind = skinned ? "actor" : particle ? "particle" : "object";
		var material = Material.Create( $"oblivion/{kind}/{_materials.Count}_{System.IO.Path.GetFileNameWithoutExtension( part.Texture ?? "none" )}",
			$"shaders/oblivion/{kind}.shader" );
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
		if ( skinned && part.FaceTint is { } facePath && mount.GetTexture( facePath ) is { } face )
		{
			material.Set( "FaceTint", face );
			material.Set( "HasFaceTint", true );
		}
		if ( skinned && part.HairTint is { } tint )
		{
			material.Set( "IsHair", true );
			material.Set( "HairTint", new Vector3( tint.X, tint.Y, tint.Z ) );
			if ( part.HairLayer is { } layerPath && mount.GetTexture( layerPath ) is { } layer )
			{
				material.Set( "HairLayer", layer );
				material.Set( "HasHairLayer", true );
			}
		}
		material.Set( "MaterialAlpha", part.Alpha );
		material.Set( "AlphaTestReference", part.AlphaReference );
		material.SetFeature( "F_ALPHA_TEST", part.AlphaTest ? 1 : 0 );
		material.SetFeature( "F_TRANSLUCENT", part.AlphaBlend ? 1 : 0 );
		material.SetFeature( "F_RENDER_BACKFACES", part.TwoSided ? 1 : 0 );
		if ( !skinned )
		{
			material.SetFeature( "F_ADDITIVE", part.Additive ? 1 : 0 );
			material.Set( "Unlit", part.Unlit );
			material.Set( "EmissiveVertexColors", part.EmissiveVertexColors );
			material.Set( "Emissive", new Vector3( part.Emissive.X, part.Emissive.Y, part.Emissive.Z ) );
		}
		_materials[key] = material;
		if ( part.AnimatedKey is not null && !skinned )
			AnimatedMaterials.Register( mount, material, part.TextureAnimation, part.MaterialAnimation );
		return material;
	}
}

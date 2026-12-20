using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Oblivion.Formats.World;
using Sandbox;

namespace Sandbox.Mounting.Oblivion;

/// <summary>A distant tree billboard vertex, as Assets/shaders/oblivion/tree_billboard.shader reads it.</summary>
[StructLayout( LayoutKind.Sequential )]
struct TreeBillboardVertex
{
	[VertexLayout.Position] public Vector3 Position;
	[VertexLayout.TexCoord( 0 )] public Vector2 TexCoord;
	[VertexLayout.TexCoord( 1 )] public Vector2 Corner;
}

/// <summary>
/// The worldspace's distant trees: the tree instances of each cell's .lod file, drawn as the game draws them past the
/// loaded cells, one camera-facing billboard each (TESObjectTREE::CreateDistant3D, BuildDistant3D: a quad as tall and
/// wide as BNAM's height, standing on the tree's base, scaled by the instance), out to uGridDistantTreeRange cells
/// beyond the loaded grid. Each cell's trees are one model, one mesh per tree type.
/// </summary>
sealed class DistantTrees
{
	/// <summary>uGridDistantTreeRange: cells beyond the loaded grid the game draws distant trees in.</summary>
	public const int GridDistantTreeRange = 15;

	public const string Tag = "oblivion_distant_tree";

	/// <summary>Cells beyond the range a left cell's trees are kept (disabled) before they are destroyed.</summary>
	public const int RetainCells = 8;

	sealed record CellTrees( (int X, int Y) Key, List<(TreeRecord Tree, TreeBillboardVertex[] Vertices, int[] Indices)> Meshes, int Count );

	readonly OblivionMount _mount;
	readonly GameObject _root;
	readonly System.Threading.Tasks.Task<Dictionary<(int X, int Y), CellTrees>> _index;
	readonly Dictionary<(int X, int Y), GameObject> _spawned = new();
	readonly Dictionary<string, Material> _materials = new();
	readonly DistantWindow _window = new();
	int _version = -1;
	bool _pending;
	bool _logged;

	public DistantTrees( OblivionMount mount, WorldCells cells, GameObject parent )
	{
		_mount = mount;
		_root = new GameObject( parent, true, "distant trees" );
		_root.Flags |= GameObjectFlags.NotSaved | GameObjectFlags.NotNetworked;
		_index = mount.RunWorker( _ => Index( mount, cells ) );
	}

	/// <summary>Whether every cell in range is built (or the index failed): nothing left to do until the focus moves.</summary>
	public bool Settled => _index.IsCompleted && (!_index.IsCompletedSuccessfully || (!_pending && _version >= 0));

	static Dictionary<(int X, int Y), CellTrees> Index( OblivionMount mount, WorldCells cells )
	{
		var trees = CellObjects.TreesOf( mount );
		var withBillboard = trees.Values.Where( t => t.HasDistantBillboard && mount.Archives.TryGet( t.BillboardTexture, out _ ) ).ToDictionary( t => t.FormId );
		foreach ( var tree in withBillboard.Values )
			mount.PrefetchDds( tree.BillboardTexture ); // decoded here; the main thread only uploads
		var result = new Dictionary<(int X, int Y), CellTrees>();
		foreach ( var (key, instances) in CellObjects.DistantInstancesOf( mount, cells ) )
		{
			var cell = (X: key.X, Y: key.Y);
			var origin = new System.Numerics.Vector3( cell.X * CellEntry.Size, cell.Y * CellEntry.Size, 0 );
			var meshes = new List<(TreeRecord, TreeBillboardVertex[], int[])>();
			int count = 0;
			foreach ( var group in instances.Where( i => withBillboard.ContainsKey( i.BaseFormId ) ).GroupBy( i => i.BaseFormId ) )
			{
				var tree = withBillboard[group.Key];
				var list = group.ToList();
				var vertices = new TreeBillboardVertex[list.Count * 4];
				var indices = new int[list.Count * 6];
				for ( int n = 0; n < list.Count; n++ )
				{
					var item = list[n];
					var at = OblivionUnits.ToSbox( item.Position - origin );
					float size = tree.BillboardSize * item.Scale * OblivionUnits.Scale, half = size * 0.5f;
					// The game's quad (CreateBillboardGeomData): x -h..h, z 0..size, uv (1,1) (1,0) (0,0) (0,1)
					vertices[n * 4 + 0] = new TreeBillboardVertex { Position = at, TexCoord = new Vector2( 1, 1 ), Corner = new Vector2( -half, 0 ) };
					vertices[n * 4 + 1] = new TreeBillboardVertex { Position = at, TexCoord = new Vector2( 1, 0 ), Corner = new Vector2( -half, size ) };
					vertices[n * 4 + 2] = new TreeBillboardVertex { Position = at, TexCoord = new Vector2( 0, 0 ), Corner = new Vector2( half, size ) };
					vertices[n * 4 + 3] = new TreeBillboardVertex { Position = at, TexCoord = new Vector2( 0, 1 ), Corner = new Vector2( half, 0 ) };
					int v = n * 4;
					indices[n * 6 + 0] = v; indices[n * 6 + 1] = v + 2; indices[n * 6 + 2] = v + 1;
					indices[n * 6 + 3] = v; indices[n * 6 + 4] = v + 3; indices[n * 6 + 5] = v + 2;
				}
				meshes.Add( (tree, vertices, indices) );
				count += list.Count;
			}
			if ( count > 0 )
				result[(cell.X, cell.Y)] = new CellTrees( (cell.X, cell.Y), meshes, count );
		}
		return result;
	}

	/// <summary>
	/// Shows the trees of every cell within <paramref name="range"/> of a focus cell, except those <paramref name="replaced"/>
	/// says the loaded cell's own trees stand in for; builds up to <paramref name="budget"/> cells. Does nothing while the
	/// focus cells, <paramref name="replacedVersion"/> and the work left stay the same.
	/// </summary>
	public void Update( IReadOnlyList<(int X, int Y)> focus, int range, Func<(int X, int Y), bool> replaced, int replacedVersion, int budget )
	{
		if ( !_index.IsCompleted )
			return;
		if ( !_index.IsCompletedSuccessfully )
		{
			if ( !_logged )
			{
				if ( _index.Exception is { } e ) OblivionLog.Error( "distant trees failed", e );
				_logged = true;
			}
			return;
		}

		var index = _index.Result;
		bool moved = _window.Update( focus, range, index );
		if ( !moved && replacedVersion == _version && !_pending )
			return;
		_version = replacedVersion;
		_pending = false;

		if ( moved )
		{
			// cells that left the range: hidden, and destroyed once well out of it
			List<(int X, int Y)> far = null;
			foreach ( var (key, go) in _spawned )
			{
				int distance = DistantWindow.Distance( key, focus );
				if ( distance > range + RetainCells ) (far ??= new()).Add( key );
				else if ( distance > range && go.IsValid() && go.Enabled ) go.Enabled = false;
			}
			if ( far is not null )
				foreach ( var key in far )
				{
					_spawned[key]?.Destroy();
					_spawned.Remove( key );
				}
		}

		foreach ( var key in _window.Cells )
		{
			bool show = !replaced( key );
			if ( !_spawned.TryGetValue( key, out var go ) || !go.IsValid() )
			{
				if ( !show ) continue;
				if ( budget <= 0 ) { _pending = true; continue; }
				budget--;
				go = Spawn( index[key] );
				_spawned[key] = go;
			}
			if ( go.Enabled != show )
				go.Enabled = show;
		}

		if ( !_logged && !_pending && _spawned.Count > 0 )
		{
			_logged = true;
			OblivionLog.Info( $"distant trees: {index.Values.Sum( c => c.Count )} in {index.Count} cells indexed; {_spawned.Sum( p => index[p.Key].Count )} in {_spawned.Count} cells within {range} of the focus" );
		}
	}

	GameObject Spawn( CellTrees cell )
	{
		var go = new GameObject( _root, true, $"trees {cell.Key.X},{cell.Key.Y}" );
		go.Flags |= GameObjectFlags.NotSaved | GameObjectFlags.NotNetworked;
		go.Tags.Add( Tag );
		go.WorldPosition = OblivionUnits.ToSbox( new System.Numerics.Vector3( cell.Key.X * CellEntry.Size, cell.Key.Y * CellEntry.Size, 0 ) );

		var builder = Model.Builder.WithName( $"oblivion/distant_trees/{cell.Key.X}_{cell.Key.Y}.vmdl" );
		foreach ( var (tree, vertices, indices) in cell.Meshes )
		{
			var mesh = new Mesh( MaterialFor( tree ) );
			mesh.CreateVertexBuffer( vertices.Length, vertices );
			mesh.CreateIndexBuffer( indices.Length, indices );
			// Bounds wide enough for the quads turned any way about their bases
			var lo = new Vector3( float.MaxValue ); var hi = new Vector3( float.MinValue );
			foreach ( var v in vertices )
			{
				float r = MathF.Abs( v.Corner.x );
				lo = Vector3.Min( lo, v.Position - new Vector3( r, r, 0 ) );
				hi = Vector3.Max( hi, v.Position + new Vector3( r, r, v.Corner.y ) );
			}
			mesh.Bounds = new BBox( lo, hi );
			builder.AddMesh( mesh );
		}
		go.AddComponent<ModelRenderer>().Model = builder.Create();
		return go;
	}

	Material MaterialFor( TreeRecord tree )
	{
		if ( _materials.TryGetValue( tree.BillboardTexture, out var material ) )
			return material;
		material = Material.Create( $"oblivion/tree_billboard/{_materials.Count}_{tree.EditorId}", "shaders/oblivion/tree_billboard.shader" );
		material.Set( "Color", _mount.GetTexture( tree.BillboardTexture ) ?? Texture.White );
		material.Set( "AlphaTestReference", 0.5f );
		material.SetFeature( "F_ALPHA_TEST", 1 );
		material.SetFeature( "F_RENDER_BACKFACES", 1 );
		_materials[tree.BillboardTexture] = material;
		return material;
	}

	public void Destroy() => _root?.Destroy();
}

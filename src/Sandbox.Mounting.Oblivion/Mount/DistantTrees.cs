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

	sealed record CellTrees( (int X, int Y) Key, List<(TreeRecord Tree, TreeBillboardVertex[] Vertices, int[] Indices)> Meshes, int Count );

	readonly OblivionMount _mount;
	readonly GameObject _root;
	readonly System.Threading.Tasks.Task<Dictionary<(int X, int Y), CellTrees>> _index;
	readonly Dictionary<(int X, int Y), GameObject> _spawned = new();
	readonly Dictionary<string, Material> _materials = new();
	bool _logged;

	public DistantTrees( OblivionMount mount, WorldCells cells, GameObject parent )
	{
		_mount = mount;
		_root = new GameObject( parent, true, "distant trees" );
		_root.Flags |= GameObjectFlags.NotSaved | GameObjectFlags.NotNetworked;
		_index = System.Threading.Tasks.Task.Run( () => Index( mount, cells ) );
	}

	static Dictionary<(int X, int Y), CellTrees> Index( OblivionMount mount, WorldCells cells )
	{
		var trees = Trees.Read( mount.Master );
		var withBillboard = trees.Values.Where( t => t.HasDistantBillboard && mount.Archives.TryGet( t.BillboardTexture, out _ ) ).ToDictionary( t => t.FormId );
		var result = new Dictionary<(int X, int Y), CellTrees>();
		foreach ( var cell in cells.Cells )
		{
			var path = DistantLod.PathFor( cells.World.EditorId, cell.X, cell.Y );
			if ( !mount.Archives.TryGet( path, out _ ) )
				continue;
			List<DistantInstance> instances;
			try { instances = DistantLod.Read( mount.Archives.Read( path ) ); }
			catch ( Exception e ) { Sandbox.Internal.GlobalGameNamespace.Log.Warning( $"Oblivion: {path}: {e.Message}" ); continue; }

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
	/// says the loaded cell's own trees stand in for; builds up to <paramref name="budget"/> cells.
	/// </summary>
	public void Update( IReadOnlyList<(int X, int Y)> focus, int range, Func<(int X, int Y), bool> replaced, int budget )
	{
		if ( !_index.IsCompleted )
			return;
		if ( _index.IsFaulted )
		{
			if ( !_logged ) Sandbox.Internal.GlobalGameNamespace.Log.Warning( $"Oblivion: distant trees failed: {_index.Exception?.InnerException?.Message}" );
			_logged = true;
			return;
		}

		var index = _index.Result;
		foreach ( var (key, cell) in index.OrderBy( p => focus.Min( f => Math.Max( Math.Abs( p.Key.X - f.X ), Math.Abs( p.Key.Y - f.Y ) ) ) ) )
		{
			bool show = focus.Any( f => Math.Max( Math.Abs( key.X - f.X ), Math.Abs( key.Y - f.Y ) ) <= range ) && !replaced( key );
			if ( !_spawned.TryGetValue( key, out var go ) )
			{
				if ( !show || budget <= 0 ) continue;
				budget--;
				go = Spawn( cell );
				_spawned[key] = go;
			}
			if ( go.IsValid() && go.Enabled != show )
				go.Enabled = show;
		}

		if ( !_logged && _spawned.Count > 0 && budget > 0 )
		{
			_logged = true;
			Sandbox.Internal.GlobalGameNamespace.Log.Info( $"Oblivion: distant trees: {index.Values.Sum( c => c.Count )} in {index.Count} cells indexed; {_spawned.Where( p => p.Value.IsValid() ).Sum( p => index[p.Key].Count )} in {_spawned.Count} cells within {range} of the focus" );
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

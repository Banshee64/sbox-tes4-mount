using System;
using System.Collections.Generic;
using System.Linq;
using Oblivion.Formats.World;
using Sandbox;

namespace Sandbox.Mounting.Oblivion;

/// <summary>
/// The worldspace's distant objects (city walls, towers, bridges, forts): each cell's .lod set, drawn with _far models
/// out to uGridDistantCount cells beyond the loaded grid, and hidden in a loaded cell once its own objects are placed,
/// as the game swaps them (GridDistant). Indexed once on a worker thread; a cell's objects are spawned when it first comes
/// into range and kept, disabled, when it leaves.
/// </summary>
sealed class DistantObjects
{
	/// <summary>uGridDistantCount: cells beyond the loaded grid the game draws distant objects in.</summary>
	public const int GridDistantCount = 25;

	sealed class Cell
	{
		public GameObject Object;
		public int Placed;
	}

	readonly OblivionMount _mount;
	readonly GameObject _root;
	readonly System.Threading.Tasks.Task<Dictionary<(int X, int Y), List<(DistantInstance Instance, BaseObject Base, PreparedModel Model)>>> _index;
	readonly Dictionary<(int X, int Y), Cell> _spawned = new();
	bool _logged;

	public DistantObjects( OblivionMount mount, WorldCells cells, GameObject parent )
	{
		_mount = mount;
		_root = new GameObject( parent, true, "distant objects" );
		_root.Flags |= GameObjectFlags.NotSaved | GameObjectFlags.NotNetworked;
		_index = System.Threading.Tasks.Task.Run( () => CellObjects.PrepareDistant( mount, cells ) );
	}

	/// <summary>
	/// Shows the distant objects of every cell within <paramref name="range"/> of a focus cell, except those
	/// <paramref name="replaced"/> says the loaded cell's own objects now stand in for; spends up to <paramref name="budget"/> spawns.
	/// </summary>
	public void Update( IReadOnlyList<(int X, int Y)> focus, int range, Func<(int X, int Y), bool> replaced, ref int budget )
	{
		if ( !_index.IsCompleted )
			return;
		if ( _index.IsFaulted )
		{
			if ( !_logged ) Sandbox.Internal.GlobalGameNamespace.Log.Warning( $"Oblivion: distant objects failed: {_index.Exception?.InnerException?.Message}" );
			_logged = true;
			return;
		}

		var index = _index.Result;
		foreach ( var (key, items) in index.OrderBy( p => focus.Min( f => Math.Max( Math.Abs( p.Key.X - f.X ), Math.Abs( p.Key.Y - f.Y ) ) ) ) )
		{
			bool inRange = focus.Any( f => Math.Max( Math.Abs( key.X - f.X ), Math.Abs( key.Y - f.Y ) ) <= range );
			bool show = inRange && !replaced( key );
			if ( !_spawned.TryGetValue( key, out var cell ) )
			{
				if ( !show ) continue;
				var go = new GameObject( _root, true, $"distant {key.X},{key.Y}" );
				go.Flags |= GameObjectFlags.NotSaved | GameObjectFlags.NotNetworked;
				_spawned[key] = cell = new Cell { Object = go };
			}
			if ( cell.Object.Enabled != show )
				cell.Object.Enabled = show;
			while ( show && cell.Placed < items.Count && budget > 0 )
			{
				var (instance, baseObject, model) = items[cell.Placed++];
				budget--;
				try { CellObjects.SpawnDistant( _mount, instance, baseObject, model, cell.Object ); }
				catch ( Exception e ) { Sandbox.Internal.GlobalGameNamespace.Log.Warning( $"Oblivion: distant {baseObject.EditorId}: {e.Message}" ); }
			}
		}

		if ( !_logged && _spawned.Count > 0 && _spawned.All( p => p.Value.Placed == index[p.Key].Count ) )
		{
			_logged = true;
			Sandbox.Internal.GlobalGameNamespace.Log.Info( $"Oblivion: distant objects: {index.Values.Sum( l => l.Count )} in {index.Count} cells indexed; {_spawned.Values.Sum( c => c.Placed )} placed in {_spawned.Count} cells within {range} of the focus" );
		}
	}

	public void Destroy() => _root?.Destroy();
}

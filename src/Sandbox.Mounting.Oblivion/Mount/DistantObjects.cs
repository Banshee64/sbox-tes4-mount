using System;
using System.Collections.Generic;
using System.Linq;
using Oblivion.Formats.World;
using Sandbox;

namespace Sandbox.Mounting.Oblivion;

/// <summary>
/// The cells of a distant index within range of the focus cells, nearest first. Worked out only when the focus cells or
/// the range change, from the square around each focus (never the whole index).
/// </summary>
sealed class DistantWindow
{
	readonly List<(int X, int Y)> _focus = new();
	int _range = -1;
	readonly HashSet<(int X, int Y)> _seen = new();

	/// <summary>In range, nearest first.</summary>
	public readonly List<(int X, int Y)> Cells = new();

	/// <summary>Brings <see cref="Cells"/> up to date; true when the focus or range moved (and it was recomputed).</summary>
	public bool Update<T>( IReadOnlyList<(int X, int Y)> focus, int range, IReadOnlyDictionary<(int X, int Y), T> index )
	{
		if ( range == _range && focus.Count == _focus.Count )
		{
			bool same = true;
			for ( int i = 0; i < focus.Count && same; i++ ) same = focus[i] == _focus[i];
			if ( same ) return false;
		}
		_range = range;
		_focus.Clear();
		_focus.AddRange( focus );
		Cells.Clear();
		_seen.Clear();
		foreach ( var f in focus )
			for ( int y = f.Y - range; y <= f.Y + range; y++ )
				for ( int x = f.X - range; x <= f.X + range; x++ )
					if ( index.ContainsKey( (x, y) ) && _seen.Add( (x, y) ) )
						Cells.Add( (x, y) );
		var at = _focus;
		Cells.Sort( ( a, b ) => Distance( a, at ).CompareTo( Distance( b, at ) ) );
		return true;
	}

	/// <summary>Cells (the larger of the x and y steps) from a cell to the nearest focus cell.</summary>
	public static int Distance( (int X, int Y) key, IReadOnlyList<(int X, int Y)> focus )
	{
		int best = int.MaxValue;
		foreach ( var f in focus )
			best = Math.Min( best, Math.Max( Math.Abs( key.X - f.X ), Math.Abs( key.Y - f.Y ) ) );
		return best;
	}
}

/// <summary>
/// The worldspace's distant objects (city walls, towers, bridges, forts): each cell's .lod set, drawn with _far models
/// out to uGridDistantCount cells beyond the loaded grid, and hidden in a loaded cell once its own objects are placed,
/// as the game swaps them (GridDistant). Indexed once on a worker thread; a cell's objects are spawned when it first comes
/// into range and kept, disabled, when it leaves, until it is <see cref="RetainCells"/> further out.
/// </summary>
sealed class DistantObjects
{
	/// <summary>uGridDistantCount: cells beyond the loaded grid the game draws distant objects in.</summary>
	public const int GridDistantCount = 25;

	/// <summary>Cells beyond the range a left cell's objects are kept (disabled) before they are destroyed.</summary>
	public const int RetainCells = 8;

	sealed class Cell
	{
		public GameObject Object;
		public int Placed;
	}

	readonly OblivionMount _mount;
	readonly GameObject _root;
	readonly System.Threading.Tasks.Task<Dictionary<(int X, int Y), List<(DistantInstance Instance, BaseObject Base, PreparedModel Model)>>> _index;
	readonly Dictionary<(int X, int Y), Cell> _spawned = new();
	readonly DistantWindow _window = new();
	int _version = -1;
	int _drewNothing;
	bool _pending;
	bool _logged;

	public DistantObjects( OblivionMount mount, WorldCells cells, GameObject parent )
	{
		_mount = mount;
		_root = new GameObject( parent, true, "distant objects" );
		_root.Flags |= GameObjectFlags.NotSaved | GameObjectFlags.NotNetworked;
		_index = mount.RunWorker( _ => CellObjects.PrepareDistant( mount, cells ) );
	}

	/// <summary>Whether everything in range is placed (or the index failed): nothing left to do until the focus moves.</summary>
	public bool Settled => _index.IsCompleted && (!_index.IsCompletedSuccessfully || (!_pending && _version >= 0));

	/// <summary>
	/// Shows the distant objects of every cell within <paramref name="range"/> of a focus cell, except those
	/// <paramref name="replaced"/> says the loaded cell's own objects now stand in for; spends up to <paramref name="budget"/>
	/// spawns while <paramref name="overBudget"/> allows. Does nothing while the focus cells, <paramref name="replacedVersion"/>
	/// (which changes whenever what <paramref name="replaced"/> says may have) and the work left stay the same.
	/// </summary>
	public void Update( IReadOnlyList<(int X, int Y)> focus, int range, Func<(int X, int Y), bool> replaced, int replacedVersion, ref int budget, Func<bool> overBudget )
	{
		if ( !_index.IsCompleted )
			return;
		if ( !_index.IsCompletedSuccessfully )
		{
			if ( !_logged )
			{
				if ( _index.Exception is { } e ) OblivionLog.Error( "distant objects failed", e );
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
			foreach ( var (key, cell) in _spawned )
			{
				int distance = DistantWindow.Distance( key, focus );
				if ( distance > range + RetainCells ) (far ??= new()).Add( key );
				else if ( distance > range && cell.Object.IsValid() && cell.Object.Enabled ) cell.Object.Enabled = false;
			}
			if ( far is not null )
				foreach ( var key in far )
				{
					_spawned[key].Object?.Destroy();
					_spawned.Remove( key );
				}
		}

		foreach ( var key in _window.Cells )
		{
			var items = index[key];
			bool show = !replaced( key );
			if ( !_spawned.TryGetValue( key, out var cell ) || !cell.Object.IsValid() )
			{
				if ( !show ) continue;
				var go = new GameObject( _root, true, $"distant {key.X},{key.Y}" );
				go.Flags |= GameObjectFlags.NotSaved | GameObjectFlags.NotNetworked;
				_spawned[key] = cell = new Cell { Object = go };
			}
			if ( cell.Object.Enabled != show )
				cell.Object.Enabled = show;
			while ( show && cell.Placed < items.Count && budget > 0 && !overBudget() )
			{
				var (instance, baseObject, model) = items[cell.Placed++];
				budget--;
				try { if ( CellObjects.SpawnDistant( _mount, instance, baseObject, model, cell.Object ) is null ) _drewNothing++; }
				catch ( Exception e ) { OblivionLog.Error( $"distant {baseObject.EditorId}", e ); }
			}
			if ( show && cell.Placed < items.Count )
				_pending = true;
		}

		if ( !_logged && !_pending && _spawned.Count > 0 )
		{
			_logged = true;
			OblivionLog.Info( $"distant objects: {index.Values.Sum( l => l.Count )} in {index.Count} cells indexed; {_spawned.Values.Sum( c => c.Placed )} placed in {_spawned.Count} cells within {range} of the focus" );
		}
	}

	/// <summary>For oblivion_pos: what is placed and shown, and how many placements built no model.</summary>
	public string Describe()
	{
		if ( !_index.IsCompletedSuccessfully ) return _index.IsCompleted ? "distant objects failed to index" : "distant objects still indexing";
		int shown = 0, placed = 0;
		foreach ( var cell in _spawned.Values )
		{
			placed += cell.Placed;
			if ( cell.Object.IsValid() && cell.Object.Enabled ) shown++;
		}
		return $"distant objects: {_window.Cells.Count} cells in range, {_spawned.Count} kept, {shown} shown, {placed} placed ({_drewNothing} built no model), {(_pending ? "more to place" : "all placed")}";
	}

	public void Destroy() => _root?.Destroy();
}

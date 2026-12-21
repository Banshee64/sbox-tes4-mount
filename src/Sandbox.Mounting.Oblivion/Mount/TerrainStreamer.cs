using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Oblivion.Formats.World;
using Sandbox;

namespace Sandbox.Mounting.Oblivion;

/// <summary>
/// Streams a worldspace's terrain around the camera and every player, the way Oblivion's GridCellArray keeps a square of
/// loaded cells (uGridsToLoad) centred on the player. Cells are decoded on worker threads and turned into GameObjects on
/// the main thread a few per frame, within a time budget; cells that fall out of range are destroyed and their unfinished
/// work cancelled.
/// </summary>
public sealed class OblivionTerrainStreamer : Component, Sandbox.Internal.IUpdateSubscriber // the marker is what gets OnUpdate called on a mount component
{
	/// <summary>The worldspace to stream (Tamriel by default).</summary>
	[Property] public uint WorldFormId { get; set; } = WorldSpace.TamrielFormId;

	/// <summary>
	/// Cells loaded around each focus in every direction. Oblivion's default uGridsToLoad of 5 is a radius of 2; the mount
	/// loads 4 (uGridsToLoad 9) by default, as its distant land is drawn from further out.
	/// </summary>
	[Property, Range( 1, 16 )] public int LoadRadius { get; set; } = 4;

	/// <summary>Extra cells kept before unloading, so walking along a cell edge doesn't thrash.</summary>
	[Property, Range( 0, 4 )] public int UnloadMargin { get; set; } = 1;
	/// <summary>Cells around each focus point whose navmesh is built, once their terrain and objects are in.</summary>
	[Property, Range( 0, 4 )] public int NavRadius { get; set; } = 2;

	/// <summary>Cells turned into GameObjects per frame.</summary>
	[Property, Range( 1, 16 )] public int SpawnsPerFrame { get; set; } = 2;

	/// <summary>Cells decoded at once on worker threads (abandoned decodes still running count too).</summary>
	[Property, Range( 1, 32 )] public int MaxPendingCells { get; set; } = 8;

	/// <summary>Placed objects (REFRs) turned into GameObjects per frame at most, across all cells.</summary>
	[Property, Range( 1, 2000 )] public int ObjectsPerFrame { get; set; } = 200;

	/// <summary>
	/// Milliseconds of main-thread work a frame spends building the world (terrain, objects, distant objects); past it the
	/// rest waits for the next frame. Each kind of work still makes some progress every frame.
	/// </summary>
	[Property, Range( 1, 33 )] public float FrameBudgetMs { get; set; } = 5;

	/// <summary>Whether to place the cells' objects at all.</summary>
	[Property] public bool LoadObjects { get; set; } = true;

	/// <summary>Failed decodes of a cell are retried this many times (waiting longer each time) before it is given up.</summary>
	const int MaxAttempts = 4;

	sealed class Slot
	{
		public readonly CancellationTokenSource Cancel = new();
		public Task<PreparedCell> Task;
		public GameObject Object;
		/// <summary>The terrain decode failed every attempt: the cell counts as loaded, with nothing in it.</summary>
		public bool TerrainFailed;
		public int TerrainAttempts;
		public double TerrainRetryAt;

		public Task<PreparedObjects> Objects;
		public int Placed;
		/// <summary>Its objects are placed, or failed every attempt (<see cref="ObjectsFailed"/>).</summary>
		public bool ObjectsDone;
		/// <summary>Its objects never came: the distant objects stay in its place.</summary>
		public bool ObjectsFailed;
		public int ObjectAttempts;
		public double ObjectsRetryAt;

		public bool Navigable;
		public Task<PathGridStore.Grid> PathGrid;

		/// <summary>Its terrain is in (or given up), so it counts towards the loaded square.</summary>
		public bool TerrainReady => TerrainFailed || Object.IsValid();
	}

	int _objectsPlaced;
	bool _loggedObjects;
	RealTimeSince _objectsStarted;

	readonly Dictionary<(int X, int Y), Slot> _slots = new();
	readonly List<Vector3> _focus = new();
	WorldCells _cells;
	DistantLand _distantLand;
	DistantObjects _distantObjects;
	DistantTrees _distantTrees;
	WorldSounds _sounds;
	bool _loggedDistantLand;
	(int X, int Y)? _lastCentre;
	bool _warnedNoFocus;
	int _loggedLoaded = -1;

	/// <summary>Decodes of unloaded cells, cancelled but not yet ended: they still hold a worker.</summary>
	readonly List<Task> _abandonedTerrain = new(), _abandonedObjects = new();

	/// <summary>Changes whenever which cells' own objects stand in for their distant objects may have changed.</summary>
	int _replacedVersion;
	Func<(int X, int Y), bool> _replaced;
	Func<bool> _overBudget;
	readonly System.Diagnostics.Stopwatch _frame = new();

	// The focus cells and the cell sets around them, recomputed only when the focus cells (or the radii) change
	readonly List<(int X, int Y)> _focusCells = new();
	readonly List<(int X, int Y)> _lastFocusCells = new();
	(int Load, int Margin, int Nav) _lastRadii = (-1, -1, -1);
	readonly HashSet<(int X, int Y)> _wanted = new(), _keep = new();
	readonly List<(int X, int Y)> _wantedOrder = new(), _keepOrder = new(), _navOrder = new();
	readonly List<(int X, int Y)> _scratch = new();

	readonly List<SkyBox2D> _pendingSkies = new();

	public int LoadedCells
	{
		get
		{
			int n = 0;
			foreach ( var slot in _slots.Values )
				if ( slot.Object.IsValid() ) n++;
			return n;
		}
	}

	/// <summary>The streamer of the loaded world, for the console commands.</summary>
	public static OblivionTerrainStreamer Current { get; private set; }

	/// <summary>Streamers alive; when the last goes, the world's caches are released.</summary>
	static int _live;
	bool _counted;

	protected override void OnStart()
	{
		Current = this;
		if ( !_counted ) { _counted = true; _live++; }
		_replaced = key => _slots.TryGetValue( key, out var slot ) && slot.ObjectsDone && !slot.ObjectsFailed && slot.Object.IsValid();
		_overBudget = () => _frame.Elapsed.TotalMilliseconds > FrameBudgetMs;

		// Cells built into the scene (around the spawn point) are adopted rather than rebuilt.
		foreach ( var go in Scene.FindAllWithTag( TerrainCells.CellTag ) )
			if ( TerrainCells.TryParseCellName( go.Name, out var x, out var y ) )
				_slots[(x, y)] = new Slot { Object = go };
		// Water built into the scene lost its material in the scene file: give it back.
		int water = 0;
		if ( OblivionMount.Current is { } mount )
		{
			foreach ( var go in Scene.FindAllWithTag( TerrainCells.WaterTag ) )
			{
				if ( TerrainCells.TryParseWaterName( go.Name, out var type ) && go.Components.Get<WaterBody>() is { } body )
				{
					mount.ApplyWaterType( body, type );
					water++;
				}
			}
			// So did the sky: baked on a worker, put on once ready (see UpdateSky)
			foreach ( var go in Scene.FindAllWithTag( TerrainCells.SkyTag ) )
				if ( go.Components.Get<SkyBox2D>() is { } box )
					_pendingSkies.Add( box );
			UpdateSky( mount );
		}
		OblivionLog.Info( $"terrain streamer started, adopted {_slots.Count} prebuilt cells, restored {water} water materials, {_pendingSkies.Count} sky waiting for its bake" );
		SetUpNavMesh();
	}

	/// <summary>Puts the baked sky on the scene's sky boxes once the bake (on a worker) is done.</summary>
	void UpdateSky( OblivionMount mount )
	{
		if ( _pendingSkies.Count == 0 ) return;
		for ( int i = _pendingSkies.Count - 1; i >= 0; i-- )
		{
			var box = _pendingSkies[i];
			if ( !box.IsValid() || OblivionSky.ApplySky( mount, box, WorldFormId ) )
				_pendingSkies.RemoveAt( i );
		}
	}

	/// <summary>
	/// The world's navmesh, for every NPC (Oblivion's creatures and the sandbox's own): built in tiles around loaded cells
	/// and unloaded with them, never for the whole world. Sized for the largest of the usual walkers (wolves, people,
	/// zombies); smaller creatures fit wherever they fit.
	/// </summary>
	void SetUpNavMesh()
	{
		var nav = Scene.NavMesh;
		nav.DeferGeneration = true;
		nav.CustomBounds = true;
		var world = _cells ??= OblivionMount.Current?.GetWorldCells( WorldFormId );
		if ( world is not null )
		{
			var min = OblivionUnits.CellOrigin( world.MinX, world.MinY );
			var max = OblivionUnits.CellOrigin( world.MaxX + 1, world.MaxY + 1 );
			nav.Bounds = new BBox( min.WithZ( -40000 ), max.WithZ( 80000 ) );
		}
		nav.AgentHeight = 64;
		nav.AgentRadius = 16;
		nav.AgentStepSize = 18;
		nav.AgentMaxSlope = 45;
		nav.IncludeStaticBodies = true;
		nav.IsEnabled = true;
	}

	static BBox CellBounds( (int X, int Y) key )
	{
		var origin = OblivionUnits.CellOrigin( key.X, key.Y );
		float size = CellEntry.Size * OblivionUnits.Scale;
		return new BBox( origin.WithZ( -40000 ), (origin + new Vector3( size, size, 0 )).WithZ( 80000 ) );
	}

	int _navTiles;

	/// <summary>
	/// Builds the navmesh of cells near the focus whose terrain and objects are placed (or given up), and reads their path
	/// grids on a worker, published here once read if the cell is still loaded.
	/// </summary>
	void UpdateNavMesh( OblivionMount mount )
	{
		foreach ( var key in _keepOrder )
		{
			if ( !_slots.TryGetValue( key, out var slot ) || slot.PathGrid is not { IsCompleted: true } done ) continue;
			slot.PathGrid = null;
			if ( done.IsCompletedSuccessfully )
				PathGridStore.Publish( this, key, done.Result );
			else if ( done.Exception is { } e )
				OblivionLog.Error( $"path grid of cell {key.X},{key.Y}", e );
		}

		var nav = Scene.NavMesh;
		if ( !nav.IsEnabled ) return;
		foreach ( var key in _navOrder )
		{
			if ( !_slots.TryGetValue( key, out var slot ) || slot.Navigable || !slot.Object.IsValid() || !slot.ObjectsDone ) continue;
			slot.Navigable = true;
			nav.RequestTilesGeneration( CellBounds( key ) );
			// the cell's path grid, which creatures choose their wander points from
			if ( _cells.TryGet( key.X, key.Y, out var entry ) )
			{
				var offset = entry.TemporaryGroupOffset;
				slot.PathGrid = mount.RunWorker( _ => PathGridStore.Convert( PathGrid.Read( mount.Master, offset ) ), slot.Cancel.Token );
			}
			if ( _navTiles++ == 0 )
				OblivionLog.Info( $"building the navmesh around cell {key.X},{key.Y} (cells within {NavRadius} of each focus point)" );
		}
	}

	protected override void OnUpdate()
	{
		var mount = OblivionMount.Current;
		if ( mount is null )
			return;
		_frame.Restart();

		_cells ??= mount.GetWorldCells( WorldFormId );
		// before the objects, which hand it their cells' sound sources
		_sounds ??= new WorldSounds( mount, WorldFormId, _cells );

		GatherFocus();
		if ( _focus.Count == 0 )
		{
			if ( !_warnedNoFocus )
				OblivionLog.Info( "terrain streamer has no camera or player to follow yet" );
			_warnedNoFocus = true;
			return;
		}

		if ( UpdateFocusCells() )
			UnloadOutOfRange();
		RecoverDestroyedCells();
		PruneAbandoned();

		QueueTerrain( mount );
		LogProgress();
		SpawnTerrain( mount );

		if ( LoadObjects )
		{
			UpdateObjects( mount );
			UpdateNavMesh( mount );
			UpdateDistantObjects( mount );
		}
		UpdateDistantLand( mount );
		UpdateSky( mount );
		UpdateUnderwater( mount );
		UpdateSounds();
		mount.UpdateWaves( RealTime.Now, _liveWaterTypes );
		if ( Comparison.Active )
			Comparison.Update( Scene, Settled() );
	}

	/// <summary>The focus cells this frame; when they (or the radii) changed, the cell sets around them. True on a change.</summary>
	bool UpdateFocusCells()
	{
		_focusCells.Clear();
		foreach ( var point in _focus )
			_focusCells.Add( OblivionUnits.CellAt( point ) );
		var radii = (LoadRadius, UnloadMargin, NavRadius);
		if ( radii == _lastRadii && _focusCells.SequenceEqual( _lastFocusCells ) )
			return false;
		_lastRadii = radii;
		_lastFocusCells.Clear();
		_lastFocusCells.AddRange( _focusCells );

		Fill( _wanted, _wantedOrder, LoadRadius );
		Fill( _keep, _keepOrder, LoadRadius + UnloadMargin );
		Fill( null, _navOrder, NavRadius );
		return true;

		void Fill( HashSet<(int X, int Y)> set, List<(int X, int Y)> order, int radius )
		{
			var seen = set ?? new HashSet<(int X, int Y)>();
			seen.Clear();
			order.Clear();
			foreach ( var (cx, cy) in _focusCells )
				for ( int y = cy - radius; y <= cy + radius; y++ )
					for ( int x = cx - radius; x <= cx + radius; x++ )
						if ( seen.Add( (x, y) ) )
							order.Add( (x, y) );
			order.Sort( ( a, b ) => Distance( a ).CompareTo( Distance( b ) ) );
		}
	}

	/// <summary>Unloads the cells out of range, cancelling their unfinished work.</summary>
	void UnloadOutOfRange()
	{
		_scratch.Clear();
		foreach ( var key in _slots.Keys )
			if ( !_keep.Contains( key ) )
				_scratch.Add( key );
		foreach ( var key in _scratch )
			Unload( key );
	}

	void Unload( (int X, int Y) key )
	{
		var slot = _slots[key];
		if ( slot.Navigable && Scene.NavMesh.IsEnabled )
			Scene.NavMesh.UnloadTiles( CellBounds( key ) );
		PathGridStore.Unload( this, key );
		_sounds?.DetachCell( key );
		slot.Cancel.Cancel();
		if ( slot.Task is { IsCompleted: false } terrain ) _abandonedTerrain.Add( terrain );
		if ( slot.Objects is { IsCompleted: false } objects ) _abandonedObjects.Add( objects );
		if ( slot.Object.IsValid() ) slot.Object.Destroy();
		_slots.Remove( key );
		_replacedVersion++;
	}

	/// <summary>A loaded cell whose object something else destroyed is loaded again.</summary>
	void RecoverDestroyedCells()
	{
		_scratch.Clear();
		foreach ( var key in _keepOrder )
			if ( _slots.TryGetValue( key, out var slot ) && slot.Object is not null && !slot.Object.IsValid() )
				_scratch.Add( key );
		foreach ( var key in _scratch )
		{
			OblivionLog.Debug( $"cell {key.X},{key.Y} was destroyed from outside; loading it again" );
			Unload( key );
		}
	}

	/// <summary>Forgets abandoned decodes that have ended (their faults observed, so none goes unobserved).</summary>
	void PruneAbandoned()
	{
		_abandonedTerrain.RemoveAll( Ended );
		_abandonedObjects.RemoveAll( Ended );
		static bool Ended( Task t ) { if ( !t.IsCompleted ) return false; _ = t.Exception; return true; }
	}

	static double Backoff( int attempts ) => Math.Min( 30, Math.Pow( 2, attempts ) );

	/// <summary>Queues the nearest missing cells, and retries failed ones once their wait is over.</summary>
	void QueueTerrain( OblivionMount mount )
	{
		int pending = _abandonedTerrain.Count;
		foreach ( var slot in _slots.Values )
			if ( slot.Task is { IsCompleted: false } ) pending++;
		double now = RealTime.Now;
		var cells = _cells;
		foreach ( var key in _wantedOrder )
		{
			if ( pending >= MaxPendingCells ) break;
			if ( _slots.TryGetValue( key, out var slot ) )
			{
				if ( slot.Task is not null || slot.Object is not null || slot.TerrainFailed || slot.TerrainRetryAt > now ) continue;
			}
			else
			{
				if ( !cells.TryGet( key.X, key.Y, out _ ) ) continue;
				_slots[key] = slot = new Slot();
			}
			cells.TryGet( key.X, key.Y, out var entry );
			slot.Task = mount.RunWorker( token => TerrainCells.Prepare( mount, entry, cells.World.WaterFormId, token ), slot.Cancel.Token );
			pending++;
		}
	}

	/// <summary>Turns finished cells into GameObjects, nearest first; a failed decode waits and is retried.</summary>
	void SpawnTerrain( OblivionMount mount )
	{
		int spawned = 0;
		foreach ( var key in _keepOrder )
		{
			if ( spawned >= SpawnsPerFrame || (spawned > 0 && _overBudget()) ) break;
			if ( !_slots.TryGetValue( key, out var slot ) || slot.Object is not null || slot.Task is not { IsCompleted: true } task ) continue;
			slot.Task = null;
			Exception error = task.Exception;
			if ( task.IsCompletedSuccessfully )
			{
				try
				{
					// a cell without land still gets an object, to hold its objects
					slot.Object = task.Result is { } prepared ? TerrainCells.Spawn( mount, prepared, GameObject ) : EmptyCell( key );
					spawned++;
					continue;
				}
				catch ( Exception e ) { error = e; }
			}
			if ( task.IsCanceled && error is null )
				continue; // the mount is going; nothing to retry
			slot.TerrainAttempts++;
			if ( slot.TerrainAttempts >= MaxAttempts )
			{
				slot.TerrainFailed = true;
				OblivionLog.Error( $"cell {key.X},{key.Y} failed {slot.TerrainAttempts} times; left empty", error );
			}
			else
			{
				slot.TerrainRetryAt = RealTime.Now + Backoff( slot.TerrainAttempts );
				OblivionLog.Error( $"cell {key.X},{key.Y} failed (attempt {slot.TerrainAttempts}); retrying", error );
			}
		}
	}

	GameObject EmptyCell( (int X, int Y) key )
	{
		var go = new GameObject( GameObject, true, TerrainCells.CellName( key.X, key.Y ) );
		go.WorldPosition = OblivionUnits.CellOrigin( key.X, key.Y );
		return go;
	}

	/// <summary>
	/// Reads and decodes the objects of loaded cells on worker threads (nearest first), then places them a budget per
	/// frame under their cell's GameObject, so they go when the cell goes.
	/// </summary>
	void UpdateObjects( OblivionMount mount )
	{
		int pending = _abandonedObjects.Count;
		foreach ( var slot in _slots.Values )
			if ( slot.Objects is { IsCompleted: false } ) pending++;
		double now = RealTime.Now;
		var cells = _cells;
		foreach ( var key in _keepOrder )
		{
			if ( pending >= MaxPendingCells ) break;
			if ( !_slots.TryGetValue( key, out var slot ) || !slot.Object.IsValid() || slot.Objects is not null || slot.ObjectsDone || slot.ObjectsRetryAt > now ) continue;
			if ( !cells.TryGet( key.X, key.Y, out var entry ) ) { slot.ObjectsDone = true; _replacedVersion++; continue; }
			if ( _objectsPlaced == 0 && pending == 0 ) _objectsStarted = 0;
			slot.Placed = 0;
			slot.Objects = mount.RunWorker( token => CellObjects.Prepare( mount, cells, entry, token ), slot.Cancel.Token );
			pending++;
		}

		int budget = ObjectsPerFrame;
		bool placedAny = false;
		foreach ( var key in _keepOrder )
		{
			if ( budget <= 0 || (placedAny && _overBudget()) ) break;
			if ( !_slots.TryGetValue( key, out var slot ) || !slot.Object.IsValid() || slot.Objects is not { IsCompleted: true } task ) continue;
			if ( !task.IsCompletedSuccessfully )
			{
				slot.Objects = null;
				if ( task.IsCanceled ) continue; // the mount is going
				slot.ObjectAttempts++;
				if ( slot.ObjectAttempts >= MaxAttempts )
				{
					// given up: done, so the navmesh is built, but not replacing the distant objects
					slot.ObjectsDone = true;
					slot.ObjectsFailed = true;
					_replacedVersion++;
					OblivionLog.Error( $"objects of cell {key.X},{key.Y} failed {slot.ObjectAttempts} times; the distant objects stay", task.Exception );
				}
				else
				{
					slot.ObjectsRetryAt = RealTime.Now + Backoff( slot.ObjectAttempts );
					OblivionLog.Error( $"objects of cell {key.X},{key.Y} failed (attempt {slot.ObjectAttempts}); retrying", task.Exception );
				}
				continue;
			}
			var items = task.Result.Items;
			while ( slot.Placed < items.Count && budget > 0 && !(placedAny && _overBudget()) )
			{
				var (reference, baseObject, model) = items[slot.Placed++];
				try
				{
					if ( CellObjects.Spawn( mount, reference, baseObject, model, slot.Object ) is not null )
						_objectsPlaced++;
				}
				catch ( Exception e )
				{
					OblivionLog.Error( $"{baseObject.EditorId} ({model.Path})", e );
				}
				budget--;
				placedAny = true;
			}
			if ( slot.Placed >= items.Count )
			{
				_sounds?.AttachCell( key, task.Result.Sounds );
				slot.Objects = null;
				slot.ObjectsDone = true;
				_replacedVersion++;
			}
		}

		if ( !_loggedObjects && _objectsPlaced > 0 && AllWanted( s => s.ObjectsDone ) )
		{
			_loggedObjects = true;
			int done = 0;
			foreach ( var slot in _slots.Values ) if ( slot.ObjectsDone ) done++;
			OblivionLog.Info( $"{_objectsPlaced} objects placed in {done} cells in {_objectsStarted.Relative:0.0} s ({CellObjects.ModelCount} models, {CellObjects.MaterialCount} materials)" );
		}
	}

	/// <summary>Whether every wanted cell of the worldspace has a slot meeting <paramref name="test"/>.</summary>
	bool AllWanted( Func<Slot, bool> test )
	{
		foreach ( var key in _wantedOrder )
		{
			if ( !_cells.TryGet( key.X, key.Y, out _ ) ) continue;
			if ( !_slots.TryGetValue( key, out var slot ) || !test( slot ) ) return false;
		}
		return true;
	}

	/// <summary>
	/// Whether the view around the focus is complete, for comparison shots: every wanted cell's terrain and objects in,
	/// the distant land, objects and trees placed, and the sky baked.
	/// </summary>
	bool Settled()
	{
		foreach ( var slot in _slots.Values )
			if ( slot.Task is not null ) return false;
		if ( !AllWanted( s => s.TerrainReady && (!LoadObjects || s.ObjectsDone) ) ) return false;
		if ( _distantLand is not null && !_distantLand.Settled ) return false;
		if ( LoadObjects && (_distantObjects is { Settled: false } || _distantTrees is { Settled: false }) ) return false;
		return _pendingSkies.Count == 0 && !OblivionSkyController.Baking;
	}

	/// <summary>Region, weather and placed sounds around the first focus point, heard at the camera.</summary>
	void UpdateSounds()
	{
		var listener = Scene.Camera is { } camera && camera.IsValid() ? camera.WorldPosition : _focus[0];
		_sounds.Update( _focus[0], listener, Time.Delta );
	}

	/// <summary>A water body and what has been set on it for the underwater view.</summary>
	sealed class Water
	{
		public WaterBody Body;
		public uint Type;
		public Fog Fog;
		public bool BodyDone, FogDone;
	}

	readonly Dictionary<WaterBody, Water> _water = new();
	readonly HashSet<uint> _liveWaterTypes = new();
	RealTimeSince _waterScan = 999;
	SkyState _sky;

	/// <summary>
	/// The game's underwater fog: what never changes set once per water body (found every second), the colour for the
	/// camera's depth each frame on the bodies the camera may be under.
	/// </summary>
	void UpdateUnderwater( OblivionMount mount )
	{
		if ( _waterScan > 1 )
		{
			_waterScan = 0;
			_scratchWater.Clear();
			_liveWaterTypes.Clear();
			foreach ( var go in Scene.FindAllWithTag( TerrainCells.WaterTag ) )
			{
				if ( !TerrainCells.TryParseWaterName( go.Name, out var type ) || go.Components.Get<WaterBody>() is not { } body ) continue;
				if ( !_water.TryGetValue( body, out var water ) )
					water = new Water { Body = body, Type = type };
				_scratchWater[body] = water;
				_liveWaterTypes.Add( type );
				if ( !water.BodyDone || !water.FogDone )
				{
					water.FogDone = mount.ApplyUnderwaterConstants( body, type, ref water.Fog, water.BodyDone );
					water.BodyDone = true;
				}
			}
			_water.Clear();
			foreach ( var (body, water) in _scratchWater ) _water[body] = water;
		}

		if ( Scene.Camera is not { } camera || !camera.IsValid() )
			return;
		// the sky setting's live sky when it's on, else the scene's own
		var sky = OblivionSkyController.LiveState ?? (_sky ??= OblivionSky.StateOf( mount, WorldFormId ));
		if ( sky is null )
			return;
		var eye = camera.WorldPosition;
		System.Numerics.Vector3? sunlight = null;
		foreach ( var water in _water.Values )
		{
			var body = water.Body;
			if ( !body.IsValid() || !MayBeUnder( body, eye ) ) continue;
			// the engine remakes its underwater volume (and fog) when it toggles: set the remade fog up again
			if ( !water.FogDone || !water.Fog.IsValid() )
				water.FogDone = mount.ApplyUnderwaterConstants( body, water.Type, ref water.Fog, true );
			sunlight ??= sky.Color( WeatherColorType.Sunlight );
			mount.UpdateUnderwater( body, water.Type, eye.z, sunlight.Value );
		}
	}

	readonly Dictionary<WaterBody, Water> _scratchWater = new();

	/// <summary>Whether the camera is under (or just over) a body's surface, within its footprint (an ocean's is everywhere).</summary>
	static bool MayBeUnder( WaterBody body, Vector3 eye )
	{
		var at = body.WorldPosition;
		const float Margin = 64;
		if ( eye.z > at.z + Margin ) return false;
		if ( body.Ocean ) return true;
		var half = body.Size * 0.5f * body.WorldScale.x;
		return MathF.Abs( eye.x - at.x ) <= half.x + Margin && MathF.Abs( eye.y - at.y ) <= half.y + Margin;
	}

	/// <summary>
	/// The distant land: shown around every focus, cut out over the square of cells loaded around the first one (the game
	/// cuts out the loaded grid around the player). Only rings that have finished loading count, so no hole opens before
	/// the real terrain is there. The camera's far plane is pushed out to reach it.
	/// </summary>
	void UpdateDistantLand( OblivionMount mount )
	{
		_distantLand ??= new DistantLand( mount, WorldFormId, GameObject );

		var (cx, cy) = _focusCells[0];
		int loaded = -1;
		for ( int r = 0; r <= LoadRadius; r++ )
		{
			bool ring = true;
			for ( int y = cy - r; y <= cy + r && ring; y++ )
				for ( int x = cx - r; x <= cx + r && ring; x++ )
				{
					if ( Math.Max( Math.Abs( x - cx ), Math.Abs( y - cy ) ) != r ) continue;
					if ( _cells.TryGet( x, y, out _ ) && !(_slots.TryGetValue( (x, y), out var slot ) && slot.TerrainReady) )
						ring = false;
				}
			if ( !ring ) break;
			loaded = r;
		}
		var clip = Vector4.Zero;
		if ( loaded >= 0 )
		{
			float size = CellEntry.Size;
			clip = new Vector4( (cx - loaded) * size + DistantLand.ClipInset, (cy - loaded) * size + DistantLand.ClipInset,
				(cx + loaded + 1) * size - DistantLand.ClipInset, (cy + loaded + 1) * size - DistantLand.ClipInset );
		}
		_distantLand.Update( _focus, clip );

		float far = (DistantLand.LoadDistance + 32 * CellEntry.Size * 1.5f) * OblivionUnits.Scale;
		if ( Scene.Camera is { } camera && camera.IsValid() && camera.ZFar < far )
			camera.ZFar = far;

		if ( !_loggedDistantLand && _distantLand.Spawned == _distantLand.Count )
		{
			OblivionLog.Info( $"{_distantLand.Count} distant land blocks spawned; cut out {2 * loaded + 1}×{2 * loaded + 1} loaded cells; camera far plane {Scene.Camera?.ZFar:0}" );
			_loggedDistantLand = true;
		}
	}

	/// <summary>
	/// Distant objects out to uGridDistantCount cells beyond the loaded square, hidden in a cell once its own objects are
	/// placed (so nothing goes missing while they load).
	/// </summary>
	void UpdateDistantObjects( OblivionMount mount )
	{
		_distantObjects ??= new DistantObjects( mount, _cells, GameObject );
		int budget = ObjectsPerFrame;
		_distantObjects.Update( _focusCells, LoadRadius + DistantObjects.GridDistantCount, _replaced, _replacedVersion, ref budget, _overBudget );

		// A loaded cell's billboards give way to its SpeedTree trees once its objects are placed
		_distantTrees ??= new DistantTrees( mount, _cells, GameObject );
		_distantTrees.Update( _focusCells, LoadRadius + DistantTrees.GridDistantTreeRange, _replaced, _replacedVersion, 4 );
	}

	protected override void OnDestroy()
	{
		if ( Current == this )
			Current = null;
		PathGridStore.Clear( this );
		_sounds?.Destroy();
		_sounds = null;
		_distantObjects?.Destroy();
		_distantObjects = null;
		_distantTrees?.Destroy();
		_distantTrees = null;
		foreach ( var slot in _slots.Values )
		{
			slot.Cancel.Cancel();
			if ( slot.Object.IsValid() ) slot.Object.Destroy();
		}
		_slots.Clear();
		_distantLand?.Destroy();
		_distantLand = null;
		_cells = null;
		_water.Clear();
		_pendingSkies.Clear();
		_abandonedTerrain.Clear();
		_abandonedObjects.Clear();

		if ( _counted )
		{
			_counted = false;
			if ( --_live <= 0 )
			{
				// no world streams any more: its caches go (made again by the next one)
				_live = 0;
				CellObjects.ReleaseWorld();
				OblivionMount.Current?.ReleaseWorldCaches();
			}
		}
	}

	/// <summary>For oblivion_pos: the loaded cells and what the distant land and objects show.</summary>
	public string Describe()
	{
		int ready = 0;
		foreach ( var slot in _slots.Values ) if ( slot.TerrainReady ) ready++;
		var focus = _focusCells.Count > 0 ? $"{_focusCells[0].X},{_focusCells[0].Y}" : "none";
		return $"streaming around cell {focus}: {ready}/{_slots.Count} cells loaded; {_distantLand?.Describe() ?? "no distant land"}; {_distantObjects?.Describe() ?? "no distant objects"}; camera far plane {Scene.Camera?.ZFar:0}";
	}

	/// <summary>Logs the first focus cell and each time a ring finishes loading, so streaming can be followed in the log.</summary>
	void LogProgress()
	{
		var centre = _focusCells[0];
		if ( _lastCentre is null )
			OblivionLog.Info( $"streaming {_cells.World.EditorId} around cell {centre.X},{centre.Y} (radius {LoadRadius}, {_focus.Count} focus points)" );
		_lastCentre = centre;

		foreach ( var slot in _slots.Values )
			if ( slot.Task is not null ) return; // busy
		int loaded = LoadedCells;
		if ( loaded != _loggedLoaded )
		{
			OblivionLog.Debug( $"{loaded} terrain cells loaded around cell {centre.X},{centre.Y}" );
			_loggedLoaded = loaded;
		}
	}

	void GatherFocus()
	{
		// Every player; the camera only when there are none (a free camera, or before anyone spawns the camera waits at the
		// origin, and would stream cells there nobody is near).
		_focus.Clear();
		if ( Comparison.Focus is { } shot )
		{
			_focus.Add( shot );
			return;
		}
		foreach ( var player in Scene.GetAllComponents<PlayerController>() )
			_focus.Add( player.WorldPosition );
		if ( _focus.Count > 0 )
			return;
		if ( Scene.Camera is { } camera && camera.IsValid() )
			_focus.Add( camera.WorldPosition );
		else if ( Scene.GetAllComponents<CameraComponent>().FirstOrDefault( c => c.IsMainCamera ) is { } main )
			_focus.Add( main.WorldPosition );
	}

	float Distance( (int X, int Y) cell )
	{
		var centre = OblivionUnits.CellOrigin( cell.X, cell.Y ) + new Vector3( 1, 1, 0 ) * (CellEntry.Size * OblivionUnits.Scale / 2);
		var best = float.MaxValue;
		foreach ( var point in _focus )
			best = MathF.Min( best, centre.WithZ( 0 ).Distance( point.WithZ( 0 ) ) );
		return best;
	}
}

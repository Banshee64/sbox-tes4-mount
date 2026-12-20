using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Oblivion.Formats.World;
using Sandbox;

namespace Sandbox.Mounting.Oblivion;

/// <summary>
/// Streams a worldspace's terrain around the camera and every player, the way Oblivion's GridCellArray keeps a square of
/// loaded cells (uGridsToLoad) centred on the player. Cells are decoded on worker threads and turned into GameObjects on
/// the main thread a few per frame; cells that fall out of range are destroyed.
/// </summary>
public sealed class OblivionTerrainStreamer : Component, Sandbox.Internal.IUpdateSubscriber // the marker is what gets OnUpdate called on a mount component
{
	/// <summary>The worldspace to stream (Tamriel by default).</summary>
	[Property] public uint WorldFormId { get; set; } = WorldSpace.TamrielFormId;

	/// <summary>Cells loaded around each focus in every direction: 2 matches Oblivion's default uGridsToLoad of 5.</summary>
	[Property, Range( 1, 16 )] public int LoadRadius { get; set; } = 4;

	/// <summary>Extra cells kept before unloading, so walking along a cell edge doesn't thrash.</summary>
	[Property, Range( 0, 4 )] public int UnloadMargin { get; set; } = 1;
	/// <summary>Cells around each focus point whose navmesh is built, once their terrain and objects are in.</summary>
	[Property, Range( 0, 4 )] public int NavRadius { get; set; } = 2;

	/// <summary>Cells turned into GameObjects per frame.</summary>
	[Property, Range( 1, 16 )] public int SpawnsPerFrame { get; set; } = 2;

	/// <summary>Cells decoded at once on worker threads.</summary>
	[Property, Range( 1, 32 )] public int MaxPendingCells { get; set; } = 8;

	/// <summary>Placed objects (REFRs) turned into GameObjects per frame, across all cells.</summary>
	[Property, Range( 1, 2000 )] public int ObjectsPerFrame { get; set; } = 200;

	/// <summary>Whether to place the cells' objects at all.</summary>
	[Property] public bool LoadObjects { get; set; } = true;

	sealed class Slot
	{
		public System.Threading.Tasks.Task<PreparedCell> Task;
		public GameObject Object;
		public System.Threading.Tasks.Task<PreparedObjects> Objects;
		public int Placed;
		public bool ObjectsDone;
		public bool Navigable;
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

	public int LoadedCells => _slots.Values.Count( s => s.Object.IsValid() );

	/// <summary>The streamer of the loaded world, for the console commands.</summary>
	public static OblivionTerrainStreamer Current { get; private set; }

	protected override void OnStart()
	{
		Current = this;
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
		}
		// So did the sky
		int skies = 0;
		if ( OblivionMount.Current is { } skyMount )
			foreach ( var go in Scene.FindAllWithTag( TerrainCells.SkyTag ) )
				if ( go.Components.Get<SkyBox2D>() is { } box )
				{
					OblivionSky.ApplySky( skyMount, box, WorldFormId );
					skies++;
				}
		Sandbox.Internal.GlobalGameNamespace.Log.Info( $"Oblivion: terrain streamer started, adopted {_slots.Count} prebuilt cells, restored {water} water materials and {skies} sky" );
		SetUpNavMesh();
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

	/// <summary>Builds the navmesh of cells near the focus whose terrain and objects are placed.</summary>
	void UpdateNavMesh()
	{
		var nav = Scene.NavMesh;
		if ( !nav.IsEnabled ) return;
		foreach ( var key in WantedCells( NavRadius ).OrderBy( Distance ) )
		{
			if ( !_slots.TryGetValue( key, out var slot ) || slot.Navigable || !slot.Object.IsValid() || !slot.ObjectsDone ) continue;
			slot.Navigable = true;
			nav.RequestTilesGeneration( CellBounds( key ) );
			// the cell's path grid, which creatures choose their wander points from
			if ( _cells.TryGet( key.X, key.Y, out var entry ) )
			{
				var plugin = OblivionMount.Current.Master;
				System.Threading.Tasks.Task.Run( () => PathGridStore.Load( key, PathGrid.Read( plugin, entry.TemporaryGroupOffset ) ) );
			}
			if ( _navTiles++ == 0 )
				Sandbox.Internal.GlobalGameNamespace.Log.Info( $"Oblivion: building the navmesh around cell {key.X},{key.Y} (cells within {NavRadius} of each focus point)" );
		}
	}

	protected override void OnUpdate()
	{
		var mount = OblivionMount.Current;
		if ( mount is null )
			return;

		_cells ??= mount.GetWorldCells( WorldFormId );

		GatherFocus();
		if ( _focus.Count == 0 )
		{
			if ( !_warnedNoFocus )
				Sandbox.Internal.GlobalGameNamespace.Log.Warning( "Oblivion: terrain streamer has no camera or player to follow yet" );
			_warnedNoFocus = true;
			return;
		}

		var wanted = WantedCells( LoadRadius );
		var keep = WantedCells( LoadRadius + UnloadMargin );

		// Unload what is out of range (pending decodes are simply dropped when they finish).
		foreach ( var key in _slots.Keys.Where( k => !keep.Contains( k ) ).ToList() )
		{
			if ( _slots[key].Navigable && Scene.NavMesh.IsEnabled )
				Scene.NavMesh.UnloadTiles( CellBounds( key ) );
			PathGridStore.Unload( key );
			_sounds?.DetachCell( key );
			_slots[key].Object?.Destroy();
			_slots.Remove( key );
		}

		// Queue the nearest missing cells.
		int pending = _slots.Values.Count( s => s.Task is { IsCompleted: false } );
		foreach ( var key in wanted.Where( k => !_slots.ContainsKey( k ) ).OrderBy( Distance ) )
		{
			if ( pending >= MaxPendingCells ) break;
			if ( !_cells.TryGet( key.X, key.Y, out var entry ) ) continue;
			_slots[key] = new Slot { Task = System.Threading.Tasks.Task.Run( () => TerrainCells.Prepare( mount, entry, _cells.World.WaterFormId ) ) };
			pending++;
		}

		LogProgress();

		// Spawn finished cells, nearest first.
		int spawned = 0;
		foreach ( var (key, slot) in _slots.Where( p => p.Value.Object is null && p.Value.Task is { IsCompleted: true } ).OrderBy( p => Distance( p.Key ) ).ToList() )
		{
			if ( spawned >= SpawnsPerFrame ) break;
			if ( slot.Task.IsFaulted )
			{
				Sandbox.Internal.GlobalGameNamespace.Log.Warning( $"Oblivion: cell {key.X},{key.Y} failed: {slot.Task.Exception?.InnerException?.Message}" );
				slot.Task = null;
				continue;
			}
			if ( slot.Task.Result is { } prepared )
				slot.Object = TerrainCells.Spawn( mount, prepared, GameObject );
			slot.Task = null;
			spawned++;
		}

		if ( LoadObjects )
		{
			UpdateObjects( mount, wanted );
			UpdateNavMesh();
			UpdateDistantObjects( mount );
		}
		UpdateDistantLand( mount );
		UpdateUnderwater( mount );
		UpdateSounds( mount );
		mount.UpdateWaves( RealTime.Now );
		Comparison.Update( Scene, !_slots.Values.Any( s => s.Task is not null ) && wanted.All( k => !_cells.TryGet( k.X, k.Y, out _ ) || _slots.TryGetValue( k, out var s ) && s.Object.IsValid() ) );
	}

	/// <summary>
	/// Reads and decodes the objects of loaded cells on worker threads (nearest first), then places them a budget per
	/// frame under their cell's GameObject, so they go when the cell goes.
	/// </summary>
	void UpdateObjects( OblivionMount mount, HashSet<(int X, int Y)> wanted )
	{
		int pending = _slots.Values.Count( s => s.Objects is { IsCompleted: false } );
		foreach ( var (key, slot) in _slots.Where( p => p.Value.Object.IsValid() && p.Value.Objects is null && !p.Value.ObjectsDone ).OrderBy( p => Distance( p.Key ) ).ToList() )
		{
			if ( pending >= MaxPendingCells ) break;
			if ( !_cells.TryGet( key.X, key.Y, out var entry ) ) { slot.ObjectsDone = true; continue; }
			if ( _objectsPlaced == 0 && pending == 0 ) _objectsStarted = 0;
			var cells = _cells;
			slot.Objects = System.Threading.Tasks.Task.Run( () => CellObjects.Prepare( mount, cells, entry ) );
			pending++;
		}

		int budget = ObjectsPerFrame;
		foreach ( var (key, slot) in _slots.Where( p => p.Value.Object.IsValid() && p.Value.Objects is { IsCompleted: true } ).OrderBy( p => Distance( p.Key ) ).ToList() )
		{
			if ( budget <= 0 ) break;
			if ( slot.Objects.IsFaulted )
			{
				Sandbox.Internal.GlobalGameNamespace.Log.Warning( $"Oblivion: objects of cell {key.X},{key.Y} failed: {slot.Objects.Exception?.InnerException?.Message}" );
				slot.Objects = null;
				slot.ObjectsDone = true;
				continue;
			}
			var items = slot.Objects.Result.Items;
			while ( slot.Placed < items.Count && budget > 0 )
			{
				var (reference, baseObject, model) = items[slot.Placed++];
				try
				{
					if ( CellObjects.Spawn( mount, reference, baseObject, model, slot.Object ) is not null )
						_objectsPlaced++;
				}
				catch ( Exception e )
				{
					Sandbox.Internal.GlobalGameNamespace.Log.Warning( $"Oblivion: {baseObject.EditorId} ({model.Path}): {e.Message}" );
				}
				budget--;
			}
			if ( slot.Placed >= items.Count )
			{
				_sounds?.AttachCell( key, slot.Objects.Result.Sounds );
				slot.Objects = null;
				slot.ObjectsDone = true;
			}
		}

		if ( !_loggedObjects && _objectsPlaced > 0 && wanted.All( k => !_cells.TryGet( k.X, k.Y, out _ ) || _slots.TryGetValue( k, out var s ) && s.ObjectsDone ) )
		{
			_loggedObjects = true;
			Sandbox.Internal.GlobalGameNamespace.Log.Info( $"Oblivion: {_objectsPlaced} objects placed in {_slots.Values.Count( s => s.ObjectsDone )} cells in {_objectsStarted.Relative:0.0} s ({CellObjects.ModelCount} models, {CellObjects.MaterialCount} materials)" );
		}
	}

	/// <summary>Region, weather and placed sounds around the first focus point, heard at the camera.</summary>
	void UpdateSounds( OblivionMount mount )
	{
		_sounds ??= new WorldSounds( mount, WorldFormId, _cells );
		var listener = Scene.Camera is { } camera && camera.IsValid() ? camera.WorldPosition : _focus[0];
		_sounds.Update( _focus[0], listener, Time.Delta );
	}

	readonly List<(WaterBody Body, uint Type)> _water = new();
	RealTimeSince _waterScan = 999;
	SkyState _sky;

	/// <summary>Gives every water body the camera might be under the game's underwater fog for the camera's depth.</summary>
	void UpdateUnderwater( OblivionMount mount )
	{
		if ( Scene.Camera is not { } camera || !camera.IsValid() )
			return;
		// the sky setting's live sky when it's on, else the scene's own
		var sky = OblivionSkyController.LiveState ?? (_sky ??= OblivionSky.StateOf( mount, WorldFormId ));
		if ( sky is null )
			return;
		if ( _waterScan > 1 )
		{
			_waterScan = 0;
			_water.Clear();
			foreach ( var go in Scene.FindAllWithTag( TerrainCells.WaterTag ) )
				if ( TerrainCells.TryParseWaterName( go.Name, out var type ) && go.Components.Get<WaterBody>() is { } body )
					_water.Add( (body, type) );
		}
		float z = camera.WorldPosition.z;
		foreach ( var (body, type) in _water )
			if ( body.IsValid() )
				mount.UpdateUnderwater( body, type, z, sky.Color( WeatherColorType.Sunlight ) );
	}

	/// <summary>
	/// The distant land: shown around every focus, cut out over the square of cells loaded around the first one (the game
	/// cuts out the loaded grid around the player). Only rings that have finished loading count, so no hole opens before
	/// the real terrain is there. The camera's far plane is pushed out to reach it.
	/// </summary>
	void UpdateDistantLand( OblivionMount mount )
	{
		_distantLand ??= new DistantLand( mount, WorldFormId, GameObject );

		var (cx, cy) = OblivionUnits.CellAt( _focus[0] );
		int loaded = -1;
		for ( int r = 0; r <= LoadRadius; r++ )
		{
			bool ring = true;
			for ( int y = cy - r; y <= cy + r && ring; y++ )
				for ( int x = cx - r; x <= cx + r && ring; x++ )
				{
					if ( Math.Max( Math.Abs( x - cx ), Math.Abs( y - cy ) ) != r ) continue;
					if ( _cells.TryGet( x, y, out _ ) && !(_slots.TryGetValue( (x, y), out var slot ) && slot.Object.IsValid()) )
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
			Sandbox.Internal.GlobalGameNamespace.Log.Info( $"Oblivion: {_distantLand.Count} distant land blocks spawned; cut out {2 * loaded + 1}×{2 * loaded + 1} loaded cells; camera far plane {Scene.Camera?.ZFar:0}" );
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
		var focus = _focus.Select( p => OblivionUnits.CellAt( p ) ).ToList();
		int budget = ObjectsPerFrame;
		_distantObjects.Update( focus, LoadRadius + DistantObjects.GridDistantCount,
			key => _slots.TryGetValue( key, out var slot ) && slot.ObjectsDone && slot.Object.IsValid(), ref budget );

		// A loaded cell's billboards give way to its SpeedTree trees once its objects are placed
		_distantTrees ??= new DistantTrees( mount, _cells, GameObject );
		_distantTrees.Update( focus, LoadRadius + DistantTrees.GridDistantTreeRange,
			key => _slots.TryGetValue( key, out var slot ) && slot.ObjectsDone && slot.Object.IsValid(), 4 );
	}

	protected override void OnDestroy()
	{
		PathGridStore.Clear();
		_sounds?.Destroy();
		_sounds = null;
		_distantObjects?.Destroy();
		_distantTrees?.Destroy();
		foreach ( var slot in _slots.Values )
			slot.Object?.Destroy();
		_slots.Clear();
		_distantLand?.Destroy();
	}

	/// <summary>Logs the first focus cell and each time a ring finishes loading, so streaming can be followed in the log.</summary>
	void LogProgress()
	{
		var log = Sandbox.Internal.GlobalGameNamespace.Log;
		var centre = OblivionUnits.CellAt( _focus[0] );
		if ( _lastCentre is null )
			log.Info( $"Oblivion: streaming {_cells.World.EditorId} around cell {centre.X},{centre.Y} (radius {LoadRadius}, {_focus.Count} focus points)" );
		_lastCentre = centre;

		bool busy = _slots.Values.Any( s => s.Task is not null );
		int loaded = LoadedCells;
		if ( !busy && loaded != _loggedLoaded )
		{
			log.Info( $"Oblivion: {loaded} terrain cells loaded around cell {centre.X},{centre.Y}" );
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

	HashSet<(int X, int Y)> WantedCells( int radius )
	{
		var result = new HashSet<(int, int)>();
		foreach ( var point in _focus )
		{
			var (cx, cy) = OblivionUnits.CellAt( point );
			for ( int y = cy - radius; y <= cy + radius; y++ )
				for ( int x = cx - radius; x <= cx + radius; x++ )
					result.Add( (x, y) );
		}
		return result;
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

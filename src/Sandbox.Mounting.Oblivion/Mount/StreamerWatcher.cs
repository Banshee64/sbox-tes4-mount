using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Sandbox;

namespace Sandbox.Mounting.Oblivion;

/// <summary>
/// Adds the terrain streamer to running Oblivion world scenes.
/// <para>
/// A mounted map is saved to a scene file and loaded back through the game's type library, which doesn't know mount types,
/// so a component the scene loader adds is dropped. Instead the scene carries a tagged root object
/// (<see cref="WorldTag"/>), and twice a second this watcher looks at the active scene on the main thread and gives it a
/// hidden, unsaved, unnetworked streamer object (the approach the Halo mount takes for its scene features).
/// </para>
/// </summary>
static class StreamerWatcher
{
	public const string WorldTag = "oblivion_world";
	public const string ObjectName = "oblivion terrain streamer";

	static Timer _timer;
	static int _queued;

	public static void Start()
	{
		lock ( typeof( StreamerWatcher ) )
			_timer ??= new Timer( _ => Queue(), null, 0, 500 );
	}

	public static void Stop()
	{
		lock ( typeof( StreamerWatcher ) )
		{
			_timer?.Dispose();
			_timer = null;
		}
		// nothing of the mount's session is kept (the next mount starts afresh)
		MainThread.Queue( () =>
		{
			_lastActive = null;
			_menuDone.Clear();
			_menuTries.Clear();
			_skyGaveUp.Clear();
			_skyLooks.Clear();
			_skyFailed = false;
			_scanFailures = 0;
			_scenes = new();
			MenuBarBridge.Reset();
		} );
	}

	static long _queuedAt;

	/// <summary>
	/// Queues a scan on the main thread, one at a time; a scan still not run after 3 s is taken as dropped (a game load
	/// can clear the main thread's queue) and queued again, or the watcher would stop for good.
	/// </summary>
	static void Queue()
	{
		long now = Environment.TickCount64;
		if ( Interlocked.Exchange( ref _queued, 1 ) == 1 && now - Interlocked.Read( ref _queuedAt ) < 3000 )
			return;
		Interlocked.Exchange( ref _queuedAt, now );
		MainThread.Queue( SafeScan );
	}

	static void SafeScan()
	{
		try { Scan(); }
		catch ( Exception e )
		{
			_queued = 0;
			if ( _scanFailures++ < 3 ) Sandbox.Internal.GlobalGameNamespace.Log.Info( $"Oblivion: the scene watcher failed: {e}" );
		}
	}

	static int _scanFailures;

	static void Scan()
	{
		_queued = 0;
		if ( OblivionMount.Current is null )
			return;

		var log = Sandbox.Internal.GlobalGameNamespace.Log;
		var scenes = LiveScenes();
		foreach ( var scene in scenes )
			if ( scene is not null && scene.IsValid() ) Info( scene ).Scanned = true;

		foreach ( var scene in scenes )
		{
			try
			{
				if ( scene is null || !scene.IsValid() || scene.IsEditor )
					continue;

				StartIdles( scene );
				AttachCreatureBrains( scene );

				var world = FindWorldRoot( scene );
				if ( world is null )
					continue;
				if ( scene.Children.Any( c => c.Name == ObjectName ) )
					continue;

				using ( scene.Push() )
				{
					var go = new GameObject( true, ObjectName );
					go.Flags |= GameObjectFlags.Hidden | GameObjectFlags.NotSaved | GameObjectFlags.NotNetworked;
					var streamer = AddHidden<OblivionTerrainStreamer>( go );
					if ( uint.TryParse( world.Name.Split( ' ' ).LastOrDefault(), System.Globalization.NumberStyles.HexNumber, null, out var formId ) )
						streamer.WorldFormId = formId;
					log.Info( $"Oblivion: added the terrain streamer to scene '{scene.Name}' (world root '{world.Name}', tagged {world.Tags.Has( WorldTag )})" );
				}
			}
			catch ( Exception e )
			{
				log.Info( $"Oblivion: couldn't add the terrain streamer: {e.Message} [{e}]" );
			}
		}

		// The sky setting and menu go in the game's scenes: the Oblivion world, and any scene with the sandbox's settings
		// bar. Found in the scene list, as Game.ActiveScene can be empty here (it was, in Tamriel: nothing attached).
		var targets = scenes.Where( s => s is not null && s.IsValid() && !s.IsEditor && !_skyGaveUp.Contains( s ) ).ToList();
		if ( Game.ActiveScene is { } activeScene && activeScene.IsValid() && !activeScene.IsEditor && !targets.Contains( activeScene ) )
			targets.Add( activeScene );
		foreach ( var scene in targets )
		{
			try
			{
				if ( FindWorldRoot( scene ) is null && !HasMenuBar( scene ) )
				{
					// not a game scene (yet): look again for a while, then leave it be (effect scenes and the like)
					var n = _skyLooks.GetValueOrDefault( scene ) + 1;
					_skyLooks[scene] = n;
					if ( n > 40 ) { _skyGaveUp.Add( scene ); _skyLooks.Remove( scene ); }
					continue;
				}
				AttachSkySettings( scene );
			}
			catch ( Exception e )
			{
				if ( !_skyFailed ) log.Info( $"Oblivion: couldn't attach the sky settings: {e}" );
				_skyFailed = true;
			}
		}
		// scenes that are gone are forgotten
		_skyGaveUp.RemoveWhere( s => !s.IsValid() );
		_menuDone.RemoveWhere( s => !s.IsValid() );
		foreach ( var gone in _skyLooks.Keys.Where( s => !s.IsValid() ).ToList() ) _skyLooks.Remove( gone );
		foreach ( var gone in _menuTries.Keys.Where( s => !s.IsValid() ).ToList() ) _menuTries.Remove( gone );
		if ( _lastActive is not null && !_lastActive.IsValid() ) _lastActive = null;

		// Diagnostics: whenever the active scene changes, say what it holds.
		var active = Game.ActiveScene;
		if ( active is not null && active.IsValid() && !ReferenceEquals( active, _lastActive ) )
		{
			_lastActive = active;
			if ( OblivionLog.DebugEnabled )
			{
				var roots = string.Join( ", ", active.Children.Take( 12 ).Select( c => c.Name ) );
				OblivionLog.Debug( $"active scene '{active.Name}' (in live list: {scenes.Contains( active )}, {scenes.Count} live scenes), world root found: {FindWorldRoot( active )?.Name ?? "no"}; top objects: {roots}" );
			}
		}
	}

	/// <summary>What the watcher has found out about a scene, kept as long as the scene is.</summary>
	sealed class SceneInfo
	{
		public GameObject WorldRoot;
		/// <summary>The name walk for a world root without its tag has been done (once per scene, on a watcher scan).</summary>
		public bool NameWalked;
		/// <summary>When the tag was last looked for while no root was found.</summary>
		public double LookedAt = double.NegativeInfinity;
		/// <summary>Set once the watcher has scanned the scene (so the name walk runs on a loaded scene, not a half-built one).</summary>
		public bool Scanned;
		public bool HasMenuBar;
	}

	static System.Runtime.CompilerServices.ConditionalWeakTable<Scene, SceneInfo> _scenes = new();

	static SceneInfo Info( Scene scene ) => _scenes.GetValue( scene, _ => new SceneInfo() );

	/// <summary>Whether a scene has the game's settings bar; once found it is remembered.</summary>
	static bool HasMenuBar( Scene scene )
	{
		var info = Info( scene );
		if ( !info.HasMenuBar )
			info.HasMenuBar = MenuBarBridge.HasMenuBar( scene );
		return info.HasMenuBar;
	}

	static Scene _lastActive;
	static bool _skyFailed;
	static readonly HashSet<Scene> _menuDone = new();
	static readonly Dictionary<Scene, int> _menuTries = new();
	static readonly HashSet<Scene> _skyGaveUp = new();
	static readonly Dictionary<Scene, int> _skyLooks = new();

	/// <summary>
	/// Gives the active scene (any map, not just Oblivion's) the sky setting's controller and the Oblivion menu on the
	/// sandbox's settings bar, on a hidden, unsaved object.
	/// </summary>
	[System.Runtime.CompilerServices.MethodImpl( System.Runtime.CompilerServices.MethodImplOptions.NoInlining )]
	static void AttachSkySettings( Scene scene )
	{
		if ( scene is null || !scene.IsValid() || scene.IsEditor )
			return;
		var log = Sandbox.Internal.GlobalGameNamespace.Log;
		var go = scene.Children.FirstOrDefault( c => c.Name == OblivionSkyController.ObjectName );
		// the menu is retried every scan until the game's settings bar is there (its GameManager can come after the map)
		if ( go is not null && (_menuDone.Contains( scene ) || _menuTries.GetValueOrDefault( scene ) > 40) )
			return;
		using ( scene.Push() )
		{
			if ( go is null )
			{
				_menuTries[scene] = 0;
				OblivionLog.Debug( $"sky setting added to scene '{scene.Name}'" );
				go = new GameObject( true, OblivionSkyController.ObjectName );
				go.Flags |= GameObjectFlags.Hidden | GameObjectFlags.NotSaved | GameObjectFlags.NotNetworked;
				try { AddHidden<OblivionSkyController>( go ); }
				catch ( Exception e ) { log.Info( $"Oblivion: couldn't add the sky setting: {e.Message} [{e}]" ); }
			}
			int tries = _menuTries[scene] = _menuTries.GetValueOrDefault( scene ) + 1;
			if ( tries == 1 || tries % 10 == 0 )
				OblivionLog.Debug( $"settings menu, try {tries} in scene '{scene.Name}'" );

			try
			{
				if ( MenuBarBridge.ListenerFor( scene ) is { } listener )
				{
					typeof( StreamerWatcher ).GetMethod( nameof( AddHidden ), System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public )
						.MakeGenericMethod( listener ).Invoke( null, [go] );
					MenuBarBridge.RebuildSettingsBars( scene );
					_menuDone.Add( scene );
					log.Info( $"Oblivion: added the Oblivion settings menu to scene '{scene.Name}' (try {tries})" );
				}
				else if ( tries > 40 )
					log.Info( $"Oblivion: scene '{scene.Name}' has no settings bar (no {MenuBarBridge.InterfaceName}); the sky settings are the console variables oblivion_sky, oblivion_sky_hour and oblivion_sky_cycle" );
			}
			catch ( Exception e )
			{
				log.Info( $"Oblivion: couldn't add the settings menu ({(e.InnerException ?? e).Message}); use the console variables oblivion_sky, oblivion_sky_hour and oblivion_sky_cycle [{e}]" );
			}
		}
	}

	/// <summary>
	/// Whether a scene is an Oblivion world the terrain streamer runs (it builds the navmesh around loaded cells). Cheap
	/// enough to call every frame: the answer is kept per scene.
	/// </summary>
	public static bool IsOblivionWorld( Scene scene ) => scene is not null && scene.IsValid() && FindWorldRoot( scene ) is not null;

	/// <summary>Gives each spawned Oblivion creature its brain: hidden and unsaved, as mount component types don't survive saving.</summary>
	static void AttachCreatureBrains( Scene scene )
	{
		foreach ( var creature in scene.FindAllWithTag( OblivionCreatureNpc.Tag ) )
		{
			// children inherit the tag: only the prefab root (the one carrying the agent) gets a brain
			if ( !creature.IsValid() || creature.Components.Get<NavMeshAgent>() is null || creature.GetComponent<OblivionCreatureNpc>( true ) is not null ) continue;
			try { AddHidden<OblivionCreatureNpc>( creature ); }
			catch ( Exception e ) { Sandbox.Internal.GlobalGameNamespace.Log.Warning( $"Oblivion: creature brain for '{creature.Name}': {e.Message}" ); }
		}
	}

	/// <summary>Oblivion creatures and characters spawned with no sequence playing loop their idle, as the game's actors do.</summary>
	static void StartIdles( Scene scene )
	{
		foreach ( var renderer in scene.GetAllComponents<SkinnedModelRenderer>() )
		{
			var path = renderer.Model?.ResourcePath;
			// only the NPC menu's animated actors: the spawn list's are ragdolls without animations
			if ( path is null || !path.Contains( "oblivion", StringComparison.OrdinalIgnoreCase ) || !path.Contains( "/animated/", StringComparison.OrdinalIgnoreCase ) )
				continue;
			if ( !string.IsNullOrEmpty( renderer.Sequence.Name ) )
				continue;
			renderer.UseAnimGraph = false;
			renderer.Sequence.Name = "idle";
			renderer.Sequence.Looping = true;
		}
	}

	/// <summary>
	/// Every live scene. The public Scene.All doesn't include loaded game scenes, so this reads the engine's own list
	/// (Scene._all, as the Halo mount does) and adds the active scene and Scene.All in case the internal name changes.
	/// </summary>
	static List<Scene> LiveScenes()
	{
		var result = new List<Scene>();
		try
		{
			const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
			var all = typeof( Scene ).GetProperty( "_all", flags )?.GetValue( null ) ?? typeof( Scene ).GetField( "_all", flags )?.GetValue( null );
			if ( all is System.Collections.IEnumerable list )
				result.AddRange( list.OfType<Scene>() );
		}
		catch ( Exception )
		{
		}

		if ( Game.ActiveScene is { } active )
			result.Add( active );
		result.AddRange( Scene.All );
		return result.Where( s => s is not null ).Distinct().ToList();
	}

	/// <summary>
	/// The Oblivion world root of a scene: by tag, else by its name (<c>EditorId FormID</c>) anywhere in the tree. Kept per
	/// scene once found; while none is, the tag is looked for at most twice a second and the name walk (every object in
	/// the scene) runs once per scene, on the first watcher scan.
	/// </summary>
	static GameObject FindWorldRoot( Scene scene )
	{
		var info = Info( scene );
		if ( info.WorldRoot is { } root && root.IsValid() && root.Scene == scene )
			return root;
		info.WorldRoot = null;
		double now = RealTime.Now;
		if ( now - info.LookedAt < 0.5 && (info.NameWalked || !info.Scanned) )
			return null;
		info.LookedAt = now;
		root = scene.FindAllWithTag( WorldTag ).FirstOrDefault();
		if ( root is null && !info.NameWalked && info.Scanned )
		{
			info.NameWalked = true;
			root = scene.GetAllObjects( false ).FirstOrDefault( o => o.Name.StartsWith( "Tamriel ", StringComparison.Ordinal ) );
		}
		info.WorldRoot = root;
		return root;
	}

	/// <summary>
	/// Adds a hidden, unsaved, unnetworked component. Creating it as if deserializing keeps the game's type library, which
	/// doesn't know mount types, from looking it up.
	/// </summary>
	internal static T AddHidden<T>( GameObject go ) where T : Component, new()
	{
		var deserializing = (go.Flags & GameObjectFlags.Deserializing) != 0;
		go.Flags |= GameObjectFlags.Deserializing;
		T component;
		try
		{
			component = go.Components.Create<T>( false );
		}
		finally
		{
			if ( !deserializing )
				go.Flags &= ~GameObjectFlags.Deserializing;
		}

		component.Flags |= ComponentFlags.Hidden | ComponentFlags.NotSaved | ComponentFlags.NotNetworked;
		component.Enabled = true;
		return component;
	}
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Oblivion.Formats.World;
using Sandbox;

namespace Sandbox.Mounting.Oblivion;

/// <summary>
/// Runs the "Oblivion sky" setting in the active scene: while it's on, the map's own sky box, sun, ambient light and fog are
/// switched off and Oblivion's stand in (Tamriel's climate and weather, the sun's light, flat ambient and the weather's
/// fog, as the Tamriel scene has them), for the hour <see cref="OblivionSettings.Hour"/> asks for. The lights and fog
/// follow the hour every frame; the sky's cube map is rebaked in the background whenever the hour has moved a game minute.
/// With the day-night cycle on, the hour runs at the game's TimeScale.
/// <para>Added at run time by <see cref="StreamerWatcher"/>, hidden and unsaved, as mount component types don't survive saving.</para>
/// </summary>
public sealed class OblivionSkyController : Component, Sandbox.Internal.IUpdateSubscriber
{
	public const string ObjectName = "oblivion sky settings";

	/// <summary>The sky state shown, while the setting is on (for the water's glint and underwater light).</summary>
	internal static SkyState LiveState { get; private set; }

	/// <summary>The scene the setting was last reset to its map default for.</summary>
	static readonly WeakReference<Scene> _defaultsFor = new( null );

	/// <summary>
	/// The one controller that runs the setting and the clock (there is one per live scene): the active scene's, or while
	/// the mount can't see the active scene, the first to claim it. The others wait.
	/// </summary>
	static OblivionSkyController _owner;

	/// <summary>Whether the setting is on and its first sky not baked yet (comparison shots wait for it).</summary>
	internal static bool Baking => _owner is { _active: true, _cube: null } owner && owner.IsValid();

	/// <summary>Forgets the statics, as the mount shuts down.</summary>
	internal static void ResetStatics()
	{
		LiveState = null;
		_owner = null;
		_defaultsFor.SetTarget( null );
	}

	bool _active;
	readonly List<Component> _disabled = new();
	/// <summary>The map's own sky boxes, showing the setting's sky instead, with the material each had.</summary>
	readonly List<(SkyBox2D Box, Material Material)> _boxes = new();
	bool _shownLogged;
	GameObject _sun, _ambient, _sky, _fog;
	Material _material;
	Texture _cube, _oldCube;
	Task<byte[]> _bake;
	float _bakeHour = float.NaN, _stateHour = float.NaN;
	int _bakeDays = -1, _stateDays = -1;
	int _bakeSize, _shownSize;
	RealTimeSince _sinceBake;
	RealTimeSince _sinceGlint;
	Weather _weather;
	Climate _climate;

	/// <summary>How far apart two hours are around the clock.</summary>
	static float HourDistance( float a, float b )
	{
		float d = MathF.Abs( a - b ) % 24;
		return MathF.Min( d, 24 - d );
	}

	protected override void OnUpdate()
	{
		var mount = OblivionMount.Current;
		// only the game's current scene (Game.ActiveScene can be empty from the mount: then any scene it was added to)
		if ( mount is null || Scene is null || !Scene.IsValid() )
			return;
		if ( Game.ActiveScene is { } active && active.IsValid() )
		{
			if ( !ReferenceEquals( Scene, active ) )
				return;
			_owner = this;
		}
		else if ( _owner is null || !_owner.IsValid() || !_owner.Active )
			_owner = this;
		else if ( _owner != this )
			return;

		// A new map: the sky setting goes back to that map's default
		if ( !_defaultsFor.TryGetTarget( out var primed ) || !ReferenceEquals( primed, Scene ) )
		{
			_defaultsFor.SetTarget( Scene );
			OblivionSettings.SkyEnabled = StreamerWatcher.IsOblivionWorld( Scene );
		}
		if ( OblivionSettings.DaysPassed < 0 )
			OblivionSettings.DaysPassed = OblivionSky.InitialDaysPassed( mount );

		// The clock, as Calendar::Update runs it
		float hour = float.IsFinite( OblivionSettings.Hour ) ? Math.Clamp( OblivionSettings.Hour, 0, 24 ) : OblivionSky.Hour;
		if ( OblivionSettings.DayNightCycle )
		{
			var (next, days) = GameClock.Advance( hour, OblivionSettings.DaysPassed, Time.Delta, OblivionSettings.TimeScale );
			hour = next;
			OblivionSettings.DaysPassed = days;
		}
		if ( hour != OblivionSettings.Hour )
			OblivionSettings.Hour = hour;

		if ( !OblivionSettings.SkyEnabled )
		{
			if ( _active ) Deactivate( mount );
			return;
		}
		if ( !_active && !Activate( mount ) )
			return;

		int daysPassed = OblivionSettings.DaysPassed;
		if ( HourDistance( hour, _stateHour ) > 1e-4f || daysPassed != _stateDays )
		{
			_stateHour = hour;
			_stateDays = daysPassed;
			var state = SkyState.At( _weather, _climate, hour, daysPassed, OblivionActors.Settings );
			LiveState = state;
			if ( _sun.Components.Get<DirectionalLight>() is { } light ) OblivionSky.ApplySun( light, state, _weather );
			if ( _ambient.Components.Get<AmbientLight>() is { } ambient ) ambient.Color = OblivionSky.AmbientOf( state );
			if ( _fog.Components.Get<Fog>() is { } fog ) OblivionSky.ApplyFog( fog, state );
			if ( _sinceGlint > 0.25f )
			{
				_sinceGlint = 0;
				mount.UpdateWaterGlint( state );
			}
		}

		// A finished bake: its cube goes on the sky (textures are made here, on the main thread)
		if ( _bake is { IsCompleted: true } done )
		{
			_bake = null;
			if ( done.IsCompletedSuccessfully && done.Result is { } data )
			{
				_shownSize = _bakeSize;
				ShowCube( data );
			}
			else if ( done.Exception is { } error )
				OblivionLog.Error( "couldn't bake the sky", error );
		}

		// Another bake once the hour has moved a game minute (two real seconds at 30×), one at a time
		// (smaller faces while the cycle runs; full size again once it stops)
		int size = OblivionSettings.DayNightCycle ? OblivionSky.MovingCubeSize : OblivionSky.CubeSize;
		if ( _bake is null && _sinceBake > 0.25f && (HourDistance( hour, _bakeHour ) >= 1f / 60 || daysPassed != _bakeDays || float.IsNaN( _bakeHour ) || size > _shownSize) )
		{
			_bakeSize = size;
			_sinceBake = 0;
			_bakeHour = hour;
			_bakeDays = daysPassed;
			var weather = _weather;
			var climate = _climate;
			var state = SkyState.At( weather, climate, hour, daysPassed, OblivionActors.Settings );
			_bake = mount.RunWorker( _ => OblivionSky.Bake( mount, weather, climate, state, size ) );
		}
	}

	void ShowCube( byte[] data )
	{
		_oldCube?.Dispose(); // the cube before last: the material moved off it a bake ago
		_oldCube = _cube;
		_cube = OblivionSky.CreateCube( data, $"oblivion/sky_settings_{(int)(_bakeHour * 60)}", _shownSize );
		if ( _material is null )
			_material = OblivionSky.CreateMaterial( $"oblivion_sky_settings_{GetHashCode():x}", _cube );
		else
			OblivionSky.SetCube( _material, _cube );

		// The first bake: the map's own sky boxes show it (their materials kept to give back); a map without one gets ours
		if ( _boxes.Count == 0 )
		{
			foreach ( var box in Scene.GetAllComponents<SkyBox2D>() )
				if ( box.IsValid() && box.Enabled && !box.GameObject.IsDescendant( GameObject ) )
					_boxes.Add( (box, box.SkyMaterial) );
			if ( _boxes.Count == 0 && _sky.Components.Get<SkyBox2D>( true ) is { } own )
			{
				own.Enabled = true;
				_boxes.Add( (own, null) );
			}
		}
		foreach ( var (box, _) in _boxes )
			if ( box.IsValid() ) box.SkyMaterial = _material;
		if ( !_shownLogged )
		{
			_shownLogged = true;
			OblivionLog.Info( $"sky setting: its sky shown on {_boxes.Count} sky box(es) ({string.Join( ", ", _boxes.Select( b => b.Box.GameObject.Name ) )})" );
		}
	}

	bool Activate( OblivionMount mount )
	{
		// Tamriel's climate and weather on every map (in the Tamriel map, its world's)
		_climate = OblivionSky.ClimateOf( mount, WorldSpace.TamrielFormId );
		_weather = OblivionSky.WeatherOf( mount, _climate );
		if ( _climate is null || _weather is null )
		{
			OblivionLog.Info( "no climate or weather for the sky setting; it stays off" );
			OblivionSettings.SkyEnabled = false;
			return false;
		}

		// The map's lights and fog go now; its sky box once the first bake is ready, so there's never no sky
		DisableMapComponents<DirectionalLight>();
		DisableMapComponents<AmbientLight>();
		DisableMapComponents<Fog>();
#pragma warning disable CS0618 // obsolete, but maps may still have them
		DisableMapComponents<GradientFog>();
		DisableMapComponents<CubemapFog>();
#pragma warning restore CS0618

		_sun = Child( "oblivion sun" );
		_sun.AddComponent<DirectionalLight>().Shadows = true;
		_ambient = Child( "oblivion ambient" );
		_ambient.AddComponent<AmbientLight>();
		_sky = Child( "oblivion sky" );
		var box = _sky.AddComponent<SkyBox2D>( false );
		box.SkyIndirectLighting = true;
		box.Tint = Color.White;
		_fog = Child( "oblivion fog" );
		var volume = _fog.AddComponent<PostProcessVolume>();
		volume.SceneVolume = new Sandbox.Volumes.SceneVolume { Type = Sandbox.Volumes.SceneVolume.VolumeTypes.Infinite };
		volume.Priority = 0;
		_fog.AddComponent<Fog>();

		_active = true;
		_stateHour = _bakeHour = float.NaN;
		_stateDays = _bakeDays = -1;
		_shownSize = 0;
		_sinceGlint = 1;
		_sinceBake = 1;
		OblivionLog.Info( $"sky setting on in '{Scene.Name}' ({_weather.EditorId}, {_climate.EditorId}), {_disabled.Count} map components switched off" );
		return true;
	}

	GameObject Child( string name )
	{
		var go = new GameObject( GameObject, true, name );
		go.Flags |= GameObjectFlags.Hidden | GameObjectFlags.NotSaved | GameObjectFlags.NotNetworked;
		return go;
	}

	/// <summary>Switches off the map's enabled components of a kind (not this one's, nor a water body's underwater fog), remembering them.</summary>
	void DisableMapComponents<T>() where T : Component
	{
		foreach ( var component in Scene.GetAllComponents<T>().ToList() )
		{
			if ( !component.IsValid() || !component.Enabled || component.GameObject.IsDescendant( GameObject ) || component.GameObject == GameObject )
				continue;
			if ( component is Fog && component.GameObject.Components.GetInAncestorsOrSelf<WaterBody>() is not null )
				continue;
			component.Enabled = false;
			_disabled.Add( component );
		}
	}

	void Deactivate( OblivionMount mount )
	{
		_active = false;
		foreach ( var (box, material) in _boxes )
			if ( box.IsValid() && material is not null ) box.SkyMaterial = material;
		_boxes.Clear();
		_shownLogged = false;
		foreach ( var go in new[] { _sun, _ambient, _sky, _fog } )
			if ( go.IsValid() ) go.Destroy();
		_sun = _ambient = _sky = _fog = null;
		foreach ( var component in _disabled )
			if ( component.IsValid() ) component.Enabled = true;
		_disabled.Clear();
		// the shared state is the owner's (another scene's controller going doesn't touch it)
		if ( _owner == this || _owner is null || !_owner.IsValid() )
		{
			LiveState = null;
			// the water's glint back to the scene's own sky
			if ( mount is not null && OblivionSky.StateOf( mount, WorldSpace.TamrielFormId ) is { } own )
				mount.UpdateWaterGlint( own );
		}
		OblivionLog.Info( "sky setting off; the map's own sky is back" );
	}

	protected override void OnDisabled()
	{
		if ( _active ) Deactivate( OblivionMount.Current );
	}

	protected override void OnDestroy()
	{
		if ( _active ) Deactivate( OblivionMount.Current );
		if ( _owner == this ) _owner = null;
		_oldCube?.Dispose();
		_cube?.Dispose();
		_oldCube = _cube = null;
		_material = null;
	}
}

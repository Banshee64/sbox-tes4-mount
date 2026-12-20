using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Oblivion.Formats.World;
using Sandbox;

namespace Sandbox.Mounting.Oblivion;

/// <summary>
/// The world's sounds around the listener, run by the terrain streamer (main thread):
/// <list type="bullet">
/// <item>Region sounds (AudioManager::UpdateAudio's region pass over PlayerCharacter::CurrentRegionSoundList, which
/// PlayerCharacter::SetParentCell fills from the regions over the focus cell that hold the focus point): every half second,
/// each sound whose weather flags and hours allow either starts once as a 2D loop faded in over 5 s (looping 2D sounds),
/// or rolls its chance and plays once, 2D or somewhere 700-1200 units off the player and 256 above (one-shots). Looping
/// 3D region sounds are skipped, as the game skips them.</item>
/// <item>The weather's sounds (Sky::ActivateWeatherSounds, Sky::UpdateSound, SkySound::Play): every non-thunder sound
/// of the current weather loops (precipitation too, bPrecipitation being on), thunder rolls Random() % (frequency ×
/// thunder sounds) every 30 ms while it isn't playing. All 2D (GetSoundHandle's type 0x21).</item>
/// <item>Placed sound sources (TES::AttachModel, AudioManager::SpawnSoundReference): a sound marker, an activator's
/// looping sound, a light's sound or a door's loop sound, at the reference, heard to the sound's maximum distance.</item>
/// </list>
/// Looping sounds out of their hours (TESGameSound::CanPlayNow) fade out over 5 s and back in (AudioManager::FadeOver,
/// linear on PC); every sound carries its record's static attenuation.
/// </summary>
sealed class WorldSounds
{
	const float FadeSeconds = 5f;           // FadeOver( id, …, 5000 )
	const float RegionInterval = 0.5f;      // iLastRegionUpdate: more than 500 ms
	const float ThunderInterval = 0.03f;    // SkySound::SetNextCheck( now + 30 )

	/// <summary>A looping sound with the game's fades.</summary>
	sealed class Loop
	{
		public SoundRecord Sound;
		public SoundHandle Handle;
		public Vector3 Position;
		public bool Flat;
		public uint WeatherFlags;
		public float Fade;
		public int Direction;          // +1 fading in, -1 fading out
		public bool RemoveWhenSilent;  // a region sound its regions no longer have

		public bool Playing => Handle.IsValid() && !Handle.IsStopped;

		public bool CanPlayNow( Weather weather, float hour ) =>
			(WeatherFlags == 0 || weather is null || (weather.Classification & (byte)WeatherFlags) != 0) && Sound.PlaysAt( hour );

		public void Start( float fade )
		{
			Handle = OblivionSounds.Start( Sound, Position, null, 0, 0, loop: true, flat: Flat );
			Fade = fade;
			Apply();
		}

		public void Stop()
		{
			if ( Handle.IsValid() ) Handle.Stop( 0.05f );
			Handle = default;
			Direction = 0;
		}

		public void Step( float dt )
		{
			if ( Direction == 0 ) return;
			Fade = Math.Clamp( Fade + Direction * dt / FadeSeconds, 0, 1 );
			if ( Direction > 0 && Fade >= 1 ) Direction = 0;
			if ( Direction < 0 && Fade <= 0 ) Stop();
			Apply();
		}

		public void Apply()
		{
			if ( Handle.IsValid() ) Handle.Volume = Sound.StaticGain * Fade;
		}
	}

	sealed class Placed
	{
		public PlacedReference Reference;
		public SoundSource Source;
		public Loop Loop;              // a looping sound
		public SoundHandle OneShot;
	}

	readonly OblivionMount _mount;
	readonly uint _worldFormId;
	readonly WorldCells _cells;
	readonly Random _random = new();
	Task<Dictionary<uint, Region>> _regionsTask;
	Dictionary<uint, Region> _regions;

	(int X, int Y)? _regionCell;
	List<RegionSound> _regionSounds = new();
	readonly Dictionary<uint, Loop> _regionLoops = new();
	readonly List<uint> _silent = new();
	float _sinceRegion;

	Weather _weather;
	readonly List<(WeatherSound Entry, Loop Loop)> _weatherLoops = new();
	readonly List<(WeatherSound Entry, SoundRecord Sound, SoundHandle Handle)> _thunder = new();
	float _sinceThunder;

	readonly Dictionary<(int X, int Y), List<Placed>> _placed = new();

	public WorldSounds( OblivionMount mount, uint worldFormId, WorldCells cells )
	{
		_mount = mount;
		_worldFormId = worldFormId;
		_cells = cells;
		var plugin = mount.Master;
		var sounds = OblivionActors.Sounds;
		_regionsTask = mount.RunWorker( _ => Regions.Read( plugin, sounds ) );
	}

	static float Hour => float.IsFinite( OblivionSettings.Hour ) ? Math.Clamp( OblivionSettings.Hour, 0, 24 ) : OblivionSky.Hour;

	/// <summary>One frame: <paramref name="focus"/> is the player (or camera), <paramref name="listener"/> the camera.</summary>
	public void Update( Vector3 focus, Vector3 listener, float dt )
	{
		float hour = Hour;
		UpdateWeather( hour, dt );
		UpdateRegions( focus, hour, dt );
		UpdatePlaced( listener, hour, dt );
	}

	/// <summary>The weather shown: the sky's (Tamriel's climate's most likely weather, as <see cref="OblivionSkyController"/> picks it).</summary>
	Weather CurrentWeather() => OblivionSky.WeatherOf( _mount, OblivionSky.ClimateOf( _mount, _worldFormId ) );

	float _sinceWeatherCheck = float.MaxValue;
	float _sinceWeatherRestart = float.MaxValue;

	void UpdateWeather( float hour, float dt )
	{
		_sinceWeatherCheck += dt;
		var weather = _weather;
		if ( _sinceWeatherCheck > 1 )
		{
			_sinceWeatherCheck = 0;
			weather = CurrentWeather();
		}
		if ( !ReferenceEquals( weather, _weather ) )
		{
			StopWeather();
			_weather = weather;
			_sinceWeatherRestart = float.MaxValue; // the new weather's loops start now
			// Sky::ActivateWeatherSounds: every sound of the weather, precipitation only with bPrecipitation (on by default)
			foreach ( var entry in weather?.Sounds ?? [] )
			{
				if ( !OblivionActors.Sounds.TryGetValue( entry.Sound, out var sound ) ) continue;
				if ( entry.Type == WeatherSoundType.Thunder ) _thunder.Add( (entry, sound, default) );
				else _weatherLoops.Add( (entry, new Loop { Sound = sound, Flat = true }) );
			}
			if ( weather is not null )
				OblivionLog.Info( $"weather sounds for {weather.EditorId}: {string.Join( ", ", _weatherLoops.Select( w => $"{w.Entry.Type} {w.Loop.Sound.EditorId}" ).Concat( _thunder.Select( t => $"Thunder {t.Sound.EditorId}" ) ) )}" );
		}

		// Sky::UpdateSound with the weather settled (fCurrentWeatherPct 1): the loops at full volume, restarted when lost
		// (SkySound::Play, at most once a second)
		_sinceWeatherRestart += dt;
		if ( _sinceWeatherRestart >= 1 )
		{
			bool restarted = false;
			foreach ( var (_, loop) in _weatherLoops )
			{
				if ( loop.Playing ) continue;
				loop.Start( 1 );
				restarted = true;
			}
			if ( restarted ) _sinceWeatherRestart = 0;
		}

		// thunder: one roll per sound every 30 ms while it isn't playing; volume 1 once past the weather's thunder fade-in
		_sinceThunder += dt;
		if ( _thunder.Count == 0 || _sinceThunder < ThunderInterval ) return;
		_sinceThunder = 0;
		int odds = Math.Max( 1, weather.ThunderFrequency * _thunder.Count );
		for ( int i = 0; i < _thunder.Count; i++ )
		{
			var (entry, sound, handle) = _thunder[i];
			if ( handle.IsValid() && !handle.IsStopped ) continue;
			if ( _random.Next( 32768 ) % odds != 0 ) continue;
			var played = OblivionSounds.Start( sound, Vector3.Zero, null, sound.StaticGain, 0, loop: false, flat: true );
			_thunder[i] = (entry, sound, played);
		}
	}

	void StopWeather()
	{
		foreach ( var (_, loop) in _weatherLoops ) loop.Stop();
		foreach ( var (_, _, handle) in _thunder ) if ( handle.IsValid() ) handle.Stop( 0.05f );
		_weatherLoops.Clear();
		_thunder.Clear();
	}

	void UpdateRegions( Vector3 focus, float hour, float dt )
	{
		foreach ( var loop in _regionLoops.Values ) loop.Step( dt );
		_silent.Clear();
		foreach ( var (id, loop) in _regionLoops )
			if ( loop.RemoveWhenSilent && !loop.Playing ) _silent.Add( id );
		foreach ( var id in _silent )
			_regionLoops.Remove( id );

		if ( _regions is null )
		{
			if ( _regionsTask is not { IsCompleted: true } done ) return;
			_regionsTask = null;
			_regions = done.IsCompletedSuccessfully ? done.Result : new();
			if ( done.Exception is { } e ) OblivionLog.Error( "couldn't read the regions", e );
		}

		// PlayerCharacter::SetParentCell: a new cell gathers the sounds of the regions over it that hold the point
		var gamePoint = focus / OblivionUnits.Scale;
		var cell = OblivionUnits.CellAt( focus );
		if ( _regionCell != cell )
		{
			_regionCell = cell;
			var found = new List<Region>();
			_regionSounds = _cells.TryGet( cell.X, cell.Y, out var entry )
				? Regions.SoundsAt( _regions, entry.Regions, _worldFormId, gamePoint.x, gamePoint.y, found )
				: new List<RegionSound>();
			if ( OblivionLog.DebugEnabled )
				OblivionLog.Debug( $"cell {cell.X},{cell.Y} region sounds: {_regionSounds.Count} from {(found.Count == 0 ? "no region" : string.Join( ", ", found.Select( r => r.EditorId ) ))}" );
		}

		_sinceRegion += dt;
		if ( _sinceRegion <= RegionInterval ) return;
		_sinceRegion = 0;
		var weather = _weather;

		// AudioManager::UpdateAudio: a looping region sound its regions no longer have fades out
		foreach ( var (id, loop) in _regionLoops )
		{
			if ( loop.RemoveWhenSilent || _regionSounds.Any( s => s.Sound == id ) ) continue;
			loop.RemoveWhenSilent = true;
			if ( loop.Playing ) loop.Direction = -1; else loop.Stop();
		}

		foreach ( var rs in _regionSounds )
		{
			if ( !OblivionActors.Sounds.TryGetValue( rs.Sound, out var sound ) ) continue;
			if ( !rs.PlaysIn( weather ) || !sound.PlaysAt( hour ) ) continue;
			if ( sound.Is2D && sound.Loops )
			{
				// started once (by its form ID), 2D, faded in
				if ( _regionLoops.TryGetValue( rs.Sound, out var existing ) && !existing.RemoveWhenSilent && existing.Playing ) continue;
				existing?.Stop();
				var loop = new Loop { Sound = sound, Flat = true, WeatherFlags = rs.Flags & 0xFFFF, Direction = 1 };
				loop.Start( 0 );
				_regionLoops[rs.Sound] = loop;
				continue;
			}
			if ( sound.Loops ) continue;
			if ( !(_random.Next( 32768 ) / 32767.0 < rs.ChancePerUpdate) ) continue;
			if ( sound.Is2D )
			{
				OblivionSounds.Start( sound, Vector3.Zero, null, sound.StaticGain, 0, loop: false, flat: true );
				continue;
			}
			// somewhere around the player, above the head: ±700 plus up to 500 on x and y, 256 up (game units)
			float x = (_random.Next( 2 ) == 0 ? 700 : -700) + (float)(_random.Next( 32768 ) / 32767.0 * 500.0) + gamePoint.x;
			float y = (float)(_random.Next( 32768 ) / 32767.0 * 500.0) + (_random.Next( 2 ) == 0 ? 700 : -700) + gamePoint.y;
			float z = gamePoint.z + 256;
			OblivionSounds.Start( sound, new Vector3( x, y, z ) * OblivionUnits.Scale, null, sound.StaticGain, 0, loop: false, flat: false );
		}

		// the generic pass: a looping sound out of its hours or weather fades out; back in them, in
		foreach ( var loop in _regionLoops.Values )
		{
			if ( loop.RemoveWhenSilent || loop.Direction != 0 ) continue;
			bool can = loop.CanPlayNow( weather, hour );
			if ( loop.Playing && !can ) loop.Direction = -1;
		}
	}

	/// <summary>A cell's references with sounds, once its objects are placed (main thread).</summary>
	public void AttachCell( (int X, int Y) key, List<(PlacedReference Reference, SoundSource Source, SoundRecord Sound)> sounds )
	{
		DetachCell( key );
		if ( sounds is null || sounds.Count == 0 ) return;
		var list = new List<Placed>();
		int loops = 0;
		foreach ( var (reference, source, sound) in sounds )
		{
			var placed = new Placed { Reference = reference, Source = source };
			var position = OblivionUnits.ToSbox( reference.Position );
			if ( sound.Loops )
			{
				placed.Loop = new Loop { Sound = sound, Position = position, Flat = sound.Is2D, Fade = 1 };
				loops++;
			}
			else
			{
				// a one-shot sound marker plays once as its cell attaches (TES::AttachModel); heard only within its distance
				placed.OneShot = OblivionSounds.Start( sound, position, null, sound.StaticGain, 0, loop: false, flat: sound.Is2D );
			}
			list.Add( placed );
		}
		_placed[key] = list;
		if ( !OblivionLog.DebugEnabled ) return;
		var kinds = sounds.GroupBy( s => s.Source.Kind ).Select( g => $"{g.Count()} {g.Key.ToString().ToLowerInvariant()}" );
		OblivionLog.Debug( $"cell {key.X},{key.Y}: {sounds.Count} sound sources ({string.Join( ", ", kinds )}; {loops} looping): {string.Join( ", ", sounds.Select( s => s.Sound.EditorId ).Distinct().Take( 6 ) )}" );
	}

	/// <summary>Stops a cell's sounds as it unloads.</summary>
	public void DetachCell( (int X, int Y) key )
	{
		if ( !_placed.Remove( key, out var list ) ) return;
		foreach ( var placed in list )
		{
			placed.Loop?.Stop();
			if ( placed.OneShot.IsValid() ) placed.OneShot.Stop( 0.05f );
		}
	}

	/// <summary>
	/// Placed loops: playing while the listener is within the sound's maximum distance (the game silences a 3D sound beyond
	/// it) and its hours allow, fading over 5 s as the hours change.
	/// </summary>
	void UpdatePlaced( Vector3 listener, float hour, float dt )
	{
		foreach ( var list in _placed.Values )
		{
			foreach ( var placed in list )
			{
				if ( placed.Loop is not { } loop ) continue;
				loop.Step( dt );
				bool inRange = loop.Flat || listener.Distance( loop.Position ) <= loop.Sound.MaxDistance * OblivionUnits.Scale;
				bool can = loop.CanPlayNow( _weather, hour );
				if ( !inRange )
				{
					if ( loop.Handle.IsValid() ) loop.Stop();
					loop.Fade = can ? 1 : 0;
					continue;
				}
				if ( !loop.Playing )
				{
					if ( can ) { loop.Start( loop.Fade ); if ( loop.Fade < 1 ) loop.Direction = 1; }
					else loop.Fade = 0;
					continue;
				}
				if ( loop.Direction == 0 && !can && loop.Fade > 0 ) loop.Direction = -1;
				else if ( loop.Direction == 0 && can && loop.Fade < 1 ) loop.Direction = 1;
			}
		}
	}

	public void Destroy()
	{
		StopWeather();
		foreach ( var loop in _regionLoops.Values ) loop.Stop();
		_regionLoops.Clear();
		foreach ( var key in _placed.Keys.ToList() ) DetachCell( key );
	}
}

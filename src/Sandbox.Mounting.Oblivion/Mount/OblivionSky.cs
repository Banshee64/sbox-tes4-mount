using System;
using System.Collections.Generic;
using System.Linq;
using Oblivion.Formats.Sky;
using Oblivion.Formats.World;
using Sandbox;

namespace Sandbox.Mounting.Oblivion;

/// <summary>
/// Oblivion's sky over a worldspace: the sky the game draws (atmosphere.nif, stars.nif, the sun, the moons and clouds.nif
/// coloured by the weather) baked into the cube map the engine's sky draws and reflects, and the weather's light: Sunlight
/// for the sun, Ambient as a flat ambient light (the game has no sky lighting), and its fog.
/// <para>The Tamriel scene is built with the sky at <see cref="Hour"/>; <see cref="OblivionSkyController"/> rebakes it for
/// the hour the Oblivion settings ask for, on any map.</para>
/// </summary>
internal static class OblivionSky
{
	/// <summary>The hour the Tamriel scene is built at, 0-24 (the GameHour global); the settings' time of day starts here too.</summary>
	public const float Hour = 12f;
	/// <summary>The baked sky's faces: about a screen texel per texel at the usual field of view (a bake takes a fraction of a second).</summary>
	public const int CubeSize = 1024;

	public const string SkyObjectName = "sky";

	/// <summary>The climate a worldspace has: its CNAM, else its parent's, else DefaultClimate (Sky::SetCurrentClimate).</summary>
	public static Climate ClimateOf( OblivionMount mount, uint worldFormId )
	{
		var world = mount.Worlds.FirstOrDefault( w => w.FormId == worldFormId );
		for ( int depth = 0; world is not null && depth < 4; depth++ )
		{
			if ( world.ClimateFormId != 0 && mount.Climates.TryGetValue( world.ClimateFormId, out var own ) )
				return own;
			world = mount.Worlds.FirstOrDefault( w => w.FormId == world.ParentFormId );
		}
		return mount.Climates.GetValueOrDefault( WorldSpace.DefaultClimateFormId );
	}

	/// <summary>
	/// The weather shown: the climate's likeliest. (In game a region's weather list overrides the climate's and the
	/// pick is random; Tamriel's climate is Clear only.)
	/// </summary>
	public static Weather WeatherOf( OblivionMount mount, Climate climate )
	{
		var pick = climate?.Weathers.OrderByDescending( w => w.Chance ).FirstOrDefault();
		return pick is { } p && mount.Weathers.TryGetValue( p.Weather, out var weather ) ? weather : null;
	}

	/// <summary>Display value to linear, as a 2.2 power, so products of colours (light by surface) carry over unchanged.</summary>
	static float Linear( float c ) => MathF.Pow( Math.Max( c, 0 ), 2.2f );
	static Color Linear( System.Numerics.Vector3 c, float scale = 1 ) => new( Linear( c.X * scale ), Linear( c.Y * scale ), Linear( c.Z * scale ), 1 );

	/// <summary>The HDR sunlight dimmer (HNAM, which multiplies the sun's diffuse colour), 1.3 when the weather has none.</summary>
	static float Dimmer( Weather weather ) => weather.Hdr[11] > 0 ? weather.Hdr[11] : 1.3f;

	/// <summary>Points the sun along the game's directional light, in the weather's Sunlight times the HDR dimmer.</summary>
	public static void ApplySun( DirectionalLight light, SkyState state, Weather weather )
	{
		var d = state.SunlightDirection;
		light.WorldRotation = Rotation.LookAt( new Vector3( d.X, d.Y, d.Z ) );
		light.LightColor = Linear( state.Color( WeatherColorType.Sunlight ), Dimmer( weather ) );
		light.SkyColor = Color.Black; // the game's only ambient is the weather's Ambient colour
	}

	/// <summary>Flat ambient, the weather's Ambient colour (in place of the sky's image-based diffuse light).</summary>
	public static Color AmbientOf( SkyState state ) => Linear( state.Color( WeatherColorType.Ambient ) );

	/// <summary>
	/// Fog, as Sky::UpdateFog sets it: the weather's Fog colour, linear from its FNAM near to far (day and night by the
	/// day basis), by distance from the camera. The game gives every shader but the sky's its BSFogProperty, so the
	/// engine's fog must leave the sky alone: SkyAffect, 1 by default, fogs the sky as if at the far plane.
	/// </summary>
	public static void ApplyFog( Fog fog, SkyState state )
	{
		fog.FogEnabled = true;
		fog.DistanceEnabled = true;
		fog.HeightEnabled = false;
		fog.Mode = Sandbox.Rendering.FogMode.Distance;
		fog.DistanceMetric = Sandbox.Rendering.FogDistanceMetric.Radial;
		fog.StartDistance = state.FogNear * OblivionUnits.Scale;
		fog.DistanceRange = new Vector2( state.FogNear, state.FogFar ) * OblivionUnits.Scale;
		fog.FalloffExponent = 1;
		fog.MaximumOpacity = 1;
		fog.SkyAffect = 0;
		fog.ColorSource = FogColorSource.Constant;
		fog.Color = Linear( state.Color( WeatherColorType.Fog ) );
	}

	/// <summary>Sets the sun and ambient light of the scene being built to the weather's at <see cref="Hour"/>.</summary>
	public static void BuildLights( OblivionMount mount, uint worldFormId )
	{
		var climate = ClimateOf( mount, worldFormId );
		var weather = WeatherOf( mount, climate );
		if ( climate is null || weather is null )
		{
			OblivionLog.Info( "no climate or weather for the sky; lights left at defaults" );
			return;
		}
		var state = SkyState.At( weather, climate, Hour, InitialDaysPassed( mount ), OblivionActors.Settings );

		var sun = new GameObject( true, "sun" );
		var light = sun.AddComponent<DirectionalLight>();
		ApplySun( light, state, weather );
		light.Shadows = true;

		var ambient = new GameObject( true, "ambient" );
		ambient.AddComponent<AmbientLight>().Color = AmbientOf( state );

		// The sky itself: its material is made in code, which the scene file drops, so the streamer gives it the baked sky
		var sky = new GameObject( true, SkyObjectName );
		sky.Tags.Add( TerrainCells.SkyTag );
		var box = sky.AddComponent<SkyBox2D>();
		box.SkyIndirectLighting = true; // the environment the water and shiny surfaces reflect
		box.Tint = Color.White;

		var fogObject = new GameObject( true, "fog" );
		var volume = fogObject.AddComponent<PostProcessVolume>();
		volume.SceneVolume = new Sandbox.Volumes.SceneVolume { Type = Sandbox.Volumes.SceneVolume.VolumeTypes.Infinite };
		volume.Priority = 0;
		ApplyFog( fogObject.AddComponent<Fog>(), state );
		Sandbox.Internal.GlobalGameNamespace.Log.Info( $"Oblivion: fog {state.Color( WeatherColorType.Fog ) * 255} from {state.FogNear} to {state.FogFar} game units" );

		Sandbox.Internal.GlobalGameNamespace.Log.Info( $"Oblivion: {weather.EditorId} sky at {Hour:0.##}h ({climate.EditorId}): sunlight {state.Color( WeatherColorType.Sunlight ) * 255} ×{Dimmer( weather )}, ambient {state.Color( WeatherColorType.Ambient ) * 255}, light along {state.SunlightDirection}" );
	}

	/// <summary>GameDaysPassed at the start of a game: Oblivion.esm's GLOB 0x39 (1).</summary>
	public static int InitialDaysPassed( OblivionMount mount ) =>
		mount.Globals.TryGetValue( Globals.GameDaysPassedFormId, out var g ) && g.Value >= 0 ? (int)g.Value : 1;

	/// <summary>
	/// The sky state the scene shows, for the colours other parts of the world take from the weather (water glint and
	/// underwater light): the settings' live sky when it's on, else the Tamriel scene's own at <see cref="Hour"/>.
	/// </summary>
	public static SkyState StateOf( OblivionMount mount, uint worldFormId )
	{
		if ( OblivionSkyController.LiveState is { } live )
			return live;
		var climate = ClimateOf( mount, worldFormId );
		var weather = WeatherOf( mount, climate );
		return climate is null || weather is null ? null : SkyState.At( weather, climate, Hour, InitialDaysPassed( mount ), OblivionActors.Settings );
	}

	static Material _material;
	static SkyAssets _assets;
	static readonly object _lock = new();

	/// <summary>The sky's models and textures, read once from the mount's archives.</summary>
	public static SkyAssets Assets( OblivionMount mount )
	{
		lock ( _lock )
			return _assets ??= new SkyAssets( path => mount.Archives?.Read( path ) );
	}

	static System.Threading.Tasks.Task<byte[]> _bake;
	static (Weather Weather, Climate Climate) _bakeFor;
	static System.Diagnostics.Stopwatch _bakeWatch;
	static bool _bakeFailed;

	/// <summary>
	/// Gives a scene's sky box the baked Oblivion sky at <see cref="Hour"/> (main thread). The sky is baked once, on a
	/// worker: until it is ready this starts or checks the bake and returns false, so the caller asks again next frame.
	/// </summary>
	public static bool ApplySky( OblivionMount mount, SkyBox2D box, uint worldFormId )
	{
		Material material;
		lock ( _lock )
		{
			if ( _material is null && !_bakeFailed )
			{
				if ( _bake is null )
				{
					var climate = ClimateOf( mount, worldFormId );
					var weather = WeatherOf( mount, climate );
					if ( climate is null || weather is null )
					{
						_bakeFailed = true;
						return true; // nothing to bake: the box keeps what it has
					}
					var state = SkyState.At( weather, climate, Hour, InitialDaysPassed( mount ), OblivionActors.Settings );
					_bakeFor = (weather, climate);
					_bakeWatch = System.Diagnostics.Stopwatch.StartNew();
					_bake = mount.RunWorker( _ => Bake( mount, weather, climate, state ) );
				}
				if ( !_bake.IsCompleted )
					return false;
				var done = _bake;
				_bake = null;
				if ( done.IsCompletedSuccessfully )
				{
					_material = CreateMaterial( "oblivion_sky", CreateCube( done.Result, "oblivion/sky" ) );
					OblivionLog.Info( $"baked the {_bakeFor.Weather.EditorId} sky at {Hour:0.##}h ({CubeSize}² faces) in {_bakeWatch.ElapsedMilliseconds} ms" );
				}
				else
				{
					_bakeFailed = true;
					if ( done.Exception is { } e ) OblivionLog.Error( "couldn't bake the sky", e );
				}
			}
			material = _material;
		}
		if ( material is not null )
		{
			box.SkyMaterial = material;
			box.SkyIndirectLighting = true;
		}
		return true;
	}

	public static void Release()
	{
		lock ( _lock )
		{
			_material = null;
			_assets = null;
			_bake = null;
			_bakeFailed = false;
		}
	}

	/// <summary>Draws the sky for a state into cube-map face data (RGBA16F, linear), on any thread.</summary>
	public static byte[] Bake( OblivionMount mount, Weather weather, Climate climate, SkyState state, int size = CubeSize )
	{
		var faces = SkyRenderer.Render( Assets( mount ).InputFor( weather, climate, state ), size );
		var data = new byte[6 * size * size * 8];
		System.Threading.Tasks.Parallel.For( 0, 6, f =>
		{
			var halves = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ushort>( data.AsSpan() );
			var face = faces[f];
			for ( int p = 0; p < size * size; p++ )
			{
				int o = (f * size * size + p) * 4;
				halves[o] = BitConverter.HalfToUInt16Bits( (Half)Linear( face[p * 3] ) );
				halves[o + 1] = BitConverter.HalfToUInt16Bits( (Half)Linear( face[p * 3 + 1] ) );
				halves[o + 2] = BitConverter.HalfToUInt16Bits( (Half)Linear( face[p * 3 + 2] ) );
				halves[o + 3] = BitConverter.HalfToUInt16Bits( (Half)1f );
			}
		} );
		return data;
	}

	/// <summary>A cube texture from <see cref="Bake"/>'s data (main thread).</summary>
	public static Texture CreateCube( byte[] data, string name, int size = CubeSize ) =>
		Texture.CreateCube( size, size, ImageFormat.RGBA16161616F )
			.WithName( name )
			.WithMips( 1 )
			.WithData( data )
			.WithStaticUsage()
			.Finish();

	/// <summary>A sky material drawing a cube texture (main thread).</summary>
	public static Material CreateMaterial( string name, Texture cube )
	{
		var material = Material.Create( name, "shaders/sky.shader", true );
		SetCube( material, cube );
		return material;
	}

	public static void SetCube( Material material, Texture cube )
	{
		material.Set( "g_tSkyTexture", cube );
		material.Set( "SkyTexture", cube );
	}
}

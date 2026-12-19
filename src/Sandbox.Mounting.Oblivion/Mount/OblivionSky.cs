using System;
using System.Collections.Generic;
using System.Linq;
using Oblivion.Formats.Nif;
using Oblivion.Formats.Sky;
using Oblivion.Formats.Textures;
using Oblivion.Formats.World;
using Sandbox;

namespace Sandbox.Mounting.Oblivion;

/// <summary>
/// Oblivion's sky over a worldspace, at a fixed hour and weather for now: the sky the game draws (atmosphere.nif and
/// clouds.nif coloured by the weather, the climate's sun) baked into the cube map the engine's sky draws and reflects,
/// and the weather's light: Sunlight for the sun, Ambient as a flat ambient light (the game has no sky lighting).
/// </summary>
internal static class OblivionSky
{
	/// <summary>The hour the sky is shown at, 0-24 (the GameHour global).</summary>
	public const float Hour = 12f;
	public const int CubeSize = 512;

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

	/// <summary>Sets the sun and ambient light of the scene being built to the weather's at <see cref="Hour"/>.</summary>
	public static void BuildLights( OblivionMount mount, uint worldFormId )
	{
		var climate = ClimateOf( mount, worldFormId );
		var weather = WeatherOf( mount, climate );
		if ( climate is null || weather is null )
		{
			Sandbox.Internal.GlobalGameNamespace.Log.Warning( "Oblivion: no climate or weather for the sky; lights left at defaults" );
			return;
		}
		var state = SkyState.At( weather, climate, Hour );

		// The sun: the weather's Sunlight, times the HDR sunlight dimmer (HNAM, which multiplies the sun's diffuse
		// colour), along the direction the game's directional light points
		var sun = new GameObject( true, "sun" );
		var d = state.SunlightDirection;
		sun.WorldRotation = Rotation.LookAt( new Vector3( d.X, d.Y, d.Z ) );
		var light = sun.AddComponent<DirectionalLight>();
		float dimmer = weather.Hdr[11] > 0 ? weather.Hdr[11] : 1.3f;
		light.LightColor = Linear( state.Color( WeatherColorType.Sunlight ), dimmer );
		light.SkyColor = Color.Black; // the game's only ambient is the weather's Ambient colour, below
		light.Shadows = true;

		// Ambient: flat, the weather's Ambient colour (alpha 1: in place of the sky's image-based diffuse light)
		var ambient = new GameObject( true, "ambient" );
		ambient.AddComponent<AmbientLight>().Color = Linear( state.Color( WeatherColorType.Ambient ) );

		// The sky itself: its material is made in code, which the scene file drops, so the streamer gives it the baked sky
		var sky = new GameObject( true, SkyObjectName );
		sky.Tags.Add( TerrainCells.SkyTag );
		var box = sky.AddComponent<SkyBox2D>();
		box.SkyIndirectLighting = true; // the environment the water and shiny surfaces reflect
		box.Tint = Color.White;

		// Fog, as Sky::UpdateFog sets it: the weather's Fog colour, linear from its FNAM near to far (day and night by the
		// day basis), by distance from the camera. The game gives every shader but the sky's its BSFogProperty, so the
		// engine's fog must leave the sky alone: SkyAffect, 1 by default, fogs the sky as if at the far plane.
		var fogObject = new GameObject( true, "fog" );
		var volume = fogObject.AddComponent<PostProcessVolume>();
		volume.SceneVolume = new Sandbox.Volumes.SceneVolume { Type = Sandbox.Volumes.SceneVolume.VolumeTypes.Infinite };
		volume.Priority = 0;
		var fog = fogObject.AddComponent<Fog>();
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
		Sandbox.Internal.GlobalGameNamespace.Log.Info( $"Oblivion: fog {state.Color( WeatherColorType.Fog ) * 255} from {state.FogNear} to {state.FogFar} game units" );

		Sandbox.Internal.GlobalGameNamespace.Log.Info( $"Oblivion: {weather.EditorId} sky at {Hour:0.##}h ({climate.EditorId}): sunlight {state.Color( WeatherColorType.Sunlight ) * 255} ×{dimmer}, ambient {state.Color( WeatherColorType.Ambient ) * 255}, light along {d}" );
	}

	/// <summary>The sky state the scene shows (for the colours other parts of the world take from the weather).</summary>
	public static SkyState StateOf( OblivionMount mount, uint worldFormId )
	{
		var climate = ClimateOf( mount, worldFormId );
		var weather = WeatherOf( mount, climate );
		return climate is null || weather is null ? null : SkyState.At( weather, climate, Hour );
	}

	static Material _material;
	static readonly object _lock = new();

	/// <summary>Gives a scene's sky box the baked Oblivion sky (created once; main thread).</summary>
	public static void ApplySky( OblivionMount mount, SkyBox2D box, uint worldFormId )
	{
		lock ( _lock )
			_material ??= CreateSkyMaterial( mount, worldFormId );
		if ( _material is not null )
		{
			box.SkyMaterial = _material;
			box.SkyIndirectLighting = true;
		}
	}

	public static void Release()
	{
		lock ( _lock ) _material = null;
	}

	static Material CreateSkyMaterial( OblivionMount mount, uint worldFormId )
	{
		var climate = ClimateOf( mount, worldFormId );
		var weather = WeatherOf( mount, climate );
		if ( climate is null || weather is null )
			return null;
		var watch = System.Diagnostics.Stopwatch.StartNew();
		var state = SkyState.At( weather, climate, Hour );

		NifFile Nif( string path ) => mount.Archives.Read( path ) is { } bytes ? NifFile.Read( bytes ) : null;
		SkyImage Image( string texture )
		{
			var path = Weather.TexturePath( texture );
			if ( path is null || mount.Archives.Read( path ) is not { } bytes ) return null;
			var dds = DdsFile.Read( bytes, path );
			return new SkyImage( dds.Width, dds.Height, DxtDecoder.DecodeTopLevel( dds ) );
		}

		var input = new SkyRenderer.Input
		{
			State = state,
			Atmosphere = Nif( "meshes/sky/atmosphere.nif" )?.Blocks.OfType<NifGeometryData>().FirstOrDefault(),
			Sun = Image( climate.SunTexture ),
			SunGlare = Image( climate.SunGlareTexture ),
			// The sun's alpha: the weather's DATA sun glare (fully in at midday)
			SunAlpha = weather.SunGlare / 255f,
			SunGlareAlpha = weather.SunGlare / 255f,
			Brightness = weather.Hdr[8] > 0 ? weather.Hdr[8] : 1.1f,
		};
		if ( Nif( "meshes/sky/clouds.nif" ) is { } clouds )
		{
			var layers = clouds.Geometry.ToList();
			string[] textures = [weather.CloudTextureUpper, weather.CloudTextureLower];
			WeatherColorType[] colors = [WeatherColorType.CloudsUpper, WeatherColorType.CloudsLower];
			for ( int i = 0; i < Math.Min( 2, layers.Count ); i++ )
				if ( clouds.Get<NifGeometryData>( layers[i].DataRef ) is { } mesh && Image( textures[i] ) is { } image )
					input.Clouds.Add( new SkyCloudLayer( mesh, image, state.Color( colors[i] ) ) );
		}

		var faces = SkyRenderer.Render( input, CubeSize );
		var data = new byte[6 * CubeSize * CubeSize * 8];
		var halves = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ushort>( data );
		for ( int f = 0; f < 6; f++ )
		{
			var face = faces[f];
			for ( int p = 0; p < CubeSize * CubeSize; p++ )
			{
				int o = (f * CubeSize * CubeSize + p) * 4;
				halves[o] = BitConverter.HalfToUInt16Bits( (Half)Linear( face[p * 3] ) );
				halves[o + 1] = BitConverter.HalfToUInt16Bits( (Half)Linear( face[p * 3 + 1] ) );
				halves[o + 2] = BitConverter.HalfToUInt16Bits( (Half)Linear( face[p * 3 + 2] ) );
				halves[o + 3] = BitConverter.HalfToUInt16Bits( (Half)1f );
			}
		}

		var cube = Texture.CreateCube( CubeSize, CubeSize, ImageFormat.RGBA16161616F )
			.WithName( "oblivion/sky" )
			.WithMips( 1 )
			.WithData( data )
			.WithStaticUsage()
			.Finish();
		var material = Material.Create( "oblivion_sky", "shaders/sky.shader", true );
		material.Set( "g_tSkyTexture", cube );
		material.Set( "SkyTexture", cube );
		Sandbox.Internal.GlobalGameNamespace.Log.Info( $"Oblivion: baked the {weather.EditorId} sky at {Hour:0.##}h ({CubeSize}² faces, {input.Clouds.Count} cloud layers) in {watch.ElapsedMilliseconds} ms" );
		return material;
	}
}

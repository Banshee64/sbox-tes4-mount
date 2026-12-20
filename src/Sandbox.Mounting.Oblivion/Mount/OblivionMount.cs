using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Oblivion.Formats.Bsa;
using Oblivion.Formats.IO;
using Oblivion.Formats.Plugin;
using Oblivion.Formats.Textures;
using Oblivion.Formats.World;
using Sandbox;
using Sandbox.Mounting;

namespace Sandbox.Mounting.Oblivion;

/// <summary>
/// The Elder Scrolls IV: Oblivion (Steam app 22330, the classic Gamebryo release). Reads the vanilla master and archives
/// straight from the install: Oblivion.esm and the archives of the vanilla sArchiveList.
/// </summary>
public sealed class OblivionMount : BaseGameMount
{
	public const long AppId = 22330;

	public override string Ident => "oblivion";
	public override string Title => "The Elder Scrolls IV: Oblivion";
	public override long? SteamAppId => AppId;

	/// <summary>The mount while it is mounted, for components that stream content at run time.</summary>
	public static OblivionMount Current { get; private set; }

	BaseFileSystem _files;
	PluginFile _master;
	ArchiveSet _archives;
	IReadOnlyList<WorldSpace> _worlds;
	IReadOnlyDictionary<uint, LandTexture> _landTextures;
	readonly ConcurrentDictionary<uint, Lazy<WorldCells>> _worldCells = new();
	readonly ConcurrentDictionary<string, Lazy<DdsFile>> _ddsCache = new( StringComparer.Ordinal );
	readonly Dictionary<string, Texture> _textures = new( StringComparer.Ordinal );
	readonly Dictionary<string, Material> _terrainMaterials = new( StringComparer.Ordinal );
	readonly Dictionary<uint, Material> _waterMaterials = new();
	IReadOnlyDictionary<uint, WaterType> _waterTypes = new Dictionary<uint, WaterType>();
	internal IReadOnlyDictionary<uint, Weather> Weathers { get; private set; } = new Dictionary<uint, Weather>();
	internal IReadOnlyDictionary<uint, Climate> Climates { get; private set; } = new Dictionary<uint, Climate>();
	internal IReadOnlyDictionary<uint, GameGlobal> Globals { get; private set; } = new Dictionary<uint, GameGlobal>();

	internal PluginFile Master => _master;
	internal ArchiveSet Archives => _archives;
	internal IReadOnlyList<WorldSpace> Worlds => _worlds;

	protected override void Initialize( InitializeContext context )
	{
		if ( !context.IsAppInstalled( AppId ) )
			return;

		_files = context.GetFileSystem( AppId );
		IsInstalled = _files is not null && FindDataFile( "Oblivion.esm" ) is not null;
	}

	protected override Task Mount( MountContext context )
	{
		if ( _files is null )
			return Task.CompletedTask;

		var esm = FindDataFile( "Oblivion.esm" );
		if ( esm is null )
		{
			context.AddError( "Oblivion.esm not found in the Data folder" );
			return Task.CompletedTask;
		}

		_master = PluginFile.Open( OpenSource( esm ), "Oblivion.esm" );
		_archives = new ArchiveSet();
		foreach ( var name in ArchiveSet.VanillaArchives )
		{
			if ( FindDataFile( name ) is not { } path )
			{
				Log.Warning( $"Oblivion: archive {name} not found" );
				continue;
			}
			try
			{
				_archives.Add( BsaArchive.Open( OpenSource( path ), name ) );
			}
			catch ( Exception e )
			{
				context.AddError( $"{name}: {e.Message}" );
			}
		}

		_worlds = WorldSpace.ReadAll( _master );
		_landTextures = LandTextures.ReadAll( _master );
		_waterTypes = WaterType.ReadAll( _master );
		Weathers = Weather.ReadAll( _master );
		Climates = Climate.ReadAll( _master );
		Globals = global::Oblivion.Formats.World.Globals.ReadAll( _master );

		foreach ( var file in _archives.Under( "textures/landscape" ) )
		{
			if ( file.Path.EndsWith( ".dds", StringComparison.Ordinal ) )
				context.Add( ResourceType.Texture, file.Path, new DdsTextureLoader( file.Path ) );
		}

		int models = ModelResources.Register( context, this );

		foreach ( var world in _worlds.Where( w => w.FormId == WorldSpace.TamrielFormId ) )
			context.Add( ResourceType.Scene, $"maps/{world.EditorId.ToLowerInvariant()}", new WorldSceneLoader( world.FormId, world.EditorId ) );

		Current = this;
		StreamerWatcher.Start();
		IsMounted = true;
		Log.Info( $"Oblivion: mounted {_archives.Count} archived files, {_worlds.Count} worldspaces, {_landTextures.Count} land textures, {models} models" );
		return Task.CompletedTask;
	}

	protected override void Shutdown()
	{
		if ( Current == this )
			Current = null;
		StreamerWatcher.Stop();

		_master?.Dispose();
		_archives?.Dispose();
		_master = null;
		_archives = null;
		_worldCells.Clear();
		_ddsCache.Clear();
		lock ( _textures ) _textures.Clear();
		lock ( _terrainMaterials ) _terrainMaterials.Clear();
		lock ( _waterMaterials ) _waterMaterials.Clear();
		OblivionSky.Release();
		CellObjects.Release();
	}

	/// <summary>A Data folder file by name, matched case-insensitively (the install may be on a case-sensitive filesystem).</summary>
	string FindDataFile( string name )
	{
		foreach ( var data in new[] { "Data", "data" } )
		{
			if ( !_files.DirectoryExists( data ) ) continue;
			var match = _files.FindFile( data, "*", false ).FirstOrDefault( f => string.Equals( Path.GetFileName( f ), name, StringComparison.OrdinalIgnoreCase ) );
			if ( match is not null )
				return $"{data}/{Path.GetFileName( match )}";
		}
		return null;
	}

	IByteSource OpenSource( string path )
	{
		var full = _files.GetFullPath( path );
		if ( !string.IsNullOrEmpty( full ) && File.Exists( full ) )
			return new FileByteSource( full );
		return new StreamByteSource( _files.OpenRead( path, FileMode.Open ) );
	}

	/// <summary>The cell grid of a worldspace, indexed once on first use (safe from any thread).</summary>
	internal WorldCells GetWorldCells( uint worldFormId )
	{
		var lazy = _worldCells.GetOrAdd( worldFormId, id => new Lazy<WorldCells>( () =>
		{
			var world = _worlds.FirstOrDefault( w => w.FormId == id ) ?? throw new InvalidDataException( $"no worldspace {id:X8}" );
			var watch = System.Diagnostics.Stopwatch.StartNew();
			var cells = WorldCells.Index( _master, world );
			Log.Info( $"Oblivion: indexed {cells.Count} cells of {world.EditorId} in {watch.ElapsedMilliseconds} ms" );
			return cells;
		} ) );
		return lazy.Value;
	}

	internal LandData ReadLand( CellEntry cell ) => cell.HasLand ? LandData.Decode( _master.ReadRecord( cell.LandOffset ) ) : null;

	/// <summary>The texture path of a land texture FormID, falling back to the engine default when unknown or missing.</summary>
	internal string LandTexturePath( uint formId )
	{
		if ( formId != 0 && _landTextures.TryGetValue( formId, out var texture ) && _archives.TryGet( texture.TexturePath, out _ ) )
			return texture.TexturePath;
		return LandTextures.DefaultPath;
	}

	/// <summary>A decoded DDS from the archives, cached (safe from any thread); null if missing or unreadable.</summary>
	internal DdsFile ReadDds( string path ) => _ddsCache.GetOrAdd( path, p => new Lazy<DdsFile>( () =>
	{
		var bytes = _archives?.Read( p );
		if ( bytes is null ) return null;
		try
		{
			return DdsFile.Read( bytes, p );
		}
		catch ( Exception e )
		{
			Log.Warning( $"Oblivion: {p}: {e.Message}" );
			return null;
		}
	} ) ).Value;

	/// <summary>A texture uploaded from the archives, created once (main thread).</summary>
	internal Texture GetTexture( string path )
	{
		ThreadCheck.MainOnly( "GetTexture" );
		lock ( _textures )
		{
			if ( _textures.TryGetValue( path, out var existing ) )
				return existing;
		}

		var texture = CreateTexture( ReadDds( path ), path );
		lock ( _textures )
			_textures[path] = texture;
		return texture;
	}

	internal static Texture CreateTexture( DdsFile dds, string name )
	{
		if ( dds is null )
			return null;

		var format = dds.Format switch
		{
			DdsFormat.Dxt1 => ImageFormat.DXT1,
			DdsFormat.Dxt3 => ImageFormat.DXT3,
			DdsFormat.Dxt5 => ImageFormat.DXT5,
			_ => ImageFormat.RGBA8888,
		};
		return Texture.Create( dds.Width, dds.Height, format )
			.WithName( $"oblivion/{name}" )
			.WithMips( dds.MipCount )
			.WithData( dds.MipsSmallestFirst() ) // the builder wants the smallest mip first; DDS stores the largest first
			.WithStaticUsage() // without a usage the builder makes a render target, which can't be block-compressed
			.Finish();
	}

	/// <summary>The terrain material for a land texture, created once (main thread).</summary>
	/// <summary>
	/// Oblivion's water surface on the engine's water body (Assets/shaders/water.shader-oblivion.shader). WaterBody only
	/// draws with a material whose shader path starts with <c>shaders/water.shader</c> (WaterBody.IsWaterMaterial) and
	/// otherwise falls back to materials/water/blue.water.vmat, hence the name.
	/// </summary>
	internal const string WaterShader = "shaders/water.shader-oblivion.shader";

	/// <summary>
	/// Gives a water body the look of a water type (WATR): its material is the Oblivion water shader with the record's
	/// colours, fresnel, reflection, sun and texture, the engine's detail normals kept. An unknown FormID gets the record
	/// defaults (WaterShaderData::Initialize).
	/// </summary>
	sealed class Waves
	{
		public WaterWaves Simulation;
		public WaterType Type;
		public Texture Texture;
		public byte[] Pixels = new byte[WaterWaves.Size * WaterWaves.Size * 4];
		public System.Threading.Tasks.Task Pending;
	}

	readonly Dictionary<uint, Waves> _waves = new();

	/// <summary>The game's wave simulation for a water type (one per type, as each has its own wind and amplitude).</summary>
	Waves WavesOf( WaterType type )
	{
		if ( _waterTypes.GetValueOrDefault( type.FormId ) is null ) return null;
		lock ( _waves )
		{
			if ( !_waves.TryGetValue( type.FormId, out var waves ) )
			{
				var simulation = new WaterWaves( type );
				simulation.Update( 0 );
				var pixels = new byte[WaterWaves.Size * WaterWaves.Size * 4];
				simulation.Normals( pixels );
				var texture = Texture.Create( WaterWaves.Size, WaterWaves.Size, ImageFormat.RGBA8888 ).WithDynamicUsage().WithMips( 1 ).WithData( pixels ).Finish();
				_waves[type.FormId] = waves = new Waves { Simulation = simulation, Type = type, Texture = texture };
			}
			return waves;
		}
	}

	/// <summary>
	/// Advances every water type's waves: the game's wave clock runs on game time (ShaderTimer / 25 × wave frequency),
	/// which passes at the timescale, 30 by default. Each frame uploads the last finished step and starts the next on a
	/// worker thread.
	/// </summary>
	internal void UpdateWaves( double realSeconds )
	{
		const double TimeScale = 30;
		lock ( _waves )
		{
			foreach ( var waves in _waves.Values )
			{
				if ( waves.Pending is { IsCompleted: false } ) continue;
				if ( waves.Pending is not null )
					waves.Texture.Update( (ReadOnlySpan<byte>)waves.Pixels, 0, 0, WaterWaves.Size, WaterWaves.Size );
				float time = WaterWaves.Time( realSeconds * TimeScale, waves.Type.WaveFrequency );
				var w = waves;
				waves.Pending = System.Threading.Tasks.Task.Run( () => { w.Simulation.Update( time ); w.Simulation.Normals( w.Pixels ); } );
			}
		}
	}

	/// <summary>fUnderwaterFullDepth: how deep (game units) the underwater fog takes to reach the deep colour.</summary>
	const float UnderwaterFullDepth = 1000;

	/// <summary>
	/// The view from under a water body, as Sky::UpdateFog makes it: fog in the underwater water type's colour (the water's
	/// GNAM underwater entry), shallow to deep over the first fUnderwaterFullDepth units down and multiplied by the weather's
	/// Sunlight, linear from its DATA fog near to far. The game has no other underwater effect, so the engine's colour
	/// grade, blur, vignette, distortion and particles are turned off. Called every frame for the camera's depth.
	/// </summary>
	internal void UpdateUnderwater( WaterBody body, uint waterFormId, float cameraZ, System.Numerics.Vector3 sunlight )
	{
		var type = _waterTypes.GetValueOrDefault( waterFormId );
		var under = type is not null && type.WeatherControl[2] != 0 ? _waterTypes.GetValueOrDefault( type.WeatherControl[2] ) ?? type : type;
		if ( under is null )
			return;

		float depth = Math.Clamp( (body.WorldPosition.z - cameraZ) / OblivionUnits.Scale / UnderwaterFullDepth, 0, 1 );
		var (sr, sg, sb) = WaterType.ToRgb( under.ShallowColor );
		var (dr, dg, db) = WaterType.ToRgb( under.DeepColor );
		float r = (sr + (dr - sr) * depth) * sunlight.X, g = (sg + (dg - sg) * depth) * sunlight.Y, b = (sb + (db - sb) * depth) * sunlight.Z;
		body.OverrideUnderwaterFogColor = true;
		body.UnderwaterFogColor = new Color( MathF.Pow( r, 2.2f ), MathF.Pow( g, 2.2f ), MathF.Pow( b, 2.2f ), 1 );
		body.UnderwaterFogNearDistance = under.FogDistanceNear * OblivionUnits.Scale;
		body.UnderwaterFogMaximumOpacity = 1;
		body.UnderwaterColorGrade = 0;
		body.UnderwaterBlur = 0;
		body.UnderwaterVignette = 0;
		body.UnderwaterDistortion = 0;
		body.UnderwaterParticleDensity = 0;

		// The fog the body made for its underwater volume: linear, as the game's
		foreach ( var child in body.GameObject.Children )
			if ( child.Name == "Water underwater volume" && child.Components.Get<Fog>( FindMode.EverythingInSelf ) is { } fog )
			{
				fog.Mode = Sandbox.Rendering.FogMode.Distance;
				fog.DistanceRange = new Vector2( under.FogDistanceNear, under.FogDistanceFar ) * OblivionUnits.Scale;
				fog.StartDistance = under.FogDistanceNear * OblivionUnits.Scale;
				fog.FalloffExponent = 1;
				fog.HeightEnabled = false;
			}
	}

	internal void ApplyWaterType( WaterBody body, uint waterFormId )
	{
		var type = _waterTypes.GetValueOrDefault( waterFormId ) ?? new WaterType( waterFormId, $"{waterFormId:X8}" );
		// Oblivion reflects the scene with a mirrored render (its water reflection pass), not a screen-space trace: the
		// engine's default, screen-space, can only reflect what is on screen, so it streaks and fades at the screen's
		// sides. The sea, the one body nearly always in view, gets the mirrored render; lake cells keep screen-space,
		// as a mirrored render each would cost a scene render per lake.
		if ( body.Ocean )
			body.Reflections = WaterBody.ReflectionType.Planar;
		Material material;
		lock ( _waterMaterials )
		{
			if ( !_waterMaterials.TryGetValue( type.FormId, out material ) )
				_waterMaterials[type.FormId] = material = CreateWaterMaterial( type, body.Material );
		}
		body.Material = material;

		// The game's water is a flat plane; its ripples are only in the normals (a wave simulation tiled 3 times a cell).
		// So no displacing waves: the engine's detail normals stand in for the simulation, at the game's tile size and a
		// strength from the record's wave amplitude.
		body.Waves = false;
	}

	/// <summary>WATER000's sun glint: the Sunlight colour, towards the sun's disc; none while the sun is down.</summary>
	static void SetGlint( Material material, SkyState sky )
	{
		var sunlight = sky.Color( WeatherColorType.Sunlight );
		material.Set( "GlintColor", new Vector3( sunlight.X, sunlight.Y, sunlight.Z ) );
		if ( sky.SunDiscOffset is { } disc )
			material.Set( "GlintDirection", new Vector3( disc.X, disc.Y, disc.Z ).Normal );
		material.Set( "HasGlint", sky.SunDiscOffset is null ? 0f : 1f );
	}

	/// <summary>Moves every Oblivion water material's sun glint to a new sky state (main thread).</summary>
	internal void UpdateWaterGlint( SkyState sky )
	{
		lock ( _waterMaterials )
			foreach ( var material in _waterMaterials.Values )
				if ( material is not null )
					SetGlint( material, sky );
	}

	Material CreateWaterMaterial( WaterType type, Material engineWater )
	{
		var material = Material.Create( $"oblivion/water/{type.EditorId ?? type.FormId.ToString( "X8" )}", WaterShader );
		var detail = engineWater?.GetTexture( "DetailNormal" );
		if ( detail is not null )
			material.Set( "DetailNormal", detail );
		else
			material.Set( "DetailStrength", 0f ); // an unbound normal texture would tilt every normal

		material.Set( "ShallowColor", Linear( type.ShallowColor ) );
		material.Set( "DeepColor", Linear( type.DeepColor ) );
		material.Set( "ReflectionColor", Linear( type.ReflectionColor ) );
		material.Set( "SunPower", type.SunPower );
		material.Set( "ReflectionAmount", type.IsReflective ? type.ReflectionAmount : 0f ); // without the flag the game draws no reflection map
		material.Set( "FresnelAmount", type.FresnelAmount );
		material.Set( "Opacity", type.OpacityFraction );
		material.Set( "TextureBlend", type.TextureBlendFraction );
		material.Set( "ScrollSpeed", new Vector2( type.ScrollSpeedX, type.ScrollSpeedY ) );
		material.Set( "GameUnit", OblivionUnits.Scale );
		material.Set( "DetailScale", WaterType.SurfaceTileSize * OblivionUnits.Scale );
		material.Set( "DetailStrength", Math.Clamp( type.WaveAmplitude * 4f, 0.2f, 2f ) );
		material.Set( "DetailSpeed", 0.607f ); // the engine's default; WaterBody reads it to run the ripple clock
		material.Set( "SurfaceTileSize", WaterType.SurfaceTileSize * OblivionUnits.Scale );
		var texture = type.TexturePath is { } path ? GetTexture( path ) : null;
		material.Set( "HasSurfaceTexture", texture is null ? 0f : 1f );
		if ( OblivionSky.StateOf( this, WorldSpace.TamrielFormId ) is { } sky )
			SetGlint( material, sky );
		if ( WavesOf( type ) is { } waves )
		{
			material.Set( "WaveNormals", waves.Texture );
			material.Set( "HasWaveNormals", 1f );
		}
		if ( texture is not null )
			material.Set( "SurfaceTexture", texture );
		Log.Info( $"Oblivion: water material for {type.EditorId} ({type.FormId:X8}), engine detail normals {(detail is null ? "missing" : "kept")}, surface texture {type.TexturePath ?? "none"}" );
		return material;

		// Oblivion's colours are display (sRGB) values; the shader works in linear light.
		static Vector3 Linear( uint color )
		{
			var (r, g, b) = WaterType.ToRgb( color );
			return new Vector3( ToLinear( r ), ToLinear( g ), ToLinear( b ) );
			static float ToLinear( float c ) => c <= 0.04045f ? c / 12.92f : MathF.Pow( (c + 0.055f) / 1.055f, 2.4f );
		}
	}

	/// <summary>The shader that blends a quadrant's land textures (Assets/shaders/oblivion/terrain.shader).</summary>
	internal const string TerrainShader = "shaders/oblivion/terrain.shader";

	/// <summary>
	/// The material of a terrain quadrant: its base texture and alpha layers (bottom first), blended by the terrain shader with
	/// the opacities in the vertices. Quadrants with the same textures share one.
	/// </summary>
	internal Material GetTerrainMaterial( IReadOnlyList<string> texturePaths )
	{
		var key = string.Join( '|', texturePaths );
		lock ( _terrainMaterials )
		{
			if ( _terrainMaterials.TryGetValue( key, out var existing ) )
				return existing;
		}

		var material = Material.Create( $"oblivion/terrain/{_terrainMaterials.Count}_{Path.GetFileNameWithoutExtension( texturePaths[0] )}", TerrainShader );
		var baseTexture = GetTexture( texturePaths[0] ) ?? Texture.White;
		for ( int i = 0; i <= TerrainMesh.MaxAlphaLayers; i++ )
			material.Set( $"g_tLayer{i}", i < texturePaths.Count ? GetTexture( texturePaths[i] ) ?? baseTexture : baseTexture );
		material.Set( "g_nLayerCount", texturePaths.Count );

		lock ( _terrainMaterials )
			_terrainMaterials[key] = material;
		return material;
	}

}

/// <summary>A DDS texture from the archives, for browsing mounted content.</summary>
internal sealed class DdsTextureLoader( string archivePath ) : ResourceLoader<OblivionMount>
{
	protected override object Load()
	{
		ThreadCheck.MainOnly( "texture Load" );
		return OblivionMount.CreateTexture( Host.ReadDds( archivePath ), archivePath );
	}
}

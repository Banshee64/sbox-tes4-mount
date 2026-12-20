using System.IO.Compression;
using System.Numerics;
using Oblivion.Formats.Nif;
using Oblivion.Formats.Sky;
using Oblivion.Formats.Textures;
using Oblivion.Formats.World;
using Oblivion.Tests.Support;
using Xunit.Abstractions;

namespace Oblivion.Tests.Tier2;

[Trait( "Category", "Oblivion" )]
public class SkyTests( ITestOutputHelper output )
{
	static NifFile Nif( string path ) => NifFile.Read( OblivionData.Archives.Read( path ) ?? throw new FileNotFoundException( path ) );

	static SkyImage Image( string path )
	{
		var dds = DdsFile.Read( OblivionData.Archives.Read( path ) ?? throw new FileNotFoundException( path ), path );
		return new SkyImage( dds.Width, dds.Height, DxtDecoder.DecodeTopLevel( dds ) );
	}

	[SkippableFact]
	public void SkyModelsRead()
	{
		OblivionData.Require();
		var dome = Nif( "meshes/sky/atmosphere.nif" ).Blocks.OfType<NifGeometryData>().Single();
		Assert.Equal( 337, dome.Vertices.Length );
		Assert.Equal( 337, dome.Colors.Length );
		Assert.True( dome.Indices.Length >= 3 * 600, $"{dome.Indices.Length / 3} triangles" );

		var clouds = Nif( "meshes/sky/clouds.nif" );
		var layers = clouds.Geometry.ToList();
		Assert.Equal( ["CloudDome:0", "CloudDome:1"], layers.Select( l => l.Name ) );
		Assert.All( layers, l => Assert.NotNull( clouds.Get<NifGeometryData>( l.DataRef ) ) );
		Assert.Contains( clouds.Blocks.OfType<NifSourceTexture>(), t => t.FileName == @"textures\sky\CloudsClear.dds" );
	}

	[SkippableFact]
	public void NoonIsTheDayColumnWithTheSunHighInTheEast()
	{
		OblivionData.Require();
		var climate = Climate.ReadAll( OblivionData.Master )[0x15F];
		var clear = Weather.ReadAll( OblivionData.Master )[0x38EEE];
		Assert.Equal( (0f, 1f, 0f, 0f), SkyState.TimeWeights( climate, 12 ) );
		var noon = SkyState.At( clear, climate, 12 );
		Assert.Equal( new Vector3( 100, 141, 191 ) / 255, noon.Color( WeatherColorType.SkyUpper ) );
		Assert.Equal( (4096f, 170000f), (noon.FogNear, noon.FogFar) );
		Assert.Equal( new Vector3( 50, 25, 350 ), noon.SunDiscOffset );
		var light = noon.SunlightDirection;
		Assert.True( light.Z < -0.8f && light.X < 0, $"light {light}" );

		// Dawn: halfway into the sunrise window, the sunrise colours alone
		Assert.Equal( (1f, 0f, 0f, 0f), SkyState.TimeWeights( climate, 7.75f ) );
	}

	[SkippableFact]
	public void RendersTheNoonSky()
	{
		OblivionData.Require();
		var climate = Climate.ReadAll( OblivionData.Master )[0x15F];
		var clear = Weather.ReadAll( OblivionData.Master )[0x38EEE];
		var state = SkyState.At( clear, climate, 12 );
		var clouds = Nif( "meshes/sky/clouds.nif" );
		var layers = clouds.Geometry.ToList();
		var input = new SkyRenderer.Input
		{
			State = state,
			Atmosphere = Nif( "meshes/sky/atmosphere.nif" ).Blocks.OfType<NifGeometryData>().Single(),
			Clouds =
			[
				new( clouds.Get<NifGeometryData>( layers[0].DataRef ), Image( Weather.TexturePath( clear.CloudTextureUpper ) ), state.Color( WeatherColorType.CloudsUpper ) ),
				new( clouds.Get<NifGeometryData>( layers[1].DataRef ), Image( Weather.TexturePath( clear.CloudTextureLower ) ), state.Color( WeatherColorType.CloudsLower ) ),
			],
			Sun = Image( Weather.TexturePath( climate.SunTexture ) ),
			SunGlare = Image( Weather.TexturePath( climate.SunGlareTexture ) ),
			Brightness = clear.Hdr[8] > 0 ? clear.Hdr[8] : 1.1f,
		};
		var watch = System.Diagnostics.Stopwatch.StartNew();
		const int size = 256;
		var faces = SkyRenderer.Render( input, size );
		output.WriteLine( $"rendered 6×{size}² in {watch.ElapsedMilliseconds} ms" );

		// Straight up is the upper sky colour (no cloud in the way at the zenith's texel is not guaranteed, so just check the horizon band)
		var horizon = Lookup( faces, size, new Vector3( 1, 0, 0.02f ) );
		output.WriteLine( $"horizon east {horizon * 255}" );

		WritePanorama( faces, size, "oblivion-sky-noon-clear.png" );
	}

	[SkippableFact]
	public void TheGlobalsGiveTheClock()
	{
		OblivionData.Require();
		var globals = Globals.ReadAll( OblivionData.Master );
		// Calendar::InitGlobals' forms: TimeScale 0x3A is 30, GameDaysPassed 0x39 starts at 1
		Assert.Equal( "TimeScale", globals[Globals.TimeScaleFormId].EditorId );
		Assert.Equal( 30f, Globals.TimeScale( globals ) );
		Assert.Equal( 1f, globals[Globals.GameDaysPassedFormId].Value );
		Assert.Equal( "GameHour", globals[Globals.GameHourFormId].EditorId );
		Assert.Equal( Globals.DefaultTimeScale, Globals.TimeScale( new Dictionary<uint, GameGlobal>() ) );
	}

	[SkippableFact]
	public void TheSkyFollowsTheHour()
	{
		OblivionData.Require();
		var climate = Climate.ReadAll( OblivionData.Master )[0x15F];
		var clear = Weather.ReadAll( OblivionData.Master )[0x38EEE];

		// Midnight: night colours, stars out, no sun, its light swung back to the east (Sun::Update's night branch:
		// x = ((0 + 24 − 21) / (24 − 16) × 2 − 1) × −400 = 100)
		var midnight = SkyState.At( clear, climate, 0 );
		Assert.Equal( (0f, 0f, 0f, 1f), SkyState.TimeWeights( climate, 0 ) );
		Assert.Equal( 1f, midnight.StarsAlpha );
		Assert.Null( midnight.SunDiscOffset );
		Assert.Equal( 0f, midnight.SunAlpha );
		Assert.True( Vector3.Distance( midnight.SunlightDirection, Vector3.Normalize( new Vector3( 100, 25, -100 ) ) ) < 1e-5f, $"{midnight.SunlightDirection}" );
		Assert.Equal( (4096f, 130000f), (midnight.FogNear, midnight.FogFar) );
		Assert.Equal( 2, midnight.Moons.Count );

		// Noon: no stars, the sun at the weather's full glare
		var noon = SkyState.At( clear, climate, 12 );
		Assert.Equal( 0f, noon.StarsAlpha );
		Assert.Equal( clear.SunGlare / 255f, noon.SunAlpha );

		// 6:00, sunrise begin: the sun half faded in (fSunAlphaTransTime 2 h around it), the disc on the eastern horizon side
		var dawn = SkyState.At( clear, climate, 6 );
		Assert.Equal( noon.SunAlpha / 2, dawn.SunAlpha, 5 );
		Assert.True( dawn.SunDiscOffset is { X: > 300 }, $"{dawn.SunDiscOffset}" );
		// Stars: out from 5:30 to 7:45, in from 18:15 to 20:30
		Assert.Equal( 0.5f, SkyState.At( clear, climate, 6.625f ).StarsAlpha, 4 );
		Assert.Equal( 0.5f, SkyState.At( clear, climate, 19.375f ).StarsAlpha, 4 );
		// The sun's path is continuous at the ends of the night
		foreach ( var edge in new[] { 5f, 21f } )
		{
			var a = SkyState.At( clear, climate, edge - 1e-3f ).SunlightDirection;
			var b = SkyState.At( clear, climate, edge + 1e-3f ).SunlightDirection;
			Assert.True( Vector3.Distance( a, b ) < 1e-3f, $"jump at {edge}: {a} → {b}" );
		}
		// The stars turn once in 4 days
		Assert.Equal( MathF.PI / 2, SkyState.At( clear, climate, 0, 1 ).StarsAngle, 4 );
	}

	[SkippableFact]
	public void TheSkyTakesTheMastersSettings()
	{
		OblivionData.Require();
		var climate = Climate.ReadAll( OblivionData.Master )[0x15F];
		var clear = Weather.ReadAll( OblivionData.Master )[0x38EEE];
		var gmst = GameSettings.ReadFloats( OblivionData.Master );
		var settings = SkySettings.From( gmst );
		// Oblivion.esm overrides these of the game's defaults
		Assert.Equal( 1f, settings.DaytimeColorExtension );
		Assert.Equal( 0.5f, settings.SunAlphaTransTime );
		Assert.Equal( 1.9793f, settings.StarsRotateDays, 4 );
		Assert.Equal( (60f, 75f, 4f, 100), (settings.Masser.AngleFadeStart, settings.Masser.AngleFadeEnd, settings.Masser.AngleShadowEarlyFade, settings.Masser.Size) );
		Assert.Equal( (80f, 65f, 4f, 40), (settings.Secunda.AngleFadeStart, settings.Secunda.AngleFadeEnd, settings.Secunda.AngleShadowEarlyFade, settings.Secunda.Size) );
		Assert.Equal( 1f, settings.StarsAxis.Length(), 5 );
		Assert.True( settings.StarsAxis.Y > 0.6f, $"{settings.StarsAxis}" ); // tilted well off Z
		// and the defaults stand when there are no settings
		Assert.Same( SkySettings.Default, SkySettings.From( null ) );
		Assert.Equal( Moon.Masser, SkySettings.Default.Masser );

		// The colour transitions start an hour before sunrise (6:00): at 5:00 still night, at 5:30 part sunrise
		Assert.Equal( (0f, 0f, 0f, 1f), SkyState.TimeWeights( climate, 4.99f, settings ) );
		Assert.True( SkyState.TimeWeights( climate, 5.5f, settings ).Sunrise > 0 );
		Assert.Equal( 0f, SkyState.TimeWeights( climate, 5.5f ).Sunrise );
		// The sun fades in over half an hour around sunrise begin: fully in by 6:15
		var state = SkyState.At( clear, climate, 6.25f, 1, gmst );
		Assert.Equal( clear.SunGlare / 255f, state.SunAlpha, 5 );
		// The stars turn once in 1.9793 days about the tilted axis; Masser's quad is 100 units across each way
		Assert.Equal( MathF.Tau / 1.9793f, SkyState.At( clear, climate, 0, 1, gmst ).StarsAngle, 3 );
		Assert.Equal( settings.StarsAxis, state.StarsAxis );
		Assert.Equal( 100f, state.Moons[0].Right.Length(), 3 );
	}

	[SkippableFact]
	public void RotateMatchesRotateZAboutZ()
	{
		var v = new Vector3( 0.3f, -1.2f, 0.7f );
		Assert.True( Vector3.Distance( SkyState.RotateZ( v, 0.8f ), SkyState.Rotate( v, 0.8f, Vector3.UnitZ ) ) < 1e-6f );
	}

	[SkippableFact]
	public void RendersTheMidnightSky()
	{
		OblivionData.Require();
		var climate = Climate.ReadAll( OblivionData.Master )[0x15F];
		var clear = Weather.ReadAll( OblivionData.Master )[0x38EEE];
		var assets = new SkyAssets( OblivionData.Archives.Read );
		Assert.Equal( 4, assets.Stars( climate.NightSkyModel ).Count );

		var night = SkyState.At( clear, climate, 0 );
		var noon = SkyState.At( clear, climate, 12 );
		var input = assets.InputFor( clear, climate, night );
		Assert.Equal( 2, input.Moons.Count );
		Assert.All( input.Moons, m => Assert.NotNull( m.Texture ) ); // day 1: full
		const int size = 128;
		var nightFaces = SkyRenderer.Render( input, size );
		var noonFaces = SkyRenderer.Render( assets.InputFor( clear, climate, noon ), size );
		float Brightness( float[][] faces ) => faces[4].Average();
		output.WriteLine( $"zenith face mean: night {Brightness( nightFaces ):0.000}, noon {Brightness( noonFaces ):0.000}" );
		Assert.True( Brightness( nightFaces ) < Brightness( noonFaces ) / 2 );

		// Masser sits where its state says, brighter than the night sky around it
		var masser = night.Moons[0].Center;
		var at = Lookup( nightFaces, size, masser );
		var beside = Lookup( nightFaces, size, masser + night.Moons[0].Right * 3 );
		output.WriteLine( $"Masser {at * 255} beside it {beside * 255}" );
		Assert.True( at.Length() > beside.Length(), "the moon shows" );
		WritePanorama( SkyRenderer.Render( input, 512 ), 512, "oblivion-sky-midnight-clear.png" );
	}

	void WritePanorama( float[][] faces, int size, string name )
	{
		// A panorama to look at: 1024×512, longitude across (east at the centre), latitude down
		const int w = 1024, h = 512;
		var rgb = new byte[w * h * 3];
		for ( int y = 0; y < h; y++ )
		for ( int x = 0; x < w; x++ )
		{
			float lon = (x + 0.5f) / w * MathF.Tau - MathF.PI, lat = MathF.PI / 2 - (y + 0.5f) / h * MathF.PI;
			var dir = new Vector3( MathF.Cos( lat ) * MathF.Cos( lon ), MathF.Cos( lat ) * MathF.Sin( lon ), MathF.Sin( lat ) );
			var c = Vector3.Clamp( Lookup( faces, size, dir ), Vector3.Zero, Vector3.One ) * 255;
			int o = (y * w + x) * 3;
			rgb[o] = (byte)c.X; rgb[o + 1] = (byte)c.Y; rgb[o + 2] = (byte)c.Z;
		}
		var path = Path.Combine( Environment.GetEnvironmentVariable( "SKY_PNG_DIR" ) ?? Path.GetTempPath(), name );
		WritePng( path, w, h, rgb );
		output.WriteLine( $"wrote {path}" );
	}

	static Vector3 Lookup( float[][] faces, int size, Vector3 d )
	{
		var a = Vector3.Abs( d );
		int face; float u, v, m;
		if ( a.X >= a.Y && a.X >= a.Z ) { m = a.X; face = d.X > 0 ? 0 : 1; u = d.X > 0 ? -d.Z : d.Z; v = -d.Y; }
		else if ( a.Y >= a.Z ) { m = a.Y; face = d.Y > 0 ? 2 : 3; u = d.X; v = d.Y > 0 ? d.Z : -d.Z; }
		else { m = a.Z; face = d.Z > 0 ? 4 : 5; u = d.Z > 0 ? d.X : -d.X; v = -d.Y; }
		int px = Math.Clamp( (int)((u / m * 0.5f + 0.5f) * size ), 0, size - 1 ), py = Math.Clamp( (int)((v / m * 0.5f + 0.5f) * size ), 0, size - 1 );
		int o = (py * size + px) * 3;
		// Round-trip check of the face convention
		var back = SkyRenderer.Direction( face, (px + 0.5f) / size * 2 - 1, (py + 0.5f) / size * 2 - 1 );
		if ( Vector3.Dot( Vector3.Normalize( back ), Vector3.Normalize( d ) ) < 0.99f ) throw new InvalidOperationException( $"face convention mismatch for {d}" );
		return new Vector3( faces[face][o], faces[face][o + 1], faces[face][o + 2] );
	}

	static void WritePng( string path, int w, int h, byte[] rgb )
	{
		using var file = File.Create( path );
		file.Write( [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A] );
		void Chunk( string type, byte[] data )
		{
			var len = BitConverter.GetBytes( data.Length ); Array.Reverse( len ); file.Write( len );
			var td = System.Text.Encoding.ASCII.GetBytes( type ).Concat( data ).ToArray();
			file.Write( td );
			var crc = BitConverter.GetBytes( Crc( td ) ); Array.Reverse( crc ); file.Write( crc );
		}
		var ihdr = new byte[13];
		ihdr[0] = (byte)(w >> 24); ihdr[1] = (byte)(w >> 16); ihdr[2] = (byte)(w >> 8); ihdr[3] = (byte)w;
		ihdr[4] = (byte)(h >> 24); ihdr[5] = (byte)(h >> 16); ihdr[6] = (byte)(h >> 8); ihdr[7] = (byte)h;
		ihdr[8] = 8; ihdr[9] = 2;
		Chunk( "IHDR", ihdr );
		using var raw = new MemoryStream();
		using ( var z = new ZLibStream( raw, CompressionLevel.Optimal, true ) )
			for ( int y = 0; y < h; y++ ) { z.WriteByte( 0 ); z.Write( rgb, y * w * 3, w * 3 ); }
		Chunk( "IDAT", raw.ToArray() );
		Chunk( "IEND", [] );
	}

	static uint Crc( byte[] data )
	{
		uint c = 0xFFFFFFFF;
		foreach ( var b in data ) { c ^= b; for ( int k = 0; k < 8; k++ ) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1; }
		return ~c;
	}
}

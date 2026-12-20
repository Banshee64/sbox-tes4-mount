using System;
using System.Collections.Generic;
using System.Linq;
using Oblivion.Formats.Nif;
using Oblivion.Formats.Textures;
using Oblivion.Formats.World;

namespace Oblivion.Formats.Sky;

/// <summary>
/// The models and textures the sky is drawn from, loaded once and kept: atmosphere.nif, clouds.nif and the weather's cloud
/// textures, the climate's sun, sun glare and night sky model (stars.nif), and the moons' phase and shadow textures.
/// <see cref="InputFor"/> puts them together with a <see cref="SkyState"/> for <see cref="SkyRenderer"/>. Thread-safe.
/// </summary>
public sealed class SkyAssets( Func<string, byte[]> read )
{
	readonly Dictionary<string, object> _cache = new( StringComparer.OrdinalIgnoreCase );

	T Cached<T>( string key, Func<T> load ) where T : class
	{
		lock ( _cache )
		{
			if ( _cache.TryGetValue( key, out var hit ) ) return hit as T;
		}
		var value = load();
		lock ( _cache ) _cache[key] = value;
		return value;
	}

	public NifFile Nif( string path ) => Cached( "nif:" + path, () => read( path ) is { } bytes ? NifFile.Read( bytes ) : null );

	/// <summary>A texture by its path under the data folder (textures/...).</summary>
	public SkyImage Image( string path ) => path is null ? null : Cached( "dds:" + path, () =>
	{
		if ( read( path ) is not { } bytes ) return null;
		var dds = DdsFile.Read( bytes, path );
		return new SkyImage( dds.Width, dds.Height, DxtDecoder.DecodeTopLevel( dds ) );
	} );

	/// <summary>The night sky model's pieces (Stars::LoadGeometry: Meshes\&lt;model&gt;, a node of textured strips).</summary>
	public IReadOnlyList<SkyStarMesh> Stars( string model ) => string.IsNullOrEmpty( model ) ? [] : Cached( "stars:" + model, () =>
	{
		var list = new List<SkyStarMesh>();
		if ( Nif( "meshes/" + model.Replace( '\\', '/' ).ToLowerInvariant() ) is not { } nif ) return list;
		foreach ( var geometry in nif.Geometry )
		{
			if ( nif.Get<NifGeometryData>( geometry.DataRef ) is not { } mesh ) continue;
			var texturing = (geometry.Properties ?? []).Select( nif.Get<NifTexturing> ).FirstOrDefault( t => t is not null );
			var file = texturing is null ? null : nif.Get<NifSourceTexture>( texturing.BaseSource )?.FileName;
			if ( file is null || Image( file.Replace( '\\', '/' ).ToLowerInvariant() ) is not { } image ) continue;
			list.Add( new SkyStarMesh( mesh, image ) );
		}
		return list;
	} );

	/// <summary>Everything the renderer needs to draw the sky in this state.</summary>
	public SkyRenderer.Input InputFor( Weather weather, Climate climate, SkyState state )
	{
		var input = new SkyRenderer.Input
		{
			State = state,
			Atmosphere = Nif( "meshes/sky/atmosphere.nif" )?.Blocks.OfType<NifGeometryData>().FirstOrDefault(),
			Sun = Image( Weather.TexturePath( climate.SunTexture ) ),
			SunGlare = Image( Weather.TexturePath( climate.SunGlareTexture ) ),
			SunAlpha = state.SunAlpha,
			SunGlareAlpha = state.SunAlpha,
			// Params.y of the sky pixel shaders in HDR mode: the weather's HNAM LumRampNoTex (1.1 when 0)
			Brightness = weather.Hdr[8] > 0 ? weather.Hdr[8] : 1.1f,
		};
		input.Stars.AddRange( Stars( climate.NightSkyModel ) );
		foreach ( var moon in state.Moons )
			input.Moons.Add( new SkyMoon( moon, Image( moon.Texture ), Image( MoonState.ShadowTexture ) ) );
		if ( Nif( "meshes/sky/clouds.nif" ) is { } clouds )
		{
			var layers = clouds.Geometry.ToList();
			string[] textures = [weather.CloudTextureUpper, weather.CloudTextureLower];
			WeatherColorType[] colors = [WeatherColorType.CloudsUpper, WeatherColorType.CloudsLower];
			for ( int i = 0; i < Math.Min( 2, layers.Count ); i++ )
				if ( clouds.Get<NifGeometryData>( layers[i].DataRef ) is { } mesh && Image( Weather.TexturePath( textures[i] ) ) is { } image )
					input.Clouds.Add( new SkyCloudLayer( mesh, image, state.Color( colors[i] ) ) );
		}
		return input;
	}
}

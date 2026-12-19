using System.Collections.Generic;
using Oblivion.Formats.Plugin;

namespace Oblivion.Formats.World;

/// <summary>An LTEX record: a landscape texture, its file under <c>textures/landscape/</c>.</summary>
public sealed record LandTexture( uint FormId, string EditorId, string TextureFile )
{
	/// <summary>The engine's fallback texture for layers without one (TESObjectLAND::pDefText).</summary>
	public const string DefaultTextureFile = "default.dds";

	/// <summary>The archive path of the texture, e.g. <c>textures/landscape/grass01.dds</c>.</summary>
	public string TexturePath => LandTextures.PathOf( TextureFile );
}

public static class LandTextures
{
	public static string PathOf( string textureFile ) =>
		"textures/landscape/" + (string.IsNullOrEmpty( textureFile ) ? LandTexture.DefaultTextureFile : textureFile).Replace( '\\', '/' ).ToLowerInvariant();

	public static string DefaultPath => PathOf( LandTexture.DefaultTextureFile );

	public static IReadOnlyDictionary<uint, LandTexture> ReadAll( PluginFile plugin )
	{
		var result = new Dictionary<uint, LandTexture>();
		if ( plugin.FindTopGroup( FourCC.LTEX ) is not { } top )
			return result;

		foreach ( var entry in plugin.Children( top ) )
		{
			if ( entry.IsGroup || entry.Record.Type != FourCC.LTEX )
				continue;
			var record = plugin.ReadRecord( entry.Offset );
			result[record.FormId] = new LandTexture( record.FormId, record.EditorId, record.Find( FourCC.ICON )?.AsString() );
		}
		return result;
	}
}

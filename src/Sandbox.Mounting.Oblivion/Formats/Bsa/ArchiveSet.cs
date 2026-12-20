using System;
using System.Collections.Generic;

namespace Oblivion.Formats.Bsa;

/// <summary>
/// Several archives searched as one, later archives overriding earlier ones (the order of Oblivion's
/// <c>sArchiveList</c>, then archives loaded for plugins).
/// </summary>
public sealed class ArchiveSet : IDisposable
{
	readonly List<BsaArchive> _archives = new();
	readonly Dictionary<string, BsaFile> _index = new( StringComparer.Ordinal );
	/// <summary>The files by folder (the path up to its last slash), for <see cref="Under"/>.</summary>
	readonly Dictionary<string, Dictionary<string, BsaFile>> _folders = new( StringComparer.Ordinal );

	/// <summary>The vanilla <c>sArchiveList</c> from Oblivion_default.ini, in load order.</summary>
	public static readonly string[] VanillaArchives =
	[
		"Oblivion - Meshes.bsa",
		"Oblivion - Textures - Compressed.bsa",
		"Oblivion - Sounds.bsa",
		"Oblivion - Voices1.bsa",
		"Oblivion - Voices2.bsa",
		"Oblivion - Misc.bsa",
	];

	public IReadOnlyList<BsaArchive> Archives => _archives;
	public IEnumerable<BsaFile> Files => _index.Values;
	public int Count => _index.Count;

	public void Add( BsaArchive archive )
	{
		_archives.Add( archive );
		foreach ( var file in archive.Files )
		{
			_index[file.Path] = file;
			int slash = file.Path.LastIndexOf( '/' );
			var folder = slash < 0 ? "" : file.Path[..slash];
			if ( !_folders.TryGetValue( folder, out var files ) )
				_folders[folder] = files = new Dictionary<string, BsaFile>( StringComparer.Ordinal );
			files[file.Path] = file;
		}
	}

	public bool TryGet( string path, out BsaFile file ) => _index.TryGetValue( BsaArchive.NormalizePath( path ), out file );

	public byte[] Read( string path ) => TryGet( path, out var file ) ? file.Read() : null;

	/// <summary>The files in a folder and its subfolders.</summary>
	public IEnumerable<BsaFile> Under( string folder )
	{
		var name = BsaArchive.NormalizePath( folder ).TrimEnd( '/' );
		var result = new List<BsaFile>();
		if ( name.Length == 0 ) return result;
		var prefix = name + "/";
		foreach ( var (key, files) in _folders )
			if ( key == name || key.StartsWith( prefix, StringComparison.Ordinal ) )
				result.AddRange( files.Values );
		return result;
	}

	public void Dispose()
	{
		foreach ( var archive in _archives )
			archive.Dispose();
		_archives.Clear();
		_index.Clear();
		_folders.Clear();
	}
}

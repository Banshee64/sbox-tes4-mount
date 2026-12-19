using System;
using System.Collections.Generic;
using System.Linq;

namespace Oblivion.Formats.Bsa;

/// <summary>
/// Several archives searched as one, later archives overriding earlier ones (the order of Oblivion's
/// <c>sArchiveList</c>, then archives loaded for plugins).
/// </summary>
public sealed class ArchiveSet : IDisposable
{
	readonly List<BsaArchive> _archives = new();
	readonly Dictionary<string, BsaFile> _index = new( StringComparer.Ordinal );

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
			_index[file.Path] = file;
	}

	public bool TryGet( string path, out BsaFile file ) => _index.TryGetValue( BsaArchive.NormalizePath( path ), out file );

	public byte[] Read( string path ) => TryGet( path, out var file ) ? file.Read() : null;

	public IEnumerable<BsaFile> Under( string folder )
	{
		var prefix = BsaArchive.NormalizePath( folder ).TrimEnd( '/' ) + "/";
		return _index.Values.Where( f => f.Path.StartsWith( prefix, StringComparison.Ordinal ) );
	}

	public void Dispose()
	{
		foreach ( var archive in _archives )
			archive.Dispose();
		_archives.Clear();
		_index.Clear();
	}
}

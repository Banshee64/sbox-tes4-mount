using Oblivion.Formats.Bsa;
using Oblivion.Formats.Plugin;
using Oblivion.Formats.World;

namespace Oblivion.Tests.Support;

/// <summary>
/// The installed vanilla Oblivion (Steam app 22330), shared by every Tier 2 test. Found via OBLIVION_DATA, else the default
/// Steam library locations. Only vanilla files are read: Oblivion.esm and the archives of the vanilla sArchiveList.
/// </summary>
public static class OblivionData
{
	static readonly Lazy<string> _folder = new( Find );
	static readonly Lazy<PluginFile> _master = new( () => PluginFile.Open( Path.Combine( Folder, "Oblivion.esm" ) ) );
	static readonly Lazy<ArchiveSet> _archives = new( OpenArchives );
	static readonly Lazy<IReadOnlyList<WorldSpace>> _worlds = new( () => WorldSpace.ReadAll( Master ) );
	static readonly Lazy<WorldCells> _tamriel = new( () => WorldCells.Index( Master, Worlds.Single( w => w.FormId == WorldSpace.TamrielFormId ) ) );
	static readonly Lazy<IReadOnlyDictionary<uint, LandTexture>> _landTextures = new( () => Oblivion.Formats.World.LandTextures.ReadAll( Master ) );

	public static string Folder => _folder.Value;
	public static bool IsInstalled => Folder is not null;
	public static PluginFile Master => _master.Value;
	public static ArchiveSet Archives => _archives.Value;
	public static IReadOnlyList<WorldSpace> Worlds => _worlds.Value;
	public static WorldCells Tamriel => _tamriel.Value;
	public static IReadOnlyDictionary<uint, LandTexture> LandTextures => _landTextures.Value;
	static readonly Lazy<BaseObjects> _baseObjects = new( () => BaseObjects.Read( Master ) );
	static readonly Lazy<PersistentReferences> _persistent = new( () => PersistentReferences.Read( Master, Tamriel ) );
	public static BaseObjects BaseObjects => _baseObjects.Value;
	public static PersistentReferences TamrielPersistent => _persistent.Value;

	/// <summary>Skips the calling test when Oblivion isn't installed.</summary>
	public static void Require() => Skip.IfNot( IsInstalled, "Oblivion (Steam app 22330) not found; set OBLIVION_DATA to its Data folder" );

	static string Find()
	{
		var candidates = new List<string>();
		if ( Environment.GetEnvironmentVariable( "OBLIVION_DATA" ) is { Length: > 0 } explicitPath )
			candidates.Add( explicitPath );

		var home = Environment.GetFolderPath( Environment.SpecialFolder.UserProfile );
		foreach ( var steam in new[] { Path.Combine( home, ".local/share/Steam" ), Path.Combine( home, ".steam/steam" ), @"C:\Program Files (x86)\Steam" } )
		{
			candidates.Add( Path.Combine( steam, "steamapps", "common", "Oblivion", "Data" ) );
			var libraries = Path.Combine( steam, "steamapps", "libraryfolders.vdf" );
			if ( !File.Exists( libraries ) ) continue;
			foreach ( var line in File.ReadLines( libraries ) )
			{
				var parts = line.Split( '"', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries );
				if ( parts.Length >= 2 && parts[0] == "path" )
					candidates.Add( Path.Combine( parts[^1].Replace( @"\\", @"\" ), "steamapps", "common", "Oblivion", "Data" ) );
			}
		}

		return candidates.FirstOrDefault( c => File.Exists( Path.Combine( c, "Oblivion.esm" ) ) );
	}

	static ArchiveSet OpenArchives()
	{
		var set = new ArchiveSet();
		foreach ( var name in ArchiveSet.VanillaArchives )
		{
			var path = Path.Combine( Folder, name );
			if ( File.Exists( path ) )
				set.Add( BsaArchive.Open( path ) );
		}
		return set;
	}
}

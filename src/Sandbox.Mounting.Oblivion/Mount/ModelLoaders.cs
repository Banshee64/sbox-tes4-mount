using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Oblivion.Formats.World;
using Sandbox;

namespace Sandbox.Mounting.Oblivion;

/// <summary>
/// The game's models listed as mounted resources, for the spawn menu and the asset browser: every placeable NIF under
/// Meshes (as meshes/&lt;folder&gt;/&lt;name&gt;, no extension) and every TREE grown with its first seed (as trees/&lt;editor id&gt;).
/// Decoded off the main thread, built on it.
/// </summary>
static class ModelResources
{
	/// <summary>Mesh folders of things one can place. Characters and creatures are skinned parts that need a skeleton.</summary>
	static readonly string[] Folders =
	[
		"architecture", "dungeons", "clutter", "rocks", "plants", "furniture", "lights", "oblivion",
		"weapons", "armor", "clothes", "staffs",
	];

	public static int Register( MountContext context, OblivionMount mount )
	{
		int count = 0;
		foreach ( var folder in Folders )
		{
			foreach ( var file in mount.Archives.Under( "meshes/" + folder ) )
			{
				var path = file.Path;
				if ( !path.EndsWith( ".nif", StringComparison.Ordinal ) )
					continue;
				var name = System.IO.Path.GetFileNameWithoutExtension( path );
				if ( name.EndsWith( "_far", StringComparison.Ordinal ) || name.StartsWith( "marker", StringComparison.Ordinal ) )
					continue; // distant LOD stand-ins and editor markers
				context.Add( ResourceType.Model, path[..^4], new NifModelLoader( path.Replace( '/', '\\' ) ) );
				count++;
			}
		}

		foreach ( var tree in Trees.Read( mount.Master ).Values )
		{
			if ( string.IsNullOrEmpty( tree.EditorId ) || !mount.Archives.TryGet( tree.SpeedTreePath, out _ ) )
				continue;
			context.Add( ResourceType.Model, "trees/" + tree.EditorId.ToLowerInvariant(), new TreeModelLoader( tree ) );
			count++;
		}
		foreach ( var creature in Creatures.Read( mount.Master ).Values )
		{
			if ( string.IsNullOrEmpty( creature.EditorId ) || creature.Parts.Length == 0 || !mount.Archives.TryGet( creature.Skeleton, out _ ) )
				continue;
			context.Add( ResourceType.Model, "creatures/" + creature.EditorId.ToLowerInvariant(), new CreatureModelLoader( creature ) );
			count++;
		}
		return count;
	}

	/// <summary>
	/// An actor's animations as the game loads them (BuildKFFileList, Animation::AddSpecialAnimations): every .kf directly in
	/// the skeleton's folder, then special ones, each replacing the one of its name before the first '_'. Named by file,
	/// idle first.
	/// </summary>
	public static List<(string Name, string Path)> Animations( OblivionMount mount, string folder, IEnumerable<string> special )
	{
		var byName = new Dictionary<string, string>( StringComparer.OrdinalIgnoreCase );
		var slashed = folder.Replace( '\\', '/' ).TrimEnd( '/' );
		foreach ( var file in mount.Archives.Under( slashed ) )
		{
			var rest = file.Path[(slashed.Length + 1)..];
			if ( rest.Contains( '/' ) || !rest.EndsWith( ".kf", StringComparison.Ordinal ) ) continue;
			byName[rest[..^3]] = file.Path;
		}
		foreach ( var path in special )
		{
			if ( !mount.Archives.TryGet( path, out _ ) ) continue;
			var name = System.IO.Path.GetFileNameWithoutExtension( path.Replace( '\\', '/' ) );
			int cut = name.IndexOf( '_' );
			byName[cut > 0 ? name[..cut] : name] = path;
		}
		return byName.OrderBy( p => p.Key == "idle" ? 0 : 1 ).ThenBy( p => p.Key ).Select( p => (p.Key, p.Value) ).ToList();
	}
}

/// <summary>Decodes a model on a worker thread and builds it on the main thread.</summary>
abstract class PreparedModelLoader : ResourceLoader<OblivionMount>
{
	protected abstract PreparedModel Prepare( OblivionMount mount );

	protected override object Load()
	{
		var mount = Host;
		if ( mount is null ) return null;
		var prepared = Prepare( mount );
		return prepared is null ? null : CellObjects.BuildForBrowsing( mount, prepared, Path );
	}

	protected override async Task<object> LoadAsync()
	{
		var mount = Host;
		if ( mount is null ) return null;
		var prepared = await Task.Run( () => Prepare( mount ) );
		if ( prepared is null ) return null;
		await GameTask.MainThread();
		return CellObjects.BuildForBrowsing( mount, prepared, Path );
	}
}

/// <summary>A NIF from the archives as a model (its parts, collision and materials as placed objects get them).</summary>
sealed class NifModelLoader( string archivePath ) : PreparedModelLoader
{
	protected override PreparedModel Prepare( OblivionMount mount ) => CellObjects.PrepareForBrowsing( mount, archivePath );
}

/// <summary>A TREE grown from its SpeedTree file with its first seed.</summary>
sealed class TreeModelLoader( TreeRecord tree ) : PreparedModelLoader
{
	protected override PreparedModel Prepare( OblivionMount mount ) => CellObjects.PrepareTreeForBrowsing( mount, tree );
}

/// <summary>Builds a prepared actor on the main thread from one decoded on a worker thread.</summary>
abstract class ActorModelLoader : ResourceLoader<OblivionMount>
{
	protected abstract PreparedActor Prepare( OblivionMount mount );

	PreparedActor TryPrepare( OblivionMount mount )
	{
		try { return Prepare( mount ); }
		catch ( Exception e ) { Sandbox.Internal.GlobalGameNamespace.Log.Warning( $"Oblivion: {Path}: {e.Message}" ); return null; }
	}

	protected override object Load()
	{
		var mount = Host;
		return mount is null || TryPrepare( mount ) is not { } actor ? null : ActorModels.Build( mount, actor, Path );
	}

	protected override async Task<object> LoadAsync()
	{
		var mount = Host;
		if ( mount is null ) return null;
		var actor = await Task.Run( () => TryPrepare( mount ) );
		if ( actor is null ) return null;
		await GameTask.MainThread();
		return ActorModels.Build( mount, actor, Path );
	}
}

/// <summary>A creature: its skeleton, NIFZ parts and animations, looping idle when spawned.</summary>
sealed class CreatureModelLoader( CreatureRecord creature ) : ActorModelLoader
{
	protected override PreparedActor Prepare( OblivionMount mount ) => ActorModels.Prepare( mount, creature.EditorId, creature.Skeleton,
		creature.Parts.Select( p => new ActorModels.PartSource( p ) ),
		ModelResources.Animations( mount, creature.Folder, creature.SpecialAnimations ) );
}

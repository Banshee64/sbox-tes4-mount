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
		return count;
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

using System.Collections.Generic;
using System.Linq;
using Oblivion.Formats.World;
using Sandbox;

namespace Sandbox.Mounting.Oblivion;

/// <summary>
/// An exterior worldspace as a map. The scene holds a terrain streamer, sun, sky and a spawn point; the cells around the
/// spawn are built into the scene so the player lands on ground, and the streamer loads the rest as they move.
/// </summary>
internal sealed class WorldSceneLoader( uint worldFormId, string editorId ) : SceneLoader<OblivionMount>
{
	/// <summary>Where the player starts: the Talos Bridge cells, looking at the Imperial City.</summary>
	static readonly (int X, int Y) SpawnCell = (3, 15);

	public override string Title => editorId == "Tamriel" ? "Tamriel (Cyrodiil)" : editorId;

	// Code-built models stay referenced while the scene file built from them lives.
	readonly List<Model> _models = new();

	protected override void BuildScene()
	{
		var mount = Host;
		var cells = mount.GetWorldCells( worldFormId );

		// The streamer can't be saved into the scene (see StreamerWatcher), so the root is tagged for the watcher to find;
		// its name ends with the worldspace FormID.
		var root = new GameObject( true, $"{editorId} {worldFormId:X8}" );
		root.Tags.Add( StreamerWatcher.WorldTag );

		// The spawn cell and its neighbours, built now.
		_models.Clear();
		for ( int dy = -1; dy <= 1; dy++ )
		{
			for ( int dx = -1; dx <= 1; dx++ )
			{
				if ( !cells.TryGet( SpawnCell.X + dx, SpawnCell.Y + dy, out var entry ) ) continue;
				if ( TerrainCells.Prepare( mount, entry, cells.World.WaterFormId ) is not { } prepared ) continue;
				var go = TerrainCells.Spawn( mount, prepared, root );
				if ( go.Components.Get<ModelRenderer>()?.Model is { } model )
					_models.Add( model );
			}
		}

		BuildSea( mount, mount.Worlds.FirstOrDefault( w => w.FormId == worldFormId )?.WaterFormId ?? 0 );
		BuildSpawn( mount, cells );
		OblivionSky.BuildLights( mount, worldFormId );
	}

	/// <summary>
	/// Sea level: a cell with water and no XCLW has it at 0, which is nearly every Tamriel cell, so one ocean at 0 stands in
	/// for all of them (land above it hides it, as in the game). Lakes above sea level are added with their cells.
	/// </summary>
	static void BuildSea( OblivionMount mount, uint waterType )
	{
		var go = new GameObject( true, TerrainCells.WaterName( "sea", waterType ) );
		go.Tags.Add( TerrainCells.WaterTag );
		go.WorldPosition = Vector3.Zero;
		var water = go.AddComponent<WaterBody>();
		water.Ocean = true;
		mount.ApplyWaterType( water, waterType );
	}

	protected override void OnSceneUnloaded() => _models.Clear();

	static void BuildSpawn( OblivionMount mount, WorldCells cells )
	{
		var local = new Vector2( CellEntry.Size / 2, CellEntry.Size / 2 );
		float ground = 0;
		if ( cells.TryGet( SpawnCell.X, SpawnCell.Y, out var cell ) && mount.ReadLand( cell ) is { } land )
			ground = land.SampleHeight( local.x, local.y );

		var spawn = new GameObject( true, "spawn" );
		spawn.WorldPosition = OblivionUnits.CellOrigin( SpawnCell.X, SpawnCell.Y ) + new Vector3( local.x, local.y, ground + 64 ) * OblivionUnits.Scale;
		spawn.WorldRotation = Rotation.FromYaw( 0 ); // facing east, across the lake to the city
		spawn.AddComponent<SpawnPoint>();
		spawn.Tags.Add( "spawn", "info_player_start" );
	}
}

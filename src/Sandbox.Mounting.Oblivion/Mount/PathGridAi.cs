using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Oblivion.Formats.World;
using Sandbox;
using Sandbox.Npcs.Schedules;
using Sandbox.Npcs.Tasks;

namespace Sandbox.Mounting.Oblivion;

/// <summary>
/// The path grids of the loaded cells near the player, in s&amp;box units: the Oblivion layer on top of the navmesh.
/// Creatures choose where to go from these hand-placed points, as the game's wander packages do, and walk there on the
/// navmesh. Empty outside Tamriel, where creatures wander anywhere on the navmesh instead. A grid is converted on a worker
/// (<see cref="Convert"/>) and published on the main thread by the streamer that loaded its cell, which takes its grids
/// away again as the cells unload or it goes (<see cref="Clear(object)"/>).
/// </summary>
static class PathGridStore
{
	internal sealed record Grid( Vector3[] Points, int[][] Links, (int Point, Vector3 Target)[] External )
	{
		/// <summary>The streamer that published it.</summary>
		public object Owner { get; set; }
	}

	static readonly ConcurrentDictionary<(int X, int Y), Grid> _grids = new();

	public static int Count => _grids.Count;

	/// <summary>A cell's path grid in s&amp;box units (any thread); null when it has no points.</summary>
	public static Grid Convert( PathGrid grid )
	{
		if ( grid is null || grid.Points.Length == 0 ) return null;
		return new Grid( grid.Points.Select( OblivionUnits.ToSbox ).ToArray(), grid.Links,
			grid.External.Select( e => (e.Point, OblivionUnits.ToSbox( e.Target )) ).ToArray() );
	}

	/// <summary>Makes a converted grid the cell's (main thread, by the streamer whose cell it is).</summary>
	public static void Publish( object owner, (int X, int Y) cell, Grid grid )
	{
		if ( grid is null ) return;
		grid.Owner = owner;
		_grids[cell] = grid;
	}

	/// <summary>Takes away a cell's grid, if <paramref name="owner"/> published it.</summary>
	public static void Unload( object owner, (int X, int Y) cell )
	{
		if ( _grids.TryGetValue( cell, out var grid ) && ReferenceEquals( grid.Owner, owner ) )
			_grids.TryRemove( new KeyValuePair<(int X, int Y), Grid>( cell, grid ) );
	}

	/// <summary>Takes away every grid <paramref name="owner"/> published.</summary>
	public static void Clear( object owner )
	{
		foreach ( var (cell, grid) in _grids )
			if ( ReferenceEquals( grid.Owner, owner ) )
				_grids.TryRemove( new KeyValuePair<(int X, int Y), Grid>( cell, grid ) );
	}

	/// <summary>Every grid (the mount shutting down).</summary>
	public static void Clear() => _grids.Clear();

	/// <summary>The nearest point to <paramref name="position"/> within <paramref name="range"/>, in the cell grids around it.</summary>
	static (Grid Grid, int Index)? Nearest( Vector3 position, float range )
	{
		var (cx, cy) = OblivionUnits.CellAt( position );
		(Grid, int)? best = null;
		float bestDistance = range * range;
		for ( int x = cx - 1; x <= cx + 1; x++ )
			for ( int y = cy - 1; y <= cy + 1; y++ )
			{
				if ( !_grids.TryGetValue( (x, y), out var grid ) ) continue;
				for ( int i = 0; i < grid.Points.Length; i++ )
				{
					float d = grid.Points[i].DistanceSquared( position );
					if ( d < bestDistance ) { bestDistance = d; best = (grid, i); }
				}
			}
		return best;
	}

	/// <summary>
	/// A point on the path grid near <paramref name="point"/> (Actor::GetaPointOnThePathGrid): the nearest loaded grid point,
	/// then a random spot along its first connection. Null where no path grid is loaded, where the game would keep the point
	/// itself (lifted to the land).
	/// </summary>
	public static Vector3? Snap( Vector3 point, Random random )
	{
		if ( _grids.IsEmpty || Nearest( point, float.MaxValue / 4 ) is not { } at ) return null;
		var p = at.Grid.Points[at.Index];
		var links = at.Grid.Links[at.Index];
		if ( links.Length == 0 ) return p;
		var q = at.Grid.Points[links[0]];
		return p + (q - p) * (random.Next( 1000 ) / 1000f);
	}
}

/// <summary>
/// The game's Wander procedure (HighProcess::ProcessWander) for a package around <see cref="Home"/>: out of range by more
/// than 250 units it travels home; otherwise it picks a random point 1/4 to 11/12 of the radius away from where it stands
/// (indoors with a radius under 500: radius to twice the radius), snaps it to the path grid, outdoors re-picking around
/// home until it lands inside the radius, walks there (running only for an always-run package), and waits
/// <see cref="OblivionActors.TimeTillNextWander"/> before the next. Distances in game units, converted here.
/// </summary>
sealed class OblivionWanderSchedule : BaseSchedule
{
	public Vector3 Home { get; set; }
	/// <summary>The package's radius, game units.</summary>
	public float Radius { get; set; } = 1500;
	public bool Interior { get; set; }
	public int Energy { get; set; } = 50;

	static readonly Random _random = new();
	const float U = OblivionUnits.Scale;

	/// <summary>HighProcess::ComputeRandomPoint: a random direction, at (max + min) × a random fraction, at least min.</summary>
	static Vector3 RandomPoint( Vector3 from, float max, float min )
	{
		double angle = _random.NextDouble() * Math.PI * 2;
		float radius = Math.Max( (max + min) * (float)_random.NextDouble(), min );
		return from + new Vector3( (float)Math.Cos( angle ), (float)Math.Sin( angle ), 0 ) * radius;
	}

	/// <summary>Wandering stops the moment the creature has something to fight or flee from (the game's combat takes over).</summary>
	protected override bool ShouldCancel() => Npc is OblivionCreatureNpc creature && (creature.CombatTarget.IsValid() || creature.Fleeing);

	protected override void OnStart()
	{
		var npc = Npc;
		var position = npc.WorldPosition;
		float radius = Radius * U;
		Vector3 target;
		bool home = false;

		if ( position.WithZ( 0 ).Distance( Home.WithZ( 0 ) ) > radius + 250 * U )
		{
			target = Home; // too far out: back to the package location (procedure 0, travel)
			home = true;
		}
		else
		{
			var random = Interior && Radius < 500 ? RandomPoint( position, radius, radius ) : RandomPoint( position, radius / 3 * 2, radius * 0.25f );
			target = PathGridStore.Snap( random, _random ) ?? random;
			if ( !Interior && target.WithZ( 0 ).Distance( Home.WithZ( 0 ) ) > radius )
			{
				for ( int tries = 0; tries < 32; tries++ )
				{
					random = RandomPoint( Home, radius, radius * 0.5f );
					if ( random.WithZ( 0 ).Distance( Home.WithZ( 0 ) ) <= radius ) break;
				}
				target = PathGridStore.Snap( random, _random ) ?? random;
			}
		}

		if ( npc.Movement?.ProjectPoint( target ) is { } onNavmesh )
			AddTask( new MoveToTask( onNavmesh, 60 * U ) );
		float wait = home || position.Distance( target ) < 50 * U ? 0 : OblivionActors.TimeTillNextWander( Energy );
		AddTask( new WaitTask( Math.Max( wait, 0.5f ) ) );
	}
}

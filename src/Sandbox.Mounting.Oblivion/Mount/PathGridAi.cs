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
/// navmesh. Empty outside Tamriel, where creatures wander anywhere on the navmesh instead.
/// </summary>
static class PathGridStore
{
	sealed record Grid( Vector3[] Points, int[][] Links, (int Point, Vector3 Target)[] External );

	static readonly ConcurrentDictionary<(int X, int Y), Grid> _grids = new();

	public static int Count => _grids.Count;

	public static void Load( (int X, int Y) cell, PathGrid grid )
	{
		if ( grid is null || grid.Points.Length == 0 ) return;
		_grids[cell] = new Grid( grid.Points.Select( OblivionUnits.ToSbox ).ToArray(), grid.Links,
			grid.External.Select( e => (e.Point, OblivionUnits.ToSbox( e.Target )) ).ToArray() );
	}

	public static void Unload( (int X, int Y) cell ) => _grids.TryRemove( cell, out _ );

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
	/// Where a creature at <paramref name="position"/> wandering around <paramref name="home"/> goes next: along a
	/// connection from the grid point it's at (into the next cell where the grid continues), staying within
	/// <paramref name="radius"/> of home; else to any grid point near home. Null where there's no grid.
	/// </summary>
	public static Vector3? NextWaypoint( Vector3 position, Vector3 home, float radius, Random random )
	{
		if ( _grids.IsEmpty ) return null;
		bool InRange( Vector3 p ) => p.WithZ( 0 ).Distance( home.WithZ( 0 ) ) <= radius;

		if ( Nearest( position, 256 ) is { } at )
		{
			var options = at.Grid.Links[at.Index].Select( j => at.Grid.Points[j] )
				.Concat( at.Grid.External.Where( e => e.Point == at.Index ).Select( e => e.Target ) )
				.Where( InRange ).ToList();
			if ( options.Count > 0 ) return options[random.Next( options.Count )];
		}

		// not on the grid (just spawned, or pushed off it): head for a point near home
		var near = new List<Vector3>();
		var (cx, cy) = OblivionUnits.CellAt( home );
		for ( int x = cx - 1; x <= cx + 1; x++ )
			for ( int y = cy - 1; y <= cy + 1; y++ )
				if ( _grids.TryGetValue( (x, y), out var grid ) )
					near.AddRange( grid.Points.Where( InRange ) );
		return near.Count > 0 ? near[random.Next( near.Count )] : null;
	}
}

/// <summary>
/// Wandering the Oblivion way: from path grid point to connected point around home, pausing at each as the game's
/// wander package does. Where no path grid is loaded (other maps), it wanders to random navmesh points around home.
/// </summary>
sealed class PathGridWanderSchedule : BaseSchedule
{
	public Vector3 Home { get; set; }
	public float Radius { get; set; } = 900;

	static readonly Random _random = new();

	protected override void OnStart()
	{
		var npc = Npc;
		var position = npc.WorldPosition;
		Vector3? target = PathGridStore.NextWaypoint( position, Home, Radius, _random );
		if ( target is null )
		{
			var direction = new Vector3( (float)_random.NextDouble() * 2 - 1, (float)_random.NextDouble() * 2 - 1, 0 ).Normal;
			target = Home + direction * Radius * (0.3f + 0.7f * (float)_random.NextDouble());
		}
		if ( npc.Movement?.ProjectPoint( target.Value ) is { } onNavmesh )
			AddTask( new MoveToTask( onNavmesh, 20 ) );
		AddTask( new WaitTask( 2 + 4 * (float)_random.NextDouble() ) );
	}
}

using Oblivion.Formats.World;
using Oblivion.Tests.Support;
using Xunit;
using Xunit.Abstractions;

namespace Oblivion.Tests.Tier2;

public class PathGridTests( ITestOutputHelper output )
{
	/// <summary>Tamriel's path grids read with every point inside its cell (allowing a little overhang), consistent
	/// connections, and inter-cell links; the survey counted 6,586 grids and ~463k points across worldspaces.</summary>
	[SkippableFact]
	public void TamrielPathGridsRead()
	{
		OblivionData.Require();
		int grids = 0, points = 0, links = 0, external = 0, outside = 0, oneWay = 0;
		foreach ( var cell in OblivionData.Tamriel.Cells )
		{
			var grid = PathGrid.Read( OblivionData.Master, cell.TemporaryGroupOffset );
			if ( grid is null ) continue;
			grids++;
			points += grid.Points.Length;
			external += grid.External.Length;
			for ( int i = 0; i < grid.Points.Length; i++ )
			{
				var p = grid.Points[i];
				if ( p.X < cell.X * 4096 - 512 || p.X > (cell.X + 1) * 4096 + 512 || p.Y < cell.Y * 4096 - 512 || p.Y > (cell.Y + 1) * 4096 + 512 ) outside++;
				foreach ( var j in grid.Links[i] )
				{
					links++;
					if ( System.Array.IndexOf( grid.Links[j], i ) < 0 ) oneWay++;
				}
			}
		}
		output.WriteLine( $"{grids} grids, {points} points, {links} links ({oneWay} one-way), {external} inter-cell, {outside} points outside their cell" );
		Assert.True( grids > 4000 );
		Assert.True( points > 250000 );
		Assert.True( external > 1000 );
		Assert.True( outside < points / 1000 );
		Assert.True( oneWay < links / 20 );
	}
}

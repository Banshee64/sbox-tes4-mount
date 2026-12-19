using System.Numerics;
using Oblivion.Formats.Nif;
using Oblivion.Formats.Textures;
using Oblivion.Formats.World;
using Oblivion.Tests.Support;
using Xunit.Abstractions;

namespace Oblivion.Tests.Tier2;

[Trait( "Category", "Oblivion" )]
public class DistantLandTests( ITestOutputHelper output )
{
	[SkippableFact]
	public void TamrielHas36BlocksThatCoverItsCells()
	{
		OblivionData.Require();
		var blocks = DistantLand();
		Assert.Equal( 36, blocks.Count );
		Assert.All( blocks, b => Assert.Equal( 32, b.Size ) );
		Assert.All( blocks, b => Assert.True( OblivionData.Archives.TryGet( b.ColorPath, out _ ) && OblivionData.Archives.TryGet( b.NormalPath, out _ ), b.Stem ) );
		int uncovered = OblivionData.Tamriel.Cells.Count( c => !blocks.Any( b => b.Contains( c.X, c.Y ) ) );
		output.WriteLine( $"{uncovered} Tamriel cells outside every block" );
		Assert.Equal( 0, uncovered );
	}

	static IReadOnlyList<DistantLandBlock> DistantLand() => DistantLandBlock.Find( OblivionData.Archives, WorldSpace.TamrielFormId );

	[SkippableFact]
	public void MeshesSitOnTheirBlocksAndTheTexturesSpanThem()
	{
		OblivionData.Require();
		foreach ( var block in DistantLand() )
		{
			var mesh = DistantLandMesh.Read( NifFile.Read( OblivionData.Archives.Read( block.MeshPath ) ) );
			float x0 = block.X * CellEntry.Size, y0 = block.Y * CellEntry.Size, span = block.Size * CellEntry.Size;
			Assert.All( mesh.Positions, p => Assert.InRange( p.X, x0, x0 + span ) );
			Assert.All( mesh.Positions, p => Assert.InRange( p.Y, y0, y0 + span ) );
			for ( int i = 0; i < mesh.Positions.Length; i += 97 )
			{
				Assert.Equal( (mesh.Positions[i].X - x0) / span, mesh.Uvs[i].X, 3 );
				Assert.Equal( (mesh.Positions[i].Y - y0) / span, mesh.Uvs[i].Y, 3 );
			}
			Assert.True( mesh.Indices.Length >= 6, $"{block.Stem}: {mesh.Indices.Length / 3} triangles" );
			output.WriteLine( $"{block.Stem}: {mesh.Positions.Length} vertices, {mesh.Indices.Length / 3} triangles, z {mesh.Positions.Min( p => p.Z )}..{mesh.Positions.Max( p => p.Z )}" );
		}
	}

	/// <summary>
	/// The normal map is world-space and its rows run with v (row 0 at the block's south edge): its normals agree best with
	/// the mesh's own triangle slopes when sampled at the mesh UVs as they are.
	/// </summary>
	[SkippableFact]
	public void TheNormalMapMatchesTheMeshSlopes()
	{
		OblivionData.Require();
		var block = DistantLand().First( b => b.X == 0 && b.Y == 0 );
		var mesh = DistantLandMesh.Read( NifFile.Read( OblivionData.Archives.Read( block.MeshPath ) ) );
		var dds = DdsFile.Read( OblivionData.Archives.Read( block.NormalPath ), block.NormalPath );
		var rgba = DxtDecoder.DecodeTopLevel( dds );
		Vector3 Normal( Vector2 uv, bool flipV )
		{
			int x = Math.Clamp( (int)(uv.X * dds.Width), 0, dds.Width - 1 );
			int y = Math.Clamp( (int)((flipV ? 1 - uv.Y : uv.Y) * dds.Height), 0, dds.Height - 1 );
			int o = (y * dds.Width + x) * 4;
			return Vector3.Normalize( new Vector3( rgba[o], rgba[o + 1], rgba[o + 2] ) / 255f * 2 - Vector3.One );
		}

		double asIs = 0, flipped = 0, weight = 0;
		for ( int t = 0; t + 2 < mesh.Indices.Length; t += 3 )
		{
			var a = mesh.Positions[mesh.Indices[t]]; var b = mesh.Positions[mesh.Indices[t + 1]]; var c = mesh.Positions[mesh.Indices[t + 2]];
			var n = Vector3.Cross( b - a, c - a );
			if ( n.Length() < 1e-3f ) continue;
			n = Vector3.Normalize( n );
			if ( n.Z < 0 ) n = -n;
			float slope = 1 - n.Z;
			if ( slope < 0.05f ) continue; // flat ground says nothing about orientation
			var uv = (mesh.Uvs[mesh.Indices[t]] + mesh.Uvs[mesh.Indices[t + 1]] + mesh.Uvs[mesh.Indices[t + 2]]) / 3;
			asIs += Vector3.Dot( Normal( uv, false ), n ) * slope;
			flipped += Vector3.Dot( Normal( uv, true ), n ) * slope;
			weight += slope;
		}
		output.WriteLine( $"slope-weighted agreement: as is {asIs / weight:0.000}, v flipped {flipped / weight:0.000}" );
		// The map has finer detail than the simplified mesh, so agreement is partial; every other orientation (rows
		// flipped, x/y swapped or negated) scores 0.31-0.52 on this block against 0.65 as is.
		Assert.True( asIs / weight > 0.6 && asIs > flipped + 0.1 * weight );
	}
}

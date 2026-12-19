using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Oblivion.Formats.Bsa;
using Oblivion.Formats.Nif;

namespace Oblivion.Formats.World;

// s&box declares these in the global namespace, which would win over System.Numerics; pin them here.
using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;

/// <summary>
/// A block of distant land (terrain LOD): <c>meshes/landscape/lod/&lt;world&gt;.&lt;x&gt;.&lt;y&gt;.&lt;size&gt;.nif</c>, the
/// world's FormID in decimal and the south-west cell of a <c>size</c>×<c>size</c>-cell block, with its colour and
/// world-space normal maps <c>textures/landscapelod/generated/&lt;same&gt;.dds</c> and <c>_fn.dds</c>.
/// </summary>
public sealed record DistantLandBlock( uint WorldFormId, int X, int Y, int Size, string MeshPath )
{
	public string Stem => MeshPath[(MeshPath.LastIndexOf( '/' ) + 1)..^4];
	public string ColorPath => $"textures/landscapelod/generated/{Stem}.dds";
	public string NormalPath => $"textures/landscapelod/generated/{Stem}_fn.dds";

	/// <summary>Whether the block covers a cell.</summary>
	public bool Contains( int cellX, int cellY ) => cellX >= X && cellX < X + Size && cellY >= Y && cellY < Y + Size;

	/// <summary>The blocks the archives hold for a worldspace.</summary>
	public static IReadOnlyList<DistantLandBlock> Find( ArchiveSet archives, uint worldFormId )
	{
		var prefix = worldFormId.ToString( CultureInfo.InvariantCulture ) + ".";
		var blocks = new List<DistantLandBlock>();
		foreach ( var file in archives.Under( "meshes/landscape/lod" ) )
		{
			var name = file.Path[(file.Path.LastIndexOf( '/' ) + 1)..];
			if ( !name.StartsWith( prefix, StringComparison.Ordinal ) || !name.EndsWith( ".nif", StringComparison.Ordinal ) )
				continue;
			var parts = name[prefix.Length..^4].Split( '.' );
			if ( parts.Length == 3
				&& int.TryParse( parts[0], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var x )
				&& int.TryParse( parts[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var y )
				&& int.TryParse( parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var size ) )
				blocks.Add( new DistantLandBlock( worldFormId, x, y, size, file.Path ) );
		}
		return blocks.OrderBy( b => b.Y ).ThenBy( b => b.X ).ToList();
	}
}

/// <summary>A distant land block's mesh: world positions (game units) and texture coordinates, triangles of three indices.</summary>
public sealed record DistantLandMesh( Vector3[] Positions, Vector2[] Uvs, int[] Indices )
{
	public static DistantLandMesh Read( NifFile nif )
	{
		var shape = nif.Geometry.FirstOrDefault() ?? throw new InvalidOperationException( "no geometry" );
		var data = nif.Get<NifGeometryData>( shape.DataRef ) ?? throw new InvalidOperationException( "no geometry data" );
		var offset = shape.Translation;
		var scale = shape.Scale;
		var positions = new Vector3[data.Vertices.Length];
		for ( int i = 0; i < positions.Length; i++ )
			positions[i] = data.Vertices[i] * scale + offset;
		var uvs = data.UvSets.Length > 0 ? data.UvSets[0] : new Vector2[positions.Length];
		return new DistantLandMesh( positions, uvs, data.Indices );
	}
}

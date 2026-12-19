using System;
using System.Collections.Generic;

namespace Oblivion.Formats.World;

// s&box declares Vector2 in the global namespace, which would win over System.Numerics; pin it here.
using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;

/// <summary>One quadrant of a cell's terrain: 17×17 vertices, 512 triangles, a base texture and up to eight alpha layers.</summary>
public sealed class TerrainQuadrant
{
	public int Quadrant { get; init; }

	/// <summary>Positions in cell-local game units (0..4096 in X and Y).</summary>
	public Vector3[] Positions { get; init; }
	public Vector3[] Normals { get; init; }
	public Vector2[] TexCoords { get; init; }

	/// <summary>RGBA vertex colours (alpha 255).</summary>
	public uint[] Colors { get; init; }

	/// <summary>Triangles, counter-clockwise seen from above.</summary>
	public int[] Indices { get; init; }

	/// <summary>The quadrant's dominant LTEX FormID (0 = default texture), for a renderer that can't blend.</summary>
	public uint TextureFormId { get; init; }

	/// <summary>
	/// The textures to blend, bottom first: the base texture (BTXT, 0 = default), then the alpha layers (ATXT) in layer order.
	/// At most <see cref="TerrainMesh.MaxAlphaLayers"/> + 1.
	/// </summary>
	public uint[] Textures { get; init; }

	/// <summary>
	/// Each alpha layer's opacity at each vertex: <see cref="TerrainMesh.MaxAlphaLayers"/> floats per vertex, layer 1 first
	/// (layer i of <see cref="Textures"/> is at index i - 1), unused layers 0.
	/// </summary>
	public float[] LayerOpacity { get; init; }

	/// <summary>Effective blend weight of every texture in the quadrant (sums to 1).</summary>
	public IReadOnlyDictionary<uint, float> TextureWeights { get; init; }
}

/// <summary>
/// Builds the render geometry of a LAND record the way the engine lays out its quadrant blocks
/// (TESObjectLAND::InitializeStatics): 17×17 vertices per quadrant 128 units apart, the diagonal of each
/// square alternating in a checkerboard, and texture coordinates of vertex / (4 / fLandTextureTilingMult).
/// </summary>
public static class TerrainMesh
{
	/// <summary>Oblivion's default <c>fLandTextureTilingMult</c>.</summary>
	public const float DefaultTilingMult = 2f;

	/// <summary>The most alpha layers a quadrant blends (the most vanilla Oblivion.esm uses is 8).</summary>
	public const int MaxAlphaLayers = 8;

	public static readonly int[] QuadrantIndices = BuildQuadrantIndices();

	static int[] BuildQuadrantIndices()
	{
		const int s = LandData.QuadrantSide;
		var indices = new int[16 * 16 * 6];
		int k = 0;
		for ( int i = 0; i < 16; i++ )
		{
			for ( int j = 0; j < 16; j++ )
			{
				int v = j + i * s;
				if ( ((j % 2) ^ (i % 2)) != 0 )
				{
					indices[k++] = v + s; indices[k++] = v; indices[k++] = v + 1;
					indices[k++] = v + 1; indices[k++] = v + s + 1; indices[k++] = v + s;
				}
				else
				{
					indices[k++] = v + s + 1; indices[k++] = v + s; indices[k++] = v;
					indices[k++] = v; indices[k++] = v + 1; indices[k++] = v + s + 1;
				}
			}
		}
		return indices;
	}

	public static TerrainQuadrant[] Build( LandData land, float tilingMult = DefaultTilingMult )
	{
		var uvScale = 4f / (tilingMult == 0 ? 16f : tilingMult);
		var quadrants = new TerrainQuadrant[4];
		for ( int q = 0; q < 4; q++ )
		{
			var positions = new Vector3[LandData.QuadrantVertexCount];
			var normals = new Vector3[LandData.QuadrantVertexCount];
			var uvs = new Vector2[LandData.QuadrantVertexCount];
			var colors = new uint[LandData.QuadrantVertexCount];
			float offsetX = q % 2 * 2048f, offsetY = q / 2 * 2048f;

			for ( int k = 0; k < LandData.QuadrantVertexCount; k++ )
			{
				int y = k / LandData.QuadrantSide, x = k - y * LandData.QuadrantSide;
				int packed = LandData.PackedIndex( q, k );
				var z = land.Heights?[packed] ?? 0f;
				positions[k] = new Vector3( x * LandData.Spacing + offsetX, y * LandData.Spacing + offsetY, z );
				normals[k] = land.Normals?[packed] ?? Vector3.UnitZ;
				uvs[k] = new Vector2( x / uvScale, y / uvScale );
				colors[k] = land.Colors is { } c
					? c[packed * 3] | (uint)c[packed * 3 + 1] << 8 | (uint)c[packed * 3 + 2] << 16 | 0xFF000000u
					: 0xFFFFFFFFu;
			}

			var layers = land.Layers.FindAll( l => l.Quadrant == q );
			if ( layers.Count > MaxAlphaLayers ) // the topmost layers win where they cover the rest
				layers.RemoveRange( 0, layers.Count - MaxAlphaLayers );
			var textures = new uint[layers.Count + 1];
			textures[0] = land.BaseTextures[q];
			var opacity = new float[LandData.QuadrantVertexCount * MaxAlphaLayers];
			for ( int i = 0; i < layers.Count; i++ )
			{
				textures[i + 1] = layers[i].TextureFormId;
				for ( int k = 0; k < LandData.QuadrantVertexCount; k++ )
					opacity[k * MaxAlphaLayers + i] = Math.Clamp( layers[i].Opacity[k], 0f, 1f );
			}

			var weights = TextureWeights( land, q );
			uint chosen = land.BaseTextures[q];
			float best = -1;
			foreach ( var (texture, weight) in weights )
			{
				if ( weight > best )
				{
					best = weight;
					chosen = texture;
				}
			}

			quadrants[q] = new TerrainQuadrant
			{
				Quadrant = q,
				Positions = positions,
				Normals = normals,
				TexCoords = uvs,
				Colors = colors,
				Indices = QuadrantIndices,
				TextureFormId = chosen,
				TextureWeights = weights,
				Textures = textures,
				LayerOpacity = opacity,
			};
		}
		return quadrants;
	}

	/// <summary>
	/// How much of the quadrant each texture covers once its layers are composited over the base in order:
	/// at a vertex, layer i shows with a_i · Π(1 − a_j) over the layers j above it, the base with Π(1 − a_j) over all.
	/// </summary>
	public static Dictionary<uint, float> TextureWeights( LandData land, int quadrant )
	{
		var layers = land.Layers.FindAll( l => l.Quadrant == quadrant );
		var totals = new Dictionary<uint, float>();
		var baseTexture = land.BaseTextures[quadrant];

		for ( int k = 0; k < LandData.QuadrantVertexCount; k++ )
		{
			float remaining = 1f;
			for ( int i = layers.Count - 1; i >= 0; i-- )
			{
				var a = Math.Clamp( layers[i].Opacity[k], 0f, 1f );
				if ( a <= 0 ) continue;
				Add( totals, layers[i].TextureFormId, a * remaining );
				remaining *= 1 - a;
			}
			Add( totals, baseTexture, remaining );
		}

		foreach ( var key in new List<uint>( totals.Keys ) )
			totals[key] /= LandData.QuadrantVertexCount;
		return totals;

		static void Add( Dictionary<uint, float> totals, uint texture, float weight )
		{
			if ( weight <= 0 ) return;
			totals[texture] = totals.GetValueOrDefault( texture ) + weight;
		}
	}
}

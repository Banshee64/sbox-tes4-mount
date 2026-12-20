using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using Oblivion.Formats.Plugin;

namespace Oblivion.Formats.World;

// s&box declares Vector3 in the global namespace, which would win over System.Numerics; pin it here.
using Vector3 = System.Numerics.Vector3;

/// <summary>One texture layer of a land quadrant (ATXT + VTXT): opacity per quadrant vertex, 17×17.</summary>
public sealed record LandLayer( int Quadrant, int Layer, uint TextureFormId, float[] Opacity );

/// <summary>
/// A decoded LAND record: a 33×33 vertex grid over a 4096-unit cell (128 units apart), split into four
/// 17×17 quadrants (0 = SW, 1 = SE, 2 = NW, 3 = NE). Decoding follows TESObjectLAND::LoadVerticesIntoArrays.
/// Arrays are row-major from the south-west corner: index = y * 33 + x, +X east, +Y north.
/// </summary>
public sealed class LandData
{
	public const int Side = 33;
	public const int VertexCount = Side * Side;
	public const int QuadrantSide = 17;
	public const int QuadrantVertexCount = QuadrantSide * QuadrantSide;
	public const float Spacing = 128f;
	public const float HeightScale = 8f;

	public const uint FlagHasHeights = 0x1;
	public const uint FlagHasColors = 0x2;
	public const uint FlagHasTextures = 0x4;

	public uint Flags { get; private set; }

	/// <summary>Heights in game units, or null when the land has none (flat, at 0... the engine's default block).</summary>
	public float[] Heights { get; private set; }

	/// <summary>Unit normals, or null.</summary>
	public Vector3[] Normals { get; private set; }

	/// <summary>Vertex colours, RGB bytes (3 per vertex), or null.</summary>
	public byte[] Colors { get; private set; }

	/// <summary>Base texture (LTEX FormID) per quadrant; 0 = the engine default.</summary>
	public uint[] BaseTextures { get; } = new uint[4];

	/// <summary>Additional layers, in file order (per quadrant, layer 0 is drawn first).</summary>
	public List<LandLayer> Layers { get; } = new();

	/// <summary>Index into the 33×33 arrays of quadrant vertex k (0..288).</summary>
	public static int PackedIndex( int quadrant, int k )
	{
		var origin = (quadrant / 2 * Side + quadrant % 2) * (QuadrantSide - 1);
		var y = k / QuadrantSide;
		var x = k - y * QuadrantSide;
		return origin + y * Side + x;
	}

	public static LandData Decode( PluginRecord land )
	{
		if ( land.Type != FourCC.LAND )
			throw new ArgumentException( $"expected a LAND record, got {FourCC.ToString( land.Type )}", nameof( land ) );

		var result = new LandData();
		LandLayer currentLayer = null;

		// TESObjectLAND::LoadVerticesIntoArrays reads each kind of data only when DATA's flags say the land has it: heights
		// and normals (0x1), colours (0x2), textures (0x4)
		foreach ( var sub in land.Subrecords )
			if ( sub.Type == FourCC.DATA && sub.Span.Length >= 4 )
				result.Flags = BinaryPrimitives.ReadUInt32LittleEndian( sub.Span );
		bool heights = (result.Flags & FlagHasHeights) != 0, colors = (result.Flags & FlagHasColors) != 0, textures = (result.Flags & FlagHasTextures) != 0;

		foreach ( var sub in land.Subrecords )
		{
			var span = sub.Span;
			if ( sub.Type == FourCC.VHGT && heights )
			{
				result.Heights = DecodeHeights( span, land.FormId );
			}
			else if ( sub.Type == FourCC.VNML && heights && span.Length >= VertexCount * 3 )
			{
				var normals = new Vector3[VertexCount];
				for ( int i = 0; i < VertexCount; i++ )
				{
					var n = new Vector3( (sbyte)span[i * 3], (sbyte)span[i * 3 + 1], (sbyte)span[i * 3 + 2] ) / 127f;
					normals[i] = n.LengthSquared() > 1e-6f ? Vector3.Normalize( n ) : Vector3.UnitZ;
				}
				result.Normals = normals;
			}
			else if ( sub.Type == FourCC.VCLR && colors && span.Length >= VertexCount * 3 )
			{
				result.Colors = span[..(VertexCount * 3)].ToArray();
			}
			else if ( !textures )
			{
				continue;
			}
			else if ( sub.Type == FourCC.BTXT && span.Length >= 8 )
			{
				var quadrant = span[4];
				if ( quadrant < 4 )
					result.BaseTextures[quadrant] = BinaryPrimitives.ReadUInt32LittleEndian( span );
			}
			else if ( sub.Type == FourCC.ATXT && span.Length >= 8 )
			{
				var quadrant = span[4];
				var layer = Math.Min( (int)BinaryPrimitives.ReadInt16LittleEndian( span[6..] ), 7 );
				if ( quadrant < 4 && layer >= 0 )
				{
					// the game keeps one texture per (quadrant, layer) slot and one opacity per vertex in it: a repeat
					// replaces the texture and its VTXT writes over the same opacities
					var texture = BinaryPrimitives.ReadUInt32LittleEndian( span );
					int existing = result.Layers.FindIndex( l => l.Quadrant == quadrant && l.Layer == layer );
					currentLayer = new LandLayer( quadrant, layer, texture, existing >= 0 ? result.Layers[existing].Opacity : new float[QuadrantVertexCount] );
					if ( existing >= 0 ) result.Layers[existing] = currentLayer;
					else result.Layers.Add( currentLayer );
				}
				else
				{
					currentLayer = null;
				}
			}
			else if ( sub.Type == FourCC.VTXT )
			{
				if ( currentLayer is not null && (span.Length & 7) == 0 )
					for ( int i = 0; i + 8 <= span.Length; i += 8 )
					{
						var vertex = BinaryPrimitives.ReadUInt16LittleEndian( span[i..] );
						// TESObjectLAND::SetTexturePercent: nothing above 0 is 0
						if ( vertex < QuadrantVertexCount )
							currentLayer.Opacity[vertex] = Math.Max( BinaryPrimitives.ReadSingleLittleEndian( span[(i + 4)..] ), 0 );
					}
				currentLayer = null;
			}
		}

		result.Layers.Sort( ( a, b ) => a.Quadrant != b.Quadrant ? a.Quadrant.CompareTo( b.Quadrant ) : a.Layer.CompareTo( b.Layer ) );
		return result;
	}

	/// <summary>
	/// VHGT: a float origin, then 33×33 signed deltas. Each vertex adds to the previous one in its row; the first vertex
	/// of a row adds to the first vertex of the row below. Values are in units of 8. A short one is read as if zero-padded
	/// (the game reads it into a fixed-size struct).
	/// </summary>
	public static float[] DecodeHeights( ReadOnlySpan<byte> vhgt, uint formId = 0 )
	{
		if ( vhgt.Length < 4 + VertexCount )
		{
			var padded = new byte[4 + VertexCount];
			vhgt.CopyTo( padded );
			vhgt = padded;
		}

		var origin = BinaryPrimitives.ReadSingleLittleEndian( vhgt );
		var deltas = vhgt.Slice( 4, VertexCount );
		var raw = new float[VertexCount];
		var height = origin;
		for ( int i = 0; i < VertexCount; i++ )
		{
			var value = (sbyte)deltas[i] + height;
			raw[i] = value;
			height = (i + 1) % Side != 0 ? value : raw[i - (Side - 1)];
		}

		var heights = new float[VertexCount];
		for ( int i = 0; i < VertexCount; i++ )
			heights[i] = MathF.Round( raw[i] ) * HeightScale;
		return heights;
	}

	/// <summary>Encodes heights (game units, multiples of 8) back into a VHGT payload, as TESObjectLAND::Save does.</summary>
	public static byte[] EncodeHeights( float[] heights )
	{
		var result = new byte[4 + VertexCount + 3];
		var verts = new int[VertexCount];
		for ( int i = 0; i < VertexCount; i++ )
			verts[i] = (int)MathF.Round( heights[i] / HeightScale );

		var last = verts[0];
		BinaryPrimitives.WriteSingleLittleEndian( result, last );
		for ( int i = 0; i < VertexCount; i++ )
		{
			var delta = Math.Clamp( verts[i] - last, -127, 127 );
			result[4 + i] = (byte)(sbyte)delta;
			last = (i + 1) % Side == 0 ? verts[i - (Side - 1)] : verts[i];
		}
		return result;
	}

	/// <summary>The height at a point in cell-local game units (0..4096), bilinear over the vertex grid; 0 without heights.</summary>
	public float SampleHeight( float localX, float localY )
	{
		if ( Heights is null )
			return 0f;
		var fx = Math.Clamp( localX / Spacing, 0f, Side - 1 );
		var fy = Math.Clamp( localY / Spacing, 0f, Side - 1 );
		int x0 = Math.Min( (int)fx, Side - 2 ), y0 = Math.Min( (int)fy, Side - 2 );
		float tx = fx - x0, ty = fy - y0;
		float h00 = Heights[y0 * Side + x0], h10 = Heights[y0 * Side + x0 + 1];
		float h01 = Heights[(y0 + 1) * Side + x0], h11 = Heights[(y0 + 1) * Side + x0 + 1];
		return (h00 * (1 - tx) + h10 * tx) * (1 - ty) + (h01 * (1 - tx) + h11 * tx) * ty;
	}
}

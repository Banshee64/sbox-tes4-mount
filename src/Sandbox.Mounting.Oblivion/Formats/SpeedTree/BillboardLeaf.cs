// Ported from SpeedTreeRT (IDV) as reconstructed in tes4decomp-public; see THIRD_PARTY.md
using System.IO;

namespace Oblivion.Formats.SpeedTree;

/// <summary>
/// CBillboardLeaf: one leaf card as the engine grows it: a position, a leaf map index (texture index * 2, +1 for the
/// S-mirrored copy), a rocking group ("angle index"), a packed color, a normal, and wind weight and group.
/// </summary>
internal sealed class BillboardLeaf
{
	public Vec3 Position;
	public byte AngleIndex;
	public uint Color = 0xffffffff;
	public byte ColorScale;
	public Vec3 Normal;
	public Vec3 Tangent;
	public Vec3 Binormal;
	public byte TextureIndex;
	public float WindWeight;
	public int WindGroup;

	BillboardLeaf() { }

	public BillboardLeaf( Vec3 position, short colorScale, int angleIndex, float windWeight, int windGroup )
	{
		Position = position;
		AngleIndex = (byte)angleIndex;
		ColorScale = (byte)colorScale;
		WindWeight = windWeight;
		WindGroup = windGroup;
	}

	/// <summary>GetTextureIndex: the leaf texture, without the mirror bit.</summary>
	public int LeafTexture => TextureIndex / 2;

	/// <summary>GetWindGroup: the group truncated to a byte.</summary>
	public byte WindGroupByte => (byte)WindGroup;

	public BillboardLeaf Clone() => (BillboardLeaf)MemberwiseClone();

	public Vec3 GetColor() => new(
		((Color & 0x000000ff) >> 0) / 255.0f,
		((Color & 0x0000ff00) >> 8) / 255.0f,
		((Color & 0x00ff0000) >> 16) / 255.0f );

	/// <summary>SetColor: optionally darkened by the color scale, clamped, packed like ColorFloatsToLong.</summary>
	public void SetColor( Vec3 color, bool applyDimming = true )
	{
		var scaled = color;
		if ( applyDimming )
			scaled = scaled * (ColorScale / 255.0f);
		for ( int i = 0; i < 3; ++i )
		{
			if ( scaled[i] > 1.0f ) scaled[i] = 1.0f;
			if ( scaled[i] < 0.0f ) scaled[i] = 0.0f;
		}
		Color = IndexedGeometry.ColorFloatsToLong( scaled.X, scaled.Y, scaled.Z );
	}

	/// <summary>CBillboardLeaf::Parse: a leaf stored in an .spt leaf cluster.</summary>
	public static BillboardLeaf Parse( SptReader reader )
	{
		var leaf = new BillboardLeaf();
		int token = reader.ParseToken();
		do
		{
			switch ( token )
			{
				case SptToken.BillboardLeafColor: leaf.Color = reader.ParseLong(); break;
				case SptToken.BillboardLeafAngleIndex: leaf.AngleIndex = reader.ParseByte(); break;
				case SptToken.BillboardLeafColorScale: leaf.ColorScale = reader.ParseByte(); break;
				case SptToken.BillboardLeafNormal: leaf.Normal = reader.ParseVector3(); break;
				case SptToken.BillboardLeafTextureIndex: leaf.TextureIndex = reader.ParseByte(); break;
				case SptToken.BillboardLeafWindWeight: leaf.WindWeight = reader.ParseByte() / 255.0f; break;
				case SptToken.BillboardLeafWindGroup: leaf.WindGroup = reader.ParseInt(); break;
				case SptToken.BillboardLeafPos: leaf.Position = reader.ParseVector3(); break;
				case SptToken.BillboardLeafTimeOffset: reader.ParseFloat(); break;
				default: throw new InvalidDataException( $"SpeedTree: malformed billboard leaf (token {token})" );
			}
			token = reader.ParseToken();
		} while ( token != SptToken.EndBillboardLeaf );
		return leaf;
	}
}

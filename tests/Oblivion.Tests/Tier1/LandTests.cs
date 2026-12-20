using System.Numerics;
using Oblivion.Formats.Plugin;
using Oblivion.Formats.World;
using Oblivion.Tests.Support;
using static Oblivion.Tests.Support.TestFiles;

namespace Oblivion.Tests.Tier1;

[Trait( "Category", "Synthetic" )]
public class LandTests
{
	static float[] Slope()
	{
		var heights = new float[LandData.VertexCount];
		for ( int y = 0; y < LandData.Side; y++ )
			for ( int x = 0; x < LandData.Side; x++ )
				heights[y * LandData.Side + x] = 800 + x * 16 - y * 40 + (x * y % 5) * 8;
		return heights;
	}

	[Fact]
	public void HeightsRoundTripThroughTheEnginesEncoding()
	{
		var heights = Slope();
		Assert.Equal( heights, LandData.DecodeHeights( LandData.EncodeHeights( heights ) ) );
	}

	[Fact]
	public void RowStartsAccumulateDownTheFirstColumn()
	{
		var vhgt = new byte[4 + LandData.VertexCount + 3];
		BitConverter.GetBytes( 10f ).CopyTo( vhgt, 0 );
		vhgt[4] = 0;                       // (0,0) = 10
		vhgt[4 + 1] = 2;                   // (1,0) = 12
		vhgt[4 + LandData.Side] = 5;       // (0,1) = 15, relative to (0,0), not (32,0)
		vhgt[4 + LandData.Side + 1] = unchecked((byte)-1); // (1,1) = 14

		var heights = LandData.DecodeHeights( vhgt );
		Assert.Equal( 80f, heights[0] );
		Assert.Equal( 96f, heights[1] );
		Assert.Equal( 120f, heights[LandData.Side] );
		Assert.Equal( 112f, heights[LandData.Side + 1] );
		Assert.Equal( 96f, heights[2] ); // later vertices in a row keep the last value
	}

	[Fact]
	public void QuadrantsCoverTheGridAndShareEdges()
	{
		Assert.Equal( 0, LandData.PackedIndex( 0, 0 ) );
		Assert.Equal( 16, LandData.PackedIndex( 1, 0 ) );
		Assert.Equal( 16 * LandData.Side, LandData.PackedIndex( 2, 0 ) );
		Assert.Equal( LandData.VertexCount - 1, LandData.PackedIndex( 3, LandData.QuadrantVertexCount - 1 ) );

		var covered = Enumerable.Range( 0, 4 ).SelectMany( q => Enumerable.Range( 0, LandData.QuadrantVertexCount ).Select( k => LandData.PackedIndex( q, k ) ) ).Distinct().Count();
		Assert.Equal( LandData.VertexCount, covered );
	}

	[Fact]
	public void DecodesTexturesLayersAndColours()
	{
		var vtxt = new byte[16];
		BitConverter.GetBytes( (ushort)0 ).CopyTo( vtxt, 0 );
		BitConverter.GetBytes( 0.25f ).CopyTo( vtxt, 4 );
		BitConverter.GetBytes( (ushort)288 ).CopyTo( vtxt, 8 );
		BitConverter.GetBytes( 1f ).CopyTo( vtxt, 12 );

		var colors = new byte[LandData.VertexCount * 3];
		colors[3] = 200;
		var record = Record( "LAND", 0x50, 0,
			Subrecord( "DATA", Int32s( 7 ) ),
			Subrecord( "VHGT", LandData.EncodeHeights( Slope() ) ),
			Subrecord( "VCLR", colors ),
			Subrecord( "BTXT", [0x10, 0, 0, 0, 2, 0, 0xFF, 0xFF] ),
			Subrecord( "ATXT", [0x20, 0, 0, 0, 2, 0, 1, 0] ),
			Subrecord( "VTXT", vtxt ),
			Subrecord( "ATXT", [0x30, 0, 0, 0, 2, 0, 0, 0] ) );

		using var plugin = Oblivion.Formats.Plugin.PluginFile.Open( new Oblivion.Formats.IO.MemoryByteSource( Header().Concat( Group( FourCC.LAND, GroupType.Top, record ) ).ToArray() ), "t.esp" );
		var land = LandData.Decode( plugin.ReadRecord( plugin.Children( plugin.TopLevel().Single() ).Single().Offset ) );

		Assert.Equal( 7u, land.Flags );
		Assert.Equal( Slope(), land.Heights );
		Assert.Equal( 200, land.Colors[3] );
		Assert.Equal( 0x10u, land.BaseTextures[2] );
		Assert.Equal( [0x30u, 0x20u], land.Layers.Select( l => l.TextureFormId ) ); // sorted by layer index
		Assert.Equal( 0.25f, land.Layers[1].Opacity[0] );
		Assert.Equal( 1f, land.Layers[1].Opacity[288] );
		Assert.Equal( 16f, land.SampleHeight( 128, 0 ) - land.SampleHeight( 0, 0 ) ); // the slope rises 16 per vertex east
		Assert.Equal( 8f, land.SampleHeight( 64, 0 ) - land.SampleHeight( 0, 0 ) ); // bilinear between vertices
	}

	/// <summary>TESObjectLAND::LoadVerticesIntoArrays: DATA's flags gate each kind of data; a repeated layer slot is replaced.</summary>
	[Fact]
	public void DataFlagsGateTheLandsDataAndLayersReplace()
	{
		LandData Decode( uint flags, params byte[][] subrecords )
		{
			var record = Record( "LAND", 0x50, 0, [Subrecord( "DATA", Int32s( (int)flags ) ), .. subrecords] );
			using var plugin = Oblivion.Formats.Plugin.PluginFile.Open( new Oblivion.Formats.IO.MemoryByteSource( Header().Concat( Group( FourCC.LAND, GroupType.Top, record ) ).ToArray() ), "t.esp" );
			return LandData.Decode( plugin.ReadRecord( plugin.Children( plugin.TopLevel().Single() ).Single().Offset ) );
		}
		var vhgt = Subrecord( "VHGT", LandData.EncodeHeights( Slope() ) );
		var vclr = Subrecord( "VCLR", new byte[LandData.VertexCount * 3] );
		var btxt = Subrecord( "BTXT", [0x10, 0, 0, 0, 2, 0, 0xFF, 0xFF] );

		var colorsOnly = Decode( 2, vhgt, vclr, btxt );
		Assert.Null( colorsOnly.Heights );
		Assert.NotNull( colorsOnly.Colors );
		Assert.Equal( 0u, colorsOnly.BaseTextures[2] );
		var heightsOnly = Decode( 1, vhgt, vclr, btxt );
		Assert.Equal( Slope(), heightsOnly.Heights );
		Assert.Null( heightsOnly.Colors );

		static byte[] Vtxt( ushort vertex, float opacity ) => [.. BitConverter.GetBytes( vertex ), 0, 0, .. BitConverter.GetBytes( opacity )];
		var layered = Decode( 4,
			Subrecord( "ATXT", [0x20, 0, 0, 0, 1, 0, 3, 0] ), Subrecord( "VTXT", [.. Vtxt( 0, 0.5f ), .. Vtxt( 1, 0.25f )] ),
			Subrecord( "ATXT", [0x30, 0, 0, 0, 1, 0, 3, 0] ), Subrecord( "VTXT", [.. Vtxt( 0, 0.75f ), .. Vtxt( 2, -1f )] ) );
		var only = Assert.Single( layered.Layers );
		Assert.Equal( 0x30u, only.TextureFormId );
		Assert.Equal( [0.75f, 0.25f, 0f], only.Opacity[..3] );

		// a short VHGT is read zero-padded, not thrown on
		var heights = LandData.DecodeHeights( LandData.EncodeHeights( Slope() )[..100] );
		Assert.Equal( LandData.VertexCount, heights.Length );
	}

	[Fact]
	public void TerrainTrianglesFaceUpAndTileTheQuadrant()
	{
		var land = LandData.Decode( new PluginRecord( new RecordHeader( FourCC.LAND, 0, 0, 1, 0 ), Subrecord( "VHGT", LandData.EncodeHeights( new float[LandData.VertexCount] ) ), 0 ) );
		var quadrants = TerrainMesh.Build( land );

		Assert.Equal( 4, quadrants.Length );
		Assert.Equal( 16 * 16 * 2 * 3, TerrainMesh.QuadrantIndices.Length );
		var area = 0f;
		for ( int i = 0; i < TerrainMesh.QuadrantIndices.Length; i += 3 )
		{
			var a = quadrants[0].Positions[TerrainMesh.QuadrantIndices[i]];
			var b = quadrants[0].Positions[TerrainMesh.QuadrantIndices[i + 1]];
			var c = quadrants[0].Positions[TerrainMesh.QuadrantIndices[i + 2]];
			var normal = Vector3.Cross( b - a, c - a );
			Assert.True( normal.Z > 0, $"triangle {i / 3} faces down" );
			area += normal.Z / 2;
		}
		Assert.Equal( 2048f * 2048f, area );

		Assert.Equal( new Vector3( 2048, 2048, 0 ), quadrants[3].Positions[0] );
		Assert.Equal( new Vector3( 4096, 4096, 0 ), quadrants[3].Positions[^1] );
		Assert.Equal( new Vector2( 8, 8 ), quadrants[0].TexCoords[^1] ); // fLandTextureTilingMult 2: 8 repeats per quadrant
	}

	[Fact]
	public void TextureWeightsCompositeLayersOverTheBase()
	{
		var land = LandData.Decode( new PluginRecord( new RecordHeader( FourCC.LAND, 0, 0, 1, 0 ), [], 0 ) );
		land.BaseTextures[0] = 0xB;
		land.Layers.Add( new LandLayer( 0, 0, 0xA1u, Enumerable.Repeat( 1f, LandData.QuadrantVertexCount ).ToArray() ) );
		land.Layers.Add( new LandLayer( 0, 1, 0xA2u, Enumerable.Repeat( 0.25f, LandData.QuadrantVertexCount ).ToArray() ) );

		var weights = TerrainMesh.TextureWeights( land, 0 );
		Assert.Equal( 0.25f, weights[0xA2u], 4 );
		Assert.Equal( 0.75f, weights[0xA1u], 4 );
		Assert.False( weights.ContainsKey( 0xB ) ); // fully covered by layer 0
		Assert.Equal( 1f, weights.Values.Sum(), 4 );
		Assert.Equal( 0xA1u, TerrainMesh.Build( land )[0].TextureFormId ); // the texture covering most of the quadrant
	}

	[Fact]
	public void QuadrantListsItsTexturesBottomFirstWithPerVertexOpacity()
	{
		var land = LandData.Decode( new PluginRecord( new RecordHeader( FourCC.LAND, 0, 0, 1, 0 ), [], 0 ) );
		land.BaseTextures[1] = 0xB;
		var opacity = new float[LandData.QuadrantVertexCount];
		opacity[5] = 0.5f;
		opacity[6] = 1.5f; // out of range in the file: clamped
		land.Layers.Add( new LandLayer( 1, 0, 0xA1u, opacity ) );
		land.Layers.Add( new LandLayer( 1, 1, 0xA2u, Enumerable.Repeat( 0.25f, LandData.QuadrantVertexCount ).ToArray() ) );

		var quadrant = TerrainMesh.Build( land )[1];
		Assert.Equal( [0xBu, 0xA1u, 0xA2u], quadrant.Textures );
		Assert.Equal( LandData.QuadrantVertexCount * TerrainMesh.MaxAlphaLayers, quadrant.LayerOpacity.Length );
		Assert.Equal( 0.5f, quadrant.LayerOpacity[5 * TerrainMesh.MaxAlphaLayers] );      // vertex 5, layer 1
		Assert.Equal( 1f, quadrant.LayerOpacity[6 * TerrainMesh.MaxAlphaLayers] );        // clamped
		Assert.Equal( 0.25f, quadrant.LayerOpacity[5 * TerrainMesh.MaxAlphaLayers + 1] ); // vertex 5, layer 2
		Assert.Equal( 0f, quadrant.LayerOpacity[5 * TerrainMesh.MaxAlphaLayers + 2] );    // unused layer
		Assert.Equal( [0u], TerrainMesh.Build( land )[0].Textures );                       // no layers: default base only
	}

	[Fact]
	public void KeepsTheTopmostLayersBeyondTheLimit()
	{
		var land = LandData.Decode( new PluginRecord( new RecordHeader( FourCC.LAND, 0, 0, 1, 0 ), [], 0 ) );
		for ( int i = 0; i < TerrainMesh.MaxAlphaLayers + 2; i++ )
			land.Layers.Add( new LandLayer( 0, i, 0x100u + (uint)i, new float[LandData.QuadrantVertexCount] ) );

		var textures = TerrainMesh.Build( land )[0].Textures;
		Assert.Equal( TerrainMesh.MaxAlphaLayers + 1, textures.Length );
		Assert.Equal( 0x102u, textures[1] );
		Assert.Equal( 0x109u, textures[^1] );
	}

	[Theory]
	[InlineData( 0x02u, null, 0f )]        // water flag, no XCLW: sea level
	[InlineData( 0x02u, 3000f, 3000f )]    // water flag and XCLW
	[InlineData( 0x00u, 3000f, null )]     // no water flag: no water whatever XCLW says
	[InlineData( 0x02u, float.MaxValue, null )]
	public void WaterHeightFollowsTheEngine( uint flags, float? xclw, float? expected )
	{
		var cell = new CellEntry( 0, 0, 1, "c", flags, xclw, 0, -1, -1, -1, -1 );
		Assert.Equal( expected, cell.EffectiveWaterHeight );
	}
}

using System.Text;
using Oblivion.Formats.Nif;

namespace Oblivion.Tests.Tier1;

[Trait( "Category", "Synthetic" )]
public class NifTests
{
	/// <summary>A 20.0.0.5 / user version 11 NIF with one block of each type given, in order.</summary>
	static byte[] Nif( (string Type, byte[] Data)[] blocks, uint? blockCount = null )
	{
		using var stream = new MemoryStream();
		using var w = new BinaryWriter( stream );
		w.Write( "Gamebryo File Format, Version 20.0.0.5\n"u8 );
		w.Write( 0x14000005u ); w.Write( (byte)1 ); w.Write( 11u ); w.Write( blockCount ?? (uint)blocks.Length );
		w.Write( 11u ); // Bethesda stream version
		for ( int i = 0; i < 3; i++ ) { w.Write( (byte)1 ); w.Write( (byte)0 ); } // creator, export info
		w.Write( (ushort)blocks.Length );
		foreach ( var (type, _) in blocks ) { w.Write( type.Length ); w.Write( Encoding.ASCII.GetBytes( type ) ); }
		for ( int i = 0; i < blocks.Length; i++ ) w.Write( (ushort)i );
		w.Write( 0u ); // groups
		foreach ( var (_, data) in blocks ) w.Write( data );
		return stream.ToArray();
	}

	static byte[] Bytes( Action<BinaryWriter> write )
	{
		using var stream = new MemoryStream();
		using var w = new BinaryWriter( stream );
		write( w );
		return stream.ToArray();
	}

	static void ObjectNet( BinaryWriter w, string name = "" )
	{
		w.Write( name.Length ); w.Write( Encoding.ASCII.GetBytes( name ) );
		w.Write( 0u ); // extra data
		w.Write( -1 ); // controller
	}

	static byte[] Node( uint children = 0, string name = "Scene Root" ) => Bytes( w =>
	{
		ObjectNet( w, name );
		w.Write( (ushort)0 ); // flags
		for ( int i = 0; i < 3; i++ ) w.Write( 0f );
		foreach ( var m in new[] { 1f, 0, 0, 0, 1, 0, 0, 0, 1 } ) w.Write( m );
		w.Write( 1f ); // scale
		w.Write( 0u ); // properties
		w.Write( -1 ); // collision
		w.Write( children ); // children (no refs follow: callers ask for counts the data can't hold)
		w.Write( 0u ); // effects
	} );

	[Fact]
	public void ReadsAMinimalNif()
	{
		var nif = NifFile.Read( Nif( [("NiNode", Node())] ) );
		Assert.True( nif.Complete );
		Assert.Equal( "Scene Root", Assert.IsType<NifNode>( Assert.Single( nif.Blocks ) ).Name );
	}

	[Fact]
	public void RejectsCountsTheFileCantHold()
	{
		Assert.Throws<InvalidDataException>( () => NifFile.Read( Nif( [("NiNode", Node( children: 0x7FFFFFFF ))] ) ) );
		Assert.Throws<InvalidDataException>( () => NifFile.Read( Nif( [("NiNode", Node( children: 0xFFFFFFFF ))] ) ) );
		Assert.Throws<InvalidDataException>( () => NifFile.Read( Nif( [("NiNode", Node())], blockCount: 0x7FFFFFFF ) ) );
	}

	[Fact]
	public void RejectsATruncatedHeader()
	{
		var bytes = Nif( [("NiNode", Node())] );
		Assert.Throws<InvalidDataException>( () => NifFile.Read( bytes.AsSpan( 0, 60 ) ) );
	}

	[Fact]
	public void ReadsPastAnEmbeddedTexture()
	{
		var texture = Bytes( w =>
		{
			ObjectNet( w );
			w.Write( (byte)0 ); // use external: no, embedded
			w.Write( 8 ); w.Write( "grass.tga"u8[..8] ); // original file name
			w.Write( 1 ); // pixel data
			w.Write( new byte[12] ); w.Write( (byte)1 ); // format prefs, is static
			w.Write( (byte)1 ); // direct render
		} );
		var nif = NifFile.Read( Nif( [("NiSourceTexture", texture), ("NiNode", Node( name: "After" ))] ) );
		Assert.True( nif.Complete );
		var source = Assert.IsType<NifSourceTexture>( nif.Blocks[0] );
		Assert.Null( source.FileName );
		Assert.Equal( "grass.tg", source.OriginalFileName );
		Assert.Equal( 1, source.PixelDataRef );
		Assert.Equal( "After", nif.Blocks[1].Name );
	}
}

using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Oblivion.Formats.Plugin;

namespace Oblivion.Tests.Support;

/// <summary>Builders for small synthetic Oblivion files (plugins, archives, textures) used by Tier 1 tests.</summary>
public static class TestFiles
{
	public static byte[] ZlibCompress( byte[] data )
	{
		using var output = new MemoryStream();
		using ( var zlib = new ZLibStream( output, CompressionLevel.Optimal, leaveOpen: true ) )
			zlib.Write( data );
		return output.ToArray();
	}

	public static byte[] Subrecord( string type, byte[] data )
	{
		var bytes = new byte[6 + data.Length];
		Encoding.ASCII.GetBytes( type, bytes );
		BinaryPrimitives.WriteUInt16LittleEndian( bytes.AsSpan( 4 ), checked((ushort)data.Length) );
		data.CopyTo( bytes, 6 );
		return bytes;
	}

	public static byte[] ZString( string value ) => Encoding.ASCII.GetBytes( value + "\0" );

	public static byte[] Int32s( params int[] values )
	{
		var bytes = new byte[values.Length * 4];
		for ( int i = 0; i < values.Length; i++ )
			BinaryPrimitives.WriteInt32LittleEndian( bytes.AsSpan( i * 4 ), values[i] );
		return bytes;
	}

	public static byte[] Floats( params float[] values )
	{
		var bytes = new byte[values.Length * 4];
		for ( int i = 0; i < values.Length; i++ )
			BinaryPrimitives.WriteSingleLittleEndian( bytes.AsSpan( i * 4 ), values[i] );
		return bytes;
	}

	public static byte[] Record( string type, uint formId, uint flags, params byte[][] subrecords )
	{
		var data = subrecords.SelectMany( s => s ).ToArray();
		if ( (flags & RecordHeader.FlagCompressed) != 0 )
		{
			var compressed = ZlibCompress( data );
			data = new byte[4 + compressed.Length];
			BinaryPrimitives.WriteInt32LittleEndian( data, subrecords.Sum( s => s.Length ) );
			compressed.CopyTo( data, 4 );
		}

		var bytes = new byte[RecordHeader.Size + data.Length];
		Encoding.ASCII.GetBytes( type, bytes );
		BinaryPrimitives.WriteUInt32LittleEndian( bytes.AsSpan( 4 ), (uint)data.Length );
		BinaryPrimitives.WriteUInt32LittleEndian( bytes.AsSpan( 8 ), flags );
		BinaryPrimitives.WriteUInt32LittleEndian( bytes.AsSpan( 12 ), formId );
		data.CopyTo( bytes, RecordHeader.Size );
		return bytes;
	}

	public static byte[] Group( uint label, GroupType type, params byte[][] contents )
	{
		var body = contents.SelectMany( c => c ).ToArray();
		var bytes = new byte[GroupHeader.Size + body.Length];
		Encoding.ASCII.GetBytes( "GRUP", bytes );
		BinaryPrimitives.WriteUInt32LittleEndian( bytes.AsSpan( 4 ), (uint)bytes.Length );
		BinaryPrimitives.WriteUInt32LittleEndian( bytes.AsSpan( 8 ), label );
		BinaryPrimitives.WriteInt32LittleEndian( bytes.AsSpan( 12 ), (int)type );
		body.CopyTo( bytes, GroupHeader.Size );
		return bytes;
	}

	public static byte[] Header( params string[] masters )
	{
		var subs = new List<byte[]> { Subrecord( "HEDR", Floats( 1.0f ).Concat( Int32s( 0, 0 ) ).ToArray() ) };
		subs.AddRange( masters.Select( m => Subrecord( "MAST", ZString( m ) ) ) );
		return Record( "TES4", 0, 1, subs.ToArray() );
	}

	public static uint GridLabel( int x, int y ) => (uint)(ushort)(short)y | (uint)(ushort)(short)x << 16;

	/// <summary>A v103 BSA holding the given files; the ones listed in <paramref name="toggled"/> have their compression toggled.</summary>
	public static byte[] Bsa( IReadOnlyList<(string Path, byte[] Data)> files, bool compressedByDefault, ISet<string> toggled = null )
	{
		toggled ??= new HashSet<string>();
		var folders = files.GroupBy( f => Path.GetDirectoryName( f.Path )!.Replace( '/', '\\' ) ).ToList();
		int folderNames = folders.Sum( f => f.Key.Length + 1 );
		int fileNames = files.Sum( f => Path.GetFileName( f.Path ).Length + 1 );

		using var stream = new MemoryStream();
		using var w = new BinaryWriter( stream );
		w.Write( 0x00415342u ); w.Write( 103u ); w.Write( 36u );
		w.Write( 0x3u | (compressedByDefault ? 0x4u : 0) );
		w.Write( folders.Count ); w.Write( files.Count ); w.Write( folderNames ); w.Write( fileNames ); w.Write( 0u );

		long folderRecords = stream.Position;
		foreach ( var _ in folders ) { w.Write( 0ul ); w.Write( 0 ); w.Write( 0 ); }

		var fileRecordPositions = new List<(long Position, string Path, byte[] Data)>();
		for ( int i = 0; i < folders.Count; i++ )
		{
			long position = stream.Position;
			stream.Position = folderRecords + i * 16 + 8;
			w.Write( folders[i].Count() ); w.Write( (int)position );
			stream.Position = position;
			w.Write( (byte)(folders[i].Key.Length + 1) ); w.Write( Encoding.ASCII.GetBytes( folders[i].Key ) ); w.Write( (byte)0 );
			foreach ( var (path, data) in folders[i] )
			{
				fileRecordPositions.Add( (stream.Position, path, data) );
				w.Write( 0ul ); w.Write( 0u ); w.Write( 0u );
			}
		}

		foreach ( var folder in folders )
			foreach ( var (path, _) in folder ) { w.Write( Encoding.ASCII.GetBytes( Path.GetFileName( path ) ) ); w.Write( (byte)0 ); }

		foreach ( var (position, path, data) in fileRecordPositions )
		{
			bool toggle = toggled.Contains( path );
			bool compressed = compressedByDefault != toggle;
			byte[] stored = data;
			if ( compressed )
			{
				var deflated = ZlibCompress( data );
				stored = new byte[4 + deflated.Length];
				BinaryPrimitives.WriteInt32LittleEndian( stored, data.Length );
				deflated.CopyTo( stored, 4 );
			}
			long offset = stream.Position;
			w.Write( stored );
			long end = stream.Position;
			stream.Position = position + 8;
			w.Write( (uint)stored.Length | (toggle ? 0x40000000u : 0) );
			w.Write( (uint)offset );
			stream.Position = end;
		}

		return stream.ToArray();
	}

	public static byte[] DdsHeader( int width, int height, int mips, string fourCC = null, int bitCount = 0, uint r = 0, uint g = 0, uint b = 0, uint a = 0 )
	{
		var bytes = new byte[128];
		var s = bytes.AsSpan();
		BinaryPrimitives.WriteUInt32LittleEndian( s, 0x20534444 );
		BinaryPrimitives.WriteInt32LittleEndian( s[4..], 124 );
		BinaryPrimitives.WriteInt32LittleEndian( s[12..], height );
		BinaryPrimitives.WriteInt32LittleEndian( s[16..], width );
		BinaryPrimitives.WriteInt32LittleEndian( s[28..], mips );
		BinaryPrimitives.WriteInt32LittleEndian( s[76..], 32 );
		if ( fourCC is not null )
		{
			BinaryPrimitives.WriteUInt32LittleEndian( s[80..], 0x4 );
			Encoding.ASCII.GetBytes( fourCC, bytes.AsSpan( 84 ) );
		}
		else
		{
			BinaryPrimitives.WriteUInt32LittleEndian( s[80..], 0x40 | (a != 0 ? 1u : 0) );
			BinaryPrimitives.WriteInt32LittleEndian( s[88..], bitCount );
			BinaryPrimitives.WriteUInt32LittleEndian( s[92..], r );
			BinaryPrimitives.WriteUInt32LittleEndian( s[96..], g );
			BinaryPrimitives.WriteUInt32LittleEndian( s[100..], b );
			BinaryPrimitives.WriteUInt32LittleEndian( s[104..], a );
		}
		return bytes;
	}
}

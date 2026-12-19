using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Oblivion.Formats.IO;

namespace Oblivion.Formats.Bsa;

/// <summary>One file inside a BSA.</summary>
public sealed class BsaFile
{
	internal BsaFile( BsaArchive archive, string path, ulong hash, uint rawSize, uint offset )
	{
		Archive = archive;
		Path = path;
		Hash = hash;
		RawSize = rawSize;
		Offset = offset;
	}

	public BsaArchive Archive { get; }

	/// <summary>Normalised path: lower case, forward slashes, e.g. <c>textures/landscape/grass01.dds</c>.</summary>
	public string Path { get; }

	public ulong Hash { get; }
	internal uint RawSize { get; }
	internal uint Offset { get; }

	/// <summary>Bytes stored in the archive (compressed size when compressed).</summary>
	public int StoredSize => (int)(RawSize & ~BsaArchive.CompressionToggle);

	public bool IsCompressed => Archive.DefaultCompressed != ((RawSize & BsaArchive.CompressionToggle) != 0);

	public byte[] Read() => Archive.Read( this );
}

/// <summary>
/// Bethesda archive, version 103 (Oblivion). Version 104 (Fallout 3 / Skyrim LE) differs only in the embedded-name flag,
/// so it is accepted too. Layout: 36-byte header, folder records (16 bytes), per-folder name + file records, file name block.
/// </summary>
public sealed class BsaArchive : IDisposable
{
	public const uint Magic = 0x00415342; // "BSA\0"
	public const uint VersionOblivion = 103;
	public const uint VersionFallout3 = 104;

	public const uint FlagHasFolderNames = 0x1;
	public const uint FlagHasFileNames = 0x2;
	public const uint FlagCompressed = 0x4;
	public const uint FlagEmbeddedFileNames = 0x100; // only meaningful from v104

	internal const uint CompressionToggle = 0x40000000;

	readonly IByteSource _source;
	readonly Dictionary<string, BsaFile> _files = new( StringComparer.Ordinal );

	BsaArchive( IByteSource source, string name )
	{
		_source = source;
		Name = name;
	}

	public string Name { get; }
	public uint Version { get; private set; }
	public uint ArchiveFlags { get; private set; }
	public uint FileFlags { get; private set; }
	public bool DefaultCompressed => (ArchiveFlags & FlagCompressed) != 0;

	public IReadOnlyCollection<BsaFile> Files => _files.Values;

	public static BsaArchive Open( string path ) => Open( new FileByteSource( path ), System.IO.Path.GetFileName( path ) );

	public static BsaArchive Open( IByteSource source, string name )
	{
		var archive = new BsaArchive( source, name );
		try
		{
			archive.ReadDirectory();
			return archive;
		}
		catch
		{
			archive.Dispose();
			throw;
		}
	}

	/// <summary>Normalises a game path: lower case, forward slashes, no leading slash.</summary>
	public static string NormalizePath( string path ) => path.Replace( '\\', '/' ).TrimStart( '/' ).ToLowerInvariant();

	public bool TryGet( string path, out BsaFile file ) => _files.TryGetValue( NormalizePath( path ), out file );

	void ReadDirectory()
	{
		Span<byte> header = stackalloc byte[36];
		_source.Read( 0, header );

		if ( BinaryPrimitives.ReadUInt32LittleEndian( header ) != Magic )
			throw new InvalidDataException( $"{Name}: not a BSA archive" );

		Version = BinaryPrimitives.ReadUInt32LittleEndian( header[4..] );
		if ( Version != VersionOblivion && Version != VersionFallout3 )
			throw new NotSupportedException( $"{Name}: BSA version {Version} is not supported (expected 103)" );

		var folderRecordOffset = BinaryPrimitives.ReadUInt32LittleEndian( header[8..] );
		ArchiveFlags = BinaryPrimitives.ReadUInt32LittleEndian( header[12..] );
		var folderCount = BinaryPrimitives.ReadInt32LittleEndian( header[16..] );
		var fileCount = BinaryPrimitives.ReadInt32LittleEndian( header[20..] );
		var totalFolderNameLength = BinaryPrimitives.ReadInt32LittleEndian( header[24..] );
		var totalFileNameLength = BinaryPrimitives.ReadInt32LittleEndian( header[28..] );
		FileFlags = BinaryPrimitives.ReadUInt32LittleEndian( header[32..] );

		if ( folderCount < 0 || fileCount < 0 || totalFolderNameLength < 0 || totalFileNameLength < 0 )
			throw new InvalidDataException( $"{Name}: corrupt header counts" );

		bool folderNames = (ArchiveFlags & FlagHasFolderNames) != 0;
		bool fileNames = (ArchiveFlags & FlagHasFileNames) != 0;
		if ( !folderNames || !fileNames )
			throw new NotSupportedException( $"{Name}: archives without folder and file names are not supported" );

		// Folder records, then each folder's name and file records, then the file name block: read them in one go.
		long directoryStart = folderRecordOffset;
		long directoryLength = (long)folderCount * 16 + totalFolderNameLength + folderCount + (long)fileCount * 16 + totalFileNameLength;
		var directory = _source.ReadBytes( directoryStart, checked((int)directoryLength) );
		var span = directory.AsSpan();

		var folders = new (ulong Hash, int Count)[folderCount];
		for ( int i = 0; i < folderCount; i++ )
		{
			var record = span.Slice( i * 16, 16 );
			folders[i] = (BinaryPrimitives.ReadUInt64LittleEndian( record ), BinaryPrimitives.ReadInt32LittleEndian( record[8..] ));
		}

		int position = folderCount * 16;
		var pending = new List<(string Folder, ulong Hash, uint Size, uint Offset)>( fileCount );
		foreach ( var (_, count) in folders )
		{
			int nameLength = span[position++];
			var folder = Encoding.ASCII.GetString( span.Slice( position, Math.Max( 0, nameLength - 1 ) ) );
			position += nameLength;

			for ( int i = 0; i < count; i++ )
			{
				var record = span.Slice( position, 16 );
				pending.Add( (folder, BinaryPrimitives.ReadUInt64LittleEndian( record ), BinaryPrimitives.ReadUInt32LittleEndian( record[8..] ), BinaryPrimitives.ReadUInt32LittleEndian( record[12..] )) );
				position += 16;
			}
		}

		if ( pending.Count != fileCount )
			throw new InvalidDataException( $"{Name}: folder records list {pending.Count} files, header says {fileCount}" );

		var names = span.Slice( position, totalFileNameLength );
		int nameStart = 0;
		foreach ( var (folder, hash, size, offset) in pending )
		{
			int end = names[nameStart..].IndexOf( (byte)0 );
			if ( end < 0 )
				throw new InvalidDataException( $"{Name}: file name block ended early" );
			var fileName = Encoding.ASCII.GetString( names.Slice( nameStart, end ) );
			nameStart += end + 1;

			var path = NormalizePath( folder.Length > 0 ? $"{folder}/{fileName}" : fileName );
			_files[path] = new BsaFile( this, path, hash, size, offset );
		}
	}

	internal byte[] Read( BsaFile file )
	{
		long offset = file.Offset;
		int size = file.StoredSize;

		if ( Version >= VersionFallout3 && (ArchiveFlags & FlagEmbeddedFileNames) != 0 )
		{
			Span<byte> length = stackalloc byte[1];
			_source.Read( offset, length );
			offset += 1 + length[0];
			size -= 1 + length[0];
		}

		if ( !file.IsCompressed )
			return _source.ReadBytes( offset, size );

		var stored = _source.ReadBytes( offset, size );
		if ( stored.Length < 4 )
			throw new InvalidDataException( $"{Name}/{file.Path}: compressed entry too small" );

		var uncompressedSize = BinaryPrimitives.ReadInt32LittleEndian( stored );
		return Zlib.Inflate( stored.AsSpan( 4 ), uncompressedSize, $"{Name}/{file.Path}" );
	}

	public void Dispose() => _source.Dispose();
}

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
	public int StoredSize => (int)(RawSize & BsaArchive.SizeMask);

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
	/// <summary>The size bits of a file record's size: bit 30 toggles compression, bit 31 is unused.</summary>
	internal const uint SizeMask = 0x3FFFFFFF;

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
	public static string NormalizePath( string path )
	{
		// most lookups are already normal: return them without allocating
		bool normal = path.Length == 0 || path[0] != '/';
		foreach ( char c in path )
			if ( c == '\\' || c is >= 'A' and <= 'Z' || c > 0x7F ) { normal = false; break; }
		return normal ? path : path.Replace( '\\', '/' ).TrimStart( '/' ).ToLowerInvariant();
	}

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
		if ( directoryLength > int.MaxValue || directoryStart > _source.Length - directoryLength )
			throw new InvalidDataException( $"{Name}: directory of {directoryLength} bytes at 0x{directoryStart:X} is past the end of the archive" );
		var directory = _source.ReadBytes( directoryStart, (int)directoryLength );
		var span = directory.AsSpan();

		var folders = new (ulong Hash, int Count, uint Offset)[folderCount];
		long listed = 0;
		for ( int i = 0; i < folderCount; i++ )
		{
			var record = span.Slice( i * 16, 16 );
			int count = BinaryPrimitives.ReadInt32LittleEndian( record[8..] );
			listed += count;
			if ( count < 0 || listed > fileCount )
				throw new InvalidDataException( $"{Name}: folder {i} lists {count} files, more than the header's {fileCount}" );
			folders[i] = (BinaryPrimitives.ReadUInt64LittleEndian( record ), count, BinaryPrimitives.ReadUInt32LittleEndian( record[12..] ));
		}
		if ( listed != fileCount )
			throw new InvalidDataException( $"{Name}: folder records list {listed} files, header says {fileCount}" );

		// The file name block sits after every folder's name and file records
		int namesStart = span.Length - totalFileNameLength;
		int position = folderCount * 16;
		var pending = new List<(string Folder, ulong Hash, uint Size, uint Offset)>( fileCount );
		for ( int f = 0; f < folders.Length; f++ )
		{
			// a folder record's offset points at its name, plus the file name block's length (the writer's quirk)
			long at = directoryStart + position;
			if ( folders[f].Offset != at + totalFileNameLength && folders[f].Offset != at )
				throw new InvalidDataException( $"{Name}: folder {f} record points at 0x{folders[f].Offset:X}, its data is at 0x{at:X}" );

			if ( position >= namesStart )
				throw new InvalidDataException( $"{Name}: folder {f} name is past the directory" );
			int nameLength = span[position++];
			if ( nameLength > namesStart - position || (long)folders[f].Count * 16 > namesStart - position - nameLength )
				throw new InvalidDataException( $"{Name}: folder {f} runs past the directory" );
			var folder = Encoding.ASCII.GetString( span.Slice( position, Math.Max( 0, nameLength - 1 ) ) );
			position += nameLength;

			for ( int i = 0; i < folders[f].Count; i++ )
			{
				var record = span.Slice( position, 16 );
				pending.Add( (folder, BinaryPrimitives.ReadUInt64LittleEndian( record ), BinaryPrimitives.ReadUInt32LittleEndian( record[8..] ), BinaryPrimitives.ReadUInt32LittleEndian( record[12..] )) );
				position += 16;
			}
		}

		if ( position != namesStart )
			throw new InvalidDataException( $"{Name}: folder names and records take {position - folderCount * 16} bytes, the header says {namesStart - folderCount * 16}" );

		var names = span.Slice( namesStart, totalFileNameLength );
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
			if ( size < 0 )
				throw new InvalidDataException( $"{Name}/{file.Path}: embedded name is longer than the entry" );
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

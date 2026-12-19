using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using Oblivion.Formats.IO;

namespace Oblivion.Formats.Plugin;

/// <summary>
/// An Oblivion plugin (.esm / .esp): a TES4 header record followed by top-level groups. Records are read on demand
/// by offset, so opening a 270 MB master costs only the header.
/// </summary>
public sealed class PluginFile : IDisposable
{
	readonly IByteSource _source;
	readonly List<string> _masters = new();

	PluginFile( IByteSource source, string name )
	{
		_source = source;
		Name = name;
	}

	public string Name { get; }
	public long Length => _source.Length;
	public float Version { get; private set; }
	public int RecordCount { get; private set; }
	public uint HeaderFlags { get; private set; }
	public bool IsMaster => (HeaderFlags & 1) != 0;
	public IReadOnlyList<string> Masters => _masters;

	/// <summary>Offset of the first top-level group (just past the TES4 record).</summary>
	public long FirstGroupOffset { get; private set; }

	public static PluginFile Open( string path ) => Open( new FileByteSource( path ), Path.GetFileName( path ) );

	public static PluginFile Open( IByteSource source, string name )
	{
		var plugin = new PluginFile( source, name );
		try
		{
			plugin.ReadHeader();
			return plugin;
		}
		catch
		{
			plugin.Dispose();
			throw;
		}
	}

	void ReadHeader()
	{
		var header = ReadRecordHeader( 0 );
		if ( header.Type != FourCC.TES4 )
			throw new InvalidDataException( $"{Name}: not an Oblivion plugin (first record is {header.TypeName})" );

		HeaderFlags = header.Flags;
		var record = ReadRecord( 0 );
		foreach ( var sub in record.Subrecords )
		{
			if ( sub.Type == FourCC.HEDR && sub.Data.Length >= 8 )
			{
				Version = sub.AsSingle();
				RecordCount = sub.AsInt32( 4 );
			}
			else if ( sub.Type == FourCC.MAST )
			{
				_masters.Add( sub.AsString() );
			}
		}

		FirstGroupOffset = RecordHeader.Size + header.DataSize;
	}

	public RecordHeader ReadRecordHeader( long offset )
	{
		Span<byte> bytes = stackalloc byte[RecordHeader.Size];
		_source.Read( offset, bytes );
		return RecordHeader.Read( bytes );
	}

	public PluginEntry ReadEntry( long offset )
	{
		Span<byte> bytes = stackalloc byte[RecordHeader.Size];
		_source.Read( offset, bytes );
		var type = BinaryPrimitives.ReadUInt32LittleEndian( bytes );
		if ( type == FourCC.GRUP )
		{
			var group = GroupHeader.Read( bytes );
			if ( group.GroupSize < GroupHeader.Size )
				throw new InvalidDataException( $"{Name}: group at 0x{offset:X} has invalid size {group.GroupSize}" );
			return new PluginEntry( offset, true, default, group );
		}
		return new PluginEntry( offset, false, RecordHeader.Read( bytes ), default );
	}

	/// <summary>Reads a record and its data, decompressed if needed.</summary>
	public PluginRecord ReadRecord( long offset )
	{
		var header = ReadRecordHeader( offset );
		if ( header.Type == FourCC.GRUP )
			throw new InvalidDataException( $"{Name}: 0x{offset:X} is a group, not a record" );

		var raw = _source.ReadBytes( offset + RecordHeader.Size, checked((int)header.DataSize) );
		if ( !header.IsCompressed )
			return new PluginRecord( header, raw, offset );

		if ( raw.Length < 4 )
			throw new InvalidDataException( $"{Name}: compressed record {header.TypeName} {header.FormId:X8} is too small" );
		var size = BinaryPrimitives.ReadInt32LittleEndian( raw );
		var data = Zlib.Inflate( raw.AsSpan( 4 ), size, $"{Name} {header.TypeName} {header.FormId:X8}" );
		return new PluginRecord( header, data, offset );
	}

	/// <summary>The top-level groups, in file order.</summary>
	public IEnumerable<PluginEntry> TopLevel() => Range( FirstGroupOffset, _source.Length );

	/// <summary>The entries directly inside a group.</summary>
	public IEnumerable<PluginEntry> Children( PluginEntry group )
	{
		if ( !group.IsGroup )
			throw new ArgumentException( "not a group", nameof( group ) );
		return Range( group.Offset + GroupHeader.Size, group.Offset + group.Group.GroupSize );
	}

	IEnumerable<PluginEntry> Range( long start, long end )
	{
		if ( end > _source.Length )
			throw new InvalidDataException( $"{Name}: group ends at 0x{end:X}, past the end of the file" );

		var offset = start;
		while ( offset < end )
		{
			var entry = ReadEntry( offset );
			yield return entry;
			offset += entry.TotalSize;
		}
	}

	/// <summary>The top-level group holding records of a type (e.g. <c>LTEX</c>), if present.</summary>
	public PluginEntry? FindTopGroup( uint recordType )
	{
		foreach ( var entry in TopLevel() )
			if ( entry.IsGroup && entry.Group.Type == GroupType.Top && entry.Group.Label == recordType )
				return entry;
		return null;
	}

	public void Dispose() => _source.Dispose();
}

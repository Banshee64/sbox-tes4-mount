using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Oblivion.Formats.Plugin;

/// <summary>Oblivion's 20-byte record header: type, data size, flags, FormID, version-control info.</summary>
public readonly record struct RecordHeader( uint Type, uint DataSize, uint Flags, uint FormId, uint VersionControl )
{
	public const int Size = 20;

	public const uint FlagDeleted = 0x00000020;
	public const uint FlagPersistent = 0x00000400;
	public const uint FlagInitiallyDisabled = 0x00000800;
	public const uint FlagCompressed = 0x00040000;

	public string TypeName => FourCC.ToString( Type );
	public bool IsCompressed => (Flags & FlagCompressed) != 0;
	public bool IsDeleted => (Flags & FlagDeleted) != 0;

	public static RecordHeader Read( ReadOnlySpan<byte> bytes ) => new(
		BinaryPrimitives.ReadUInt32LittleEndian( bytes ),
		BinaryPrimitives.ReadUInt32LittleEndian( bytes[4..] ),
		BinaryPrimitives.ReadUInt32LittleEndian( bytes[8..] ),
		BinaryPrimitives.ReadUInt32LittleEndian( bytes[12..] ),
		BinaryPrimitives.ReadUInt32LittleEndian( bytes[16..] ) );
}

/// <summary>Group (GRUP) types in Oblivion plugins.</summary>
public enum GroupType
{
	Top = 0,
	WorldChildren = 1,
	InteriorCellBlock = 2,
	InteriorCellSubBlock = 3,
	ExteriorCellBlock = 4,
	ExteriorCellSubBlock = 5,
	CellChildren = 6,
	TopicChildren = 7,
	CellPersistentChildren = 8,
	CellTemporaryChildren = 9,
	CellVisibleDistantChildren = 10,
}

/// <summary>Oblivion's 20-byte group header. <see cref="GroupSize"/> includes the header itself.</summary>
public readonly record struct GroupHeader( uint GroupSize, uint Label, GroupType Type, uint Stamp )
{
	public const int Size = 20;

	public static GroupHeader Read( ReadOnlySpan<byte> bytes ) => new(
		BinaryPrimitives.ReadUInt32LittleEndian( bytes[4..] ),
		BinaryPrimitives.ReadUInt32LittleEndian( bytes[8..] ),
		(GroupType)BinaryPrimitives.ReadInt32LittleEndian( bytes[12..] ),
		BinaryPrimitives.ReadUInt32LittleEndian( bytes[16..] ) );

	/// <summary>For exterior block / sub-block groups: the grid coordinates in the label (Y then X, two int16s).</summary>
	public (int X, int Y) GridLabel => ((short)(Label >> 16), (short)(Label & 0xFFFF));
}

/// <summary>A record or a group inside a plugin, with its file offset.</summary>
public readonly record struct PluginEntry( long Offset, bool IsGroup, RecordHeader Record, GroupHeader Group )
{
	/// <summary>Total bytes the entry occupies, header included.</summary>
	public long TotalSize => IsGroup ? Group.GroupSize : RecordHeader.Size + Record.DataSize;
}

public readonly record struct Subrecord( uint Type, ReadOnlyMemory<byte> Data )
{
	public string TypeName => FourCC.ToString( Type );
	public ReadOnlySpan<byte> Span => Data.Span;

	/// <summary>A zero-terminated (or unterminated) Windows-1252/ASCII string.</summary>
	public string AsString()
	{
		var span = Data.Span;
		var end = span.IndexOf( (byte)0 );
		if ( end >= 0 ) span = span[..end];
		return Encoding.Latin1.GetString( span );
	}

	public uint AsUInt32() => BinaryPrimitives.ReadUInt32LittleEndian( Data.Span );
	public int AsInt32( int offset = 0 ) => BinaryPrimitives.ReadInt32LittleEndian( Data.Span[offset..] );
	public float AsSingle( int offset = 0 ) => BinaryPrimitives.ReadSingleLittleEndian( Data.Span[offset..] );
}

/// <summary>A record with its (decompressed) data.</summary>
public sealed class PluginRecord
{
	public PluginRecord( RecordHeader header, byte[] data, long offset )
	{
		Header = header;
		Data = data;
		Offset = offset;
	}

	public RecordHeader Header { get; }
	public byte[] Data { get; }
	public long Offset { get; }

	public uint Type => Header.Type;
	public uint FormId => Header.FormId;

	/// <summary>Subrecords in order. <c>XXXX</c> size overrides are applied and not returned.</summary>
	public IEnumerable<Subrecord> Subrecords
	{
		get
		{
			int position = 0;
			uint pendingSize = 0;
			while ( position + 6 <= Data.Length )
			{
				var type = BinaryPrimitives.ReadUInt32LittleEndian( Data.AsSpan( position ) );
				int size = BinaryPrimitives.ReadUInt16LittleEndian( Data.AsSpan( position + 4 ) );
				position += 6;

				if ( pendingSize != 0 )
				{
					size = checked((int)pendingSize);
					pendingSize = 0;
				}

				if ( position + size > Data.Length )
					throw new InvalidDataException( $"{FourCC.ToString( Type )} {FormId:X8}: subrecord {FourCC.ToString( type )} overruns the record" );

				if ( type == FourCC.XXXX )
				{
					pendingSize = BinaryPrimitives.ReadUInt32LittleEndian( Data.AsSpan( position ) );
					position += size;
					continue;
				}

				yield return new Subrecord( type, new ReadOnlyMemory<byte>( Data, position, size ) );
				position += size;
			}
		}
	}

	public Subrecord? Find( uint type )
	{
		foreach ( var sub in Subrecords )
			if ( sub.Type == type )
				return sub;
		return null;
	}

	public string EditorId => Find( FourCC.EDID )?.AsString();
}

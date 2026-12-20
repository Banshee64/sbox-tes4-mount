using System;
using System.IO;
using Microsoft.Win32.SafeHandles;

namespace Oblivion.Formats.IO;

/// <summary>
/// Random-access, thread-safe reads from a file or buffer. Archives and plugins are read from many loader threads at once,
/// so readers never share a stream position.
/// </summary>
public interface IByteSource : IDisposable
{
	long Length { get; }

	/// <summary>Fills <paramref name="destination"/> from <paramref name="offset"/>; throws if the source ends first.</summary>
	void Read( long offset, Span<byte> destination );
}

/// <summary>A file read with positional reads (pread), safe to call from any thread.</summary>
public sealed class FileByteSource : IByteSource
{
	readonly SafeFileHandle _handle;

	public FileByteSource( string path )
	{
		Path = path;
		_handle = File.OpenHandle( path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess );
		Length = RandomAccess.GetLength( _handle );
	}

	public string Path { get; }
	public long Length { get; }

	public void Read( long offset, Span<byte> destination )
	{
		if ( offset < 0 || offset > Length - destination.Length )
			throw new EndOfStreamException( $"{Path}: read of {destination.Length} bytes at 0x{offset:X} is past the end (0x{Length:X})" );

		while ( destination.Length > 0 )
		{
			var read = RandomAccess.Read( _handle, destination, offset );
			if ( read <= 0 )
				throw new EndOfStreamException( $"{Path}: unexpected end of file at 0x{offset:X}" );
			destination = destination[read..];
			offset += read;
		}
	}

	public void Dispose() => _handle.Dispose();
}

/// <summary>A source over a stream that cannot do positional reads (e.g. a virtual filesystem); reads are serialised.</summary>
public sealed class StreamByteSource( Stream stream ) : IByteSource
{
	readonly object _lock = new();

	public long Length { get; } = stream.Length;

	public void Read( long offset, Span<byte> destination )
	{
		if ( offset < 0 || offset > Length - destination.Length )
			throw new EndOfStreamException( $"read of {destination.Length} bytes at 0x{offset:X} is past the end (0x{Length:X})" );

		lock ( _lock )
		{
			stream.Position = offset;
			stream.ReadExactly( destination );
		}
	}

	public void Dispose() => stream.Dispose();
}

/// <summary>An in-memory source, for tests and small files.</summary>
public sealed class MemoryByteSource( byte[] data ) : IByteSource
{
	public long Length => data.LongLength;

	public void Read( long offset, Span<byte> destination )
	{
		if ( offset < 0 || offset > data.LongLength - destination.Length )
			throw new EndOfStreamException( $"read of {destination.Length} bytes at 0x{offset:X} is past the end (0x{data.LongLength:X})" );
		data.AsSpan( checked((int)offset), destination.Length ).CopyTo( destination );
	}

	public void Dispose() { }
}

public static class ByteSourceExtensions
{
	/// <summary>Reads <paramref name="count"/> bytes at <paramref name="offset"/>, checking the range before allocating.</summary>
	public static byte[] ReadBytes( this IByteSource source, long offset, int count )
	{
		if ( count < 0 || offset < 0 || offset > source.Length - count )
			throw new EndOfStreamException( $"read of {count} bytes at 0x{offset:X} is past the end (0x{source.Length:X})" );
		var bytes = GC.AllocateUninitializedArray<byte>( count );
		source.Read( offset, bytes );
		return bytes;
	}
}

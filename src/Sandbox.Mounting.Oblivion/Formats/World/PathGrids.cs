using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using Oblivion.Formats.Plugin;

namespace Oblivion.Formats.World;

/// <summary>
/// A cell's path grid (PGRD): the hand-placed points actors walk between, joined by connections. Oblivion's AI picks
/// wander and patrol destinations from these; it has no navmesh. Positions are world coordinates in game units.
/// </summary>
public sealed class PathGrid
{
	public System.Numerics.Vector3[] Points { get; init; } = [];
	/// <summary>Each point's connected points, by index.</summary>
	public int[][] Links { get; init; } = [];
	/// <summary>Connections to points of neighbouring cells (PGRI): a local point and the position it joins.</summary>
	public (int Point, System.Numerics.Vector3 Target)[] External { get; init; } = [];

	static readonly uint PGRD = FourCC.Of( "PGRD" ), DATA = FourCC.Of( "DATA" ), PGRP = FourCC.Of( "PGRP" ),
		PGRR = FourCC.Of( "PGRR" ), PGRI = FourCC.Of( "PGRI" );

	/// <summary>The path grid in a cell's children group, if it has one.</summary>
	public static PathGrid Read( PluginFile plugin, long groupOffset )
	{
		if ( groupOffset < 0 ) return null;
		foreach ( var entry in plugin.Children( plugin.ReadEntry( groupOffset ) ) )
		{
			if ( entry.IsGroup || entry.Record.Type != PGRD || entry.Record.IsDeleted ) continue;
			return Parse( plugin.ReadRecord( entry.Offset ) );
		}
		return null;
	}

	public static PathGrid Parse( PluginRecord record )
	{
		var pointData = (record.Find( PGRP )?.Data ?? default).Span;
		int count = pointData.Length / 16;
		var points = new System.Numerics.Vector3[count];
		var connections = new int[count];
		for ( int i = 0; i < count; i++ )
		{
			var p = pointData.Slice( i * 16, 16 );
			points[i] = new System.Numerics.Vector3( BinaryPrimitives.ReadSingleLittleEndian( p ), BinaryPrimitives.ReadSingleLittleEndian( p[4..] ), BinaryPrimitives.ReadSingleLittleEndian( p[8..] ) );
			connections[i] = p[12];
		}

		// PGRR: each point's connections in point order, as 16-bit indices
		var links = new int[count][];
		var linkData = (record.Find( PGRR )?.Data ?? default).Span;
		int at = 0;
		for ( int i = 0; i < count; i++ )
		{
			var list = new List<int>( connections[i] );
			for ( int c = 0; c < connections[i] && at + 2 <= linkData.Length; c++, at += 2 )
			{
				int target = BinaryPrimitives.ReadUInt16LittleEndian( linkData[at..] );
				if ( target < count && target != i ) list.Add( target );
			}
			links[i] = list.ToArray();
		}

		// PGRI: local point (16-bit, padded), then the position in the neighbouring cell
		var external = new List<(int, System.Numerics.Vector3)>();
		var interData = (record.Find( PGRI )?.Data ?? default).Span;
		for ( int o = 0; o + 16 <= interData.Length; o += 16 )
		{
			int point = BinaryPrimitives.ReadUInt16LittleEndian( interData[o..] );
			if ( point >= count ) continue;
			external.Add( (point, new System.Numerics.Vector3( BinaryPrimitives.ReadSingleLittleEndian( interData[(o + 4)..] ),
				BinaryPrimitives.ReadSingleLittleEndian( interData[(o + 8)..] ), BinaryPrimitives.ReadSingleLittleEndian( interData[(o + 12)..] ) )) );
		}
		return new PathGrid { Points = points, Links = links, External = external.ToArray() };
	}
}

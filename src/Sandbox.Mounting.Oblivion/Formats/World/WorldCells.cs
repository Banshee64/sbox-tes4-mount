using System;
using System.Collections.Generic;
using System.IO;
using Oblivion.Formats.Plugin;

namespace Oblivion.Formats.World;

/// <summary>An exterior cell of a worldspace, with the offsets needed to load its contents later.</summary>
public sealed record CellEntry(
	int X,
	int Y,
	uint FormId,
	string EditorId,
	uint Flags,
	float? WaterHeight,
	long RecordOffset,
	long LandOffset,
	long TemporaryGroupOffset,
	long PersistentGroupOffset,
	long VisibleDistantGroupOffset,
	uint WaterTypeFormId = 0,   // XCWT: the cell's own water type, else the worldspace's
	uint[] Regions = null )     // XCLR: the regions over the cell (its TESRegionList)
{
	public const float Size = 4096f;

	public bool HasLand => LandOffset >= 0;
	public bool HasWater => (Flags & 0x02) != 0;

	/// <summary>
	/// The height of the cell's water in game units, or null for none: a cell with the water flag and no XCLW is at 0
	/// (ExtraDataList::GetWaterHeight); without the flag it has none. Absurd heights (unset FLT_MAX markers) count as none.
	/// </summary>
	public float? EffectiveWaterHeight => !HasWater ? null
		: WaterHeight is not { } h ? 0f
		: float.IsFinite( h ) && MathF.Abs( h ) < 1e6f ? h : null;
}

/// <summary>
/// The exterior cell grid of one worldspace, indexed from its World Children group:
/// WRLD → GRUP(1) → [persistent CELL + GRUP(6)], GRUP(4 block) → GRUP(5 sub-block) → CELL + GRUP(6 children) → GRUP(8/9/10).
/// Only record headers and the small CELL records are read; LAND and references are loaded later by offset.
/// </summary>
public sealed class WorldCells
{
	static readonly uint XCLR = FourCC.Of( "XCLR" );
	readonly Dictionary<(int X, int Y), CellEntry> _cells = new();

	WorldCells( WorldSpace world ) => World = world;

	public WorldSpace World { get; }

	/// <summary>The world's persistent cell (holds persistent references for the whole worldspace), if any.</summary>
	public CellEntry PersistentCell { get; private set; }

	public IReadOnlyCollection<CellEntry> Cells => _cells.Values;
	public int Count => _cells.Count;
	public int MinX { get; private set; } = int.MaxValue;
	public int MinY { get; private set; } = int.MaxValue;
	public int MaxX { get; private set; } = int.MinValue;
	public int MaxY { get; private set; } = int.MinValue;

	public bool TryGet( int x, int y, out CellEntry cell ) => _cells.TryGetValue( (x, y), out cell );

	/// <summary>The cell containing a point in game units.</summary>
	public static (int X, int Y) CellAt( float x, float y ) => ((int)MathF.Floor( x / CellEntry.Size ), (int)MathF.Floor( y / CellEntry.Size ));

	public static WorldCells Index( PluginFile plugin, WorldSpace world )
	{
		if ( world.ChildrenGroupOffset < 0 )
			throw new InvalidDataException( $"{plugin.Name}: worldspace {world.EditorId} has no children group" );

		var result = new WorldCells( world );
		var children = plugin.ReadEntry( world.ChildrenGroupOffset );
		result.Walk( plugin, children, worldLevel: true );
		return result;
	}

	void Walk( PluginFile plugin, PluginEntry group, bool worldLevel )
	{
		PluginRecord cell = null;
		foreach ( var entry in plugin.Children( group ) )
		{
			if ( !entry.IsGroup )
			{
				if ( entry.Record.Type == FourCC.CELL )
				{
					if ( cell is not null )
						AddCell( plugin, cell, null, worldLevel );
					cell = plugin.ReadRecord( entry.Offset );
				}
				continue;
			}

			switch ( entry.Group.Type )
			{
				case GroupType.ExteriorCellBlock:
				case GroupType.ExteriorCellSubBlock:
					if ( cell is not null )
					{
						AddCell( plugin, cell, null, worldLevel );
						cell = null;
					}
					Walk( plugin, entry, worldLevel: false );
					break;

				case GroupType.CellChildren:
					if ( cell is not null && entry.Group.Label == cell.FormId )
					{
						AddCell( plugin, cell, entry, worldLevel );
						cell = null;
					}
					break;
			}
		}

		if ( cell is not null )
			AddCell( plugin, cell, null, worldLevel );
	}

	void AddCell( PluginFile plugin, PluginRecord record, PluginEntry? children, bool worldLevel )
	{
		string editorId = null;
		uint flags = 0;
		float? water = null;
		uint waterType = 0;
		uint[] regions = null;
		(int X, int Y)? grid = null;

		foreach ( var sub in record.Subrecords )
		{
			if ( sub.Type == FourCC.EDID ) editorId = sub.AsString();
			else if ( sub.Type == FourCC.DATA && sub.Data.Length >= 1 ) flags = sub.Span[0];
			else if ( sub.Type == FourCC.XCLC && sub.Data.Length >= 8 ) grid = (sub.AsInt32(), sub.AsInt32( 4 ));
			else if ( sub.Type == FourCC.XCLW && sub.Data.Length >= 4 ) water = sub.AsSingle();
			else if ( sub.Type == FourCC.XCWT && sub.Data.Length >= 4 ) waterType = sub.AsUInt32();
			else if ( sub.Type == XCLR && sub.Data.Length >= 4 )
			{
				regions = new uint[sub.Data.Length / 4];
				for ( int i = 0; i < regions.Length; i++ ) regions[i] = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian( sub.Span[(i * 4)..] );
			}
		}

		long land = -1, temporary = -1, persistent = -1, distant = -1;
		if ( children is { } group )
		{
			foreach ( var child in plugin.Children( group ) )
			{
				if ( !child.IsGroup ) continue;
				switch ( child.Group.Type )
				{
					case GroupType.CellPersistentChildren: persistent = child.Offset; break;
					case GroupType.CellVisibleDistantChildren: distant = child.Offset; break;
					case GroupType.CellTemporaryChildren:
						temporary = child.Offset;
						foreach ( var item in plugin.Children( child ) )
						{
							if ( !item.IsGroup && item.Record.Type == FourCC.LAND )
							{
								land = item.Offset;
								break;
							}
						}
						break;
				}
			}
		}

		// The CELL directly under the World Children group is the world's persistent cell, whatever its grid says.
		if ( worldLevel || grid is not { } xy )
		{
			PersistentCell ??= new CellEntry( 0, 0, record.FormId, editorId, flags, water, record.Offset, land, temporary, persistent, distant, waterType, regions );
			return;
		}

		var cell = new CellEntry( xy.X, xy.Y, record.FormId, editorId, flags, water, record.Offset, land, temporary, persistent, distant, waterType, regions );
		_cells[(xy.X, xy.Y)] = cell;
		MinX = Math.Min( MinX, xy.X );
		MinY = Math.Min( MinY, xy.Y );
		MaxX = Math.Max( MaxX, xy.X );
		MaxY = Math.Max( MaxY, xy.Y );
	}
}

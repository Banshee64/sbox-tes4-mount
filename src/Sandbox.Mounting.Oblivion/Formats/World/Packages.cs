using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using Oblivion.Formats.Plugin;

namespace Oblivion.Formats.World;

/// <summary>A condition (CTDA): a function of the actor compared with a value.</summary>
public readonly record struct Condition( byte Type, float Value, uint Function, uint Param1, uint Param2 )
{
	/// <summary>The comparison, from the type byte's top three bits: ==, !=, &gt;, &gt;=, &lt;, &lt;=.</summary>
	public int Comparison => Type >> 5;
	/// <summary>Or'd with the next condition (bit 0) rather than and'd.</summary>
	public bool Or => (Type & 1) != 0;

	public const uint IsInInterior = 300;

	public bool Compare( float actual ) => Comparison switch
	{
		0 => actual == Value,
		1 => actual != Value,
		2 => actual > Value,
		3 => actual >= Value,
		4 => actual < Value,
		5 => actual <= Value,
		_ => false,
	};
}

/// <summary>
/// An AI package (PACK): what an actor does and where. Package type 5 is Wander; its location (PLDT) type 3 is the actor's
/// editor location, the place it was put in the world, with a radius in game units.
/// </summary>
public sealed record PackageRecord( uint FormId, string EditorId, uint Flags, int Type, int LocationType, uint LocationValue, int Radius,
	Condition[] Conditions )
{
	public const int Explore = 0;
	public const int Wander = 5;
	public const int LocationEditor = 3;

	public bool MustReachLocation => (Flags & 0x2) != 0;
	public bool AlwaysRun => (Flags & 0x2000) != 0;
	/// <summary>0x40000: the package lets the actor swim.</summary>
	public bool AllowSwimming => (Flags & 0x40000) != 0;
	public bool Defensive => (Flags & 0x400000) != 0;

	static readonly uint PACK = FourCC.Of( "PACK" ), PKDT = FourCC.Of( "PKDT" ), PLDT = FourCC.Of( "PLDT" ), CTDA = FourCC.Of( "CTDA" );

	public static Dictionary<uint, PackageRecord> Read( PluginFile plugin )
	{
		var result = new Dictionary<uint, PackageRecord>();
		if ( plugin.FindTopGroup( PACK ) is not { } group ) return result;
		foreach ( var entry in plugin.Children( group ) )
		{
			if ( entry.IsGroup || entry.Record.IsDeleted ) continue;
			var record = plugin.ReadRecord( entry.Offset );
			uint flags = 0; int type = -1, locationType = -1, radius = 0; uint locationValue = 0;
			var conditions = new List<Condition>();
			foreach ( var sub in record.Subrecords )
			{
				var d = sub.Data.Span;
				if ( sub.Type == PKDT )
				{
					// TESPackage::Load: 8 bytes are u32 flags and the type; the old 4-byte form (OLD_PACKAGE_DATA) u16 flags
					// and the type in byte 2; any other size flags 0 and Explore
					if ( d.Length == 8 ) { flags = BinaryPrimitives.ReadUInt32LittleEndian( d ); type = (sbyte)d[4]; }
					else if ( d.Length == 4 ) { flags = BinaryPrimitives.ReadUInt16LittleEndian( d ); type = (sbyte)d[2]; }
					else { flags = 0; type = Explore; }
				}
				else if ( sub.Type == PLDT )
				{
					// PACK_LOC_FILE: the type a char (then 3 bytes' padding), the form and radius; read into a zeroed
					// struct, so a short one is zero-padded
					var pl = new byte[12].AsSpan();
					d[..Math.Min( d.Length, 12 )].CopyTo( pl );
					locationType = (sbyte)pl[0];
					locationValue = BinaryPrimitives.ReadUInt32LittleEndian( pl[4..] );
					radius = BinaryPrimitives.ReadInt32LittleEndian( pl[8..] );
				}
				else if ( sub.Type == CTDA && d.Length >= 20 )
					conditions.Add( new Condition( d[0], BinaryPrimitives.ReadSingleLittleEndian( d[4..] ), BinaryPrimitives.ReadUInt32LittleEndian( d[8..] ),
						BinaryPrimitives.ReadUInt32LittleEndian( d[12..] ), BinaryPrimitives.ReadUInt32LittleEndian( d[16..] ) ) );
			}
			result[record.FormId] = new PackageRecord( record.FormId, record.EditorId, flags, type, locationType, locationValue, radius, conditions.ToArray() );
		}
		return result;
	}

	/// <summary>
	/// Whether the conditions hold, given the functions an actor can answer (null: unknown, which fails the condition).
	/// Or'd conditions group with the next, and the groups are and'd, as the game evaluates them.
	/// </summary>
	public bool ConditionsHold( Func<Condition, float?> evaluate )
	{
		bool all = true, group = false;
		for ( int i = 0; i < Conditions.Length; i++ )
		{
			var c = Conditions[i];
			bool holds = evaluate( c ) is { } value && c.Compare( value );
			group |= holds;
			if ( c.Or && i + 1 < Conditions.Length ) continue;
			all &= group;
			group = false;
		}
		return all;
	}
}

/// <summary>A leveled creature list (LVLC): the creatures it picks from.</summary>
public sealed record LeveledCreature( uint FormId, string EditorId, uint[] Entries )
{
	static readonly uint LVLC = FourCC.Of( "LVLC" ), LVLO = FourCC.Of( "LVLO" );

	public static Dictionary<uint, LeveledCreature> Read( PluginFile plugin )
	{
		var result = new Dictionary<uint, LeveledCreature>();
		if ( plugin.FindTopGroup( LVLC ) is not { } group ) return result;
		foreach ( var entry in plugin.Children( group ) )
		{
			if ( entry.IsGroup || entry.Record.IsDeleted ) continue;
			var record = plugin.ReadRecord( entry.Offset );
			var entries = record.Subrecords.Where( s => s.Type == LVLO && s.Data.Length >= 8 )
				.Select( s => BinaryPrimitives.ReadUInt32LittleEndian( s.Data.Span[4..] ) ).ToArray();
			result[record.FormId] = new LeveledCreature( record.FormId, record.EditorId, entries );
		}
		return result;
	}
}

using System;
using System.Collections.Generic;
using Oblivion.Formats.Plugin;

namespace Oblivion.Formats.World;

using Vector3 = System.Numerics.Vector3;

/// <summary>The kind of base object a reference places, by its record type.</summary>
public enum BaseKind { Static, Tree, Flora, Activator, Container, Door, Light, Furniture, Item }

/// <summary>A base object with a model: what a placed reference (REFR) refers to.</summary>
public sealed record BaseObject( uint FormId, BaseKind Kind, string EditorId, string Model )
{
	/// <summary>
	/// The editor markers the game never draws outside the Construction Set (TESObject::IsMarker, filled by
	/// TESDataHandler from these FormIDs): door, travel, north, prison, holy, temple, map and horse markers, XMarkerHeading
	/// and XMarker.
	/// </summary>
	public bool IsMarker => FormId is 0x1 or 0x2 or 0x3 or 0x4 or 0x5 or 0x6 or 0x10 or 0x12 or 0x34 or 0x3B;
}

/// <summary>
/// The base objects of a plugin that a REFR can place with a model of its own (MODL): statics, trees, flora, activators,
/// containers, doors, lights, furniture and the item types. Actors (NPC_/CREA) are placed by ACHR/ACRE, not REFR.
/// </summary>
public sealed class BaseObjects
{
	static readonly (string Type, BaseKind Kind)[] Types =
	[
		("STAT", BaseKind.Static), ("TREE", BaseKind.Tree), ("FLOR", BaseKind.Flora), ("ACTI", BaseKind.Activator),
		("CONT", BaseKind.Container), ("DOOR", BaseKind.Door), ("LIGH", BaseKind.Light), ("FURN", BaseKind.Furniture),
		("MISC", BaseKind.Item), ("WEAP", BaseKind.Item), ("ARMO", BaseKind.Item), ("CLOT", BaseKind.Item),
		("BOOK", BaseKind.Item), ("ALCH", BaseKind.Item), ("INGR", BaseKind.Item), ("APPA", BaseKind.Item),
		("KEYM", BaseKind.Item), ("SGST", BaseKind.Item), ("SLGM", BaseKind.Item), ("AMMO", BaseKind.Item),
	];

	static readonly uint MODL = FourCC.Of( "MODL" );

	readonly Dictionary<uint, BaseObject> _objects = new();

	public int Count => _objects.Count;
	public bool TryGet( uint formId, out BaseObject value ) => _objects.TryGetValue( formId, out value );

	public static BaseObjects Read( PluginFile plugin )
	{
		var result = new BaseObjects();
		foreach ( var (type, kind) in Types )
		{
			if ( plugin.FindTopGroup( FourCC.Of( type ) ) is not { } group )
				continue;
			foreach ( var entry in plugin.Children( group ) )
			{
				if ( entry.IsGroup || entry.Record.IsDeleted )
					continue;
				var record = plugin.ReadRecord( entry.Offset );
				string model = record.Find( MODL )?.AsString();
				if ( string.IsNullOrWhiteSpace( model ) )
					continue;
				result._objects[record.FormId] = new BaseObject( record.FormId, kind, record.EditorId, model.Replace( '/', '\\' ) );
			}
		}
		return result;
	}
}

/// <summary>A placed object: a REFR's base, position (game units) and rotation (radians, the game's X/Y/Z angles).</summary>
public sealed record PlacedReference(
	uint FormId,
	uint BaseFormId,
	Vector3 Position,
	Vector3 Angles,
	float Scale,
	uint RecordFlags,
	uint EnableParent,
	bool OppositeOfParent,
	byte SeedIndex = PlacedReference.NoSeed )
{
	/// <summary>No XSED: the game picks one of the tree's seeds at random (TESObjectTREE::GetSeedAtIndex(0xFF)).</summary>
	public const byte NoSeed = 0xFF;

	public bool InitiallyDisabled => (RecordFlags & RecordHeader.FlagInitiallyDisabled) != 0;
	public bool Persistent => (RecordFlags & RecordHeader.FlagPersistent) != 0;

	/// <summary>
	/// The game's orientation (TESObjectREFR::GetOrientation): X(x)·Y(y)·Z(z) with Gamebryo's rotations, which turn the
	/// other way to the usual right-handed ones; for column vectors, so Z applies first. Row-major 3×3.
	/// </summary>
	public static float[] Orientation( Vector3 angles )
	{
		var x = Rotation( 0, angles.X );
		var y = Rotation( 1, angles.Y );
		var z = Rotation( 2, angles.Z );
		return Multiply( Multiply( x, y ), z );
	}

	/// <summary>NiMatrix3::MakeX/Y/ZRotation.</summary>
	static float[] Rotation( int axis, float angle )
	{
		float s = MathF.Sin( angle ), c = MathF.Cos( angle );
		return axis switch
		{
			0 => [1, 0, 0, 0, c, s, 0, -s, c],
			1 => [c, 0, -s, 0, 1, 0, s, 0, c],
			_ => [c, s, 0, -s, c, 0, 0, 0, 1],
		};
	}

	public static float[] Multiply( float[] a, float[] b )
	{
		var m = new float[9];
		for ( int r = 0; r < 3; r++ )
			for ( int c = 0; c < 3; c++ )
				m[r * 3 + c] = a[r * 3] * b[c] + a[r * 3 + 1] * b[3 + c] + a[r * 3 + 2] * b[6 + c];
		return m;
	}
}

/// <summary>Reads the REFRs of a cell's children groups.</summary>
public static class CellReferences
{
	static readonly uint REFR = FourCC.Of( "REFR" );
	static readonly uint NAME = FourCC.Of( "NAME" );
	static readonly uint XSCL = FourCC.Of( "XSCL" );
	static readonly uint XSED = FourCC.Of( "XSED" );
	static readonly uint XESP = FourCC.Of( "XESP" );

	/// <summary>The REFRs directly in a group (a cell's temporary, persistent or visible-distant children); deleted ones are left out.</summary>
	public static List<PlacedReference> Read( PluginFile plugin, long groupOffset )
	{
		var result = new List<PlacedReference>();
		if ( groupOffset < 0 )
			return result;
		foreach ( var entry in plugin.Children( plugin.ReadEntry( groupOffset ) ) )
		{
			if ( entry.IsGroup || entry.Record.Type != REFR || entry.Record.IsDeleted )
				continue;
			if ( Parse( plugin.ReadRecord( entry.Offset ) ) is { } reference )
				result.Add( reference );
		}
		return result;
	}

	public static PlacedReference Parse( PluginRecord record )
	{
		uint name = 0, parent = 0;
		bool opposite = false;
		byte seed = PlacedReference.NoSeed;
		float scale = 1;
		Vector3 position = default, angles = default;
		bool placed = false;
		foreach ( var sub in record.Subrecords )
		{
			if ( sub.Type == NAME && sub.Data.Length >= 4 ) name = sub.AsUInt32();
			else if ( sub.Type == XSCL && sub.Data.Length >= 4 ) scale = sub.AsSingle();
			else if ( sub.Type == XSED && sub.Data.Length >= 1 ) seed = sub.Span[0]; // a tree's seed index (1 byte; a few are 4)
			else if ( sub.Type == XESP && sub.Data.Length >= 8 ) { parent = sub.AsUInt32(); opposite = (sub.Span[4] & 1) != 0; }
			else if ( sub.Type == FourCC.DATA && sub.Data.Length >= 24 )
			{
				position = new Vector3( sub.AsSingle( 0 ), sub.AsSingle( 4 ), sub.AsSingle( 8 ) );
				angles = new Vector3( sub.AsSingle( 12 ), sub.AsSingle( 16 ), sub.AsSingle( 20 ) );
				placed = true;
			}
		}
		if ( name == 0 || !placed || !float.IsFinite( position.X + position.Y + position.Z ) )
			return null;
		if ( !float.IsFinite( angles.X + angles.Y + angles.Z ) ) angles = default; // as TESObjectREFR does
		return new PlacedReference( record.FormId, name, position, angles, scale, record.Header.Flags, parent, opposite, seed );
	}
}

/// <summary>
/// The references of a worldspace's persistent cell, sorted into the exterior cells by position (as the game places
/// them), plus which of them start enabled, for resolving other references' enable parents.
/// </summary>
public sealed class PersistentReferences
{
	readonly Dictionary<(int X, int Y), List<PlacedReference>> _byCell = new();
	readonly Dictionary<uint, PlacedReference> _byId = new();

	public int Count => _byId.Count;

	public IReadOnlyList<PlacedReference> In( int x, int y ) =>
		_byCell.TryGetValue( (x, y), out var list ) ? list : Array.Empty<PlacedReference>();

	public static PersistentReferences Read( PluginFile plugin, WorldCells cells )
	{
		var result = new PersistentReferences();
		if ( cells.PersistentCell is not { } cell )
			return result;
		foreach ( var reference in CellReferences.Read( plugin, cell.PersistentGroupOffset ) )
		{
			result._byId[reference.FormId] = reference;
			var key = WorldCells.CellAt( reference.Position.X, reference.Position.Y );
			if ( !result._byCell.TryGetValue( key, out var list ) )
				result._byCell[key] = list = new List<PlacedReference>();
			list.Add( reference );
		}
		return result;
	}

	/// <summary>
	/// Whether a reference starts visible: not initially disabled, and its enable parent's state (if the parent is a
	/// persistent reference of this world: the ones quests and gates switch) agrees, oppositely if flagged. Parents
	/// elsewhere count as enabled.
	/// </summary>
	public bool StartsEnabled( PlacedReference reference, int depth = 0 )
	{
		if ( reference.InitiallyDisabled )
			return false;
		if ( reference.EnableParent == 0 || depth > 8 || !_byId.TryGetValue( reference.EnableParent, out var parent ) )
			return true;
		return StartsEnabled( parent, depth + 1 ) != reference.OppositeOfParent;
	}
}

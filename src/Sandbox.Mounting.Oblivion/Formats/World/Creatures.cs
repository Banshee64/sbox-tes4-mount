using System;
using System.Collections.Generic;
using System.Linq;
using Oblivion.Formats.Plugin;

namespace Oblivion.Formats.World;

/// <summary>
/// A CREA record as the game assembles it (TESObjectREFR::ReplaceModel, ModelLoader): MODL is the skeleton under Meshes\,
/// NIFZ the body part files relative to the skeleton's folder, KFFZ extra animations under the folder's SpecialAnims\,
/// BNAM the base scale.
/// </summary>
public sealed record CreatureRecord( uint FormId, string EditorId, string Name, string Skeleton, string[] Parts, string[] SpecialAnimations, float BaseScale )
{
	/// <summary>The skeleton's folder (archive path, lower case, ending in a backslash).</summary>
	public string Folder => Skeleton[..(Skeleton.LastIndexOf( '\\' ) + 1)];
}

public static class Creatures
{
	static readonly uint CREA = FourCC.Of( "CREA" ), MODL = FourCC.Of( "MODL" ), NIFZ = FourCC.Of( "NIFZ" ), KFFZ = FourCC.Of( "KFFZ" ),
		BNAM = FourCC.Of( "BNAM" ), FULL = FourCC.Of( "FULL" );

	public static Dictionary<uint, CreatureRecord> Read( PluginFile plugin )
	{
		var result = new Dictionary<uint, CreatureRecord>();
		if ( plugin.FindTopGroup( CREA ) is not { } group )
			return result;
		foreach ( var entry in plugin.Children( group ) )
		{
			if ( entry.IsGroup || entry.Record.IsDeleted )
				continue;
			var record = plugin.ReadRecord( entry.Offset );
			var model = record.Find( MODL )?.AsString();
			if ( string.IsNullOrWhiteSpace( model ) )
				continue;
			var skeleton = ("meshes\\" + model.Replace( '/', '\\' ).TrimStart( '\\' )).ToLowerInvariant();
			var folder = skeleton[..(skeleton.LastIndexOf( '\\' ) + 1)];
			var parts = List( record.Find( NIFZ ) ).Select( p => folder + p ).ToArray();
			var special = List( record.Find( KFFZ ) ).Select( p => folder + "specialanims\\" + p ).ToArray();
			var scale = record.Find( BNAM ) is { Data.Length: >= 4 } b ? b.AsSingle() : 1f;
			result[record.FormId] = new CreatureRecord( record.FormId, record.EditorId, record.Find( FULL )?.AsString(), skeleton, parts, special, scale <= 0 ? 1 : scale );
		}
		return result;
	}

	/// <summary>A zero-separated name list subrecord, as lower-case archive-style paths.</summary>
	internal static IEnumerable<string> List( Subrecord? sub )
	{
		if ( sub is not { } s ) yield break;
		foreach ( var name in System.Text.Encoding.Latin1.GetString( s.Span ).Split( '\0', StringSplitOptions.RemoveEmptyEntries ) )
			if ( !string.IsNullOrWhiteSpace( name ) )
				yield return name.Trim().Replace( '/', '\\' ).ToLowerInvariant();
	}
}

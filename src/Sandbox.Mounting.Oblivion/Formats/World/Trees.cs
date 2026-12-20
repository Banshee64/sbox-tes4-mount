using System;
using System.Collections.Generic;
using Oblivion.Formats.Plugin;

namespace Oblivion.Formats.World;

/// <summary>
/// A TREE record: its SpeedTree file and the values the game feeds SpeedTreeRT and its tree shaders (OBJ_TREE, CNAM),
/// its seeds (SNAM: references pick one by their XSED index) and its distant billboard's size (BNAM, game units).
/// </summary>
public sealed record TreeRecord(
	uint FormId,
	string EditorId,
	string Model,
	uint[] Seeds,
	float CurveScalar,
	float MinimumLeafAngle,
	float MaximumLeafAngle,
	float BranchDimming,
	float LeafDimming,
	int CanopyShadowRadius,
	float RockSpeed,
	float RustleSpeed,
	float BillboardWidth,
	float BillboardHeight,
	string Icon = null )
{
	/// <summary>The leaf texture (its ICON, under Textures\Trees\Leaves: BSTreeModel's spLeafFrondTexture), or null.</summary>
	public string LeafTexture => string.IsNullOrWhiteSpace( Icon ) ? null : ("textures\\trees\\leaves\\" + Icon.TrimStart( '\\', '/' ).Replace( '/', '\\' )).ToLowerInvariant();

	/// <summary>The .spt path in the archives: MODL is relative to trees\ (e.g. "\Dbush16.spt").</summary>
	public string SpeedTreePath => "trees\\" + Model.TrimStart( '\\', '/' ).Replace( '/', '\\' ).ToLowerInvariant();

	/// <summary>
	/// The tree's collision model, Meshes\\Trees + MODL without its extension + .nif (BSTreeModel::InitFromBase); without one
	/// the game gives a tree whose trunk is over 64 units tall a generated trunk shape.
	/// </summary>
	public string CollisionModel
	{
		get
		{
			var model = Model.Replace( '/', '\\' );
			if ( !model.StartsWith( '\\' ) ) model = "\\" + model;
			int dot = model.LastIndexOf( '.' );
			return ("meshes\\trees" + (dot < 0 ? model : model[..dot]) + ".nif").ToLowerInvariant();
		}
	}

	/// <summary>The distant billboard: Textures\Trees\Billboards + MODL with .dds (TESObjectTREE::GetBillboardTextureFilename).</summary>
	public string BillboardTexture
	{
		get
		{
			var model = Model.Replace( '/', '\\' );
			if ( !model.StartsWith( '\\' ) ) model = "\\" + model;
			int dot = model.IndexOf( '.' );
			return ("textures\\trees\\billboards" + (dot < 0 ? model : model[..dot] + ".dds")).ToLowerInvariant();
		}
	}

	/// <summary>
	/// Whether the game draws a distant billboard for it (TESObjectTREE::IsLargeEnoughForDistantLOD): unless its billboard
	/// is at most 200 wide or at most 350 tall.
	/// </summary>
	public bool HasDistantBillboard => !(BillboardWidth > 0 && BillboardWidth <= 200) && !(BillboardHeight > 0 && BillboardHeight <= 350);

	/// <summary>The billboard quad's size: the game uses BNAM's height for both sides, 1400 when it has none.</summary>
	public float BillboardSize => BillboardHeight > 0 ? BillboardHeight : 1400;

	/// <summary>
	/// The seed a reference grows (TESObjectREFR::GetSeed): its XSED index into the seeds, wrapped. With none the game picks
	/// one at random each load; this picks one from the reference's form id, so it stays the same.
	/// </summary>
	public uint SeedFor( byte index, uint referenceFormId )
	{
		if ( Seeds.Length == 0 ) return 0;
		if ( index == PlacedReference.NoSeed ) return Seeds[(int)(referenceFormId * 2654435761u >> 8) % Seeds.Length];
		return Seeds[index % Seeds.Length];
	}
}

public static class Trees
{
	static readonly uint TREE = FourCC.Of( "TREE" ), MODL = FourCC.Of( "MODL" ), SNAM = FourCC.Of( "SNAM" ), CNAM = FourCC.Of( "CNAM" ), BNAM = FourCC.Of( "BNAM" ), ICON = FourCC.Of( "ICON" );

	public static Dictionary<uint, TreeRecord> Read( PluginFile plugin )
	{
		var result = new Dictionary<uint, TreeRecord>();
		if ( plugin.FindTopGroup( TREE ) is not { } group )
			return result;
		foreach ( var entry in plugin.Children( group ) )
		{
			if ( entry.IsGroup || entry.Record.IsDeleted )
				continue;
			var record = plugin.ReadRecord( entry.Offset );
			var model = record.Find( MODL )?.AsString();
			if ( string.IsNullOrWhiteSpace( model ) )
				continue;
			var seeds = Array.Empty<uint>();
			if ( record.Find( SNAM ) is { } snam )
			{
				seeds = new uint[snam.Data.Length / 4];
				for ( int i = 0; i < seeds.Length; i++ ) seeds[i] = (uint)snam.AsInt32( i * 4 );
			}
			var c = record.Find( CNAM );
			bool hasC = c is { Data.Length: >= 32 };
			var b = record.Find( BNAM );
			bool hasB = b is { Data.Length: >= 8 };
			result[record.FormId] = new TreeRecord( record.FormId, record.EditorId, model, seeds,
				hasC ? c.Value.AsSingle( 0 ) : 0, hasC ? c.Value.AsSingle( 4 ) : 0, hasC ? c.Value.AsSingle( 8 ) : 0,
				hasC ? c.Value.AsSingle( 12 ) : 0, hasC ? c.Value.AsSingle( 16 ) : 0, hasC ? c.Value.AsInt32( 20 ) : 0,
				hasC ? c.Value.AsSingle( 24 ) : 0, hasC ? c.Value.AsSingle( 28 ) : 0,
				hasB ? b.Value.AsSingle( 0 ) : 0, hasB ? b.Value.AsSingle( 4 ) : 0, record.Find( ICON )?.AsString() );
		}
		return result;
	}
}

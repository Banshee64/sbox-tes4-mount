using System;
using System.Collections.Generic;
using System.Linq;
using Oblivion.Formats.Plugin;

namespace Oblivion.Formats.World;

/// <summary>
/// A RACE record as TESRace::Load reads it. After NAM0 come the head parts (INDX 0-8, each with MODL and ICON: head, male
/// ears, female ears, mouth, lower teeth, upper teeth, tongue, left eye, right eye). After NAM1 come the body sections,
/// MNAM male and FNAM female: a MODL before any INDX is that sex's tail, then INDX 0-4 with ICON the body textures (upper
/// body, lower body, hand, foot, tail). Archive paths are lower case under meshes\ and textures\.
/// </summary>
public sealed record RaceRecord( uint FormId, string EditorId, string[] HeadModels, string[] HeadTextures,
	string[] Tails, string[][] BodyTextures, uint[] Hairs, uint[] Eyes, float[] Heights, float[] Weights,
	float[] FaceSymmetric = null, float[] FaceAsymmetric = null );

public sealed record NpcRecord( uint FormId, string EditorId, string Name, string Skeleton, bool Female, uint Race, uint Hair, uint Eyes,
	(uint Item, int Count)[] Items, string[] SpecialAnimations, uint HairColor = 0x808080,
	float[] FaceSymmetric = null, float[] FaceAsymmetric = null )
{
	/// <summary>HCLR, the hair shader's tint, as 0..1 display values (red, green, blue in the low bytes).</summary>
	public System.Numerics.Vector3 HairTint => new( (HairColor & 0xFF) / 255f, ((HairColor >> 8) & 0xFF) / 255f, ((HairColor >> 16) & 0xFF) / 255f );
}

/// <summary>An ARMO or CLOT record: the biped slots it fills (BMDT, 1 &lt;&lt; slot) and its worn models per sex.</summary>
public sealed record WearableRecord( uint FormId, string EditorId, ushort Slots, string MaleModel, string FemaleModel )
{
	public string ModelFor( bool female ) => female && FemaleModel is not null ? FemaleModel : MaleModel;
}

public sealed class CharacterData
{
	public Dictionary<uint, RaceRecord> Races = new();
	public Dictionary<uint, NpcRecord> Npcs = new();
	public Dictionary<uint, (string Model, string Texture)> Hairs = new();
	public Dictionary<uint, string> Eyes = new();
	public Dictionary<uint, WearableRecord> Wearables = new();
}

public static class Characters
{
	/// <summary>Biped slots (BipedAnim): bits of an ARMO/CLOT BMDT slot mask.</summary>
	public const int Head = 0, Hair = 1, UpperBody = 2, LowerBody = 3, Hand = 4, Foot = 5, Tail = 15;

	public const string DefaultSkeleton = "meshes\\characters\\_male\\skeleton.nif";
	public const string AnimationFolder = "meshes\\characters\\_male\\";
	public const string DefaultEyes = "textures\\characters\\eyes\\eyedefault.dds";

	/// <summary>The fixed body meshes (TESRace::FillStaticModels): upper body, lower body, hand, foot, per sex.</summary>
	public static readonly string[] MaleBody = ["upperbody", "lowerbody", "hand", "foot"];
	public static readonly string[] FemaleBody = ["femaleupperbody", "femalelowerbody", "femalehand", "femalefoot"];

	static uint F( string s ) => FourCC.Of( s );
	static readonly uint RACE = F( "RACE" ), NPC_ = F( "NPC_" ), HAIR = F( "HAIR" ), EYES = F( "EYES" ), ARMO = F( "ARMO" ), CLOT = F( "CLOT" ),
		NAM0 = F( "NAM0" ), NAM1 = F( "NAM1" ), MNAM = F( "MNAM" ), FNAM = F( "FNAM" ), INDX = F( "INDX" ), MODL = F( "MODL" ), ICON = F( "ICON" ),
		HCLR = F( "HCLR" ), FGGS = F( "FGGS" ), FGGA = F( "FGGA" ), HNAM = F( "HNAM" ), ENAM = F( "ENAM" ), DATA = F( "DATA" ), FULL = F( "FULL" ), ACBS = F( "ACBS" ), RNAM = F( "RNAM" ),
		CNTO = F( "CNTO" ), KFFZ = F( "KFFZ" ), BMDT = F( "BMDT" ), MOD3 = F( "MOD3" );

	static string Mesh( string path ) => string.IsNullOrWhiteSpace( path ) ? null : ("meshes\\" + path.Replace( '/', '\\' ).TrimStart( '\\' )).ToLowerInvariant();
	static string Texture( string path ) => string.IsNullOrWhiteSpace( path ) ? null : ("textures\\" + path.Replace( '/', '\\' ).TrimStart( '\\' )).ToLowerInvariant();

	/// <param name="items">The plugin's items, when already read (<see cref="Equipment.Read"/>): the wearables come from its
	/// armor and clothing rather than reading ARMO and CLOT again.</param>
	public static CharacterData Read( PluginFile plugin, ItemData items = null )
	{
		var data = new CharacterData();
		foreach ( var record in Records( plugin, RACE ) ) data.Races[record.FormId] = ReadRace( record );
		foreach ( var record in Records( plugin, HAIR ) )
			data.Hairs[record.FormId] = (Mesh( record.Find( MODL )?.AsString() ), Texture( record.Find( ICON )?.AsString() ));
		foreach ( var record in Records( plugin, EYES ) )
			if ( Texture( record.Find( ICON )?.AsString() ) is { } eyes ) data.Eyes[record.FormId] = eyes;
		// ARMO and CLOT as Equipment reads them (BMDT's slots, read into a zeroed BIPED_MODEL); those without a worn model
		// have nothing to show
		foreach ( var armor in (items?.Armor ?? Equipment.ReadArmor( plugin )).Values )
			if ( Mesh( armor.MaleModel ) is { } male )
				data.Wearables[armor.FormId] = new WearableRecord( armor.FormId, armor.EditorId, armor.Slots, male, Mesh( armor.FemaleModel ) );
		foreach ( var record in Records( plugin, NPC_ ) )
		{
			var contents = record.Subrecords.Where( s => s.Type == CNTO && s.Data.Length >= 8 ).Select( s => (s.AsUInt32(), s.AsInt32( 4 )) ).ToArray();
			bool female = record.Find( ACBS ) is { Data.Length: >= 4 } acbs && (acbs.AsUInt32() & 1) != 0;
			// form IDs and the hair colour read into zeroed fields, as the game's GetChunkData does: a short one doesn't throw
			data.Npcs[record.FormId] = new NpcRecord( record.FormId, record.EditorId, record.Find( FULL )?.AsString(),
				Mesh( record.Find( MODL )?.AsString() ) ?? DefaultSkeleton, female,
				U32( record.Find( RNAM ) ), U32( record.Find( HNAM ) ), U32( record.Find( ENAM ) ),
				contents, Creatures.List( record.Find( KFFZ ) ).Select( p => AnimationFolder + "specialanims\\" + p ).ToArray(),
				record.Find( HCLR ) is { Data.Length: >= 3 } hclr ? U32( hclr ) & 0xFFFFFF : 0x808080,
				Floats( record.Find( FGGS ) ), Floats( record.Find( FGGA ) ) );
		}
		return data;
	}

	/// <summary>A subrecord's first four bytes as a little-endian u32, zero-padded when shorter; 0 when absent.</summary>
	static uint U32( Subrecord? sub )
	{
		if ( sub is not { } s ) return 0;
		Span<byte> b = stackalloc byte[4];
		b.Clear();
		s.Span[..Math.Min( s.Span.Length, 4 )].CopyTo( b );
		return System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian( b );
	}

	static IEnumerable<PluginRecord> Records( PluginFile plugin, uint type )
	{
		if ( plugin.FindTopGroup( type ) is not { } group ) yield break;
		foreach ( var entry in plugin.Children( group ) )
			if ( !entry.IsGroup && !entry.Record.IsDeleted )
				yield return plugin.ReadRecord( entry.Offset );
	}

	static RaceRecord ReadRace( PluginRecord record )
	{
		var headModels = new string[9];
		var headTextures = new string[9];
		var tails = new string[2];
		var body = new[] { new string[5], new string[5] };
		uint[] hairs = [], eyes = [];
		float[] faceSym = null, faceAsym = null;
		float[] heights = [1, 1], weights = [1, 1];
		int section = 0, sex = 0, index = -1;
		foreach ( var sub in record.Subrecords )
		{
			if ( sub.Type == NAM0 ) { section = 1; index = -1; }
			else if ( sub.Type == NAM1 ) { section = 2; index = -1; }
			else if ( sub.Type == MNAM ) { sex = 0; index = -1; }
			else if ( sub.Type == FNAM ) { sex = 1; index = -1; }
			else if ( sub.Type == INDX && sub.Data.Length >= 4 ) index = (int)sub.AsUInt32();
			else if ( sub.Type == MODL )
			{
				if ( section == 1 && index is >= 0 and < 9 ) headModels[index] = Mesh( sub.AsString() );
				else if ( section == 2 && index < 0 ) tails[sex] = Mesh( sub.AsString() );
			}
			else if ( sub.Type == ICON )
			{
				if ( section == 1 && index is >= 0 and < 9 ) headTextures[index] = Texture( sub.AsString() );
				else if ( section == 2 && index is >= 0 and < 5 ) body[sex][index] = Texture( sub.AsString() );
			}
			else if ( sub.Type == HNAM ) hairs = FormIds( sub );
			else if ( sub.Type == FGGS ) faceSym = Floats( sub );
			else if ( sub.Type == FGGA ) faceAsym = Floats( sub );
			else if ( sub.Type == ENAM ) eyes = FormIds( sub );
			else if ( sub.Type == DATA && sub.Data.Length >= 32 )
			{
				heights = [sub.AsSingle( 16 ), sub.AsSingle( 20 )];
				weights = [sub.AsSingle( 24 ), sub.AsSingle( 28 )];
			}
		}
		return new RaceRecord( record.FormId, record.EditorId, headModels, headTextures, tails, body, hairs, eyes, heights, weights, faceSym, faceAsym );
	}

	/// <summary>A subrecord of floats (FGGS, FGGA), or null.</summary>
	static float[] Floats( Subrecord? sub )
	{
		if ( sub is not { } s || s.Data.Length < 4 ) return null;
		var values = new float[s.Data.Length / 4];
		for ( int i = 0; i < values.Length; i++ ) values[i] = BitConverter.Int32BitsToSingle( s.AsInt32( i * 4 ) );
		return values;
	}

	static uint[] FormIds( Subrecord sub )
	{
		var ids = new uint[sub.Data.Length / 4];
		for ( int i = 0; i < ids.Length; i++ ) ids[i] = (uint)sub.AsInt32( i * 4 );
		return ids;
	}
}

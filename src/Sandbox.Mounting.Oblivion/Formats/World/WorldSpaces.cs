using System.Collections.Generic;
using Oblivion.Formats.Plugin;

namespace Oblivion.Formats.World;

// s&box declares Vector2 in the global namespace, which would win over System.Numerics; pin it here.
using Vector2 = System.Numerics.Vector2;

/// <summary>A WRLD record: an exterior worldspace such as Tamriel (FormID 0x0000003C in Oblivion.esm).</summary>
public sealed record WorldSpace(
	uint FormId,
	string EditorId,
	string Name,
	uint ParentFormId,
	Vector2? BoundsMin,
	Vector2? BoundsMax,
	long RecordOffset,
	long ChildrenGroupOffset,
	uint WaterFormId = 0,    // NAM2: the worldspace's water type, which its cells use unless they name their own (XCWT)
	uint ClimateFormId = 0 ) // CNAM: its climate; none means the parent's, else DefaultClimate (Sky::SetCurrentClimate)
{
	public const uint DefaultClimateFormId = 0x0000015F;

	public const uint TamrielFormId = 0x0000003C;

	public static IReadOnlyList<WorldSpace> ReadAll( PluginFile plugin )
	{
		var worlds = new List<WorldSpace>();
		if ( plugin.FindTopGroup( FourCC.WRLD ) is not { } top )
			return worlds;

		PluginRecord pending = null;
		foreach ( var entry in plugin.Children( top ) )
		{
			if ( !entry.IsGroup && entry.Record.Type == FourCC.WRLD )
			{
				if ( pending is not null )
					worlds.Add( From( pending, -1 ) );
				pending = plugin.ReadRecord( entry.Offset );
			}
			else if ( entry.IsGroup && entry.Group.Type == GroupType.WorldChildren && pending is not null && entry.Group.Label == pending.FormId )
			{
				worlds.Add( From( pending, entry.Offset ) );
				pending = null;
			}
		}

		if ( pending is not null )
			worlds.Add( From( pending, -1 ) );
		return worlds;
	}

	static WorldSpace From( PluginRecord record, long children )
	{
		string editorId = null, name = null;
		uint parent = 0, water = 0, climate = 0;
		Vector2? min = null, max = null;
		foreach ( var sub in record.Subrecords )
		{
			if ( sub.Type == FourCC.EDID ) editorId = sub.AsString();
			else if ( sub.Type == FourCC.FULL ) name = sub.AsString();
			else if ( sub.Type == FourCC.WNAM && sub.Data.Length >= 4 ) parent = sub.AsUInt32();
			else if ( sub.Type == FourCC.NAM0 && sub.Data.Length >= 8 ) min = new Vector2( sub.AsSingle(), sub.AsSingle( 4 ) );
			else if ( sub.Type == FourCC.NAM9 && sub.Data.Length >= 8 ) max = new Vector2( sub.AsSingle(), sub.AsSingle( 4 ) );
			else if ( sub.Type == FourCC.NAM2 && sub.Data.Length >= 4 ) water = sub.AsUInt32();
			else if ( sub.Type == FourCC.CNAM && sub.Data.Length >= 4 ) climate = sub.AsUInt32();
		}
		return new WorldSpace( record.FormId, editorId, name, parent, min, max, record.Offset, children, water, climate );
	}
}

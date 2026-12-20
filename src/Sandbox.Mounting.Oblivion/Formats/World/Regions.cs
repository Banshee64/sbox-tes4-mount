using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using Oblivion.Formats.Plugin;

namespace Oblivion.Formats.World;

/// <summary>
/// One RDSD entry (TESRegionSound): the sound, the weather classifications it plays in (WTHR DATA flags: 0x01 pleasant,
/// 0x02 cloudy, 0x04 rainy, 0x08 snow; none set plays in any weather) and its chance, as the file stores them.
/// </summary>
public readonly record struct RegionSound( uint Sound, uint Flags, uint Chance )
{
	/// <summary>
	/// The weather test of AudioManager::UpdateAudio: a region sound with weather flags only plays while the current
	/// weather's classification shares one (no weather at all lets it play).
	/// </summary>
	public bool PlaysIn( Weather weather ) => (Flags & 0xFFFF) == 0 || weather is null || (weather.Classification & (byte)Flags) != 0;

	/// <summary>
	/// The chance a one-shot region sound plays on one of AudioManager::UpdateAudio's half-second region updates:
	/// uiChance ÷ 10,000,000 × 0.5, against Random() ÷ 32767.
	/// </summary>
	public double ChancePerUpdate => Chance / 10000000.0 * 0.5;
}

/// <summary>
/// A region area (TESRegionPointList): RPLI, the edge falloff, then RPLD, the polygon's points in game units.
/// <see cref="Contains"/> is TESRegionPointList::IsInsideRegion.
/// </summary>
public sealed class RegionArea
{
	public RegionArea( uint falloff, float[] points )
	{
		Falloff = falloff;
		Points = points;
		MinX = MinY = float.MaxValue;
		MaxX = MaxY = float.MinValue;
		for ( int i = 0; i + 1 < points.Length; i += 2 )
		{
			MinX = Math.Min( MinX, points[i] ); MaxX = Math.Max( MaxX, points[i] );
			MinY = Math.Min( MinY, points[i + 1] ); MaxY = Math.Max( MaxY, points[i + 1] );
		}
	}

	public uint Falloff { get; }
	/// <summary>x, y pairs.</summary>
	public float[] Points { get; }
	public int Count => Points.Length / 2;
	public float MinX { get; }
	public float MinY { get; }
	public float MaxX { get; }
	public float MaxY { get; }

	/// <summary>
	/// TESRegionPointList::IsInsideRegion: outside the bounds is out; otherwise a ray toward +x counts the edges it crosses
	/// (an edge counts when both ends are right of the point, or one is and the edge's x at the point's y is), odd is in.
	/// Fewer than 3 points is never in.
	/// </summary>
	public bool Contains( float x, float y )
	{
		int n = Count;
		if ( n < 3 || x < MinX || x > MaxX || y < MinY || y > MaxY ) return false;
		int crossings = 0;
		for ( int i = 0; i < n; i++ )
		{
			int j = (i + 1) % n;
			float xc = Points[i * 2], yc = Points[i * 2 + 1], xn = Points[j * 2], yn = Points[j * 2 + 1];
			if ( (xc > x && xn > x) || ((xc > x || xn > x) && XIntercept( xc, yc, xn, yn, y ) > x) )
			{
				if ( (yc > y && y >= yn) || (yc <= y && y < yn) )
					crossings++;
			}
		}
		return (crossings & 1) != 0;
	}

	/// <summary>TESRegionPoint::XIntercept (vertex 1 is the current point, vertex 2 the next).</summary>
	static float XIntercept( float x1, float y1, float x2, float y2, float y ) => x2 - (y2 - y) * ((x1 - x2) / (y1 - y2));
}

/// <summary>A REGN record: its worldspace, areas and, from its sound data (RDAT type 7), music type and sounds.</summary>
public sealed record Region( uint FormId, string EditorId, uint WorldSpace )
{
	public RegionArea[] Areas { get; init; } = [];
	/// <summary>RDSD of its sound data, in file order (sounds not found in the file are dropped as LoadRegionDataSound drops them).</summary>
	public RegionSound[] Sounds { get; init; } = [];
	/// <summary>RDMD: 0 default, 1 public, 2 dungeon.</summary>
	public uint MusicType { get; init; }
	public bool HasSoundData { get; init; }

	/// <summary>Whether a point is in any of its areas.</summary>
	public bool Contains( float x, float y )
	{
		foreach ( var area in Areas )
			if ( area.Contains( x, y ) ) return true;
		return false;
	}
}

public static class Regions
{
	public const int SoundDataType = 7;
	static readonly uint RPLI = FourCC.Of( "RPLI" ), RPLD = FourCC.Of( "RPLD" ), RDMD = FourCC.Of( "RDMD" ), RDSD = FourCC.Of( "RDSD" );

	/// <summary>
	/// Every region, as TESRegion::Load reads it: WNAM the worldspace, each RPLI starting an area its RPLD fills, each RDAT
	/// starting a region data whose RDMD/RDSD follow (TESRegionDataManager::LoadRegionData). The data list is built with
	/// AddHead, so of two sound datas the later one is found. Areas with under 3 points are dropped (Validate).
	/// <paramref name="sounds"/> filters RDSD entries to sounds that exist, as LoadRegionDataSound does (null keeps all).
	/// </summary>
	public static Dictionary<uint, Region> Read( PluginFile plugin, IReadOnlyDictionary<uint, SoundRecord> sounds = null )
	{
		var result = new Dictionary<uint, Region>();
		if ( plugin.FindTopGroup( FourCC.REGN ) is not { } group ) return result;
		foreach ( var entry in plugin.Children( group ) )
		{
			if ( entry.IsGroup || entry.Record.IsDeleted ) continue;
			var record = plugin.ReadRecord( entry.Offset );
			uint world = 0, falloff = 0, music = 0;
			var areas = new List<RegionArea>();
			RegionSound[] regionSounds = null;
			int dataType = -1;
			bool hasSound = false;
			foreach ( var sub in record.Subrecords )
			{
				var span = sub.Span;
				if ( sub.Type == FourCC.WNAM && span.Length >= 4 ) world = sub.AsUInt32();
				else if ( sub.Type == RPLI && span.Length >= 4 ) falloff = sub.AsUInt32();
				else if ( sub.Type == RPLD && span.Length >= 8 && (span.Length & 7) == 0 )
				{
					var points = new float[span.Length / 4];
					for ( int i = 0; i < points.Length; i++ ) points[i] = BinaryPrimitives.ReadSingleLittleEndian( span[(i * 4)..] );
					if ( points.Length / 2 >= 3 ) areas.Add( new RegionArea( falloff, points ) );
				}
				else if ( sub.Type == FourCC.RDAT && span.Length >= 4 )
				{
					dataType = (int)sub.AsUInt32();
					if ( dataType == SoundDataType ) { hasSound = true; regionSounds = []; music = 0; }
				}
				else if ( dataType == SoundDataType && sub.Type == RDMD && span.Length >= 4 ) music = sub.AsUInt32();
				else if ( dataType == SoundDataType && sub.Type == RDSD && span.Length != 4 )
				{
					var list = new List<RegionSound>();
					for ( int o = 0; o + 12 <= span.Length; o += 12 )
					{
						var s = new RegionSound( BinaryPrimitives.ReadUInt32LittleEndian( span[o..] ), BinaryPrimitives.ReadUInt32LittleEndian( span[(o + 4)..] ),
							BinaryPrimitives.ReadUInt32LittleEndian( span[(o + 8)..] ) );
						if ( s.Sound != 0 && (sounds is null || sounds.ContainsKey( s.Sound )) ) list.Add( s );
					}
					regionSounds = list.ToArray();
				}
			}
			result[record.FormId] = new Region( record.FormId, record.EditorId, world )
			{
				Areas = areas.ToArray(), Sounds = regionSounds ?? [], MusicType = music, HasSoundData = hasSound,
			};
		}
		return result;
	}

	/// <summary>
	/// The region sounds at a point of an exterior cell, as PlayerCharacter::SetParentCell gathers them: down the cell's
	/// region list (XCLR), each region of this worldspace (or none) with areas, the first area holding the point adds its
	/// sound data's sounds (AddHead onto the player's list, so the result is in that reversed order).
	/// </summary>
	public static List<RegionSound> SoundsAt( IReadOnlyDictionary<uint, Region> regions, IEnumerable<uint> cellRegions, uint worldSpace, float x, float y, List<Region> found = null )
	{
		var result = new List<RegionSound>();
		if ( cellRegions is null ) return result;
		foreach ( var id in cellRegions )
		{
			if ( !regions.TryGetValue( id, out var region ) ) continue;
			if ( region.WorldSpace != 0 && region.WorldSpace != worldSpace ) continue;
			if ( region.Areas.Length == 0 || !region.Contains( x, y ) ) continue;
			found?.Add( region );
			foreach ( var sound in region.Sounds )
				result.Insert( 0, sound );
		}
		return result;
	}
}

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using Oblivion.Formats.Plugin;

namespace Oblivion.Formats.World;

/// <summary>A GLOB record: a named game variable, its type (FNAM: 's' short, 'l' long, 'f' float) and starting value (FLTV, always a float).</summary>
public sealed record GameGlobal( uint FormId, string EditorId, char Type, float Value );

/// <summary>
/// The GLOB records, and the calendar's: Calendar::InitGlobals looks up GameYear 0x35, GameMonth 0x36, GameDay 0x37,
/// GameHour 0x38, GameDaysPassed 0x39 and TimeScale 0x3A by form ID.
/// </summary>
public static class Globals
{
	public const uint GameHourFormId = 0x38, GameDaysPassedFormId = 0x39, TimeScaleFormId = 0x3A;

	/// <summary>
	/// The game's time scale when no TimeScale global is found: 30 game seconds per real second, Oblivion.esm's own value
	/// (GLOB 0x3A "TimeScale", FLTV 30.0).
	/// </summary>
	public const float DefaultTimeScale = 30f;

	public static GameGlobal Read( PluginRecord record )
	{
		char type = 'f';
		float value = 0;
		foreach ( var sub in record.Subrecords )
		{
			if ( sub.Type == FourCC.FNAM && sub.Data.Length >= 1 ) type = (char)sub.Data.Span[0];
			else if ( sub.Type == FLTV && sub.Data.Length >= 4 ) value = BinaryPrimitives.ReadSingleLittleEndian( sub.Data.Span );
		}
		return new GameGlobal( record.FormId, record.EditorId, type, value );
	}

	public static IReadOnlyDictionary<uint, GameGlobal> ReadAll( PluginFile plugin )
	{
		var result = new Dictionary<uint, GameGlobal>();
		if ( plugin.FindTopGroup( GLOB ) is not { } top )
			return result;
		foreach ( var entry in plugin.Children( top ) )
		{
			if ( entry.IsGroup || entry.Record.Type != GLOB )
				continue;
			var global = Read( plugin.ReadRecord( entry.Offset ) );
			result[global.FormId] = global;
		}
		return result;
	}

	/// <summary>The TimeScale global (game seconds per real second), else <see cref="DefaultTimeScale"/>.</summary>
	public static float TimeScale( IReadOnlyDictionary<uint, GameGlobal> globals ) =>
		globals is not null && globals.TryGetValue( TimeScaleFormId, out var g ) && g.Value > 0 ? g.Value : DefaultTimeScale;

	static readonly uint GLOB = FourCC.Of( "GLOB" );
	static readonly uint FLTV = FourCC.Of( "FLTV" );
}

/// <summary>
/// The game clock, as Calendar::Update advances it: GameHour += TimeScale × real seconds / 3600, and each time it passes
/// 24 a day is taken off and GameDaysPassed goes up by one.
/// </summary>
public static class GameClock
{
	public static (float Hour, int DaysPassed) Advance( float hour, int daysPassed, float realSeconds, float timeScale )
	{
		hour += timeScale * realSeconds / 3600f;
		while ( hour > 24f )
		{
			hour -= 24f;
			daysPassed++;
		}
		return (hour, daysPassed);
	}

	/// <summary>"HH:MM" for an hour of the day.</summary>
	public static string Format( float hour )
	{
		int minutes = (int)MathF.Round( Math.Clamp( hour, 0, 24 ) * 60 );
		return $"{minutes / 60 % 24:00}:{minutes % 60:00}";
	}
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Oblivion.Formats.Plugin;

namespace Oblivion.Formats.World;

/// <summary>
/// A sound (SOUN): its file, relative to Data\Sound (a folder, ending in a backslash, plays a random .wav in it), and
/// SNDD/SNDX data as TESSound keeps it: minimum and maximum attenuation distance (×5 and ×100 game units, as
/// AudioManager::SpawnSoundReference sets them), pitch (frequency 1 + pitch ÷ 200), flags, static attenuation.
/// </summary>
public sealed record SoundRecord( uint FormId, string EditorId, string File, int Min, int Max, int Pitch, uint Flags, int StaticAttenuation,
	byte StartTime = 0, byte EndTime = 0 )
{
	/// <summary>
	/// The hours it may play between (SNDX bytes 11 and 10, ×24/256): TESGameSound's begin time is TESSound::GetEndTime
	/// (the high byte) and its end time GetStartTime (the low byte), as AudioManager::SpawnSoundReference sets them.
	/// </summary>
	public float BeginHour => EndTime * 0.09375f;
	public float EndHour => StartTime * 0.09375f;

	/// <summary>
	/// TESGameSound::CanPlayNow's hours test: a window under one step (0.09375 h) long is always open; otherwise begin ≤ end
	/// plays from begin to end, and begin &gt; end wraps past midnight.
	/// </summary>
	public bool PlaysAt( float hour )
	{
		float begin = BeginHour, end = EndHour;
		if ( MathF.Abs( end - begin ) < 0.09375f ) return true;
		if ( begin < end ) return !(begin > hour || end < hour);
		return !(begin > hour && end < hour);
	}

	/// <summary>The static attenuation (hundredths of a decibel) as a gain: 10^(−attenuation ÷ 2000), as TESGameSound::SetVolumeF takes it off.</summary>
	public float StaticGain => MathF.Pow( 10f, -StaticAttenuation / 2000f );

	/// <summary>Flag 0x10: loops. Flag 0x40: 2D (no position, no distance).</summary>
	public bool Loops => (Flags & 0x10) != 0;
	public bool Is2D => (Flags & 0x40) != 0;
	/// <summary>Full volume to here (game units).</summary>
	public float MinDistance => Min * 5f;
	/// <summary>Silent beyond here (game units).</summary>
	public float MaxDistance => Max * 100f;
	/// <summary>The playback rate the game sets.</summary>
	public float Frequency => Pitch / 200f + 1f;
	/// <summary>The archive path of the file or folder.</summary>
	public string ArchivePath => ("sound\\" + File.Replace( '/', '\\' ).TrimStart( '\\' )).ToLowerInvariant();
	public bool IsFolder => File.EndsWith( '\\' ) || File.EndsWith( '/' );
}

/// <summary>What kind of placed object a sound source is, by its base record.</summary>
public enum SoundSourceKind { Sound, Activator, Light, Door }

/// <summary>
/// A base object whose references carry a sound (TES::AttachModel): a SOUN placed itself, an activator's looping sound
/// (ACTI SNAM), a light's sound (LIGH SNAM), a door's loop sound (DOOR BNAM; its SNAM/ANAM open and close sounds aren't
/// attached).
/// </summary>
public readonly record struct SoundSource( uint BaseFormId, SoundSourceKind Kind, uint Sound );

/// <summary>The base objects that attach a sound to their references.</summary>
public static class SoundSources
{
	static readonly uint SNAM = FourCC.Of( "SNAM" ), BNAM = FourCC.Of( "BNAM" );

	public static Dictionary<uint, SoundSource> Read( PluginFile plugin )
	{
		var result = new Dictionary<uint, SoundSource>();
		foreach ( var (type, kind, sub) in new[] { ("SOUN", SoundSourceKind.Sound, 0u), ("ACTI", SoundSourceKind.Activator, SNAM), ("LIGH", SoundSourceKind.Light, SNAM), ("DOOR", SoundSourceKind.Door, BNAM) } )
		{
			if ( plugin.FindTopGroup( FourCC.Of( type ) ) is not { } group ) continue;
			foreach ( var entry in plugin.Children( group ) )
			{
				if ( entry.IsGroup || entry.Record.IsDeleted ) continue;
				if ( kind == SoundSourceKind.Sound ) { result[entry.Record.FormId] = new SoundSource( entry.Record.FormId, kind, entry.Record.FormId ); continue; }
				var record = plugin.ReadRecord( entry.Offset );
				if ( record.Find( sub ) is { Data.Length: >= 4 } s && s.AsUInt32() is var id and not 0 )
					result[record.FormId] = new SoundSource( record.FormId, kind, id );
			}
		}
		return result;
	}
}

/// <summary>The creature sound types (CREATURE_SOUND_TYPE), the CSDT values, in the game's order.</summary>
public enum CreatureSoundType { Left, Right, BackLeft, BackRight, Idle, Aware, Attack, Hit, Death, Weapon }

/// <summary>One of a creature's sounds (CSDT type, CSDI sound, CSDC chance in percent).</summary>
public readonly record struct CreatureSound( CreatureSoundType Type, uint Sound, int Chance );

public static class Sounds
{
	static readonly uint SOUN = FourCC.Of( "SOUN" ), FNAM = FourCC.Of( "FNAM" ), SNDD = FourCC.Of( "SNDD" ), SNDX = FourCC.Of( "SNDX" ),
		CSDT = FourCC.Of( "CSDT" ), CSDI = FourCC.Of( "CSDI" ), CSDC = FourCC.Of( "CSDC" );

	public static Dictionary<uint, SoundRecord> Read( PluginFile plugin )
	{
		var result = new Dictionary<uint, SoundRecord>();
		if ( plugin.FindTopGroup( SOUN ) is not { } group ) return result;
		foreach ( var entry in plugin.Children( group ) )
		{
			if ( entry.IsGroup || entry.Record.IsDeleted ) continue;
			var record = plugin.ReadRecord( entry.Offset );
			var file = record.Find( FNAM )?.AsString();
			if ( string.IsNullOrWhiteSpace( file ) ) continue;
			var data = (record.Find( SNDX ) ?? record.Find( SNDD )) is { Data.Length: >= 8 } d ? d.Span.ToArray() : new byte[12];
			result[record.FormId] = new SoundRecord( record.FormId, record.EditorId, file, data[0], data[1], (sbyte)data[2], BitConverter.ToUInt32( data, 4 ),
				data.Length >= 10 ? BitConverter.ToUInt16( data, 8 ) : 0, data.Length >= 12 ? data[10] : (byte)0, data.Length >= 12 ? data[11] : (byte)0 );
		}
		return result;
	}

	/// <summary>A creature's own sounds, as CreatureSounds::LoadCreatureSound reads them: each CSDI after a CSDT, kept once its CSDC follows.</summary>
	public static CreatureSound[] ReadCreatureSounds( PluginRecord record )
	{
		var result = new List<CreatureSound>();
		int type = -1; uint sound = 0; bool pending = false;
		foreach ( var sub in record.Subrecords )
		{
			if ( sub.Type == CSDT && sub.Data.Length >= 4 ) { type = BitConverter.ToInt32( sub.Data.Span ); pending = false; }
			else if ( sub.Type == CSDI && sub.Data.Length >= 4 ) { sound = BitConverter.ToUInt32( sub.Data.Span ); pending = true; }
			else if ( sub.Type == CSDC && sub.Data.Length >= 1 && pending && type is >= 0 and <= 9 )
			{
				result.Add( new CreatureSound( (CreatureSoundType)type, sound, sub.Data.Span[0] ) );
				pending = false;
			}
		}
		return result.ToArray();
	}

	/// <summary>
	/// The game's pick from a list (CreatureSounds::PickCreatureSound): down the list, the first whose roll (0-99) is under
	/// its chance; none if every roll misses.
	/// </summary>
	public static uint Pick( IEnumerable<CreatureSound> sounds, CreatureSoundType type, Random random )
	{
		foreach ( var s in sounds )
			if ( s.Type == type && s.Sound != 0 && random.Next( 100 ) < s.Chance )
				return s.Sound;
		return 0;
	}

	/// <summary>The animation group enum names, in order (g_apAnimGroupEnumNames): 0-9 are the creature sound types.</summary>
	public static readonly string[] AnimEnumNames = ["Left", "Right", "BackLeft", "BackRight", "Idle", "Aware", "Attack", "Hit", "Death", "Equip", "Unequip", "Face", "StopSounds", "HitShader", "RiderSoft", "RiderLoud"];

	/// <summary>
	/// A sound text key, as TESAnimGroup reads them: "Enum: Name" (an animation enum, by its index), or "Sound: EditorId
	/// [volume [pitch]]" (volume 0-1, stored ×250 then played ÷255; pitch a frequency, 0 = the sound's own).
	/// </summary>
	public static bool TryParseKey( string line, out int enumIndex, out string editorId, out float volume, out float pitch )
	{
		enumIndex = -1; editorId = null; volume = 1; pitch = 0;
		line = line.Trim();
		bool isEnum = line.StartsWith( "Enum:", StringComparison.OrdinalIgnoreCase );
		if ( !isEnum && !line.StartsWith( "Sound:", StringComparison.OrdinalIgnoreCase ) ) return false;
		var parts = line[(line.IndexOf( ':' ) + 1)..].Split( [',', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries );
		if ( parts.Length == 0 ) return false;
		if ( isEnum )
		{
			enumIndex = Array.FindIndex( AnimEnumNames, n => n.Equals( parts[0], StringComparison.OrdinalIgnoreCase ) );
			return enumIndex >= 0;
		}
		editorId = parts[0];
		if ( parts.Length > 1 && float.TryParse( parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var v ) ) volume = (byte)(int)(v * 250) / 255f;
		if ( parts.Length > 2 && float.TryParse( parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var p ) ) pitch = p;
		return true;
	}
}

/// <summary>The PCM samples of a RIFF .wav.</summary>
public static class Wav
{
	public static bool TryPcm( byte[] data, out byte[] samples, out int channels, out int rate, out int bits )
	{
		samples = null; channels = rate = bits = 0;
		if ( data.Length < 12 || data[0] != 'R' || data[1] != 'I' || data[2] != 'F' || data[3] != 'F' ) return false;
		int format = 0;
		for ( int o = 12; o + 8 <= data.Length; )
		{
			int size = BitConverter.ToInt32( data, o + 4 );
			if ( size < 0 || o + 8 + size > data.Length ) size = data.Length - o - 8;
			var id = System.Text.Encoding.ASCII.GetString( data, o, 4 );
			if ( id == "fmt " && size >= 16 )
			{
				format = BitConverter.ToUInt16( data, o + 8 );
				channels = BitConverter.ToUInt16( data, o + 10 );
				rate = BitConverter.ToInt32( data, o + 12 );
				bits = BitConverter.ToUInt16( data, o + 22 );
			}
			else if ( id == "data" )
			{
				if ( format != 1 ) return false;
				samples = data.AsSpan( o + 8, size ).ToArray();
				return channels > 0 && rate > 0 && bits is 8 or 16;
			}
			o += 8 + size + (size & 1);
		}
		return false;
	}
}


using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Oblivion.Formats.World;
using Sandbox;

namespace Sandbox.Mounting.Oblivion;

/// <summary>
/// Plays the game's sounds (SOUN records) from its archives: a folder path plays a random .wav in it (AudioManager::
/// PickRandomFilename), positioned on and following the actor (RegisterMovingSound), heard fully within the record's
/// minimum distance and fading out to its maximum (×5 and ×100 game units).
/// </summary>
static class OblivionSounds
{
	static readonly ConcurrentDictionary<string, string[]> _folders = new( StringComparer.OrdinalIgnoreCase );
	static readonly Dictionary<string, SoundFile> _files = new( StringComparer.OrdinalIgnoreCase );
	static readonly Random _random = new();

	/// <summary>Plays a sound record at an object (null: nothing to play). <paramref name="frequency"/> 0 keeps the record's.</summary>
	public static SoundHandle Play( SoundRecord sound, GameObject at, float volume = 1, float frequency = 0 )
	{
		if ( !at.IsValid() ) return default;
		return Start( sound, at.WorldPosition, at, volume, frequency, loop: false, flat: sound?.Is2D ?? false );
	}

	/// <summary>
	/// Starts a sound record at a point (game sounds placed in the world: a reference's sound, a region sound around the
	/// listener). <paramref name="loop"/> loops the file (one file picked from a folder, as the game picks once per sound);
	/// <paramref name="flat"/> plays it without position (2D), as the record's 2D flag or the game's sound type ask.
	/// </summary>
	public static SoundHandle Start( SoundRecord sound, Vector3 position, GameObject parent, float volume, float frequency, bool loop, bool flat )
	{
		if ( sound is null || OblivionMount.Current?.Archives is not { } archives ) return default;
		var path = sound.ArchivePath;
		if ( sound.IsFolder )
		{
			var files = _folders.GetOrAdd( path, folder => archives.Under( folder )
				.Where( f => f.Path.EndsWith( ".wav", StringComparison.OrdinalIgnoreCase ) && f.Path.LastIndexOf( '/' ) == folder.TrimEnd( '\\' ).Length )
				.Select( f => f.Path ).OrderBy( p => p, StringComparer.Ordinal ).ToArray() );
			if ( files.Length == 0 ) return default;
			path = files[_random.Next( files.Length )];
		}
		var file = Load( path, loop );
		if ( file is null ) return default;

		var handle = Sound.PlayFile( file, volume, frequency > 0 ? frequency : sound.Frequency, 0, 0 );
		if ( !handle.IsValid() ) return handle;
		if ( flat )
			handle.ListenLocal = true;
		else
		{
			handle.Position = position;
			if ( parent.IsValid() ) handle.Parent = parent;
			handle.FalloffMode = SoundFalloffMode.Physical;
			handle.MinDistance = sound.MinDistance * OblivionUnits.Scale;
			handle.Distance = Math.Max( sound.MaxDistance, sound.MinDistance + 1 ) * OblivionUnits.Scale;
		}
		return handle;
	}

	/// <summary>A .wav from the archives as a sound file, made once (PCM by its format chunk, anything else as a .wav).</summary>
	static SoundFile Load( string path, bool loop = false )
	{
		var key = loop ? path + "#loop" : path;
		if ( _files.TryGetValue( key, out var cached ) ) return cached;
		SoundFile file = null;
		try
		{
			var data = OblivionMount.Current.Archives.Read( path );
			if ( data is not null )
			{
				var name = "mount://oblivion/" + path.Replace( '\\', '/' ) + (loop ? "#loop" : "");
				file = Wav.TryPcm( data, out var pcm, out int channels, out int rate, out int bits )
					? SoundFile.FromPcm( name, pcm, new SoundFile.PcmOptions { Channels = channels, Rate = (uint)rate, Bits = bits, Loop = loop } )
					: SoundFile.FromWav( name, data, new SoundFile.LoadOptions { Loop = loop } );
			}
		}
		catch ( Exception e )
		{
			Sandbox.Internal.GlobalGameNamespace.Log.Info( $"Oblivion: couldn't load sound {path}: {e.Message}" );
		}
		_files[key] = file;
		return file;
	}
}

/// <summary>A creature's sounds: animation keys, being hit, dying.</summary>
sealed partial class OblivionCreatureNpc
{
	string _keySequence;
	float _keyTime;
	SoundHandle _voice;

	/// <summary>Its sound list: its own, or its sound creature's (followed until one has its own, as TESCreature::PickCreatureSound).</summary>
	CreatureSound[] SoundList
	{
		get
		{
			var c = Creature;
			for ( int i = 0; c is not null && i < 8; i++ )
			{
				if ( c.OwnSounds ) return c.Sounds ?? [];
				c = OblivionActors.Creatures.GetValueOrDefault( c.SoundCreature );
			}
			return [];
		}
	}

	SoundHandle PlayCreatureSound( CreatureSoundType type, float volume, float frequency, GameObject at = null )
	{
		var id = Sounds.Pick( SoundList, type, _random );
		return id != 0 && OblivionActors.Sounds.TryGetValue( id, out var sound ) ? OblivionSounds.Play( sound, at ?? GameObject, volume, frequency ) : default;
	}

	/// <summary>
	/// The sound keys the playing sequence passed this frame (TESAnimGroup::PlaySounds): "Enum: Left/Right/BackLeft/BackRight"
	/// a footstep (ImpactMixer::PlayFootstep: volume 0.98, frequency 1 + up to 0.15), "Enum: Idle/Aware/Attack" that creature
	/// sound (volume 0.98, frequency 1), "Sound: EditorId [volume [pitch]]" that sound.
	/// </summary>
	void PlaySoundKeys()
	{
		if ( !Renderer.IsValid() || Health <= 0 ) return;
		var name = Renderer.Sequence.Name;
		var sequence = name is null ? null : Sequences?.GetValueOrDefault( name );
		if ( sequence is null || sequence.TextKeys.Length == 0 || sequence.Duration <= 0 ) { _keySequence = name; _keyTime = 0; return; }
		float now = Renderer.Sequence.TimeNormalized * sequence.Duration;
		bool same = _keySequence == name;
		float from = same ? _keyTime : -0.0001f;
		_keySequence = name;
		_keyTime = now;
		if ( same && now == from ) return;

		foreach ( var (time, text) in sequence.TextKeys )
		{
			bool passed = now >= from ? time > from && time <= now : time > from || time <= now; // wrapped round a loop
			if ( !passed ) continue;
			foreach ( var line in text.Split( '\n' ) )
			{
				if ( !Sounds.TryParseKey( line, out var e, out var editorId, out var volume, out var pitch ) ) continue;
				if ( editorId is not null )
				{
					if ( OblivionActors.SoundsByEditorId.TryGetValue( editorId, out var sound ) )
						OblivionSounds.Play( sound, GameObject, volume, pitch > 0 ? pitch : 1 );
				}
				else if ( e is >= 0 and <= 3 )
					PlayCreatureSound( (CreatureSoundType)e, 0.98f, 1 + (float)_random.NextDouble() * 0.15f );
				else if ( e is >= 4 and <= 6 )
					PlayCreatureSound( (CreatureSoundType)e, 0.98f, 1 );
			}
		}
	}

	/// <summary>
	/// Struck: its hit sound, cutting off what it was voicing (Actor's hit reaction, CombatVocalization topic 1 with interrupt:
	/// a creature voices CREA_SOUND_HIT, or its death sound if the blow killed it).
	/// </summary>
	void VoiceHit()
	{
		if ( Health <= 0 ) return;
		if ( _voice.IsValid() && _voice.IsPlaying ) _voice.Stop( 0.05f );
		_voice = PlayCreatureSound( CreatureSoundType.Hit, 1, 0 );
	}

	/// <summary>A blow that hits nothing: the unarmed swish, at the attacker (ImpactMixer::PlayHitSound with no target).</summary>
	void PlayMissSound()
	{
		if ( OblivionActors.SoundsByEditorId.TryGetValue( "WPNSwishHand", out var swish ) ) OblivionSounds.Play( swish, GameObject, 0.98f );
	}

	/// <summary>
	/// A blow landing, as ImpactMixer::PlayHitSound for an unarmed creature: its weapon sound (CREA_SOUND_WEAPON), else the
	/// hand hit, at the target (volume 0.98); and the damage sound for what it hit (bone for an undead creature, fur for
	/// another creature, flesh for anyone else), at a frequency 1 − (damage ÷ base health, at most 1) ÷ 10 − 0.05.
	/// </summary>
	void PlayHitSounds( GameObject target, float damage )
	{
		var at = target.Root;
		var hit = PlayCreatureSound( CreatureSoundType.Weapon, 0.98f, 0, at );
		if ( !hit.IsValid() && OblivionActors.SoundsByEditorId.TryGetValue( "WPNHitHand", out var hand ) ) OblivionSounds.Play( hand, at, 0.98f );
		if ( damage <= 0 ) return;
		var struck = at.GetComponentInChildren<OblivionCreatureNpc>()?.Stats;
		// characters, s&box's own NPCs and players count as people (flesh)
		string name = struck is not { IsCreature: true } ? "PHYDamageFlesh" : struck.CreatureType == 2 ? "PHYDamageBone" : "PHYDamageFur";
		if ( !OblivionActors.SoundsByEditorId.TryGetValue( name, out var damageSound ) ) return;
		float baseHealth = struck?.Health > 0 ? struck.Health : 100;
		float ratio = Math.Min( damage / baseHealth, 1 );
		OblivionSounds.Play( damageSound, at, 0.98f, 1 - ratio / 10 - 0.05f );
	}

	/// <summary>Dying: its death sound (Actor::KillActor, CREA_SOUND_DEATH).</summary>
	void VoiceDeath()
	{
		if ( _voice.IsValid() && _voice.IsPlaying ) _voice.Stop( 0.05f );
		_voice = PlayCreatureSound( CreatureSoundType.Death, 1, 0 );
	}
}

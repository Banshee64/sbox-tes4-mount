using System;
using System.Collections.Generic;
using Oblivion.Formats.Plugin;

namespace Oblivion.Formats.World;

/// <summary>The plugin's float game settings (GMST records whose editor ID starts with f), by editor ID.</summary>
public static class GameSettings
{
	static readonly uint GMST = FourCC.Of( "GMST" ), DATA = FourCC.Of( "DATA" );

	public static Dictionary<string, float> ReadFloats( PluginFile plugin )
	{
		var result = new Dictionary<string, float>( StringComparer.OrdinalIgnoreCase );
		if ( plugin.FindTopGroup( GMST ) is not { } group ) return result;
		foreach ( var entry in plugin.Children( group ) )
		{
			if ( entry.IsGroup || entry.Record.IsDeleted ) continue;
			var record = plugin.ReadRecord( entry.Offset );
			if ( record.EditorId is not { Length: > 1 } id || record.Find( DATA ) is not { Data.Length: >= 4 } data ) continue;
			// float settings (fName) as they are, integer ones (iName) as their value: the combat rules read both by name
			if ( id[0] is 'f' or 'F' ) result[id] = data.AsSingle();
			else if ( id[0] is 'i' or 'I' ) result[id] = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian( data.Span );
		}
		return result;
	}
}

/// <summary>
/// How fast actors move, as the game works it out (GamePlayFormulas::GetActorWalkSpeed and GetActorRunSpeed), in game units
/// per second. The settings default to the game's own values where the plugin doesn't set them.
/// </summary>
public sealed class ActorMovement( IReadOnlyDictionary<string, float> settings )
{
	float Get( string name, float fallback ) => settings is not null && settings.TryGetValue( name, out var v ) ? v : fallback;

	/// <summary>A creature's walk speed: its Speed attribute between fMoveCreatureWalkMin and Max, less encumbrance (none).</summary>
	public float CreatureWalk( float speed, float encumbrance = 0 )
	{
		float min = Get( "fMoveWeightMin", 0 ), max = Get( "fMoveWeightMax", 100 );
		float walk = (1 - (min + encumbrance) / (max - min) * Get( "fMoveEncumEffect", 0.4f ))
			* (Get( "fMoveCreatureWalkMin", 5 ) + (Get( "fMoveCreatureWalkMax", 300 ) - Get( "fMoveCreatureWalkMin", 5 )) * speed * 0.01f);
		return Math.Max( walk, 0 );
	}

	/// <summary>Run speed from walk speed and Athletics (a creature's combat skill).</summary>
	/// <summary>
	/// GamePlayFormulas::GetActorWalkSpeed for a character (game units/s): its own walk range, and with no weapon drawn
	/// the no-weapon encumbrance effect and ×fMoveNoWeaponMult. Encumbrance is capped at fMoveWeightMax first.
	/// </summary>
	public float CharacterWalk( float speed, bool weaponDrawn, float encumbrance = 0 )
	{
		float min = Get( "fMoveWeightMin", 0 ), max = Get( "fMoveWeightMax", 100 );
		encumbrance = Math.Min( encumbrance, max );
		float effect = weaponDrawn ? Get( "fMoveEncumEffect", 0.4f ) : Get( "fMoveEncumEffectNoWea", 0.3f );
		float walk = (1 - (encumbrance + min) / (max - min) * effect)
			* (Get( "fMoveCharWalkMin", 90 ) + (Get( "fMoveCharWalkMax", 130 ) - Get( "fMoveCharWalkMin", 90 )) * (speed * 0.01f));
		if ( !weaponDrawn ) walk *= Get( "fMoveNoWeaponMult", 1.2f );
		return Math.Max( walk, 0 );
	}

	public float Run( float walk, float athletics ) => walk * (Get( "fMoveRunAthleticsMult", 1 ) * athletics * 0.01f + Get( "fMoveRunMult", 3 ));
}

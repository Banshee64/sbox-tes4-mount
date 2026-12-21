using System;
using System.Linq;

namespace Sandbox.Mounting.Oblivion;

/// <summary>
/// What the other machines need to show an NPC the host runs. The brain isn't networked (it's added on each machine), so
/// the host writes its state into the NPC's tags, which are: fighting, fleeing, and the last action it played (a counter
/// and the sequence's index among the model's, so the same attack plays everywhere). The others read them back.
/// </summary>
partial class OblivionCreatureNpc
{
	const string CombatTag = "obl.combat", FleeTag = "obl.flee", ActionTagPrefix = "obl.act.";

	bool _remoteCombat, _remoteFlee;
	string _sharedAction;
	string[] _sequenceNames;
	object _sequenceNamesFor;
	Vector3 _lastPosition;
	bool _hasLastPosition, _readOnce;

	/// <summary>Whether it's fighting: its own decision on the host, the shared one elsewhere.</summary>
	bool InCombat => IsProxy ? _remoteCombat : CombatTarget.IsValid();

	/// <summary>Whether it's fleeing: its own decision on the host, the shared one elsewhere.</summary>
	bool IsFleeing => IsProxy ? _remoteFlee : Fleeing;

	/// <summary>The model's sequence names in a fixed order, the same on every machine.</summary>
	string[] SequenceNames()
	{
		var sequences = Sequences;
		if ( sequences is null ) return null;
		if ( !ReferenceEquals( _sequenceNamesFor, sequences ) )
		{
			_sequenceNames = sequences.Keys.OrderBy( k => k, StringComparer.Ordinal ).ToArray();
			_sequenceNamesFor = sequences;
		}
		return _sequenceNames;
	}

	static void SetTag( GameObject go, string tag, bool on )
	{
		if ( go.Tags.Has( tag ) == on ) return;
		if ( on ) go.Tags.Add( tag ); else go.Tags.Remove( tag );
	}

	/// <summary>The host: its fighting and fleeing state and its last action, into the tags (only what changed).</summary>
	void Share()
	{
		if ( !GameObject.IsValid() ) return;
		SetTag( GameObject, CombatTag, CombatTarget.IsValid() );
		SetTag( GameObject, FleeTag, Fleeing );
		if ( _action is null || SequenceNames() is not { } names ) return;
		int index = Array.IndexOf( names, _action );
		if ( index < 0 ) return;
		string tag = $"{ActionTagPrefix}{ActionSerial % 1000}.{index}";
		if ( tag == _sharedAction ) return;
		if ( _sharedAction is not null ) GameObject.Tags.Remove( _sharedAction );
		GameObject.Tags.Add( tag );
		_sharedAction = tag;
	}

	/// <summary>Elsewhere: the host's state from the tags; a new action tag plays that action here (draws and sheathes are
	/// played here anyway, as the shared fighting state changes).</summary>
	void ReadShared()
	{
		var tags = GameObject.Tags;
		_remoteCombat = tags.Has( CombatTag );
		_remoteFlee = tags.Has( FleeTag );
		string action = null;
		foreach ( var tag in tags.TryGetAll() )
			if ( tag.StartsWith( ActionTagPrefix, StringComparison.Ordinal ) ) { action = tag; break; }
		if ( action is null || action == _sharedAction ) { _readOnce = true; return; }
		bool first = !_readOnce;
		_readOnce = true;
		_sharedAction = action;
		if ( first ) return; // there when it was first seen (joined after it started): nothing to replay
		var parts = action[ActionTagPrefix.Length..].Split( '.' );
		if ( parts.Length != 2 || !int.TryParse( parts[1], out int index ) || SequenceNames() is not { } names || index < 0 || index >= names.Length ) return;
		var name = names[index];
		if ( name.EndsWith( "equip", StringComparison.Ordinal ) ) return;
		PlayAction( name );
	}

	/// <summary>Elsewhere: its speed over the ground from how far its synced position moved this frame.</summary>
	float RemoteSpeed()
	{
		var at = WorldPosition;
		float speed = _hasLastPosition && Time.Delta > 0 ? (at - _lastPosition).WithZ( 0 ).Length / Time.Delta : 0;
		_lastPosition = at;
		_hasLastPosition = true;
		return speed;
	}
}

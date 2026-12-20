using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Sandbox;
using Sandbox.Npcs;
using Sandbox.Npcs.Layers;
using Sandbox.Npcs.Schedules;
using Oblivion.Formats.World;

namespace Sandbox.Mounting.Oblivion;

/// <summary>How fast each baked sequence of an actor model travels (s&amp;box units a second), by model resource name.</summary>
/// <summary>A baked sequence's length (seconds) and text keys (seconds from its start).</summary>
/// <summary>
/// A sequence's length, text keys and the morph weights it drives (per model morph, a weight per frame at
/// <paramref name="FrameRate"/>; null while it holds the morph at 0).
/// </summary>
sealed record ActorSequence( float Duration, (float Time, string Text)[] TextKeys, Dictionary<string, float[]> Morphs = null, float FrameRate = 30 )
{
	/// <summary>The weight a morph has at a time into the sequence (looping ones wrap).</summary>
	public float MorphWeight( string morph, float time, bool looping )
	{
		if ( Morphs is null || !Morphs.TryGetValue( morph, out var weights ) || weights is null || weights.Length == 0 ) return 0;
		if ( looping && Duration > 0 ) time %= Duration;
		float f = Math.Clamp( time * FrameRate, 0, weights.Length - 1 );
		int a = (int)f, b = Math.Min( a + 1, weights.Length - 1 );
		return weights[a] + (weights[b] - weights[a]) * (f - a);
	}

	/// <summary>When the attack lands: the first "Hit" key (keys may carry several lines).</summary>
	public float? Hit => TextKeys.Where( k => k.Text.Split( '\n' ).Any( l => l.Trim().Equals( "Hit", StringComparison.OrdinalIgnoreCase ) ) )
		.Select( k => (float?)k.Time ).FirstOrDefault();
}

static class ActorLocomotion
{
	static readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, float>> _speeds = new( StringComparer.OrdinalIgnoreCase );
	static readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, ActorSequence>> _sequences = new( StringComparer.OrdinalIgnoreCase );

	public static void RegisterSequences( string model, IReadOnlyDictionary<string, ActorSequence> sequences, string[] animatedMorphs = null )
	{
		if ( string.IsNullOrEmpty( model ) ) return;
		_sequences[Normalise( model )] = sequences;
		_morphs[Normalise( model )] = animatedMorphs ?? [];
	}

	/// <summary>The model's morphs that its sequences drive ("geometry|frame").</summary>
	public static string[] AnimatedMorphs( string model ) =>
		model is not null && _morphs.TryGetValue( Normalise( model ), out var m ) ? m : [];

	static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string[]> _morphs = new();

	public static IReadOnlyDictionary<string, ActorSequence> Sequences( string model ) =>
		model is not null && _sequences.TryGetValue( Normalise( model ), out var s ) ? s : null;

	public static void Register( string model, IReadOnlyDictionary<string, float> speeds )
	{
		if ( !string.IsNullOrEmpty( model ) ) _speeds[Normalise( model )] = speeds;
	}

	public static IReadOnlyDictionary<string, float> Get( string model ) =>
		model is not null && _speeds.TryGetValue( Normalise( model ), out var s ) ? s : null;

	// registered under the loader's name ("mount://oblivion/animated/creatures/x.vmdl" or without the scheme and extension)
	static string Normalise( string path )
	{
		path = path.Replace( '\\', '/' );
		int scheme = path.IndexOf( "://", StringComparison.Ordinal );
		if ( scheme >= 0 ) path = path[(path.IndexOf( '/', scheme + 3 ) + 1)..];
		if ( path.EndsWith( ".vmdl", StringComparison.OrdinalIgnoreCase ) ) path = path[..^5];
		return path.ToLowerInvariant();
	}
}

/// <summary>
/// An Oblivion creature's brain on the engine's NPC framework (phase 1: it wanders on the navmesh). The prefab carries the
/// engine's NavMeshAgent and NavigationLayer; this component is added at runtime by <see cref="StreamerWatcher"/>, hidden
/// and unsaved, because a mount's component types don't survive the game's prefab and scene serialisation.
/// <para>
/// It plays the creature's own sequences as the game does: idle standing, forward walking, fastforward running, each at the
/// playback rate that matches its root's travel to the speed it's moving at (so feet don't slide).
/// </para>
/// </summary>
sealed partial class OblivionCreatureNpc : BaseNpc
{
	public const string Tag = "oblivion_creature";

	/// <summary>The creature it is (for a leveled list, the one it picked).</summary>
	public CreatureRecord Creature { get; private set; }
	/// <summary>The AI package running (the first whose conditions hold), or null: it stands.</summary>
	public PackageRecord Package { get; private set; }

	/// <summary>Where it was placed: a menu spawn's editor location.</summary>
	Vector3 _home;
	static readonly Random _random = new();

	/// <summary>
	/// The engine NPC faction it shows s&amp;box's own NPCs, so their senses treat it right from the start: a creature the game
	/// would attack a player on sight (its engage score against the player stand-ins, and it doesn't flee at full health) is a
	/// monster, which allies and enemies fight and citizens fear; any other is a citizen, wildlife.
	/// </summary>
	public override string Faction => Stats is { } s && HostileToPlayers( s ) ? Factions.Monster : Factions.Citizen;

	static bool HostileToPlayers( ActorStats s ) =>
		Formulas.WantsEngageCombat( s.Aggression, Formulas.Disposition( s.Personality, OblivionTargets.PlayerPersonality, 0, false ), 500 ) > 0
		&& !Formulas.ChoosesFlee( s.Confidence, 1, Formulas.AttackDamage( s, 1, OblivionTargets.PlayerLevel ) );

	/// <summary>Its actor values for the AI (creature or character).</summary>
	public ActorStats Stats { get; private set; }

	string _sequence;
	IReadOnlyDictionary<string, float> _speeds;

	protected override void OnStart()
	{
		_sinceStart = 0;
		_home = WorldPosition;
		Identify();
		SetUpHealth();
		Renderer ??= GameObject.GetComponentInChildren<SkinnedModelRenderer>();
		// a prefab normally wires these by reference; this component is added at runtime, so it finds them itself
		Animation ??= GetComponent<AnimationLayer>();
		if ( GetComponent<NavigationLayer>() is { } navigation ) SetMovement( navigation );
		// a map that has no navmesh of its own gets one (Tamriel's streamer builds tiles around loaded cells instead)
		if ( !Scene.NavMesh.IsEnabled && !StreamerWatcher.IsOblivionWorld( Scene ) )
			Scene.NavMesh.IsEnabled = true;
		base.OnStart();
	}

	/// <summary>Which creature this is, from the prefab's tag; a leveled list picks one and wears its model.</summary>
	void Identify()
	{
		foreach ( var tag in GameObject.Tags.TryGetAll() )
		{
			if ( tag.StartsWith( OblivionActors.NpcTagPrefix ) && uint.TryParse( tag[OblivionActors.NpcTagPrefix.Length..], System.Globalization.NumberStyles.HexNumber, null, out var npc ) )
				Stats ??= OblivionActors.Characters.GetValueOrDefault( npc );
			else if ( tag.StartsWith( OblivionActors.CreatureTagPrefix ) && uint.TryParse( tag[OblivionActors.CreatureTagPrefix.Length..], System.Globalization.NumberStyles.HexNumber, null, out var crea ) )
				Creature ??= OblivionActors.Creatures.GetValueOrDefault( crea );
			else if ( tag.StartsWith( OblivionActors.LeveledTagPrefix ) && uint.TryParse( tag[OblivionActors.LeveledTagPrefix.Length..], System.Globalization.NumberStyles.HexNumber, null, out var list ) )
			{
				var picked = OblivionActors.Pick( list, _random );
				if ( picked is not null && picked != Creature )
				{
					Creature = picked;
					_ = WearModelOf( picked );
				}
			}
		}
		if ( Creature is not null ) Stats = ActorStats.From( Creature );
		if ( Stats is null ) return;

		// the kill feed and anything else naming it: the game's name for it (FULL), as other NPCs show theirs
		if ( !string.IsNullOrWhiteSpace( Stats.Name ) ) DisplayName = Stats.Name;
		SetUpEquipment();
		ApplySpeeds();
	}

	IReadOnlyDictionary<string, float> _speedsAppliedFor;
	bool _speedsAppliedFighting;

	/// <summary>
	/// The game's movement speeds as its creatures actually cover ground. A high-process actor moves by its animation's root
	/// motion, the group's travel per second times a multiplier set so the walk group goes at the walk or run speed
	/// (Actor::SetAnimationMoveSpeed: a creature measures every movement group against its forward group), then times the
	/// actor's scale (Animation::Update: movementDelta *= GetScale()). Running, a creature's multiplier still comes from its
	/// walk speed (Actor::SetAnimationMoveSpeed: "if (GetActorType()) fspeed = GetRunSpeed(); else fspeed = GetWalkSpeed();",
	/// type 0 being a creature): the run formula is only for characters. So a creature walks at walk speed × scale and runs
	/// at walk speed × (fastforward travel ÷ forward travel) × scale, at walking pace if it has no fastforward group.
	/// Walking unless a package says run (the layer runs beyond RunDistance).
	/// </summary>
	void ApplySpeeds()
	{
		if ( Stats is null || GetComponent<NavigationLayer>() is not { } navigation ) return;
		var anims = _speeds ?? ActorLocomotion.Get( Renderer?.Model?.ResourcePath ) ?? ActorLocomotion.Get( Renderer?.Model?.Name );
		float scale = Scale;
		if ( Stats.IsCreature )
		{
			float walk = OblivionActors.Movement.CreatureWalk( Stats.Speed );
			float forwardTravel = anims?.GetValueOrDefault( "forward" ) ?? 0, fastTravel = anims?.GetValueOrDefault( "fastforward" ) ?? 0;
			float runRatio = forwardTravel > 0 && fastTravel > 0 ? fastTravel / forwardTravel : 1;
			navigation.WalkSpeed = walk * scale * OblivionUnits.Scale;
			navigation.RunSpeed = walk * runRatio * scale * OblivionUnits.Scale;
		}
		else
		{
			// a character (Actor::SetAnimationMoveSpeed, NPC branch): walk groups go at its walk speed, run groups at its
			// run speed (GetRunSpeed: walk × (athletics × fMoveRunAthleticsMult ÷ 100 + fMoveRunMult)); its fists are up
			// while it fights, which drops the no-weapon walk bonus
			float walk = OblivionActors.Movement.CharacterWalk( Stats.Speed, CombatTarget.IsValid() );
			navigation.WalkSpeed = walk * scale * OblivionUnits.Scale;
			navigation.RunSpeed = OblivionActors.Movement.Run( walk, Stats.Athletics ) * scale * OblivionUnits.Scale;
		}
		navigation.RunDistance = float.MaxValue;
		if ( GetComponent<NavMeshAgent>() is { } agent )
		{
			agent.MaxSpeed = Math.Max( navigation.WalkSpeed, navigation.RunSpeed );
			agent.Acceleration = Math.Max( agent.MaxSpeed * 2, 100 );
		}
		_speedsAppliedFor = anims;
		_speedsAppliedFighting = CombatTarget.IsValid();
	}

	async System.Threading.Tasks.Task WearModelOf( CreatureRecord creature )
	{
		if ( !OblivionActors.AnimatedModels.TryGetValue( creature.FormId, out var loader ) ) return;
		var model = await loader.BuildAsync();
		if ( model is null || model.IsError || !Renderer.IsValid() ) return;
		Renderer.Model = model;
		_speeds = null;
		_sequence = null;
		Sandbox.Internal.GlobalGameNamespace.Log.Info( $"Oblivion: leveled creature '{GameObject.Name}' is {creature.EditorId}" );
	}

	/// <summary>
	/// Whether it's indoors, for IsInInterior. An Oblivion world space is outdoors; on another map it's indoors if there's
	/// something solid above it (the game asks its cell, which other maps don't have).
	/// </summary>
	bool IsInterior()
	{
		if ( StreamerWatcher.IsOblivionWorld( Scene ) ) return false;
		var from = WorldPosition + Vector3.Up * 40;
		var hit = Scene.Trace.Ray( from, from + Vector3.Up * 4096 ).IgnoreGameObjectHierarchy( GameObject.Root ).WithoutTags( "npc", "player" ).Run();
		return hit.Hit;
	}

	/// <summary>A condition function, as far as the mount can answer it (null: not supported, so the condition fails).</summary>
	float? Evaluate( Condition condition ) => condition.Function switch
	{
		Condition.IsInInterior => IsInterior() ? 1 : 0,
		_ => null,
	};

	protected override BaseSchedule SelectSchedule()
	{
		if ( SelectCombatSchedule() is { } combat ) return combat;
		// the first package whose conditions hold runs, as the game's package list does
		var package = Stats?.Packages?.Select( f => OblivionActors.Packages.GetValueOrDefault( f ) )
			.FirstOrDefault( p => p is not null && p.ConditionsHold( Evaluate ) );
		if ( package != Package )
		{
			Package = package;
			Sandbox.Internal.GlobalGameNamespace.Log.Info( $"Oblivion: creature '{GameObject.Name}' ({Stats?.EditorId}) runs package {package?.EditorId ?? "none"}" );
			if ( GetComponent<NavigationLayer>() is { } navigation )
				navigation.RunDistance = package?.AlwaysRun == true ? 0 : float.MaxValue;
		}
		if ( package is null || package.Type != PackageRecord.Wander )
			return null; // only Wander so far: other packages stand

		var wander = GetSchedule<OblivionWanderSchedule>();
		wander.Home = _home;
		wander.Radius = package.Radius;
		wander.Interior = IsInterior();
		wander.Energy = Stats.Energy;
		return wander;
	}

	protected override void OnUpdate()
	{
		base.OnUpdate();
		if ( Health <= 0 ) return;
		UpdateCombatAwareness();
		UpdateFlee();
		UpdateEquipment();
		Animate();
		ApplyMorphs();
		PlaySoundKeys();
		Diagnose();
	}

	RealTimeSince _sinceStart;
	int _reports;

	/// <summary>For the first half minute, how the creature is getting on, every five seconds (to find why one stands still).</summary>
	void Diagnose()
	{
		if ( _reports >= 6 || _sinceStart < 5 * (_reports + 1) ) return;
		_reports++;
		var agent = GetComponent<NavMeshAgent>();
		var nav = Scene.NavMesh;
		var closest = nav.IsEnabled ? nav.GetClosestPoint( WorldPosition, 200 ) : null;
		Sandbox.Internal.GlobalGameNamespace.Log.Info( $"Oblivion: creature '{GameObject.Name}': schedule {ActiveSchedule?.GetType().Name ?? "none"}, " +
			$"navigating {agent?.IsNavigating}, target {agent?.TargetPosition}, speed {agent?.Velocity.WithZ( 0 ).Length:0.0}, max {agent?.MaxSpeed:0.0}, " +
			$"path grids {PathGridStore.Count} cells, navmesh {(nav.IsEnabled ? closest is { } c ? $"{c.Distance( WorldPosition ):0} away" : "none within 200" : "off")}, sequence {_sequence}" );
	}

	float _smoothedSpeed;
	RealTimeSince _sinceSequenceChange = 10;

	/// <summary>
	/// Idle, walk or run, as the game picks its movement animation from whether the actor is moving and how fast, not from
	/// each frame's velocity: a blocked agent's velocity flickers, which restarted the sequence every frame (the pops to the
	/// bind pose). So the speed is smoothed, moving means the agent is navigating at some pace, a change holds for a moment,
	/// and sequences blend into each other.
	/// </summary>
	void Animate()
	{
		if ( !Renderer.IsValid() || PlayingAction ) return;
		_speeds ??= ActorLocomotion.Get( Renderer.Model?.ResourcePath ) ?? ActorLocomotion.Get( Renderer.Model?.Name );
		if ( _speeds is not null && !ReferenceEquals( _speeds, _speedsAppliedFor ) ) ApplySpeeds(); // the model (and its travel) is known now
		else if ( Stats is { IsCreature: false } && CombatTarget.IsValid() != _speedsAppliedFighting ) ApplySpeeds(); // fists up or down
		var agent = GetComponent<NavMeshAgent>();
		float speed = agent.IsValid() ? agent.Velocity.WithZ( 0 ).Length : 0;
		_smoothedSpeed += (speed - _smoothedSpeed) * Math.Clamp( Time.Delta * 6, 0, 1 );
		float scale = Renderer.LocalScale.x > 0 ? Renderer.LocalScale.x : 1; // a scaled model's root travels scaled
		bool moving = agent.IsValid() && agent.IsNavigating && _smoothedSpeed > 4;

		string sequence = "idle";
		float rate = 1;
		if ( moving && _speeds is not null )
		{
			string forward = MoveGroup( "forward" ), fastForward = MoveGroup( "fastforward" );
			float walk = _speeds.GetValueOrDefault( forward ) * scale, run = _speeds.GetValueOrDefault( fastForward ) * scale;
			var navigation = GetComponent<NavigationLayer>();
			float walkSpeed = navigation?.WalkSpeed ?? walk, runSpeed = navigation?.RunSpeed ?? run;
			bool running = run > 0 && _smoothedSpeed > (walkSpeed + runSpeed) * 0.5f;
			sequence = running ? fastForward : walk > 0 ? forward : "idle";
			float animated = running ? run : walk;
			// the game plays the group at the speed multiplier: travel covered ÷ the group's own travel at this scale
			if ( animated > 0 ) rate = Math.Clamp( _smoothedSpeed / animated, 0.1f, 10f );
		}
		// fighting, the hand-to-hand versions of the movement groups where it has them
		// (a character's weaponless "walk" groups give way to its "handtohand" ones)
		if ( CombatTarget.IsValid() && !Fleeing && FindSequence( sequence.StartsWith( "walk" ) ? sequence[4..] : sequence ) is { } combatSequence ) sequence = combatSequence;
		if ( _action is not null ) { _action = null; _sequence = null; } // an attack just ended: back to moving or standing
		if ( _sequence != sequence && (_sequence is null || _sinceSequenceChange > 0.4f) )
		{
			Renderer.UseAnimGraph = false;
			Renderer.Sequence.Blending = true;
			Renderer.Sequence.Name = sequence;
			Renderer.Sequence.Looping = true;
			_sequence = sequence;
			_sinceSequenceChange = 0;
		}
		Renderer.Sequence.PlaybackRate = _sequence == "idle" ? 1 : rate;
	}

	/// <summary>A movement group by the game's name: a creature's own ("forward"), or a character's weaponless one ("walkforward").</summary>
	string MoveGroup( string name ) =>
		Sequences is { } sequences && !sequences.ContainsKey( name ) && sequences.ContainsKey( "walk" + name ) ? "walk" + name : name;
}

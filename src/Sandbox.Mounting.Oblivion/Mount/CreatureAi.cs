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

	/// <summary>When the attack lands: the first "Hit" key.</summary>
	public float? Hit => KeyTime( "Hit" );

	/// <summary>When the first key holding this line comes (a key may carry several lines, one per text line), or null.</summary>
	public float? KeyTime( string line )
	{
		foreach ( var (time, text) in TextKeys )
			if ( HasLine( text, line ) ) return time;
		return null;
	}

	/// <summary>Whether a text key holds a line (case ignored, spaces round it ignored).</summary>
	public static bool HasLine( string text, string line )
	{
		if ( text is null ) return false;
		foreach ( var part in text.Split( '\n' ) )
			if ( part.Trim().Equals( line, StringComparison.OrdinalIgnoreCase ) ) return true;
		return false;
	}
}

static class ActorLocomotion
{
	/// <summary>How fast each baked sequence of an actor model travels (s&amp;box units a second), by model resource name.</summary>
	static readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, float>> _speeds = new( StringComparer.OrdinalIgnoreCase );
	static readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, ActorSequence>> _sequences = new( StringComparer.OrdinalIgnoreCase );
	static readonly ConcurrentDictionary<string, string[]> _morphs = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>Forgets the last mount's models.</summary>
	public static void Reset()
	{
		_speeds.Clear();
		_sequences.Clear();
		_morphs.Clear();
	}

	public static void RegisterSequences( string model, IReadOnlyDictionary<string, ActorSequence> sequences, string[] animatedMorphs = null )
	{
		if ( string.IsNullOrEmpty( model ) ) return;
		_sequences[Normalise( model )] = sequences;
		_morphs[Normalise( model )] = animatedMorphs ?? [];
	}

	/// <summary>The model's morphs that its sequences drive ("geometry|frame").</summary>
	public static string[] AnimatedMorphs( string model ) =>
		model is not null && _morphs.TryGetValue( Normalise( model ), out var m ) ? m : null;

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
	public override string Faction => Stats is not null && HostileToPlayers() ? Factions.Monster : Factions.Citizen;

	bool HostileToPlayers() =>
		Formulas.WantsEngageCombat( Stats.Aggression, Formulas.Disposition( Stats.Personality, OblivionTargets.PlayerPersonality, 0, false ), 500 ) > 0
		&& !ChoosesFlee( 1 );

	/// <summary>Its actor values for the AI (creature or character).</summary>
	public ActorStats Stats { get; private set; }

	string _sequence;

	protected override void OnStart()
	{
		_sinceStart = 0;
		_home = WorldPosition;
		// a prefab normally wires these by reference; this component is added at runtime, so it finds them itself (the
		// renderer first: a leveled list's pick swaps its model, and its speeds come from the model)
		Renderer ??= GameObject.GetComponentInChildren<SkinnedModelRenderer>();
		Animation ??= GetComponent<AnimationLayer>();
		if ( GetComponent<NavigationLayer>() is { } navigation ) SetMovement( navigation );
		Identify();
		SetUpHealth();
		// a map that has no navmesh of its own gets one (Tamriel's streamer builds tiles around loaded cells instead)
		if ( !Scene.NavMesh.IsEnabled && !StreamerWatcher.IsOblivionWorld( Scene ) )
			Scene.NavMesh.IsEnabled = true;
		base.OnStart();
	}

	protected override void OnDestroy()
	{
		base.OnDestroy();
	}

	/// <summary>Which creature this is, from the prefab's tag; a leveled list picks one and wears its model.</summary>
	void Identify()
	{
		CreatureRecord picked = null;
		foreach ( var tag in GameObject.Tags.TryGetAll() )
		{
			if ( tag.StartsWith( OblivionActors.NpcTagPrefix ) && uint.TryParse( tag[OblivionActors.NpcTagPrefix.Length..], System.Globalization.NumberStyles.HexNumber, null, out var npc ) )
				Stats ??= OblivionActors.Characters.GetValueOrDefault( npc );
			else if ( tag.StartsWith( OblivionActors.CreatureTagPrefix ) && uint.TryParse( tag[OblivionActors.CreatureTagPrefix.Length..], System.Globalization.NumberStyles.HexNumber, null, out var crea ) )
				Creature ??= OblivionActors.Creatures.GetValueOrDefault( crea );
			else if ( tag.StartsWith( OblivionActors.LeveledTagPrefix ) && uint.TryParse( tag[OblivionActors.LeveledTagPrefix.Length..], System.Globalization.NumberStyles.HexNumber, null, out var list ) )
			{
				if ( OblivionActors.Pick( list, _random ) is { } pick && pick != Creature )
					Creature = picked = pick;
			}
		}
		if ( Creature is not null ) Stats = ActorStats.From( Creature );
		if ( Stats is null ) return;

		// the kill feed and anything else naming it: the game's name for it (FULL), as other NPCs show theirs
		if ( !string.IsNullOrWhiteSpace( Stats.Name ) ) DisplayName = Stats.Name;
		SetUpEquipment();
		ApplySpeeds();
		if ( picked is not null ) _ = WearModelOf( picked );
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
	/// Walking unless its package says run (the layer runs beyond RunDistance).
	/// </summary>
	void ApplySpeeds()
	{
		if ( Stats is null || GetComponent<NavigationLayer>() is not { } navigation ) return;
		RefreshModel();
		var anims = _speeds;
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
			float walk = OblivionActors.Movement.CharacterWalk( Stats.Speed, InCombat );
			navigation.WalkSpeed = walk * scale * OblivionUnits.Scale;
			navigation.RunSpeed = OblivionActors.Movement.Run( walk, Stats.Athletics ) * scale * OblivionUnits.Scale;
		}
		navigation.RunDistance = Package?.AlwaysRun == true ? 0 : float.MaxValue;
		if ( GetComponent<NavMeshAgent>() is { } agent )
		{
			agent.MaxSpeed = Math.Max( navigation.WalkSpeed, navigation.RunSpeed );
			agent.Acceleration = Math.Max( agent.MaxSpeed * 2, 100 );
		}
		_speedsAppliedFor = anims;
		_speedsAppliedFighting = InCombat;
	}

	/// <summary>A leveled list's pick: its animated model, its base scale (BNAM) and its controller shape, as its own prefab has.</summary>
	async System.Threading.Tasks.Task WearModelOf( CreatureRecord creature )
	{
		if ( !OblivionActors.AnimatedModels.TryGetValue( creature.FormId, out var loader ) ) return;
		Model model;
		try { model = await loader.BuildAsync(); }
		catch ( Exception e ) { OblivionLog.Error( $"leveled creature {creature.EditorId}'s model", e ); return; }
		if ( !this.IsValid() || Creature != creature || model is not { IsError: false } || !Renderer.IsValid() ) return;
		float scale = creature.BaseScale > 0 ? creature.BaseScale : 1;
		if ( !ReferenceEquals( Renderer.Model, model ) )
		{
			Renderer.Model = model;
			_sequence = null;
			_action = null;
		}
		Renderer.LocalScale = scale;
		RefreshModel();
		ApplySpeeds();
		FitShape( creature, model, scale );
		OblivionLog.Debug( $"leveled creature '{GameObject.Name}' is {creature.EditorId}" );
	}

	/// <summary>
	/// The controller shape of the creature it is: the agent's radius and height and the capsules, as ActorPrefab builds them
	/// for that creature (left alone where the capsule count differs from the prefab's).
	/// </summary>
	void FitShape( CreatureRecord creature, Model model, float scale )
	{
		if ( OblivionMount.Current is not { } mount ) return;
		ActorCollision shape;
		try { shape = ActorPrefab.Shape( mount, creature, model, scale ); }
		catch ( Exception e ) { OblivionLog.Error( $"leveled creature {creature.EditorId}'s shape", e ); return; }
		if ( GetComponent<NavMeshAgent>() is { } agent )
		{
			agent.Radius = shape.Radius * OblivionUnits.Scale;
			agent.Height = shape.Height * OblivionUnits.Scale;
		}
		var capsules = GetComponents<CapsuleCollider>().ToArray();
		if ( capsules.Length != shape.Capsules.Count ) return;
		for ( int i = 0; i < capsules.Length; i++ )
		{
			var k = shape.Capsules[i];
			capsules[i].Radius = k.Radius * OblivionUnits.Scale;
			capsules[i].Start = ActorPrefab.ToRoot( k.A, true );
			capsules[i].End = ActorPrefab.ToRoot( k.B, true );
		}
	}

	// --- the model's registered data, looked up once per model (the lookups normalise its path)

	Model _modelLooked;
	bool _modelFound;
	TimeSince _sinceModelLookup;
	IReadOnlyDictionary<string, float> _speeds;
	IReadOnlyDictionary<string, ActorSequence> _sequences;
	string[] _animatedMorphs = [];

	/// <summary>The playing model's travel speeds, sequences and animated morphs, found again only when the model changes
	/// (or, while it isn't registered, once a second).</summary>
	void RefreshModel()
	{
		var model = Renderer.IsValid() ? Renderer.Model : null;
		if ( ReferenceEquals( model, _modelLooked ) && (_modelFound || _sinceModelLookup < 1) ) return;
		_modelLooked = model;
		_sinceModelLookup = 0;
		_speeds = ActorLocomotion.Get( model?.ResourcePath ) ?? ActorLocomotion.Get( model?.Name );
		_sequences = ActorLocomotion.Sequences( model?.ResourcePath ) ?? ActorLocomotion.Sequences( model?.Name );
		_animatedMorphs = ActorLocomotion.AnimatedMorphs( model?.ResourcePath ) ?? ActorLocomotion.AnimatedMorphs( model?.Name ) ?? [];
		_modelFound = model is null || _sequences is not null;
	}

	// --- where it is: an Oblivion world space, indoors or out, checked once a second

	bool _interior, _worldChecked;
	TimeSince _sinceWorldCheck;

	/// <summary>
	/// Whether it's indoors, for IsInInterior. An Oblivion world space is outdoors; on another map it's indoors if there's
	/// something solid above it (the game asks its cell, which other maps don't have). Looked again once a second.
	/// </summary>
	public bool IsInterior()
	{
		if ( _worldChecked && _sinceWorldCheck < 1 ) return _interior;
		_worldChecked = true;
		_sinceWorldCheck = 0;
		if ( StreamerWatcher.IsOblivionWorld( Scene ) ) return _interior = false;
		var from = WorldPosition + Vector3.Up * 40;
		var hit = Scene.Trace.Ray( from, from + Vector3.Up * 4096 ).IgnoreGameObjectHierarchy( GameObject.Root ).WithoutTags( "npc", "player" ).Run();
		return _interior = hit.Hit;
	}

	/// <summary>Outdoors (the game's exterior cells: detection and flee distances are longer there).</summary>
	public bool Exterior => !IsInterior();

	/// <summary>A condition function, as far as the mount can answer it (null: not supported, so the condition fails).</summary>
	float? Evaluate( Condition condition ) => condition.Function switch
	{
		Condition.IsInInterior => IsInterior() ? 1 : 0,
		_ => null,
	};

	bool _packageChecked, _wanderStale = true;
	TimeSince _sincePackageCheck;

	protected override BaseSchedule SelectSchedule()
	{
		if ( SelectCombatSchedule() is { } combat ) return combat;
		// the first package whose conditions hold runs, as the game's package list does; the list is looked through again
		// once a second (stand-in interval: the engine asks for a schedule every frame)
		if ( !_packageChecked || _sincePackageCheck > 1 )
		{
			_packageChecked = true;
			_sincePackageCheck = 0;
			PackageRecord package = null;
			if ( Stats?.Packages is { } packages )
				foreach ( var formId in packages )
					if ( OblivionActors.Packages.GetValueOrDefault( formId ) is { } p && p.ConditionsHold( Evaluate ) ) { package = p; break; }
			if ( package != Package )
			{
				Package = package;
				_wanderStale = true;
				OblivionLog.Debug( $"creature '{GameObject.Name}' ({Stats?.EditorId}) runs package {package?.EditorId ?? "none"}" );
				if ( GetComponent<NavigationLayer>() is { } navigation )
					navigation.RunDistance = package?.AlwaysRun == true ? 0 : float.MaxValue;
			}
		}
		if ( Package is not { } current || current.Type != PackageRecord.Wander )
			return null; // only Wander so far: other packages stand

		var wander = GetSchedule<OblivionWanderSchedule>();
		bool interior = IsInterior();
		if ( _wanderStale || wander.Interior != interior )
		{
			_wanderStale = false;
			wander.Home = _home;
			wander.Radius = current.Radius;
			wander.Interior = interior;
			wander.Energy = Stats.Energy;
		}
		return wander;
	}

	protected override void OnUpdate()
	{
		base.OnUpdate();
		if ( Health <= 0 ) return;
		RefreshModel();
		// The host decides (detection, combat, fleeing, blows); every machine animates from what it shares
		if ( IsProxy ) ReadShared();
		else
		{
			UpdateCombatAwareness();
			UpdateFlee();
			Share();
		}
		UpdateEquipment();
		Animate();
		ApplyMorphs();
		PlaySoundKeys();
		Diagnose();
	}

	TimeSince _sinceStart;
	int _reports;

	/// <summary>With oblivion_debug on, for the first half minute, how the creature is getting on, every five seconds (to find
	/// why one stands still).</summary>
	void Diagnose()
	{
		if ( !OblivionLog.DebugEnabled || _reports >= 6 || _sinceStart < 5 * (_reports + 1) ) return;
		_reports++;
		var agent = GetComponent<NavMeshAgent>();
		var nav = Scene.NavMesh;
		var closest = nav.IsEnabled ? nav.GetClosestPoint( WorldPosition, 200 ) : null;
		OblivionLog.Debug( $"creature '{GameObject.Name}': schedule {ActiveSchedule?.GetType().Name ?? "none"}, " +
			$"navigating {agent?.IsNavigating}, target {agent?.TargetPosition}, speed {agent?.Velocity.WithZ( 0 ).Length:0.0}, max {agent?.MaxSpeed:0.0}, " +
			$"path grids {PathGridStore.Count} cells, navmesh {(nav.IsEnabled ? closest is { } c ? $"{c.Distance( WorldPosition ):0} away" : "none within 200" : "off")}, sequence {_sequence}" );
	}

	float _smoothedSpeed;
	TimeSince _sinceSequenceChange = 10;

	/// <summary>
	/// Idle, walk or run, as the game picks its movement animation from whether the actor is moving and how fast, not from
	/// each frame's velocity: a blocked agent's velocity flickers, which restarted the sequence every frame (the pops to the
	/// bind pose). So the speed is smoothed, moving means the agent is navigating at some pace, a change holds for a moment,
	/// and sequences blend into each other.
	/// </summary>
	void Animate()
	{
		if ( !Renderer.IsValid() || PlayingAction ) return;
		if ( _speeds is not null && !ReferenceEquals( _speeds, _speedsAppliedFor ) ) ApplySpeeds(); // the model (and its travel) is known now
		else if ( Stats is { IsCreature: false } && InCombat != _speedsAppliedFighting ) ApplySpeeds(); // fists up or down
		var agent = GetComponent<NavMeshAgent>();
		// on the host its agent's velocity; elsewhere how far the synced position moved
		float speed = IsProxy ? RemoteSpeed() : agent.IsValid() ? agent.Velocity.WithZ( 0 ).Length : 0;
		_smoothedSpeed += (speed - _smoothedSpeed) * Math.Clamp( Time.Delta * 6, 0, 1 );
		float scale = Scale; // a scaled model's root travels scaled
		bool moving = IsProxy ? _smoothedSpeed > 4 : agent.IsValid() && agent.IsNavigating && _smoothedSpeed > 4;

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
		if ( InCombat && !IsFleeing && FindSequence( sequence.StartsWith( "walk" ) ? sequence[4..] : sequence ) is { } combatSequence ) sequence = combatSequence;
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

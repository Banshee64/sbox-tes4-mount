using System;
using System.Collections.Generic;
using System.Linq;
using Oblivion.Formats.World;
using Sandbox.Npcs;
using Sandbox.Npcs.Layers;
using Sandbox.Npcs.Schedules;
using Sandbox.Npcs.Tasks;

namespace Sandbox.Mounting.Oblivion;

/// <summary>
/// The player as an Oblivion actor sees them. The s&amp;box player has none of the game's stats, so the ones the formulas need
/// stand in: personality 50, sneak 25 while crouched, no boots, no armour, level 1. The light on them is the game's sun at
/// noon (100) under open sky and 30 under a roof: the game sums the scene's lights at the player, which s&amp;box can't tell us.
/// </summary>
static class OblivionTargets
{
	public const int PlayerPersonality = 50;
	public const int PlayerSneak = 25;
	/// <summary>The player's luck stand-in (the s&amp;box player has none), for luck-modified skills.</summary>
	public const int PlayerLuck = 50;
	public const int PlayerLevel = 1;

	public static IEnumerable<GameObject> Players( Scene scene ) =>
		scene.GetAll<PlayerController>().Where( p => p.IsValid() ).Select( p => p.GameObject );

	public static bool IsPlayer( GameObject go ) => go.IsValid() && go.Root.GetComponentInChildren<PlayerController>() is not null;

	/// <summary>
	/// Whether a target is still alive: an NPC (ours or s&amp;box's, even once its brain is switched off for the ragdoll) by
	/// its health and corpse state, a player by their health. Anything else isn't an actor, so it isn't fought.
	/// </summary>
	public static bool IsAlive( GameObject go )
	{
		if ( !go.IsValid() ) return false;
		var root = go.Root;
		if ( root.Tags.Has( "ragdoll" ) ) return false;
		if ( root.GetComponentInChildren<BaseNpc>( true ) is { } npc ) return npc.IsValid() && npc.Enabled && npc.Health > 0;
		if ( IsPlayer( root ) ) return root.GetComponentInChildren<Component.IDamageable>() is not { } d || d.Health > 0;
		return false;
	}

	/// <summary>Whether a player holds a weapon (the sandbox's PlayerInventory.ActiveWeapon), found by name: the mount can't
	/// reference the game's own types.</summary>
	public static bool WeaponDrawn( GameObject player )
	{
		foreach ( var component in player.Root.GetComponentsInChildren<Component>() )
		{
			var type = component.GetType();
			if ( type.Name != "PlayerInventory" ) continue;
			var value = _activeWeapon.GetOrAdd( type, t => t.GetProperty( "ActiveWeapon" ) )?.GetValue( component );
			return value is Component c ? c.IsValid() : value is GameObject g && g.IsValid();
		}
		return false;
	}

	static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, System.Reflection.PropertyInfo> _activeWeapon = new();

	/// <summary>How fast a target moves across the ground, from whatever moves it.</summary>
	public static Vector3 Velocity( GameObject target )
	{
		var root = target.Root;
		if ( root.GetComponentInChildren<PlayerController>() is { } player ) return player.Velocity.WithZ( 0 );
		if ( root.GetComponentInChildren<NavMeshAgent>() is { } agent ) return agent.Velocity.WithZ( 0 );
		if ( root.GetComponentInChildren<Rigidbody>() is { } body ) return body.Velocity.WithZ( 0 );
		return Vector3.Zero;
	}

	/// <summary>Whether a target is running: a player past their walk speed, an NPC past its walking pace.</summary>
	public static bool Running( GameObject target, Vector3 velocity )
	{
		var root = target.Root;
		if ( root.GetComponentInChildren<PlayerController>() is { } player ) return velocity.Length > player.WalkSpeed * 1.1f;
		if ( root.GetComponentInChildren<NavigationLayer>() is { WalkSpeed: > 0 } nav ) return velocity.Length > nav.WalkSpeed * 1.1f;
		return false;
	}

	/// <summary>Whether a target is fighting: one of our creatures with a target, or anyone one of them is fighting.</summary>
	public static bool InCombat( Scene scene, GameObject target )
	{
		var root = target.Root;
		if ( root.GetComponentInChildren<OblivionCreatureNpc>() is { } creature ) return creature.CombatTarget.IsValid();
		return CombatTargets( scene ).Contains( root );
	}

	static readonly HashSet<GameObject> _combatTargets = new();
	static WeakReference<Scene> _combatTargetsScene;
	static float _combatTargetsTime = -1;

	/// <summary>Whom our creatures are fighting (roots), gathered once a frame.</summary>
	static HashSet<GameObject> CombatTargets( Scene scene )
	{
		if ( _combatTargetsTime == Time.Now && _combatTargetsScene is not null && _combatTargetsScene.TryGetTarget( out var last ) && last == scene )
			return _combatTargets;
		_combatTargets.Clear();
		foreach ( var c in scene.GetAll<OblivionCreatureNpc>() )
			if ( c.IsValid() && c.CombatTarget.IsValid() ) _combatTargets.Add( c.CombatTarget.Root );
		_combatTargetsScene = new WeakReference<Scene>( scene );
		_combatTargetsTime = Time.Now;
		return _combatTargets;
	}

	public static float LightOn( Scene scene, GameObject target )
	{
		var from = target.WorldPosition + Vector3.Up * 40;
		var roof = scene.Trace.Ray( from, from + Vector3.Up * 4096 ).IgnoreGameObjectHierarchy( target.Root ).WithoutTags( "npc", "player" ).Run();
		return roof.Hit ? 30 : 100;
	}
}

/// <summary>
/// Combat for an Oblivion creature, on the game's rules: it engages the player when it detects them and its aggression
/// against its disposition says so (AiFormulas::WantsEngageCombat), fights back when hit, flees when its flee score beats
/// its melee score (checked at the start of combat and on each hit), and gives up when it can't detect its target for
/// three seconds. Health is the creature's; death is the engine's ragdoll.
/// </summary>
partial class OblivionCreatureNpc
{
	public GameObject CombatTarget { get; private set; }
	public bool Fleeing { get; private set; }
	public GameObject FleeFrom { get; private set; }
	/// <summary>Hit more than iAIFleeMaxHitCount times while fleeing: it turns and fights, and flees no more.</summary>
	bool _cornered;
	int _hitsWhileFleeing;
	TimeSince _sinceFleeStart, _sinceThreatNear, _sinceDetectionCheck, _sinceDetected;
	GameObject _attackedBy;

	/// <summary>The combat formulas on the mounted game's settings (made again when a remount brings new ones).</summary>
	public static CombatFormulas Formulas
	{
		get
		{
			var settings = OblivionActors.Settings;
			if ( _formulas is null || !ReferenceEquals( _formulasSettings, settings ) )
			{
				_formulas = new CombatFormulas( settings );
				_formulasSettings = settings;
			}
			return _formulas;
		}
	}
	static CombatFormulas _formulas;
	static IReadOnlyDictionary<string, float> _formulasSettings;

	const float U = OblivionUnits.Scale;

	/// <summary>Health and maximum from the creature record, once it's known.</summary>
	void SetUpHealth()
	{
		if ( Stats is null || Stats.Health <= 0 ) return;
		MaxHealth = Stats.Health;
		Health = Stats.Health;
	}

	float Scale => Renderer.IsValid() && Renderer.LocalScale.x > 0 ? Renderer.LocalScale.x : 1;
	public float ReachGame => Stats is null ? 32 : Weapon is not null ? WeaponRules.Reach( Weapon, Scale ) : Formulas.Reach( Stats, Scale );
	/// <summary>A blow's health damage before the target's armour: its weapon's (CalcWeaponDamage) or its unarmed one.</summary>
	public float AttackDamage => Stats is null ? 0 : Weapon is not null && Stats.Npc is { } npc ? WeaponRules.MeleeDamage( Weapon, npc )
		: Formulas.AttackDamage( Stats, 1, OblivionTargets.PlayerLevel );

	/// <summary>The skill it attacks with (CombatController::GetAttackSkill): a creature's combat skill, a character's skill
	/// with its weapon, or hand to hand without one.</summary>
	public int AttackSkill => Stats is null ? 50 : Weapon is not null && Stats.Npc is { } npc ? npc.Skills[WeaponFormulas.SkillFor( Weapon )] : Stats.HandToHand;

	/// <summary>
	/// How much it wants to fight in melee (CombatController::ChooseStrategy's score, which fleeing must beat): with a weapon
	/// CalcWeaponScore (fAIMeleeWeaponMult × CalcWeaponDamage), unless its fists score higher (fAIMeleeHandMult × its
	/// unarmed damage) and its hand-to-hand skill beats its weapon skill; without one its fists' score. (The game would then
	/// fight with its fists; here it keeps its weapon.) At full fatigue and condition.
	/// </summary>
	public float MeleeScore
	{
		get
		{
			if ( Stats is null ) return 0;
			float hand = Formulas.MeleeScore( Formulas.AttackDamage( Stats, 1, OblivionTargets.PlayerLevel ) );
			if ( Weapon is null || Stats.Npc is not { } npc ) return hand;
			int skill = npc.Skills[WeaponFormulas.SkillFor( Weapon )];
			float weapon = WeaponRules.WeaponScore( Weapon, 1, skill, npc.Attributes[NpcStats.Luck], npc.Attributes[NpcStats.Strength], 1 );
			return hand > weapon && Stats.HandToHand > skill ? hand : weapon;
		}
	}

	/// <summary>Whether it flees rather than fights (ChooseStrategy): the flee score beats its melee score and fAICombatFleeScoreThreshold.</summary>
	bool ChoosesFlee( float healthFraction )
	{
		float flee = Formulas.FleeScore( Stats.Confidence, healthFraction );
		return flee > MeleeScore && flee > OblivionActors.Setting( "fAICombatFleeScoreThreshold", 10 );
	}

	float Radius => GetComponent<NavMeshAgent>()?.Radius ?? 16;

	/// <summary>Distance between the edges of the two bodies, game units (the game measures reach between bounds).</summary>
	public float GapTo( GameObject target )
	{
		float centres = WorldPosition.WithZ( 0 ).Distance( target.WorldPosition.WithZ( 0 ) );
		float theirs = target.Root.GetComponentInChildren<NavMeshAgent>()?.Radius ?? 16;
		return Math.Max( centres - Radius - theirs, 0 ) / U;
	}

	/// <summary>Degrees between where it faces and the target (CombatController::IsTargetWithinStrikeAngle).</summary>
	public float AngleTo( GameObject target )
	{
		var to = (target.WorldPosition - WorldPosition).WithZ( 0 );
		if ( to.Length < 0.01f ) return 0;
		float delta = MathF.Abs( WorldRotation.Yaw() - Rotation.LookAt( to.Normal ).Yaw() ) % 360;
		return delta > 180 ? 360 - delta : delta;
	}

	public void FaceTowards( GameObject target, float degreesPerSecond = 360 )
	{
		var to = (target.WorldPosition - WorldPosition).WithZ( 0 );
		if ( to.Length < 0.01f ) return;
		var want = Rotation.FromYaw( Rotation.LookAt( to.Normal ).Yaw() );
		float angle = AngleTo( target );
		float t = angle < 0.5f ? 1 : Math.Clamp( degreesPerSecond * Time.Delta / angle, 0, 1 );
		WorldRotation = Rotation.Slerp( WorldRotation, want, t );
	}

	bool CanSee( GameObject target )
	{
		var eye = WorldPosition + Vector3.Up * Math.Max( (GetComponent<NavMeshAgent>()?.Height ?? 32) * 0.8f, 8 );
		var at = target.WorldPosition + Vector3.Up * 48;
		var hit = Scene.Trace.Ray( eye, at ).IgnoreGameObjectHierarchy( GameObject.Root ).IgnoreGameObjectHierarchy( target.Root ).WithoutTags( "npc" ).Run();
		return !hit.Hit;
	}

	/// <summary>
	/// How well it detects a target (AiFormulas::CalcDetectionLevel). Only a player sneaks (crouched, at the stand-in sneak
	/// skill); NPCs never do. The target's own combat counts, not the observer's.
	/// </summary>
	float DetectionOf( GameObject target, bool exterior )
	{
		var velocity = OblivionTargets.Velocity( target );
		bool moving = velocity.Length > 10;
		bool running = OblivionTargets.Running( target, velocity );
		bool sneaking = target.Root.GetComponentInChildren<PlayerController>()?.IsDucking == true;
		bool attacked = target.Root == _attackedBy;
		float distance = WorldPosition.Distance( target.WorldPosition ) / U;
		if ( distance > Formulas.MaxDetectionDistance( exterior ) ) return Formulas.MinCombatDetection; // HighProcess::RunDetection: lost
		return Formulas.DetectionLevel( distance, exterior, CanSee( target ), moving, running, 0,
			OblivionTargets.InCombat( Scene, target ), OblivionTargets.LightOn( Scene, target ),
			Formulas.LuckModifiedSkill( Stats?.Sneak ?? 5, Stats?.Luck ?? 50 ), // the callers pass luck-modified skills
			sneaking ? Formulas.LuckModifiedSkill( OblivionTargets.PlayerSneak, OblivionTargets.PlayerLuck ) : 0, sneaking, attacked );
	}

	/// <summary>
	/// Its disposition toward a target (Actor::GetDisposition). Another Oblivion creature brings its personality and factions,
	/// and has its weapon out while it fights; a player or an s&amp;box NPC has the stand-in personality and no factions (a
	/// player's weapon is the sandbox's held weapon; an s&amp;box NPC's isn't known, so none).
	/// </summary>
	float DispositionTo( GameObject target )
	{
		int personality = OblivionTargets.PlayerPersonality;
		(uint, int)[] factions = null;
		bool weapon = false;
		if ( target.Root.GetComponentInChildren<OblivionCreatureNpc>() is { Stats: { } other } creature )
		{
			personality = other.Personality;
			factions = other.Factions;
			weapon = creature.CombatTarget.IsValid();
		}
		else if ( OblivionTargets.IsPlayer( target ) )
			weapon = OblivionTargets.WeaponDrawn( target );
		var (reaction, rank) = CombatFormulas.FactionReaction( Stats.Factions, factions, OblivionActors.FactionReactions );
		return Formulas.Disposition( Stats.Personality, personality, reaction, weapon, rank );
	}

	/// <summary>Whether a target may be fought now: the engine's NPC switches (AI off, notarget for players) are honoured.</summary>
	static bool MayTarget( GameObject target ) => !(NpcConVars.NoTarget && OblivionTargets.IsPlayer( target ));

	/// <summary>Twice a second: look for players to engage, or lose the one it's fighting (HighProcess::RunDetection).</summary>
	void UpdateCombatAwareness()
	{
		if ( Stats is null || Health <= 0 || _sinceDetectionCheck < 0.5f ) return;
		_sinceDetectionCheck = 0;
		if ( !NpcConVars.Enabled ) return;

		if ( CombatTarget.IsValid() && !MayTarget( CombatTarget ) ) { StopCombat( "notarget is on" ); return; }
		if ( Fleeing && FleeFrom.IsValid() && !MayTarget( FleeFrom ) ) { StopCombat( "notarget is on" ); return; }
		bool exterior = Exterior;
		if ( CombatTarget.IsValid() )
		{
			if ( !OblivionTargets.IsAlive( CombatTarget ) ) { StopCombat( "its target died" ); return; }
			if ( DetectionOf( CombatTarget, exterior ) > Formulas.MinCombatDetection ) _sinceDetected = 0;
			else if ( _sinceDetected > Formulas.LoseTargetTime && !Fleeing ) StopCombat( "it lost track of its target" );
			return;
		}
		if ( CombatTarget is not null ) { StopCombat( "its target is gone" ); return; }

		// the nearest actor it detects and wants to fight (the game's high process checks every actor near it)
		_candidates.Clear();
		float maxDistance = Formulas.MaxDetectionDistance( exterior ) * U;
		float maxSquared = maxDistance * maxDistance;
		var me = WorldPosition;
		var root = GameObject.Root;
		void Consider( GameObject actor )
		{
			float squared = me.DistanceSquared( actor.WorldPosition );
			if ( squared > maxSquared || actor.Root == root || !MayTarget( actor ) || !OblivionTargets.IsAlive( actor ) ) return;
			_candidates.Add( (actor, MathF.Sqrt( squared ) / U) );
		}
		foreach ( var player in OblivionTargets.Players( Scene ) ) Consider( player );
		foreach ( var npc in Scene.GetAll<BaseNpc>() )
			if ( npc.IsValid() && npc.Health > 0 ) Consider( npc.GameObject );
		_candidates.Sort( ( a, b ) => a.Distance.CompareTo( b.Distance ) );
		foreach ( var (actor, distance) in _candidates )
		{
			float disposition = DispositionTo( actor );
			float engage = Formulas.WantsEngageCombat( Stats.Aggression, disposition, distance );
			if ( engage <= 0 ) continue;
			float detection = DetectionOf( actor, exterior );
			if ( detection <= Formulas.SeenMin ) continue;
			EnterCombat( actor.Root, $"detected at {distance:0} units (detection {detection:0}, disposition {disposition:0}, engage {engage:0})" );
			_candidates.Clear();
			return;
		}
		_candidates.Clear();
	}

	readonly List<(GameObject Actor, float Distance)> _candidates = new();

	void EnterCombat( GameObject target, string why )
	{
		// an s&amp;box NPC it goes for knows it's under attack straight away, as an actor in the game would
		if ( target.Root.GetComponentInChildren<BaseNpc>() is { } other && other is not OblivionCreatureNpc )
			other.SetRelationship( GameObject, Disposition.Hostile, 10 );
		CombatTarget = target;
		_sinceDetected = 0;
		Fleeing = false;
		Log( $"fights {target.Name}: {why}" );
		ChooseStrategy();
	}

	void StopCombat( string why )
	{
		if ( CombatTarget is null && !Fleeing ) return;
		Log( $"stops fighting: {why}" );
		CombatTarget = null;
		Fleeing = false;
		FleeFrom = null;
		_attackedBy = null;
		_cornered = false;
		_hitsWhileFleeing = 0;
	}

	/// <summary>Fight or flee (CombatController::ChooseStrategy).</summary>
	void ChooseStrategy()
	{
		if ( Stats is null || _cornered || !CombatTarget.IsValid() ) return;
		float health = MaxHealth > 0 ? Health / MaxHealth : 1;
		bool flee = ChoosesFlee( health );
		if ( flee && !Fleeing )
		{
			Fleeing = true;
			FleeFrom = CombatTarget;
			_sinceFleeStart = 0;
			_sinceThreatNear = 0;
			_hitsWhileFleeing = 0;
			Log( $"flees (flee score {Formulas.FleeScore( Stats.Confidence, health ):0.0} over melee {MeleeScore:0.0}, health {health:P0})" );
		}
	}

	/// <summary>Whoever it's fighting is its enemy, for the engine's NPC code as well.</summary>
	public override Relationship GetRelationship( GameObject other ) =>
		CombatTarget.IsValid() && other.IsValid() && other.Root == CombatTarget.Root ? new Relationship( Disposition.Hostile, 10 ) : base.GetRelationship( other );

	protected override void OnDamaged( Component.IDamageable.DamageEvent e )
	{
		base.OnDamaged( e );
		VoiceHit();
		var attacker = e.Instigator;
		if ( !attacker.IsValid() || attacker.Root == GameObject.Root || Health <= 0 || !MayTarget( attacker ) ) return;
		_attackedBy = attacker.Root;
		if ( Fleeing )
		{
			if ( ++_hitsWhileFleeing > Formulas.FleeMaxHitCount )
			{
				Fleeing = false;
				_cornered = true;
				CombatTarget = attacker.Root;
				Log( "is cornered and fights back" );
			}
			return;
		}
		if ( !CombatTarget.IsValid() ) EnterCombat( attacker.Root, "it was attacked" );
		else ChooseStrategy();
	}

	/// <summary>While fleeing: safe once no threat has been within the flee distance for fFleeIsSafeTimer, or out of time.</summary>
	void UpdateFlee()
	{
		if ( !Fleeing ) return;
		float distance = FleeFrom.IsValid() ? WorldPosition.Distance( FleeFrom.WorldPosition ) / U : float.MaxValue;
		if ( distance < Formulas.FleeDistance( Exterior ) ) _sinceThreatNear = 0;
		if ( _sinceThreatNear > Formulas.FleeIsSafeTime ) StopCombat( "it got away" );
		else if ( _sinceFleeStart > Formulas.FleeSuccessTimeout ) StopCombat( "it fled long enough" );
	}

	BaseSchedule SelectCombatSchedule()
	{
		if ( Health <= 0 ) return null;
		if ( Fleeing ) return GetSchedule<OblivionFleeSchedule>();
		if ( CombatTarget.IsValid() ) return GetSchedule<OblivionCombatSchedule>();
		return null;
	}

	// --- actions: attack animations play over the movement animation until they end

	string _action;
	float _actionUntil;

	public bool PlayingAction => _action is not null && Time.Now < _actionUntil;

	/// <summary>Counts the actions played: a task tells by it whether its action is still the one playing.</summary>
	public int ActionSerial { get; private set; }

	/// <summary>The playing model's sequences (looked up once per model).</summary>
	public IReadOnlyDictionary<string, ActorSequence> Sequences
	{
		get
		{
			RefreshModel();
			return _sequences;
		}
	}

	/// <summary>The first of the group's names this model has: the hand-to-hand version first, as the game's unarmed groups.</summary>
	public string FindSequence( params string[] names )
	{
		var sequences = Sequences;
		if ( sequences is null ) return null;
		foreach ( var name in names )
		{
			if ( sequences.ContainsKey( WeaponSet + name ) ) return WeaponSet + name;
			if ( sequences.ContainsKey( name ) ) return name;
		}
		return null;
	}

	public ActorSequence PlayAction( string name )
	{
		if ( name is null || !Renderer.IsValid() || Sequences?.GetValueOrDefault( name ) is not { } sequence ) return null;
		Renderer.UseAnimGraph = false;
		Renderer.Sequence.Blending = true;
		Renderer.Sequence.Name = name;
		Renderer.Sequence.Looping = false;
		// attacks play at the weapon's speed (Animation: attack groups × m_fAttackSpeed)
		float rate = name.Contains( "attack" ) ? AttackSpeed : 1;
		Renderer.Sequence.PlaybackRate = rate;
		Renderer.Sequence.Time = 0;
		_action = name;
		ActionSerial++;
		_actionUntil = Time.Now + Math.Max( sequence.Duration / rate, 0.2f );
		_sequence = name;
		_sinceSequenceChange = 0;
		if ( !IsProxy ) Share();
		return sequence;
	}

	/// <summary>A blow landing (Actor::AttackHandling): the target must still be within reach and the hit cone.</summary>
	public void LandBlow( GameObject target )
	{
		if ( !target.IsValid() || Health <= 0 ) return;
		float reach = ReachGame;
		float gap = GapTo( target );
		float angle = AngleTo( target );
		if ( gap > reach + CombatFormulas.ReachMargin( reach ) || angle > Formulas.HitConeAngle )
		{
			Log( $"misses ({gap:0} units away, reach {reach:0}; {angle:0}° off)" );
			PlayMissSound();
			return;
		}
		var damageable = target.Root.GetComponentInChildren<Component.IDamageable>();
		if ( damageable is null ) return;
		float damage = AttackDamage;
		// the target's armour takes its share (Actor's melee hit: min(AR, 100) ÷ 100 of the damage, capped)
		if ( target.Root.GetComponentInChildren<OblivionCreatureNpc>() is { ArmorRating: > 0 } armored )
			damage = WeaponRules.DamageAfterArmor( damage, armored.ArmorRating );
		PlayHitSounds( target, damage );
		damageable.OnDamage( new DamageInfo( damage, GameObject, null )
		{
			Position = target.WorldPosition + Vector3.Up * 40,
			Origin = WorldPosition,
			Normal = (target.WorldPosition - WorldPosition).WithZ( 0 ).Normal,
		} );
		Log( $"hits {target.Name} for {damage:0.0}" );
	}

	/// <summary>
	/// Dead, its animation stops where it is: bones the ragdoll has no body for (the sheep's head) keep that pose instead of
	/// playing on, as the game's dead actors stop animating.
	/// </summary>
	protected override void OnDeath( Component.IDamageable.DeathEvent e )
	{
		base.OnDeath( e );
		VoiceDeath();
		if ( Renderer.IsValid() ) Renderer.Sequence.PlaybackRate = 0;
		_action = null;
	}

	/// <summary>
	/// The morph weights the playing sequence drives (the .kf files' NiGeomMorpherController blocks: the mud crab's eye
	/// stalks, the rat's bite, a dog panting); morphs it doesn't drive go back to 0, the part's own rest.
	/// </summary>
	void ApplyMorphs()
	{
		if ( !Renderer.IsValid() || _animatedMorphs.Length == 0 ) return;
		var sequence = Renderer.Sequence.Name is { } name ? Sequences?.GetValueOrDefault( name ) : null;
		float time = sequence is null ? 0 : Renderer.Sequence.TimeNormalized * sequence.Duration;
		foreach ( var morph in _animatedMorphs )
			Renderer.Morphs.Set( morph, sequence?.MorphWeight( morph, time, false ) ?? 0 );
	}

	void Log( string text ) => OblivionLog.Info( $"creature '{GameObject.Name}' ({Stats?.EditorId}) {text}" );
}

/// <summary>Fighting its combat target: close in, then attack or hold by the game's melee decision.</summary>
sealed class OblivionCombatSchedule : BaseSchedule
{
	public override int Priority => 10;

	protected override void OnStart() => AddTask( new OblivionMeleeTask() );

	protected override bool ShouldCancel() => Npc is not OblivionCreatureNpc { CombatTarget: not null, Fleeing: false } npc || !npc.CombatTarget.IsValid();
}

/// <summary>
/// CombatController's melee loop for a creature: run in until the target is within reach, then each decision roll attack
/// (iAIDefaultAttackChance + skill) against hold (capped by fCombatMaxHoldScore), never holding twice running; an attack
/// plays an attack group (a power attack fAIDefaultPowerAttackChance of the time: forward when the target is beyond 1.25×
/// reach, back when inside fCombatMinEngageDistance) and lands at its "Hit" key.
/// </summary>
sealed class OblivionMeleeTask : BaseTask
{
	static readonly Random _random = new();
	const float U = OblivionUnits.Scale;

	float _waitUntil;
	bool _held, _hitDone, _leftNext;
	float _hitAt = -1;
	int _swingAction = -1;
	GameObject _swingAt;
	// the last path ordered towards the target: a new one only when it has moved or a moment has passed
	bool _moveOrdered;
	Vector3 _movedTowards;
	float _moveOrderedAt;

	protected override TaskResult OnUpdate()
	{
		if ( Npc is not OblivionCreatureNpc npc || npc.Health <= 0 ) return TaskResult.Failed;
		var target = npc.CombatTarget;
		if ( !target.IsValid() || npc.Fleeing ) return TaskResult.Success;
		var navigation = npc.GetComponent<NavigationLayer>();
		var formulas = OblivionCreatureNpc.Formulas;
		float reach = npc.ReachGame;
		float gap = npc.GapTo( target );

		// a swing something else replaced (drawing or sheathing) never lands
		if ( _hitAt >= 0 && npc.ActionSerial != _swingAction ) _hitAt = -1;

		// a swing in progress: keep facing, land it at its Hit key
		if ( npc.PlayingAction )
		{
			npc.FaceTowards( target, 180 );
			if ( !_hitDone && _hitAt >= 0 && Time.Now >= _hitAt )
			{
				_hitDone = true;
				npc.LandBlow( _swingAt );
			}
			return TaskResult.Running;
		}

		if ( gap > reach )
		{
			var at = target.WorldPosition;
			if ( !_moveOrdered || at.Distance( _movedTowards ) > 32 || Time.Now - _moveOrderedAt > 0.25f )
			{
				navigation?.MoveTo( at, reach * 0.75f * U, navigation.RunSpeed, target );
				_moveOrdered = true;
				_movedTowards = at;
				_moveOrderedAt = Time.Now;
			}
			return TaskResult.Running;
		}

		_moveOrdered = false;
		navigation?.Stop();
		npc.FaceTowards( target );
		// not while its weapon is still coming out (or going away)
		if ( Time.Now < _waitUntil || !npc.WeaponReady ) return TaskResult.Running;

		var (attack, hold) = formulas.MeleeScores( npc.AttackSkill, false, false );
		float roll = (float)_random.NextDouble() * (attack + hold);
		if ( (roll < attack || _held) && npc.AngleTo( target ) < formulas.HitConeAngle )
		{
			_held = false;
			Swing( npc, target, reach, gap );
		}
		else if ( !_held )
		{
			_held = true;
			_waitUntil = Time.Now + formulas.HoldMinTime + (float)_random.NextDouble() * (formulas.HoldMaxTime - formulas.HoldMinTime);
		}
		return TaskResult.Running;
	}

	void Swing( OblivionCreatureNpc npc, GameObject target, float reach, float gap )
	{
		var formulas = OblivionCreatureNpc.Formulas;
		string name = null;
		if ( _random.NextDouble() * 100 <= formulas.PowerAttackChance() )
		{
			name = gap > reach * 1.25f ? npc.FindSequence( "attackforwardpower", "attackpower" )
				: gap < formulas.MinEngageDistance ? npc.FindSequence( "attackbackpower", "attackpower" )
				: npc.FindSequence( "attackpower" );
		}
		name ??= _leftNext ? npc.FindSequence( "attackleft", "attackright" ) : npc.FindSequence( "attackright", "attackleft" );
		// creatures with only power attacks (the rat) use them for every blow
		name ??= npc.FindSequence( "attackpower", "attackforwardpower", "attackleftpower", "attackrightpower" );
		_leftNext = !_leftNext;
		var sequence = npc.PlayAction( name );
		if ( sequence is null )
		{
			_waitUntil = Time.Now + 1;
			return;
		}
		_swingAt = target;
		_swingAction = npc.ActionSerial;
		_hitDone = false;
		float rate = npc.AttackSpeed;
		_hitAt = Time.Now + (sequence.Hit ?? sequence.Duration * 0.5f) / rate;
		_waitUntil = Time.Now + sequence.Duration / rate; // straight into the next decision when it ends, as the controller does
	}
}

/// <summary>Running from the threat (the FleePackage): to points the flee distance away, projected onto the navmesh.</summary>
sealed class OblivionFleeSchedule : BaseSchedule
{
	public override int Priority => 20;

	protected override void OnStart() => AddTask( new OblivionFleeTask() );

	protected override bool ShouldCancel() => Npc is not OblivionCreatureNpc { Fleeing: true };
}

sealed class OblivionFleeTask : BaseTask
{
	static readonly Random _random = new();
	Vector3? _goal;
	/// <summary>No new goal before this (game time): a moment after picking one, half a second after finding none.</summary>
	float _pickAfter;

	protected override TaskResult OnUpdate()
	{
		if ( Npc is not OblivionCreatureNpc npc || npc.Health <= 0 ) return TaskResult.Failed;
		if ( !npc.Fleeing ) return TaskResult.Success;
		var navigation = npc.GetComponent<NavigationLayer>();
		var threat = npc.FleeFrom;
		bool arrived = _goal is { } g && npc.WorldPosition.WithZ( 0 ).Distance( g.WithZ( 0 ) ) < 40;
		if ( (_goal is null || arrived || navigation?.IsMoving == false) && Time.Now >= _pickAfter )
		{
			_goal = null;
			var away = threat.IsValid() ? (npc.WorldPosition - threat.WorldPosition).WithZ( 0 ).Normal : Vector3.Forward;
			if ( away.Length < 0.1f ) away = Vector3.Forward;
			float distance = OblivionCreatureNpc.Formulas.FleeDistance( npc.Exterior ) * OblivionUnits.Scale * 0.5f;
			for ( int tries = 0; tries < 8; tries++ )
			{
				var direction = Rotation.FromYaw( ((float)_random.NextDouble() - 0.5f) * 90 ) * away;
				if ( npc.Movement?.ProjectPoint( npc.WorldPosition + direction * distance ) is { } point )
				{
					_goal = point;
					break;
				}
			}
			if ( _goal is { } goal )
			{
				navigation?.MoveTo( goal, 20, navigation.RunSpeed, null );
				_pickAfter = Time.Now + 0.25f; // the path takes a moment to start moving it
			}
			else
				_pickAfter = Time.Now + 0.5f; // nowhere to go: try again shortly, not every frame
		}
		return TaskResult.Running;
	}
}

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Sandbox;
using Sandbox.Npcs;
using Sandbox.Npcs.Layers;
using Sandbox.Npcs.Schedules;

namespace Sandbox.Mounting.Oblivion;

/// <summary>How fast each baked sequence of an actor model travels (s&amp;box units a second), by model resource name.</summary>
static class ActorLocomotion
{
	static readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, float>> _speeds = new( StringComparer.OrdinalIgnoreCase );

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
sealed class OblivionCreatureNpc : BaseNpc
{
	public const string Tag = "oblivion_creature";

	/// <summary>How far from where it started a wandering creature strays (s&amp;box units, ~1,600 game units).</summary>
	public float WanderRadius { get; set; } = 900;

	Vector3 _home;

	public override string Faction => "oblivion_creature";

	string _sequence;
	IReadOnlyDictionary<string, float> _speeds;

	protected override void OnStart()
	{
		_sinceStart = 0;
		_home = WorldPosition;
		Renderer ??= GameObject.GetComponentInChildren<SkinnedModelRenderer>();
		// a prefab normally wires these by reference; this component is added at runtime, so it finds them itself
		Animation ??= GetComponent<AnimationLayer>();
		if ( GetComponent<NavigationLayer>() is { } navigation ) SetMovement( navigation );
		// a map that has no navmesh of its own gets one (Tamriel's streamer builds tiles around loaded cells instead)
		if ( !Scene.NavMesh.IsEnabled && !StreamerWatcher.IsOblivionWorld( Scene ) )
			Scene.NavMesh.IsEnabled = true;
		base.OnStart();
	}

	protected override BaseSchedule SelectSchedule()
	{
		var wander = GetSchedule<PathGridWanderSchedule>();
		wander.Home = _home;
		wander.Radius = WanderRadius;
		return wander;
	}

	protected override void OnUpdate()
	{
		base.OnUpdate();
		Animate();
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

	/// <summary>Idle, walk or run by how fast the agent is going, the walk and run played at the rate that matches it.</summary>
	void Animate()
	{
		if ( !Renderer.IsValid() ) return;
		_speeds ??= ActorLocomotion.Get( Renderer.Model?.ResourcePath ) ?? ActorLocomotion.Get( Renderer.Model?.Name );
		var agent = GetComponent<NavMeshAgent>();
		float speed = agent.IsValid() ? agent.Velocity.WithZ( 0 ).Length : 0;
		float scale = Renderer.LocalScale.x > 0 ? Renderer.LocalScale.x : 1; // a scaled model's root travels scaled

		string sequence = "idle";
		float rate = 1;
		if ( speed > 2 && _speeds is not null )
		{
			float walk = _speeds.GetValueOrDefault( "forward" ) * scale, run = _speeds.GetValueOrDefault( "fastforward" ) * scale;
			bool running = run > 0 && (walk <= 0 || speed > (walk + run) * 0.5f);
			sequence = running ? "fastforward" : walk > 0 ? "forward" : "idle";
			float animated = running ? run : walk;
			if ( animated > 0 ) rate = Math.Clamp( speed / animated, 0.25f, 3f );
		}
		if ( _sequence != sequence )
		{
			Renderer.UseAnimGraph = false;
			Renderer.Sequence.Name = sequence;
			Renderer.Sequence.Looping = true;
			_sequence = sequence;
		}
		Renderer.Sequence.PlaybackRate = rate;
	}
}

using System;
using System.Collections.Generic;
using System.Linq;

namespace Oblivion.Formats.Nif;

using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;
using Quaternion = System.Numerics.Quaternion;

/// <summary>One live particle (NiParticleInfo with its NiPSysData entries), in its system's simulation frame.</summary>
public struct NifParticle
{
	public Vector3 Position, Velocity;
	public float Age, LifeSpan, LastUpdate;
	public ushort Generation;
	public Vector4 Color;
	public float Radius, Size, Angle, RotationSpeed;
}

/// <summary>
/// An NiParticleSystem run the way Gamebryo 2.0 runs one. Its NiPSysEmitterCtlr walks the emitter-active keys over the
/// time since the last update and emits birth rate × time particles (at most 15 a call), aged by when in that window they
/// were born; its NiPSysUpdateCtlr then runs the modifiers in order: age and death, colour by age over the colour keys,
/// grow and fade, rotation, gravity (planar or spherical, decay, turbulence) and drag, then position by velocity. Volume
/// emitters (box, cylinder, sphere) place new particles in their emitter node's space, aimed by declination and planar
/// angle. A world-space system keeps its particles where they were born (in the model's root space here, which is the
/// world's for a placed object that never moves); the others carry them with their node.
/// </summary>
public sealed class NifParticleSimulation
{
	public NifParticleSystem System { get; }
	public int MaxParticles { get; }
	public bool HasColors { get; }
	public bool HasRotations { get; }
	public IReadOnlyList<NifParticle> Particles => _particles;
	public int Count => _particles.Count;

	readonly NifScene _scene;
	readonly List<NifParticle> _particles = new();
	readonly List<NifParticle> _added = new();
	readonly List<NifPSysModifier> _modifiers;
	readonly NifPSysEmitter _emitter;
	readonly NifPSysEmitterController _emitterController;
	readonly NifFloatTrack _birthRate;
	readonly NifBoolTrack _active;
	readonly NifTimeController _update;
	readonly NifColorData _colors;
	readonly Random _random;
	float _lastTime = float.NegativeInfinity;
	float _lastScaled = float.NegativeInfinity;
	float _lastAppTime = float.NegativeInfinity;
	IReadOnlyDictionary<int, NifXform> _worlds;

	public NifParticleSimulation( NifScene scene, NifParticleSystem system, int seed )
	{
		_scene = scene;
		System = system;
		_random = new Random( seed );
		var file = scene.File;
		var data = file.Get<NifPSysData>( system.DataRef );
		MaxParticles = Math.Max( 1, data?.MaxParticles ?? 0 );
		MeshParticles = data?.ParticleMeshes >= 0;
		HasColors = data?.HasColors ?? false;
		HasRotations = data?.HasRotationAngles ?? false;
		// modifiers in their run order (a stable sort by order, as NiParticleSystem::AddModifier inserts them)
		_modifiers = system.Modifiers.Select( file.Get<NifPSysModifier> ).Where( m => m is not null ).OrderBy( m => m.Order ).ToList();
		for ( int at = system.Controller, guard = 0; at >= 0 && guard < 64 && file.Get<NifTimeController>( at ) is { } c; at = c.Next, guard++ )
		{
			if ( c is NifPSysEmitterController emitter && _emitterController is null )
				_emitterController = emitter;
			else if ( c.Type == "NiPSysUpdateCtlr" )
				_update ??= c;
		}
		if ( _emitterController is not null )
		{
			_emitter = _modifiers.OfType<NifPSysEmitter>().FirstOrDefault( m => m.Name == _emitterController.ModifierName );
			_birthRate = NifFloatTrack.From( file, _emitterController.InterpolatorRef );
			_active = NifBoolTrack.From( file, _emitterController.VisibilityInterpolatorRef );
		}
		_colors = _modifiers.OfType<NifPSysColorModifier>().Select( m => file.Get<NifColorData>( m.DataRef ) ).FirstOrDefault( d => d is not null );
	}

	/// <summary>Whether this system runs at all (Gamebryo only updates a system through its NiPSysUpdateCtlr).</summary>
	/// <remarks>Mesh-particle systems (NiMeshPSysData, e.g. the rain) aren't simulated: their particles are meshes, not sprites.</remarks>
	public bool Runs => _update is not null && !MeshParticles;

	/// <summary>Whether the system emits meshes (NiMeshPSysData) rather than sprites.</summary>
	public bool MeshParticles { get; }

	/// <summary>The simulation frame in the model's root space: a world-space system's is unrotated with its node's scale.</summary>
	public NifXform Frame( IReadOnlyDictionary<int, NifXform> worlds )
	{
		var world = worlds.TryGetValue( System.Index, out var w ) ? w : NifXform.Identity;
		return System.WorldSpace ? new NifXform( Vector3.Zero, Quaternion.Identity, world.Scale ) : world;
	}

	NifXform ToFrame( int node )
	{
		var frame = Frame( _worlds );
		var target = node >= 0 && _worlds.TryGetValue( node, out var w ) ? w : (_worlds.TryGetValue( _scene.Root, out var r ) ? r : NifXform.Identity);
		return frame.Inverse() * target;
	}

	/// <summary>
	/// A rough reach of the system from its node (game units, in its frame): emitter extent plus how far its fastest, longest-
	/// lived particle can travel under its forces, plus its largest radius.
	/// </summary>
	public float Reach( IReadOnlyDictionary<int, NifXform> worlds = null )
	{
		if ( _emitter is null ) return 64;
		float offset = 0;
		if ( worlds is not null && _emitter is NifPSysVolumeEmitter { EmitterObject: >= 0 } emitterNode )
		{
			_worlds = worlds;
			offset = ToFrame( emitterNode.EmitterObject ).Translation.Length();
		}
		float life = _emitter.LifeSpan + MathF.Abs( _emitter.LifeSpanVariation ) * 0.5f;
		float speed = MathF.Abs( _emitter.Speed ) + MathF.Abs( _emitter.SpeedVariation ) * 0.5f;
		float force = _modifiers.OfType<NifPSysGravityModifier>().Sum( g => MathF.Abs( g.Strength ) * 1.6f + MathF.Abs( g.Turbulence ) * 500 * g.TurbulenceScale );
		float extent = _emitter is NifPSysVolumeEmitter v ? MathF.Max( MathF.Max( v.Width, v.Height ), MathF.Max( v.Depth, v.Radius ) ) : 0;
		return offset + extent + speed * life + 0.5f * force * life * life + _emitter.InitialRadius + MathF.Abs( _emitter.RadiusVariation );
	}

	float Unit() => (float)_random.NextDouble();
	float Symmetric() => (float)(_random.NextDouble() * 2 - 1);

	/// <summary>Runs the system's controllers for this moment (main loop: once a frame).</summary>
	public void Update( float appTime, float sinceStart, IReadOnlyDictionary<int, NifXform> worlds )
	{
		if ( _update is null ) return;
		_worlds = worlds;
		// After a long gap (the object was out of range) the game skips the missed time rather than catch up
		float life = _emitter?.LifeSpan ?? 0;
		if ( _lastAppTime > float.NegativeInfinity && appTime - _lastAppTime > MathF.Max( life, 0.5f ) )
		{
			_lastScaled = float.NegativeInfinity;
			_lastTime = float.NegativeInfinity;
			_particles.Clear();
			_added.Clear();
		}
		_lastAppTime = appTime;
		float systemTime = appTime * _update.Frequency + _update.Phase;
		if ( _emitterController is not null && _emitter is not null && _birthRate is not null && _active is not null )
			UpdateEmitter( appTime, sinceStart, systemTime );
		UpdateSystem( systemTime );
	}

	void UpdateEmitter( float appTime, float sinceStart, float systemTime )
	{
		var timing = NifTiming.Of( _emitterController );
		float scaled = timing.Scale( appTime, sinceStart );
		if ( _lastScaled == float.NegativeInfinity )
		{
			_lastScaled = scaled;
			return;
		}
		float last = _lastScaled;
		_lastScaled = scaled;
		if ( scaled == last ) return;

		var keys = _active.Keys.Keys;
		if ( keys.Length == 0 )
		{
			// posed: active or not throughout
			if ( _active.Value != 1 ) return;
			float rate = _birthRate.Sample( scaled );
			float delta = scaled >= last ? scaled - last : scaled;
			Emit( systemTime, delta, 0, rate, delta );
			return;
		}

		// The windows the emitter is active in: from a true key to the next false key (or the last key)
		bool looped = scaled < last;
		float lo = timing.HasRange ? timing.Lo : keys[0].Time, hi = timing.HasRange ? timing.Hi : keys[^1].Time;
		for ( int start = 0; start < keys.Length; start++ )
		{
			if ( keys[start].Value == 0 || (start > 0 && keys[start - 1].Value != 0) ) continue;
			int stop = start;
			while ( stop < keys.Length - 1 && keys[stop].Value != 0 ) stop++;
			float emitStart = keys[start].Time, emitStop = keys[stop].Time;
			if ( emitStop <= emitStart ) continue;
			float rate = _birthRate.Sample( emitStart + (emitStop - emitStart) * 0.5f );
			if ( looped )
			{
				// to the end of the loop, then from its start
				EmitWindow( systemTime - (scaled - lo), hi, last, emitStart, emitStop, rate );
				EmitWindow( systemTime, scaled, lo - 1e-6f, emitStart, emitStop, rate );
			}
			else
				EmitWindow( systemTime, scaled, last, emitStart, emitStop, rate );
		}
	}

	/// <summary>NiPSysEmitterCtlr::EmitParticles: the particles born between the last and current key times of a window.</summary>
	void EmitWindow( float time, float current, float last, float emitStart, float emitStop, float rate )
	{
		if ( rate <= 0 || emitStart >= emitStop || current <= emitStart || last >= emitStop )
			return;
		float currentDelta = (current <= emitStop ? current : emitStop) - emitStart;
		float lastDelta = last >= emitStart ? last - emitStart : 0;
		// born after the window closed: none of their age is past the current time
		float overshoot = current > emitStop ? current - emitStop : 0;
		Emit( time - overshoot, currentDelta, lastDelta, rate, currentDelta );
	}

	void Emit( float time, float currentDelta, float lastDelta, float rate, float window )
	{
		int now = (int)(rate * currentDelta);
		int before = (int)(rate * lastDelta);
		int count = Math.Min( now - before, 15 );
		float interval = 1 / rate;
		for ( int k = 0; k < count; k++ )
		{
			float age = window - (++before * interval);
			if ( !EmitOne( time, age ) ) return;
		}
	}

	/// <summary>NiPSysEmitter::EmitParticles for one particle of a given age; false when the system is full.</summary>
	bool EmitOne( float time, float age )
	{
		var e = _emitter;
		float lifeSpan = e.LifeSpan + e.LifeSpanVariation * (Unit() - 0.5f);
		if ( age > lifeSpan ) return true;
		if ( _particles.Count + _added.Count >= MaxParticles ) return false;
		float speed = e.Speed + e.SpeedVariation * (Unit() - 0.5f);
		float declination = e.Declination + e.DeclinationVariation * Symmetric();
		float planar = e.PlanarAngle + e.PlanarAngleVariation * Symmetric();
		float sinDec = MathF.Sin( declination );
		var direction = new Vector3( sinDec * MathF.Cos( planar ), sinDec * MathF.Sin( planar ), MathF.Cos( declination ) );
		var particle = new NifParticle
		{
			Velocity = speed * direction,
			Age = age,
			LifeSpan = lifeSpan,
			Generation = 0,
			Color = e.InitialColor,
			Radius = e.InitialRadius + e.RadiusVariation * Symmetric(),
			Size = 1,
			LastUpdate = time - age,
		};
		if ( e is NifPSysVolumeEmitter volume )
		{
			var toFrame = ToFrame( volume.EmitterObject );
			Vector3 local;
			switch ( volume.Kind )
			{
				case 0:
					local = new Vector3( volume.Width * (Unit() - 0.5f), volume.Height * (Unit() - 0.5f), volume.Depth * (Unit() - 0.5f) );
					break;
				case 1:
				{
					float radius = volume.Radius * Unit(), phi = Unit() * MathF.Tau;
					local = new Vector3( radius * MathF.Cos( phi ), radius * MathF.Sin( phi ), (Unit() - 0.5f) * volume.Height );
					break;
				}
				default:
				{
					float radius = volume.Radius * Unit(), phi = Unit() * MathF.Tau, theta = Unit() * MathF.Tau;
					local = new Vector3( radius * MathF.Sin( theta ) * MathF.Cos( phi ), radius * MathF.Sin( theta ) * MathF.Sin( phi ), radius * MathF.Cos( theta ) );
					break;
				}
			}
			particle.Position = toFrame.Point( local );
			particle.Velocity = toFrame.Direction( particle.Velocity );
		}
		// NiPSysRotationModifier::Initialize
		foreach ( var rotation in _modifiers.OfType<NifPSysRotationModifier>() )
		{
			particle.Angle = rotation.Angle + rotation.AngleVariation * Symmetric();
			float spin = rotation.Speed + rotation.SpeedVariation * Symmetric();
			if ( rotation.RandomSpeedSign && Unit() <= 0.5f ) spin = -spin;
			particle.RotationSpeed = spin;
		}
		_added.Add( particle );
		return true;
	}

	void ResolveAdded()
	{
		_particles.AddRange( _added );
		_added.Clear();
	}

	void UpdateSystem( float time )
	{
		ResolveAdded();
		if ( _lastTime > time )
		{
			_particles.Clear();
			_lastTime = float.NegativeInfinity;
		}
		if ( _lastTime == float.NegativeInfinity ) _lastTime = time;
		foreach ( var modifier in _modifiers )
		{
			if ( !modifier.Active ) continue;
			switch ( modifier )
			{
				case NifPSysAgeDeathModifier: AgeAndDie( time ); break;
				case NifPSysColorModifier: Colors(); break;
				case NifPSysGrowFadeModifier growFade: GrowFade( growFade ); break;
				case NifPSysRotationModifier: Rotate( time ); break;
				case NifPSysGravityModifier gravity: Gravity( gravity, time ); break;
				case NifPSysDragModifier drag: Drag( drag, time ); break;
				case { Type: "NiPSysPositionModifier" }: Move( time ); break;
			}
		}
		_lastTime = time;
	}

	void AgeAndDie( float time )
	{
		for ( int i = _particles.Count - 1; i >= 0; i-- )
		{
			var p = _particles[i];
			p.Age += time - p.LastUpdate;
			if ( p.Age > p.LifeSpan )
			{
				// NiParticlesData::RemoveParticle: the last one takes its place
				_particles[i] = _particles[^1];
				_particles.RemoveAt( _particles.Count - 1 );
				continue;
			}
			_particles[i] = p;
		}
	}

	void Colors()
	{
		if ( _colors is null || _colors.Keys.Keys.Length == 0 ) return;
		float lo = _colors.Keys.Keys[0].Time, hi = _colors.Keys.Keys[^1].Time;
		for ( int i = 0; i < _particles.Count; i++ )
		{
			var p = _particles[i];
			float t = Math.Clamp( p.LifeSpan > 0 ? p.Age / p.LifeSpan : 0, lo, hi );
			p.Color = NifColorKeys.Sample( _colors.Keys, t );
			_particles[i] = p;
		}
	}

	void GrowFade( NifPSysGrowFadeModifier m )
	{
		for ( int i = 0; i < _particles.Count; i++ )
		{
			var p = _particles[i];
			float grow = 1, fade = 1;
			if ( p.Generation == m.GrowGeneration && p.Age < m.GrowTime && m.GrowTime != 0 )
				grow = p.Age / m.GrowTime;
			float left = p.LifeSpan - p.Age;
			if ( p.Generation == m.FadeGeneration && left < m.FadeTime && m.FadeTime != 0 )
				fade = left / m.FadeTime;
			p.Size = MathF.Max( MathF.Min( grow, fade ), 0.0001f );
			_particles[i] = p;
		}
	}

	void Rotate( float time )
	{
		if ( !HasRotations ) return;
		for ( int i = 0; i < _particles.Count; i++ )
		{
			var p = _particles[i];
			p.Angle += (time - p.LastUpdate) * p.RotationSpeed;
			if ( p.Angle > 10 * MathF.PI ) p.Angle = 0;
			else while ( p.Angle > MathF.Tau ) p.Angle -= MathF.Tau;
			_particles[i] = p;
		}
	}

	void Gravity( NifPSysGravityModifier m, float time )
	{
		if ( _particles.Count == 0 || m.GravityObject < 0 ) return;
		var toFrame = ToFrame( m.GravityObject );
		var position = toFrame.Translation;
		var direction = toFrame.Direction( m.Axis );
		if ( direction.LengthSquared() > 0 ) direction = Vector3.Normalize( direction );
		float strength = m.Strength * 1.6f;
		float turbulence = m.Turbulence * m.TurbulenceScale * 500;
		for ( int i = 0; i < _particles.Count; i++ )
		{
			var p = _particles[i];
			float dt = time - p.LastUpdate;
			var kick = m.Turbulence != 0 ? new Vector3( Symmetric(), Symmetric(), Symmetric() ) * turbulence : Vector3.Zero;
			if ( m.ForceType == 0 ) // planar
			{
				float decay = 1;
				if ( m.Decay != 0 )
				{
					float distance = Vector3.Dot( direction, position - p.Position );
					decay = MathF.Exp( (distance < 0 ? m.Decay : -m.Decay) * distance );
				}
				p.Velocity += (kick + direction * strength * decay) * dt;
			}
			else // spherical
			{
				var toward = position - p.Position;
				float distance = toward.Length();
				toward = distance > 0 ? toward / distance : Vector3.Zero;
				if ( m.Decay == 0 )
					// with turbulence Gamebryo leaves the pull unnormalised (it normalises the axis instead)
					p.Velocity += (kick + (m.Turbulence != 0 ? position - p.Position : toward) * strength) * dt;
				else
				{
					float decay = MathF.Exp( -m.Decay * distance );
					// with turbulence Gamebryo pulls along the axis rather than toward the centre
					p.Velocity += (kick + (m.Turbulence != 0 ? direction : toward) * strength * decay) * dt;
				}
			}
			_particles[i] = p;
		}
	}

	void Drag( NifPSysDragModifier m, float time )
	{
		if ( m.Percentage <= 0 || _particles.Count == 0 || m.DragObject < 0 ) return;
		var toFrame = ToFrame( m.DragObject );
		var position = toFrame.Translation;
		var axis = toFrame.Direction( m.Axis );
		if ( axis.LengthSquared() == 0 ) return;
		axis = Vector3.Normalize( axis );
		float falloffSpan = m.RangeFalloff - m.Range;
		for ( int i = 0; i < _particles.Count; i++ )
		{
			var p = _particles[i];
			float distance = (p.Position - position).Length();
			float percentage = m.Percentage;
			float dt = (time - p.LastUpdate) / 0.0333333f;
			if ( distance > m.Range )
			{
				if ( distance >= m.RangeFalloff ) continue;
				percentage *= 1 - (distance - m.Range) / falloffSpan;
			}
			float projection = Vector3.Dot( p.Velocity, axis );
			p.Velocity += (percentage * dt > 1 ? -projection : -percentage * dt * projection) * axis;
			_particles[i] = p;
		}
	}

	void Move( float time )
	{
		ResolveAdded();
		for ( int i = 0; i < _particles.Count; i++ )
		{
			var p = _particles[i];
			p.Position += p.Velocity * (time - p.LastUpdate);
			p.LastUpdate = time;
			_particles[i] = p;
		}
	}
}

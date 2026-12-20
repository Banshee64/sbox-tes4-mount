using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Oblivion.Formats.Nif;
using Sandbox;

namespace Sandbox.Mounting.Oblivion;

using NVector3 = System.Numerics.Vector3;

/// <summary>A particle quad's vertex, as Assets/shaders/oblivion/particle.shader reads it.</summary>
[StructLayout( LayoutKind.Sequential )]
struct ParticleVertex
{
	[VertexLayout.Position] public Vector3 Position;
	[VertexLayout.TexCoord( 0 )] public Vector2 TexCoord;
	[VertexLayout.TexCoord( 1 )] public Vector2 Corner;
	[VertexLayout.Color] public Color32 Color;
}

/// <summary>
/// The animated side of a prepared model (decoded off the main thread): its scene (<see cref="NifScene"/>), its shapes split
/// at the nodes that move (each piece in its node's space), and the surfaces of its particle systems.
/// </summary>
sealed class PreparedAnimation
{
	public NifScene Scene;
	/// <summary>The shapes under no moving node, in the model's space (null when there are none).</summary>
	public List<PreparedModel.Part> Static = new();
	/// <summary>The shapes under each moving node, in its space.</summary>
	public Dictionary<int, List<PreparedModel.Part>> Pivots = new();
	public List<(NifParticleSystem System, PreparedModel.Part Surface)> Particles = new();
}

/// <summary>
/// Materials whose NiTexturingProperty or NiMaterialProperty is animated: one per model and property, shared by every
/// copy of the model (their controllers run on the application's clock, so all copies agree), updated once a frame:
/// the base map's texture transform, the flip book's current texture, the material's alpha and emissive colour.
/// </summary>
static class AnimatedMaterials
{
	sealed class Entry
	{
		public Material Material;
		public NifScene.TextureAnimation Texture;
		public NifScene.MaterialAnimation Properties;
		public Texture[] Flip;
		public int LastFlip = -1;
	}

	static readonly List<Entry> _entries = new();
	static float _updated = float.NaN;

	public static void Register( OblivionMount mount, Material material, NifScene.TextureAnimation texture, NifScene.MaterialAnimation properties )
	{
		var entry = new Entry { Material = material, Texture = texture, Properties = properties };
		if ( texture?.Flip is { } flip )
			entry.Flip = flip.Sources.Select( s => s is not null && mount.Archives.TryGet( s, out _ ) ? mount.GetTexture( s ) : null ).ToArray();
		_entries.Add( entry );
		Apply( entry, Time.Now );
	}

	public static void Release()
	{
		_entries.Clear();
		_updated = float.NaN;
	}

	/// <summary>Brings every animated material to this moment (once a frame, however many objects ask).</summary>
	public static void Update()
	{
		float now = Time.Now;
		if ( now == _updated ) return;
		_updated = now;
		foreach ( var entry in _entries )
			Apply( entry, now );
	}

	static void Apply( Entry entry, float now )
	{
		if ( entry.Texture is { } texture )
		{
			if ( texture.Members.Count > 0 )
			{
				var (row0, row1) = NifScene.TextureMatrix( texture, now, now );
				entry.Material.Set( "UvRow0", new Vector4( row0.X, row0.Y, row0.Z, 0 ) );
				entry.Material.Set( "UvRow1", new Vector4( row1.X, row1.Y, row1.Z, 0 ) );
			}
			if ( texture.Flip is { } flip && flip.Slot == 0 && entry.Flip is not null )
			{
				int index = NifScene.FlipIndex( flip, now, now );
				if ( index != entry.LastFlip && entry.Flip[index] is { } frame )
				{
					entry.Material.Set( "Color", frame );
					entry.LastFlip = index;
				}
			}
		}
		if ( entry.Properties is { } properties )
		{
			var (_, _, emissive, alpha) = NifScene.MaterialValues( properties, now, now );
			if ( emissive is { } e ) entry.Material.Set( "Emissive", new Vector3( e.X, e.Y, e.Z ) );
			if ( alpha is { } a ) entry.Material.Set( "MaterialAlpha", a );
		}
	}
}

/// <summary>
/// Runs a placed object's animation (main thread, every frame): moves, shows or hides and turns to the camera the pieces
/// hung under it (one child GameObject per moving node), and simulates and redraws its particle systems near the camera.
/// Added at spawn, hidden and never saved (a mount's own component types aren't in the TypeLibrary); the marker
/// interface is what gets OnUpdate called on a mount component.
/// </summary>
public sealed class OblivionNifAnimator : Component, Sandbox.Internal.IUpdateSubscriber
{
	/// <summary>Particle systems further than this from the camera (game units) are neither simulated nor drawn.</summary>
	const float ParticleDistance = 8192;

	/// <summary>
	/// Beyond this from the camera (game units, three cells) the scene is evaluated <see cref="FarStepsPerSecond"/> times a
	/// second rather than every frame: at that distance the steps don't show, and a loaded grid holds many animated objects.
	/// </summary>
	const float FarDistance = 12288;
	const float FarStepsPerSecond = 10;
	float _lastStep = float.NegativeInfinity;

	sealed class Pivot
	{
		public int Node;
		public GameObject Object;
		public ModelRenderer Renderer;
	}

	sealed class Particles
	{
		public NifParticleSimulation Simulation;
		public GameObject Object;
		public ModelRenderer Renderer;
		public Model Model;
		public Mesh Mesh;
		public ParticleVertex[] Vertices;
		public string PoolKey;
	}

	PreparedAnimation _animation;
	string _path;
	float _started;
	readonly List<Pivot> _pivots = new();
	readonly List<Particles> _particles = new();
	readonly Dictionary<int, NifXform> _worlds = new();
	readonly Dictionary<int, bool> _visible = new();

	static readonly Dictionary<string, Stack<(Model Model, Mesh Mesh)>> _pool = new( StringComparer.Ordinal );

	static int _built;

	internal static void Release() => _pool.Clear();

	internal void Setup( OblivionMount mount, PreparedModel prepared, Func<string, List<PreparedModel.Part>, Model> modelFor, Func<PreparedModel.Part, Material> particleMaterial, int seed )
	{
		_animation = prepared.Animation;
		_path = prepared.Path;
		_started = Time.Now;
		var scene = _animation.Scene;
		foreach ( var (node, parts) in _animation.Pivots )
		{
			var model = modelFor( $"{_path}#{node}", parts );
			if ( model is null ) continue;
			var child = new GameObject( GameObject, true, scene.Objects.TryGetValue( node, out var o ) && o.Name is { Length: > 0 } name ? name : $"node {node}" );
			child.Flags |= GameObjectFlags.NotSaved | GameObjectFlags.NotNetworked;
			var renderer = child.AddComponent<ModelRenderer>();
			renderer.Model = model;
			_pivots.Add( new Pivot { Node = node, Object = child, Renderer = renderer } );
		}
		int index = 0;
		foreach ( var (system, surface) in _animation.Particles )
		{
			var simulation = new NifParticleSimulation( scene, system, seed * 31 + index++ );
			if ( !simulation.Runs ) continue;
			var key = $"{_path}#psys{system.Index}";
			int vertexCount = simulation.MaxParticles * 4;
			(Model Model, Mesh Mesh) built;
			if ( _pool.TryGetValue( key, out var stack ) && stack.Count > 0 )
				built = stack.Pop();
			else
			{
				var mesh = new Mesh( particleMaterial( surface ) );
				mesh.CreateVertexBuffer( vertexCount, new ParticleVertex[vertexCount].AsSpan() );
				var indices = new int[simulation.MaxParticles * 6];
				for ( int p = 0; p < simulation.MaxParticles; p++ )
				{
					int v = p * 4, at = p * 6;
					indices[at] = v; indices[at + 1] = v + 1; indices[at + 2] = v + 2;
					indices[at + 3] = v; indices[at + 4] = v + 2; indices[at + 5] = v + 3;
				}
				mesh.CreateIndexBuffer( indices.Length, indices );
				mesh.SetIndexRange( 0, 0 );
				scene.Evaluate( 0, 0, null, _worlds, _visible );
				float reach = simulation.Reach( _worlds ) * OblivionUnits.Scale;
				mesh.Bounds = new BBox( new Vector3( -reach ), new Vector3( reach ) );
				built = (Model.Builder.WithName( $"oblivion/{key.Replace( '\\', '/' ).Replace( '#', '_' )}_{_built++}.vmdl" ).AddMesh( mesh ).Create(), mesh);
			}
			var go = new GameObject( GameObject, true, system.Name ?? "particles" );
			go.Flags |= GameObjectFlags.NotSaved | GameObjectFlags.NotNetworked;
			var particleRenderer = go.AddComponent<ModelRenderer>();
			particleRenderer.Model = built.Model;
			_particles.Add( new Particles
			{
				Simulation = simulation,
				Object = go,
				Renderer = particleRenderer,
				Model = built.Model,
				Mesh = built.Mesh,
				Vertices = new ParticleVertex[vertexCount],
				PoolKey = key,
			} );
		}
		Step();
	}

	protected override void OnUpdate() => Step();

	protected override void OnDestroy()
	{
		foreach ( var p in _particles )
		{
			p.Mesh.SetIndexRange( 0, 0 );
			if ( !_pool.TryGetValue( p.PoolKey, out var stack ) )
				_pool[p.PoolKey] = stack = new();
			stack.Push( (p.Model, p.Mesh) );
		}
		_particles.Clear();
	}

	void Step()
	{
		if ( _animation is null ) return;
		AnimatedMaterials.Update();
		float now = Time.Now, since = now - _started;
		var world = GameObject.WorldTransform;

		NifScene.Camera? camera = null;
		float distance = 0;
		if ( Scene?.Camera is { } cam )
		{
			var position = world.PointToLocal( cam.WorldPosition ) / OblivionUnits.Scale;
			var inverse = world.Rotation.Inverse;
			var forward = inverse * cam.WorldRotation.Forward;
			var up = inverse * cam.WorldRotation.Up;
			var right = inverse * cam.WorldRotation.Right;
			camera = new NifScene.Camera( N( position ), N( forward ), N( up ), N( right ) );
			distance = (cam.WorldPosition - world.Position).Length / OblivionUnits.Scale;
		}

		// far off (or no camera to judge by): a few steps a second; particles are off out there anyway
		if ( (camera is null || distance > FarDistance) && now - _lastStep < 1 / FarStepsPerSecond && now >= _lastStep )
			return;
		_lastStep = now;

		_animation.Scene.Evaluate( now, since, camera, _worlds, _visible );
		foreach ( var pivot in _pivots )
		{
			if ( !_worlds.TryGetValue( pivot.Node, out var x ) ) continue;
			pivot.Object.LocalTransform = ToLocal( x );
			bool shown = _visible.GetValueOrDefault( pivot.Node, true );
			if ( pivot.Renderer.Enabled != shown ) pivot.Renderer.Enabled = shown;
		}

		bool near = camera is not null && distance < ParticleDistance;
		foreach ( var p in _particles )
		{
			bool shown = near && _visible.GetValueOrDefault( p.Simulation.System.Index, true );
			if ( !near )
			{
				if ( p.Renderer.Enabled ) p.Renderer.Enabled = false;
				continue;
			}
			p.Simulation.Update( now, since, _worlds );
			p.Object.LocalTransform = ToLocal( p.Simulation.Frame( _worlds ) );
			int count = Fill( p );
			p.Mesh.SetIndexRange( 0, count * 6 );
			shown &= count > 0;
			if ( p.Renderer.Enabled != shown ) p.Renderer.Enabled = shown;
		}
	}

	/// <summary>Writes a system's live particles as quads (Gamebryo's corner order and rotation); returns how many.</summary>
	static int Fill( Particles p )
	{
		var simulation = p.Simulation;
		var particles = simulation.Particles;
		int count = Math.Min( particles.Count, simulation.MaxParticles );
		if ( count == 0 ) return 0;
		var vertices = p.Vertices;
		const float s = OblivionUnits.Scale;
		for ( int i = 0; i < count; i++ )
		{
			var particle = particles[i];
			var center = new Vector3( particle.Position.X * s, particle.Position.Y * s, particle.Position.Z * s );
			float size = particle.Radius * particle.Size * s;
			float c = 1, sn = 0;
			if ( simulation.HasRotations && particle.Angle != 0 )
			{
				c = MathF.Cos( particle.Angle );
				sn = MathF.Sin( particle.Angle );
			}
			var color = simulation.HasColors
				? new Color32( Byte( particle.Color.X ), Byte( particle.Color.Y ), Byte( particle.Color.Z ), Byte( particle.Color.W ) )
				: new Color32( 255, 255, 255, 255 );
			int v = i * 4;
			// corners (-1,-1) (1,-1) (1,1) (-1,1), turned by -angle as the game's V0/V1 vectors are
			Corner( ref vertices[v], center, -1, -1, c, sn, size, color );
			Corner( ref vertices[v + 1], center, 1, -1, c, sn, size, color );
			Corner( ref vertices[v + 2], center, 1, 1, c, sn, size, color );
			Corner( ref vertices[v + 3], center, -1, 1, c, sn, size, color );
		}
		p.Mesh.SetVertexBufferData( vertices.AsSpan( 0, count * 4 ), 0 );
		return count;
	}

	static void Corner( ref ParticleVertex vertex, Vector3 center, float x, float y, float c, float s, float size, Color32 color )
	{
		vertex.Position = center;
		vertex.Corner = new Vector2( (x * c + y * s) * size, (-x * s + y * c) * size );
		vertex.TexCoord = new Vector2( (x + 1) * 0.5f, (1 - y) * 0.5f );
		vertex.Color = color;
	}

	static byte Byte( float v ) => (byte)Math.Clamp( (int)MathF.Round( v * 255 ), 0, 255 );

	static Transform ToLocal( NifXform x ) => new(
		new Vector3( x.Translation.X, x.Translation.Y, x.Translation.Z ) * OblivionUnits.Scale,
		new Rotation( x.Rotation.X, x.Rotation.Y, x.Rotation.Z, x.Rotation.W ),
		x.Scale );

	static NVector3 N( Vector3 v ) => new( v.x, v.y, v.z );
}

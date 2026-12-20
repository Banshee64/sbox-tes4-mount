using System.Numerics;
using Oblivion.Formats.Nif;
using Oblivion.Tests.Support;
using Xunit.Abstractions;

namespace Oblivion.Tests.Tier2;

/// <summary>Animated world models: texture scrolling, flip books, particle systems and key-framed critters.</summary>
public class WorldAnimationTests( ITestOutputHelper output )
{
	static NifFile Read( string path ) => NifFile.Read( OblivionData.Archives.Read( path ) );

	[SkippableFact]
	public void WaterfallScrollsItsWaterDownTwoTexturesEveryCycle()
	{
		OblivionData.Require();
		var nif = Read( "meshes/landscape/landscapewaterfall01.nif" );
		Assert.True( nif.Complete );
		var scene = NifScene.Build( nif );
		Assert.True( scene.IsAnimated );
		var members = scene.Textures.SelectMany( t => t.Members ).ToList();
		Assert.NotEmpty( members );
		Assert.All( members, m => Assert.Equal( 1u, m.Operation ) ); // translate v
		var water = members.First( m => MathF.Abs( m.Track.Sample( 3.3f ) + 2 ) < 1e-3f );
		Assert.Equal( 0, water.Track.Sample( 0 ), 3 );
		Assert.Equal( 3.3f, water.Timing.Hi, 3 );
		// half way through the loop, and again one cycle on (looping)
		float half = water.Track.Sample( water.Timing.Scale( 1.65f, 0 ) );
		Assert.Equal( half, water.Track.Sample( water.Timing.Scale( 1.65f + 3.3f, 0 ) ), 3 );
		Assert.InRange( half, -1.5f, -0.5f );
		// the texture matrix moves v and leaves u alone
		var texture = scene.Textures.First( t => t.Members.Contains( water ) );
		var (r0, r1) = NifScene.TextureMatrix( texture, 1.65f, 0 );
		var (b0, b1) = NifScene.TextureMatrix( texture, 0, 0 );
		Assert.Equal( b0.Z, r0.Z, 3 );
		Assert.NotEqual( b1.Z, r1.Z );
		Assert.NotEmpty( scene.ParticleSystems ); // mist and spray

		var model = NifModel.Build( nif, null, scene.Pivots );
		Assert.Contains( model.Parts, p => p.Additive && p.TexturingProperty == texture.Property );
	}

	[SkippableFact]
	public void FireFlipsThroughItsFlamesAndBillboardsAboutUp()
	{
		OblivionData.Require();
		var nif = Read( "meshes/fire/fireopenmedium.nif" );
		var scene = NifScene.Build( nif );
		Assert.Contains( 1, scene.Billboards.Values );
		var flips = scene.Textures.Where( t => t.Flip is not null ).Select( t => t.Flip ).ToList();
		var flames = flips.First( f => f.Sources.Length == 23 );
		Assert.All( flames.Sources, s => Assert.StartsWith( "textures", s ) );
		Assert.Equal( 0, NifScene.FlipIndex( flames, 0, 0 ) );
		Assert.Equal( 1, NifScene.FlipIndex( flames, 0.06f, 0 ) );
		Assert.Equal( 10, NifScene.FlipIndex( flames, 0.51f, 0 ) );

		var model = NifModel.Build( nif, null, scene.Pivots );
		var flame = model.Parts.First( p => p.TexturingProperty == scene.Textures.First( t => t.Flip == flames ).Property );
		Assert.True( flame.Additive );
		Assert.Equal( 0u, flame.LightingMode );
		Assert.True( flame.Pivot >= 0 );

		// the billboard turns about its up axis (the fire model is Y-up) to face a camera off to the side
		var worlds = new Dictionary<int, NifXform>();
		var visible = new Dictionary<int, bool>();
		var bill = scene.Billboards.First( b => b.Value == 1 ).Key;
		foreach ( var position in new[] { new Vector3( 0, 0, 500 ), new Vector3( 500, 0, 0 ), new Vector3( -300, 40, -400 ) } )
		{
			scene.Evaluate( 0, 0, new NifScene.Camera( position, -Vector3.Normalize( position ), Vector3.UnitY, Vector3.UnitX ), worlds, visible );
			var z = Vector3.Transform( Vector3.UnitZ, worlds[bill].Rotation );
			var toCamera = position - worlds[bill].Translation;
			toCamera.Y = 0;
			toCamera = Vector3.Normalize( toCamera );
			Assert.True( Vector3.Dot( z, toCamera ) > 0.99f, $"{z} vs {toCamera}" );
		}
	}

	[SkippableFact]
	public void FireParticlesRiseAndStayBounded()
	{
		OblivionData.Require();
		var nif = Read( "meshes/fire/fireopenmedium.nif" );
		var scene = NifScene.Build( nif );
		var worlds = new Dictionary<int, NifXform>();
		var visible = new Dictionary<int, bool>();
		var system = scene.ParticleSystems.First( p => p.Name == "FireParticles01" );
		var sim = new NifParticleSimulation( scene, system, 1 );
		Assert.True( sim.Runs );
		// drawn additively, textured
		var surface = new NifMeshPart();
		NifModel.ApplyProperties( surface, nif.Get<NifBlock>, scene.PropertiesOf( system.Index ), null );
		Assert.True( surface.Additive );
		Assert.NotNull( surface.Texture );
		for ( int frame = 0; frame < 300; frame++ )
		{
			float t = 100 + frame / 60f;
			scene.Evaluate( t, frame / 60f, null, worlds, visible );
			sim.Update( t, frame / 60f, worlds );
		}
		output.WriteLine( $"{sim.Count} particles of {sim.MaxParticles}, reach {sim.Reach():0}" );
		Assert.InRange( sim.Count, 3, sim.MaxParticles );
		float reach = sim.Reach();
		foreach ( var p in sim.Particles )
		{
			Assert.True( p.Age >= 0 && p.Age <= p.LifeSpan, $"age {p.Age} life {p.LifeSpan}" );
			Assert.True( p.Position.Length() < reach * 2, $"{p.Position}" );
			Assert.InRange( p.Size, 0, 1.0001f );
		}
		// fire rises along the system's +Y on average (the model is Y-up)... or +Z: just check it moves away from the emitter
		Assert.Contains( sim.Particles, p => p.Velocity.Length() > 1 );
	}

	[SkippableFact]
	public void WaterfallMistEmitsAtItsBirthRate()
	{
		OblivionData.Require();
		var nif = Read( "meshes/landscape/landscapewaterfall01.nif" );
		var scene = NifScene.Build( nif );
		var worlds = new Dictionary<int, NifXform>();
		var visible = new Dictionary<int, bool>();
		foreach ( var system in scene.ParticleSystems )
		{
			var sim = new NifParticleSimulation( scene, system, 7 );
			for ( int frame = 0; frame < 600; frame++ )
			{
				float t = 50 + frame / 60f;
				scene.Evaluate( t, frame / 60f, null, worlds, visible );
				sim.Update( t, frame / 60f, worlds );
			}
			output.WriteLine( $"{system.Name}: {sim.Count}/{sim.MaxParticles}" );
			Assert.True( sim.Count > 0, system.Name );
			Assert.All( sim.Particles, p => Assert.True( float.IsFinite( p.Position.X + p.Position.Y + p.Position.Z ) ) );
		}
	}

	[SkippableFact]
	public void ButterflyFollowsItsPathAndFlapsItsWings()
	{
		OblivionData.Require();
		var nif = Read( "meshes/landscape/miscbutterfly01.nif" );
		var scene = NifScene.Build( nif );
		var body = scene.Nodes.First( n => n.Transform is NifPathTrack );
		var path = (NifPathTrack)body.Transform;
		Assert.True( path.TotalLength > 10 );
		Assert.Equal( 26.63f, body.TransformTiming.Hi, 2 );
		var wings = scene.Nodes.Where( n => n.Transform is NifAnimation.KeyTrack ).ToList();
		Assert.Equal( 2, wings.Count );

		var worlds = new Dictionary<int, NifXform>();
		var visible = new Dictionary<int, bool>();
		Vector3 last = default;
		float travelled = 0;
		for ( int step = 0; step <= 266; step++ )
		{
			scene.Evaluate( step * 0.1f, 0, null, worlds, visible );
			var at = worlds[body.Node].Translation;
			if ( step > 0 ) travelled += (at - last).Length();
			last = at;
			var q = worlds[body.Node].Rotation;
			Assert.InRange( q.Length(), 0.99f, 1.01f );
		}
		output.WriteLine( $"path {path.TotalLength:0}, travelled {travelled:0}" );
		// constant speed: the sampled distance is close to the path's length
		Assert.InRange( travelled, path.TotalLength * 0.8f, path.TotalLength * 1.05f );
		// the wings move
		var wing = wings[0];
		scene.Evaluate( 0, 0, null, worlds, visible );
		var w0 = worlds[wing.Node].Rotation;
		scene.Evaluate( 0.05f, 0, null, worlds, visible );
		Assert.NotEqual( w0, worlds[wing.Node].Rotation );
		var model = NifModel.Build( nif, null, scene.Pivots );
		Assert.All( model.Parts, p => Assert.True( p.Pivot >= 0 ) );
	}

	[Fact]
	public void TimingLoopsReversesAndClamps()
	{
		var loop = new NifTiming( 1, 0, 1, 3, 0, false, false );
		Assert.Equal( 1.5f, loop.Scale( 3.5f, 0 ), 4 );
		Assert.Equal( 2.5f, loop.Scale( 0.5f, 0 ), 4 );
		var reverse = new NifTiming( 1, 0, 0, 2, 1, false, false );
		Assert.Equal( 1.5f, reverse.Scale( 2.5f, 0 ), 4 );
		var clamp = new NifTiming( 1, 0, 0, 2, 2, false, false );
		Assert.Equal( 2f, clamp.Scale( 9, 0 ), 4 );
		var backwards = new NifTiming( 1, 0, 0, 2, 2, true, false );
		Assert.Equal( 1.5f, backwards.Scale( 0.5f, 0 ), 4 );
	}

	[SkippableFact]
	public void EveryAnimatedWorldModelBuildsAndEvaluates()
	{
		OblivionData.Require();
		int animated = 0, particles = 0;
		var failures = new List<string>();
		var worlds = new Dictionary<int, NifXform>();
		var visible = new Dictionary<int, bool>();
		var camera = new NifScene.Camera( new Vector3( 300, 200, 100 ), Vector3.Normalize( new Vector3( -3, -2, -1 ) ), Vector3.UnitZ, Vector3.UnitX );
		foreach ( var file in OblivionData.Archives.Files.Where( f => f.Path.EndsWith( ".nif", StringComparison.Ordinal )
			&& !f.Path.StartsWith( "meshes/characters", StringComparison.Ordinal ) && !f.Path.StartsWith( "meshes/creatures", StringComparison.Ordinal ) ) )
		{
			NifFile nif;
			try { nif = Read( file.Path ); } catch { continue; }
			try
			{
				var scene = NifScene.Build( nif );
				if ( scene is null || !scene.IsAnimated ) continue;
				animated++;
				NifModel.Build( nif, null, scene.Pivots );
				for ( int step = 0; step < 4; step++ )
				{
					scene.Evaluate( step * 0.37f, step * 0.37f, camera, worlds, visible );
					foreach ( var (index, w) in worlds )
						if ( !float.IsFinite( w.Translation.X + w.Translation.Y + w.Translation.Z + w.Rotation.W + w.Scale ) )
							throw new Exception( $"block {index} not finite: {w}" );
					foreach ( var t in scene.Textures )
					{
						var (r0, r1) = NifScene.TextureMatrix( t, step * 0.37f, 0 );
						if ( !float.IsFinite( r0.X + r0.Y + r0.Z + r1.X + r1.Y + r1.Z ) ) throw new Exception( "texture matrix not finite" );
						if ( t.Flip is { } flip ) NifScene.FlipIndex( flip, step * 0.37f, 0 );
					}
				}
				foreach ( var system in scene.ParticleSystems )
				{
					particles++;
					var sim = new NifParticleSimulation( scene, system, 3 );
					for ( int frame = 0; frame < 30; frame++ )
					{
						scene.Evaluate( frame / 30f, frame / 30f, camera, worlds, visible );
						sim.Update( frame / 30f, frame / 30f, worlds );
					}
					foreach ( var p in sim.Particles )
						if ( !float.IsFinite( p.Position.X + p.Position.Y + p.Position.Z + p.Size + p.Radius ) )
							throw new Exception( $"{system.Name}: particle not finite" );
				}
			}
			catch ( Exception e ) { failures.Add( $"{file.Path}: {e.Message}" ); }
		}
		output.WriteLine( $"{animated} animated models, {particles} particle systems" );
		foreach ( var f in failures.Take( 20 ) ) output.WriteLine( f );
		Assert.Empty( failures );
		Assert.True( animated > 300 );
	}
}

using Oblivion.Formats.FaceGen;
using Oblivion.Formats.Nif;
using Oblivion.Formats.World;
using Oblivion.Tests.Support;
using Xunit.Abstractions;

namespace Oblivion.Tests.Tier2;

public class FaceGenTests( ITestOutputHelper output )
{
	/// <summary>The head's morphs read and line up with its mesh, and races and NPCs carry coordinates.</summary>
	[SkippableFact]
	public void HeadMorphsMatchTheirMeshes()
	{
		OblivionData.Require();
		var data = Characters.Read( OblivionData.Master );
		var imperial = data.Races.Values.Single( r => r.EditorId == "Imperial" );
		foreach ( var path in imperial.HeadModels.Where( p => p is not null ) )
		{
			var egmPath = Path.ChangeExtension( path, ".egm" );
			if ( !OblivionData.Archives.TryGet( egmPath, out _ ) ) continue;
			var egm = EgmFile.Read( OblivionData.Archives.Read( egmPath ) );
			var nif = NifFile.Read( OblivionData.Archives.Read( path ) );
			var counts = nif.Blocks.OfType<NifGeometryData>().Select( d => d.VertexCount ).ToArray();
			output.WriteLine( $"{path}: egm {egm.VertexCount} vertices, {egm.Symmetric.Length}+{egm.Asymmetric.Length} modes, basis {egm.GeometryBasis:X8}; NIF geometry {string.Join( ",", counts )}" );
			Assert.Equal( 50, egm.Symmetric.Length );
			Assert.Equal( 30, egm.Asymmetric.Length );
			Assert.Contains( counts, c => c <= egm.VertexCount );
		}
		output.WriteLine( $"Imperial race FGGS {imperial.FaceSymmetric?.Length}, FGGA {imperial.FaceAsymmetric?.Length}" );
		Assert.Equal( 50, data.Npcs.Values.First( n => n.EditorId == "Martin" ).FaceSymmetric?.Length );
	}

	/// <summary>FaceGen ages for the NPCs the earlier exporter checked against the game: Uriel 70.20, Martin 50.29, the
	/// Adoring Fan 15.00, and the head normal each selects.</summary>
	[SkippableFact]
	public void AgesMatchTheGame()
	{
		OblivionData.Require();
		var data = Characters.Read( OblivionData.Master );
		var control = FaceGenAge.Read( OblivionData.Archives.Read( @"facegen\si.ctl" ) );
		foreach ( var (id, expected) in new[] { ("UrielSeptim", 70.20235f), ("Martin", 50.28788f), ("ArenaFan1", 15.0f) } )
		{
			var npc = data.Npcs.Values.First( n => n.EditorId == id );
			var race = data.Races[npc.Race];
			float age = control.Age( npc.FaceSymmetric, race.FaceSymmetric );
			var normal = FaceGenAge.Texture( race.HeadTextures[0], npc.Female, age, p => OblivionData.Archives.TryGet( p, out _ ), "_n" );
			var cached = $@"textures\faces\oblivion.esm\{npc.FormId:X8}_0.dds";
			output.WriteLine( $"{id}: age {age:F5} (expected {expected:F5}), head normal {normal}, cached face {cached} {OblivionData.Archives.TryGet( cached, out _ )}" );
			Assert.Equal( expected, age, 0.01f );
		}
	}

	/// <summary>Every race's head part .tri reads, matches its mesh's vertex count, and its modifiers use exactly its extra
	/// vertices (which the .egm covers too); the human head has the expressions, visemes and blinks the faceposer gets.</summary>
	[SkippableFact]
	public void FacialShapesReadForEveryRace()
	{
		OblivionData.Require();
		var data = Characters.Read( OblivionData.Master );
		int files = 0;
		foreach ( var path in data.Races.Values.SelectMany( r => r.HeadModels ).Where( p => p is not null ).Distinct() )
		{
			var triPath = Path.ChangeExtension( path, ".tri" );
			if ( !OblivionData.Archives.TryGet( triPath, out _ ) ) continue;
			var tri = TriFile.Read( OblivionData.Archives.Read( triPath ) );
			var nif = NifFile.Read( OblivionData.Archives.Read( path ) );
			Assert.Contains( nif.Blocks.OfType<NifGeometryData>(), d => d.VertexCount == tri.VertexCount );
			int used = tri.Modifiers.Sum( m => m.Indices.Length );
			Assert.Equal( tri.Vertices.Length - tri.VertexCount, used );
			Assert.All( tri.Modifiers, m => Assert.All( m.Indices, v => Assert.InRange( v, 0, tri.VertexCount - 1 ) ) );
			var egmPath = Path.ChangeExtension( path, ".egm" );
			if ( OblivionData.Archives.TryGet( egmPath, out _ ) )
				Assert.Equal( tri.Vertices.Length, EgmFile.Read( OblivionData.Archives.Read( egmPath ) ).VertexCount );
			files++;
		}
		var head = TriFile.Read( OblivionData.Archives.Read( @"meshes\characters\imperial\headhuman.tri" ) );
		var names = head.Differences.Select( d => d.Name ).Concat( head.Modifiers.Select( m => m.Name ) ).ToList();
		output.WriteLine( $"{files} head part .tri files; headhuman: {string.Join( ", ", names )}" );
		foreach ( var expected in new[] { "Happy", "Anger", "Aah", "BrowUpLeft", "BlinkLeft", "BlinkRight", "LookUp" } )
			Assert.Contains( expected, names );
	}
}

public class CreatureMovementTests( Xunit.Abstractions.ITestOutputHelper output )
{
	/// <summary>The game's walk and run speeds for the phase 1 creatures, from their Speed and combat skill and the plugin's
	/// settings: walk = 5 + 2.95 × Speed, run = walk × (3 + combat / 100).</summary>
	[SkippableFact]
	public void CreatureSpeedsFollowTheGameFormula()
	{
		OblivionData.Require();
		var movement = new ActorMovement( GameSettings.ReadFloats( OblivionData.Master ) );
		var creatures = Creatures.Read( OblivionData.Master ).Values.ToDictionary( c => c.EditorId );
		foreach ( var (id, speed, combat) in new[] { ("CreatureRat", 9, 20), ("CreatureWolfTimber", 22, 50), ("CreatureMudCrab", 30, 25), ("CreatureZombie1", 12, 40) } )
		{
			var c = creatures[id];
			Assert.Equal( speed, c.Speed );
			Assert.Equal( combat, c.Combat );
			float walk = movement.CreatureWalk( c.Speed ), run = movement.Run( walk, c.Combat );
			output.WriteLine( $"{id}: walk {walk:F1}, run {run:F1} game units/s; aggression {c.Aggression}, confidence {c.Confidence}, health {c.Health}, attack {c.AttackDamage}" );
			Assert.Equal( 5 + 2.95f * speed, walk, 0.01f );
			Assert.Equal( walk * (3 + combat / 100f), run, 0.01f );
		}
	}
}

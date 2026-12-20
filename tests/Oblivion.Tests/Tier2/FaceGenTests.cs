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
}

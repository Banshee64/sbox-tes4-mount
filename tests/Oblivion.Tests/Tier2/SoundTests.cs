using Oblivion.Formats.World;
using Oblivion.Tests.Support;
using Xunit.Abstractions;

namespace Oblivion.Tests.Tier2;

public class SoundTests( ITestOutputHelper output )
{
	[SkippableFact]
	public void CreaturesHaveTheirSoundsAndTheFilesDecode()
	{
		OblivionData.Require();
		var sounds = Sounds.Read( OblivionData.Master );
		var creatures = Creatures.Read( OblivionData.Master );
		Assert.True( sounds.Count > 500 );
		// the combat sounds the creatures' blows use, by editor ID
		foreach ( var name in new[] { "WPNSwishHand", "WPNHitHand", "PHYDamageFur", "PHYDamageBone", "PHYDamageFlesh" } )
			Assert.Contains( sounds.Values, s => s.EditorId == name );

		// the sheep's own list, as the game has it; the timber wolf borrows the wolf's
		var sheep = creatures.Values.Single( c => c.EditorId == "CreatureSheep" );
		Assert.True( sheep.OwnSounds );
		var idle = sheep.Sounds.Single( s => s.Type == CreatureSoundType.Idle );
		Assert.Equal( 75, idle.Chance );
		Assert.Equal( "fx\\npc\\sheep\\idle\\", sounds[idle.Sound].File, ignoreCase: true );
		Assert.True( sounds[idle.Sound].IsFolder );
		var timber = creatures.Values.Single( c => c.EditorId == "CreatureWolfTimber" );
		Assert.False( timber.OwnSounds );
		Assert.Equal( "CreatureWolf", creatures[timber.SoundCreature].EditorId );

		// every creature sound folder or file is in the archives, and its .wav files decode as PCM
		int files = 0, pcm = 0, missing = 0;
		foreach ( var id in creatures.Values.Where( c => c.Sounds is not null && OblivionData.Archives.TryGet( c.Skeleton, out _ ) ).SelectMany( c => c.Sounds ).Select( s => s.Sound ).Distinct() )
		{
			if ( !sounds.TryGetValue( id, out var sound ) ) { missing++; continue; }
			var paths = sound.IsFolder
				? OblivionData.Archives.Under( sound.ArchivePath ).Where( f => f.Path.EndsWith( ".wav" ) ).Select( f => f.Path ).ToList()
				: OblivionData.Archives.TryGet( sound.ArchivePath, out var f ) ? [f.Path] : [];
			if ( paths.Count == 0 ) { missing++; output.WriteLine( $"no files for {sound.EditorId}: {sound.File}" ); continue; }
			foreach ( var path in paths.Take( 2 ) )
			{
				files++;
				if ( Wav.TryPcm( OblivionData.Archives.Read( path ), out var samples, out _, out _, out var bits ) && samples.Length > 0 && bits == 16 ) pcm++;
				else output.WriteLine( $"not 16-bit PCM: {path}" );
			}
		}
		output.WriteLine( $"{sounds.Count} sounds; creature sounds: {files} files sampled, {pcm} PCM, {missing} without files" );
		Assert.True( files > 100 );
		Assert.True( pcm > files * 0.95 );
		Assert.True( missing < 10 );
	}

	[Fact]
	public void SoundKeysParseAsTheGameReadsThem()
	{
		Assert.True( Sounds.TryParseKey( "Enum: Left", out var e, out var id, out _, out _ ) );
		Assert.Equal( 0, e ); Assert.Null( id );
		Assert.True( Sounds.TryParseKey( "enum: backright", out e, out _, out _, out _ ) );
		Assert.Equal( 3, e );
		Assert.True( Sounds.TryParseKey( "Sound: NPCDogGrowl 0.5, 1.2", out e, out id, out var volume, out var pitch ) );
		Assert.Equal( -1, e ); Assert.Equal( "NPCDogGrowl", id );
		Assert.Equal( 125 / 255f, volume, 4 ); Assert.Equal( 1.2f, pitch, 4 );
		Assert.False( Sounds.TryParseKey( "Hit", out _, out _, out _, out _ ) );
	}
}

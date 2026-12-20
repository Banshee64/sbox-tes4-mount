using Oblivion.Formats.World;
using Oblivion.Tests.Support;
using Xunit.Abstractions;

namespace Oblivion.Tests.Tier2;

public class WorldSoundTests( ITestOutputHelper output )
{
	static bool HasFiles( SoundRecord sound ) => sound.IsFolder
		? OblivionData.Archives.Under( sound.ArchivePath ).Any( f => f.Path.EndsWith( ".wav" ) )
		: OblivionData.Archives.TryGet( sound.ArchivePath, out _ );

	[SkippableFact]
	public void RegionsHaveSoundsAndAreas()
	{
		OblivionData.Require();
		var sounds = Sounds.Read( OblivionData.Master );
		var regions = Regions.Read( OblivionData.Master, sounds );
		var tamriel = OblivionData.Tamriel;
		var withSounds = regions.Values.Where( r => r.Sounds.Length > 0 ).ToList();
		output.WriteLine( $"{regions.Count} regions, {withSounds.Count} with sounds, {withSounds.Sum( r => r.Sounds.Length )} entries, {withSounds.Count( r => r.WorldSpace == tamriel.World.FormId )} in Tamriel" );
		foreach ( var r in withSounds.Take( 12 ) )
			output.WriteLine( $"  {r.EditorId}: {r.Areas.Length} areas; " + string.Join( ", ", r.Sounds.Select( s => $"{sounds[s.Sound].EditorId} flags {s.Flags:x} chance {s.Chance} {(sounds[s.Sound].Loops ? "loop" : "")}{(sounds[s.Sound].Is2D ? "2D" : "3D")} {sounds[s.Sound].BeginHour:0.#}-{sounds[s.Sound].EndHour:0.#}h" ) ) );
		Assert.True( withSounds.Count > 10 );

		// every Tamriel region sound's files are in the archives (Oblivion.esm also has Shivering Isles regions, whose sounds
		// are in that expansion's archives)
		int missing = 0;
		foreach ( var s in withSounds.Where( r => r.WorldSpace == tamriel.World.FormId ).SelectMany( r => r.Sounds ).Select( s => s.Sound ).Distinct() )
			if ( !HasFiles( sounds[s] ) ) { missing++; output.WriteLine( $"no files for {sounds[s].EditorId}: {sounds[s].File}" ); }
		Assert.True( missing <= 2 );

		// cells list their regions (XCLR); around the Imperial City's walls (cell 0,0 area: game units ~ 0..4096) some region has sounds
		Assert.True( tamriel.Cells.Count( c => c.Regions is { Length: > 0 } ) > 10000 );
		int cellsWithSounds = 0;
		foreach ( var cell in tamriel.Cells )
		{
			var centre = ((cell.X + 0.5f) * CellEntry.Size, (cell.Y + 0.5f) * CellEntry.Size);
			if ( Regions.SoundsAt( regions, cell.Regions, tamriel.World.FormId, centre.Item1, centre.Item2 ).Count > 0 ) cellsWithSounds++;
		}
		output.WriteLine( $"{cellsWithSounds} of {tamriel.Count} Tamriel cells have region sounds at their centre" );
		Assert.True( cellsWithSounds > 5000 );

		// by the Imperial City, south of the lake shore (cell 5,-5)
		Assert.True( tamriel.TryGet( 5, -5, out var near ) );
		var found = new List<Region>();
		var here = Regions.SoundsAt( regions, near.Regions, tamriel.World.FormId, 5.5f * CellEntry.Size, -4.5f * CellEntry.Size, found );
		output.WriteLine( $"cell 5,-5: regions {string.Join( ", ", near.Regions.Select( r => regions.TryGetValue( r, out var x ) ? x.EditorId : r.ToString( "x" ) ) )}; inside {string.Join( ", ", found.Select( r => r.EditorId ) )}; sounds {string.Join( ", ", here.Select( s => sounds[s.Sound].EditorId ) )}" );
		Assert.NotEmpty( here );
		Assert.All( here, s => Assert.True( HasFiles( sounds[s.Sound] ) ) );
	}

	[Fact]
	public void RegionAreasTestPointsAsTheGameDoes()
	{
		var square = new RegionArea( 0, [0, 0, 10, 0, 10, 10, 0, 10] );
		Assert.True( square.Contains( 5, 5 ) );
		Assert.False( square.Contains( 15, 5 ) );
		Assert.False( square.Contains( 5, -1 ) );
		var ell = new RegionArea( 0, [0, 0, 10, 0, 10, 5, 5, 5, 5, 10, 0, 10] );
		Assert.True( ell.Contains( 2, 8 ) );
		Assert.False( ell.Contains( 8, 8 ) );
		Assert.False( new RegionArea( 0, [0, 0, 10, 0] ).Contains( 5, 0 ) );
	}

	[Fact]
	public void SoundHoursWrapAsTheGameDoes()
	{
		// SNDX low byte 10 is the end, high byte 11 the begin: 64 = 6 h, 192 = 18 h
		var day = new SoundRecord( 1, "d", "x.wav", 1, 1, 0, 0, 0, StartTime: 192, EndTime: 64 );
		Assert.Equal( 6, day.BeginHour );
		Assert.Equal( 18, day.EndHour );
		Assert.True( day.PlaysAt( 12 ) );
		Assert.False( day.PlaysAt( 2 ) );
		var night = new SoundRecord( 1, "n", "x.wav", 1, 1, 0, 0, 0, StartTime: 64, EndTime: 192 );
		Assert.True( night.PlaysAt( 23 ) );
		Assert.True( night.PlaysAt( 3 ) );
		Assert.False( night.PlaysAt( 12 ) );
		Assert.True( new SoundRecord( 1, "a", "x.wav", 1, 1, 0, 0, 0 ).PlaysAt( 12 ) );
		Assert.Equal( 0.1f, new SoundRecord( 1, "q", "x.wav", 1, 1, 0, 0, 2000 ).StaticGain, 4 );
	}

	[SkippableFact]
	public void WeathersHaveTheirSounds()
	{
		OblivionData.Require();
		var sounds = Sounds.Read( OblivionData.Master );
		var weathers = Weather.ReadAll( OblivionData.Master );
		foreach ( var w in weathers.Values.Where( w => w.Sounds.Length > 0 ) )
			output.WriteLine( $"{w.EditorId} class {w.Classification:x} thunder {w.ThunderFrequency}: " + string.Join( ", ", w.Sounds.Select( s => $"{s.Type} {(sounds.TryGetValue( s.Sound, out var r ) ? $"{r.EditorId} {(r.Loops ? "loop" : "")} {(r.Is2D ? "2D" : "3D")}" : s.Sound.ToString( "x" ))}" ) ) );
		var rain = weathers.Values.Single( w => w.EditorId == "Rain" );
		Assert.Contains( rain.Sounds, s => s.Type == WeatherSoundType.Precipitation && sounds.ContainsKey( s.Sound ) );
		var thunder = weathers.Values.Single( w => w.EditorId == "Thunderstorm" );
		Assert.Contains( thunder.Sounds, s => s.Type == WeatherSoundType.Thunder && sounds.ContainsKey( s.Sound ) );
		Assert.True( thunder.ThunderFrequency > 0 );
		// the main weathers' sounds have their files (Shivering Isles weathers' sounds are in that expansion's archives)
		var main = new[] { "Clear", "Cloudy", "Fog", "Overcast", "Rain", "Snow", "Thunderstorm" };
		Assert.All( weathers.Values.Where( w => main.Contains( w.EditorId ) ).SelectMany( w => w.Sounds ), s => Assert.True( sounds.TryGetValue( s.Sound, out var r ) && HasFiles( r ) ) );
	}

	[SkippableFact]
	public void PlacedObjectsCarryTheirSounds()
	{
		OblivionData.Require();
		var sounds = Sounds.Read( OblivionData.Master );
		var sources = SoundSources.Read( OblivionData.Master );
		var byKind = sources.Values.GroupBy( s => s.Kind ).ToDictionary( g => g.Key, g => g.Count() );
		output.WriteLine( string.Join( ", ", byKind.Select( p => $"{p.Key} {p.Value}" ) ) );
		Assert.True( byKind[SoundSourceKind.Activator] > 10 );
		Assert.True( byKind[SoundSourceKind.Light] > 10 );
		// every activator and light sound resolves, and its files exist
		int missing = 0;
		foreach ( var s in sources.Values.Where( s => s.Kind != SoundSourceKind.Sound ) )
			if ( !sounds.TryGetValue( s.Sound, out var r ) || !HasFiles( r ) ) { missing++; output.WriteLine( $"{s.Kind} {s.BaseFormId:x8}: sound {s.Sound:x8} missing" ); }
		Assert.True( missing <= 3 );

		// the references of Tamriel that carry them: temporary children of every cell plus the persistent ones
		var tamriel = OblivionData.Tamriel;
		var counts = new Dictionary<SoundSourceKind, int>();
		int looping = 0;
		var examples = new Dictionary<string, int>();
		var where = new Dictionary<string, string>();
		foreach ( var cell in tamriel.Cells )
		{
			var refs = CellReferences.Read( OblivionData.Master, cell.TemporaryGroupOffset ).Concat( OblivionData.TamrielPersistent.In( cell.X, cell.Y ) );
			foreach ( var r in refs )
			{
				if ( !sources.TryGetValue( r.BaseFormId, out var s ) || !sounds.TryGetValue( s.Sound, out var sound ) ) continue;
				counts[s.Kind] = counts.GetValueOrDefault( s.Kind ) + 1;
				if ( sound.Loops ) looping++;
				examples[sound.EditorId] = examples.GetValueOrDefault( sound.EditorId ) + 1;
				if ( !where.ContainsKey( sound.EditorId ) ) where[sound.EditorId] = $"cell {cell.X},{cell.Y} ({(sound.Is2D ? "2D" : $"to {sound.MaxDistance:0}")}{(sound.PlaysAt( 0 ) && sound.PlaysAt( 12 ) ? "" : $", {sound.BeginHour:0.#}-{sound.EndHour:0.#} h")})";
			}
		}
		output.WriteLine( $"Tamriel sound sources: {string.Join( ", ", counts.Select( p => $"{p.Key} {p.Value}" ) )}; {looping} looping" );
		output.WriteLine( "most common: " + string.Join( ", ", examples.OrderByDescending( p => p.Value ).Take( 15 ).Select( p => $"{p.Key} {p.Value} (first in {where[p.Key]})" ) ) );
		Assert.True( counts.GetValueOrDefault( SoundSourceKind.Sound ) + counts.GetValueOrDefault( SoundSourceKind.Activator ) + counts.GetValueOrDefault( SoundSourceKind.Light ) > 100 );
	}
}

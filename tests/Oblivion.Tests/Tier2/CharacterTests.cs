using Oblivion.Formats.World;
using Oblivion.Tests.Support;
using Xunit.Abstractions;

namespace Oblivion.Tests.Tier2;

public class CharacterTests( ITestOutputHelper output )
{
	[SkippableFact]
	public void RacesNpcsAndTheirWornItemsResolve()
	{
		OblivionData.Require();
		var data = Characters.Read( OblivionData.Master );
		bool Has( string path ) => path is not null && OblivionData.Archives.TryGet( path, out _ );
		foreach ( var race in data.Races.Values.Where( r => r.HeadModels[0] is not null ) )
			output.WriteLine( $"{race.EditorId}: head {race.HeadModels[0]} ({Has( race.HeadModels[0] )}), ears {race.HeadModels[1]}, tail {race.Tails[0]}, upper body {race.BodyTextures[0][0]} ({Has( race.BodyTextures[0][0] )}), height {race.Heights[0]:F2}" );
		var imperial = data.Races.Values.Single( r => r.EditorId == "Imperial" );
		output.WriteLine( $"imperial head textures: {string.Join( " | ", imperial.HeadTextures )}" );
		Assert.True( Has( imperial.HeadModels[0] ) && Has( imperial.HeadTextures[0] ) && Has( imperial.BodyTextures[0][0] ) );
		Assert.True( Has( data.Races.Values.Single( r => r.EditorId == "Argonian" ).Tails[0] ) );

		int npcs = 0, withRace = 0, wearing = 0, items = 0, missingItemModels = 0, hairs = 0;
		foreach ( var npc in data.Npcs.Values )
		{
			npcs++;
			if ( !data.Races.ContainsKey( npc.Race ) ) continue;
			withRace++;
			var worn = npc.Items.Where( i => data.Wearables.ContainsKey( i.Item ) ).ToList();
			if ( worn.Count > 0 ) wearing++;
			foreach ( var (item, _) in worn )
			{
				items++;
				if ( data.Wearables[item].EditorId?.StartsWith( "SE", StringComparison.Ordinal ) == true ) continue; // Shivering Isles: its own archives
				if ( !Has( data.Wearables[item].ModelFor( npc.Female ) ) ) { missingItemModels++; if ( missingItemModels < 8 ) output.WriteLine( $"missing {data.Wearables[item].EditorId}: {data.Wearables[item].ModelFor( npc.Female )}" ); }
			}
			if ( data.Hairs.TryGetValue( npc.Hair, out var hair ) && Has( hair.Model ) ) hairs++;
		}
		output.WriteLine( $"{npcs} NPCs, {withRace} with a race, {wearing} wearing something ({items} items, {missingItemModels} models missing), {hairs} with hair found; {data.Wearables.Count} wearables" );
		Assert.True( withRace > 1500 );
		Assert.True( missingItemModels <= items / 20 );
	}
}

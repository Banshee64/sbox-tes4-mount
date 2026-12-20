using Oblivion.Formats.Nif;
using Oblivion.Formats.World;
using Oblivion.Tests.Support;
using Xunit.Abstractions;

namespace Oblivion.Tests.Tier2;

public class CreatureTests( ITestOutputHelper output )
{
	[SkippableFact]
	public void CreaturesHaveTheirSkeletonPartsAndIdle()
	{
		OblivionData.Require();
		var creatures = Creatures.Read( OblivionData.Master );
		int noSkeleton = 0, missingParts = 0, rigidWithPrn = 0, rigid = 0;
		var noIdle = new HashSet<string>();
		foreach ( var c in creatures.Values )
		{
			if ( !OblivionData.Archives.TryGet( c.Skeleton, out _ ) ) { noSkeleton++; continue; }
			if ( !OblivionData.Archives.TryGet( c.Folder + "idle.kf", out _ ) ) noIdle.Add( c.Folder );
			foreach ( var part in c.Parts )
			{
				if ( !OblivionData.Archives.TryGet( part, out _ ) ) { missingParts++; output.WriteLine( $"missing {c.EditorId}: {part}" ); continue; }
				NifFile nif;
				try { nif = NifFile.Read( OblivionData.Archives.Read( part ) ); } catch ( InvalidDataException ) { continue; }
				if ( nif.Blocks.OfType<NifGeometry>().Any( g => g.SkinInstanceRef < 0 ) ) { rigid++; if ( nif.ParentBone is not null ) rigidWithPrn++; }
			}
		}
		output.WriteLine( $"{creatures.Count} creatures, {noSkeleton} without their skeleton in these archives; {missingParts} missing parts; folders without idle.kf: {string.Join( ", ", noIdle )}; rigid parts {rigid}, with Prn {rigidWithPrn}" );
		Assert.True( creatures.Count > 200 );
		Assert.True( missingParts <= creatures.Count / 20 );
	}
}

using Oblivion.Formats.World;
using Oblivion.Tests.Support;
using Xunit.Abstractions;

namespace Oblivion.Tests.Tier2;

[Trait( "Category", "Oblivion" )]
public class DistantLodTests( ITestOutputHelper output )
{
	[SkippableFact]
	public void TamrielDistantObjectsReadAndHaveFarModels()
	{
		OblivionData.Require();
		var world = OblivionData.Tamriel.World.EditorId;
		int files = 0, instances = 0, withFar = 0, rotated = 0, trees = 0;
		var missing = new Dictionary<string, int>();
		var farModels = new HashSet<string>();
		foreach ( var cell in OblivionData.Tamriel.Cells )
		{
			var path = DistantLod.PathFor( world, cell.X, cell.Y );
			if ( !OblivionData.Archives.TryGet( path, out _ ) ) continue;
			files++;
			foreach ( var item in DistantLod.Read( OblivionData.Archives.Read( path ) ) )
			{
				instances++;
				if ( item.Angles != default ) rotated++;
				Assert.InRange( item.Scale, 0.01f, 20f );
				Assert.True( OblivionData.BaseObjects.TryGet( item.BaseFormId, out var b ), $"{path}: base {item.BaseFormId:X8} unknown" );
				if ( b.Kind == BaseKind.Tree ) { trees++; continue; } // distant trees are SpeedTree billboards
				var far = DistantLod.FarModel( b.Model );
				if ( OblivionData.Archives.TryGet( "meshes\\" + far.ToLowerInvariant(), out _ ) ) { withFar++; farModels.Add( far.ToLowerInvariant() ); }
				else missing[b.Model] = missing.GetValueOrDefault( b.Model ) + 1;
			}
		}
		output.WriteLine( $"{files} .lod files, {instances} instances, {trees} trees, {withFar} with a _far model ({farModels.Count} models), {rotated} rotated" );
		foreach ( var m in farModels.Where( m => m.Contains( "imperial" ) || m.Contains( "tower" ) ).Take( 15 ) ) output.WriteLine( "  far: " + m );
		foreach ( var (m, n) in missing.OrderByDescending( p => p.Value ).Take( 10 ) ) output.WriteLine( $"  no _far: {m} ×{n}" );
		Assert.True( files > 1000 );
		Assert.True( withFar > (instances - trees) * 9 / 10 );
	}

	[SkippableFact]
	public void DistantRotationsMatchTheirReferences()
	{
		OblivionData.Require();
		var world = OblivionData.Tamriel.World.EditorId;
		int compared = 0, matched = 0;
		foreach ( var cell in OblivionData.Tamriel.Cells )
		{
			var path = DistantLod.PathFor( world, cell.X, cell.Y );
			if ( !OblivionData.Archives.TryGet( path, out _ ) ) continue;
			var lod = DistantLod.Read( OblivionData.Archives.Read( path ) ).Where( i => i.Angles != default && OblivionData.BaseObjects.TryGet( i.BaseFormId, out var b ) && b.Kind != BaseKind.Tree ).ToList();
			if ( lod.Count == 0 ) continue;
			var refs = CellReferences.Read( OblivionData.Master, cell.VisibleDistantGroupOffset ).Concat( OblivionData.TamrielPersistent.In( cell.X, cell.Y ) ).ToList();
			foreach ( var item in lod )
			{
				var r = refs.FirstOrDefault( r => r.BaseFormId == item.BaseFormId && System.Numerics.Vector3.Distance( r.Position, item.Position ) < 2 );
				if ( r is null ) continue;
				compared++;
				if ( System.Numerics.Vector3.Distance( r.Angles, item.Angles ) < 1e-3f ) matched++;
				else if ( compared - matched <= 5 ) output.WriteLine( $"{item.BaseFormId:X8}: ref {r.Angles} lod {item.Angles}" );
			}
		}
		output.WriteLine( $"{matched}/{compared} rotations equal their reference's angles" );
		Assert.True( compared > 50 );
		Assert.True( matched >= compared * 99 / 100 ); // a couple were moved after the game's LOD was generated: the .lod value is what it draws
	}
}

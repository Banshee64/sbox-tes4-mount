using System.Diagnostics;
using System.Numerics;
using Oblivion.Formats.Nif;
using Oblivion.Formats.World;
using Oblivion.Tests.Support;
using Xunit.Abstractions;

namespace Oblivion.Tests.Tier2;

[Trait( "Category", "Oblivion" )]
public class ObjectTests( ITestOutputHelper output )
{
	/// <summary>Every REFR of Tamriel's grid cells and its persistent cell.</summary>
	static List<PlacedReference> AllTamrielReferences()
	{
		var all = new List<PlacedReference>();
		foreach ( var cell in OblivionData.Tamriel.Cells )
		{
			all.AddRange( CellReferences.Read( OblivionData.Master, cell.TemporaryGroupOffset ) );
			all.AddRange( CellReferences.Read( OblivionData.Master, cell.VisibleDistantGroupOffset ) );
		}
		return all;
	}

	[SkippableFact]
	public void TamrielReferencesResolveToModels()
	{
		OblivionData.Require();
		var clock = Stopwatch.StartNew();
		var refs = AllTamrielReferences();
		output.WriteLine( $"{refs.Count} grid-cell references read in {clock.ElapsedMilliseconds} ms; {OblivionData.TamrielPersistent.Count} persistent; {OblivionData.BaseObjects.Count} base objects with models" );
		var kinds = refs.Select( r => OblivionData.BaseObjects.TryGet( r.BaseFormId, out var b ) ? b.Kind.ToString() : "other" )
			.GroupBy( k => k ).OrderByDescending( g => g.Count() ).Select( g => $"{g.Key} {g.Count()}" );
		output.WriteLine( string.Join( ", ", kinds ) );
		Assert.True( refs.Count > 500_000 );
		int disabled = refs.Count( r => !OblivionData.TamrielPersistent.StartsEnabled( r ) );
		output.WriteLine( $"{disabled} start disabled" );
	}

	[SkippableFact]
	public void EveryPlacedModelReadsAndFlattens()
	{
		OblivionData.Require();
		var models = AllTamrielReferences()
			.Concat( Enumerable.Range( -64, 128 ).SelectMany( x => Enumerable.Range( -64, 128 ).SelectMany( y => OblivionData.TamrielPersistent.In( x, y ) ) ) )
			.Select( r => OblivionData.BaseObjects.TryGet( r.BaseFormId, out var b ) ? b : null )
			.Where( b => b is not null && b.Kind != BaseKind.Tree )
			.GroupBy( b => b.Model.ToLowerInvariant() )
			.ToDictionary( g => g.Key, g => g.Count() );

		int missing = 0, failed = 0, unsupported = 0, incomplete = 0, noParts = 0, withCollision = 0, misaligned = 0, textured = 0, parts = 0;
		var stops = new Dictionary<string, int>();
		var clock = Stopwatch.StartNew();
		foreach ( var (path, uses) in models )
		{
			if ( !OblivionData.Archives.TryGet( "meshes\\" + path, out _ ) ) { missing++; continue; }
			NifFile nif;
			try { nif = NifFile.Read( OblivionData.Archives.Read( "meshes\\" + path ) ); }
			catch ( Exception e ) when ( e is NotSupportedException or InvalidDataException ) { unsupported++; output.WriteLine( $"unsupported {path}: {e.Message}" ); continue; }
			catch ( Exception e ) { failed++; output.WriteLine( $"FAIL {path}: {e.Message}" ); continue; }
			if ( !nif.Complete ) { incomplete++; stops[nif.StoppedAt] = stops.GetValueOrDefault( nif.StoppedAt ) + uses; }
			var model = NifModel.Build( nif );
			if ( model.Parts.Count == 0 ) noParts++;
			parts += model.Parts.Count;
			textured += model.Parts.Count( p => p.Texture is not null && OblivionData.Archives.TryGet( p.Texture, out _ ) );
			if ( model.Collision.IsEmpty || model.Parts.Count == 0 ) continue;
			withCollision++;

			// Collision should overlap the drawn mesh's bounds (a scale mistake puts it 7x off)
			var draw = Bounds( model.Parts.SelectMany( p => p.Positions ) );
			var hit = Bounds( model.Collision.Meshes.SelectMany( m => m.Positions ).Concat( model.Collision.Hulls.SelectMany( h => h ) )
				.Concat( model.Collision.Boxes.SelectMany( b => new[] { b.Center - b.HalfExtents, b.Center + b.HalfExtents } ) ) );
			if ( hit.Max.X < hit.Min.X ) continue;
			float drawSize = (draw.Max - draw.Min).Length(), hitSize = (hit.Max - hit.Min).Length();
			if ( drawSize > 1 && (hitSize > drawSize * 3 || hitSize < drawSize / 3) )
			{
				misaligned++;
				if ( misaligned <= 15 ) output.WriteLine( $"size mismatch {path}: draw {drawSize:F0}, collision {hitSize:F0}" );
			}
		}
		output.WriteLine( $"{models.Count} models in {clock.ElapsedMilliseconds} ms: {missing} missing, {unsupported} unsupported (NetImmerse), {failed} failed, {incomplete} stopped early, {noParts} without parts, {withCollision} with collision, {misaligned} collision size mismatches; {textured}/{parts} parts textured" );
		foreach ( var (type, uses) in stops.OrderByDescending( s => s.Value ) )
			output.WriteLine( $"  stopped at {type}: {uses} references" );
		Assert.Equal( 0, failed );
		Assert.True( unsupported <= 2, $"{unsupported} unsupported" );
	}

	static (Vector3 Min, Vector3 Max) Bounds( IEnumerable<Vector3> points )
	{
		var min = new Vector3( float.MaxValue ); var max = new Vector3( float.MinValue );
		foreach ( var p in points ) { min = Vector3.Min( min, p ); max = Vector3.Max( max, p ); }
		return (min, max);
	}
}


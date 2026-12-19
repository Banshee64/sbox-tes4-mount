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
			catch ( Exception e ) when ( e is NotSupportedException || e.Message.Contains( "not a Gamebryo" ) ) { unsupported++; output.WriteLine( $"unsupported {path}: {e.Message}" ); continue; }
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


public class ObjectSurvey( ITestOutputHelper output )
{
	[SkippableFact]
	public void MarkersThatStillDraw()
	{
		OblivionData.Require();
		var refs = new List<PlacedReference>();
		foreach ( var cell in OblivionData.Tamriel.Cells )
		{
			refs.AddRange( CellReferences.Read( OblivionData.Master, cell.TemporaryGroupOffset ) );
			refs.AddRange( CellReferences.Read( OblivionData.Master, cell.VisibleDistantGroupOffset ) );
		}
		for ( int x = -64; x < 70; x++ ) for ( int y = -70; y < 60; y++ ) refs.AddRange( OblivionData.TamrielPersistent.In( x, y ) );
		foreach ( var g in refs.Where( r => OblivionData.TamrielPersistent.StartsEnabled( r ) )
			.Select( r => OblivionData.BaseObjects.TryGet( r.BaseFormId, out var b ) ? b : null ).Where( b => b is not null && b.Kind != BaseKind.Tree )
			.GroupBy( b => b.FormId ).OrderByDescending( g => g.Count() ) )
		{
			var b = g.First();
			bool markerish = (b.EditorId ?? "").Contains( "marker", StringComparison.OrdinalIgnoreCase ) || b.Model.Contains( "marker", StringComparison.OrdinalIgnoreCase )
				|| b.Kind == BaseKind.Door || b.Model.Contains( "ship", StringComparison.OrdinalIgnoreCase );
			if ( !markerish ) continue;
			string info;
			try
			{
				var nif = NifFile.Read( OblivionData.Archives.Read( "meshes\\" + b.Model.ToLowerInvariant() ) );
				var m = NifModel.Build( nif );
				var bsx = nif.Blocks.OfType<NifExtraData>().FirstOrDefault( e => e.Type == "BSXFlags" );
				info = $"parts {m.Parts.Count} complete {nif.Complete} stop {nif.StoppedAt} at {nif.Blocks.Count}/{nif.BlockCount} bsx {bsx?.Integer:X}";
			}
			catch ( Exception e ) { info = e.Message; }
			output.WriteLine( $"{g.Count(),5} {b.Kind} {b.FormId:X8} {b.EditorId} {b.Model}: {info}" );
		}
	}

	[SkippableFact]
	public void DoorsAroundTalosBridge()
	{
		OblivionData.Require();
		for ( int x = -1; x <= 7; x++ )
			for ( int y = 11; y <= 19; y++ )
			{
				if ( !OblivionData.Tamriel.TryGet( x, y, out var cell ) ) continue;
				var refs = CellReferences.Read( OblivionData.Master, cell.TemporaryGroupOffset )
					.Concat( CellReferences.Read( OblivionData.Master, cell.VisibleDistantGroupOffset ) )
					.Select( r => (r, persistent: false) )
					.Concat( OblivionData.TamrielPersistent.In( x, y ).Select( r => (r, persistent: true) ) );
				foreach ( var (r, persistent) in refs )
				{
					if ( !OblivionData.BaseObjects.TryGet( r.BaseFormId, out var b ) || b.Kind != BaseKind.Door ) continue;
					var nif = NifFile.Read( OblivionData.Archives.Read( "meshes\\" + b.Model.ToLowerInvariant() ) );
					output.WriteLine( $"cell {x},{y} {(persistent ? "P" : "T")} {b.EditorId} enabled {OblivionData.TamrielPersistent.StartsEnabled( r )} parts {NifModel.Build( nif ).Parts.Count} {b.Model} scale {r.Scale}" );
				}
			}
	}

	[SkippableTheory]
	[InlineData( "Architecture\\Farmhouse\\FarmHouseDoor01.NIF" )]
	[InlineData( "Architecture\\ImperialCity\\ICWallDoor01.NIF" )]
	public void DoorParts( string model )
	{
		OblivionData.Require();
		var nif = NifFile.Read( OblivionData.Archives.Read( "meshes\\" + model.ToLowerInvariant() ) );
		foreach ( var b in nif.Blocks.OfType<NifAVObject>() )
			output.WriteLine( $"{b.Index} {b.Type} '{b.Name}' flags {b.Flags:X} t {b.Translation} s {b.Scale} props [{string.Join( ",", b.Properties )}]" );
		foreach ( var p in NifModel.Build( nif ).Parts )
			output.WriteLine( $"part {p.Name}: {p.Positions.Length} verts {p.Indices.Length / 3} tris tex {p.Texture} alpha blend {p.AlphaBlend} test {p.AlphaTest} a {p.Alpha} vc {p.VertexColors} colors {p.Colors.Length} {(p.Colors.Length > 0 ? p.Colors[0].ToString() : "")}" );
	}

	[SkippableFact]
	public void ThatchAlpha()
	{
		OblivionData.Require();
		var seen = new HashSet<string>();
		foreach ( var path in OblivionData.Archives.Under( "meshes/architecture/farmhouse" ).Select( f => f.Path ).Where( p => p.EndsWith( ".nif" ) ).Take( 400 ) )
		{
			NifModel model;
			try { model = NifModel.Build( NifFile.Read( OblivionData.Archives.Read( path ) ) ); } catch { continue; }
			foreach ( var p in model.Parts.Where( p => p.Texture is { } t && (t.Contains( "thatch" ) || t.Contains( "hay" ) || t.Contains( "straw" )) ) )
			{
				var key = $"{p.Texture} blend {p.AlphaBlend} test {p.AlphaTest} ref {p.AlphaThreshold} two {p.TwoSided} zwrite {p.DepthWrite}";
				if ( seen.Add( key ) ) output.WriteLine( $"{path}: {key}" );
			}
		}
	}
}

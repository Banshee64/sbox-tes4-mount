using Oblivion.Formats.Nif;
using Oblivion.Tests.Support;
using Xunit.Abstractions;

namespace Oblivion.Tests.Tier2;

public class AnimationTests( ITestOutputHelper output )
{
	[SkippableFact]
	public void EveryKfReadsAsASequenceWithNamedTargets()
	{
		OblivionData.Require();
		int files = 0, blocks = 0, keyed = 0;
		var failures = new List<string>();
		var versions = new Dictionary<uint, int>();
		foreach ( var file in OblivionData.Archives.Files.Where( f => f.Path.EndsWith( ".kf", StringComparison.Ordinal ) ) )
		{
			var nif = NifFile.Read( OblivionData.Archives.Read( file.Path ) );
			versions[nif.Version] = versions.GetValueOrDefault( nif.Version ) + 1;
			if ( !nif.Complete ) { failures.Add( $"{file.Path}: stopped at {nif.StoppedAt}" ); continue; }
			var sequence = nif.Blocks.OfType<NifControllerSequence>().FirstOrDefault();
			if ( sequence is null ) { failures.Add( $"{file.Path}: no sequence" ); continue; }
			var palette = nif.Blocks.OfType<NifStringPalette>().FirstOrDefault();
			foreach ( var block in sequence.Blocks )
			{
				var name = block.NodeName ?? palette?.At( block.NodeNameOffset );
				if ( string.IsNullOrEmpty( name ) ) { failures.Add( $"{file.Path}: unnamed target" ); break; }
				blocks++;
				if ( nif.Get<NifTransformInterpolator>( block.InterpolatorRef ) is { } interp && nif.Get<NifTransformData>( interp.DataRef ) is { } data
					&& (data.RotationKeys.Length > 0 || data.EulerKeys is not null || data.TranslationKeys.Keys.Length > 0) )
					keyed++;
			}
			Assert.True( sequence.Stop >= sequence.Start, file.Path );
			var animation = NifAnimation.Read( nif );
			foreach ( var (bone, track) in animation.Tracks )
				for ( int step = 0; step <= 4; step++ )
				{
					var pose = track.Sample( animation.Start + animation.Duration * step / 4 );
					bool finite = (pose.Translation is not { } t || float.IsFinite( t.X + t.Y + t.Z ))
						&& (pose.Rotation is not { } q || (float.IsFinite( q.X + q.Y + q.Z + q.W ) && MathF.Abs( q.Length() - 1 ) < 0.01f));
					if ( !finite ) { failures.Add( $"{file.Path}/{bone}: bad pose at step {step}: {pose}" ); goto next; }
				}
			files++;
			next:;
		}
		output.WriteLine( $"{files} sequences, {blocks} targets, {keyed} keyed transforms; versions {string.Join( ", ", versions.Select( v => $"{v.Key:X8}×{v.Value}" ) )}" );
		foreach ( var f in failures.Take( 20 ) ) output.WriteLine( f );
		Assert.Empty( failures );
		Assert.True( files > 1000 );
	}

	[SkippableFact]
	public void SkinnedModelsBindEveryVertexToTheirBones()
	{
		OblivionData.Require();
		int shapes = 0, files = 0;
		var failures = new List<string>();
		foreach ( var file in OblivionData.Archives.Files.Where( f => f.Path.EndsWith( ".nif", StringComparison.Ordinal )
			&& (f.Path.StartsWith( "meshes/characters", StringComparison.Ordinal ) || f.Path.StartsWith( "meshes/creatures", StringComparison.Ordinal )) ) )
		{
			NifFile nif;
			try { nif = NifFile.Read( OblivionData.Archives.Read( file.Path ) ); }
			catch ( InvalidDataException ) { output.WriteLine( $"not a NIF: {file.Path}" ); continue; }
			if ( !nif.Complete ) { failures.Add( $"{file.Path}: stopped at {nif.StoppedAt}" ); continue; }
			files++;
			foreach ( var shape in nif.Blocks.OfType<NifGeometry>() )
			{
				if ( nif.Get<NifSkinInstance>( shape.SkinInstanceRef ) is not { } skin ) continue;
				var data = nif.Get<NifSkinData>( skin.DataRef );
				var geometry = nif.Get<NifGeometryData>( shape.DataRef );
				if ( data is null || geometry is null ) { failures.Add( $"{file.Path}/{shape.Name}: missing skin data" ); continue; }
				if ( data.Bones.Length != skin.Bones.Length ) { failures.Add( $"{file.Path}/{shape.Name}: {data.Bones.Length} bones vs {skin.Bones.Length}" ); continue; }
				var total = new float[geometry.VertexCount];
				foreach ( var bone in data.Bones )
					foreach ( var (v, w) in bone.Weights )
						if ( v < total.Length ) total[v] += w;
				int unbound = total.Count( t => t < 0.5f );
				if ( unbound > total.Length / 100 ) failures.Add( $"{file.Path}/{shape.Name}: {unbound}/{total.Length} vertices unweighted" );
				shapes++;
			}
		}
		output.WriteLine( $"{files} files, {shapes} skinned shapes" );
		foreach ( var f in failures.Take( 20 ) ) output.WriteLine( f );
		Assert.True( failures.Count <= files / 100, $"{failures.Count} failures" );
	}

	[Fact]
	public void CubicBSplineBasisIsAPartitionOfUnityClampedAtItsEnds()
	{
		Span<float> w = stackalloc float[4];
		foreach ( int count in new[] { 4, 5, 6, 7, 12 } )
		{
			for ( int i = 0; i <= 50; i++ )
			{
				int first = NifAnimation.CubicBasis( i / 50f, count, w );
				Assert.InRange( first, 0, count - 4 );
				Assert.Equal( 1f, w[0] + w[1] + w[2] + w[3], 4 );
				foreach ( var v in w ) Assert.InRange( v, -1e-5f, 1.00001f );
			}
			Assert.Equal( 0, NifAnimation.CubicBasis( 0, count, w ) );
			Assert.Equal( 1f, w[0], 5 ); // starts on the first control point
			Assert.Equal( count - 4, NifAnimation.CubicBasis( 1, count, w ) );
			Assert.Equal( 1f, w[3], 5 ); // ends on the last
		}
	}
}

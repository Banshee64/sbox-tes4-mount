using System;
using System.IO;
using System.Linq;
using System.Text;

namespace Oblivion.Formats.FaceGen;

using Vector3 = System.Numerics.Vector3;

/// <summary>
/// A FaceGen geometry morph file (FREGM002, the FaceGen SDK's .egm): its symmetric and asymmetric modes, each a scale and an
/// int16 offset per vertex in the mesh's vertex order (vertices past the NIF's are the .tri's modifier vertices).
/// </summary>
public sealed class EgmFile
{
	public int VertexCount { get; private init; }
	public uint GeometryBasis { get; private init; }
	public (float Scale, short[] Offsets)[] Symmetric { get; private init; }
	public (float Scale, short[] Offsets)[] Asymmetric { get; private init; }

	public static EgmFile Read( byte[] bytes )
	{
		if ( bytes.Length < 64 || Encoding.ASCII.GetString( bytes, 0, 8 ) != "FREGM002" )
			throw new InvalidDataException( "not an FREGM002 file" );
		int vertices = BitConverter.ToInt32( bytes, 8 ), symmetric = BitConverter.ToInt32( bytes, 12 ), asymmetric = BitConverter.ToInt32( bytes, 16 );
		uint basis = BitConverter.ToUInt32( bytes, 20 );
		long stride = 4 + (long)vertices * 6;
		if ( vertices <= 0 || symmetric < 0 || asymmetric < 0 || 64 + (symmetric + asymmetric) * stride > bytes.Length )
			throw new InvalidDataException( "EGM counts don't match its size" );
		int at = 64;
		(float, short[]) Mode()
		{
			float scale = BitConverter.ToSingle( bytes, at );
			var offsets = new short[vertices * 3];
			Buffer.BlockCopy( bytes, at + 4, offsets, 0, vertices * 6 );
			at += (int)stride;
			return (scale, offsets);
		}
		var sym = new (float, short[])[symmetric];
		for ( int i = 0; i < symmetric; i++ ) sym[i] = Mode();
		var asym = new (float, short[])[asymmetric];
		for ( int i = 0; i < asymmetric; i++ ) asym[i] = Mode();
		return new EgmFile { VertexCount = vertices, GeometryBasis = basis, Symmetric = sym, Asymmetric = asym };
	}

	/// <summary>The offset of each of the first <paramref name="count"/> vertices for these coordinates: Σ coordinate × scale × offset.</summary>
	public Vector3[] Offsets( ReadOnlySpan<float> symmetric, ReadOnlySpan<float> asymmetric, int count )
	{
		count = Math.Min( count, VertexCount );
		var result = new Vector3[count];
		void Add( (float Scale, short[] Offsets)[] modes, ReadOnlySpan<float> coordinates )
		{
			for ( int m = 0; m < Math.Min( modes.Length, coordinates.Length ); m++ )
			{
				float weight = coordinates[m] * modes[m].Scale;
				if ( weight == 0 || !float.IsFinite( weight ) ) continue;
				var offsets = modes[m].Offsets;
				for ( int v = 0; v < count; v++ )
					result[v] += new Vector3( offsets[v * 3], offsets[v * 3 + 1], offsets[v * 3 + 2] ) * weight;
			}
		}
		Add( Symmetric, symmetric );
		Add( Asymmetric, asymmetric );
		return result;
	}
}

/// <summary>
/// FaceGen's age, as the game computes it to choose a head's age textures: facegen\si.ctl's (FRCTL001) all-populations
/// symmetric-geometry age control, its axis dotted with the NPC's and race's FGGS summed, plus its offset.
/// </summary>
public sealed class FaceGenAge
{
	public uint GeometryBasis { get; private init; }
	public float[] Axis { get; private init; }
	public float Offset { get; private init; }

	public static FaceGenAge Read( byte[] bytes )
	{
		if ( bytes.Length < 32 || Encoding.ASCII.GetString( bytes, 0, 8 ) != "FRCTL001" )
			throw new InvalidDataException( "not an FRCTL001 file" );
		uint geometry = BitConverter.ToUInt32( bytes, 8 );
		var dims = new int[4];
		for ( int i = 0; i < 4; i++ ) dims[i] = BitConverter.ToInt32( bytes, 16 + i * 4 );
		if ( dims.Any( d => d is < 0 or > 4096 ) || dims[0] == 0 ) throw new InvalidDataException( "bad CTL dimensions" );
		int at = 32;
		int Int() { int v = BitConverter.ToInt32( bytes, at ); at += 4; return v; }
		// the linear controls per basis: each a vector and a label
		foreach ( int dimension in dims )
		{
			int count = Int();
			if ( count is < 0 or > 4096 ) throw new InvalidDataException( "bad CTL control count" );
			for ( int c = 0; c < count; c++ ) { at += dimension * 4; int label = Int(); at += label; }
		}
		// then the offset controls: the all-populations age axis over the symmetric geometry modes, then its offset
		var axis = new float[dims[0]];
		for ( int i = 0; i < axis.Length; i++ ) axis[i] = BitConverter.ToSingle( bytes, at + i * 4 );
		float offset = BitConverter.ToSingle( bytes, at + axis.Length * 4 );
		return new FaceGenAge { GeometryBasis = geometry, Axis = axis, Offset = offset };
	}

	/// <summary>The age for an NPC's and its race's symmetric geometry coordinates (summed in single precision, as the game does).</summary>
	public float Age( ReadOnlySpan<float> npc, ReadOnlySpan<float> race )
	{
		double sum = Offset;
		for ( int i = 0; i < Axis.Length; i++ )
			sum += (double)((i < npc.Length ? npc[i] : 0) + (i < race.Length ? race[i] : 0)) * Axis[i];
		return (float)sum;
	}

	/// <summary>
	/// The age texture the game uses for a base texture: its name, then m or f, then the floored age, trying that age and
	/// then each decade below it (headhuman.dds at 47 for a man: headhumanm47.dds, then 40, 30, … 0). Null past 0..100.
	/// </summary>
	public static string Texture( string basePath, bool female, float age, Func<string, bool> exists, string suffix = "" )
	{
		if ( basePath is null || !float.IsFinite( age ) ) return null;
		int years = (int)MathF.Floor( age );
		if ( years is < 0 or > 100 ) return null;
		var stem = basePath[..^Path.GetExtension( basePath ).Length] + (female ? "f" : "m");
		foreach ( int candidate in new[] { years }.Concat( Enumerable.Range( 0, years / 10 + 1 ).Select( d => (years / 10 - d) * 10 ) ).Distinct() )
			if ( exists( $"{stem}{candidate}{suffix}.dds" ) ) return $"{stem}{candidate}{suffix}.dds";
		return null;
	}
}

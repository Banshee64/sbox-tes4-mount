using System;
using System.Collections.Generic;
using System.IO;

namespace Oblivion.Formats.World;

using Vector3 = System.Numerics.Vector3;

/// <summary>One object drawn in a distant cell: its base form and where the cell's .lod file places it.</summary>
public readonly record struct DistantInstance( uint BaseFormId, Vector3 Position, Vector3 Angles, float Scale );

/// <summary>
/// A worldspace cell's distant objects, DistantLOD\&lt;world&gt;_&lt;x&gt;_&lt;y&gt;.lod: the "visible when distant" references the
/// game draws, with their base's _far.nif model, in cells beyond the loaded grid (TESObjectCELL::LoadDistant3DFromExternalFile,
/// TESBoundObject::CreateDistant3D).
/// <para>Layout: uint32 base count; per base: uint32 form id, uint32 count, count × float3 position, count × float3 rotation,
/// count × float scale. The game floors each position and reads the scale as floor(value) / 100.</para>
/// </summary>
public static class DistantLod
{
	/// <summary>The path of a cell's .lod file in the archives.</summary>
	public static string PathFor( string worldEditorId, int x, int y ) => $"distantlod\\{worldEditorId.ToLowerInvariant()}_{x}_{y}.lod";

	/// <summary>The distant model the game uses for a base's model: the same path ending in _far.nif.</summary>
	public static string FarModel( string model )
	{
		int dot = model.LastIndexOf( '.' );
		return dot < 0 ? null : model[..dot] + "_far.nif";
	}

	public static List<DistantInstance> Read( ReadOnlySpan<byte> data )
	{
		var result = new List<DistantInstance>();
		int offset = 0;
		uint types = U32( data, ref offset );
		for ( uint t = 0; t < types; t++ )
		{
			uint formId = U32( data, ref offset );
			int count = checked((int)U32( data, ref offset ));
			if ( (long)offset + count * 28L > data.Length )
				throw new InvalidDataException( $"distant LOD base {formId:X8} claims {count} instances past the end of the file" );
			int positions = offset, rotations = offset + count * 12, scales = offset + count * 24;
			for ( int i = 0; i < count; i++ )
			{
				var position = Float3( data, positions + i * 12 );
				result.Add( new DistantInstance( formId,
					new Vector3( MathF.Floor( position.X ), MathF.Floor( position.Y ), MathF.Floor( position.Z ) ),
					Float3( data, rotations + i * 12 ),
					MathF.Floor( BitConverter.ToSingle( data.Slice( scales + i * 4, 4 ) ) ) / 100f ) );
			}
			offset += count * 28;
		}
		return result;
	}

	static uint U32( ReadOnlySpan<byte> data, ref int offset )
	{
		if ( offset + 4 > data.Length ) throw new InvalidDataException( "distant LOD file ends early" );
		var value = BitConverter.ToUInt32( data.Slice( offset, 4 ) );
		offset += 4;
		return value;
	}

	static Vector3 Float3( ReadOnlySpan<byte> data, int at ) =>
		new( BitConverter.ToSingle( data.Slice( at, 4 ) ), BitConverter.ToSingle( data.Slice( at + 4, 4 ) ), BitConverter.ToSingle( data.Slice( at + 8, 4 ) ) );
}

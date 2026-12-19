// Oblivion's distant land: one 32×32-cell block of terrain LOD (meshes/landscape/lod/<world>.<x>.<y>.32.nif) with its
// generated colour map and its world-space normal map (textures/landscapelod/generated/<same>.dds and _fn.dds), both
// spanning the block once. The mesh has no normals of its own: the normal map lights it.
//
// Where cells are loaded the real terrain is drawn instead: like the game's LODLANDCLIP vertex shaders, the land inside
// the loaded rectangle (ClipRect: world min x, min y, max x, max y) is cut away, by a clip distance from each vertex (how
// far outside the rectangle it is), which the rasterizer applies in every pass, depth and shadows included. A pixel
// discard would not do: the engine's opaque depth pass never runs the pixel stage.
import sbox.surface.v1;

public struct OblivionDistantLandVertex
{
	float3 Position : POSITION;
	float2 Uv : TEXCOORD0;
}

public struct OblivionDistantLandVaryings
{
}

[Features( FeatureSet.None ), ClipDistances( 1 )]
public struct OblivionDistantLand : ISurface
{
	typealias VertexInput = OblivionDistantLandVertex;
	typealias Varyings = OblivionDistantLandVaryings;

	[Sampler( Filter.Anisotropic, Address.Clamp )] SamplerState LandSampler;
	[Srgb] Texture2D g_tColor;
	Texture2D g_tNormal;
	float4 ClipRect = float4( 0, 0, 0, 0 );

	public SurfaceVertex BuildVertex( VertexInput v, VertexStageInput s, out Varyings values )
	{
		SurfaceVertex o = {};
		o.Position = mul( s.ObjectToWorld, float4( v.Position, 1 ) );
		o.Normal = float3( 0, 0, 1 );
		o.Uv = v.Uv;
		float2 p = o.Position.xy;
		float2 half = ( ClipRect.zw - ClipRect.xy ) * 0.5;
		float2 outside = abs( p - ( ClipRect.xy + ClipRect.zw ) * 0.5 ) - half;
		o.ClipDistance.x = half.x > 0 ? max( outside.x, outside.y ) : 1;
		values = {};
		return o;
	}

	public void Evaluate( SurfaceInput<Varyings> i, inout SurfaceOutput o )
	{
		o.Albedo = g_tColor.SampleGrad( LandSampler, i.Uv, i.UvDdx, i.UvDdy ).rgb;
		// World-space normals (the game's axes, which are the engine's): x and y signed, z up
		float3 n = g_tNormal.SampleGrad( LandSampler, i.Uv, i.UvDdx, i.UvDdy ).rgb * 2 - 1;
		o.Normal = normalize( n );
		o.Roughness = 1;
		o.Specular = false;
	}
}

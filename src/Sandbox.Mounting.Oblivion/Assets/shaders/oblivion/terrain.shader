// Oblivion landscape: one quadrant of a cell (17x17 vertices) with its base texture and up to eight alpha layers, blended
// the way TESLand composites them: each layer over what is below it by its per-vertex opacity (ATXT/VTXT), then the
// whole multiplied by the land's vertex colours (VCLR).
import sbox.surface.v1;

public struct OblivionTerrainVertex
{
	float3 Position : POSITION;
	float3 Normal : NORMAL;
	float2 Uv : TEXCOORD0;
	float4 Weights0 : TEXCOORD1;   // opacity of layers 1-4
	float4 Weights1 : TEXCOORD2;   // opacity of layers 5-8
	float4 Color : COLOR0;         // VCLR, sRGB
}

public struct OblivionTerrainVaryings
{
	float4 Weights0;
	float4 Weights1;
	float3 Color;
}

[Features( FeatureSet.None )]
public struct OblivionTerrain : ISurface
{
	typealias VertexInput = OblivionTerrainVertex;
	typealias Varyings = OblivionTerrainVaryings;

	int g_nLayerCount;
	[Sampler( Filter.Anisotropic, Address.Wrap )] SamplerState LayerSampler;
	[Srgb] Texture2D g_tLayer0;
	[Srgb] Texture2D g_tLayer1;
	[Srgb] Texture2D g_tLayer2;
	[Srgb] Texture2D g_tLayer3;
	[Srgb] Texture2D g_tLayer4;
	[Srgb] Texture2D g_tLayer5;
	[Srgb] Texture2D g_tLayer6;
	[Srgb] Texture2D g_tLayer7;
	[Srgb] Texture2D g_tLayer8;

	public SurfaceVertex BuildVertex( VertexInput v, VertexStageInput s, out Varyings values )
	{
		SurfaceVertex o = {};
		o.Position = mul( s.ObjectToWorld, float4( v.Position, 1 ) );
		o.Normal = normalize( mul( (float3x3)s.ObjectToWorld, v.Normal ) );
		o.Uv = v.Uv;
		values.Weights0 = v.Weights0;
		values.Weights1 = v.Weights1;
		values.Color = SrgbGammaToLinear( v.Color.rgb );
		return o;
	}

	public void Evaluate( SurfaceInput<Varyings> i, inout SurfaceOutput o )
	{
		float3 color = g_tLayer0.SampleGrad( LayerSampler, i.Uv, i.UvDdx, i.UvDdy ).rgb;
#define LAYER( N, W ) \
	if ( g_nLayerCount > N && W > 0 ) \
		color = lerp( color, g_tLayer##N.SampleGrad( LayerSampler, i.Uv, i.UvDdx, i.UvDdy ).rgb, saturate( W ) );
		LAYER( 1, i.Varyings.Weights0.x )
		LAYER( 2, i.Varyings.Weights0.y )
		LAYER( 3, i.Varyings.Weights0.z )
		LAYER( 4, i.Varyings.Weights0.w )
		LAYER( 5, i.Varyings.Weights1.x )
		LAYER( 6, i.Varyings.Weights1.y )
		LAYER( 7, i.Varyings.Weights1.z )
		LAYER( 8, i.Varyings.Weights1.w )
		o.Albedo = color * i.Varyings.Color;
		o.Normal = i.Normal;
		o.Roughness = 1;
		o.Specular = false;
	}
}

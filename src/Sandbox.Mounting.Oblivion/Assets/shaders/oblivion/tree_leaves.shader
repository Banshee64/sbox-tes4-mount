// Oblivion's SpeedTree leaves: camera-facing cards, as the game's STLEAF vertex shaders place them. Every card's four
// vertices sit at the leaf's center; each is pushed out by its corner of the tree's billboard table (x 0, y across, z up,
// already scaled by the LOD's size adjustment) along the camera's right and up (BillboardRight / BillboardUp), so every
// leaf faces the eye. Rock and rustle (the small turns of the corner in the game's shader) are left out with the wind.
//
// The colour is the leaf texture times the card's dimming (the fraction the game packs with the corner index and
// multiplies its lighting by), alpha tested and drawn from both sides.
import sbox.surface.v1;

public struct OblivionTreeLeafVertex
{
	float3 Position : POSITION;
	float3 Normal : NORMAL;
	float2 Uv : TEXCOORD0;
	float2 Corner : TEXCOORD1;
	float4 Color : COLOR0;
}

public struct OblivionTreeLeafVaryings
{
	float Dimming;
}

[Features( FeatureSet.None )]
public struct OblivionTreeLeaves : ISurface
{
	typealias VertexInput = OblivionTreeLeafVertex;
	typealias Varyings = OblivionTreeLeafVaryings;

	[Feature, AlphaTest] bool AlphaTest = true;
	[Feature, TwoSided] bool RenderBackfaces = true;
	[Srgb] Texture2D Color;
	float AlphaTestReference = 0.5;

	public SurfaceVertex BuildVertex( VertexInput v, VertexStageInput s, out Varyings values )
	{
		SurfaceVertex o = {};
		float3 center = mul( s.ObjectToWorld, float4( v.Position, 1 ) );
		float scale = length( float3( s.ObjectToWorld[0][0], s.ObjectToWorld[1][0], s.ObjectToWorld[2][0] ) );

		// The camera's right and up (no roll): the plane the game's billboard vectors span
		float3 forward = s.CameraDirection;
		float3 right = cross( forward, float3( 0, 0, 1 ) );
		right = dot( right, right ) > 1e-6 ? normalize( right ) : float3( 0, -1, 0 );
		float3 up = cross( right, forward );

		o.Position = center + ( right * v.Corner.x + up * v.Corner.y ) * scale;
		o.Normal = normalize( mul( (float3x3)s.ObjectToWorld, v.Normal ) );
		o.TangentU = right;
		o.TangentV = -up;
		o.Uv = v.Uv;
		values.Dimming = v.Color.r;
		return o;
	}

	public void Evaluate( SurfaceInput<Varyings> i, inout SurfaceOutput o )
	{
		float4 color = i.Sample( Color, i.Uv );
		o.Albedo = color.rgb * i.Varyings.Dimming;
		o.Opacity = color.a;
		o.AlphaTestReference = AlphaTestReference;
		o.Normal = i.Normal;
		o.Roughness = 1;
		o.Specular = false;
	}
}

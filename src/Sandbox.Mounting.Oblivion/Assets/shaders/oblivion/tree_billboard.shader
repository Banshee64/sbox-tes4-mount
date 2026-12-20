// Oblivion's distant trees: one quad per tree, the tree's billboard (textures/trees/billboards/<tree>.dds), standing on
// the tree's base and turned about the vertical to face the camera, as the game's DISTLOD2003 vertex shader turns it
// (the quad's x along the horizontal perpendicular to the eye direction, z up). Alpha tested like DISTLOD2001.
//
// Each vertex carries its tree's base point (Position) and its corner: x across, y up, in s&box units with the tree's
// scale applied (Corner).
import sbox.surface.v1;

public struct OblivionTreeBillboardVertex
{
	float3 Position : POSITION;
	float2 Uv : TEXCOORD0;
	float2 Corner : TEXCOORD1;
}

public struct OblivionTreeBillboardVaryings
{
}

[Features( FeatureSet.None )]
public struct OblivionTreeBillboard : ISurface
{
	typealias VertexInput = OblivionTreeBillboardVertex;
	typealias Varyings = OblivionTreeBillboardVaryings;

	[Feature, AlphaTest] bool AlphaTest = true;
	[Feature, TwoSided] bool RenderBackfaces = true; // the quad turns to the eye; either winding may face it
	[Srgb] Texture2D Color;
	float AlphaTestReference = 0.5;

	public SurfaceVertex BuildVertex( VertexInput v, VertexStageInput s, out Varyings values )
	{
		SurfaceVertex o = {};
		float3 base = mul( s.ObjectToWorld, float4( v.Position, 1 ) );
		float2 toEye = s.Camera.xy - base.xy;
		float2 facing = dot( toEye, toEye ) > 1e-4 ? normalize( toEye ) : float2( 0, -1 );
		float2 across = float2( -facing.y, facing.x );
		o.Position = base + float3( across * v.Corner.x, v.Corner.y );
		o.Normal = float3( 0, 0, 1 );
		o.TangentU = float3( across, 0 );
		o.TangentV = float3( 0, 0, -1 );
		o.Uv = v.Uv;
		values = {};
		return o;
	}

	public void Evaluate( SurfaceInput<Varyings> i, inout SurfaceOutput o )
	{
		float4 color = i.Sample( Color, i.Uv );
		o.Albedo = color.rgb;
		o.Opacity = color.a;
		o.AlphaTestReference = AlphaTestReference;
		o.Normal = i.Normal;
		o.Roughness = 1;
		o.Specular = false;
	}
}

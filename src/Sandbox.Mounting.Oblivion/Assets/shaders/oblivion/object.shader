// Oblivion object (a placed model's NiTriShape/NiTriStrips): its base texture times its vertex colours, with the
// texture's _n normal map (Bethesda's DirectX convention: green along +v), and the NiAlphaProperty's test or blend and
// the NiStencilProperty's two-sidedness as features. Additive is the NiAlphaProperty's SRCALPHA/ONE blend (fire, falling
// water); UvRow0/UvRow1 are the base map's NiTextureTransform as an affine map of (u, v, 1), which texture transform
// controllers animate; Emissive is the NiMaterialProperty's emissive colour, which lights the texture on its own (the
// game's colour is texture × (emissive + ambient + diffuse light)); Unlit is an NiVertexColorProperty lighting mode of
// emissive only, the colour then texture × emissive. EmissiveVertexColors: vertex colours stand in for the emissive colour
// (vertex mode 1), as the fire's flame cards use them.
import sbox.surface.v1;

public struct OblivionObjectVertex
{
	float3 Position : POSITION;
	float3 Normal : NORMAL;
	float4 Tangent : TANGENT0;     // along +u; w: the sign of +v against cross( normal, tangent )
	float2 Uv : TEXCOORD0;
	float4 Color : COLOR0;         // vertex colour, display values
}

public struct OblivionObjectVaryings
{
	float4 Color;
}

[Features( FeatureSet.None )]
public struct OblivionObject : ISurface
{
	typealias VertexInput = OblivionObjectVertex;
	typealias Varyings = OblivionObjectVaryings;

	[Feature, AlphaTest] bool AlphaTest;
	[Feature, Blend( BlendMode.Alpha )] bool Translucent;
	[Feature, Blend( BlendMode.Additive )] bool Additive;
	[Feature, TwoSided] bool RenderBackfaces;

	[Srgb, TextureAttribute( "RepresentativeTexture" )] Texture2D Color;
	Texture2D Normal;
	bool HasNormal;
	bool UseVertexColors = true;
	float AlphaTestReference = 0.5;
	float MaterialAlpha = 1;
	float4 UvRow0 = float4( 1, 0, 0, 0 );
	float4 UvRow1 = float4( 0, 1, 0, 0 );
	float3 Emissive = float3( 0, 0, 0 );
	bool Unlit;
	bool EmissiveVertexColors;

	public SurfaceVertex BuildVertex( VertexInput v, VertexStageInput s, out Varyings values )
	{
		SurfaceVertex o = {};
		o.Position = mul( s.ObjectToWorld, float4( v.Position, 1 ) );
		float3x3 toWorld = (float3x3)s.ObjectToWorld;
		o.Normal = normalize( mul( toWorld, v.Normal ) );
		float3 tangent = mul( toWorld, v.Tangent.xyz );
		o.TangentU = normalize( tangent - o.Normal * dot( o.Normal, tangent ) );
		o.TangentV = cross( o.Normal, o.TangentU ) * ( v.Tangent.w < 0 ? -1 : 1 );
		float3 uv = float3( v.Uv, 1 );
		o.Uv = float2( dot( UvRow0.xyz, uv ), dot( UvRow1.xyz, uv ) );
		values.Color = float4( SrgbGammaToLinear( v.Color.rgb ), v.Color.a );
		return o;
	}

	public void Evaluate( SurfaceInput<Varyings> i, inout SurfaceOutput o )
	{
		float4 color = i.Sample( Color, i.Uv );
		float4 tint = UseVertexColors ? i.Varyings.Color : float4( 1, 1, 1, i.Varyings.Color.a );
		o.Albedo = color.rgb * tint.rgb;
		// Opacity only where the part is cut out or blended. An opaque part keeps 1: its texture's alpha is the game's gloss
		// map, and the colour target's alpha is read as coverage (the water's planar reflection drops pixels under 0.5).
		o.Opacity = ( AlphaTest || Translucent || Additive ) ? color.a * tint.a * MaterialAlpha : 1;
		o.Additive = Additive;
		float3 emissive = EmissiveVertexColors ? i.Varyings.Color.rgb : Emissive;
		if ( Unlit )
		{
			o.Unlit = true;
			o.Albedo = color.rgb * emissive;
		}
		else
			o.Emission = color.rgb * emissive;
		o.AlphaTestReference = AlphaTestReference;

		// A two-sided part seen from behind is lit as its back (the game's shaders flip the normal for back faces)
		float side = RenderBackfaces && !i.FrontFace ? -1 : 1;
		o.Normal = i.Normal * side;
		if ( HasNormal )
		{
			float3 n = i.Sample( Normal, i.Uv ).xyz * 2 - 1;
			o.Normal = normalize( n.x * i.TangentU + n.y * i.TangentV + n.z * i.Normal * side );
		}
		o.Roughness = 1;
		o.Specular = false;
	}
}

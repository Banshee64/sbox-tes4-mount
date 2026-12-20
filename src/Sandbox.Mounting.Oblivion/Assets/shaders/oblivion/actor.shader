// Oblivion creature or character part: object.shader's look (base texture times vertex colours, the _n normal map, the
// NiAlphaProperty's test or blend, two-sidedness), on the engine's own vertex path so the compute skinning pass moves
// it with its bones. object.shader builds its vertices itself, which skinned meshes can't use: they'd be drawn unposed.
import sbox.surface.v1;

public struct OblivionActorVaryings
{
	public float4 Color : COLOR0;   // the mesh's vertex colour, display values
}

[Features( FeatureSet.None ), VertexLayout( VertexLayout.Standard ), Stream( Stream.Color )]
public struct OblivionActor : ISurface
{
	typealias Varyings = OblivionActorVaryings;

	[Feature, AlphaTest] bool AlphaTest;
	[Feature, Blend( BlendMode.Alpha )] bool Translucent;
	[Feature, TwoSided] bool RenderBackfaces;

	[Srgb, TextureAttribute( "RepresentativeTexture" )] Texture2D Color;
	Texture2D Normal;
	bool HasNormal;
	bool UseVertexColors = true;
	float AlphaTestReference = 0.5;
	float MaterialAlpha = 1;

	/// Interpolate the vertex colour in linear light.
	public void Vertex( inout WorldVertexInput v, inout Varyings values )
	{
		values.Color.rgb = SrgbGammaToLinear( values.Color.rgb );
	}

	public void Evaluate( SurfaceInput<Varyings> i, inout SurfaceOutput o )
	{
		float4 color = i.Sample( Color, i.Uv );
		float4 tint = UseVertexColors ? i.Varyings.Color : float4( 1, 1, 1, i.Varyings.Color.a );
		o.Albedo = color.rgb * tint.rgb;
		// As object.shader: opaque parts keep full alpha (their texture's alpha is the game's gloss map)
		o.Opacity = ( AlphaTest || Translucent ) ? color.a * tint.a * MaterialAlpha : 1;
		o.AlphaTestReference = AlphaTestReference;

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

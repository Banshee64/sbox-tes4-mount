// Oblivion creature or character part: object.shader's look (base texture times vertex colours, the _n normal map, the
// NiAlphaProperty's test or blend, two-sidedness), on the engine's own vertex path so the compute skinning pass moves
// it with its bones. object.shader builds its vertices itself, which skinned meshes can't use: they'd be drawn unposed.
// Hair is coloured as the game's hair shader (HAIR2000.pso) colours it: the texture, blended with its _hl layer map by the
// layer's alpha, times twice the NPC's hair tint, the tint faded to neutral grey by the vertex colour's green.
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
	bool IsHair;
	float3 HairTint = float3( 0.5, 0.5, 0.5 );   // HCLR, display values
	[Srgb] Texture2D HairLayer;
	bool HasHairLayer;
	Texture2D FaceTint;   // the NPC's cached FaceGen map, display values: neutral grey leaves the race's texture as it is
	bool HasFaceTint;

	public void Evaluate( SurfaceInput<Varyings> i, inout SurfaceOutput o )
	{
		float4 color = i.Sample( Color, i.Uv );
		float4 vertex = i.Varyings.Color;   // display values
		float4 tint = UseVertexColors ? float4( SrgbGammaToLinear( vertex.rgb ), vertex.a ) : float4( 1, 1, 1, vertex.a );
		o.Albedo = color.rgb * tint.rgb;
		if ( HasFaceTint )
			o.Albedo *= pow( max( 2 * i.Sample( FaceTint, i.Uv ).rgb, 0 ), 2.2 );   // ×2 in display values, carried into linear light
		if ( IsHair )
		{
			// HAIR2000: tint' = 0.5 + green * (tint - 0.5); colour = lerp( diffuse, layer, layer alpha ) * 2 tint', in display
			// values (the 2 tint' factor carried into linear light as its own power); the hair's vertex colour tints nothing else
			float3 scale = 2 * ( 0.5 + vertex.g * ( HairTint - 0.5 ) );
			float3 hair = color.rgb;
			if ( HasHairLayer )
			{
				float4 layer = i.Sample( HairLayer, i.Uv );
				hair = lerp( hair, layer.rgb, layer.a );
			}
			o.Albedo = hair * pow( max( scale, 0 ), 2.2 );
			tint = float4( 1, 1, 1, 1 );
		}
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

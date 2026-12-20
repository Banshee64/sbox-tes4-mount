// Oblivion particles (an NiParticleSystem's NiPSysData): one camera-facing quad per particle, as Gamebryo's renderer
// expands its points. Every quad's four vertices sit at the particle; each is pushed out by its corner (already turned by
// the particle's rotation and scaled by its radius × size, in object units) along the camera's right and up, so the quad
// faces the eye. The colour follows object.shader: the texture times the particle's colour (its vertex colour) by the
// NiVertexColorProperty's modes, the NiAlphaProperty's blend (alpha or additive) or test, and the material's alpha.
import sbox.surface.v1;

public struct OblivionParticleVertex
{
	float3 Position : POSITION;
	float2 Uv : TEXCOORD0;
	float2 Corner : TEXCOORD1;
	float4 Color : COLOR0;
}

public struct OblivionParticleVaryings
{
	float4 Color;
}

[Features( FeatureSet.None )]
public struct OblivionParticle : ISurface
{
	typealias VertexInput = OblivionParticleVertex;
	typealias Varyings = OblivionParticleVaryings;

	[Feature, AlphaTest] bool AlphaTest;
	[Feature, Blend( BlendMode.Alpha )] bool Translucent;
	[Feature, Blend( BlendMode.Additive )] bool Additive;
	[Feature, TwoSided] bool RenderBackfaces = true;

	[Srgb, TextureAttribute( "RepresentativeTexture" )] Texture2D Color;
	bool UseVertexColors = true;
	float AlphaTestReference = 0.5;
	float MaterialAlpha = 1;
	float3 Emissive = float3( 0, 0, 0 );
	bool Unlit;
	bool EmissiveVertexColors;

	public SurfaceVertex BuildVertex( VertexInput v, VertexStageInput s, out Varyings values )
	{
		SurfaceVertex o = {};
		float3 center = mul( s.ObjectToWorld, float4( v.Position, 1 ) );
		float scale = length( float3( s.ObjectToWorld[0][0], s.ObjectToWorld[1][0], s.ObjectToWorld[2][0] ) );

		// The camera's right and up (no roll)
		float3 forward = s.CameraDirection;
		float3 right = cross( forward, float3( 0, 0, 1 ) );
		right = dot( right, right ) > 1e-6 ? normalize( right ) : float3( 0, -1, 0 );
		float3 up = cross( right, forward );

		o.Position = center + ( right * v.Corner.x + up * v.Corner.y ) * scale;
		o.Normal = -forward;
		o.TangentU = right;
		o.TangentV = -up;
		o.Uv = v.Uv;
		values.Color = float4( SrgbGammaToLinear( v.Color.rgb ), v.Color.a );
		return o;
	}

	public void Evaluate( SurfaceInput<Varyings> i, inout SurfaceOutput o )
	{
		float4 color = i.Sample( Color, i.Uv );
		float4 tint = UseVertexColors ? i.Varyings.Color : float4( 1, 1, 1, i.Varyings.Color.a );
		o.Albedo = color.rgb * tint.rgb;
		o.Opacity = color.a * tint.a * MaterialAlpha;
		o.AlphaTestReference = AlphaTestReference;
		o.Additive = Additive;
		float3 emissive = EmissiveVertexColors ? i.Varyings.Color.rgb : Emissive;
		if ( Unlit )
		{
			o.Unlit = true;
			o.Albedo = color.rgb * emissive;
		}
		else
			o.Emission = color.rgb * emissive;
		o.Normal = i.Normal;
		o.Roughness = 1;
		o.Specular = false;
	}
}

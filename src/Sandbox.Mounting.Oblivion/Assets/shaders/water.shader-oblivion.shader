// Oblivion's water, on the engine's water body. This is the engine's water_surface.shader with the surface above water
// shaded as Oblivion's WATER000.pso shades it (read from the game's shader package; ShadeOblivion below), its inputs the
// WATR record's (TESWaterForm, WaterShaderData). The vertex stage, waves, reflection capture, refraction, fog and the
// underside are the engine's, unchanged.
//
// The file name starts with water.shader because WaterBody ignores a material whose shader path doesn't
// (WaterBody.IsWaterMaterial) and draws its default blue water instead.
//
// WaterBody supplies refraction and requests a reflection plane, and the view selects and publishes the planar capture.
// Morphed cell spacing filters vertex displacement, while the pixel footprint filters wave normals.
import sbox.surface.v1;
import water.water_surface_shading;

public struct WaterVertex
{
	float3 Position : POSITION;
	float2 Cell : TEXCOORD0;     // within its level, from the level's centre
	float2 Level : TEXCOORD1;    // x: the clipmap level; y: one on the underside mesh (the same surface, winding flipped)
}

public struct WaterVaryings
{
	float2 Point;
	float2 Rest;
	nointerpolation float Underside;
}

[Features( FeatureSet.None ), DiffuseTwoSided]
public struct OblivionWater : ISurface
{
	public typealias VertexInput = WaterVertex;
	public typealias Varyings = WaterVaryings;

	[Group( "Surface" )] float3 SurfaceColor = float3( 0.01, 0.171, 0.262 );
	[Group( "Surface" ), Range( 0, 1 )] float Opacity = 0.5;
	[Group( "Surface" ), Range( 0, 1 )] float Roughness = 0.02;

	[Group( "Underside" )] float3 UndersideColor = float3( 0.01, 0.171, 0.262 );
	[Group( "Underside" ), Range( 0, 1 )] float UndersideOpacity = 0;

	[Group( "Refraction" ), Range( 0, 10 )] float RefractionStrength = 1;

	// Detail normals are linear tangent-space normals. DetailScale is the largest layer's width in inches.
	[Group( "Detail" )] Texture2D DetailNormal;
	[Group( "Detail" ), Range( 1, 4096 )] float DetailScale = 376.988;
	[Group( "Detail" ), Range( 0, 4 )] float DetailStrength = 0.156;
	// Not read here: WaterBody reads it from the material to advance DetailTime, and without it the ripples stand still.
	[Group( "Detail" ), Range( 0, 10 )] float DetailSpeed = 0.607;

	// The WATR record's values (linear colours); defaults are Tamriel's DefaultWater.
	[Group( "Oblivion" )] float3 ShallowColor = float3( 0.0007, 0.0075, 0.0130 );
	[Group( "Oblivion" )] float3 DeepColor = float3( 0.0137, 0.0273, 0.0356 );
	[Group( "Oblivion" )] float3 ReflectionColor = float3( 0.0123, 0.0577, 0.0685 );
	[Group( "Oblivion" )] float SunPower = 15;
	[Group( "Oblivion" )] float ReflectionAmount = 0.9;
	[Group( "Oblivion" )] float FresnelAmount = 0.15;
	[Group( "Oblivion" )] float TextureBlend = 0;
	[Group( "Oblivion" )] float2 ScrollSpeed = float2( 0.0011, 0.0011 );
	// s&box units per game unit, and how far apart the surface texture repeats (Oblivion: 3 times per 4096-unit cell)
	[Group( "Oblivion" )] float GameUnit = 0.5625;
	[Group( "Oblivion" )] float SurfaceTileSize = 768;
	[Group( "Oblivion" )] float ShoreFade = 1;
	[Group( "Oblivion" ), Srgb] Texture2D SurfaceTexture;
	[Group( "Oblivion" )] float HasSurfaceTexture = 0;
	[Sampler( Filter.Anisotropic, Address.Wrap )] SamplerState SurfaceSampler;
	// The game's ripple normals (WaterShaderHeightMap's FFT ocean, run by the mount each frame), RGBA8 as WATERHMAP005
	// writes them; stage 1 of WATER000 is a wrapped, bilinear, unmipped render target
	// The glint's light: the weather's Sunlight colour as display values, toward the sun disc (WATER000's SunColor and
	// SunDir: Sky colour 4 and the sun node's direction, its w the glare's presence)
	[Group( "Oblivion" )] float3 GlintColor = float3( 0, 0, 0 );
	[Group( "Oblivion" )] float3 GlintDirection = float3( 0, 0, 1 );
	[Group( "Oblivion" )] float HasGlint = 0;
	[Group( "Oblivion" )] Texture2D WaveNormals;
	[Group( "Oblivion" )] float HasWaveNormals = 0;
	[Sampler( Filter.Bilinear, Address.Wrap )] SamplerState WaveSampler;

	public SurfaceVertex BuildVertex( VertexInput v, VertexStageInput s, out Varyings varyings )
	{
		SurfaceVertex o = {};
		varyings.Underside = v.Level.y;
		float3 meshNormal = v.Level.y > 0.5 ? -SurfaceNormal : SurfaceNormal;
		o.TangentU = AxisX;
		o.TangentV = cross( meshNormal, AxisX );
		o.Uv = v.Cell;

		if ( ClipmapLevels > 0 )
		{
			int level = (int)v.Level.x;
			float2 camera = WaterClipmapCamera();
			float cell = WaterClipmapCell( level );
			float2 center = WaterClipmapCenter( cell, camera );
			float2 p = center + v.Cell * cell;

			// Merge odd vertices with even neighbours and match the coarser wave footprint to prevent cracks.
			float morph = WaterClipmapMorph( p, camera, cell, level );
			float2 index = round( center / cell ) + v.Cell;
			p -= ( index - 2 * floor( index * 0.5 ) ) * cell * morph;
			float footprint = cell * ( 1 + morph );

			// Collapse excess cells onto the coarser hole boundary or the walls of a finite body.
			float2 lower = -1e30;
			float2 upper = 1e30;
			if ( level < ClipmapLevels - 1 )
			{
				float parentCell = cell * 2;
				float2 parentCenter = WaterClipmapCenter( parentCell, camera );
				float hole = ( ClipmapCells / 4 + 1 ) * parentCell;
				lower = parentCenter - hole;
				upper = parentCenter + hole;
			}
			if ( !WaterOcean )
			{
				lower = max( lower, -HalfSize );
				upper = min( upper, HalfSize );
			}

			// Collapse unused levels and levels outside a finite pool to a point.
			p = level >= ClipmapLevels || any( lower > upper ) ? clamp( camera, -HalfSize, HalfSize ) : clamp( p, lower, upper );

			float3 offset;
			float2 slope;
			WaterWaves( p, footprint, offset, slope );
			if ( !WaterOcean )
			{
				// Pin boundary vertices and clamp displaced interior vertices to the pool walls.
				float2 displaced = p + offset.xy;
				float2 bounded = clamp( displaced, -HalfSize, HalfSize );
				bounded = lerp( bounded, p, step( HalfSize, abs( p ) ) );
				if ( any( bounded != displaced ) )
				{
					p = WaterRestPoint( bounded, footprint, offset, slope );
					offset.xy = bounded - p;
				}
			}

			o.Position = WaterWorld( float3( p + offset.xy, offset.z ) );
			o.Normal = normalize( SurfaceNormal - AxisX * slope.x - AxisY * slope.y );
			varyings.Point = p + offset.xy;
			varyings.Rest = p;
		}
		else
		{
			o.Position = mul( s.ObjectToWorld, float4( v.Position, 1 ) );
			o.Normal = meshNormal;
			varyings.Point = WaterLocal( o.Position ).xy;
			varyings.Rest = varyings.Point;
		}

		return o;
	}

	/// Smaller detail bands scroll more slowly in world space.
	/// Toksvig: how much slope variance a filtered unit normal texel averaged away
	float Toksvig( float3 texel )
	{
		float len = length( texel * 2 - 1 );
		return max( 1 - len, 0 ) / max( len, 0.001 );
	}

	float2 BumpSlope( SurfaceInput<Varyings> i, float2 point, float2 dx, float2 dy, inout float variance )
	{
		float strength = clamp( DetailStrength, 0, 4 );
		if ( !( strength > 0 ) ) return 0;

		float scale = clamp( DetailScale, 1, 4096 );
		float2 phaseOffset = 0;
		float2 slope = 0;
		float totalWeight = 0;
		float lost = 0;
		[unroll]
		for ( int layer = 0; layer < DetailLayers; layer++ )
		{
			float weight = DetailWeights[layer];
			float2 uv = ( point + phaseOffset ) / scale;
			float2 travel = DetailDirections[layer] * DetailTime / sqrt( scale );
			float3 firstTexel = DetailNormal.SampleGrad( WaterDetailFiltering, uv + travel, dx / scale, dy / scale ).rgb;
			float2 first = firstTexel.rg - 0.5;

			// Limit warp to avoid folding the texture. Offset the phases so the samples differ even at time
			// zero.
			float2 warp = first * ( DetailWarp * 0.1 * weight );
			float3 secondTexel = DetailNormal.SampleGrad( WaterDetailFiltering, uv - travel + float2( 0.37, 0.61 ) + warp, dx / scale, dy / scale ).rgb;
			float2 second = secondTexel.rg - 0.5;
			slope += ( first + second ) * weight;
			lost += ( Toksvig( firstTexel ) + Toksvig( secondTexel ) ) * weight * weight;
			phaseOffset += warp * scale * weight * DetailPhaseScale;
			totalWeight += weight;
			scale *= DetailPhaseScale;
		}

		// The texel's slope is half its normal's xy
		float factor = strength * 0.3 / max( totalWeight, 0.001 );
		variance += lost * factor * factor * 0.25;
		return slope * factor;
	}

	/// The wave normal, and the roughness widened by the wave and detail slopes too small for the pixel to resolve
	float3 WaveNormal( SurfaceInput<Varyings> i, out float roughness )
	{
		float3 waveOffset;
		float2 gradient;
		float3 jacobian;
		float footprint = length( abs( i.VaryingsDdx.Rest ) + abs( i.VaryingsDdy.Rest ) );
		WaterWaves( i.Varyings.Rest, footprint, WaterPixelFade, waveOffset, gradient, jacobian );
		float variance = WaterWaveSlopeVariance( footprint, WaterPixelFade );
		gradient += BumpSlope( i, i.Varyings.Point, i.VaryingsDdx.Point, i.VaryingsDdy.Point, variance );
		float alpha = max( 0.001, Roughness );
		alpha *= alpha;
		roughness = saturate( sqrt( sqrt( alpha * alpha + variance ) ) );
		float3 normal = normalize( SurfaceNormal - AxisX * gradient.x - AxisY * gradient.y );

		// And where the normal curves fast across pixels, as the standard model's AdjustRoughnessByGeometricNormal
		float3 dx = ddx( normal );
		float3 dy = ddy( normal );
		roughness = max( roughness, pow( saturate( max( dot( dx, dx ), dot( dy, dy ) ) ), 0.333 ) );
		return normal;
	}

	/// The alpha-tested depth pass uses opacity for sample coverage.
	public void Evaluate( SurfaceInput<Varyings> i, inout SurfaceOutput o )
	{
		float3 normal = WaveNormal( i, o.Roughness );
		o.Normal = i.Varyings.Underside > 0.5 ? -normal : normal;
	}

	/// The surface from above, as WATER000.pso: the colour by view angle between deep and shallow, the reflection tinted
	/// towards ReflectionColor by ReflectionAmount and mixed in by Schlick's fresnel (F0 FresnelAmount), the sun's glint,
	/// the surface texture blended in near the camera, and the opacity (at least the fresnel) faded out at the shore by the
	/// depth of the water. Oblivion's colours are unlit; here they are lit by the light the surface receives so they hold
	/// under the engine's exposure.
	/// The game's reflection map is a 256×256 render of the mirrored view (TESWater::RenderWaterGroupStencil borrows a
	/// 0x100 target with the main camera's frustum, so a wide view is squeezed into a square), sampled bilinearly with clamp.
	/// The engine's capture is near screen resolution: sample it as if it were the game's, one point per 256×256 texel
	/// (each of the game's texels is one sample of the scene) blended bilinearly between them.
	static const float ReflectionMapSize = 256;
	float4 OblivionPlanarReflection<L : ISurfaceLighting>( L lighting, float3 camera, float2 uv )
	{
		uint width, height, levels;
		PlanarReflectionTexture.GetDimensions( 0, width, height, levels );
		float2 texel = clamp( uv, 0.5 / ReflectionMapSize, 1 - 0.5 / ReflectionMapSize ) * ReflectionMapSize - 0.5;
		float2 base = floor( texel );
		float2 fraction = texel - base;
		float4 result = 0;
		[unroll]
		for ( int y = 0; y < 2; y++ )
		{
			[unroll]
			for ( int x = 0; x < 2; x++ )
			{
				float2 sampleUv = ( min( base + float2( x, y ), ReflectionMapSize - 1 ) + 0.5 ) / ReflectionMapSize;
				int2 pixel = clamp( int2( sampleUv * float2( width, height ) ), int2( 0, 0 ), int2( width - 1, height - 1 ) );
				float4 color = PlanarReflectionTexture.Load( int3( pixel, 0 ) );
				float weight = ( x == 0 ? 1 - fraction.x : fraction.x ) * ( y == 0 ? 1 - fraction.y : fraction.y );
				float coverage = step( 0.5, color.a ) * WaterPlanarVisibility( lighting, camera, ( float2( pixel ) + 0.5 ) / float2( width, height ) );
				result += float4( color.rgb * coverage, coverage ) * weight;
			}
		}
		return result;
	}

	/// Where the game looks up its reflection map: the surface point pushed along the water by the ripple normal's xy,
	/// by 4 game units up close growing to 2500 (WATER000.pso: offset = n.xy * (saturate(dist * 0.0002) * 2496 + 4)),
	/// projected as the main view sees it (a point on the plane is its own mirror image in the capture).
	bool OblivionReflectionUv<L : ISurfaceLighting>( L lighting, float3 position, float distance, float3 normal, out float2 uv )
	{
		float gameDistance = distance / GameUnit;
		float push = ( saturate( gameDistance * 0.0002 ) * 2496 + 4 ) * GameUnit;
		float2 along = float2( dot( normal, AxisX ), dot( normal, AxisY ) );
		float4 projected = lighting.ProjectPosition( position + ( AxisX * along.x + AxisY * along.y ) * push );
		uv = 0;
		if ( projected.w <= 0.0001 ) return false;
		uv = projected.xy / projected.w * float2( 0.5, -0.5 ) + 0.5;
		return true;
	}

	static float3 Gamma( float3 c ) { return pow( max( c, 0 ), 1 / 2.2 ); }
	static float3 Linear( float3 c ) { return pow( max( c, 0 ), 2.2 ); }

	float4 ShadeOblivion<L : ISurfaceLighting>( SurfaceInput<Varyings> i, L lighting, inout SurfaceOutput o )
	{
		float3 position = i.Position;
		float distance = length( i.Camera - position );
		float near = saturate( 1 - distance / ( 8192 * GameUnit ) );

		// The game's ripples: its wave normal map, tiled 3 times a cell (WATER000.vso: the cell quad's uv runs 0..3) and
		// scrolled by the water type, taken as a world normal as it is; their xy fade with near squared, so far water is a
		// clean mirror. Without the map (not made yet), the engine's ripples, faded the same way.
		float3 normal;
		if ( HasWaveNormals > 0.5 )
		{
			float tile = 4096.0 / 3.0 * GameUnit;
			float2 waveUv = float2( dot( position, AxisX ), -dot( position, AxisY ) ) / tile + frac( ScrollSpeed * i.Time );
			float3 n = WaveNormals.SampleLevel( WaveSampler, waveUv, 0 ).xyz * 2 - 1;
			n.xy *= near * near;
			n = normalize( n );
			normal = normalize( AxisX * n.x + AxisY * n.y + SurfaceNormal * n.z );
		}
		else
		{
			normal = WaveNormal( i, o.Roughness );
			normal = normalize( lerp( SurfaceNormal, normal, near * near ) );
		}
		o.Normal = normal;
		float3 view = WaterSurfaceToEye( i, position );
		float ndotv = saturate( dot( view, normal ) );

		float3 waterColor = lerp( DeepColor, ShallowColor, ndotv );
		float fresnel = FresnelAmount + ( 1 - FresnelAmount ) * pow( 1 - ndotv, 5 );
		float alpha = max( saturate( Opacity ), fresnel );

		// The shore: the game's depth map holds saturate( ( water + 50 - ground ) / uDepthRange 125 ) in game units. Where
		// the depth buffer holds the water itself there is nothing to measure, and the water stays as it is.
		float depth = 1;
		if ( ShoreFade > 0.5 && dot( i.ScenePosition - position, i.ScenePosition - position ) > 0.25 )
			depth = saturate( ( dot( position - i.ScenePosition, SurfaceNormal ) + 50 * GameUnit ) / ( 125 * GameUnit ) );
		if ( depth < 1 ) alpha = lerp( alpha, 0.25, 1 - depth );
		if ( depth < 0.55 )
		{
			float x = 1 - ( depth - 0.2 ) / 0.35;
			alpha *= 1 - x * x * x;
		}
		if ( depth < 0.2 ) alpha = 0;

		// The reflection: the planar capture, else screen-space reflections, with the environment where they found nothing
		float3 capturedReflection = 0;
		float captureWeight = 0;
		float3 reflection = 0;
		if ( ReflectionEnabled )
		{
			if ( ReflectionMode != ReflectionModePlanar || !WaterHasPlanarReflection() )
			{
				float4 screen = WaterScreenReflection( lighting, view, normal, o.Roughness );
				captureWeight = saturate( screen.a );
				capturedReflection = screen.rgb * captureWeight;
			}
			else
			{
				float2 reflectUv;
				if ( OblivionReflectionUv( lighting, position, distance, normal, reflectUv ) )
				{
					float4 planar = OblivionPlanarReflection( lighting, i.Camera, reflectUv );

					// The game's reflection map holds the whole mirrored scene, so its pushed lookup always finds something. The
					// engine's capture has nothing where the push lands on a pixel over land (by the shore it can reach well inland),
					// so fill those from the surface point's own reflection before falling back to the sky.
					if ( planar.a < 1 )
					{
						float4 projected = lighting.ProjectPosition( position );
						if ( projected.w > 0.0001 )
						{
							float4 own = OblivionPlanarReflection( lighting, i.Camera, projected.xy / projected.w * float2( 0.5, -0.5 ) + 0.5 );
							planar += own * ( 1 - planar.a );
						}
					}
					captureWeight = saturate( planar.a );
					capturedReflection = planar.rgb;
				}
			}
			reflection = capturedReflection;
			if ( captureWeight < 1 ) reflection += SampleWaterEnvironment( lighting, view, normal, o.Roughness ) * ( 1 - captureWeight );
		}

		// The game's colours are unlit: WATER000.pso uses DeepColor, ShallowColor and ReflectionColor as they are, with no
		// light term, as do the constants TESWater uploads (the record's bytes / 255).

		// The game mixes in gamma space (its colours and reflection map are display values), which gives a bright reflection
		// far less weight than mixing linear light would: mix the same way.
		float reflectionShare = ReflectionEnabled ? ReflectionAmount : 0;
		float3 reflected = lerp( Gamma( ReflectionColor ), Gamma( reflection ), reflectionShare );
		float3 shaded = lerp( Gamma( waterColor ), reflected, fresnel );

		// The sun's glint, added to the display values as the game adds it: pow( R.SunDir, SunPower ) × the Sunlight colour
		float3 bounced = reflect( -view, normal );
		if ( HasGlint > 0.5 )
			shaded += pow( saturate( dot( bounced, normalize( GlintDirection ) ) ), max( SunPower, 0.001 ) ) * GlintColor;
		else
			shaded += pow( saturate( dot( bounced, -i.SunDirection ) ), max( SunPower, 0.001 ) ) * Gamma( i.SunColor );
		float3 surface = Linear( shaded );

		if ( HasSurfaceTexture > 0.5 && TextureBlend > 0 )
		{
			float2 normalOffset = float2( dot( normal, AxisX ), dot( normal, AxisY ) );
			float2 uv = position.xy / SurfaceTileSize + frac( ScrollSpeed * i.Time ) + normalOffset * 0.1;
			float3 texel = SurfaceTexture.SampleGrad( SurfaceSampler, uv, ddx( position.xy ) / SurfaceTileSize, ddy( position.xy ) / SurfaceTileSize ).rgb;
			surface = lerp( surface, texel, TextureBlend * near );
		}

		// What shows through: the engine's refraction copy, nudged by the waves
		float transmission = HasRefractionTexture ? 1 - alpha : 0;
		float3 refraction = 0;
		if ( HasRefractionTexture )
		{
			float2 distortion = lighting.WorldToView( normal - SurfaceNormal ).xy * float2( 0.1, -0.1 );
			float2 refractUv = clamp( lighting.ViewportUv() + distortion * RefractionStrength * 0.25, 0.001, 0.999 );
			refraction = RefractionTexture.SampleLevel( WaterBilinearClamp, RefractionViewport.xy + refractUv * RefractionViewport.zw, 0 ).rgb;
		}
		float3 transmitted = refraction * transmission;
		float transmittedCoverage = transmission;
		float3 color = surface * ( 1 - transmission ) + transmitted;

		// Next frame's screen-space reflections trace the mean plane, so the waves can't desync them (WaterScreenReflection)
		o.Normal = SurfaceNormal;
		o.Roughness = max( 0.001, Roughness );
		if ( !lighting.FogEnabled() ) return float4( color, 1 );

		// Fog as the engine's water applies it, but for the reflection: the game fogs the whole surface by its own distance
		// (its BSFogProperty), reflection map and all, and the capture's sky is unfogged (the sky's SkyAffect is 0), so far
		// water reflecting it would show the bare sky to the horizon. Only the refraction copy may already hold fog.
		float3 reflectedCapture = 0;
		float3 reflectedCoverageColor = 0;
		float captured = saturate( 2 - 4 * distance / i.FarPlane );
		float3 remote = transmitted * captured + reflectedCapture;
		float3 remoteCoverage = transmittedCoverage * captured + reflectedCoverageColor;
		float3 foggedRemote = ( RefractionHasSceneFog ? transmitted * captured : 0 ) + reflectedCapture;
		float3 foggedCoverage = ( RefractionHasSceneFog ? transmittedCoverage * captured : 0 ) + reflectedCoverageColor;
		float3 scatter = lighting.Fog( 0 );
		float3 fogTransmission = lighting.Fog( 1 ) - scatter;
		float3 foggedColor = fogTransmission * ( color - foggedRemote ) + scatter * ( 1 - foggedCoverage ) + foggedRemote;
		bool planar = ReflectionMode == ReflectionModePlanar && WaterHasPlanarReflection();
		float3 volumeRemote = foggedRemote + fogTransmission * ( remote - foggedRemote ) - ( planar ? reflectedCapture : 0 );
		float3 volumeCoverage = foggedCoverage + fogTransmission * ( remoteCoverage - foggedCoverage ) - ( planar ? reflectedCoverageColor : 0 );
		float3 volumeScatter = lighting.VolumetricFog( 0 );
		float3 volumeLocal = lighting.VolumetricFog( foggedColor - volumeRemote );
		return float4( volumeLocal + volumeRemote - volumeScatter * volumeCoverage, 1 );
	}

	public float4 Shade<L : ISurfaceLighting>( SurfaceInput<Varyings> i, L lighting, inout SurfaceOutput o )
	{
		bool underwater = i.Varyings.Underside > 0.5;
		if ( !underwater ) return ShadeOblivion<L>( i, lighting, o );
		float3 normal = WaveNormal( i, o.Roughness );
		o.Normal = underwater ? -normal : normal;
		float4 overlay = SampleWaterOverlays( i.Varyings.Point, normal, o.Roughness );

		float3 position = i.Position;
		float3 view = WaterSurfaceToEye( i, position );
		float2 distortion = lighting.WorldToView( normal - SurfaceNormal ).xy * float2( 0.1, -0.1 );
		float2 uv = lighting.ViewportUv();

		float4 undersideReflection = 0;
		if ( underwater && ReflectionEnabled ) undersideReflection = WaterScreenReflection( lighting, view, o.Normal, o.Roughness );
		float reflectance = ReflectionEnabled ? WaterReflectance( saturate( dot( o.Normal, view ) ), o.Roughness, underwater ) : 0;
		float reflectedCoverage = reflectance * ( underwater ? saturate( undersideReflection.a ) : 1 );
		float transmission = HasRefractionTexture ? 1 - saturate( underwater ? UndersideOpacity : Opacity ) : 0;
		float3 refraction = 0;
		if ( HasRefractionTexture )
		{
			float2 refractUv = clamp( uv + distortion * RefractionStrength * ( underwater ? 2.0 : 0.25 ), 0.001, 0.999 );
			refraction = RefractionTexture.SampleLevel( WaterBilinearClamp, RefractionViewport.xy + refractUv * RefractionViewport.zw, 0 ).rgb;
		}

		float3 coveredColor = ( underwater ? UndersideColor : SurfaceColor ) * ( 1 - transmission ) * ( 1 - overlay.a ) + overlay.rgb;
		transmission *= 1 - overlay.a;
		float transmittedCoverage = transmission * ( 1 - reflectedCoverage );
		float3 transmitted = refraction * transmittedCoverage;

		SurfaceOutput lit = o;
		lit.Albedo = coveredColor * ( 1 - reflectedCoverage );
		lit.Metalness = 0;
		lit.AmbientOcclusion = 1;
		lit = lighting.ApplyDecals( lit );
		lit.Roughness = max( 0.001, lit.Roughness );
		SurfaceLight light = lighting.LightMaterialWithSpecular( lit, float3( 0.02037, 0.02037, 0.02037 ) );

		// The reflection: the planar capture, else screen-space reflections, with the environment where they found nothing
		float3 capturedReflection = 0;
		float captureWeight = 0;
		float3 reflection = 0;
		if ( ReflectionEnabled )
		{
			if ( underwater || ReflectionMode != ReflectionModePlanar || !WaterHasPlanarReflection() )
			{
				float4 screen = underwater ? undersideReflection : WaterScreenReflection( lighting, view, lit.Normal, lit.Roughness );
				captureWeight = saturate( screen.a );
				capturedReflection = screen.rgb * captureWeight;
			}
			else
			{
				float2 reflectUv;
				if ( WaterPlanarReflectionUv( lighting, position, view, lit.Normal, reflectUv ) )
				{
					float4 planar = OblivionPlanarReflection( lighting, i.Camera, reflectUv );
					captureWeight = planar.a;
					capturedReflection = planar.rgb;
				}
			}

			reflection = capturedReflection;
			if ( !underwater && captureWeight < 1 ) reflection += SampleWaterEnvironment( lighting, view, lit.Normal, lit.Roughness ) * ( 1 - captureWeight );
		}

		// Next frame's screen-space reflections trace the mean plane, so the waves can't desync them (WaterScreenReflection)
		o.Normal = underwater ? -SurfaceNormal : SurfaceNormal;
		o.Roughness = max( 0.001, Roughness );

		float3 diffuse = ( light.Diffuse * lerp( 1, light.DiffuseOcclusion, light.DirectDiffuseOcclusion ) + light.IndirectDiffuse * light.DiffuseOcclusion ) * light.DiffuseColor;
		float3 directSpecular = underwater ? 0 : light.Specular * lerp( 1, light.SpecularOcclusion, light.DirectSpecularOcclusion );
		float3 selectedFactor = reflectance * light.SpecularOcclusion;

		// Emissive decals stay visible without scene lights
		float3 indirectSpecular = reflection * selectedFactor;
		float3 color = diffuse + directSpecular + indirectSpecular + transmitted + lit.Emission;
		if ( !lighting.FogEnabled() ) return float4( color, 1 );

		// Analytic fog is affine (A*C+B). Exclude captured radiance and coverage that already contain fog.
		float3 reflectedCapture = capturedReflection * selectedFactor;
		float3 reflectedCoverageColor = captureWeight * selectedFactor;
		// The capture's oblique far plane clips what lies under the farthest water, so it holds no fog there
		float captured = saturate( 2 - 4 * distance( i.Camera, position ) / i.FarPlane );
		float3 remote = transmitted * captured + reflectedCapture;
		float3 remoteCoverage = transmittedCoverage * captured + reflectedCoverageColor;
		float3 foggedRemote = ( RefractionHasSceneFog ? transmitted * captured : 0 ) + reflectedCapture;
		float3 foggedCoverage = ( RefractionHasSceneFog ? transmittedCoverage * captured : 0 ) + reflectedCoverageColor;
		float3 scatter = lighting.Fog( 0 );
		float3 fogTransmission = lighting.Fog( 1 ) - scatter;
		float3 foggedColor = fogTransmission * ( color - foggedRemote ) + scatter * ( 1 - foggedCoverage ) + foggedRemote;

		// Both captures already contain volumetric fog, whatever their analytic override, except planar reflection views
		bool planar = !underwater && ReflectionMode == ReflectionModePlanar && WaterHasPlanarReflection();
		float3 volumeRemote = foggedRemote + fogTransmission * ( remote - foggedRemote ) - ( planar ? reflectedCapture : 0 );
		float3 volumeCoverage = foggedCoverage + fogTransmission * ( remoteCoverage - foggedCoverage ) - ( planar ? reflectedCoverageColor : 0 );
		float3 volumeScatter = lighting.VolumetricFog( 0 );
		float3 volumeLocal = lighting.VolumetricFog( foggedColor - volumeRemote );
		return float4( volumeLocal + volumeRemote - volumeScatter * volumeCoverage, 1 );
	}
}

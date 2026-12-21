using System;
using System.Collections.Generic;
using Oblivion.Formats.Nif;
using Oblivion.Formats.World;

namespace Oblivion.Formats.Sky;

// s&box declares these in the global namespace, which would win over System.Numerics; pin them here.
using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

/// <summary>An RGBA8 image the renderer samples (bilinear, wrapping).</summary>
public sealed record SkyImage( int Width, int Height, byte[] Rgba );

/// <summary>A cloud layer: its mesh from clouds.nif, its texture and the weather's cloud colour for it.</summary>
public sealed record SkyCloudLayer( NifGeometryData Mesh, SkyImage Texture, Vector3 Color, float Scroll = 0 );

/// <summary>A piece of the climate's night sky model (stars.nif: the star field and nebula meshes) and its texture.</summary>
public sealed record SkyStarMesh( NifGeometryData Mesh, SkyImage Texture );

/// <summary>A moon to draw: where it is, its phase's texture (null at new moon) and the shadow texture.</summary>
public sealed record SkyMoon( MoonState State, SkyImage Texture, SkyImage Shadow );

/// <summary>
/// Draws Oblivion's sky into the six faces of a cube map, the way the game draws it around the camera each frame: the
/// background cleared to the fog colour, the atmosphere dome (SKY.vso/pso), the stars (SKYHORIZFADE, additive), the sun's
/// disc (additive), the moons (each its shadow, alpha-blended, then its disc, additive), the cloud layers
/// (SKYCLOUDS.vso, SKYTEX.pso) alpha-blended, then the sun's glare (additive, drawn in the pass after the sky). The game blends display values,
/// so this does too: the faces hold display (gamma) colours.
/// <para>Faces are in cube-map order (+X, −X, +Y, −Y, +Z, −Z) with the usual lookup convention, and the sky's axes are the
/// game's: X east, Y north, Z up.</para>
/// </summary>
public static class SkyRenderer
{
	/// <summary>The game's sun quads: half-sizes in sky units (fSunBaseSize, fSunGlareSize).</summary>
	public const float SunSize = 250, SunGlareSize = 350;

	public sealed class Input
	{
		public SkyState State;
		public NifGeometryData Atmosphere;
		public List<SkyCloudLayer> Clouds = [];
		public List<SkyStarMesh> Stars = [];
		public List<SkyMoon> Moons = [];
		public SkyImage Sun, SunGlare;
		/// <summary>The sun's alpha: its fade by time of day times the weather's share (and DATA sun glare for the glare).</summary>
		public float SunAlpha = 1, SunGlareAlpha = 1;
		/// <summary>Params.y of the sky pixel shaders, in HDR mode the weather's HNAM LumRampNoTex (1.1 when 0).</summary>
		public float Brightness = 1;
	}

	// For each face: forward, and the directions u and v run (v downwards in the image)
	static readonly (Vector3 F, Vector3 U, Vector3 V)[] Faces =
	[
		(new( 1, 0, 0 ), new( 0, 0, -1 ), new( 0, -1, 0 )),
		(new( -1, 0, 0 ), new( 0, 0, 1 ), new( 0, -1, 0 )),
		(new( 0, 1, 0 ), new( 1, 0, 0 ), new( 0, 0, 1 )),
		(new( 0, -1, 0 ), new( 1, 0, 0 ), new( 0, 0, -1 )),
		(new( 0, 0, 1 ), new( 1, 0, 0 ), new( 0, -1, 0 )),
		(new( 0, 0, -1 ), new( -1, 0, 0 ), new( 0, -1, 0 )),
	];

	/// <summary>The direction a cube-map texel looks along (unnormalised).</summary>
	public static Vector3 Direction( int face, float u, float v ) => Faces[face].F + Faces[face].U * u + Faces[face].V * v;

	/// <summary>Renders the faces: <c>size × size</c> RGB floats each, display values.</summary>
	/// <summary>The stars' supersampling per axis.</summary>
	public const int StarSamples = 2;

	public static float[][] Render( Input input, int size )
	{
		// The stars' models turned once (Stars::Update: MakeRotation about fStarsRotateXAxis/Y/Z) for all six faces
		var stars = new List<(SkyStarMesh Piece, Vector3[] Turned)>();
		if ( input.State.StarsAlpha > 0 )
			foreach ( var piece in input.Stars )
			{
				var turned = new Vector3[piece.Mesh.Vertices.Length];
				for ( int i = 0; i < turned.Length; i++ ) turned[i] = SkyState.Rotate( piece.Mesh.Vertices[i], input.State.StarsAngle, input.State.StarsAxis );
				stars.Add( (piece, turned) );
			}

		var faces = new float[6][];
		// The six faces share only read-only input: each on its own thread
		System.Threading.Tasks.Parallel.For( 0, 6, f =>
		{
			var target = new Target( size, Faces[f] );
			var fog = input.State.Color( WeatherColorType.Fog );
			target.Clear( fog );

			// The atmosphere: horizon, lower and upper sky colours weighted by the vertex colour's r, g, b; alpha its a
			var horizon = input.State.Color( WeatherColorType.Horizon );
			var lower = input.State.Color( WeatherColorType.SkyLower );
			var upper = input.State.Color( WeatherColorType.SkyUpper );
			if ( input.Atmosphere is { } dome )
				target.Draw( dome.Vertices, dome.Indices, i => Vertex( dome, i, null ), ( a, _ ) =>
					new Vector4( (horizon * a.X + lower * a.Y + upper * a.Z) * input.Brightness, a.W ), Blend.Alpha );

			// The stars (Stars.cpp; SKYHORIZFADE.vso, SKYSHORIZFADE.pso), additive: texture by the Stars colour (the game sets
			// the vertex rgb to (1, 0, 0), so only BlendColor[0] counts), alpha texture by vertex alpha by the stars' alpha by
			// a fade over the first 7 sky units above the eye (saturate(z / 7) in the vertex shader). The model turns about the
			// stars' axis.
			if ( input.State.StarsAlpha > 0 )
			{
				var starColor = input.State.Color( WeatherColorType.Stars );
				float starAlpha = input.State.StarsAlpha;
				// Drawn at StarSamples× the face's resolution and averaged down: a star is about a texel, and as the sky turns
				// between bakes it would hop from texel to texel; supersampled, it slides across them
				var starTarget = new Target( size * StarSamples, Faces[f] );
				foreach ( var (piece, turned) in stars )
				{
					var mesh = piece.Mesh;
					starTarget.Draw( turned, mesh.Indices, i =>
					{
						var (color, uv) = Vertex( mesh, i, null );
						// the horizon fade rides in x, which the shader doesn't otherwise use, so it interpolates exactly
						return (new Vector4( Math.Clamp( turned[i].Z / 7f, 0, 1 ), 0, 0, color.W ), uv);
					}, ( a, uv ) =>
					{
						var texel = Sample( piece.Texture, uv );
						return new Vector4( new Vector3( texel.X, texel.Y, texel.Z ) * starColor, texel.W * a.W * starAlpha * a.X );
					}, Blend.Additive );
				}
				target.AddDownsampled( starTarget, StarSamples );
			}

			// The sun's disc, additive, tinted by the sun colour (Sun.cpp; SKYT.vso, SKYTEX.pso)
			var sun = input.State.SunDiscOffset;
			var tint = input.State.Color( WeatherColorType.Sun ) * input.Brightness;
			if ( sun is { } at && input.Sun is { } disc )
				DrawBillboard( target, at, SunSize, disc, tint, input.SunAlpha );

			// The moons (Moon.cpp; SKYT.vso, SKYTEX.pso): the shadow quad first, MoonShadow.dds by the upper sky colour,
			// alpha-blended; then the phase's disc, white, additive. Both by the sky brightness (Params.y).
			foreach ( var moon in input.Moons )
			{
				var m = moon.State;
				Vector3[] corners = [m.Center - m.Right + m.Up, m.Center - m.Right - m.Up, m.Center + m.Right + m.Up, m.Center + m.Right - m.Up];
				Vector2[] uvs = [new( 0, 0 ), new( 0, 1 ), new( 1, 0 ), new( 1, 1 )];
				int[] quad = [0, 1, 2, 2, 1, 3];
				if ( m.ShadowAlpha > 0 && moon.Shadow is { } shadow )
				{
					var upperSky = upper * input.Brightness;
					target.Draw( corners, quad, i => (new Vector4( 1, 1, 1, m.ShadowAlpha ), uvs[i]), ( a, uv ) =>
					{
						var texel = Sample( shadow, uv, wrap: false );
						return new Vector4( new Vector3( texel.X, texel.Y, texel.Z ) * upperSky, texel.W * a.W );
					}, Blend.Alpha );
				}
				if ( m.Alpha > 0 && moon.Texture is { } moonDisc )
				{
					// The disc hides the stars behind it (the game adds it over them, so they show through): the sky's upper
					// colour first, over the disc's shape
					var behind = upper * input.Brightness;
					target.Draw( corners, quad, i => (new Vector4( 1, 1, 1, m.Alpha ), uvs[i]), ( a, uv ) =>
						new Vector4( behind, Sample( moonDisc, uv, wrap: false ).W * a.W ), Blend.Alpha );
					target.Draw( corners, quad, i => (new Vector4( 1, 1, 1, m.Alpha ), uvs[i]), ( a, uv ) =>
					{
						var texel = Sample( moonDisc, uv, wrap: false );
						return new Vector4( new Vector3( texel.X, texel.Y, texel.Z ) * input.Brightness, texel.W * a.W );
					}, Blend.Additive );
				}
			}

			// The clouds, upper layer then lower: texture by the layer's cloud colour, alpha texture by vertex alpha (the
			// game overwrites the vertex colours' rgb with (1, 0, 0), so only BlendColor[0], the cloud colour, counts)
			foreach ( var layer in input.Clouds )
			{
				var mesh = layer.Mesh;
				target.Draw( mesh.Vertices, mesh.Indices, i => Vertex( mesh, i, layer.Scroll ), ( a, uv ) =>
				{
					var texel = Sample( layer.Texture, uv );
					var rgb = new Vector3( texel.X, texel.Y, texel.Z ) * layer.Color * input.Brightness;
					return new Vector4( rgb, texel.W * a.W );
				}, Blend.Alpha );
			}

			// The glare, in the pass after the sky, so over the clouds
			if ( sun is { } glareAt && input.SunGlare is { } glare )
				DrawBillboard( target, glareAt, SunGlareSize, glare, tint, input.SunGlareAlpha );

			faces[f] = target.Pixels;
		} );
		return faces;
	}

	static (Vector4 Color, Vector2 Uv) Vertex( NifGeometryData mesh, int i, float? scroll )
	{
		var color = mesh.Colors.Length > i ? mesh.Colors[i] : Vector4.One;
		var uv = mesh.UvSets.Length > 0 ? mesh.UvSets[0][i] : Vector2.Zero;
		if ( scroll is { } s ) uv.Y += s;
		return (color, uv);
	}

	static void DrawBillboard( Target target, Vector3 center, float half, SkyImage image, Vector3 tint, float alpha )
	{
		var forward = Vector3.Normalize( center );
		var right = Vector3.Normalize( Vector3.Cross( Math.Abs( forward.Z ) > 0.99f ? Vector3.UnitX : Vector3.UnitZ, forward ) );
		var up = Vector3.Cross( forward, right );
		Vector3[] corners = [center - right * half + up * half, center + right * half + up * half, center + right * half - up * half, center - right * half - up * half];
		Vector2[] uvs = [new( 0, 0 ), new( 1, 0 ), new( 1, 1 ), new( 0, 1 )];
		target.Draw( corners, [0, 1, 2, 0, 2, 3], i => (new Vector4( 1, 1, 1, alpha ), uvs[i]), ( a, uv ) =>
		{
			var texel = Sample( image, uv, wrap: false );
			return new Vector4( new Vector3( texel.X, texel.Y, texel.Z ) * tint, texel.W * a.W );
		}, Blend.Additive );
	}

	static Vector4 Sample( SkyImage image, Vector2 uv, bool wrap = true )
	{
		float x = uv.X * image.Width - 0.5f, y = uv.Y * image.Height - 0.5f;
		int x0 = (int)MathF.Floor( x ), y0 = (int)MathF.Floor( y );
		float fx = x - x0, fy = y - y0;
		Vector4 Texel( int px, int py )
		{
			if ( wrap ) { px = ((px % image.Width) + image.Width) % image.Width; py = ((py % image.Height) + image.Height) % image.Height; }
			else { px = Math.Clamp( px, 0, image.Width - 1 ); py = Math.Clamp( py, 0, image.Height - 1 ); }
			int o = (py * image.Width + px) * 4;
			return new Vector4( image.Rgba[o], image.Rgba[o + 1], image.Rgba[o + 2], image.Rgba[o + 3] ) / 255f;
		}
		return Vector4.Lerp( Vector4.Lerp( Texel( x0, y0 ), Texel( x0 + 1, y0 ), fx ), Vector4.Lerp( Texel( x0, y0 + 1 ), Texel( x0 + 1, y0 + 1 ), fx ), fy );
	}

	enum Blend { Alpha, Additive }

	/// <summary>One cube face being drawn: a perspective rasteriser with 90° of view, clipping in view space.</summary>
	sealed class Target( int size, (Vector3 F, Vector3 U, Vector3 V) axes )
	{
		public readonly float[] Pixels = new float[size * size * 3];

		/// <summary>Adds a target <paramref name="factor"/>× this one's size, each texel the mean of its factor² samples.</summary>
		public void AddDownsampled( Target fine, int factor )
		{
			int fineSize = size * factor;
			float scale = 1f / (factor * factor);
			for ( int y = 0; y < size; y++ )
				for ( int x = 0; x < size; x++ )
				{
					float r = 0, g = 0, b = 0;
					for ( int sy = 0; sy < factor; sy++ )
					{
						int row = ((y * factor + sy) * fineSize + x * factor) * 3;
						for ( int sx = 0; sx < factor; sx++, row += 3 ) { r += fine.Pixels[row]; g += fine.Pixels[row + 1]; b += fine.Pixels[row + 2]; }
					}
					int o = (y * size + x) * 3;
					Pixels[o] += r * scale; Pixels[o + 1] += g * scale; Pixels[o + 2] += b * scale;
				}
		}

		public void Clear( Vector3 color )
		{
			for ( int i = 0; i < size * size; i++ ) { Pixels[i * 3] = color.X; Pixels[i * 3 + 1] = color.Y; Pixels[i * 3 + 2] = color.Z; }
		}

		// A clip-space vertex: (u·w, v·w, w) plus its attributes
		struct ClipVertex { public float X, Y, W; public Vector4 Color; public Vector2 Uv; }

		public void Draw( Vector3[] positions, int[] indices, Func<int, (Vector4 Color, Vector2 Uv)> attributes, Func<Vector4, Vector2, Vector4> shade, Blend blend )
		{
			Span<ClipVertex> polygon = stackalloc ClipVertex[16];
			Span<ClipVertex> scratch = stackalloc ClipVertex[16];
			for ( int t = 0; t + 2 < indices.Length; t += 3 )
			{
				int count = 3;
				for ( int k = 0; k < 3; k++ )
				{
					int i = indices[t + k];
					var p = positions[i];
					var (color, uv) = attributes( i );
					polygon[k] = new ClipVertex { X = Vector3.Dot( p, axes.U ), Y = Vector3.Dot( p, axes.V ), W = Vector3.Dot( p, axes.F ), Color = color, Uv = uv };
				}

				// Clip against w > near and the four sides, a little outside the face so edges meet
				count = Clip( polygon, count, scratch, v => v.W - 1e-3f );
				count = Clip( scratch, count, polygon, v => v.W * 1.01f - v.X );
				count = Clip( polygon, count, scratch, v => v.W * 1.01f + v.X );
				count = Clip( scratch, count, polygon, v => v.W * 1.01f - v.Y );
				count = Clip( polygon, count, scratch, v => v.W * 1.01f + v.Y );
				for ( int k = 1; k + 1 < count; k++ )
					Raster( scratch[0], scratch[k], scratch[k + 1], shade, blend );
			}
		}

		static int Clip( Span<ClipVertex> input, int count, Span<ClipVertex> output, Func<ClipVertex, float> distance )
		{
			int n = 0;
			for ( int i = 0; i < count; i++ )
			{
				var a = input[i];
				var b = input[(i + 1) % count];
				float da = distance( a ), db = distance( b );
				if ( da >= 0 ) output[n++] = a;
				if ( (da >= 0) != (db >= 0) && n < output.Length )
				{
					float s = da / (da - db);
					output[n++] = new ClipVertex
					{
						X = a.X + (b.X - a.X) * s, Y = a.Y + (b.Y - a.Y) * s, W = a.W + (b.W - a.W) * s,
						Color = Vector4.Lerp( a.Color, b.Color, s ), Uv = Vector2.Lerp( a.Uv, b.Uv, s ),
					};
				}
			}
			return n;
		}

		void Raster( ClipVertex a, ClipVertex b, ClipVertex c, Func<Vector4, Vector2, Vector4> shade, Blend blend )
		{
			// Screen positions in pixels
			float ax = (a.X / a.W * 0.5f + 0.5f) * size, ay = (a.Y / a.W * 0.5f + 0.5f) * size;
			float bx = (b.X / b.W * 0.5f + 0.5f) * size, by = (b.Y / b.W * 0.5f + 0.5f) * size;
			float cx = (c.X / c.W * 0.5f + 0.5f) * size, cy = (c.Y / c.W * 0.5f + 0.5f) * size;
			float area = (bx - ax) * (cy - ay) - (by - ay) * (cx - ax);
			if ( MathF.Abs( area ) < 1e-12f ) return;

			int minX = Math.Max( 0, (int)MathF.Floor( MathF.Min( ax, MathF.Min( bx, cx ) ) ) );
			int maxX = Math.Min( size - 1, (int)MathF.Ceiling( MathF.Max( ax, MathF.Max( bx, cx ) ) ) );
			int minY = Math.Max( 0, (int)MathF.Floor( MathF.Min( ay, MathF.Min( by, cy ) ) ) );
			int maxY = Math.Min( size - 1, (int)MathF.Ceiling( MathF.Max( ay, MathF.Max( by, cy ) ) ) );
			float ia = 1 / a.W, ib = 1 / b.W, ic = 1 / c.W;

			for ( int y = minY; y <= maxY; y++ )
			for ( int x = minX; x <= maxX; x++ )
			{
				float px = x + 0.5f, py = y + 0.5f;
				float w0 = ((bx - px) * (cy - py) - (by - py) * (cx - px)) / area;
				float w1 = ((cx - px) * (ay - py) - (cy - py) * (ax - px)) / area;
				float w2 = 1 - w0 - w1;
				if ( w0 < 0 || w1 < 0 || w2 < 0 ) continue;

				// Perspective-correct attributes
				float p0 = w0 * ia, p1 = w1 * ib, p2 = w2 * ic, sum = p0 + p1 + p2;
				p0 /= sum; p1 /= sum; p2 /= sum;
				var color = a.Color * p0 + b.Color * p1 + c.Color * p2;
				var uv = a.Uv * p0 + b.Uv * p1 + c.Uv * p2;
				var src = shade( color, uv );
				float alpha = Math.Clamp( src.W, 0, 1 );

				int o = (y * size + x) * 3;
				if ( blend == Blend.Alpha )
				{
					Pixels[o] += (src.X - Pixels[o]) * alpha;
					Pixels[o + 1] += (src.Y - Pixels[o + 1]) * alpha;
					Pixels[o + 2] += (src.Z - Pixels[o + 2]) * alpha;
				}
				else
				{
					Pixels[o] += src.X * alpha; Pixels[o + 1] += src.Y * alpha; Pixels[o + 2] += src.Z * alpha;
				}
			}
		}
	}
}

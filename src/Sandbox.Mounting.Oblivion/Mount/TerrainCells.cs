using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Oblivion.Formats.World;
using Sandbox;

namespace Sandbox.Mounting.Oblivion;

/// <summary>Conversion from Oblivion game units to s&amp;box units (inches).</summary>
public static class OblivionUnits
{
	/// <summary>
	/// s&amp;box inches per Oblivion unit. Bethesda's unit is ~1.428 cm (70 per metre), and an Oblivion human is ~128 units
	/// tall, so 72 / 128 makes the s&amp;box player the size of an Oblivion character. A 4096-unit cell becomes 2304 inches.
	/// </summary>
	public const float Scale = 0.5625f;

	public static Vector3 ToSbox( System.Numerics.Vector3 v ) => new( v.X * Scale, v.Y * Scale, v.Z * Scale );

	/// <summary>The s&amp;box position of a cell's south-west corner.</summary>
	public static Vector3 CellOrigin( int x, int y ) => new( x * CellEntry.Size * Scale, y * CellEntry.Size * Scale, 0 );

	/// <summary>The cell containing an s&amp;box position.</summary>
	public static (int X, int Y) CellAt( Vector3 position ) => WorldCells.CellAt( position.x / Scale, position.y / Scale );
}

/// <summary>A terrain vertex, as Assets/shaders/oblivion/terrain.shader reads it.</summary>
[StructLayout( LayoutKind.Sequential )]
struct TerrainVertex
{
	[VertexLayout.Position] public Vector3 Position;
	[VertexLayout.Normal] public Vector3 Normal;
	[VertexLayout.TexCoord( 0 )] public Vector2 TexCoord;
	[VertexLayout.TexCoord( 1 )] public Vector4 Weights0; // opacity of alpha layers 1-4
	[VertexLayout.TexCoord( 2 )] public Vector4 Weights1; // and 5-8
	[VertexLayout.Color] public Color32 Color;            // VCLR
}

/// <summary>A cell's terrain prepared off the main thread: vertices per quadrant, texture paths, collision triangles.</summary>
sealed class PreparedCell
{
	public int X, Y;
	public TerrainVertex[][] QuadrantVertices;
	public string[][] QuadrantTextures;   // per quadrant: base texture, then alpha layers
	public float? WaterHeight;            // s&box units, for water above sea level (the sea is one ocean, see the scene loader)
	public uint WaterType;                // the WATR FormID: the cell's own (XCWT), else the worldspace's
	public float LowestGround;            // s&box units, cell-local
	public Vector3[] CollisionPositions;
	public int[] CollisionIndices;
	public BBox Bounds;
}

/// <summary>Builds terrain cells: <see cref="Prepare"/> on any thread, <see cref="Spawn"/> on the main thread.</summary>
static class TerrainCells
{
	/// <summary>Tag on every terrain cell object. Cells are named <c>cell X,Y</c>; tags and names survive the scene file, mount components don't.</summary>
	public const string CellTag = "oblivion_cell";

	public static string CellName( int x, int y ) => $"cell {x},{y}";

	/// <summary>
	/// Tag on every Oblivion water body. A material made in code doesn't survive the scene file, so water built into the
	/// scene is named <c>sea|water WATRFormID</c> and the streamer gives it its material again at run time.
	/// </summary>
	public const string WaterTag = "oblivion_water";
	public const string SkyTag = "oblivion_sky";

	public static string WaterName( string kind, uint waterType ) => $"{kind} {waterType:X8}";

	public static bool TryParseWaterName( string name, out uint waterType )
	{
		waterType = 0;
		var space = name?.LastIndexOf( ' ' ) ?? -1;
		return space > 0 && uint.TryParse( name[(space + 1)..], System.Globalization.NumberStyles.HexNumber, null, out waterType );
	}

	public static bool TryParseCellName( string name, out int x, out int y )
	{
		x = y = 0;
		if ( name is null || !name.StartsWith( "cell ", StringComparison.Ordinal ) ) return false;
		var parts = name[5..].Split( ',' );
		return parts.Length == 2 && int.TryParse( parts[0], out x ) && int.TryParse( parts[1], out y );
	}

	static readonly int[] CollisionIndices = BuildGridIndices();

	static int[] BuildGridIndices()
	{
		// The whole 33×33 grid with the engine's alternating diagonals, for one collision mesh per cell.
		var indices = new List<int>( 32 * 32 * 6 );
		for ( int q = 0; q < 4; q++ )
			foreach ( var k in TerrainMesh.QuadrantIndices )
				indices.Add( LandData.PackedIndex( q, k ) );
		return indices.ToArray();
	}

	public static PreparedCell Prepare( OblivionMount mount, CellEntry cell, uint worldWaterType, System.Threading.CancellationToken token = default )
	{
		var land = mount.ReadLand( cell );
		if ( land is null )
			return null;

		var quadrants = TerrainMesh.Build( land );
		var prepared = new PreparedCell
		{
			X = cell.X,
			Y = cell.Y,
			QuadrantVertices = new TerrainVertex[4][],
			QuadrantTextures = new string[4][],
		};

		for ( int q = 0; q < 4; q++ )
		{
			token.ThrowIfCancellationRequested();
			var source = quadrants[q];
			var vertices = new TerrainVertex[source.Positions.Length];
			for ( int i = 0; i < vertices.Length; i++ )
			{
				var n = source.Normals[i];
				var c = source.Colors[i];
				var w = source.LayerOpacity.AsSpan( i * TerrainMesh.MaxAlphaLayers, TerrainMesh.MaxAlphaLayers );
				vertices[i] = new TerrainVertex
				{
					Position = OblivionUnits.ToSbox( source.Positions[i] ),
					Normal = new Vector3( n.X, n.Y, n.Z ),
					TexCoord = new Vector2( source.TexCoords[i].X, source.TexCoords[i].Y ),
					Weights0 = new Vector4( w[0], w[1], w[2], w[3] ),
					Weights1 = new Vector4( w[4], w[5], w[6], w[7] ),
					Color = new Color32( (byte)c, (byte)(c >> 8), (byte)(c >> 16), 255 ),
				};
			}
			prepared.QuadrantVertices[q] = vertices;
			prepared.QuadrantTextures[q] = source.Textures.Select( mount.LandTexturePath ).ToArray();
			foreach ( var path in prepared.QuadrantTextures[q] )
				mount.PrefetchDds( path ); // decode now, off the main thread
		}

		if ( cell.EffectiveWaterHeight is { } water && water != 0 )
		{
			prepared.WaterHeight = water * OblivionUnits.Scale;
			prepared.WaterType = cell.WaterTypeFormId != 0 ? cell.WaterTypeFormId : worldWaterType;
		}

		var positions = new Vector3[LandData.VertexCount];
		for ( int i = 0; i < positions.Length; i++ )
		{
			int y = i / LandData.Side, x = i % LandData.Side;
			positions[i] = new Vector3( x * LandData.Spacing, y * LandData.Spacing, land.Heights?[i] ?? 0f ) * OblivionUnits.Scale;
		}
		prepared.CollisionPositions = positions;
		prepared.CollisionIndices = CollisionIndices;
		prepared.Bounds = BBox.FromPoints( positions );
		prepared.LowestGround = prepared.Bounds.Mins.z;
		return prepared;
	}

	public static GameObject Spawn( OblivionMount mount, PreparedCell cell, GameObject parent )
	{
		var builder = Model.Builder.WithName( $"oblivion/terrain/cell_{cell.X}_{cell.Y}.vmdl" );
		for ( int q = 0; q < 4; q++ )
		{
			var mesh = new Mesh( mount.GetTerrainMaterial( cell.QuadrantTextures[q] ) );
			mesh.CreateVertexBuffer( cell.QuadrantVertices[q].Length, cell.QuadrantVertices[q] );
			mesh.CreateIndexBuffer( TerrainMesh.QuadrantIndices.Length, TerrainMesh.QuadrantIndices );
			mesh.Bounds = BBox.FromPoints( cell.QuadrantVertices[q].Select( v => v.Position ) );
			builder.AddMesh( mesh );
		}
		builder.AddCollisionMesh( cell.CollisionPositions, cell.CollisionIndices );
		var model = builder.Create();

		var go = new GameObject( parent, true, CellName( cell.X, cell.Y ) );
		go.WorldPosition = OblivionUnits.CellOrigin( cell.X, cell.Y );
		go.Tags.Add( "world", CellTag );

		go.AddComponent<ModelRenderer>().Model = model;
		var collider = go.AddComponent<ModelCollider>();
		collider.Model = model;
		collider.Static = true;

		if ( cell.WaterHeight is { } height )
			AddWater( mount, go, height, cell.LowestGround, cell.WaterType );
		return go;
	}

	/// <summary>Size of a cell in s&amp;box units.</summary>
	public const float CellSize = CellEntry.Size * OblivionUnits.Scale;

	/// <summary>A cell's own water (a lake above sea level): a finite water body covering the cell at its water height.</summary>
	static void AddWater( OblivionMount mount, GameObject cell, float height, float lowestGround, uint waterType )
	{
		var go = new GameObject( cell, true, WaterName( "water", waterType ) );
		go.Tags.Add( WaterTag );
		go.LocalPosition = new Vector3( CellSize / 2, CellSize / 2, height );
		var water = go.AddComponent<WaterBody>();
		water.Ocean = false;
		water.Size = new Vector2( CellSize, CellSize );
		water.Depth = MathF.Max( 64, height - lowestGround );
		water.Reflections = WaterBody.ReflectionType.ScreenSpace; // planar reflections for every lake cell would cost a view each
		mount.ApplyWaterType( water, waterType );
	}
}

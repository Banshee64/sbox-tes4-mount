using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Oblivion.Formats.Nif;
using Oblivion.Formats.World;
using Sandbox;

namespace Sandbox.Mounting.Oblivion;

/// <summary>A distant land vertex, as Assets/shaders/oblivion/distant_land.shader reads it.</summary>
[StructLayout( LayoutKind.Sequential )]
struct DistantLandVertex
{
	[VertexLayout.Position] public Vector3 Position;
	[VertexLayout.TexCoord( 0 )] public Vector2 TexCoord;
}

/// <summary>
/// A worldspace's distant land: its 32×32-cell terrain LOD blocks, shown the way TESTerrainLODManager shows them. Each block
/// sits at its south-west cell with no vertical offset; a block is drawn when the focus is within
/// max(fLODQuadMinLoadDistance, uGridDistantCount × cell × √2) of it; and where cells are loaded the block isn't drawn, the
/// loaded rectangle (shrunk by 15 units) cut out per pixel as the game's LODLANDCLIP shaders do.
/// </summary>
internal sealed class DistantLand
{
	public const string Shader = "shaders/oblivion/distant_land.shader";
	public const string Tag = "oblivion_lod";

	/// <summary>fLODQuadMinLoadDistance and uGridDistantCount's defaults.</summary>
	public const float MinLoadDistance = 65536, GridDistantCount = 25;
	public static readonly float LoadDistance = MathF.Max( MinLoadDistance, GridDistantCount * CellEntry.Size * MathF.Sqrt( 2 ) );
	/// <summary>The game shrinks the clip rectangle by this many units, so the LOD land meets the real land.</summary>
	public const float ClipInset = 15;

	sealed class Block
	{
		public DistantLandBlock Info;
		public Task<DistantLandVertex[]> Vertices;
		public int[] Indices;
		public GameObject Object;
		public Material Material;
		public bool Failed;
	}

	readonly OblivionMount _mount;
	readonly GameObject _parent;
	readonly List<Block> _blocks;
	Vector4 _clip = new( float.NaN, 0, 0, 0 );

	public DistantLand( OblivionMount mount, uint worldFormId, GameObject parent )
	{
		_mount = mount;
		_parent = parent;
		_blocks = DistantLandBlock.Find( mount.Archives, worldFormId ).Select( info => new Block { Info = info } ).ToList();
		foreach ( var block in _blocks )
		{
			block.Vertices = mount.RunWorker( _ =>
			{
				// the block's maps decoded here, so its spawn only uploads them
				mount.PrefetchDds( block.Info.ColorPath );
				mount.PrefetchDds( block.Info.NormalPath );
				var mesh = DistantLandMesh.Read( NifFile.Read( mount.Archives.Read( block.Info.MeshPath ) ) );
				block.Indices = mesh.Indices;
				var vertices = new DistantLandVertex[mesh.Positions.Length];
				for ( int i = 0; i < vertices.Length; i++ )
					vertices[i] = new DistantLandVertex { Position = OblivionUnits.ToSbox( mesh.Positions[i] ), TexCoord = new Vector2( mesh.Uvs[i].X, mesh.Uvs[i].Y ) };
				return vertices;
			} );
		}
		OblivionLog.Info( $"{_blocks.Count} distant land blocks, shown within {LoadDistance:0} units" );
	}

	public int Count => _blocks.Count;
	public int Spawned => _blocks.Count( b => b.Object.IsValid() );
	/// <summary>Whether every block is spawned or has failed.</summary>
	public bool Settled => _blocks.TrueForAll( b => b.Failed || b.Object.IsValid() );

	/// <summary>
	/// Per frame: spawns finished blocks (one a frame), shows the ones in range of any focus point, and cuts out the loaded
	/// rectangle (game units: min x, min y, max x, max y; empty for none).
	/// </summary>
	public void Update( IReadOnlyList<Vector3> focus, Vector4 clipGame )
	{
		Block block = null;
		foreach ( var b in _blocks )
			if ( b.Object is null && !b.Failed && b.Vertices.IsCompleted ) { block = b; break; }
		if ( block is not null )
			Spawn( block );

		var clip = new Vector4( clipGame.x * OblivionUnits.Scale, clipGame.y * OblivionUnits.Scale, clipGame.z * OblivionUnits.Scale, clipGame.w * OblivionUnits.Scale );
		bool clipChanged = clip != _clip;
		_clip = clip;
		foreach ( var b in _blocks )
		{
			if ( !b.Object.IsValid() ) continue;
			bool shown = false;
			for ( int i = 0; i < focus.Count && !shown; i++ ) shown = InRange( b.Info, focus[i] );
			if ( b.Object.Enabled != shown ) b.Object.Enabled = shown;
			if ( clipChanged || block == b )
				b.Material.Set( "ClipRect", _clip );
		}
	}

	/// <summary>For oblivion_pos: the blocks spawned, shown and failed.</summary>
	public string Describe() =>
		$"distant land: {_blocks.Count( b => b.Object.IsValid() )}/{_blocks.Count} blocks spawned, {_blocks.Count( b => b.Object.IsValid() && b.Object.Enabled )} shown, {_blocks.Count( b => b.Failed )} failed";

	static bool InRange( DistantLandBlock block, Vector3 point )
	{
		float x = point.x / OblivionUnits.Scale, y = point.y / OblivionUnits.Scale;
		float x0 = block.X * CellEntry.Size, y0 = block.Y * CellEntry.Size, x1 = x0 + block.Size * CellEntry.Size, y1 = y0 + block.Size * CellEntry.Size;
		float dx = MathF.Max( 0, MathF.Max( x0 - x, x - x1 ) ), dy = MathF.Max( 0, MathF.Max( y0 - y, y - y1 ) );
		return dx * dx + dy * dy <= LoadDistance * LoadDistance;
	}

	void Spawn( Block block )
	{
		if ( !block.Vertices.IsCompletedSuccessfully )
		{
			block.Failed = true;
			if ( block.Vertices.Exception is { } e ) OblivionLog.Error( $"distant land {block.Info.Stem} failed", e );
			return;
		}

		var material = Material.Create( $"oblivion_lod_{block.Info.Stem}", Shader, true );
		material.Set( "g_tColor", _mount.GetTexture( block.Info.ColorPath ) );
		material.Set( "g_tNormal", _mount.GetTexture( block.Info.NormalPath ) );
		material.Set( "ClipRect", _clip );
		block.Material = material;

		var vertices = block.Vertices.Result;
		var mesh = new Mesh( material );
		mesh.CreateVertexBuffer( vertices.Length, vertices );
		mesh.CreateIndexBuffer( block.Indices.Length, block.Indices );
		var model = Model.Builder.WithName( $"oblivion/lod/{block.Info.Stem}.vmdl" ).AddMesh( mesh ).Create();

		var go = new GameObject( _parent, true, $"lod {block.Info.Stem}" );
		go.Flags |= GameObjectFlags.NotSaved | GameObjectFlags.NotNetworked;
		go.Tags.Add( Tag );
		var renderer = go.AddComponent<ModelRenderer>();
		renderer.Model = model;
		renderer.RenderType = ModelRenderer.ShadowRenderType.Off; // the game's flags: no projected shadow
		block.Object = go;
	}

	public void Destroy()
	{
		foreach ( var block in _blocks )
			block.Object?.Destroy();
	}
}

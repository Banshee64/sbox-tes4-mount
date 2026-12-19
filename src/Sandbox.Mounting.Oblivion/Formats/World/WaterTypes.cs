using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using Oblivion.Formats.Plugin;

namespace Oblivion.Formats.World;

/// <summary>
/// A WATR record: how a body of water looks. The fields follow TESWaterForm and its WaterShaderData (DATA), and the
/// defaults are WaterShaderData::Initialize's for records that leave DATA out or short.
/// </summary>
public sealed record WaterType( uint FormId, string EditorId )
{
	/// <summary>TNAM: the surface texture, relative to <c>textures/</c> (the water shader's detail map).</summary>
	public string Texture { get; init; }

	/// <summary>ANAM: opacity, 0-100.</summary>
	public byte Opacity { get; init; } = 75;

	/// <summary>FNAM: 0x01 causes damage, 0x02 reflective.</summary>
	public byte Flags { get; init; }

	public float WindVelocity { get; init; } = 0.1f;
	public float WindDirection { get; init; } = 90f;
	public float WaveAmplitude { get; init; } = 0.5f;
	public float WaveFrequency { get; init; } = 1f;
	public float SunPower { get; init; } = 50f;
	public float ReflectionAmount { get; init; } = 0.5f;
	public float FresnelAmount { get; init; } = 0.025f;
	public float ScrollSpeedX { get; init; }
	public float ScrollSpeedY { get; init; }
	public float FogDistanceNear { get; init; } = 27852.8f;
	public float FogDistanceFar { get; init; } = 163840f;

	/// <summary>Colours as 0x00BBGGRR, as stored.</summary>
	public uint ShallowColor { get; init; } = 0x00808000;
	public uint DeepColor { get; init; } = 0x00190000;
	public uint ReflectionColor { get; init; } = 0x00FFFFFF;

	/// <summary>How much the surface texture shows, 0-100 (cBlend).</summary>
	public byte TextureBlend { get; init; } = 50;

	/// <summary>GNAM: the water types used by day, by night and underwater (0 for none).</summary>
	public uint[] WeatherControl { get; init; } = new uint[3];

	/// <summary>The archive path of <see cref="Texture"/>, e.g. <c>textures/water/water00.dds</c>, or null.</summary>
	public string TexturePath => string.IsNullOrEmpty( Texture ) ? null : "textures/" + Texture.Replace( '\\', '/' ).ToLowerInvariant();

	/// <summary>
	/// Game units between repeats of the surface texture: the water quad covers a 4096-unit cell with its UVs repeating
	/// int( fSurfaceTileSize 2048 / ( 128 × fTileTextureDivisor 4.75 ) ) = 3 times (TESWater::CreateWaterGeometry).
	/// </summary>
	public const float SurfaceTileSize = CellEntry.Size / 3;

	/// <summary>FNAM 0x02: the game draws a reflection map for it (TESWaterForm::GetReflective).</summary>
	public bool IsReflective => (Flags & 0x02) != 0;

	public float OpacityFraction => Opacity / 100f;
	public float TextureBlendFraction => TextureBlend / 100f;

	public static (float R, float G, float B) ToRgb( uint color ) => ((color & 0xFF) / 255f, ((color >> 8) & 0xFF) / 255f, ((color >> 16) & 0xFF) / 255f);

	public static WaterType Read( PluginRecord record )
	{
		var water = new WaterType( record.FormId, record.EditorId );
		foreach ( var sub in record.Subrecords )
		{
			var data = sub.Data;
			var span = data.Span;
			if ( sub.Type == FourCC.TNAM ) water = water with { Texture = sub.AsString() };
			else if ( sub.Type == FourCC.ANAM && span.Length >= 1 ) water = water with { Opacity = span[0] };
			else if ( sub.Type == FourCC.FNAM && span.Length >= 1 ) water = water with { Flags = span[0] };
			else if ( sub.Type == FourCC.GNAM && span.Length >= 12 )
				water = water with { WeatherControl = [U32( data, 0 ), U32( data, 4 ), U32( data, 8 )] };
			else if ( sub.Type == FourCC.DATA && span.Length >= 0x39 )
			{
				float F( int offset ) => BinaryPrimitives.ReadSingleLittleEndian( data.Span[offset..] );
				uint U( int offset ) => U32( data, offset );
				water = water with
				{
					WindVelocity = F( 0x00 ), WindDirection = F( 0x04 ), WaveAmplitude = F( 0x08 ), WaveFrequency = F( 0x0C ),
					SunPower = F( 0x10 ), ReflectionAmount = F( 0x14 ), FresnelAmount = F( 0x18 ),
					ScrollSpeedX = F( 0x1C ), ScrollSpeedY = F( 0x20 ), FogDistanceNear = F( 0x24 ), FogDistanceFar = F( 0x28 ),
					ShallowColor = U( 0x2C ), DeepColor = U( 0x30 ), ReflectionColor = U( 0x34 ), TextureBlend = span[0x38],
				};
			}
		}
		return water;
	}

	static uint U32( ReadOnlyMemory<byte> data, int offset ) => BinaryPrimitives.ReadUInt32LittleEndian( data.Span[offset..] );

	public static IReadOnlyDictionary<uint, WaterType> ReadAll( PluginFile plugin )
	{
		var result = new Dictionary<uint, WaterType>();
		if ( plugin.FindTopGroup( FourCC.WATR ) is not { } top )
			return result;
		foreach ( var entry in plugin.Children( top ) )
		{
			if ( entry.IsGroup || entry.Record.Type != FourCC.WATR )
				continue;
			var water = Read( plugin.ReadRecord( entry.Offset ) );
			result[water.FormId] = water;
		}
		return result;
	}
}

using System;
using System.Buffers.Binary;
using System.Text;

namespace Oblivion.Formats.Plugin;

/// <summary>Four-character record / subrecord codes, stored little-endian as in the file.</summary>
public static class FourCC
{
	public static uint Of( string code )
	{
		if ( code.Length != 4 )
			throw new ArgumentException( $"'{code}' is not a four-character code", nameof( code ) );
		Span<byte> bytes = stackalloc byte[4];
		Encoding.ASCII.GetBytes( code, bytes );
		return BinaryPrimitives.ReadUInt32LittleEndian( bytes );
	}

	public static string ToString( uint code )
	{
		Span<byte> bytes = stackalloc byte[4];
		BinaryPrimitives.WriteUInt32LittleEndian( bytes, code );
		return Encoding.ASCII.GetString( bytes );
	}

	public static readonly uint GRUP = Of( "GRUP" );
	public static readonly uint TES4 = Of( "TES4" );
	public static readonly uint HEDR = Of( "HEDR" );
	public static readonly uint MAST = Of( "MAST" );
	public static readonly uint XXXX = Of( "XXXX" );
	public static readonly uint EDID = Of( "EDID" );
	public static readonly uint FULL = Of( "FULL" );
	public static readonly uint DATA = Of( "DATA" );
	public static readonly uint ICON = Of( "ICON" );
	public static readonly uint WRLD = Of( "WRLD" );
	public static readonly uint WNAM = Of( "WNAM" );
	public static readonly uint NAM0 = Of( "NAM0" );
	public static readonly uint NAM9 = Of( "NAM9" );
	public static readonly uint CELL = Of( "CELL" );
	public static readonly uint XCLC = Of( "XCLC" );
	public static readonly uint XCLW = Of( "XCLW" );
	public static readonly uint LAND = Of( "LAND" );
	public static readonly uint VNML = Of( "VNML" );
	public static readonly uint VHGT = Of( "VHGT" );
	public static readonly uint VCLR = Of( "VCLR" );
	public static readonly uint BTXT = Of( "BTXT" );
	public static readonly uint ATXT = Of( "ATXT" );
	public static readonly uint VTXT = Of( "VTXT" );
	public static readonly uint LTEX = Of( "LTEX" );
	public static readonly uint WATR = Of( "WATR" );
	public static readonly uint TNAM = Of( "TNAM" );
	public static readonly uint ANAM = Of( "ANAM" );
	public static readonly uint FNAM = Of( "FNAM" );
	public static readonly uint GNAM = Of( "GNAM" );
	public static readonly uint NAM2 = Of( "NAM2" );
	public static readonly uint XCWT = Of( "XCWT" );
	public static readonly uint REFR = Of( "REFR" );
	public static readonly uint NAME = Of( "NAME" );
	public static readonly uint WTHR = Of( "WTHR" );
	public static readonly uint CLMT = Of( "CLMT" );
	public static readonly uint REGN = Of( "REGN" );
	public static readonly uint WLST = Of( "WLST" );
	public static readonly uint CNAM = Of( "CNAM" );
	public static readonly uint DNAM = Of( "DNAM" );
	public static readonly uint HNAM = Of( "HNAM" );
	public static readonly uint MODL = Of( "MODL" );
	public static readonly uint RDAT = Of( "RDAT" );
	public static readonly uint RDWT = Of( "RDWT" );
	public static readonly uint RPLI = Of( "RPLI" );
	public static readonly uint RPLD = Of( "RPLD" );
}

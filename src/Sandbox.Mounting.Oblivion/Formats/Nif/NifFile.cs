using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Oblivion.Formats.Nif;

// s&box declares these in the global namespace, which would win over System.Numerics; pin them here.
using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;
using Quaternion = System.Numerics.Quaternion;

/// <summary>
/// A Gamebryo NIF as Oblivion ships them: 20.0.0.4 / 20.0.0.5 (user version 11) and the older 10.1.0.101 / 10.1.0.106 / 10.2.0.0 (user
/// version 10). Files of these versions don't store block sizes, so every block before the last one wanted must be
/// understood: this reader knows nodes, triangle strips and shapes, the common properties and extra data, and the Havok
/// collision blocks Oblivion's world models use. At the first block it doesn't know (animation, particles) it stops and
/// keeps what it has; <see cref="Complete"/> says whether it read them all. Layouts follow niftools' nif.xml.
/// </summary>
public sealed class NifFile
{
	public uint Version { get; private init; }
	public uint UserVersion { get; private init; }
	public IReadOnlyList<NifBlock> Blocks { get; private init; }
	/// <summary>Every block was read (else reading stopped at <see cref="StoppedAt"/>).</summary>
	public bool Complete => StoppedAt is null;
	/// <summary>The type of the block reading stopped at, if it did.</summary>
	public string StoppedAt { get; private init; }
	public int BlockCount { get; private init; }

	public IEnumerable<NifGeometry> Geometry
	{
		get
		{
			foreach ( var block in Blocks )
				if ( block is NifGeometry geometry )
					yield return geometry;
		}
	}

	public T Get<T>( int index ) where T : NifBlock => index >= 0 && index < Blocks.Count ? Blocks[index] as T : null;

	/// <summary>The root's "Prn" string extra data: the skeleton node a rigid actor part attaches under (BipedAnim::AttachToParent).</summary>
	public string ParentBone
	{
		get
		{
			var children = new HashSet<int>();
			foreach ( var b in Blocks ) if ( b is NifNode n ) foreach ( int c in n.Children ) children.Add( c );
			foreach ( var b in Blocks )
			{
				if ( b is not NifAVObject root || children.Contains( b.Index ) ) continue;
				foreach ( int e in root.ExtraData )
					if ( Get<NifExtraData>( e ) is { Name: "Prn" or "PRN" or "prn" } prn && !string.IsNullOrEmpty( prn.Value ) )
						return prn.Value;
				return null;
			}
			return null;
		}
	}

	public static NifFile Read( ReadOnlySpan<byte> bytes ) => Read( bytes.ToArray() );

	/// <summary>Reads a NIF from an array, without copying it (the array must not change while the file is read).</summary>
	public static NifFile Read( byte[] bytes )
	{
		try { return ReadFile( new Reader( bytes ) ); }
		catch ( Exception e ) when ( e is ArgumentOutOfRangeException or OverflowException or IndexOutOfRangeException )
		{
			throw new InvalidDataException( $"NIF header misread: {e.Message}", e );
		}
	}

	static NifFile ReadFile( Reader r )
	{
		int newline = Array.IndexOf( r.Bytes, (byte)'\n' );
		var headerText = newline < 0 ? "" : Encoding.ASCII.GetString( r.Bytes, 0, newline );
		if ( !headerText.StartsWith( "Gamebryo File Format" ) && !headerText.StartsWith( "NetImmerse File Format, Version 10.0.1" ) )
			throw new InvalidDataException( "not a Gamebryo NIF" );
		r.Position = newline + 1;
		uint version = r.U32();
		if ( version is not (0x14000004 or 0x14000005 or 0x0A020000 or 0x0A01006A or 0x0A010065 or 0x0A000100 or 0x0A000102) )
			throw new NotSupportedException( $"NIF version {version:X8}" );
		r.Version = version;
		if ( version >= 0x14000003 ) r.U8(); // endian
		uint userVersion = version >= 0x0A000108 ? r.U32() : 0;
		int blockCount = r.Count( 2 ); // each has a type index
		if ( userVersion >= 10 || version == 0x0A000102 ) // Bethesda's header (10.0.1.2 has it without a user version)
		{
			r.BsVersion = r.U32(); // user version 2: the Bethesda stream version
			r.ShortString(); r.ShortString(); r.ShortString(); // creator, export info
		}

		var typeNames = new string[r.Check( r.U16(), 4 )];
		for ( int i = 0; i < typeNames.Length; i++ )
			typeNames[i] = r.String();
		var typeIndex = new ushort[blockCount];
		for ( int i = 0; i < blockCount; i++ )
			if ( (typeIndex[i] = r.U16()) >= typeNames.Length )
				throw new InvalidDataException( $"block {i} has type {typeIndex[i]} of {typeNames.Length}" );
		r.SkipArray( 4 ); // groups

		var blocks = new List<NifBlock>( blockCount );
		string stopped = null;
		for ( int i = 0; i < blockCount; i++ )
		{
			string type = typeNames[typeIndex[i]];
			if ( version < 0x0A020000 ) r.U32(); // 10.1.0.x: a zero before each block
			NifBlock block;
			int at = r.Position;
			try { block = ReadBlock( r, type ); }
			catch ( Exception e ) when ( version < 0x0A010000 && IsMisread( e ) )
			{
				// NetImmerse 10.0.1 files: blocks this reader doesn't know the old layout of (Havok) end the read; what came before stands
				stopped = $"{type} (misread at 0x{at:X}: {e.Message})";
				break;
			}
			catch ( Exception e ) when ( IsMisread( e ) )
			{
				throw new InvalidDataException( $"block {i} ({type}, at 0x{at:X}, previous {(i > 0 ? typeNames[typeIndex[i - 1]] : "none")}) misread: {e.Message}", e );
			}
			if ( block is null ) { stopped = type; break; }
			block.Index = i;
			blocks.Add( block );
		}
		return new NifFile { Version = version, UserVersion = userVersion, Blocks = blocks, StoppedAt = stopped, BlockCount = blockCount };
	}

	/// <summary>The exceptions a block read past its data, or with a count its bytes can't hold, ends in.</summary>
	static bool IsMisread( Exception e ) => e is ArgumentOutOfRangeException or OverflowException or IndexOutOfRangeException or InvalidDataException;

	static NifBlock ReadBlock( Reader r, string type )
	{
		switch ( type )
		{
			case "NiNode":
			case "NiBillboardNode":
			case "BSFadeNode":
			{
				var node = new NifNode { Type = type };
				ReadAVObject( r, node );
				node.Children = r.Refs();
				r.Refs(); // effects
				if ( type == "NiBillboardNode" ) node.BillboardMode = r.Version >= 0x0A010000 ? r.U16() : (node.Flags >> 5) & 3;
				return node;
			}
			case "NiTriStrips":
			case "NiTriShape":
			{
				var geometry = new NifGeometry { Type = type };
				ReadAVObject( r, geometry );
				geometry.DataRef = r.I32();
				geometry.SkinInstanceRef = r.I32();
				if ( r.U8() != 0 ) { r.String(); r.I32(); } // shader
				return geometry;
			}
			case "NiTriStripsData":
			case "NiTriShapeData":
				return ReadGeometryData( r, type );
			case "NiMaterialProperty":
			{
				var material = new NifMaterial { Type = type };
				ReadObjectNet( r, material );
				if ( r.Version <= 0x0A000102 ) r.U16(); // flags
				material.Ambient = r.Vec3(); material.Diffuse = r.Vec3(); material.Specular = r.Vec3(); material.Emissive = r.Vec3();
				material.Glossiness = r.F32(); material.Alpha = r.F32();
				return material;
			}
			case "NiTexturingProperty":
			{
				var texturing = new NifTexturing { Type = type };
				ReadObjectNet( r, texturing );
				if ( r.Version <= 0x0A000102 ) r.U16(); // flags
				texturing.ApplyMode = r.U32();
				int count = r.Count( 1 );
				texturing.Sources = new int[count];
				texturing.Transforms = new NifTextureTransform?[count];
				Array.Fill( texturing.Sources, -1 );
				for ( int slot = 0; slot < count; slot++ )
				{
					if ( r.U8() == 0 ) continue;
					int source = r.I32();
					texturing.Sources[slot] = source;
					uint clamp = r.U32(); r.U32(); // clamp, filter
					uint uvSet = r.U32();
					if ( r.Version <= 0x0A040001 ) r.Skip( 4 ); // PS2 L, K
					if ( r.Version >= 0x0A010000 && r.U8() != 0 )
					{
						var translation = new Vector2( r.F32(), r.F32() );
						var scale = new Vector2( r.F32(), r.F32() );
						float rotation = r.F32();
						uint method = r.U32();
						var center = new Vector2( r.F32(), r.F32() );
						texturing.Transforms[slot] = new NifTextureTransform( translation, scale, rotation, method, center );
					}
					if ( slot == 5 ) r.Skip( 4 + 4 + 16 ); // bump: luma scale, offset, matrix
					if ( slot == 0 ) { texturing.BaseSource = source; texturing.BaseUvSet = (int)uvSet; texturing.BaseClamp = clamp; }
				}
				int shaderTextures = r.Count( 1 );
				for ( int i = 0; i < shaderTextures; i++ )
				{
					if ( r.U8() == 0 ) continue;
					r.I32(); r.U32(); r.U32(); r.U32();
					if ( r.Version <= 0x0A040001 ) r.Skip( 4 );
					if ( r.Version >= 0x0A010000 && r.U8() != 0 ) r.Skip( 8 + 8 + 4 + 4 + 8 );
					r.U32(); // map id
				}
				return texturing;
			}
			case "NiSourceTexture":
			{
				var source = new NifSourceTexture { Type = type };
				ReadObjectNet( r, source );
				if ( r.U8() != 0 ) // external
				{
					source.FileName = r.String();
					if ( r.Version >= 0x0A010000 ) r.I32(); // pixel data (unused)
				}
				else // embedded: the pixel data block holds the image (not drawn); the file name is only where it came from
				{
					bool hasPixels = r.Version > 0x0A000103 || r.U8() != 0; // "use internal", until 10.0.1.3
					if ( r.Version >= 0x0A010000 ) source.OriginalFileName = r.String();
					if ( hasPixels ) source.PixelDataRef = r.I32();
				}
				r.Skip( 12 + 1 ); // pixel layout, mipmaps, alpha; is static
				if ( r.Version >= 0x0A010067 ) r.U8(); // direct render
				return source;
			}
			case "NiAlphaProperty":
			{
				var alpha = new NifAlpha { Type = type };
				ReadObjectNet( r, alpha );
				alpha.Flags = r.U16();
				alpha.Threshold = r.U8();
				return alpha;
			}
			case "NiVertexColorProperty":
			{
				var block = new NifVertexColorProperty { Type = type };
				ReadObjectNet( r, block );
				r.U16();
				block.VertexMode = r.U32(); // 0 ignore, 1 emissive, 2 ambient and diffuse
				block.LightingMode = r.U32();
				return block;
			}
			case "NiZBufferProperty":
			{
				var block = new NifZBuffer { Type = type };
				ReadObjectNet( r, block );
				block.Flags = r.U16(); // bit 0 depth test, bit 1 depth write
				r.U32(); // function
				return block;
			}
			case "NiStencilProperty":
			{
				var block = new NifStencil { Type = type };
				ReadObjectNet( r, block );
				if ( r.Version <= 0x0A000102 ) r.U16(); // flags
				r.U8(); // enabled
				r.U32(); r.U32(); r.U32(); r.U32(); r.U32(); r.U32(); // function, ref, mask, fail, z fail, pass
				block.DrawMode = r.U32(); // 0/1 counter-clockwise faces (the default), 2 clockwise, 3 both
				return block;
			}
			case "NiSpecularProperty":
			case "NiWireframeProperty":
			case "NiDitherProperty":
			case "NiShadeProperty":
			{
				var block = new NifProperty { Type = type };
				ReadObjectNet( r, block );
				r.U16();
				return block;
			}
			case "NiStringExtraData":
			{
				var block = new NifExtraData { Type = type };
				block.Name = r.String();
				block.Value = r.String();
				return block;
			}
			case "BSXFlags":
			case "NiIntegerExtraData":
			{
				var block = new NifExtraData { Type = type };
				block.Name = r.String();
				block.Integer = r.U32();
				return block;
			}
			case "NiBinaryExtraData":
			{
				var block = new NifExtraData { Type = type };
				block.Name = r.String();
				block.Binary = r.Take( r.Count( 1 ) ).ToArray();
				return block;
			}
			case "NiBooleanExtraData":
			{
				var block = new NifExtraData { Type = type };
				block.Name = r.String();
				block.Integer = r.U8();
				return block;
			}
			case "BSBound":
			{
				var block = new NifExtraData { Type = type };
				block.Name = r.String();
				block.Center = new System.Numerics.Vector3( r.F32(), r.F32(), r.F32() );
				block.Extents = new System.Numerics.Vector3( r.F32(), r.F32(), r.F32() ); // half extents
				return block;
			}
			case "NiTextKeyExtraData":
			{
				var block = new NifTextKeys { Type = type };
				block.Name = r.String();
				int keys = r.Count( 8 );
				block.Keys = new (float, string)[keys];
				for ( int i = 0; i < keys; i++ ) block.Keys[i] = (r.F32(), r.String());
				return block;
			}
			case "BSFurnitureMarker":
			{
				var block = new NifExtraData { Type = type };
				block.Name = r.String();
				r.SkipArray( 16 ); // offset, orientation, two position refs
				return block;
			}

			// Havok collision (Oblivion's Havok 550 layouts; world units in Havok units, 1/7 of a game unit)
			case "bhkCollisionObject":
			case "bhkSPCollisionObject":
			case "bhkBlendCollisionObject":
			{
				var block = new NifCollisionObject { Type = type };
				r.I32(); // target
				r.U16(); // flags
				block.Body = r.I32();
				if ( type == "bhkBlendCollisionObject" )
				{
					r.F32(); r.F32(); // heir gain, velocity gain
					if ( r.BsVersion < 9 ) r.Skip( 8 );
				}
				return block;
			}
			case "bhkRigidBody":
			case "bhkRigidBodyT":
			{
				var block = new NifRigidBody { Type = type };
				ReadWorldObject( r, block );
				r.Skip( 4 ); // entity: response, callback delay
				r.Skip( 4 + 4 + 4 + 1 + 1 + 2 + 4 ); // unused, filter copy, unused, response, unused, delay, unused
				block.Translation = r.Vec4();
				block.Rotation = r.Vec4();
				r.Skip( 16 + 16 + 48 + 16 ); // linear, angular velocity; inertia; centre
				block.Mass = r.F32();
				r.Skip( 4 + 4 ); // damping
				block.Friction = r.F32();
				r.Skip( 4 + 4 + 4 + 4 ); // restitution, max velocities, penetration depth
				block.MotionSystem = r.U8();
				r.Skip( 1 + 1 ); // deactivator, solver deactivation
				block.Quality = r.U8();
				r.Skip( 12 ); // unknown
				block.Constraints = r.Refs();
				r.U32(); // body flags
				return block;
			}
			// Animation, particles, skinning, lights and constraints: read past, so the blocks after them are reached
			// (the models are shown at rest). Layouts from nif.xml for Oblivion's versions.
			case "NiControllerManager":
			{
				var block = new NifControllerManager { Type = type };
				ReadTimeController( r, block );
				block.Cumulative = r.U8() != 0;
				block.Sequences = r.Refs();
				block.ObjectPalette = r.I32();
				return block;
			}
			case "NiControllerSequence":
				// before 10.1.0.106 sequences have another layout (text keys first, no weight or cycle type): not read
				return r.Version < 0x0A01006A ? null : ReadControllerSequence( r, type );
			case "NiKeyframeController":
			case "NiTransformController":
			{
				// before interpolators (10.1.0.104): the keyframe data is the controller's own
				var block = new NifKeyframeController { Type = type };
				ReadInterpController( r, block );
				if ( r.Version <= 0x0A010067 ) block.DataRef = r.I32();
				else block.InterpolatorRef = r.I32();
				return block;
			}
			// Before 10.1.0.104 (interpolators) these controllers carry a data ref and older fields of their own; vanilla's
			// files of those versions have none, so they end the read there rather than being misread.
			case "NiAlphaController" or "NiVisController" or "NiMaterialColorController" or "NiTextureTransformController"
				or "NiFlipController" or "NiPSysEmitterCtlr" or "NiPSysModifierActiveCtlr" or "NiPSysGravityStrengthCtlr"
				or "NiPSysEmitterInitialRadiusCtlr" or "NiPSysEmitterSpeedCtlr" or "NiPSysEmitterLifeSpanCtlr"
				or "NiPSysEmitterDeclinationCtlr" or "NiPSysEmitterDeclinationVarCtlr" or "NiPSysEmitterPlanarAngleCtlr"
				or "NiPSysEmitterPlanarAngleVarCtlr" or "NiPSysInitialRotSpeedCtlr" or "NiPSysInitialRotSpeedVarCtlr"
				or "NiPSysInitialRotAngleCtlr" or "NiPSysInitialRotAngleVarCtlr" when r.Version < 0x0A010068:
				return null;
			case "NiAlphaController":
			case "NiVisController":
			{
				var block = new NifInterpController { Type = type };
				ReadSingleInterpController( r, block );
				return block;
			}
			case "NiMaterialColorController":
			{
				var block = new NifMaterialColorController { Type = type };
				ReadSingleInterpController( r, block );
				block.TargetColor = r.U16();
				return block;
			}
			case "NiTextureTransformController":
			{
				var block = new NifTextureTransformController { Type = type };
				ReadSingleInterpController( r, block );
				block.ShaderMap = r.U8() != 0;
				block.Slot = r.U32();
				block.Operation = r.U32();
				return block;
			}
			case "NiFlipController":
			{
				var block = new NifFlipController { Type = type };
				ReadSingleInterpController( r, block );
				block.Slot = r.U32();
				block.Sources = r.Refs();
				return block;
			}
			case "NiMultiTargetTransformController":
			{
				var block = new NifMultiTargetTransformController { Type = type };
				ReadInterpController( r, block );
				block.Targets = new int[r.Check( r.U16(), 4 )];
				for ( int i = 0; i < block.Targets.Length; i++ ) block.Targets[i] = r.I32();
				return block;
			}
			case "NiGeomMorpherController" when r.Version < 0x0A01006A: // no interpolators yet: another layout
				return null;
			case "NiGeomMorpherController":
			{
				var block = new NifGeomMorpherController { Type = type };
				ReadInterpController( r, block );
				r.U16(); // extra flags
				block.DataRef = r.I32();
				block.AlwaysUpdate = r.U8() != 0;
				block.Interpolators = new int[r.Count( 4 )];
				for ( int i = 0; i < block.Interpolators.Length; i++ ) block.Interpolators[i] = r.I32();
				if ( r.Version >= 0x0A020000 && r.BsVersion > 9 ) r.SkipArray( 4 ); // unknown ints
				return block;
			}
			case "NiMorphData":
			{
				var block = new NifMorphData { Type = type };
				uint morphCount = r.U32();
				int vertices = r.Check( r.U32(), 12 );
				// each morph: at least a frame name length and its offsets
				int morphs = r.Check( morphCount, 4 + vertices * 12 );
				block.Relative = r.U8() != 0;
				block.Morphs = new (string, Vector3[])[morphs];
				for ( int i = 0; i < morphs; i++ )
				{
					var frame = r.String();
					if ( r.BsVersion < 10 ) r.F32(); // legacy weight
					var offsets = new Vector3[vertices];
					for ( int v = 0; v < vertices; v++ ) offsets[v] = r.Vec3();
					block.Morphs[i] = (frame, offsets);
				}
				return block;
			}
			case "NiBSplineTransformInterpolator":
			case "NiBSplineCompTransformInterpolator":
			{
				var block = new NifBSplineTransformInterpolator { Type = type };
				block.Start = r.F32(); block.Stop = r.F32();
				block.DataRef = r.I32(); block.BasisRef = r.I32();
				block.Translation = r.Vec3();
				float w = r.F32(), x = r.F32(), y = r.F32(), z = r.F32();
				block.Rotation = new Quaternion( x, y, z, w );
				block.Scale = r.F32();
				block.TranslationHandle = r.U32(); block.RotationHandle = r.U32(); block.ScaleHandle = r.U32();
				if ( type == "NiBSplineCompTransformInterpolator" )
				{
					block.Compressed = true;
					for ( int i = 0; i < 6; i++ ) block.Scalars[i] = r.F32();
				}
				return block;
			}
			case "NiBoneLODController":
			case "NiBSBoneLODController":
			{
				ReadTimeController( r );
				r.U32(); // LOD
				int lods = r.Count( 4 );
				r.U32(); // node groups
				for ( int i = 0; i < lods; i++ ) r.SkipArray( 4 );
				if ( r.BsVersion == 0 ) // shape groups: non-Bethesda streams only
				{
					int groups = r.Count( 4 );
					for ( int i = 0; i < groups; i++ ) r.SkipArray( 8 );
					r.SkipArray( 4 );
				}
				return Skipped( type );
			}
			case "bhkBlendController":
				ReadTimeController( r );
				r.U32(); // keys
				return Skipped( type );
			case "NiBSplineFloatInterpolator":
			case "NiBSplineCompFloatInterpolator":
			{
				var block = new NifBSplineFloatInterpolator { Type = type, Compressed = type == "NiBSplineCompFloatInterpolator" };
				block.Start = r.F32(); block.Stop = r.F32();
				block.DataRef = r.I32(); block.BasisRef = r.I32();
				block.Value = r.F32(); block.Handle = r.U32();
				if ( block.Compressed ) { block.Offset = r.F32(); block.HalfRange = r.F32(); }
				return block;
			}
			case "NiBSplinePoint3Interpolator":
			case "NiBSplineCompPoint3Interpolator":
				r.Skip( 8 + 8 + 12 + 4 );
				if ( type == "NiBSplineCompPoint3Interpolator" ) r.Skip( 8 );
				return Skipped( type );
			case "NiBSplineData":
			{
				var block = new NifBSplineData { Type = type };
				int floats = r.Count( 4 );
				block.Floats = new float[floats];
				for ( int i = 0; i < floats; i++ ) block.Floats[i] = r.F32();
				int shorts = r.Count( 2 );
				block.Compact = new short[shorts];
				for ( int i = 0; i < shorts; i++ ) block.Compact[i] = (short)r.U16();
				return block;
			}
			case "NiBSplineBasisData":
				return new NifBSplineBasis { Type = type, ControlPoints = (int)r.U32() };
			case "NiTransformInterpolator":
			{
				var block = new NifTransformInterpolator { Type = type };
				block.Translation = r.Vec3();
				float w = r.F32(), x = r.F32(), y = r.F32(), z = r.F32();
				block.Rotation = new Quaternion( x, y, z, w );
				block.Scale = r.F32();
				if ( r.Version <= 0x0A01006D ) r.Skip( 3 ); // TRS valid
				block.DataRef = r.I32();
				return block;
			}
			case "NiFloatInterpolator":
				return new NifFloatInterpolator { Type = type, Value = r.F32(), DataRef = r.I32() };
			case "NiBoolInterpolator":
			case "NiBoolTimelineInterpolator":
				return new NifBoolInterpolator { Type = type, Value = r.U8(), DataRef = r.I32() };
			case "NiPoint3Interpolator":
				return new NifPoint3Interpolator { Type = type, Value = r.Vec3(), DataRef = r.I32() };
			case "NiPathInterpolator":
				return new NifPathInterpolator
				{
					Type = type, Flags = r.U16(), BankDirection = r.I32(), MaxBankAngle = r.F32(), Smoothing = r.F32(),
					FollowAxis = (short)r.U16(), PathDataRef = r.I32(), PercentDataRef = r.I32(),
				};
			case "NiBlendTransformInterpolator":
			case "NiBlendFloatInterpolator":
			case "NiBlendPoint3Interpolator":
			case "NiBlendBoolInterpolator":
			{
				if ( r.Version < 0x0A010070 ) return null; // the 10.1.0.106 layout: not seen on Oblivion's world models
				byte flags = r.U8();
				int size = r.U8();
				r.F32(); // weight threshold
				if ( (flags & 1) == 0 )
					r.Skip( 4 + 16 + 17 * size );
				if ( type == "NiBlendFloatInterpolator" ) r.F32();
				else if ( type == "NiBlendPoint3Interpolator" ) r.Skip( 12 );
				else if ( type == "NiBlendBoolInterpolator" ) r.U8();
				return Skipped( type );
			}
			case "NiTransformData":
			case "NiKeyframeData":
			{
				var block = new NifTransformData { Type = type };
				uint rotations = r.U32();
				if ( rotations > 0 )
				{
					uint kind = r.U32();
					block.RotationKind = kind;
					if ( kind == 4 )
					{
						if ( r.Version <= 0x0A010000 ) r.F32(); // order
						block.EulerKeys = new NifKeys<float>[3];
						for ( int axis = 0; axis < 3; axis++ ) block.EulerKeys[axis] = ReadFloatKeys( r );
					}
					else
					{
						block.RotationKeys = new NifQuatKey[r.Check( rotations, kind == 3 ? 32 : 20 )];
						for ( int i = 0; i < block.RotationKeys.Length; i++ )
						{
							float t = r.F32();
							float w = r.F32(), x = r.F32(), y = r.F32(), z = r.F32();
							var key = new NifQuatKey( t, new Quaternion( x, y, z, w ), default );
							if ( kind == 3 ) key = key with { Tbc = r.Vec3() };
							block.RotationKeys[i] = key;
						}
						NifRotation.FillDerived( block.RotationKeys, kind );
					}
				}
				block.TranslationKeys = ReadVectorKeys( r );
				block.ScaleKeys = ReadFloatKeys( r );
				return block;
			}
			case "NiFloatData": return new NifFloatData { Type = type, Keys = ReadFloatKeys( r ) };
			case "NiPosData": return new NifPosData { Type = type, Keys = ReadVectorKeys( r ) };
			case "NiColorData": return new NifColorData { Type = type, Keys = ReadKeys( r, r.Vec4, 16 ) };
			case "NiBoolData": return new NifBoolData { Type = type, Keys = ReadKeys( r, r.U8, 1 ) };
			case "NiVisData":
			{
				// keys without a key type: always step
				var keys = new NifKeys<byte> { Kind = 5, Keys = new NifKey<byte>[r.Count( 5 )] };
				for ( int i = 0; i < keys.Keys.Length; i++ ) keys.Keys[i] = new NifKey<byte> { Time = r.F32(), Value = r.U8() };
				return new NifBoolData { Type = type, Keys = keys };
			}
			case "NiStringPalette":
			{
				var block = new NifStringPalette { Type = type };
				block.Palette = Encoding.Latin1.GetString( r.Take( r.Count( 1 ) ) );
				r.U32(); // length
				return block;
			}
			case "NiDefaultAVObjectPalette":
			{
				r.I32(); // scene
				int count = r.Count( 8 );
				for ( int i = 0; i < count; i++ ) { r.String(); r.I32(); }
				return Skipped( type );
			}

			case "NiParticleSystem":
			case "NiMeshParticleSystem":
			{
				var particles = new NifParticleSystem { Type = type };
				ReadAVObject( r, particles );
				particles.DataRef = r.I32();
				r.I32(); // skin instance
				if ( r.U8() != 0 ) { r.String(); r.I32(); } // shader
				particles.WorldSpace = r.U8() != 0;
				particles.Modifiers = r.Refs();
				return particles;
			}
			case "NiPSysData":
			case "NiMeshPSysData":
				return ReadParticleData( r, type );
			case "NiPSysUpdateCtlr":
			case "NiPSysResetOnLoopCtlr":
			{
				var block = new NifTimeController { Type = type };
				ReadTimeController( r, block );
				return block;
			}
			case "NiPSysEmitterCtlr":
			{
				var block = new NifPSysEmitterController { Type = type };
				ReadSingleInterpController( r, block );
				block.ModifierName = r.String();
				block.VisibilityInterpolatorRef = r.I32();
				return block;
			}
			case "NiPSysModifierActiveCtlr":
			case "NiPSysGravityStrengthCtlr":
			case "NiPSysEmitterInitialRadiusCtlr":
			case "NiPSysEmitterSpeedCtlr":
			case "NiPSysEmitterLifeSpanCtlr":
			case "NiPSysEmitterDeclinationCtlr":
			case "NiPSysEmitterDeclinationVarCtlr":
			case "NiPSysEmitterPlanarAngleCtlr":
			case "NiPSysEmitterPlanarAngleVarCtlr":
			case "NiPSysInitialRotSpeedCtlr":
			case "NiPSysInitialRotSpeedVarCtlr":
			case "NiPSysInitialRotAngleCtlr":
			case "NiPSysInitialRotAngleVarCtlr":
			{
				var block = new NifPSysModifierController { Type = type };
				ReadSingleInterpController( r, block );
				block.ModifierName = r.String();
				return block;
			}
			case "NiPSysPositionModifier":
			{
				var block = new NifPSysModifier { Type = type };
				ReadModifier( r, block );
				return block;
			}
			case "NiPSysColorModifier":
			{
				var block = new NifPSysColorModifier { Type = type };
				ReadModifier( r, block );
				block.DataRef = r.I32();
				return block;
			}
			case "NiPSysColliderManager":
			{
				var block = new NifPSysColliderManager { Type = type };
				ReadModifier( r, block );
				block.Collider = r.I32();
				return block;
			}
			case "NiPSysAgeDeathModifier":
			{
				var block = new NifPSysAgeDeathModifier { Type = type };
				ReadModifier( r, block );
				block.SpawnOnDeath = r.U8() != 0;
				block.SpawnModifier = r.I32();
				return block;
			}
			case "NiPSysMeshUpdateModifier":
			{
				var block = new NifPSysMeshUpdateModifier { Type = type };
				ReadModifier( r, block );
				block.Meshes = r.Refs();
				return block;
			}
			case "NiPSysBoundUpdateModifier":
			{
				var block = new NifPSysModifier { Type = type };
				ReadModifier( r, block );
				r.U16(); // update skip
				return block;
			}
			case "NiPSysSpawnModifier":
			{
				var block = new NifPSysSpawnModifier { Type = type };
				ReadModifier( r, block );
				block.Generations = r.U16(); block.Percentage = r.F32();
				block.MinCount = r.U16(); block.MaxCount = r.U16();
				block.SpeedVariation = r.F32(); block.DirectionVariation = r.F32();
				block.LifeSpan = r.F32(); block.LifeSpanVariation = r.F32();
				if ( r.Version >= 0x0A020001 && r.Version <= 0x0A040001 ) r.F32();
				return block;
			}
			case "NiPSysGravityModifier":
			{
				var block = new NifPSysGravityModifier { Type = type };
				ReadModifier( r, block );
				block.GravityObject = r.I32(); block.Axis = r.Vec3(); block.Decay = r.F32(); block.Strength = r.F32();
				block.ForceType = r.U32(); block.Turbulence = r.F32(); block.TurbulenceScale = r.F32();
				if ( r.BsVersion > 16 ) r.U8(); // world aligned
				return block;
			}
			case "NiPSysGrowFadeModifier":
			{
				var block = new NifPSysGrowFadeModifier { Type = type };
				ReadModifier( r, block );
				block.GrowTime = r.F32(); block.GrowGeneration = r.U16();
				block.FadeTime = r.F32(); block.FadeGeneration = r.U16();
				return block;
			}
			case "NiPSysRotationModifier":
			{
				var block = new NifPSysRotationModifier { Type = type };
				ReadModifier( r, block );
				block.Speed = r.F32();
				if ( r.Version >= 0x14000002 )
				{
					block.SpeedVariation = r.F32(); block.Angle = r.F32(); block.AngleVariation = r.F32();
					block.RandomSpeedSign = r.U8() != 0;
				}
				block.RandomAxis = r.U8() != 0;
				block.Axis = r.Vec3();
				return block;
			}
			case "NiPSysDragModifier":
			{
				var block = new NifPSysDragModifier { Type = type };
				ReadModifier( r, block );
				block.DragObject = r.I32(); block.Axis = r.Vec3(); block.Percentage = r.F32();
				block.Range = r.F32(); block.RangeFalloff = r.F32();
				return block;
			}
			case "BSParentVelocityModifier":
			{
				var block = new NifPSysParentVelocityModifier { Type = type };
				ReadModifier( r, block );
				block.Damping = r.F32();
				return block;
			}
			case "NiPSysBoxEmitter":
			case "NiPSysCylinderEmitter":
			case "NiPSysSphereEmitter":
			{
				var block = new NifPSysVolumeEmitter { Type = type };
				ReadEmitter( r, block );
				block.EmitterObject = r.I32();
				switch ( type )
				{
					case "NiPSysBoxEmitter": block.Kind = 0; block.Width = r.F32(); block.Height = r.F32(); block.Depth = r.F32(); break;
					case "NiPSysCylinderEmitter": block.Kind = 1; block.Radius = r.F32(); block.Height = r.F32(); break;
					default: block.Kind = 2; block.Radius = r.F32(); break;
				}
				return block;
			}
			case "NiPSysMeshEmitter":
			{
				var block = new NifPSysMeshEmitter { Type = type };
				ReadEmitter( r, block );
				block.Meshes = r.Refs();
				block.VelocityType = r.U32(); block.EmissionType = r.U32(); block.EmissionAxis = r.Vec3();
				return block;
			}
			case "NiPSysPlanarCollider":
			case "NiPSysSphericalCollider":
			{
				var block = new NifPSysCollider { Type = type, Spherical = type == "NiPSysSphericalCollider" };
				block.Bounce = r.F32(); block.SpawnOnCollide = r.U8() != 0; block.DieOnCollide = r.U8() != 0;
				block.SpawnModifier = r.I32(); r.I32(); // parent
				block.Next = r.I32(); block.ColliderObject = r.I32();
				if ( block.Spherical ) block.Radius = r.F32();
				else { block.Width = r.F32(); block.Height = r.F32(); block.XAxis = r.Vec3(); block.YAxis = r.Vec3(); }
				return block;
			}

			case "NiSkinInstance":
			{
				var block = new NifSkinInstance { Type = type };
				block.DataRef = r.I32();
				if ( r.Version >= 0x0A010065 ) block.PartitionRef = r.I32();
				block.SkeletonRootRef = r.I32();
				block.Bones = r.Refs();
				return block;
			}
			case "NiSkinData":
			{
				var block = new NifSkinData { Type = type };
				block.SkinTransform = ReadSkinTransform( r );
				int bones = r.Count( 52 + 16 + 2 ); // transform, bounding sphere, vertex count
				if ( r.Version >= 0x04000002 && r.Version <= 0x0A010000 ) r.I32(); // skin partition (later in NiSkinInstance)
				if ( r.Version >= 0x04020100 ) block.HasWeights = r.U8() != 0;
				block.Bones = new NifSkinBone[bones];
				for ( int i = 0; i < bones; i++ )
				{
					var transform = ReadSkinTransform( r );
					r.Skip( 16 ); // bounding sphere
					int vertices = r.U16();
					var weights = new (ushort, float)[block.HasWeights ? r.Check( vertices, 6 ) : 0];
					for ( int v = 0; v < weights.Length; v++ ) weights[v] = (r.U16(), r.F32());
					block.Bones[i] = new NifSkinBone( transform, weights );
				}
				return block;
			}
			case "NiSkinPartition":
			{
				int partitions = r.Count( 10 );
				// before 10.1.0.0 the vertex map, weights and faces are always present (no "has" flags)
				bool flags = r.Version >= 0x0A010000;
				for ( int p = 0; p < partitions; p++ )
				{
					int vertices = r.U16(), triangles = r.U16(), bones = r.U16(), strips = r.U16(), weights = r.U16();
					r.Skip( 2 * bones );
					if ( !flags || r.U8() != 0 ) r.Skip( 2 * vertices ); // vertex map
					if ( !flags || r.U8() != 0 ) r.Skip( 4 * vertices * weights );
					var lengths = new int[strips];
					for ( int i = 0; i < strips; i++ ) lengths[i] = r.U16();
					if ( !flags || r.U8() != 0 ) // faces
					{
						if ( strips != 0 ) foreach ( int length in lengths ) r.Skip( 2 * length );
						else r.Skip( 6 * triangles );
					}
					if ( r.U8() != 0 ) r.Skip( vertices * weights ); // bone indices
				}
				return Skipped( type );
			}

			case "NiDirectionalLight":
			case "NiAmbientLight":
			case "NiPointLight":
			{
				var light = new NifAVObject { Type = type };
				ReadAVObject( r, light );
				if ( r.Version >= 0x0A01006A ) r.U8(); // switch state
				if ( r.Version >= 0x0A010000 ) r.Refs(); // affected nodes
				r.Skip( 4 + 36 ); // dimmer, colours
				if ( type == "NiPointLight" ) r.Skip( 12 );
				return light;
			}
			case "NiFogProperty":
			{
				var block = new NifProperty { Type = type };
				ReadObjectNet( r, block );
				r.Skip( 2 + 4 + 12 );
				return block;
			}

			case "bhkPrismaticConstraint": r.Skip( 16 + 140 ); return Skipped( type );
			case "bhkLimitedHingeConstraint":
			case "bhkRagdollConstraint":
			{
				var block = new NifConstraint { Type = type };
				ReadConstraintInfo( r, block );
				ReadConstraint( r, block, type == "bhkLimitedHingeConstraint" );
				return block;
			}
			case "bhkHingeConstraint": r.Skip( 16 + 80 ); return Skipped( type );
			case "bhkBallAndSocketConstraint": r.Skip( 16 + 32 ); return Skipped( type );
			case "bhkStiffSpringConstraint": r.Skip( 16 + 36 ); return Skipped( type );
			case "bhkMalleableConstraint":
			{
				var outer = new NifConstraint { Type = type };
				ReadConstraintInfo( r, outer ); // the constraint's own info
				uint wrapped = r.U32();
				r.Skip( 16 ); // the wrapped constraint's info
				if ( wrapped is 2 or 7 )
				{
					ReadConstraint( r, outer, wrapped == 2 );
					r.Skip( 8 ); // tau, damping
					return outer;
				}
				int payload = wrapped switch { 0 => 32, 1 => 80, 2 => 124, 6 => 140, 7 => 120, 8 => 36, _ => -1 };
				if ( payload < 0 ) return null;
				r.Skip( payload + 8 ); // + tau, damping
				return Skipped( type );
			}
			case "bhkConvexSweepShape":
			{
				var block = new NifShapeContainer { Type = type };
				block.Shapes = [r.I32()];
				block.Material = r.U32();
				r.F32(); r.Skip( 12 );
				return block;
			}

			case "bhkSimpleShapePhantom":
			{
				var block = new NifShape { Type = type };
				ReadWorldObject( r, block );
				r.Skip( 8 + 64 );
				return block;
			}
			case "bhkMoppBvTreeShape":
			{
				var block = new NifShapeContainer { Type = type };
				block.Shapes = [r.I32()];
				r.Skip( 12 ); // material, unused
				r.F32(); // shape scale
				uint size = r.U32();
				r.Skip( 12 + 4 ); // origin, scale
				r.Skip( r.Check( size, 1 ) );
				return block;
			}
			case "bhkNiTriStripsShape":
			{
				var block = new NifTriStripsShape { Type = type };
				block.Material = r.U32();
				r.F32(); // radius
				r.Skip( 20 ); // unused
				r.U32(); // grow by
				block.Scale = r.Vec4();
				block.Data = r.Refs();
				r.SkipArray( 4 ); // data layers
				return block;
			}
			case "bhkConvexVerticesShape":
			{
				var block = new NifConvexShape { Type = type };
				block.Material = r.U32();
				block.Radius = r.F32();
				r.Skip( 12 + 12 ); // vertex, normal properties
				int vertices = r.Count( 16 );
				block.Vertices = new Vector4[vertices];
				for ( int i = 0; i < vertices; i++ ) block.Vertices[i] = r.Vec4();
				r.SkipArray( 16 ); // planes
				return block;
			}
			case "bhkBoxShape":
			{
				var block = new NifPrimitiveShape { Type = type };
				block.Material = r.U32();
				block.Radius = r.F32();
				r.Skip( 8 );
				block.Dimensions = r.Vec3();
				r.F32();
				return block;
			}
			case "bhkSphereShape":
			{
				var block = new NifPrimitiveShape { Type = type };
				block.Material = r.U32();
				block.Radius = r.F32();
				return block;
			}
			case "bhkCapsuleShape":
			{
				var block = new NifPrimitiveShape { Type = type };
				block.Material = r.U32();
				block.Radius = r.F32();
				r.Skip( 8 );
				block.First = r.Vec3(); r.F32();
				block.Second = r.Vec3(); r.F32();
				return block;
			}
			case "bhkMultiSphereShape":
			{
				var block = new NifShape { Type = type };
				block.Material = r.U32();
				r.Skip( 12 ); // shape property (a sphere-rep shape has no radius)
				r.SkipArray( 16 );
				return block;
			}
			case "bhkListShape":
			{
				var block = new NifShapeContainer { Type = type };
				block.Shapes = r.Refs();
				block.Material = r.U32();
				r.Skip( 12 + 12 ); // child shape, child filter properties
				r.SkipArray( 4 );
				return block;
			}
			case "bhkConvexTransformShape":
			case "bhkTransformShape":
			{
				var block = new NifShapeContainer { Type = type };
				block.Shapes = [r.I32()];
				block.Material = r.U32();
				r.F32(); r.Skip( 8 );
				var m = new float[16];
				for ( int i = 0; i < 16; i++ ) m[i] = r.F32();
				block.Transform = m;
				return block;
			}
			default:
				return null;
		}
	}

	static NifBlock Skipped( string type ) => new() { Type = type };

	static void ReadTimeController( Reader r, NifTimeController block = null )
	{
		block ??= new NifTimeController();
		block.Next = r.I32();
		block.ControllerFlags = r.U16();
		block.Frequency = r.F32();
		block.Phase = r.F32();
		block.Start = r.F32();
		block.Stop = r.F32();
		block.Target = r.I32();
	}

	static void ReadInterpController( Reader r, NifTimeController block = null )
	{
		ReadTimeController( r, block );
		if ( r.Version >= 0x0A010068 && r.Version <= 0x0A01006C ) r.U8(); // manager controlled
	}

	static void ReadSingleInterpController( Reader r, NifInterpController block = null )
	{
		ReadInterpController( r, block );
		int interpolator = r.I32();
		if ( block is not null ) block.InterpolatorRef = interpolator;
	}

	static NifKeys<T> ReadKeys<T>( Reader r, Func<T> value, int valueSize )
	{
		uint count = r.U32();
		if ( count == 0 ) return NifKeys<T>.Empty;
		uint kind = r.U32();
		var keys = new NifKeys<T> { Kind = kind, Keys = new NifKey<T>[r.Check( count, 4 + valueSize )] };
		for ( int i = 0; i < keys.Keys.Length; i++ )
		{
			var key = new NifKey<T> { Time = r.F32(), Value = value() };
			if ( kind == 2 ) { key.Forward = value(); key.Backward = value(); }
			else if ( kind == 3 ) key.Tbc = r.Vec3();
			keys.Keys[i] = key;
		}
		return keys;
	}

	/// <summary>NiSkinData's transform: a 3×3 rotation (row-major), translation and uniform scale.</summary>
	static NifSkinTransform ReadSkinTransform( Reader r )
	{
		var m = new float[9];
		for ( int i = 0; i < 9; i++ ) m[i] = r.F32();
		var t = r.Vec3();
		return new NifSkinTransform( m, t, r.F32() );
	}

	static NifKeys<float> ReadFloatKeys( Reader r )
	{
		uint count = r.U32();
		if ( count == 0 ) return NifKeys<float>.Empty;
		uint kind = r.U32();
		var keys = new NifKeys<float> { Kind = kind, Keys = new NifKey<float>[r.Check( count, 8 )] };
		for ( int i = 0; i < keys.Keys.Length; i++ )
		{
			var key = new NifKey<float> { Time = r.F32(), Value = r.F32() };
			if ( kind == 2 ) { key.Forward = r.F32(); key.Backward = r.F32(); }
			else if ( kind == 3 ) key.Tbc = r.Vec3();
			keys.Keys[i] = key;
		}
		return keys;
	}

	static NifKeys<Vector3> ReadVectorKeys( Reader r )
	{
		uint count = r.U32();
		if ( count == 0 ) return NifKeys<Vector3>.Empty;
		uint kind = r.U32();
		var keys = new NifKeys<Vector3> { Kind = kind, Keys = new NifKey<Vector3>[r.Check( count, 16 )] };
		for ( int i = 0; i < keys.Keys.Length; i++ )
		{
			var key = new NifKey<Vector3> { Time = r.F32(), Value = r.Vec3() };
			if ( kind == 2 ) { key.Forward = r.Vec3(); key.Backward = r.Vec3(); }
			else if ( kind == 3 ) key.Tbc = r.Vec3();
			keys.Keys[i] = key;
		}
		return keys;
	}

	/// <summary>bhkConstraintCInfo: the two entities (A carries the constraint, usually the child body) and the priority.</summary>
	static void ReadConstraintInfo( Reader r, NifConstraint block )
	{
		r.U32(); // number of entities: 2
		block.EntityA = r.I32();
		block.EntityB = r.I32();
		r.U32(); // priority
	}

	/// <summary>bhkRagdollConstraintCInfo or bhkLimitedHingeConstraintCInfo in the layout of Bethesda versions up to 16:
	/// each body's pivot and axes in its own space (Havok units), then the limits in radians.</summary>
	static void ReadConstraint( Reader r, NifConstraint block, bool hinge )
	{
		static Vector3 V( Vector4 v ) => new( v.X, v.Y, v.Z );
		block.Hinge = hinge;
		if ( hinge )
		{
			block.PivotA = V( r.Vec4() ); block.AxisA = V( r.Vec4() ); block.PlaneA = V( r.Vec4() ); r.Vec4(); // perp A2
			block.PivotB = V( r.Vec4() ); block.AxisB = V( r.Vec4() ); block.PlaneB = V( r.Vec4() ); // perp B2
			block.TwistMin = r.F32(); block.TwistMax = r.F32(); r.F32(); // max friction
			return;
		}
		block.PivotA = V( r.Vec4() ); block.PlaneA = V( r.Vec4() ); block.AxisA = V( r.Vec4() );
		block.PivotB = V( r.Vec4() ); block.PlaneB = V( r.Vec4() ); block.AxisB = V( r.Vec4() );
		block.ConeMax = r.F32(); block.PlaneMin = r.F32(); block.PlaneMax = r.F32();
		block.TwistMin = r.F32(); block.TwistMax = r.F32(); r.F32(); // max friction
	}

	static NifControllerSequence ReadControllerSequence( Reader r, string type )
	{
		var sequence = new NifControllerSequence { Type = type };
		sequence.Name = r.String();
		int blocks = r.Count( 8 );
		r.U32(); // array grow by
		sequence.Blocks = new NifControlledBlock[blocks];
		for ( int i = 0; i < blocks; i++ )
		{
			var block = new NifControlledBlock { InterpolatorRef = r.I32(), ControllerRef = r.I32() };
			if ( r.Version < 0x0A020000 )
			{
				if ( r.Version <= 0x0A01006E ) { r.I32(); r.U16(); } // blend interpolator, index
				block.Priority = r.U8();
				block.NodeName = r.String(); block.PropertyType = r.String(); block.ControllerType = r.String();
				block.ControllerId = r.String(); block.InterpolatorId = r.String();
			}
			else
			{
				block.Priority = r.U8();
				block.PaletteRef = r.I32();
				block.NodeNameOffset = r.I32(); block.PropertyTypeOffset = r.I32(); block.ControllerTypeOffset = r.I32();
				block.ControllerIdOffset = r.I32(); block.InterpolatorIdOffset = r.I32();
			}
			sequence.Blocks[i] = block;
		}
		sequence.Weight = r.F32();
		sequence.TextKeysRef = r.I32();
		sequence.CycleType = r.U32();
		sequence.Frequency = r.F32();
		if ( r.Version <= 0x0A040001 ) r.F32(); // phase
		sequence.Start = r.F32();
		sequence.Stop = r.F32();
		if ( r.Version == 0x0A01006A ) r.U8(); // play backwards
		r.I32(); // manager
		sequence.AccumRootName = r.String();
		if ( r.Version >= 0x0A010071 ) r.I32(); // string palette
		return sequence;
	}

	static void ReadModifier( Reader r, NifPSysModifier block )
	{
		block.Name = r.String();
		block.Order = r.U32();
		block.Target = r.I32();
		block.Active = r.U8() != 0;
	}

	static void ReadEmitter( Reader r, NifPSysEmitter block )
	{
		ReadModifier( r, block );
		block.Speed = r.F32(); block.SpeedVariation = r.F32();
		block.Declination = r.F32(); block.DeclinationVariation = r.F32();
		block.PlanarAngle = r.F32(); block.PlanarAngleVariation = r.F32();
		block.InitialColor = r.Vec4();
		block.InitialRadius = r.F32();
		if ( r.Version >= 0x0A040001 ) block.RadiusVariation = r.F32();
		block.LifeSpan = r.F32(); block.LifeSpanVariation = r.F32();
	}

	static NifPSysData ReadParticleData( Reader r, string type )
	{
		var data = ReadGeometryBase( r, type );
		int n = data.Vertices.Length > 0 ? data.Vertices.Length : data.VertexCount;
		var block = new NifPSysData { Type = type, MaxParticles = n, HasColors = data.Colors.Length > 0 };
		if ( r.Version <= 0x0A000100 ) r.F32(); // one radius for all, until 10.0.1.0
		if ( r.Version >= 0x0A010000 && r.U8() != 0 ) r.Skip( 4 * n ); // radii
		r.U16(); // active
		if ( block.HasSizes = r.U8() != 0 ) r.Skip( 4 * n ); // sizes
		if ( r.U8() != 0 ) r.Skip( 16 * n ); // rotations
		if ( r.Version >= 0x14000004 )
		{
			if ( block.HasRotationAngles = r.U8() != 0 ) r.Skip( 4 * n ); // rotation angles
			if ( r.U8() != 0 ) r.Skip( 12 * n ); // rotation axes
		}
		r.Skip( n * (r.Version <= 0x0A040001 ? 40 : 28) ); // particle info
		if ( r.Version >= 0x14000002 && (block.HasRotationSpeeds = r.U8() != 0) ) r.Skip( 4 * n ); // rotation speeds
		r.U16(); r.U16(); // added particles, base
		if ( type == "NiMeshPSysData" )
		{
			if ( r.Version >= 0x0A020000 )
			{
				r.U32(); r.U8(); // default pool size, fill pools on load
				r.SkipArray( 4 ); // generations
			}
			block.ParticleMeshes = r.I32(); // a node whose children are the particles' meshes
		}
		return block;
	}

	/// <summary>bhkWorldObject: the shape, the Havok filter (layer in the low byte) and its creation info.</summary>
	static void ReadWorldObject( Reader r, NifShape block )
	{
		block.Shape = r.I32();
		block.Layer = (byte)r.U32();
		r.Skip( 4 + 1 + 3 + 12 ); // unused, broadphase type, unused, cinfo property
	}

	static void ReadObjectNet( Reader r, NifBlock block )
	{
		block.Name = r.String();
		block.ExtraData = r.Refs();
		block.Controller = r.I32();
	}

	static void ReadAVObject( Reader r, NifAVObject block )
	{
		ReadObjectNet( r, block );
		block.Flags = r.U16();
		block.Translation = r.Vec3();
		var m = new float[9];
		for ( int i = 0; i < 9; i++ )
			m[i] = r.F32();
		block.Rotation = m;
		block.Scale = r.F32();
		block.Properties = r.Refs();
		block.Collision = r.I32();
	}

	/// <summary>NiGeometryData's own fields, shared by triangle and particle data.</summary>
	static NifGeometryData ReadGeometryBase( Reader r, string type )
	{
		var data = new NifGeometryData { Type = type };
		if ( r.Version >= 0x0A010072 ) r.I32(); // group id
		int count = r.U16();
		data.VertexCount = count;
		if ( r.Version >= 0x0A010000 ) { r.U8(); r.U8(); } // keep, compress flags
		data.Vertices = r.U8() != 0 ? r.Vec3s( count ) : [];
		ushort flags = r.U16();
		bool normals = r.U8() != 0;
		data.Normals = normals ? r.Vec3s( count ) : [];
		if ( normals && (flags & 0x1000) != 0 ) r.Skip( 24 * count ); // tangents, bitangents
		r.Vec3(); r.F32(); // bounds
		if ( r.U8() != 0 )
		{
			data.Colors = new Vector4[r.Check( count, 16 )];
			for ( int i = 0; i < count; i++ )
				data.Colors[i] = new Vector4( r.F32(), r.F32(), r.F32(), r.F32() );
		}
		else data.Colors = [];
		var uvSets = new Vector2[flags & 0x3F][];
		r.Check( (long)uvSets.Length * count, 8 );
		for ( int s = 0; s < uvSets.Length; s++ )
		{
			uvSets[s] = new Vector2[count];
			for ( int i = 0; i < count; i++ )
				uvSets[s][i] = new Vector2( r.F32(), r.F32() );
		}
		data.UvSets = uvSets;
		r.U16(); // consistency
		if ( r.Version >= 0x14000004 ) r.I32(); // additional data
		return data;
	}

	static NifGeometryData ReadGeometryData( Reader r, string type )
	{
		var data = ReadGeometryBase( r, type );
		int triangles = r.U16();

		var indices = new List<int>( triangles * 3 );
		if ( type == "NiTriStripsData" )
		{
			var lengths = new int[r.U16()];
			for ( int i = 0; i < lengths.Length; i++ )
				lengths[i] = r.U16();
			if ( r.Version < 0x0A000103 || r.U8() != 0 ) // "has points" from 10.0.1.3
			{
				foreach ( int length in lengths )
				{
					var strip = new int[length];
					for ( int i = 0; i < length; i++ )
						strip[i] = r.U16();
					for ( int i = 2; i < length; i++ )
					{
						int a = strip[i - 2], b = strip[i - 1], c = strip[i];
						if ( a == b || b == c || a == c ) continue; // degenerate joins
						if ( (i & 1) == 0 ) { indices.Add( a ); indices.Add( b ); indices.Add( c ); }
						else { indices.Add( a ); indices.Add( c ); indices.Add( b ); }
					}
				}
			}
		}
		else
		{
			r.U32(); // index count
			if ( r.Version < 0x0A000103 || r.U8() != 0 ) // "has triangles" from 10.0.1.3
				for ( int i = 0; i < triangles * 3; i++ )
					indices.Add( r.U16() );
			int matches = r.U16();
			for ( int i = 0; i < matches; i++ )
				r.Skip( 2 * r.U16() );
		}
		data.Indices = indices.ToArray();
		return data;
	}

	sealed class Reader( byte[] bytes )
	{
		public readonly byte[] Bytes = bytes;
		public int Position;
		public uint Version;
		public uint BsVersion;
		public ReadOnlySpan<byte> Take( int n ) { var s = Bytes.AsSpan( Position, n ); Position += n; return s; }
		public Vector4 Vec4() => new( F32(), F32(), F32(), F32() );
		public void Skip( int n ) => Take( n );
		public byte U8() => Take( 1 )[0];
		public ushort U16() => BinaryPrimitives.ReadUInt16LittleEndian( Take( 2 ) );
		public uint U32() => BinaryPrimitives.ReadUInt32LittleEndian( Take( 4 ) );
		public int I32() => BinaryPrimitives.ReadInt32LittleEndian( Take( 4 ) );
		public float F32() => BinaryPrimitives.ReadSingleLittleEndian( Take( 4 ) );
		public Vector3 Vec3() => new( F32(), F32(), F32() );
		public Vector3[] Vec3s( int n ) { var v = new Vector3[Check( n, 12 )]; for ( int i = 0; i < n; i++ ) v[i] = Vec3(); return v; }
		public string String() { int n = (int)U32(); return Encoding.Latin1.GetString( Take( n ) ).TrimEnd( '\0' ); }
		public int Remaining => Bytes.Length - Position;

		/// <summary>
		/// A count of <paramref name="n"/> elements of at least <paramref name="elementSize"/> bytes each, checked against the
		/// bytes left before anything is allocated for it.
		/// </summary>
		public int Check( long n, int elementSize )
		{
			if ( n < 0 || n * Math.Max( 1, elementSize ) > Remaining )
				throw new InvalidDataException( $"count {n} at 0x{Position:X} doesn't fit the {Remaining} bytes left" );
			return (int)n;
		}

		/// <summary>Reads a uint count, checked by <see cref="Check"/>.</summary>
		public int Count( int elementSize ) => Check( U32(), elementSize );

		/// <summary>Skips a uint count of elements of <paramref name="elementSize"/> bytes.</summary>
		public void SkipArray( int elementSize ) => Skip( Count( elementSize ) * elementSize );

		public string ShortString() { int n = U8(); return Encoding.Latin1.GetString( Take( n ) ).TrimEnd( '\0' ); }
		public int[] Refs() { var refs = new int[Count( 4 )]; for ( int i = 0; i < refs.Length; i++ ) refs[i] = I32(); return refs; }
	}
}

public class NifBlock
{
	public int[] ExtraData { get; internal set; } = [];
	public int Index { get; internal set; }
	public string Type { get; internal set; }
	public string Name { get; internal set; }
	/// <summary>The first of its controllers (NiObjectNET's controller chain), or -1.</summary>
	public int Controller { get; internal set; } = -1;
}

public class NifAVObject : NifBlock
{
	public ushort Flags { get; internal set; }
	public Vector3 Translation { get; internal set; }
	/// <summary>Row-major 3×3.</summary>
	public float[] Rotation { get; internal set; }
	public float Scale { get; internal set; }
	public int[] Properties { get; internal set; }
	public int Collision { get; internal set; } = -1;
	/// <summary>The flags' hidden bit (APP_CULLED).</summary>
	public bool Hidden => (Flags & 1) != 0;
}

public sealed class NifNode : NifAVObject
{
	public int[] Children { get; internal set; }
	/// <summary>An NiBillboardNode's mode (0 always face camera, 1 rotate about up, 2 rigid face camera, 3 always face center,
	/// 4 rigid face center), -1 for other nodes.</summary>
	public int BillboardMode { get; internal set; } = -1;
}

public sealed class NifGeometry : NifAVObject
{
	public int DataRef { get; internal set; }
	public int SkinInstanceRef { get; internal set; } = -1;
}

public sealed class NifGeometryData : NifBlock
{
	public int VertexCount { get; internal set; }
	public Vector3[] Vertices { get; internal set; }
	public Vector3[] Normals { get; internal set; }
	public Vector4[] Colors { get; internal set; }
	public Vector2[][] UvSets { get; internal set; }
	/// <summary>Triangles, three indices each (strips unrolled).</summary>
	public int[] Indices { get; internal set; }
}

public class NifProperty : NifBlock { }

public sealed class NifMaterial : NifProperty
{
	public Vector3 Ambient { get; internal set; }
	public Vector3 Diffuse { get; internal set; }
	public Vector3 Specular { get; internal set; }
	public Vector3 Emissive { get; internal set; }
	public float Glossiness { get; internal set; }
	public float Alpha { get; internal set; }
}

public sealed class NifTexturing : NifProperty
{
	public int BaseSource { get; internal set; } = -1;
	public int BaseUvSet { get; internal set; }
	public uint BaseClamp { get; internal set; } = 3;
	/// <summary>0 replace, 1 decal, 2 modulate (the default), 3 hilight, 4 hilight2.</summary>
	public uint ApplyMode { get; internal set; } = 2;
	/// <summary>Each slot's source texture (0 base, 1 dark, 2 detail, 3 gloss, 4 glow, 5 bump, 6+ decals), -1 where empty.</summary>
	public int[] Sources { get; internal set; } = [];
	/// <summary>Each slot's texture transform, where it has one.</summary>
	public NifTextureTransform?[] Transforms { get; internal set; } = [];
}

public sealed class NifSourceTexture : NifBlock
{
	/// <summary>The external texture's path, or null when the image is embedded.</summary>
	public string FileName { get; internal set; }
	/// <summary>For an embedded image, the file it was made from, if recorded.</summary>
	public string OriginalFileName { get; internal set; }
	/// <summary>For an embedded image, its NiPixelData block, else -1.</summary>
	public int PixelDataRef { get; internal set; } = -1;
}

public sealed class NifAlpha : NifProperty
{
	public ushort Flags { get; internal set; }
	public byte Threshold { get; internal set; }
}

public sealed class NifExtraData : NifBlock
{
	public string Value { get; internal set; }
	public uint Integer { get; internal set; }
	public byte[] Binary { get; internal set; }
	/// <summary>BSBound: the box an actor's character controller is sized from (centre and half extents, game units).</summary>
	public System.Numerics.Vector3 Center { get; internal set; }
	public System.Numerics.Vector3 Extents { get; internal set; }
}

public sealed class NifVertexColorProperty : NifProperty
{
	public uint VertexMode { get; internal set; } = 2;
	public uint LightingMode { get; internal set; } = 1;
}

public sealed class NifZBuffer : NifProperty
{
	public ushort Flags { get; internal set; } = 3;
	public bool Write => (Flags & 2) != 0;
}

public sealed class NifStencil : NifProperty
{
	public uint DrawMode { get; internal set; }
	/// <summary>Both faces drawn (DRAW_BOTH).</summary>
	public bool TwoSided => DrawMode == 3;
}

public sealed class NifCollisionObject : NifBlock
{
	public int Body { get; internal set; } = -1;
}

/// <summary>A Havok shape (or a world object holding one): its material (the HavokMaterial enum) and radius.</summary>
public class NifShape : NifBlock
{
	public int Shape { get; internal set; } = -1;
	public byte Layer { get; internal set; }
	public uint Material { get; internal set; }
	public float Radius { get; internal set; }
}

public sealed class NifRigidBody : NifShape
{
	public Vector4 Translation { get; internal set; }
	/// <summary>A quaternion, x y z w.</summary>
	public Vector4 Rotation { get; internal set; }
	public float Mass { get; internal set; }
	public float Friction { get; internal set; }
	public byte MotionSystem { get; internal set; }
	public byte Quality { get; internal set; }
	/// <summary>bhkRigidBodyT applies its translation and rotation to the shape.</summary>
	public bool Transformed => Type == "bhkRigidBodyT";
	public int[] Constraints { get; internal set; } = [];
}

/// <summary>
/// A ragdoll or limited hinge constraint (or a malleable one wrapping either) between two rigid bodies: each body's pivot,
/// twist (or hinge) axis and plane (or zero-angle) axis in its own space, Havok units, and the limits in radians.
/// </summary>
public sealed class NifConstraint : NifBlock
{
	public int EntityA { get; internal set; } = -1;
	public int EntityB { get; internal set; } = -1;
	public bool Hinge { get; internal set; }
	public Vector3 PivotA { get; internal set; }
	public Vector3 PivotB { get; internal set; }
	public Vector3 AxisA { get; internal set; }
	public Vector3 AxisB { get; internal set; }
	public Vector3 PlaneA { get; internal set; }
	public Vector3 PlaneB { get; internal set; }
	public float ConeMax { get; internal set; }
	public float PlaneMin { get; internal set; }
	public float PlaneMax { get; internal set; }
	public float TwistMin { get; internal set; }
	public float TwistMax { get; internal set; }
}

public sealed class NifShapeContainer : NifShape
{
	public int[] Shapes { get; internal set; }
	/// <summary>Row-major 4×4 (column vectors, translation in the last column), for the transform shapes.</summary>
	public float[] Transform { get; internal set; }
}

public sealed class NifTriStripsShape : NifShape
{
	public Vector4 Scale { get; internal set; }
	public int[] Data { get; internal set; }
}

public sealed class NifConvexShape : NifShape
{
	public Vector4[] Vertices { get; internal set; }
}

public sealed class NifPrimitiveShape : NifShape
{
	public Vector3 Dimensions { get; internal set; }
	public Vector3 First { get; internal set; }
	public Vector3 Second { get; internal set; }
}

/// <summary>NiSkinInstance: the skin data and the bone nodes its bones are bound to, in the data's bone order.</summary>
public sealed class NifSkinInstance : NifBlock
{
	public int DataRef { get; internal set; } = -1;
	public int PartitionRef { get; internal set; } = -1;
	public int SkeletonRootRef { get; internal set; } = -1;
	public int[] Bones { get; internal set; } = [];
}

/// <summary>A NiSkinData transform: rotation (row-major 3×3), translation, scale.</summary>
public readonly record struct NifSkinTransform( float[] Rotation, Vector3 Translation, float Scale );

/// <summary>One skinned bone: its transform from the skin's space into the bone's (the inverse bind), and the vertices it moves.</summary>
public readonly record struct NifSkinBone( NifSkinTransform Transform, (ushort Vertex, float Weight)[] Weights );

/// <summary>NiSkinData: the skin's overall transform and per-bone inverse binds and weights.</summary>
public sealed class NifSkinData : NifBlock
{
	public NifSkinTransform SkinTransform { get; internal set; }
	public bool HasWeights { get; internal set; } = true;
	public NifSkinBone[] Bones { get; internal set; } = [];
}

/// <summary>NiTextKeyExtraData: an animation's named times (start, end, loop markers, sounds).</summary>
public sealed class NifTextKeys : NifBlock
{
	public (float Time, string Text)[] Keys { get; internal set; } = [];
}

/// <summary>NiStringPalette: the names controlled blocks point into by offset.</summary>
public sealed class NifStringPalette : NifBlock
{
	public string Palette { get; internal set; } = "";

	public string At( int offset )
	{
		if ( offset < 0 || offset >= Palette.Length ) return null;
		int end = Palette.IndexOf( '\0', offset );
		return end < 0 ? Palette[offset..] : Palette[offset..end];
	}
}

/// <summary>One animated target in a NiControllerSequence: the node it drives and the interpolator it reads.</summary>
public sealed class NifControlledBlock
{
	public int InterpolatorRef = -1, ControllerRef = -1, PaletteRef = -1;
	public byte Priority;
	public string NodeName, PropertyType, ControllerType, ControllerId, InterpolatorId;
	public int NodeNameOffset = -1, PropertyTypeOffset = -1, ControllerTypeOffset = -1, ControllerIdOffset = -1, InterpolatorIdOffset = -1;
}

/// <summary>NiControllerSequence: a named animation (a .kf file's root), its targets, timing and text keys.</summary>
public sealed class NifControllerSequence : NifBlock
{
	public NifControlledBlock[] Blocks { get; internal set; } = [];
	public float Weight { get; internal set; }
	public int TextKeysRef { get; internal set; } = -1;
	/// <summary>0 loop, 1 reverse, 2 clamp.</summary>
	public uint CycleType { get; internal set; }
	public float Frequency { get; internal set; }
	public float Start { get; internal set; }
	public float Stop { get; internal set; }
	public string AccumRootName { get; internal set; }
}


/// <summary>NiTransformInterpolator: a pose (used where the data has no keys) and its keyframe data.</summary>
public sealed class NifTransformInterpolator : NifBlock
{
	public Vector3 Translation { get; internal set; }
	public Quaternion Rotation { get; internal set; }
	public float Scale { get; internal set; }
	public int DataRef { get; internal set; } = -1;
}

/// <summary>A key: time, value, and tangents (quadratic) or tension/bias/continuity (TBC).</summary>
public struct NifKey<T>
{
	public float Time;
	public T Value, Forward, Backward;
	public Vector3 Tbc;
}

/// <summary>A key group: 1 linear, 2 quadratic, 3 TBC, 5 constant.</summary>
public sealed class NifKeys<T>
{
	/// <summary>No keys (shared, so immutable).</summary>
	public static readonly NifKeys<T> Empty = new();
	public uint Kind { get; init; }
	public NifKey<T>[] Keys { get; init; } = [];
}

/// <summary>
/// A quaternion key: time, value, TCB parameters (tension, continuity, bias) for TCB keys, and the intermediate quaternions
/// squad uses for Bezier and TCB keys (<see cref="NifRotation.FillDerived"/>).
/// </summary>
public readonly record struct NifQuatKey( float Time, Quaternion Value, Vector3 Tbc )
{
	/// <summary>The intermediate leaving this key (TCB A; Bezier's single intermediate).</summary>
	public Quaternion Out { get; init; }
	/// <summary>The intermediate arriving at this key (TCB B; Bezier's single intermediate).</summary>
	public Quaternion In { get; init; }
}

/// <summary>NiTransformData / NiKeyframeData: rotation (quaternion keys, or three Euler angle groups when kind is 4), translation and scale keys.</summary>
public sealed class NifTransformData : NifBlock
{
	public uint RotationKind { get; internal set; }
	public NifQuatKey[] RotationKeys { get; internal set; } = [];
	public NifKeys<float>[] EulerKeys { get; internal set; }
	public NifKeys<Vector3> TranslationKeys { get; internal set; } = NifKeys<Vector3>.Empty;
	public NifKeys<float> ScaleKeys { get; internal set; } = NifKeys<float>.Empty;
}

/// <summary>
/// NiBSpline(Comp)TransformInterpolator: translation, rotation and scale as open uniform cubic B-splines over normalised
/// time, their control points at handles into NiBSplineData (0xFFFF: that channel is the constant pose). Compressed ones
/// store control points as shorts, value = short / 32767 × half range + offset, per channel.
/// </summary>
public sealed class NifBSplineTransformInterpolator : NifBlock
{
	public const uint NoHandle = 0xFFFF;
	public float Start { get; internal set; }
	public float Stop { get; internal set; }
	public int DataRef { get; internal set; } = -1;
	public int BasisRef { get; internal set; } = -1;
	public Vector3 Translation { get; internal set; }
	public Quaternion Rotation { get; internal set; }
	public float Scale { get; internal set; }
	public uint TranslationHandle { get; internal set; } = NoHandle;
	public uint RotationHandle { get; internal set; } = NoHandle;
	public uint ScaleHandle { get; internal set; } = NoHandle;
	public bool Compressed { get; internal set; }
	/// <summary>Translation offset, half range; rotation offset, half range; scale offset, half range.</summary>
	public float[] Scalars { get; } = new float[6];
}

/// <summary>NiBSplineFloatInterpolator / NiBSplineCompFloatInterpolator: a float over an open cubic B-spline.</summary>
public sealed class NifBSplineFloatInterpolator : NifBlock
{
	public float Start { get; internal set; }
	public float Stop { get; internal set; }
	public int DataRef { get; internal set; } = -1;
	public int BasisRef { get; internal set; } = -1;
	public float Value { get; internal set; }
	/// <summary>Where its control points start in the spline data, or 0xFFFF for none (then <see cref="Value"/>).</summary>
	public uint Handle { get; internal set; } = 0xFFFF;
	public bool Compressed { get; internal set; }
	public float Offset { get; internal set; }
	public float HalfRange { get; internal set; }
}

public sealed class NifBSplineData : NifBlock
{
	public float[] Floats { get; internal set; } = [];
	public short[] Compact { get; internal set; } = [];
}

public sealed class NifBSplineBasis : NifBlock
{
	public int ControlPoints { get; internal set; }
}

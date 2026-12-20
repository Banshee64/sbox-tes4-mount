using System;
using System.Collections.Generic;
using System.Linq;

namespace Oblivion.Formats.Nif;

using Quaternion = System.Numerics.Quaternion;
using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

/// <summary>A node transform as translation, rotation and uniform scale (p' = Q·(s·p) + T), composed without allocating.</summary>
public readonly record struct NifXform( Vector3 Translation, Quaternion Rotation, float Scale )
{
	public static readonly NifXform Identity = new( Vector3.Zero, Quaternion.Identity, 1 );

	public static NifXform From( NifModel.Transform t ) => new( t.Translation, t.Rotation, t.Scale );
	public static NifXform From( NifAVObject o ) => From( new NifModel.Transform( o.Translation, o.Rotation, o.Scale ) );

	public Vector3 Point( Vector3 p ) => Vector3.Transform( p * Scale, Rotation ) + Translation;
	public Vector3 Direction( Vector3 v ) => Vector3.Transform( v, Rotation );

	public static NifXform operator *( NifXform a, NifXform b ) =>
		new( a.Point( b.Translation ), Quaternion.Normalize( a.Rotation * b.Rotation ), a.Scale * b.Scale );

	public NifXform Inverse()
	{
		var q = Quaternion.Conjugate( Rotation );
		float s = Scale == 0 ? 1 : 1 / Scale;
		return new NifXform( -Vector3.Transform( Translation, q ) * s, q, s );
	}
}

/// <summary>
/// The animated side of a NIF, without the engine: its node tree with rest transforms, the controllers that move nodes
/// (transform and path interpolators, visibility), turn them to the camera (NiBillboardNode), and animate properties
/// (texture transforms and flip books on NiTexturingProperty, colours and alpha on NiMaterialProperty), and its particle
/// systems. Built from a file's own controller chains (each with its own timing, in the application's clock, so every copy
/// of a model is in step) and from the NiControllerManager on its root, which plays the "Idle" and "SpecialIdle" sequences
/// as the game does for a loaded reference (TESObjectREFR), else holds the first sequence at its start.
/// </summary>
public sealed class NifScene
{
	/// <summary>A node's animation: a transform track and/or a visibility track, with the timing that drives them.</summary>
	public sealed class NodeAnimation
	{
		public int Node;
		public NifTrack Transform;
		public NifTiming TransformTiming;
		public NifBoolTrack Visibility;
		public NifTiming VisibilityTiming;
	}

	/// <summary>One NiTextureTransformController member (0 translate u, 1 translate v, 2 rotate, 3 scale u, 4 scale v).</summary>
	public sealed record TextureMember( uint Slot, uint Operation, NifFloatTrack Track, NifTiming Timing );

	/// <summary>An NiFlipController: the source textures (archive paths) it steps through.</summary>
	public sealed record TextureFlip( uint Slot, string[] Sources, NifFloatTrack Track, NifTiming Timing );

	/// <summary>The animation of one NiTexturingProperty.</summary>
	public sealed class TextureAnimation
	{
		public int Property;
		public NifTextureTransform Base = NifTextureTransform.Identity;
		public List<TextureMember> Members = new();
		public TextureFlip Flip;
	}

	/// <summary>An NiMaterialColorController (target 0 ambient, 1 diffuse, 2 specular, 3 emissive) or NiAlphaController (target -1).</summary>
	public sealed record MaterialMember( int Target, NifVectorTrack Color, NifFloatTrack Alpha, NifTiming Timing );

	public sealed class MaterialAnimation
	{
		public int Property;
		public NifMaterial Material;
		public List<MaterialMember> Members = new();
	}

	public NifFile File { get; }
	public int Root { get; }
	/// <summary>Every scene-graph object reachable from the root (nodes, shapes, particle systems), by block index.</summary>
	public IReadOnlyDictionary<int, NifAVObject> Objects => _objects;
	/// <summary>Each object's parent (-1 for the root).</summary>
	public IReadOnlyDictionary<int, int> Parents => _parents;
	public IReadOnlyList<NodeAnimation> Nodes => _nodes;
	public IReadOnlyList<TextureAnimation> Textures => _textures;
	public IReadOnlyList<MaterialAnimation> Materials => _materials;
	public IReadOnlyList<NifParticleSystem> ParticleSystems => _particles;
	/// <summary>Billboard nodes and their modes.</summary>
	public IReadOnlyDictionary<int, int> Billboards => _billboards;

	/// <summary>
	/// The nodes whose subtrees move on their own (a transform or visibility track, or a billboard): a model's shapes are
	/// split at these, each piece drawn in its node's space and moved as one.
	/// </summary>
	public IReadOnlySet<int> Pivots => _pivots;

	public bool IsAnimated => _pivots.Count > 0 || _textures.Count > 0 || _materials.Count > 0 || _particles.Count > 0;

	readonly Dictionary<int, NifAVObject> _objects = new();
	readonly Dictionary<int, int> _parents = new();
	readonly Dictionary<int, NifXform> _rest = new();
	readonly List<int> _order = new(); // parents before children
	readonly List<NodeAnimation> _nodes = new();
	readonly Dictionary<int, NodeAnimation> _nodeByIndex = new();
	readonly List<TextureAnimation> _textures = new();
	readonly List<MaterialAnimation> _materials = new();
	readonly List<NifParticleSystem> _particles = new();
	readonly Dictionary<int, int> _billboards = new();
	readonly HashSet<int> _pivots = new();

	NifScene( NifFile file, int root )
	{
		File = file;
		Root = root;
	}

	/// <summary>The scene of a NIF (its first root), or null when it has none.</summary>
	public static NifScene Build( NifFile nif )
	{
		var children = new HashSet<int>( nif.Blocks.OfType<NifNode>().SelectMany( n => n.Children ) );
		var root = nif.Blocks.OfType<NifAVObject>().FirstOrDefault( b => !children.Contains( b.Index ) );
		if ( root is null )
			return null;
		var scene = new NifScene( nif, root.Index );
		scene.Visit( root, -1, 0 );
		scene.BindControllers();
		scene.BindManager( root );
		scene.FindPivots();
		return scene;
	}

	void Visit( NifAVObject obj, int parent, int depth )
	{
		if ( depth > 64 || _objects.ContainsKey( obj.Index ) || string.Equals( obj.Name, "EditorMarker", StringComparison.OrdinalIgnoreCase ) )
			return;
		_objects[obj.Index] = obj;
		_parents[obj.Index] = parent;
		_rest[obj.Index] = NifXform.From( obj );
		_order.Add( obj.Index );
		if ( obj is NifNode { BillboardMode: >= 0 } billboard )
			_billboards[obj.Index] = billboard.BillboardMode;
		if ( obj is NifParticleSystem particles && !(obj.Hidden && parent >= 0) )
			_particles.Add( particles );
		if ( obj is NifNode node )
			foreach ( int child in node.Children )
				if ( File.Get<NifAVObject>( child ) is { } next )
					Visit( next, obj.Index, depth + 1 );
	}

	NodeAnimation NodeFor( int index )
	{
		if ( !_nodeByIndex.TryGetValue( index, out var node ) )
		{
			_nodeByIndex[index] = node = new NodeAnimation { Node = index };
			_nodes.Add( node );
		}
		return node;
	}

	TextureAnimation TextureFor( NifTexturing property )
	{
		var existing = _textures.FirstOrDefault( t => t.Property == property.Index );
		if ( existing is not null ) return existing;
		var created = new TextureAnimation { Property = property.Index };
		created.Base = property.Transforms.Length > 0 && property.Transforms[0] is { } t0 ? t0 : NifTextureTransform.Identity;
		_textures.Add( created );
		return created;
	}

	MaterialAnimation MaterialFor( NifMaterial property )
	{
		var existing = _materials.FirstOrDefault( m => m.Property == property.Index );
		if ( existing is not null ) return existing;
		var created = new MaterialAnimation { Property = property.Index, Material = property };
		_materials.Add( created );
		return created;
	}

	IEnumerable<NifTimeController> Chain( int first )
	{
		var seen = new HashSet<int>();
		for ( int at = first; at >= 0 && seen.Add( at ) && File.Get<NifTimeController>( at ) is { } c; at = c.Next )
			yield return c;
	}

	/// <summary>The controllers on the scene's objects and on the properties they carry, as they run unmanaged.</summary>
	void BindControllers()
	{
		var properties = new HashSet<int>();
		foreach ( var obj in _objects.Values )
		{
			foreach ( var controller in Chain( obj.Controller ) )
			{
				if ( controller.ManagerControlled ) continue;
				switch ( controller )
				{
					case NifKeyframeController keyframe when TransformTrack( keyframe ) is { } track:
						var node = NodeFor( obj.Index );
						node.Transform = track;
						node.TransformTiming = NifTiming.Of( controller );
						break;
					case NifInterpController { Type: "NiVisController" } vis when NifBoolTrack.From( File, vis.InterpolatorRef ) is { } visibility:
						var visNode = NodeFor( obj.Index );
						visNode.Visibility = visibility;
						visNode.VisibilityTiming = NifTiming.Of( controller );
						break;
				}
			}
			foreach ( int p in obj.Properties )
				properties.Add( p );
		}

		foreach ( int index in properties.Order() )
		{
			switch ( File.Get<NifBlock>( index ) )
			{
				case NifTexturing texturing:
					foreach ( var controller in Chain( texturing.Controller ) )
						if ( !controller.ManagerControlled )
							BindTextureController( texturing, controller, NifTiming.Of( controller ), (controller as NifInterpController)?.InterpolatorRef ?? -1 );
					break;
				case NifMaterial material:
					foreach ( var controller in Chain( material.Controller ) )
						if ( !controller.ManagerControlled )
							BindMaterialController( material, controller, NifTiming.Of( controller ), (controller as NifInterpController)?.InterpolatorRef ?? -1 );
					break;
			}
		}
	}

	NifTrack TransformTrack( NifKeyframeController controller )
	{
		if ( controller.DataRef >= 0 && File.Get<NifTransformData>( controller.DataRef ) is { } old )
			return new NifAnimation.KeyTrack( old, null );
		return InterpolatorTrack( controller.InterpolatorRef );
	}

	NifTrack InterpolatorTrack( int interpolator ) => File.Get<NifBlock>( interpolator ) switch
	{
		NifTransformInterpolator t => new NifAnimation.KeyTrack( File.Get<NifTransformData>( t.DataRef ), t ),
		NifBSplineTransformInterpolator b when File.Get<NifBSplineData>( b.DataRef ) is { } data && File.Get<NifBSplineBasis>( b.BasisRef ) is { } basis
			=> new NifAnimation.BSplineTrack( b, data, basis.ControlPoints ),
		NifPathInterpolator path => NifPathTrack.From( File, path ),
		_ => null,
	};

	void BindTextureController( NifTexturing texturing, NifTimeController controller, NifTiming timing, int interpolator )
	{
		switch ( controller )
		{
			case NifTextureTransformController transform when !transform.ShaderMap && NifFloatTrack.From( File, interpolator ) is { } track:
				TextureFor( texturing ).Members.Add( new TextureMember( transform.Slot, transform.Operation, track, timing ) );
				break;
			case NifFlipController flip when NifFloatTrack.From( File, interpolator ) is { } track && flip.Sources.Length > 0:
				var sources = flip.Sources.Select( s => File.Get<NifSourceTexture>( s ) is { } source ? NifModel.TexturePath( source.FileName ) : null ).ToArray();
				TextureFor( texturing ).Flip = new TextureFlip( flip.Slot, sources, track, timing );
				break;
		}
	}

	void BindMaterialController( NifMaterial material, NifTimeController controller, NifTiming timing, int interpolator )
	{
		switch ( controller )
		{
			case NifMaterialColorController color when NifVectorTrack.From( File, interpolator ) is { } track:
				MaterialFor( material ).Members.Add( new MaterialMember( color.TargetColor, track, null, timing ) );
				break;
			case NifInterpController { Type: "NiAlphaController" } when NifFloatTrack.From( File, interpolator ) is { } track:
				MaterialFor( material ).Members.Add( new MaterialMember( -1, null, track, timing ) );
				break;
		}
	}

	/// <summary>The root's NiControllerManager: "Idle" (when it loops) and "SpecialIdle" play, else the first sequence's start holds.</summary>
	void BindManager( NifAVObject root )
	{
		var manager = Chain( root.Controller ).OfType<NifControllerManager>().FirstOrDefault();
		if ( manager is null )
			return;
		var sequences = manager.Sequences.Select( File.Get<NifControllerSequence> ).Where( s => s is not null ).ToList();
		if ( sequences.Count == 0 )
			return;
		var idle = sequences.FirstOrDefault( s => string.Equals( s.Name, "Idle", StringComparison.OrdinalIgnoreCase ) );
		var special = sequences.FirstOrDefault( s => string.Equals( s.Name, "SpecialIdle", StringComparison.OrdinalIgnoreCase ) );
		if ( idle is not null && idle.CycleType == 0 )
			BindSequence( idle, NifTiming.Of( idle ) );
		if ( special is not null )
			BindSequence( special, NifTiming.Of( special ) );
		if ( idle is null && special is null )
		{
			var first = sequences[0];
			BindSequence( first, NifTiming.Of( first ) with { Frequency = 0 } ); // posed at its begin time
		}
	}

	void BindSequence( NifControllerSequence sequence, NifTiming timing )
	{
		var palette = File.Blocks.OfType<NifStringPalette>().FirstOrDefault();
		string Text( NifControlledBlock b, string direct, int offset ) => direct ?? (File.Get<NifStringPalette>( b.PaletteRef ) ?? palette)?.At( offset );
		foreach ( var block in sequence.Blocks )
		{
			string nodeName = Text( block, block.NodeName, block.NodeNameOffset );
			string controllerType = Text( block, block.ControllerType, block.ControllerTypeOffset );
			string propertyType = Text( block, block.PropertyType, block.PropertyTypeOffset );
			if ( string.IsNullOrEmpty( nodeName ) ) continue;
			var target = _objects.Values.FirstOrDefault( o => string.Equals( o.Name, nodeName, StringComparison.OrdinalIgnoreCase ) );
			if ( target is null ) continue;
			int interpolator = block.InterpolatorRef;
			if ( string.IsNullOrEmpty( propertyType ) )
			{
				switch ( controllerType )
				{
					case "NiTransformController" or "NiKeyframeController" when InterpolatorTrack( interpolator ) is { } track:
						var node = NodeFor( target.Index );
						node.Transform = track;
						node.TransformTiming = timing;
						break;
					case "NiVisController" when NifBoolTrack.From( File, interpolator ) is { } visibility:
						var visNode = NodeFor( target.Index );
						visNode.Visibility = visibility;
						visNode.VisibilityTiming = timing;
						break;
				}
				continue;
			}
			var property = target.Properties.Select( File.Get<NifProperty> ).FirstOrDefault( p => p?.Type == propertyType );
			if ( property is null ) continue;
			var controller = Chain( property.Controller ).FirstOrDefault( c => c.Type == controllerType );
			if ( controller is null ) continue;
			if ( property is NifTexturing texturing ) BindTextureController( texturing, controller, timing, interpolator );
			else if ( property is NifMaterial material ) BindMaterialController( material, controller, timing, interpolator );
		}
	}

	void FindPivots()
	{
		foreach ( var node in _nodes )
			if ( node.Transform is not null || node.Visibility is not null )
				_pivots.Add( node.Node );
		foreach ( var index in _billboards.Keys )
			_pivots.Add( index );
	}

	/// <summary>The properties in force on an object: its own over its ancestors', by type.</summary>
	public Dictionary<string, NifProperty> PropertiesOf( int index )
	{
		var chain = new List<int>();
		for ( int at = index; at >= 0 && chain.Count < 128; at = _parents.GetValueOrDefault( at, -1 ) )
			chain.Add( at );
		var properties = new Dictionary<string, NifProperty>();
		for ( int i = chain.Count - 1; i >= 0; i-- )
			if ( _objects.TryGetValue( chain[i], out var obj ) )
				foreach ( int p in obj.Properties )
					if ( File.Get<NifProperty>( p ) is { } property )
						properties[property.Type] = property;
		return properties;
	}

	/// <summary>The camera, in the model's root space (game units): position and its forward, up and right directions.</summary>
	public readonly record struct Camera( Vector3 Position, Vector3 Forward, Vector3 Up, Vector3 Right );

	/// <summary>
	/// Poses the scene: every object's transform in the model's root space and whether it's shown (its own and its parents'
	/// visibility), with billboards turned to the camera as NiBillboardNode::RotateToCamera turns them.
	/// </summary>
	public void Evaluate( float appTime, float sinceStart, Camera? camera, Dictionary<int, NifXform> worlds, Dictionary<int, bool> visible )
	{
		worlds.Clear();
		visible.Clear();
		foreach ( int index in _order )
		{
			var local = _rest[index];
			bool shown = !_objects[index].Hidden || index == Root;
			if ( _nodeByIndex.TryGetValue( index, out var anim ) )
			{
				if ( anim.Transform is not null )
				{
					var pose = anim.Transform.Sample( anim.TransformTiming.Scale( appTime, sinceStart ) );
					local = new NifXform( pose.Translation ?? local.Translation, pose.Rotation ?? local.Rotation, pose.Scale ?? local.Scale );
				}
				if ( anim.Visibility is not null )
					shown = anim.Visibility.Sample( anim.VisibilityTiming.Scale( appTime, sinceStart ) );
			}
			int parent = _parents[index];
			var world = parent >= 0 ? worlds[parent] * local : local;
			if ( parent >= 0 && !visible[parent] ) shown = false;
			if ( camera is { } cam && _billboards.TryGetValue( index, out int mode ) )
				world = world with { Rotation = Quaternion.Normalize( world.Rotation * Face( world, mode, cam ) ) };
			worlds[index] = world;
			visible[index] = shown;
		}
	}

	/// <summary>The billboard's turn, in its own space, for each NiBillboardNode mode.</summary>
	static Quaternion Face( NifXform world, int mode, Camera camera )
	{
		var toLocal = Quaternion.Conjugate( world.Rotation );
		Vector3 c0, c1, c2;
		switch ( mode )
		{
			case 1: // rotate about up (the node's +Y)
			{
				var loc = Vector3.Transform( camera.Position - world.Translation, toLocal ) / world.Scale;
				float length = MathF.Sqrt( loc.X * loc.X + loc.Z * loc.Z );
				if ( length < 1e-12f ) return Quaternion.Identity;
				float x = loc.X / length, z = loc.Z / length;
				c0 = new Vector3( z, 0, -x ); c1 = Vector3.UnitY; c2 = new Vector3( x, 0, z );
				break;
			}
			case 5: // Bethesda's rotate about up: world axes, turned about +Z
			{
				var loc = (camera.Position - world.Translation) / world.Scale;
				float length = MathF.Sqrt( loc.X * loc.X + loc.Y * loc.Y );
				if ( length < 1e-12f ) return Quaternion.Identity;
				float x = loc.X / length, y = loc.Y / length;
				c0 = new Vector3( -y, x, 0 ); c1 = Vector3.UnitZ; c2 = new Vector3( x, y, 0 );
				return Quaternion.Normalize( toLocal * FromColumns( c0, c1, c2 ) );
			}
			case 2: // rigid face camera
			case 4:
			{
				var d = Vector3.Transform( -camera.Forward, toLocal );
				var u = Vector3.Transform( camera.Up, toLocal );
				var r = Vector3.Transform( camera.Right, toLocal );
				if ( mode == 4 ) (d, u, r) = TowardCenter( world, camera, toLocal );
				c0 = r; c1 = u; c2 = d;
				break;
			}
			default: // 0 always face camera, 3 always face center: up kept nearest the model's +Y
			{
				var d = Vector3.Transform( -camera.Forward, toLocal );
				var u = Vector3.Transform( camera.Up, toLocal );
				var r = Vector3.Transform( camera.Right, toLocal );
				if ( mode == 3 ) (d, u, r) = TowardCenter( world, camera, toLocal );
				float root = MathF.Sqrt( r.Y * r.Y + u.Y * u.Y );
				if ( root > 1e-6f )
				{
					float cos = u.Y / root, sin = -r.Y / root;
					c0 = cos * r + sin * u;
					c1 = -sin * r + cos * u;
					c2 = d;
				}
				else { c0 = -r; c1 = -u; c2 = d; }
				break;
			}
		}
		return FromColumns( c0, c1, c2 );
	}

	static (Vector3 D, Vector3 U, Vector3 R) TowardCenter( NifXform world, Camera camera, Quaternion toLocal )
	{
		var d = camera.Position - world.Translation;
		if ( d.LengthSquared() < 1e-12f ) d = -camera.Forward;
		d = Vector3.Normalize( d );
		var r = Vector3.Cross( camera.Up, d );
		r = r.LengthSquared() > 1e-12f ? Vector3.Normalize( r ) : camera.Right;
		var u = Vector3.Cross( d, r );
		return (Vector3.Transform( d, toLocal ), Vector3.Transform( u, toLocal ), Vector3.Transform( r, toLocal ));
	}

	static Quaternion FromColumns( Vector3 c0, Vector3 c1, Vector3 c2 ) =>
		new NifModel.Transform( Vector3.Zero, [c0.X, c1.X, c2.X, c0.Y, c1.Y, c2.Y, c0.Z, c1.Z, c2.Z], 1 ).Rotation;

	/// <summary>
	/// A texturing property's base-map transform at a time, as the affine map (u', v') = (R0·(u, v, 1), R1·(u, v, 1)) that
	/// NiTextureTransform::UpdateMatrix builds for its method (Maya or Max).
	/// </summary>
	public static (Vector3 Row0, Vector3 Row1) TextureMatrix( TextureAnimation texture, float appTime, float sinceStart )
	{
		var t = texture.Base;
		var translation = t.Translation;
		var scale = t.Scale;
		float rotation = t.Rotation;
		foreach ( var member in texture.Members )
		{
			if ( member.Slot != 0 ) continue;
			float value = member.Track.Sample( member.Timing.Scale( appTime, sinceStart ) );
			switch ( member.Operation )
			{
				case 0: translation.X = value; break;
				case 1: translation.Y = value; break;
				case 2: rotation = value; break;
				case 3: scale.X = value; break;
				case 4: scale.Y = value; break;
			}
		}
		return Matrix( new NifTextureTransform( translation, scale, rotation, t.Method, t.Center ) );
	}

	public static (Vector3 Row0, Vector3 Row1) Matrix( NifTextureTransform t )
	{
		float c = MathF.Cos( t.Rotation ), s = MathF.Sin( t.Rotation );
		Vector2 tr = t.Translation, sc = t.Scale, ce = t.Center;
		if ( t.Method == 1 ) // Max
		{
			// columns: (sx c, -sy s), (sx s, sy c), translation
			float tx = ce.X + sc.X * (c * (-ce.X - tr.X) + s * (-ce.Y + tr.Y));
			float ty = ce.Y + sc.Y * (-s * (-ce.X - tr.X) + c * (-ce.Y + tr.Y));
			return (new Vector3( sc.X * c, sc.X * s, tx ), new Vector3( -sc.Y * s, sc.Y * c, ty ));
		}
		// Maya: columns (c sx, s sx), (-s sy, c sy), translation
		float mx = (tr.X - ce.X) * c + (tr.Y - ce.Y) * -s + ce.X;
		float my = (tr.X - ce.X) * s + (tr.Y - ce.Y) * c + ce.Y;
		return (new Vector3( c * sc.X, -s * sc.Y, mx ), new Vector3( s * sc.X, c * sc.Y, my ));
	}

	/// <summary>An NiFlipController's texture index at a time (the value plus a hundredth, truncated, as the game rounds it).</summary>
	public static int FlipIndex( TextureFlip flip, float appTime, float sinceStart )
	{
		float value = flip.Track.Sample( flip.Timing.Scale( appTime, sinceStart ) );
		int index = (int)(value + 0.01f);
		return Math.Clamp( index, 0, flip.Sources.Length - 1 );
	}

	/// <summary>A material's animated values at a time: emissive and diffuse colours and alpha (null where not animated).</summary>
	public static (Vector3? Ambient, Vector3? Diffuse, Vector3? Emissive, float? Alpha) MaterialValues( MaterialAnimation material, float appTime, float sinceStart )
	{
		Vector3? ambient = null, diffuse = null, emissive = null;
		float? alpha = null;
		foreach ( var member in material.Members )
		{
			float t = member.Timing.Scale( appTime, sinceStart );
			if ( member.Alpha is not null ) { alpha = member.Alpha.Sample( t ); continue; }
			var color = Vector3.Clamp( member.Color.Sample( t ), Vector3.Zero, Vector3.One );
			switch ( member.Target )
			{
				case 0: ambient = color; break;
				case 1: diffuse = color; break;
				case 3: emissive = color; break;
			}
		}
		return (ambient, diffuse, emissive, alpha);
	}
}

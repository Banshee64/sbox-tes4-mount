using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Oblivion.Formats.World;
using Sandbox;

namespace Sandbox.Mounting.Oblivion;

/// <summary>
/// The game's models listed as mounted resources, for the spawn menu and the asset browser: every placeable NIF under
/// Meshes (as meshes/&lt;folder&gt;/&lt;name&gt;, no extension) and every TREE grown with its first seed (as trees/&lt;editor id&gt;).
/// Decoded off the main thread, built on it.
/// </summary>
static class ModelResources
{
	/// <summary>Mesh folders of things one can place. Characters and creatures are skinned parts that need a skeleton.</summary>
	static readonly string[] Folders =
	[
		"architecture", "dungeons", "clutter", "rocks", "plants", "furniture", "lights", "oblivion",
		"weapons", "armor", "clothes", "staffs",
	];

	public static int Register( MountContext context, OblivionMount mount )
	{
		int count = 0;
		foreach ( var folder in Folders )
		{
			foreach ( var file in mount.Archives.Under( "meshes/" + folder ) )
			{
				var path = file.Path;
				if ( !path.EndsWith( ".nif", StringComparison.Ordinal ) )
					continue;
				var name = System.IO.Path.GetFileNameWithoutExtension( path );
				if ( name.EndsWith( "_far", StringComparison.Ordinal ) || name.StartsWith( "marker", StringComparison.Ordinal ) )
					continue; // distant LOD stand-ins and editor markers
				context.Add( ResourceType.Model, path[..^4], new NifModelLoader( path.Replace( '/', '\\' ) ) );
				count++;
			}
		}

		foreach ( var tree in Trees.Read( mount.Master ).Values )
		{
			if ( string.IsNullOrEmpty( tree.EditorId ) || !mount.Archives.TryGet( tree.SpeedTreePath, out _ ) )
				continue;
			context.Add( ResourceType.Model, "trees/" + tree.EditorId.ToLowerInvariant(), new TreeModelLoader( tree ) );
			count++;
		}
		// Creatures and characters three ways: a ragdoll model for the spawn list (posing), the animated model (hidden from
		// the spawn list), and an NPC menu prefab standing in its idle
		var actors = new List<(string Kind, string EditorId, string Name, Func<bool, ActorModelLoader> Loader, CreatureRecord Creature, uint Npc)>();
		// a remount starts from nothing: the last mount's records and the caches built from them go
		OblivionActors.Reset();
		var settings = GameSettings.ReadFloats( mount.Master );
		var movement = new ActorMovement( settings );
		OblivionActors.Settings = settings;
		OblivionActors.Movement = movement;
		OblivionActors.FactionReactions = Creatures.ReadFactionReactions( mount.Master );
		var sounds = Sounds.Read( mount.Master );
		OblivionActors.Sounds = sounds;
		OblivionActors.SoundsByEditorId = sounds.Values.Where( s => !string.IsNullOrEmpty( s.EditorId ) )
			.GroupBy( s => s.EditorId, StringComparer.OrdinalIgnoreCase ).ToDictionary( g => g.Key, g => g.Last(), StringComparer.OrdinalIgnoreCase );
		foreach ( var package in PackageRecord.Read( mount.Master ).Values ) OblivionActors.Packages[package.FormId] = package;
		var leveled = LeveledCreature.Read( mount.Master );
		foreach ( var list in leveled.Values ) OblivionActors.Leveled[list.FormId] = list;
		var items = OblivionActors.Items = Equipment.Read( mount.Master, settings );
		var characters = Characters.Read( mount.Master, items );
		foreach ( var stats in NpcStatsReader.Read( mount.Master, OblivionTargets.PlayerLevel, settings ).Values )
		{
			OblivionActors.Characters[stats.FormId] = ActorStats.From( stats );
			// its default outfit, leveled lists expanded at min(player, NPC level) as the game does; the game rolls them per
			// reference, here once per NPC (seeded by its form ID) since each NPC's model is built once
			try
			{
				var resolved = Equipment.Resolve( items, stats.Items, Equipment.LeveledItemLevel( stats, OblivionTargets.PlayerLevel ), new Random( (int)stats.FormId ) );
				OblivionActors.Outfits[stats.FormId] = Equipment.Outfit( items, resolved, stats );
			}
			catch ( Exception e ) { OblivionLog.Error( $"outfit for {stats.EditorId}", e ); }
		}
		// each actor's two models (ragdoll and animated) share one decoding of its skeleton and parts
		foreach ( var npc in characters.Npcs.Values )
			if ( !string.IsNullOrEmpty( npc.EditorId ) && characters.Races.ContainsKey( npc.Race ) && mount.Archives.TryGet( npc.Skeleton, out _ ) )
			{
				var body = new ActorBody();
				actors.Add( ("npcs", npc.EditorId, npc.Name, animated => new NpcModelLoader( npc, characters, animated, body ), null, npc.FormId) );
			}
		foreach ( var creature in Creatures.Read( mount.Master ).Values )
		{
			OblivionActors.Creatures[creature.FormId] = creature;
			if ( !string.IsNullOrEmpty( creature.EditorId ) && creature.Parts.Length > 0 && mount.Archives.TryGet( creature.Skeleton, out _ ) )
			{
				var body = new ActorBody();
				actors.Add( ("creatures", creature.EditorId, creature.Name, animated => new CreatureModelLoader( creature, animated, body ), creature, 0) );
			}
		}
		// leveled lists in the menu stand in for the creatures they pick from (each spawn picks one)
		var menuLeveled = leveled.Values.Where( l => MenuActors.Contains( l.EditorId ) ).ToList();
		var leveledMembers = menuLeveled.SelectMany( l => l.Entries ).ToHashSet();

		var shared = actors.Where( a => MenuActors.Contains( a.EditorId ) ).GroupBy( a => Slug( a.Name ) ).Where( g => g.Count() > 1 ).Select( g => g.Key ).ToHashSet();
		foreach ( var (kind, editorId, name, loader, creature, npcId) in actors )
		{
			var id = editorId.ToLowerInvariant();
			context.Add( ResourceType.Model, $"{kind}/{id}", loader( false ) );
			var animated = loader( true );
			animated.Flags |= ResourceFlags.DeveloperOnly;
			if ( creature is not null ) OblivionActors.AnimatedModels[creature.FormId] = animated;
			if ( MenuActors.Contains( editorId ) || creature is not null && leveledMembers.Contains( creature.FormId ) ) animated.PrepareInBackground( mount );
			foreach ( var list in menuLeveled.Where( l => creature is not null && l.Entries.FirstOrDefault() == creature.FormId ) )
			{
				// the list's prefab shows (and starts as) its first creature
				var listPrefab = new ActorPrefab( string.IsNullOrWhiteSpace( name ) ? list.EditorId : name, $"animated/{kind}/{id}", animated, creature, movement, OblivionActors.LeveledTag( list.FormId ) );
				listPrefab.Tags.Add( "npc" );
				context.Add( ResourceType.PrefabFile, $"entities/npcs/{(Slug( name ) is { Length: > 0 } listSlug ? listSlug : Slug( list.EditorId ))}.prefab", listPrefab );
			}
			context.Add( ResourceType.Model, $"animated/{kind}/{id}", animated );
			count++;

			if ( !MenuActors.Contains( editorId ) ) continue;
			var slug = Slug( name );
			var title = string.IsNullOrWhiteSpace( name ) ? editorId : shared.Contains( slug ) ? $"{name} ({editorId})" : name;
			var file = string.IsNullOrEmpty( slug ) ? id : shared.Contains( slug ) ? $"{slug}_{id}" : slug;
			var prefab = new ActorPrefab( title, $"animated/{kind}/{id}", animated, creature, movement,
				creature is not null ? OblivionActors.CreatureTag( creature.FormId ) : OblivionActors.NpcTag( npcId ) );
			prefab.Tags.Add( "npc" );
			context.Add( ResourceType.PrefabFile, $"entities/npcs/{file}.prefab", prefab );
		}
		return count;
	}

	/// <summary>The NPC menu's actors for now, a few common ones to test with: the rest come later.</summary>
	static readonly HashSet<string> MenuActors = new( StringComparer.OrdinalIgnoreCase )
	{
		"ImperialLegionSoldier", "ImperialLegionForester", "BanditHighwayman01", "ArenaFan1", "CreatureRat", "CreatureWolfTimber", "Martin", "UrielSeptim",
		"CreatureMudCrab", "LL0ZombieVariant",
		// approved in the creature sheet (2026-12-20): melee only, no weapons or magic
		"CreatureBearBlack", "CreatureBearBrown", "CreatureBoar", "CreatureDeerBuck", "CreatureDeerDoe", "CreatureDog", "CreatureWolf",
		"CreatureHorseBay", "CreatureHorseChestnut", "CreatureHorsePaint", "CreatureMountainLion", "CreatureOgre", "CreatureSheep",
		"CreatureSheepRam", "CreatureTroll", "CreatureClannfear", "LL0ZombieDreadVariant", "LL0ZombieHeadlessVariant",
	};

	/// <summary>A name as a file name the NPC menu turns back into its title: lower case words joined by underscores.</summary>
	static string Slug( string name ) => string.Join( '_', new string( (name ?? "").ToLowerInvariant().Select( c => char.IsLetterOrDigit( c ) ? c : ' ' ).ToArray() )
		.Split( ' ', StringSplitOptions.RemoveEmptyEntries ) );

	/// <summary>
	/// An actor's animations as the game loads them (BuildKFFileList, Animation::AddSpecialAnimations): every .kf directly in
	/// the skeleton's folder, then special ones, each replacing the one of its name before the first '_'. Named by file,
	/// idle first.
	/// </summary>
	public static List<(string Name, string Path)> Animations( OblivionMount mount, string folder, IEnumerable<string> special )
	{
		var byName = new Dictionary<string, string>( StringComparer.OrdinalIgnoreCase );
		var slashed = folder.Replace( '\\', '/' ).TrimEnd( '/' );
		foreach ( var file in mount.Archives.Under( slashed ) )
		{
			var rest = file.Path[(slashed.Length + 1)..];
			if ( rest.Contains( '/' ) || !rest.EndsWith( ".kf", StringComparison.Ordinal ) ) continue;
			byName[rest[..^3]] = file.Path;
		}
		foreach ( var path in special )
		{
			if ( !mount.Archives.TryGet( path, out _ ) ) continue;
			var name = System.IO.Path.GetFileNameWithoutExtension( path.Replace( '\\', '/' ) );
			int cut = name.IndexOf( '_' );
			byName[cut > 0 ? name[..cut] : name] = path;
		}
		return byName.OrderBy( p => p.Key == "idle" ? 0 : 1 ).ThenBy( p => p.Key ).Select( p => (p.Key, p.Value) ).ToList();
	}
}

/// <summary>Decodes a model on a worker thread and builds it on the main thread.</summary>
abstract class PreparedModelLoader : ResourceLoader<OblivionMount>
{
	protected abstract PreparedModel Prepare( OblivionMount mount );

	protected override object Load()
	{
		var mount = Host;
		if ( mount is null ) return null;
		ThreadCheck.MainOnly( "model Load" );
		var prepared = Prepare( mount );
		return prepared is null ? null : CellObjects.BuildForBrowsing( mount, prepared, Path );
	}

	protected override async Task<object> LoadAsync()
	{
		var mount = Host;
		if ( mount is null ) return null;
		var prepared = await mount.RunWorker( _ => Prepare( mount ) );
		if ( prepared is null ) return null;
		await GameTask.MainThread();
		return CellObjects.BuildForBrowsing( mount, prepared, Path );
	}
}

/// <summary>A NIF from the archives as a model (its parts, collision and materials as placed objects get them).</summary>
sealed class NifModelLoader( string archivePath ) : PreparedModelLoader
{
	protected override PreparedModel Prepare( OblivionMount mount ) => CellObjects.PrepareForBrowsing( mount, archivePath );
}

/// <summary>A TREE grown from its SpeedTree file with its first seed.</summary>
sealed class TreeModelLoader( TreeRecord tree ) : PreparedModelLoader
{
	protected override PreparedModel Prepare( OblivionMount mount ) => CellObjects.PrepareTreeForBrowsing( mount, tree );
}

/// <summary>
/// An actor's decoded skeleton, skinned parts and ragdoll, which its ragdoll model and its animated model share: decoded
/// once for both, and let go once both models are built.
/// </summary>
sealed class ActorBody
{
	readonly object _gate = new();
	Lazy<PreparedActor> _body;
	int _unbuilt = 2;

	public PreparedActor Get( Func<PreparedActor> prepare )
	{
		Lazy<PreparedActor> body;
		lock ( _gate ) body = _body ??= new Lazy<PreparedActor>( prepare );
		return body.Value;
	}

	/// <summary>One of the two models is built (each reports once).</summary>
	public void Built()
	{
		lock ( _gate )
			if ( --_unbuilt <= 0 ) _body = null;
	}
}

/// <summary>Builds a prepared actor on the main thread from one decoded on a worker thread.</summary>
abstract class ActorModelLoader( bool animated, ActorBody body ) : ResourceLoader<OblivionMount>
{
	/// <summary>With the game's animations baked in (the NPC menu's models), or none (the spawn list's ragdolls).</summary>
	protected bool Animated => animated;

	/// <summary>The actor without animations: skeleton, skinned parts, ragdoll.</summary>
	protected abstract PreparedActor PrepareBody( OblivionMount mount );

	/// <summary>The animations its animated model bakes.</summary>
	protected abstract IEnumerable<(string Name, string Path)> Animations( OblivionMount mount );

	PreparedActor Prepare( OblivionMount mount )
	{
		var prepared = body.Get( () => PrepareBody( mount ) );
		return Animated && prepared is not null ? ActorModels.WithAnimations( mount, prepared, Animations( mount ) ) : prepared;
	}

	PreparedActor TryPrepare( OblivionMount mount )
	{
		try { return Prepare( mount ); }
		catch ( Exception e ) { OblivionLog.Error( Path, e ); return null; }
	}

	// The decoding and baking run once on a worker thread; the model is built once on the main thread and kept, so the NPC
	// menu's prefab and the engine's own request for the model get the same one
	readonly object _gate = new();
	Task<PreparedActor> _preparing;
	Model _built;

	/// <summary>Starts decoding on a worker thread now, so building later only assembles the model.</summary>
	public void PrepareInBackground( OblivionMount mount )
	{
		if ( _built is null ) Preparing( mount );
	}

	Task<PreparedActor> Preparing( OblivionMount mount )
	{
		lock ( _gate ) return _preparing ??= mount.RunWorker( _ => TryPrepare( mount ) );
	}

	/// <summary>Builds the model once (main thread); the decoded data is let go after, the model keeps what it needs.</summary>
	Model Finish( OblivionMount mount, PreparedActor actor )
	{
		if ( _built is not null ) return _built;
		_built = ActorModels.Build( mount, actor, Path );
		lock ( _gate ) _preparing = null;
		body.Built();
		return _built;
	}

	/// <summary>
	/// The model, built on the calling (main) thread if it hasn't been: it waits only for the worker's decoding, never for the
	/// main thread, so a synchronous load (PrefabFile.Load from the NPC menu) can't deadlock.
	/// </summary>
	public Model BuildNow()
	{
		if ( _built is not null ) return _built;
		var mount = Host;
		if ( mount is null ) return null;
		ThreadCheck.MainOnly( "actor BuildNow" );
		var actor = Preparing( mount ).GetAwaiter().GetResult();
		return actor is null ? null : Finish( mount, actor );
	}

	public async Task<Model> BuildAsync()
	{
		if ( _built is not null ) return _built;
		var mount = Host;
		if ( mount is null ) return null;
		var actor = await Preparing( mount );
		if ( actor is null ) return null;
		await GameTask.MainThread();
		return Finish( mount, actor );
	}

	protected override object Load() => BuildNow();

	protected override async Task<object> LoadAsync() => await BuildAsync();
}

/// <summary>A creature: its skeleton, NIFZ parts and animations, looping idle when spawned.</summary>
sealed class CreatureModelLoader( CreatureRecord creature, bool animated, ActorBody body ) : ActorModelLoader( animated, body )
{
	protected override PreparedActor PrepareBody( OblivionMount mount ) => ActorModels.PrepareBody( mount, creature.EditorId, creature.Skeleton,
		creature.Parts.Select( p => new ActorModels.PartSource( p ) ) );

	protected override IEnumerable<(string Name, string Path)> Animations( OblivionMount mount ) =>
		ModelResources.Animations( mount, creature.Folder, creature.SpecialAnimations );
}

/// <summary>
/// A character as BipedAnim and FaceGen assemble one, without FaceGen morphs: the race's body parts (skin shapes given the
/// race's body textures), each worn ARMO/CLOT in the NPC's inventory replacing the parts in the slots it fills, the race's
/// head (its generic face) with ears, mouth, teeth, tongue and eyes, and the NPC's hair; a worn head item hides the face,
/// a hair-slot item the hair and ears.
/// </summary>
sealed class NpcModelLoader( NpcRecord npc, CharacterData data, bool animated, ActorBody body ) : ActorModelLoader( animated, body )
{
	/// <summary>The animations a standing character needs: idles and moving, not the ~200 attack, cast and block sets.</summary>
	static readonly HashSet<string> StandingAnimations = new( StringComparer.Ordinal )
	{
		"idle", "forward", "fastforward", "backward", "fastbackward", "left", "right", "fastleft", "fastright", "turnleft", "turnright",
		"handtohandidle", "onehandidle", "twohandidle", "bowidle", "staffidle", "torchidle", "sneakidle", "sneakforward", "swimidle", "swimforward",
		// characters walk with the "walk" groups (weapon away) and the "handtohand" ones (fists up), as the game names them
		"walkforward", "walkfastforward", "walkbackward", "walkfastbackward", "walkleft", "walkright", "walkturnleft", "walkturnright",
		"handtohandforward", "handtohandfastforward", "handtohandbackward", "handtohandfastbackward", "handtohandleft", "handtohandright",
		"handtohandturnleft", "handtohandturnright", "handtohandequip", "handtohandunequip", "handtohandrecoil", "handtohandstagger",
		"handtohandattackleft", "handtohandattackright", "handtohandattackpower", "handtohandattackforwardpower", "handtohandattackbackpower",
		"handtohandattackleftpower", "handtohandattackrightpower", "handtohandblockidle", "handtohandblockhit",
	};

	/// <summary>The melee sets this character fights with (moving, attacks, blocks, equipping, recoil; not the torch-holding
	/// variants): its fists, and the set of the weapon its outfit gives it (onehand or twohand), as its brain picks it.</summary>
	static bool IsMeleeSet( string name, string weaponSet ) =>
		(name.StartsWith( "handtohand", StringComparison.Ordinal ) || name.StartsWith( weaponSet, StringComparison.Ordinal ))
		&& !name.Contains( "torch", StringComparison.Ordinal );

	/// <summary>Forgets the last mount's FaceGen age control and part frames.</summary>
	public static void Reset()
	{
		_ageControl = null;
		_frames.Clear();
	}

	/// <summary>
	/// The turn FaceGen gives geometry it has morphed (BSFaceGenManager, BipedAnim's helmet morph: MakeYRotation(−π/2) on the
	/// shape): its meshes are in FaceGen's frame, x across the face and z up, which the turn puts into Bip01 Head's axes.
	/// </summary>
	static readonly float[] FaceRotation = [0, 0, 1, 0, 1, 0, -1, 0, 0];

	/// <summary>
	/// Whether a head part, hair or helmet needs FaceGen's turn. The game always draws such parts from FaceGen's output, in
	/// FaceGen's frame, and turns it. Without FaceGen the NIF's own vertices are drawn, and NIFs disagree: eyes, human ears,
	/// hair and helmets are stored in FaceGen's frame (as their .tri base mesh is), while mouths, teeth, tongues and
	/// Khajiit ears are stored already turned into the bone's axes. So: turn a part with a FaceGen model (.egm) whose NIF
	/// lies where its .tri's base mesh does, or that has no .tri (helmets).
	/// </summary>
	static float[] FaceGenTurn( OblivionMount mount, string path ) => FaceFrame( mount, path ) == Frame.FaceGen ? FaceRotation : null;

	enum Frame { None, FaceGen, PreTurned, Skinned }

	/// <summary>Each part's frame, worked out once: many characters share their head parts and hair.</summary>
	static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Frame> _frames = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>Which frame a part's NIF is in: not a FaceGen part, FaceGen's (as its .tri), already turned, or skinned (model space, FaceGen's axes).</summary>
	static Frame FaceFrame( OblivionMount mount, string path ) =>
		path is null ? Frame.None : _frames.GetOrAdd( path, p => ReadFaceFrame( mount, p ) );

	static Frame ReadFaceFrame( OblivionMount mount, string path )
	{
		if ( path is null || !mount.Archives.TryGet( System.IO.Path.ChangeExtension( path, ".egm" ), out _ ) ) return Frame.None;
		try
		{
			var nif = global::Oblivion.Formats.Nif.NifFile.Read( mount.Archives.Read( path ) );
			var model = global::Oblivion.Formats.Nif.NifModel.Build( nif );
			var points = model.Parts.Where( p => p.Bones is not { Length: > 0 } ).SelectMany( p => p.Positions ).ToList();
			if ( points.Count == 0 ) return Frame.Skinned;
			var tri = System.IO.Path.ChangeExtension( path, ".tri" );
			if ( !mount.Archives.TryGet( tri, out _ ) ) return Frame.FaceGen;
			var bytes = mount.Archives.Read( tri );
			int count = bytes.Length >= 64 && System.Text.Encoding.ASCII.GetString( bytes, 0, 5 ) == "FRTRI" ? BitConverter.ToInt32( bytes, 8 ) : 0;
			if ( count <= 0 || 64 + count * 12 > bytes.Length ) return Frame.FaceGen;
			var triMin = new System.Numerics.Vector3( float.MaxValue ); var triMax = new System.Numerics.Vector3( float.MinValue );
			for ( int i = 0; i < count; i++ )
			{
				var v = new System.Numerics.Vector3( BitConverter.ToSingle( bytes, 64 + i * 12 ), BitConverter.ToSingle( bytes, 68 + i * 12 ), BitConverter.ToSingle( bytes, 72 + i * 12 ) );
				triMin = System.Numerics.Vector3.Min( triMin, v ); triMax = System.Numerics.Vector3.Max( triMax, v );
			}
			var min = points.Aggregate( System.Numerics.Vector3.Min ); var max = points.Aggregate( System.Numerics.Vector3.Max );
			float off = (min - triMin).Length() + (max - triMax).Length();
			return off < 0.1f * Math.Max( (triMax - triMin).Length(), 1 ) ? Frame.FaceGen : Frame.PreTurned;
		}
		catch { return Frame.FaceGen; }
	}

	/// <summary>
	/// FaceGen's geometry morph for a part (BSFaceGenModel::ApplyCoordinateToExistingMesh): its .egm's modes weighted by the
	/// NPC's and race's coordinates summed, added to the NIF's vertices (the first geometry the .egm covers). A part stored
	/// already turned gets its offsets turned the same way.
	/// </summary>
	Func<global::Oblivion.Formats.Nif.NifFile, ActorModels.FaceShapes> Morph( OblivionMount mount, string path, float[] symmetric, float[] asymmetric )
	{
		var egmPath = path is null ? null : System.IO.Path.ChangeExtension( path, ".egm" );
		if ( egmPath is null || !mount.Archives.TryGet( egmPath, out _ ) ) return null;
		var triPath = System.IO.Path.ChangeExtension( path, ".tri" );
		// offsets as stored: a part's own vertices are its .tri's (a part stored already turned has the turn on its node,
		// which carries the offsets along with the vertices)
		System.Numerics.Vector3 Turn( System.Numerics.Vector3 d ) => d;
		return nif =>
		{
			var egm = global::Oblivion.Formats.FaceGen.EgmFile.Read( mount.Archives.Read( egmPath ) );
			var data = nif.Blocks.OfType<global::Oblivion.Formats.Nif.NifGeometryData>().FirstOrDefault( d => d.Vertices is not null && d.VertexCount <= egm.VertexCount );
			if ( data is null ) return null;
			int count = data.Vertices.Length;
			// all the .egm's vertices: the mesh's, then the .tri's modifier replacements, which take the face too
			var offsets = egm.Offsets( symmetric, asymmetric, egm.VertexCount );
			var vertices = (System.Numerics.Vector3[])data.Vertices.Clone();
			for ( int i = 0; i < count; i++ ) vertices[i] += Turn( offsets[i] );
			data.Vertices = vertices;
			return mount.Archives.TryGet( triPath, out _ ) ? FacialShapes( mount.Archives.Read( triPath ), offsets, count, data, Turn ) : null;
		};
	}

	/// <summary>
	/// A part's facial shapes from its .tri, as faceposer morphs: expressions, brows, visemes, blinks, squints and looks.
	/// Differential morphs are offsets as stored; a modifier's are its replacement vertices less the ones they replace, both
	/// with the face applied. Left/right pairs are named <c>…_left</c>/<c>…_right</c> for the faceposer's balance sliders.
	/// </summary>
	static ActorModels.FaceShapes FacialShapes( byte[] bytes, System.Numerics.Vector3[] face, int count, global::Oblivion.Formats.Nif.NifGeometryData data,
		Func<System.Numerics.Vector3, System.Numerics.Vector3> turn )
	{
		global::Oblivion.Formats.FaceGen.TriFile tri;
		try { tri = global::Oblivion.Formats.FaceGen.TriFile.Read( bytes ); } catch { return null; }
		if ( tri.VertexCount != count ) return null;
		System.Numerics.Vector3 Face( int i ) => i < face.Length ? face[i] : default;
		var shapes = new List<(string, System.Numerics.Vector3[])>();
		foreach ( var (name, scale, raw) in tri.Differences )
		{
			if ( FacialName( name ) is not { } shown ) continue;
			var offsets = new System.Numerics.Vector3[count];
			for ( int i = 0; i < count; i++ ) offsets[i] = turn( new System.Numerics.Vector3( raw[i * 3], raw[i * 3 + 1], raw[i * 3 + 2] ) * scale );
			shapes.Add( (shown, offsets) );
		}
		foreach ( var (name, indices, first) in tri.Modifiers )
		{
			if ( FacialName( name ) is not { } shown ) continue;
			var offsets = new System.Numerics.Vector3[count];
			for ( int k = 0; k < indices.Length; k++ )
			{
				int v = indices[k];
				if ( v < 0 || v >= count ) continue;
				offsets[v] = turn( (tri.Vertices[first + k] + Face( first + k )) - (tri.Vertices[v] + Face( v )) );
			}
			shapes.Add( (shown, offsets) );
		}
		return shapes.Count > 0 ? new ActorModels.FaceShapes( data, shapes ) : null;
	}

	/// <summary>The morph name a .tri shape gets, or null to leave it out (the Disp* dialogue variants, vampire and hair morphs).</summary>
	static string FacialName( string name )
	{
		if ( name.StartsWith( "Disp", StringComparison.Ordinal ) || name is "VampireMorph" or "HairMorph" ) return null;
		if ( name.StartsWith( "Look", StringComparison.Ordinal ) ) return name; // directions, not sides
		// the faceposer's handles look for these names (eyeBlink_L, browDown_L, …); _L/_R pair them on one slider
		string side = name.EndsWith( "Left", StringComparison.Ordinal ) ? "L" : name.EndsWith( "Right", StringComparison.Ordinal ) ? "R" : null;
		if ( side is null ) return name;
		var stem = name[..^(side == "L" ? 4 : 5)];
		return stem switch
		{
			"Blink" => $"eyeBlink_{side}",
			"Squint" => $"eyeSquint_{side}",
			"BrowUp" => $"browOuterUp_{side}",
			"BrowDown" => $"browDown_{side}",
			"BrowIn" => $"browIn_{side}",
			_ => $"{stem}_{side}",
		};
	}

	/// <summary>facegen\si.ctl's age control, read once.</summary>
	static global::Oblivion.Formats.FaceGen.FaceGenAge _ageControl;
	static global::Oblivion.Formats.FaceGen.FaceGenAge AgeControl( OblivionMount mount )
	{
		if ( _ageControl is null && mount.Archives.TryGet( @"facegen\si.ctl", out _ ) )
			try { _ageControl = global::Oblivion.Formats.FaceGen.FaceGenAge.Read( mount.Archives.Read( @"facegen\si.ctl" ) ); } catch { }
		return _ageControl;
	}

	static float[] Sum( float[] a, float[] b, int length )
	{
		var result = new float[length];
		for ( int i = 0; i < length; i++ ) result[i] = (a is not null && i < a.Length ? a[i] : 0) + (b is not null && i < b.Length ? b[i] : 0);
		return result;
	}

	protected override IEnumerable<(string Name, string Path)> Animations( OblivionMount mount )
	{
		var weaponSet = OblivionCreatureNpc.WeaponSetFor( OblivionActors.Outfits.TryGetValue( npc.FormId, out var outfit ) ? outfit.Weapon : null );
		return ModelResources.Animations( mount, Characters.AnimationFolder, npc.SpecialAnimations )
			.Where( a => StandingAnimations.Contains( a.Name ) || IsMeleeSet( a.Name, weaponSet ) );
	}

	protected override PreparedActor PrepareBody( OblivionMount mount )
	{
		var race = data.Races[npc.Race];
		int sex = npc.Female ? 1 : 0;
		var slots = new ActorModels.PartSource?[16];
		var skin = race.BodyTextures[sex];
		string SkinTexture( global::Oblivion.Formats.Nif.NifMeshPart part )
		{
			if ( !string.Equals( part.MaterialName, "skin", StringComparison.OrdinalIgnoreCase ) || part.Name is null ) return null;
			var name = part.Name;
			int body = name.StartsWith( "UpperBody", StringComparison.OrdinalIgnoreCase ) || name.StartsWith( "Arms", StringComparison.OrdinalIgnoreCase ) ? 0
				: name.StartsWith( "LowerBody", StringComparison.OrdinalIgnoreCase ) ? 1
				: name.StartsWith( "Hand", StringComparison.OrdinalIgnoreCase ) ? 2
				: name.StartsWith( "Foot", StringComparison.OrdinalIgnoreCase ) ? 3
				: name.StartsWith( "Tail", StringComparison.OrdinalIgnoreCase ) ? 4 : -1;
			return body >= 0 && skin[body] is { } texture && mount.Archives.TryGet( texture, out _ ) ? texture : null;
		}

		// the naked body (BipedAnim::InitNaked): fixed meshes per sex, the race's tail
		for ( int i = 0; i < 4; i++ )
		{
			var path = $"meshes\\characters\\_male\\{(npc.Female ? Characters.FemaleBody : Characters.MaleBody)[i]}.nif";
			if ( !mount.Archives.TryGet( path, out _ ) ) path = $"meshes\\characters\\_male\\{Characters.MaleBody[i]}.nif";
			slots[Characters.UpperBody + i] = new ActorModels.PartSource( path, SkinTexture );
		}
		if ( (race.Tails[sex] ?? race.Tails[1 - sex]) is { } tail )
			slots[Characters.Tail] = new ActorModels.PartSource( tail, SkinTexture );

		// worn equipment (BipedAnim::SetBipedPart): its default outfit as the game equips it (leveled lists resolved), else
		// its inventory in order; the first item for a slot wins and empties every slot it fills
		int worn = 0;
		var wornItems = OblivionActors.Outfits.TryGetValue( npc.FormId, out var outfit ) ? outfit.Worn : npc.Items.Select( i => i.Item ).ToList();
		foreach ( var item in wornItems )
		{
			if ( !data.Wearables.TryGetValue( item, out var wearable ) || (wearable.Slots & worn) != 0 || wearable.Slots == 0 ) continue;
			var model = wearable.ModelFor( npc.Female );
			if ( !mount.Archives.TryGet( model, out _ ) ) continue;
			int first = -1;
			for ( int slot = 0; slot < 16; slot++ )
			{
				if ( (wearable.Slots & (1 << slot)) == 0 ) continue;
				slots[slot] = null;
				if ( first < 0 ) first = slot;
			}
			slots[first] = new ActorModels.PartSource( model, SkinTexture, null, FaceGenTurn( mount, model ) );
			worn |= wearable.Slots;
		}
		var parts = slots.Where( s => s is not null ).Select( s => s.Value ).ToList();

		// the head (BSFaceGenManager::CreateFaceGenHead) unless a head item covers it
		bool headCovered = (worn & (1 << Characters.Head)) != 0;
		bool hairCovered = headCovered || (worn & (1 << Characters.Hair)) != 0;
		// FaceGen coordinates: the NPC's and its race's summed (as the game combines them)
		var faceSym = Sum( npc.FaceSymmetric, race.FaceSymmetric, 50 );
		var faceAsym = Sum( npc.FaceAsymmetric, race.FaceAsymmetric, 30 );
		var eyes = data.Eyes.GetValueOrDefault( npc.Eyes ) ?? (race.Eyes.Length > 0 ? data.Eyes.GetValueOrDefault( race.Eyes[0] ) : null ) ?? Characters.DefaultEyes;
		if ( !headCovered )
		{
			for ( int index = 0; index < 9; index++ )
			{
				if ( index == 1 && npc.Female || index == 2 && !npc.Female ) continue; // the other sex's ears
				if ( (index is 1 or 2) && hairCovered ) continue;
				var model = race.HeadModels[index] ?? (index is 1 or 2 ? race.HeadModels[3 - index] : null);
				var texture = index >= 7 ? eyes : race.HeadTextures[index] ?? (index is 1 or 2 ? race.HeadTextures[3 - index] : null);
				if ( model is null || texture is null ) continue; // no ICON: not drawn
				var chosen = texture;
				// the NPC's cached FaceGen maps: _0 the head, _1 the ears; the head's normal map by its FaceGen age
				string faceTint = index switch { 0 => $@"textures\faces\oblivion.esm\{npc.FormId:X8}_0.dds", 1 or 2 => $@"textures\faces\oblivion.esm\{npc.FormId:X8}_1.dds", _ => null };
				string normal = index == 0 && AgeControl( mount ) is { } control
					? global::Oblivion.Formats.FaceGen.FaceGenAge.Texture( texture, npc.Female, control.Age( npc.FaceSymmetric, race.FaceSymmetric ), p => mount.Archives.TryGet( p, out _ ), "_n" )
					: null;
				parts.Add( new ActorModels.PartSource( model, shape => mount.Archives.TryGet( chosen, out _ ) ? chosen : null, "Bip01 Head", FaceGenTurn( mount, model ),
					null, Morph( mount, model, faceSym, faceAsym ), faceTint, normal,
					index switch { 3 => "mouth", 7 or 8 => "eye", _ => null } ) ); // the race's head part slots
			}
		}
		if ( !hairCovered )
		{
			var hairId = npc.Hair != 0 ? npc.Hair : race.Hairs.FirstOrDefault();
			if ( data.Hairs.TryGetValue( hairId, out var hair ) && hair.Model is not null )
			{
				var texture = hair.Texture;
				parts.Add( new ActorModels.PartSource( hair.Model, shape => texture is not null && mount.Archives.TryGet( texture, out _ ) ? texture : null, "Bip01 Head",
					FaceGenTurn( mount, hair.Model ), npc.HairTint, Morph( mount, hair.Model, faceSym, faceAsym ) ) );
			}
		}

		return ActorModels.PrepareBody( mount, npc.EditorId, npc.Skeleton, parts );
	}
}

/// <summary>
/// A creature or character for the NPC menu: its animated model standing in its idle, with an upright capsule around it
/// that the physgun can carry (it stays upright), as the Postal 2 mount builds its pawn prefabs.
/// </summary>
sealed class ActorPrefab( string title, string model, ActorModelLoader loader, CreatureRecord creature = null, ActorMovement movement = null, string tag = null ) : ResourceLoader<OblivionMount>
{
	// The model comes from its loader directly, not Model.Load: the sandbox loads prefabs synchronously on the main thread,
	// and a synchronous model load through the resource system could wait on the main thread itself
	protected override object Load() => Create( loader.BuildNow() );

	protected override async Task<object> LoadAsync()
	{
		var loaded = await loader.BuildAsync();
		await GameTask.MainThread();
		return Create( loaded );
	}

	/// <summary>The controller shape the game gives this actor (game units, the actor's own frame).</summary>
	ActorCollision Collision( CreatureRecord creature, Model loaded, float scale ) => Shape( Host, creature, loaded, scale );

	/// <summary>The controller shape the game gives an actor (game units, the actor's own frame): a character the default
	/// capsule, a creature the one from its skeleton's BSBound (else its model's bounding radius).</summary>
	public static ActorCollision Shape( OblivionMount mount, CreatureRecord creature, Model loaded, float scale )
	{
		if ( creature is null ) return ActorCollision.Build( null, 1, 0, defaultShape: true );
		(System.Numerics.Vector3, System.Numerics.Vector3)? bound = null;
		try
		{
			var skeleton = global::Oblivion.Formats.Nif.NifFile.Read( mount.Archives.Read( creature.Skeleton ) );
			if ( skeleton.Blocks.OfType<global::Oblivion.Formats.Nif.NifExtraData>().FirstOrDefault( b => b.Type == "BSBound" ) is { } b )
				bound = (b.Center, b.Extents);
		}
		catch ( Exception ) { }
		// without a BSBound the game uses the model's bounding radius
		float boundRadius = loaded.Bounds.Size.Length * 0.5f / OblivionUnits.Scale * scale;
		return ActorCollision.Build( bound, scale, boundRadius, false );
	}

	/// <summary>A point of the actor's frame (game units, facing +Y) on the prefab root: s&amp;box units, and turned to face
	/// +X as the creature model is.</summary>
	public static Vector3 ToRoot( System.Numerics.Vector3 p, bool turned ) =>
		(turned ? new Vector3( p.Y, -p.X, p.Z ) : new Vector3( p.X, p.Y, p.Z )) * OblivionUnits.Scale;

	object Create( Model loaded )
	{
		if ( loaded is not { IsError: false } ) return null;
		var path = $"mount://{Host.Ident}/{model}.vmdl"; // registered models are served with the model extension
		var builder = new PrefabBuilder().WithName( Path ).WithMetadata( "Title", title )
			.WithMetadata( "Group", Host.Title ).WithMetadata( "PreviewModel", path ).WithMetadata( "PreviewSequence", "idle" );
		using ( builder.Scope() )
		{
			Game.ActiveScene.Enabled = false;
			var root = new GameObject( true, title ) { NetworkMode = NetworkMode.Object };
			root.Tags.Add( "npc", "removable" );
			var renderer = new GameObject( root, true, "Model" ).AddComponent<SkinnedModelRenderer>();
			renderer.Model = loaded;
			renderer.UseAnimGraph = false;
			renderer.Sequence.Name = "idle";
			renderer.Sequence.Looping = true;

			// a creature's base scale (BNAM: the mud crab is half size, the timber wolf 1.25) scales its whole model
			float scale = creature is not null && creature.BaseScale > 0 ? creature.BaseScale : 1;
			var bounds = new BBox( loaded.Bounds.Mins * scale, loaded.Bounds.Maxs * scale );
			// an actor with a brain: a creature, or a character tagged with its NPC record
			bool ai = movement is not null && (creature is not null || tag?.StartsWith( OblivionActors.NpcTagPrefix ) == true);
			if ( creature is not null ) renderer.LocalScale = scale;
			// Oblivion actors face +Y; navigation turns an NPC's +X along its path
			if ( ai ) renderer.LocalRotation = Rotation.FromYaw( -90 );
			// the game's character controller shape (bhkCharacterController): characters the default capsule, creatures
			// the one built from their skeleton's BSBound; the root stands where the game's reference does, on the ground
			var shape = Collision( creature, loaded, scale );
			if ( creature is null )
				renderer.LocalPosition = Vector3.Up * Math.Max( -bounds.Mins.z, 0 );
			foreach ( var k in shape.Capsules )
			{
				var capsule = root.AddComponent<CapsuleCollider>();
				capsule.Radius = k.Radius * OblivionUnits.Scale;
				capsule.Start = ToRoot( k.A, ai );
				capsule.End = ToRoot( k.B, ai );
			}
			float radius = shape.Radius * OblivionUnits.Scale;
			float height = shape.Height * OblivionUnits.Scale;
			var body = root.AddComponent<Rigidbody>();
			body.Locking = new PhysicsLock { Pitch = true, Roll = true };

			if ( ai )
			{
				// walks on the navmesh at the game's speeds: the agent moves the object, the body only follows (as the
				// sandbox's own NPCs); the brain (OblivionCreatureNpc) is attached at runtime by the watcher
				root.Tags.Add( OblivionCreatureNpc.Tag );
				if ( tag is not null ) root.Tags.Add( tag );
				body.MotionEnabled = false;
				// the NPC framework lets the body simulate when it thinks it's off the ground (often on bumpy terrain):
				// with yaw free, ground friction spun it. Navigation turns it by setting its rotation, which locks allow
				body.Locking = new PhysicsLock { Pitch = true, Yaw = true, Roll = true };
				// until the brain sets the game's speeds for this actor (OblivionCreatureNpc.ApplySpeeds)
				float walk = (creature is not null ? movement.CreatureWalk( creature.Speed ) : movement.CharacterWalk( 50, false )) * OblivionUnits.Scale;
				float run = walk;
				var agent = root.AddComponent<NavMeshAgent>();
				agent.Radius = radius;
				agent.Height = height;
				agent.MaxSpeed = run;
				agent.Acceleration = Math.Max( run * 2, 100 );
				agent.UpdatePosition = true;
				agent.UpdateRotation = false;
				var navigation = root.AddComponent<Sandbox.Npcs.Layers.NavigationLayer>();
				navigation.WalkSpeed = walk;
				navigation.RunSpeed = run;
				navigation.TurnSpeed = 4;
				// BaseNpc expects an animation layer (it reports grounded, carried and moving to it); the creature's own
				// sequences are played by OblivionCreatureNpc
				var animation = root.AddComponent<Sandbox.Npcs.Layers.AnimationLayer>();
				animation.TurnsBody = false;
				animation.EnableFootstepSounds = false;
			}
		}
		return builder.Create();
	}
}

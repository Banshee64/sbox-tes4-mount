using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Oblivion.Formats.World;
using Sandbox;

namespace Sandbox.Mounting.Oblivion;

/// <summary>
/// Side-by-side comparison shots against the real game. Viewpoints are kept in Oblivion's own terms (game units, heading
/// clockwise from north, pitch positive down), so the same list drives both engines:
/// <list type="bullet">
/// <item><c>oblivion_pos</c> logs where the camera is, in both engines' terms.</item>
/// <item><c>oblivion_mark [name]</c> adds the camera's view to the list and rewrites the Oblivion batch files
/// (<c>sandcmp1.txt</c>…: copy them into the Oblivion folder and run <c>bat sandcmp1</c> in its console).</item>
/// <item><c>oblivion_compare</c> flies the camera to every viewpoint in turn, waits for the terrain to load and settle,
/// and takes a screenshot of each (named after the viewpoint).</item>
/// <item><c>oblivion_marks_clear</c> empties the list.</item>
/// </list>
/// </summary>
static class Comparison
{
	/// <summary>The game's default field of view (its fov console command sets the same).</summary>
	public const float FieldOfView = 75;
	/// <summary>
	/// The vertical field of view that is: SceneGraph::SetCameraFOV takes the angle as the width of a 4:3 view and scales
	/// the frustum by 0.75 / (height / width), so the vertical angle is fixed and wider screens see more at the sides.
	/// </summary>
	public static float VerticalFieldOfView => 2 * MathF.Atan( 0.75f * MathF.Tan( FieldOfView * MathF.PI / 360 ) ) * 180 / MathF.PI;
	/// <summary>The first-person camera's height above the player's position, for player.setpos z: fEyeHeight, the
	/// Camera01 node of the first-person skeleton (PlayerCharacter defaults it to 118), at a race scale of 1.</summary>
	public static float EyeHeight = 118;
	/// <summary>Seconds a viewpoint must stay fully loaded before its shot, for exposure and reflections to settle.</summary>
	const float SettleSeconds = 3;

	const string Folder = "oblivion_compare";
	const string ListFile = Folder + "/viewpoints.txt";

	public sealed record Viewpoint( string Name, float X, float Y, float Z, float Heading, float Pitch )
	{
		static readonly CultureInfo C = CultureInfo.InvariantCulture;
		public override string ToString() => string.Format( C, "{0} {1:0.#} {2:0.#} {3:0.#} {4:0.##} {5:0.##}", Name, X, Y, Z, Heading, Pitch );
		/// <summary>A line of the list (name x y z heading pitch); null when it isn't one.</summary>
		public static Viewpoint TryParse( string line )
		{
			var p = line.Split( ' ', StringSplitOptions.RemoveEmptyEntries );
			if ( p.Length != 6 ) return null;
			var values = new float[5];
			for ( int i = 0; i < 5; i++ )
				if ( !float.TryParse( p[i + 1], NumberStyles.Float, C, out values[i] ) || !float.IsFinite( values[i] ) )
					return null;
			return new Viewpoint( SafeName( p[0] ), values[0], values[1], values[2], values[3], values[4] );
		}

		/// <summary>The camera in s&amp;box: position in inches, rotation from the heading (sbox yaw = 90 - heading).</summary>
		public Vector3 Position => OblivionUnits.ToSbox( new System.Numerics.Vector3( X, Y, Z ) );
		public Rotation Rotation => Rotation.From( Pitch, 90 - Heading, 0 );

		public static Viewpoint Of( string name, GameObject camera )
		{
			var game = camera.WorldPosition / OblivionUnits.Scale;
			var angles = camera.WorldRotation.Angles();
			float heading = ((90 - angles.yaw) % 360 + 360) % 360;
			return new Viewpoint( name, game.x, game.y, game.z, heading, angles.pitch );
		}

		/// <summary>
		/// The game's console commands that put its first-person camera here at noon in Clear weather, in two batch files.
		/// The first jumps with one PositionWorld (setpos x, y and z one after another pass through other places, and on
		/// long jumps the loads they start never finish), which puts the player on the ground; the second, run once that
		/// has loaded, lifts the player to the height (tcl on keeps them there) and sets the view, within the loaded cell.
		/// </summary>
		public string Batch() => string.Format( C,
			"fw 38eee\nset gamehour to 12\nfov {0}\nplayer.positionworld {1:0.#} {2:0.#} {3:0.#} {4:0.##} Tamriel\n",
			FieldOfView, X, Y, Z - EyeHeight, Heading );

		public string BatchAim() => string.Format( C,
			"player.setpos x {0:0.#}\nplayer.setpos y {1:0.#}\nplayer.setpos z {2:0.#}\nplayer.setangle z {3:0.##}\nplayer.setangle x {4:0.##}\n",
			X, Y, Z - EyeHeight, Heading, Pitch );
	}

	static Sandbox.Diagnostics.Logger Log => Sandbox.Internal.GlobalGameNamespace.Log;

	/// <summary>A viewpoint name fit for a file name and a batch file: letters, digits, '-' and '_' only.</summary>
	public static string SafeName( string name )
	{
		var sb = new StringBuilder( name.Length );
		foreach ( var c in name )
			sb.Append( char.IsAsciiLetterOrDigit( c ) || c is '-' or '_' ? c : '_' );
		return sb.Length == 0 ? "view" : sb.ToString();
	}

	static List<Viewpoint> Load()
	{
		var data = FileSystem.Data;
		if ( data is null || !data.FileExists( ListFile ) ) return new();
		var list = new List<Viewpoint>();
		foreach ( var raw in data.ReadAllText( ListFile ).Split( '\n' ) )
		{
			var line = raw.Trim();
			if ( line.Length == 0 || line.StartsWith( '#' ) ) continue;
			if ( Viewpoint.TryParse( line ) is { } view ) list.Add( view );
			else Log.Warning( $"Oblivion: {ListFile}: skipped the line '{line}' (want: name x y z heading pitch)" );
		}
		return list;
	}

	static void Save( List<Viewpoint> list )
	{
		var data = FileSystem.Data;
		data.CreateDirectory( Folder );
		data.WriteAllText( ListFile, "# name x y z heading pitch (Oblivion units; heading clockwise from north; pitch + down)\n" + string.Join( "\n", list ) + "\n" );
		for ( int i = 0; i < list.Count; i++ )
		{
			data.WriteAllText( $"{Folder}/sandcmp{i + 1}", list[i].Batch() );
			data.WriteAllText( $"{Folder}/sandcmp{i + 1}b", list[i].BatchAim() );
		}
		// batch files of viewpoints no longer in the list
		foreach ( var file in data.FindFile( Folder, "sandcmp*", false ).ToList() )
		{
			var name = System.IO.Path.GetFileName( file );
			var number = name["sandcmp".Length..].TrimEnd( 'b' );
			if ( int.TryParse( number, NumberStyles.None, CultureInfo.InvariantCulture, out int n ) && n > list.Count )
				data.DeleteFile( $"{Folder}/{name}" );
		}
		Log.Info( $"Oblivion: {list.Count} viewpoints saved; Oblivion batch files in {data.GetFullPath( Folder )}" );
	}

	static GameObject Camera => Game.ActiveScene?.Camera?.GameObject;

	[ConCmd( "oblivion_pos", Help = "Logs the camera's position and angles in Oblivion's terms, with the Oblivion console commands that go there." )]
	public static void Pos()
	{
		if ( Camera is not { } camera ) { Log.Warning( "Oblivion: no camera" ); return; }
		var v = Viewpoint.Of( "here", camera );
		var (cx, cy) = OblivionUnits.CellAt( camera.WorldPosition );
		Log.Info( $"Oblivion: camera at s&box {camera.WorldPosition} angles {camera.WorldRotation.Angles()}; Oblivion {v} (cell {cx},{cy}); in Oblivion: {(v.Batch() + v.BatchAim()).Replace( '\n', ';' )}" );
		if ( OblivionTerrainStreamer.Current is { } streamer )
			Log.Info( $"Oblivion: {streamer.Describe()}" );
	}

	[ConCmd( "oblivion_mark", Help = "Adds the camera's view to the comparison viewpoints (optional name) and rewrites the Oblivion batch files." )]
	public static void Mark( string name = null )
	{
		if ( Camera is not { } camera ) { Log.Warning( "Oblivion: no camera" ); return; }
		var list = Load();
		name = string.IsNullOrWhiteSpace( name ) ? $"view{list.Count + 1}" : SafeName( name.Trim() );
		list.RemoveAll( v => v.Name == name );
		var view = Viewpoint.Of( name, camera );
		list.Add( view );
		Save( list );
		Log.Info( $"Oblivion: marked {view} as viewpoint {list.Count} (bat sandcmp{list.Count})" );
	}

	[ConCmd( "oblivion_marks_clear", Help = "Removes every comparison viewpoint." )]
	public static void Clear()
	{
		Save( new() );
	}

	[ConCmd( "oblivion_compare", Help = "Takes a screenshot from every comparison viewpoint (oblivion_mark adds them), at Oblivion's field of view." )]
	public static void Compare()
	{
		var list = Load();
		if ( list.Count == 0 ) { Log.Warning( "Oblivion: no viewpoints; mark some with oblivion_mark" ); return; }
		if ( OblivionTerrainStreamer.Current is not { } streamer || !streamer.IsValid() ) { Log.Warning( "Oblivion: load Tamriel first" ); return; }
		if ( _run is not null )
		{
			// a run already going: put everything back before the new one takes it again
			Restore( Game.ActiveScene?.Camera, _run );
			Log.Info( "Oblivion: the comparison run before was stopped" );
		}
		_run = new Run { Views = list };
		Log.Info( $"Oblivion: comparison run over {list.Count} viewpoints" );
	}

	sealed class Run
	{
		public List<Viewpoint> Views;
		public int Index = -1;
		public RealTimeSince Since;
		public bool Shot;
		public bool Taken;
		public float Fov;
		public CameraComponent.Axis Axis;
		public Transform CameraTransform;
		public string ScreenshotPrefix;
		public List<PlayerController> Players = new();
		public List<Component> Hidden = new();
	}

	static Run _run;

	/// <summary>Whether a run is going (the streamer then works out whether the view has settled).</summary>
	public static bool Active => _run is not null;

	/// <summary>Where the streamer should load instead of around the players (the viewpoint being shot).</summary>
	public static Vector3? Focus => _run is { Index: >= 0 } r && r.Index < r.Views.Count ? r.Views[r.Index].Position : null;

	/// <summary>Called by the streamer every frame; <paramref name="settled"/> says every cell around the focus is loaded.</summary>
	public static void Update( Scene scene, bool settled )
	{
		if ( _run is not { } run ) return;
		var camera = scene.Camera;
		if ( camera is null || !camera.IsValid() )
		{
			Restore( null, run );
			Log.Warning( "Oblivion: comparison run stopped: the scene has no camera" );
			return;
		}

		if ( run.Index < 0 )
		{
			// Take the camera from the players for the run
			run.Taken = true;
			run.Fov = camera.FieldOfView;
			run.Axis = camera.FovAxis;
			run.CameraTransform = camera.WorldTransform;
			run.ScreenshotPrefix = ConsoleSystem.GetValue( "screenshot_prefix", "sbox" );
			foreach ( var player in scene.GetAllComponents<PlayerController>() )
			{
				if ( player.UseCameraControls ) { player.UseCameraControls = false; run.Players.Add( player ); }
				// The camera leaves the player, whose body would otherwise show (or wrap the camera)
				foreach ( var renderer in player.GameObject.Components.GetAll<ModelRenderer>( FindMode.EverythingInSelfAndDescendants ) )
					if ( renderer.Enabled ) { renderer.Enabled = false; run.Hidden.Add( renderer ); }
			}
			Next( run );
		}

		var view = run.Views[run.Index];
		camera.FieldOfView = VerticalFieldOfView;
		camera.FovAxis = CameraComponent.Axis.Vertical;
		camera.WorldPosition = view.Position;
		camera.WorldRotation = view.Rotation;

		if ( !settled ) { run.Since = 0; return; }
		if ( !run.Shot && run.Since > SettleSeconds )
		{
			ConsoleSystem.SetValue( "screenshot_prefix", $"oblivion_{view.Name}" );
			Game.TakeScreenshot();
			run.Shot = true;
			run.Since = 0;
			Log.Info( $"Oblivion: shot {view}" );
		}
		else if ( run.Shot && run.Since > 1 )
		{
			if ( run.Index + 1 < run.Views.Count ) Next( run );
			else Finish( camera, run );
		}
	}

	static void Next( Run run )
	{
		run.Index++;
		run.Shot = false;
		run.Since = 0;
	}

	static void Finish( CameraComponent camera, Run run )
	{
		Restore( camera, run );
		Log.Info( "Oblivion: comparison run done" );
	}

	/// <summary>Gives back what the run took: the camera's view and place, the players' camera controls and bodies, the screenshot prefix.</summary>
	static void Restore( CameraComponent camera, Run run )
	{
		if ( ReferenceEquals( _run, run ) ) _run = null;
		if ( !run.Taken ) return;
		run.Taken = false;
		if ( camera is not null && camera.IsValid() )
		{
			camera.FieldOfView = run.Fov;
			camera.FovAxis = run.Axis;
			camera.WorldTransform = run.CameraTransform;
		}
		foreach ( var player in run.Players )
			if ( player.IsValid() ) player.UseCameraControls = true;
		foreach ( var renderer in run.Hidden )
			if ( renderer.IsValid() ) renderer.Enabled = true;
		ConsoleSystem.SetValue( "screenshot_prefix", run.ScreenshotPrefix ?? "sbox" );
	}
}

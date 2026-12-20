using System;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Oblivion.Formats.World;
using Sandbox;
using Sandbox.UI;
using Label = Sandbox.UI.Label;

namespace Sandbox.Mounting.Oblivion;

/// <summary>
/// The player's Oblivion settings, for now only the sky. They are console variables (so they can be typed or bound) and an
/// "Oblivion" menu on the sandbox's settings bar (the strip along the top of the inspect menu, beside Client, NPCs and
/// Server), which reads and writes them.
/// </summary>
public static class OblivionSettings
{
	/// <summary>
	/// Oblivion's sky in place of the map's. Each time a map loads it is set to that map's default: on in the mounted
	/// Tamriel map, off elsewhere.
	/// </summary>
	[ConVar( "oblivion_sky", Help = "Show Oblivion's sky, sun, ambient light and fog in place of the map's (on by default in Tamriel only)." )]
	public static bool SkyEnabled { get; set; }

	/// <summary>The game hour the sky shows, 0-24 (GameHour).</summary>
	[ConVar( "oblivion_sky_hour", Min = 0, Max = 24, Help = "The hour of the day Oblivion's sky shows, 0-24." )]
	public static float Hour { get; set; } = OblivionSky.Hour;

	/// <summary>Whether the hour runs on, at Oblivion's speed (the TimeScale global: 30 game seconds a real second).</summary>
	[ConVar( "oblivion_sky_cycle", Help = "Run Oblivion's day-night cycle at the game's speed (its TimeScale, 30×)." )]
	public static bool DayNightCycle { get; set; }

	/// <summary>GameDaysPassed for the sky (it turns the stars, moves the moons and picks their phase); starts at the GLOB's value.</summary>
	internal static int DaysPassed { get; set; } = -1;

	internal const string MenuTitle = "Oblivion";
	/// <summary>After the sandbox's own menus (Client 100, NPCs 200, Server 300).</summary>
	internal const int MenuOrder = 400;

	/// <summary>
	/// Fills the "Oblivion" menu. <paramref name="e"/> is the sandbox's IMenuBarEvent.Event, which the mount can't name
	/// (it lives in the game's assembly), so its GetOrAddMenu is called by reflection; the menu itself is the engine's.
	/// </summary>
	public static void PopulateMenuBar( object e )
	{
		try
		{
			var getOrAdd = e?.GetType().GetMethod( "GetOrAddMenu", [typeof( string ), typeof( int )] );
			if ( getOrAdd?.Invoke( e, [MenuTitle, MenuOrder] ) is not Sandbox.UI.Menu menu )
			{
				OblivionLog.Info( "the settings bar has no GetOrAddMenu(string, int); no Oblivion menu" );
				return;
			}

			AddToggle( menu, "Oblivion sky", () => SkyEnabled, v => SkyEnabled = v );
			menu.AddSeparator();
			var row = menu.AddWidget( new HourRow() );
			menu.AboutToShow += _ => row.Refresh();
			AddToggle( menu, $"Day-night cycle (×{TimeScale:0.##})", () => DayNightCycle, v => DayNightCycle = v );
		}
		catch ( Exception ex )
		{
			Sandbox.Internal.GlobalGameNamespace.Log.Info( $"Oblivion: couldn't fill the settings menu: {ex.Message} [{ex}]" );
		}
	}

	/// <summary>A checkable row, as the sandbox's own IMenuBarEvent.Event.AddToggle makes them.</summary>
	static void AddToggle( Sandbox.UI.Menu menu, string text, Func<bool> get, Action<bool> set )
	{
		var option = menu.AddOption( text, value =>
		{
			if ( value == get() ) return; // a refresh of the check mark isn't the player asking for a change
			set( value );
		} );
		option.Checked = get();
		menu.AboutToShow += _ => option.Checked = get();
	}

	/// <summary>The game's TimeScale (GLOB 0x3A), else 30.</summary>
	internal static float TimeScale => Globals.TimeScale( OblivionMount.Current?.Globals );

	/// <summary>The time-of-day row: its label and a 0-24 slider, which follows the clock while the cycle runs.</summary>
	sealed class HourRow : Panel
	{
		readonly Label _label;
		readonly SliderControl _slider;
		bool _setting;

		public HourRow()
		{
			Style.Set( "flex-direction", "column" );
			Style.Set( "padding", "6px 12px" );
			Style.Set( "min-width", "260px" );
			_label = AddChild( new Label( "", "oblivion-hour-label" ) );
			_slider = AddChild( new SliderControl( 0, 24, 1f / 60 ) );
			_slider.ShowValueTooltip = false;
			_slider.ShowTextEntry = false;
			_slider.OnValueChanged = v =>
			{
				if ( _setting ) return;
				Hour = Math.Clamp( v, 0, 24 );
				_label.Text = Text();
			};
			Refresh();
		}

		static string Text() => $"Time of day  {GameClock.Format( Hour )}";

		public void Refresh()
		{
			_setting = true;
			try { _slider.Value = Hour; }
			finally { _setting = false; }
			_label.Text = Text();
		}

		public override void Tick()
		{
			base.Tick();
			// follow the clock (or the console) unless the player is dragging
			if ( !_slider.HasActive && MathF.Abs( _slider.Value - Hour ) > 0.5f / 60 )
				Refresh();
		}
	}
}

/// <summary>
/// The base of the settings bar listener. The sandbox builds the bar from the scene's IMenuBarEvent listeners
/// (Scene.RunEvent finds components by the interfaces their runtime type implements), but IMenuBarEvent belongs to the
/// game's assembly, which a mount can't reference. So <see cref="MenuBarBridge"/> derives a type at run time that
/// implements the game's interface and hands the call to <see cref="Populate"/>.
/// </summary>
public abstract class OblivionMenuBarListener : Component
{
	public void Populate( object e ) => OblivionSettings.PopulateMenuBar( e );
}

/// <summary>Makes, and adds to scenes, the <see cref="OblivionMenuBarListener"/> type that implements the game's IMenuBarEvent.</summary>
static class MenuBarBridge
{
	public const string InterfaceName = "IMenuBarEvent";

	static Type _interface, _listener;
	static int _built;

	/// <summary>
	/// The game's IMenuBarEvent: an interface some component in the scene implements (the sandbox's GameManager does).
	/// Found on a scene component when there is one, else among the loaded assemblies (the newest, after a hotload); the
	/// assembly scan is only repeated when assemblies have been loaded since.
	/// </summary>
	static Type FindInterface( Scene scene )
	{
		foreach ( var component in scene.GetAllComponents<Component>() )
		{
			if ( _interface is not null && _interface.IsInstanceOfType( component ) ) return _interface;
			if ( component.GetType().GetInterfaces().FirstOrDefault( IsMenuBarEvent ) is { } found ) return found;
		}
		var assemblies = AppDomain.CurrentDomain.GetAssemblies();
		if ( assemblies.Length != _scannedAssemblies )
		{
			_scannedAssemblies = assemblies.Length;
			_scannedInterface = assemblies.Reverse()
				.SelectMany( a => { try { return a.GetExportedTypes(); } catch { return Type.EmptyTypes; } } )
				.FirstOrDefault( IsMenuBarEvent );
		}
		return _scannedInterface;
	}

	static int _scannedAssemblies = -1;
	static Type _scannedInterface;

	/// <summary>Forgets what was found, as the mount shuts down.</summary>
	public static void Reset()
	{
		_interface = _listener = _scannedInterface = null;
		_scannedAssemblies = -1;
	}

	/// <summary>Whether a component in the scene provides the game's settings bar (the sandbox's GameManager).</summary>
	public static bool HasMenuBar( Scene scene )
	{
		foreach ( var component in scene.GetAllComponents<Component>() )
		{
			if ( _interface is not null && _interface.IsInstanceOfType( component ) ) return true;
			if ( component.GetType().GetInterfaces().Any( IsMenuBarEvent ) ) return true;
		}
		return false;
	}

	static bool IsMenuBarEvent( Type i ) =>
		i.IsInterface && i.Name == InterfaceName && i.GetMethod( "PopulateMenuBar" ) is { } m && m.GetParameters().Length == 1;

	/// <summary>The listener type for the scene's game, made once per game assembly (a hotload brings a new interface); null if the game has no settings bar.</summary>
	public static Type ListenerFor( Scene scene )
	{
		var iface = FindInterface( scene );
		if ( iface is null )
			return null;
		if ( iface == _interface && _listener is not null )
			return _listener;

		var target = iface.GetMethod( "PopulateMenuBar" );
		var eventType = target.GetParameters()[0].ParameterType;
		var name = new AssemblyName( $"OblivionMenuBar{++_built}" );
		// Collectible, as the game's assembly it implements an interface of is
		var assembly = AssemblyBuilder.DefineDynamicAssembly( name, AssemblyBuilderAccess.RunAndCollect );
		var module = assembly.DefineDynamicModule( name.Name );
		var type = module.DefineType( "Sandbox.Mounting.Oblivion.OblivionMenuBar", TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class,
			typeof( OblivionMenuBarListener ), [iface] );
		type.DefineDefaultConstructor( MethodAttributes.Public );
		var method = type.DefineMethod( $"{InterfaceName}.PopulateMenuBar",
			MethodAttributes.Private | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.HideBySig | MethodAttributes.NewSlot,
			typeof( void ), [eventType] );
		var il = method.GetILGenerator();
		il.Emit( OpCodes.Ldarg_0 );
		il.Emit( OpCodes.Ldarg_1 );
		il.Emit( OpCodes.Call, typeof( OblivionMenuBarListener ).GetMethod( nameof( OblivionMenuBarListener.Populate ) ) );
		il.Emit( OpCodes.Ret );
		type.DefineMethodOverride( method, target );

		_listener = type.CreateType();
		_interface = iface;
		return _listener;
	}

	/// <summary>
	/// The inspect menu builds its settings bar once, when it first renders, usually before the watcher gets here; if it
	/// already has, empty it and have the menu render again, which rebuilds it with this listener included.
	/// </summary>
	public static void RebuildSettingsBars( Scene scene )
	{
		foreach ( var host in scene.GetAllComponents<PanelComponent>() )
		{
			if ( host.Panel is not { } root ) continue;
			foreach ( var bar in root.Descendants.Where( p => p.HasClass( "settings-bar" ) && p.Parent?.GetType().Name == "ContextMenuHost" ).ToList() )
			{
				if ( !bar.HasChildren ) continue;
				bar.DeleteChildren( true );
				bar.Parent.StateHasChanged();
			}
		}
	}
}

namespace Sandbox.Mounting.Oblivion;

/// <summary>
/// The mount's logging. <see cref="Info"/> always reaches sbox.log (Log.Warning with an exception never does, so errors
/// go through here with their message); <see cref="Debug"/> only with <c>oblivion_debug 1</c>, for diagnostics that would
/// otherwise spam the log while streaming or spawning.
/// </summary>
static class OblivionLog
{
	[ConVar( "oblivion_debug", Help = "Log the Oblivion mount's diagnostics (streaming, AI, sounds, equipment)." )]
	public static bool DebugEnabled { get; set; }

	public static void Info( string message ) => Sandbox.Internal.GlobalGameNamespace.Log.Info( "Oblivion: " + message );

	public static void Debug( string message )
	{
		if ( DebugEnabled ) Sandbox.Internal.GlobalGameNamespace.Log.Info( "Oblivion: " + message );
	}

	/// <summary>An error with its exception, as one line that reaches the log.</summary>
	public static void Error( string context, System.Exception e ) =>
		Sandbox.Internal.GlobalGameNamespace.Log.Info( $"Oblivion: {context}: {(e.InnerException ?? e).GetType().Name}: {(e.InnerException ?? e).Message}" );
}

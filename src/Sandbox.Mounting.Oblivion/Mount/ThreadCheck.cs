using System;
using System.Collections.Concurrent;

namespace Sandbox.Mounting.Oblivion;

/// <summary>
/// Reports, once per call site, resource creation off the main thread: the engine's resource index isn't thread-safe,
/// and something corrupts it (thousands of "concurrent update" errors), so this finds who.
/// </summary>
static class ThreadCheck
{
	static readonly ConcurrentDictionary<string, bool> _reported = new();

	public static void MainOnly( string site )
	{
		if ( ThreadSafe.IsMainThread || !_reported.TryAdd( site, true ) ) return;
		Sandbox.Internal.GlobalGameNamespace.Log.Warning( $"Oblivion: {site} ran off the main thread (thread {ThreadSafe.CurrentThreadName}):\n{Environment.StackTrace}" );
	}
}

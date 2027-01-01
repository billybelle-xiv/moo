using System;
using System.Collections.Concurrent;

namespace Brio.Core;

/// <summary>An error that gets out of one of our hooks closes the whole game. This is where they end up instead: in the log, not too often.</summary>
public static class HookGuard
{
    private static readonly ConcurrentDictionary<string, long> s_told = [];

    public static void Caught(Exception ex, string doing)
    {
        long now = Environment.TickCount64;
        if(s_told.TryGetValue(doing, out long last) && now - last < 30_000)
            return; // it could be every frame
        s_told[doing] = now;
        Brio.Log?.Error(ex, $"[Hooks] Something went wrong while {doing}. The game goes on without it.");
    }
}

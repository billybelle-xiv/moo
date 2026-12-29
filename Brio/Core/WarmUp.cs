using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Brio.Core;

/// <summary>
/// BillyBrio: gets the code of the windows ready in the background, right after loading. The first time you went into GPose
/// everything was made ready at once, in that one frame, and the game stood still for almost half a second.
/// </summary>
public static class WarmUp
{
    private static Thread? s_thread;
    private static volatile bool s_stop;

    private static readonly string[] s_parts = ["Brio.UI", "Brio.Entities", "Brio.Capabilities"];

    public static void Start()
    {
        s_stop = false;
        s_thread = new Thread(Run) { IsBackground = true, Name = "BillyBrio warm-up", Priority = ThreadPriority.Lowest };
        s_thread.Start();
    }

    /// <summary>The plugin can't be unloaded while this is still at it.</summary>
    public static void Stop()
    {
        s_stop = true;
        s_thread?.Join(1000);
        s_thread = null;
    }

    private static void Run()
    {
        try
        {
            Prepare(typeof(WarmUp).Assembly, true);
        }
        catch(Exception ex)
        {
            Brio.Log?.Debug(ex, "[WarmUp] Stopped early. Everything still works, the first look at a window only takes longer.");
        }
    }

    internal static int Prepare(Assembly assembly, bool gently)
    {
        Type?[] types;
        try { types = assembly.GetTypes(); }
        catch(ReflectionTypeLoadException ex) { types = ex.Types; }

        int done = 0;
        foreach(var part in s_parts)
            foreach(var type in types)
            {
                if(type?.Namespace is not { } space || !(space == part || space.StartsWith(part + ".", StringComparison.Ordinal)) || type.ContainsGenericParameters)
                    continue;
                foreach(var method in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                {
                    if(s_stop)
                        return done;
                    if(method.IsAbstract || method.ContainsGenericParameters || (method.Attributes & MethodAttributes.PinvokeImpl) != 0)
                        continue;
                    try
                    {
                        RuntimeHelpers.PrepareMethod(method.MethodHandle);
                        done++;
                    }
                    catch
                    {
                        // it needs something that isn't there: then that shows when it's really used
                    }
                    if(gently && done % 64 == 0)
                        Thread.Sleep(1); // the game goes first
                }
            }
        return done;
    }
}

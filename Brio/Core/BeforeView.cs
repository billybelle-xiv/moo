using System;
using System.Collections.Generic;
using System.Linq;

namespace Brio.Core;

/// <summary>
/// BillyBrio: everything that shows its "before" right now (the little compare eye), and how to bring its "now" back.
/// Saving a scene does that first, so it never keeps the wrong half.
/// </summary>
public static class BeforeView
{
    private static readonly Dictionary<object, (Action Back, bool Settings)> s_open = [];

    /// <summary>GPose ended: what there was to compare with is gone.</summary>
    public static event Action? Forgotten;

    public static void Begin(object key, Action back, bool settings = false) => s_open[key] = (back, settings);

    /// <summary>Someone is comparing right now.</summary>
    public static bool AnyOpen => s_open.Count > 0;

    /// <summary>Is it still showing its "before"? (Not after leaving GPose.)</summary>
    public static bool IsOpen(object key) => s_open.ContainsKey(key);

    public static void End(object key) => s_open.Remove(key);

    /// <summary>
    /// Everything back to how it is now. True when something had to change:
    /// a pose takes a few frames to get onto the body, so wait for that before saving it.
    /// </summary>
    public static bool EndAll(bool onlySettings = false)
    {
        bool any = false;
        foreach(var (key, (back, settings)) in s_open.ToArray())
        {
            if(onlySettings && !settings)
                continue;
            any = true;
            try
            {
                back();
            }
            catch(Exception ex)
            {
                Brio.Log.Error(ex, "Couldn't bring something back after comparing.");
            }
            s_open.Remove(key);
        }
        return any;
    }

    public static void LeaveGPose()
    {
        EndAll(onlySettings: true); // the actors, lights and cameras are gone already
        s_open.Clear();
        Forgotten?.Invoke();
    }
}

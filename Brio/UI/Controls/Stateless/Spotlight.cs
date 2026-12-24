using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using System;
using System.Numerics;

namespace Brio.UI.Controls.Stateless;

/// <summary>
/// "Where is it?" For a few seconds a button or row gets a soft pulsing outline. The guide's Show me buttons
/// turn it on; whatever draws the thing calls <see cref="Mark"/> right after it.
/// </summary>
public static class Spotlight
{
    private static string s_id = "";
    private static long s_since;
    private const int Lasts = 5000;

    public static void Show(string id)
    {
        s_id = id;
        s_since = Environment.TickCount64;
    }

    public static bool Is(string id) => s_id == id && Environment.TickCount64 - s_since < Lasts;

    /// <summary>True for a moment after it was asked for: time to open a header and scroll to it.</summary>
    public static bool Opening(string id) => Is(id) && Environment.TickCount64 - s_since < 300;

    /// <summary>Outlines the last thing drawn, when it's the one that was asked for.</summary>
    public static void Mark(string id)
    {
        if(Is(id))
            Outline(ImGui.GetItemRectMin(), ImGui.GetItemRectMax());
    }

    public static void Outline(Vector2 min, Vector2 max)
    {
        float unit = ImGuiHelpers.GlobalScale;
        float time = (Environment.TickCount64 - s_since) / 1000f;
        float pulse = 0.5f - (0.5f * MathF.Cos(time * 5f));
        float fade = Math.Clamp((Lasts / 1000f) - time, 0f, 1f);
        var grow = new Vector2((2f + (3f * pulse)) * unit);
        var dl = ImGui.GetWindowDrawList();
        var window = ImGui.GetWindowPos();
        dl.PushClipRect(window, window + ImGui.GetWindowSize(), false);
        dl.AddRect(min - grow, max + grow, ImGui.GetColorU32(new Vector4(1f, 0.55f, 0.8f, fade * (0.55f + (0.45f * pulse)))), 8f * unit, ImDrawFlags.None, 2.5f * unit);
        dl.PopClipRect();
    }
}

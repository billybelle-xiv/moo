using Brio.Config;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using System;
using System.Globalization;
using System.Numerics;

namespace Brio.UI.Controls.Stateless;

// The color pickers, with the last colors you used at the bottom. They're shared by every picker.
public static partial class ImBrio
{
    private const int MaxRecentColors = 10;
    private static Vector3? s_newColor;  // being picked right now
    private static uint s_newColorFrom;
    private static int s_newColorFrame;

    public static bool ColorEdit3(ImU8String label, ref Vector3 color, ImGuiColorEditFlags flags = ImGuiColorEditFlags.None)
    {
        Span<byte> name = stackalloc byte[label.Length];
        label.Span.CopyTo(name);
        bool changed = ImGui.ColorEdit3(label, ref color, flags);
        return AddRecentColors(name, ref color, changed);
    }

    public static bool ColorEdit4(ImU8String label, ref Vector4 color, ImGuiColorEditFlags flags = ImGuiColorEditFlags.None)
    {
        Span<byte> name = stackalloc byte[label.Length];
        label.Span.CopyTo(name);
        bool changed = ImGui.ColorEdit4(label, ref color, flags);
        var rgb = new Vector3(color.X, color.Y, color.Z);
        bool any = AddRecentColors(name, ref rgb, changed);
        if(any && !changed)
            color = new Vector4(rgb, color.W);
        return any;
    }

    // ImGui's own picker is a popup called "picker" inside the control: opening it again adds to the end of it.
    private static bool AddRecentColors(ReadOnlySpan<byte> name, ref Vector3 color, bool changed)
    {
        ImGui.PushID(name);
        uint id = ImGui.GetID("picker");
        if(changed)
            Picking(id, color);
        if(ImGui.BeginPopup("picker"))
        {
            if(s_newColorFrom == id)
                s_newColorFrame = ImGui.GetFrameCount(); // still trying things out
            changed |= RecentColors(ref color);
            ImGui.EndPopup();
        }
        ImGui.PopID();
        KeepNewColor();
        return changed;
    }

    /// <summary>Call it with what was picked in a picker that's always open.</summary>
    public static void Picking(uint id, Vector3 color)
    {
        if(s_newColor is not null && s_newColorFrom != id)
            KeepNewColor(now: true);
        s_newColor = Vector3.Clamp(color, Vector3.Zero, Vector3.One);
        s_newColorFrom = id;
        s_newColorFrame = ImGui.GetFrameCount();
    }

    // Once you're done with a color, it goes in front.
    private static void KeepNewColor(bool now = false)
    {
        if(s_newColor is not { } color || (!now && (ImGui.GetFrameCount() - s_newColorFrame < 3 || ImGui.IsAnyItemActive())))
            return;
        s_newColor = null;
        if(ConfigurationService.Instance is not { } config)
            return;
        var recent = config.Configuration.Interface.RecentColors;
        var hex = $"#{(int)MathF.Round(color.X * 255f):X2}{(int)MathF.Round(color.Y * 255f):X2}{(int)MathF.Round(color.Z * 255f):X2}";
        if(recent.Count > 0 && recent[0] == hex)
            return;
        recent.Remove(hex);
        recent.Insert(0, hex);
        if(recent.Count > MaxRecentColors)
            recent.RemoveRange(MaxRecentColors, recent.Count - MaxRecentColors);
        config.Save();
    }

    /// <summary>A row with the last colors you used. True when you clicked one.</summary>
    public static bool RecentColors(ref Vector3 color)
    {
        KeepNewColor();
        var recent = ConfigurationService.Instance?.Configuration.Interface.RecentColors;
        if(recent is null || recent.Count == 0)
            return false;
        bool picked = false;
        ImGui.TextDisabled("Used lately");
        var size = new Vector2(18f * ImGuiHelpers.GlobalScale);
        for(int i = 0; i < recent.Count; i++)
        {
            if(recent[i].Length != 7 || !uint.TryParse(recent[i].AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgb))
                continue;
            var swatch = new Vector3((rgb >> 16) & 255, (rgb >> 8) & 255, rgb & 255) / 255f;
            if(i > 0)
                ImGui.SameLine(0f, 4f * ImGuiHelpers.GlobalScale);
            if(ImGui.ColorButton($"{recent[i]}###recent_color_{i}", new Vector4(swatch, 1f), ImGuiColorEditFlags.NoAlpha, size))
            {
                color = swatch;
                picked = true;
            }
        }
        return picked;
    }
}

using Dalamud.Bindings.ImGui;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace Brio.UI.Controls.Stateless;

// BillyBrio's own look for the everyday controls. They keep ImGui's behaviour and exact size (the real
// control is still there, drawn invisibly), so nothing around them moves.
public static partial class ImBrio
{
    private static readonly Dictionary<uint, float> s_switchPositions = [];

    /// <summary>A checkbox drawn as a small switch that slides.</summary>
    public static bool Checkbox(ImU8String label, ref bool value)
    {
        var pos = ImGui.GetCursorScreenPos();
        float height = ImGui.GetFrameHeight();
        uint id = ImGui.GetID(label.Span);

        ImGui.PushStyleColor(ImGuiCol.FrameBg, 0u);
        ImGui.PushStyleColor(ImGuiCol.FrameBgHovered, 0u);
        ImGui.PushStyleColor(ImGuiCol.FrameBgActive, 0u);
        ImGui.PushStyleColor(ImGuiCol.CheckMark, 0u);
        bool clicked = ImGui.Checkbox(label, ref value);
        ImGui.PopStyleColor(4);

        if(!ImGui.IsItemVisible())
            return clicked;

        // Slide towards the new side instead of jumping.
        float target = value ? 1f : 0f;
        float at = target;
        if(s_switchPositions.TryGetValue(id, out var last) && last != target)
        {
            float step = ImGui.GetIO().DeltaTime * 9f;
            at = last < target ? MathF.Min(target, last + step) : MathF.Max(target, last - step);
        }
        if(at != last || !s_switchPositions.ContainsKey(id))
            s_switchPositions[id] = at;

        float inset = MathF.Round(height * 0.2f);
        var min = new Vector2(pos.X, pos.Y + inset);
        var max = new Vector2(pos.X + height + 1f, pos.Y + height - inset);
        float radius = (max.Y - min.Y) * 0.5f;

        var drawList = ImGui.GetWindowDrawList();
        drawList.AddRectFilled(min, max, ImGui.GetColorU32(ImGui.IsItemHovered() ? ImGuiCol.FrameBgActive : ImGuiCol.FrameBgHovered), radius);
        if(at > 0f)
            drawList.AddRectFilled(min, max, Fade(ImGui.GetColorU32(ImGuiCol.TabActive), at), radius);

        var knob = new Vector2(min.X + radius + ((max.X - min.X - (radius * 2f)) * at), min.Y + radius);
        drawList.AddCircleFilled(knob, radius * 0.72f, at > 0.5f ? ImGui.GetColorU32(Vector4.One) : ImGui.GetColorU32(ImGuiCol.TextDisabled), 20);

        return clicked;
    }

    /// <summary>
    /// PixieDot's polka dots, in the colorway's own light color. Draw them after the background and before the text.
    /// </summary>
    public static void PolkaDots(ImDrawListPtr drawList, Vector2 min, Vector2 max, float rounding)
    {
        // Every other row is shifted by half a step.
        const uint strength = 60; // of 255: easy to see, and the text on top still reads well
        uint dot = ImGui.GetColorU32((global::Brio.UI.Theming.ThemeManager.CurrentTheme.Accent.AccentColorLight & 0x00FFFFFFu) | (strength << 24));
        float scale = Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale;
        float step = 13f * scale, radius = 2.4f * scale;
        drawList.PushClipRect(min, max, true);
        int row = 0;
        for(float y = min.Y + (step * 0.3f); y < max.Y + radius; y += step * 0.62f, row++)
            for(float x = min.X + (step * (row % 2 == 0 ? 0.45f : 0.95f)); x < max.X + radius; x += step)
            {
                // Not over the rounded corners.
                bool nearSide = x - radius < min.X + rounding || x + radius > max.X - rounding, nearEdge = y - radius < min.Y + rounding || y + radius > max.Y - rounding;
                if(!(nearSide && nearEdge))
                    drawList.AddCircleFilled(new Vector2(x, y), radius, dot, 12);
            }
        drawList.PopClipRect();
    }

    /// <summary>A slider whose bar fills up to its value. Ctrl+click still lets you type a number.</summary>
    public static bool FillSlider(ImU8String label, ref float value, float min, float max)
    {
        DrawSliderFill(SliderFraction(value, min, max, false));
        bool changed = ImGui.SliderFloat(label, ref value, min, max);
        ImGui.PopStyleColor(5);
        return changed;
    }

    public static bool FillSlider(ImU8String label, ref float value, float min, float max, ImU8String format, ImGuiSliderFlags flags = ImGuiSliderFlags.None)
    {
        DrawSliderFill(SliderFraction(value, min, max, flags.HasFlag(ImGuiSliderFlags.Logarithmic)));
        bool changed = ImGui.SliderFloat(label, ref value, min, max, format, flags);
        ImGui.PopStyleColor(5);
        return changed;
    }

    /// <summary>The same for a slider of whole numbers.</summary>
    public static bool FillSlider(ImU8String label, ref int value, int min, int max)
    {
        DrawSliderFill(SliderFraction(value, min, max, false));
        bool changed = ImGui.SliderInt(label, ref value, min, max);
        ImGui.PopStyleColor(5);
        return changed;
    }

    public static bool FillSlider(ImU8String label, ref int value, int min, int max, ImU8String format, ImGuiSliderFlags flags = ImGuiSliderFlags.None)
    {
        DrawSliderFill(SliderFraction(value, min, max, flags.HasFlag(ImGuiSliderFlags.Logarithmic)));
        bool changed = ImGui.SliderInt(label, ref value, min, max, format, flags);
        ImGui.PopStyleColor(5);
        return changed;
    }

    private static float SliderFraction(float value, float min, float max, bool logarithmic)
    {
        if(min == max || !float.IsFinite(value))
            return 0f;

        float at = logarithmic && min > 0f && max > 0f && value > 0f
            ? MathF.Log(value / min) / MathF.Log(max / min)
            : (value - min) / (max - min);
        return Math.Clamp(at, 0f, 1f);
    }

    // Draws the bar where the next slider goes, and makes ImGui's own bar and handle invisible (5 colors to pop).
    private static void DrawSliderFill(float fraction)
    {
        var style = ImGui.GetStyle();
        var pos = ImGui.GetCursorScreenPos();
        var end = pos + new Vector2(ImGui.CalcItemWidth(), ImGui.GetFrameHeight());

        if(end.X > pos.X && ImGui.IsRectVisible(pos, end))
        {
            // The same spot ImGui puts the middle of its handle, so the fill follows the mouse exactly.
            float grab = MathF.Min(style.GrabMinSize, end.X - pos.X - 4f);
            float x = pos.X + 2f + (grab * 0.5f) + ((end.X - pos.X - 4f - grab) * fraction);

            bool hovered = ImGui.IsWindowHovered() && ImGui.IsMouseHoveringRect(pos, end);
            var drawList = ImGui.GetWindowDrawList();
            drawList.AddRectFilled(pos, end, ImGui.GetColorU32(hovered ? ImGuiCol.FrameBgHovered : ImGuiCol.FrameBg), style.FrameRounding);

            drawList.PushClipRect(pos, new Vector2(x, end.Y), true);
            drawList.AddRectFilled(pos, end, Fade(ImGui.GetColorU32(ImGuiCol.TabActive), hovered ? 0.7f : 0.55f), style.FrameRounding);
            drawList.PopClipRect();

            float tall = (end.Y - pos.Y) * 0.2f;
            drawList.AddRectFilled(new Vector2(x - 1f, pos.Y + tall), new Vector2(x + 1f, end.Y - tall), ImGui.GetColorU32(ImGuiCol.SliderGrab), 1f);
        }

        ImGui.PushStyleColor(ImGuiCol.FrameBg, 0u);
        ImGui.PushStyleColor(ImGuiCol.FrameBgHovered, 0u);
        ImGui.PushStyleColor(ImGuiCol.FrameBgActive, 0u);
        ImGui.PushStyleColor(ImGuiCol.SliderGrab, 0u);
        ImGui.PushStyleColor(ImGuiCol.SliderGrabActive, 0u);
    }

    private static uint Fade(uint color, float amount)
        => (color & 0x00FFFFFF) | ((uint)((color >> 24) * Math.Clamp(amount, 0f, 1f)) << 24);

    // Section titles: a little accent bar, the title, and a line that fades out.
    private static void DrawSectionTitle(Vector2 pos, float width, float height, string label)
    {
        var drawList = ImGui.GetWindowDrawList();
        float scale = Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale;
        float textHeight = ImGui.GetTextLineHeight();
        float textY = pos.Y + ((height - textHeight) * 0.5f);

        drawList.AddRectFilled(new Vector2(pos.X + scale, textY + (3f * scale)), new Vector2(pos.X + (4f * scale), textY + textHeight - (3f * scale)),
            ImGui.GetColorU32(ImGuiCol.CheckMark), 2f * scale);

        float textX = pos.X + (11f * scale);
        drawList.AddText(new Vector2(textX, textY), ImGui.GetColorU32(ImGuiCol.Text), label);

        float lineX = textX + ImGui.CalcTextSize(label).X + (10f * scale);
        float lineY = MathF.Round(pos.Y + (height * 0.5f));
        if(lineX < pos.X + width)
        {
            uint solid = ImGui.GetColorU32(ImGuiCol.Separator);
            uint clear = solid & 0x00FFFFFF;
            drawList.AddRectFilledMultiColor(new Vector2(lineX, lineY), new Vector2(pos.X + width, lineY + MathF.Max(1f, scale)), solid, clear, clear, solid);
        }
    }
}

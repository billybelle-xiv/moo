using Brio.Capabilities.Core;
using Brio.UI.Controls.Core;
using Brio.UI.Controls.Stateless;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Brio.UI.Theming;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace Brio.UI.Widgets.Core;

public class WidgetHelpers
{
    public static void DrawBodies(IEnumerable<Capability> capabilities)
    {
        foreach(var w in capabilities)
        {
            if(!w.Entity.IsAttached)
                break;

            DrawBody(w.Widget);
        }
    }

    public static void DrawBody(IWidget? widget)
    {
        if(widget == null || !widget.Flags.HasFlag(WidgetFlags.DrawBody))
            return;

        using(ImRaii.PushId(widget.GetType().Name))
        {
            ImGuiTreeNodeFlags treeFlags = ImGuiTreeNodeFlags.None;

            if(widget.Flags.HasFlag(WidgetFlags.DefaultOpen))
                treeFlags |= ImGuiTreeNodeFlags.DefaultOpen;

            // The guide's Show me buttons open the section they're about.
            if(widget is World.Lights.LightContainerWidget && (Spotlight.Opening("lights") || Spotlight.Opening("bloom") || Spotlight.Opening("filter")))
                ImGui.SetNextItemOpen(true);

            if(widget.HeaderSubtitle is { } subtitle)
            {
                if(DrawDottedHeader(widget.HeaderName, subtitle, treeFlags))
                    widget.DrawBody();
            }
            else if(widget.Flags.HasFlag(WidgetFlags.HasAdvanced))
            {
                if(DrawHeaderWithAdvancedButton(widget, treeFlags))
                {
                    widget.DrawBody();
                }
            }
            else
            {
                if(DrawHeaderWithAdvancedButton(widget, treeFlags, false))
                {
                    widget.DrawBody();
                }
            }
        }
    }

    private static bool DrawHeaderWithAdvancedButton(IWidget widget, ImGuiTreeNodeFlags treeFlags, bool showAdvancedButton = true)
    {
        // This was made by Ny for Glamourer, by "stealing" the concept from Brio, so I am now "stealing" the better implementation back. Thanks Ny <3

        var style = ImGui.GetStyle();
        var buttonSize = new Vector2(25 * ImGuiHelpers.GlobalScale, ImGui.GetFrameHeight());
        var savedCursor = ImGui.GetCursorPos();
        var headerWidth = ImGui.GetContentRegionAvail().X;
        var drawList = ImGui.GetWindowDrawList();

        if(showAdvancedButton)
        {
            headerWidth -= buttonSize.X;

            ImGui.SetCursorPosX(savedCursor.X + headerWidth);
            bool buttonClicked = ImGui.InvisibleButton("###advanced_btn", buttonSize);
            bool buttonHovered = ImGui.IsItemHovered();

            if(buttonHovered)
            {
                ImBrio.AttachToolTip($"Advanced {widget.HeaderName}");
            }

            if(buttonClicked)
            {
                widget.ToggleAdvancedWindow();
            }

            var btnMin = ImGui.GetItemRectMin();
            var btnMax = ImGui.GetItemRectMax();

            uint btnBg = (buttonHovered, buttonHovered && ImGui.IsMouseDown(ImGuiMouseButton.Left)) switch
            {
                (true, true) => ImGui.GetColorU32(ImGuiCol.ButtonActive),
                (true, false) => ImGui.GetColorU32(ImGuiCol.ButtonHovered),
                (false, _) => ImGui.GetColorU32(ImGuiCol.Header),
            };

            drawList.AddRectFilled(btnMin, btnMax, btnBg, style.FrameRounding, ImDrawFlags.RoundCornersRight);

            using(ImRaii.PushFont(UiBuilder.IconFont))
            {
                var iconStr = FontAwesomeIcon.SquareArrowUpRight.ToIconString();
                var iconSize = ImGui.CalcTextSize(iconStr);

                drawList.AddText(btnMin + (buttonSize - iconSize) * 0.5f, ImGui.GetColorU32(ImGuiCol.Text), iconStr);
            }

            ImGui.SetCursorPos(savedCursor);
        }

        var upperLeft = ImGui.GetCursorScreenPos();
        var lowerRight = upperLeft + new Vector2(headerWidth, ImGui.GetFrameHeight());

        uint headerBg = (ImGui.IsMouseHoveringRect(upperLeft, lowerRight - new Vector2(0.001f, 0f)), ImGui.IsMouseDown(ImGuiMouseButton.Left)) switch
        {
            (true, true) => ImGui.GetColorU32(ImGuiCol.HeaderActive),
            (true, false) => ImGui.GetColorU32(ImGuiCol.HeaderHovered),
            (false, _) => ImGui.GetColorU32(ImGuiCol.Header),
        };

        var roundingFlags = showAdvancedButton ? ImDrawFlags.RoundCornersLeft : ImDrawFlags.RoundCornersAll;
        drawList.AddRectFilled(upperLeft, lowerRight, headerBg, style.FrameRounding, roundingFlags);

        // Turns out you can do this, The things I learn
        using var _ = ImRaii.PushColor(ImGuiCol.Header, UIConstants.Transparent)
                            .Push(ImGuiCol.HeaderHovered, UIConstants.Transparent)
                            .Push(ImGuiCol.HeaderActive, UIConstants.Transparent);

        return ImGui.CollapsingHeader(widget.HeaderName, treeFlags);
    }

    /// <summary>BillyBrio: a taller header with a small second line, on soft polka dots in the colorway's own color.</summary>
    private static bool DrawDottedHeader(string title, string subtitle, ImGuiTreeNodeFlags treeFlags)
    {
        var style = ImGui.GetStyle();
        var drawList = ImGui.GetWindowDrawList();
        float scale = ImGuiHelpers.GlobalScale;
        float line = ImGui.GetTextLineHeight();
        float height = MathF.Round((line * 2f) + (11f * scale));
        var min = ImGui.GetCursorScreenPos();
        var max = min + new Vector2(ImGui.GetContentRegionAvail().X, height);

        bool hovered = ImGui.IsWindowHovered() && ImGui.IsMouseHoveringRect(min, max - new Vector2(0.001f, 0f));
        drawList.AddRectFilled(min, max, ImGui.GetColorU32(!hovered ? ImGuiCol.Header : ImGui.IsMouseDown(ImGuiMouseButton.Left) ? ImGuiCol.HeaderActive : ImGuiCol.HeaderHovered), style.FrameRounding);

        // Every other row is shifted by half a step. Barely there, so the text stays easy to read.
        uint dot = ImGui.GetColorU32((ThemeManager.CurrentTheme.Accent.AccentColorLight & 0x00FFFFFFu) | (26u << 24));
        float step = 13f * scale, radius = 2.4f * scale, corner = style.FrameRounding;
        drawList.PushClipRect(min, max, true);
        int row = 0;
        for(float y = min.Y + (step * 0.3f); y < max.Y + radius; y += step * 0.62f, row++)
            for(float x = min.X + (step * (row % 2 == 0 ? 0.45f : 0.95f)); x < max.X + radius; x += step)
            {
                // Not over the rounded corners.
                bool nearSide = x - radius < min.X + corner || x + radius > max.X - corner, nearEdge = y - radius < min.Y + corner || y + radius > max.Y - corner;
                if(!(nearSide && nearEdge))
                    drawList.AddCircleFilled(new Vector2(x, y), radius, dot, 12);
            }
        drawList.PopClipRect();

        bool open;
        using(ImRaii.PushColor(ImGuiCol.Header, UIConstants.Transparent).Push(ImGuiCol.HeaderHovered, UIConstants.Transparent).Push(ImGuiCol.HeaderActive, UIConstants.Transparent))
        using(ImRaii.PushStyle(ImGuiStyleVar.FramePadding, new Vector2(style.FramePadding.X, (height - line) * 0.5f)))
            open = ImGui.CollapsingHeader("###header", treeFlags);

        var text = new Vector2(min.X + line + (style.FramePadding.X * 3f), min.Y + MathF.Round(5f * scale));
        drawList.PushClipRect(min, max - new Vector2(style.FramePadding.X, 0f), true);
        drawList.AddText(text, ImGui.GetColorU32(ImGuiCol.Text), title);
        drawList.AddText(text + new Vector2(0f, line + scale), ImGui.GetColorU32(ImGuiCol.TextDisabled), subtitle);
        drawList.PopClipRect();
        return open;
    }

    public static void DrawQuickIcons(IEnumerable<Capability> capabilities)
    {
        bool drewAny = false;
        foreach(var w in capabilities)
        {
            if(!w.Entity.IsAttached)
                break;

            drewAny = true;
            DrawQuickIconSection(w);
            ImGui.SameLine();
        }

        if(drewAny)
            ImGui.NewLine();
    }

    public static void DrawQuickIconSection(Capability capability)
        => DrawQuickIconSection(capability.Widget);

    public static void DrawQuickIconSection(IWidget? widget)
    {
        if(widget == null || !widget.Flags.HasFlag(WidgetFlags.DrawQuickIcons))
            return;

        using(ImRaii.PushId(widget.GetType().Name))
        {
            widget.DrawQuickIcons();
        }
    }
}

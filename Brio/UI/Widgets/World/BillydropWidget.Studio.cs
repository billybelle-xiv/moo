using Brio.Game.World;
using Brio.UI.Controls.Stateless;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using System;
using System.IO;
using System.Numerics;

namespace Brio.UI.Widgets.World;

// BillyBrio: the studio parts of BillyDrop.
public partial class BillydropWidget
{
    private static float SliderWidth => ImBrio.GetRemainingWidth() - (90 * ImGuiHelpers.GlobalScale);

    private static bool Slider(string label, float value, float min, float max, string format, string tip, out float now)
    {
        now = value;
        ImGui.SetNextItemWidth(SliderWidth);
        bool changed = ImBrio.FillSlider(label, ref now, min, max, format);
        ImBrio.AttachToolTip(tip);
        return changed;
    }

    private static void DrawStudioControls(FlatBackgroundSettings s)
    {
        DrawPicture(s);
        DrawStudioWall(s);
        DrawShadow(s);
        DrawGlow(s);
    }

    private static void DrawPicture(FlatBackgroundSettings s)
    {
        bool on = s.PictureEnabled;
        if(ImBrio.Checkbox("Your own picture###flatbg_pic", ref on))
        {
            s.PictureEnabled = on;
            if(on && s.PicturePath.Length == 0)
                PickPicture(s);
        }
        ImBrio.AttachToolTip("Any picture from your PC as the backdrop: a room, a sky, a painting.\nIt takes the place of the color and the gradient. Transparent screenshots leave it out.");
        if(!s.PictureEnabled)
            return;

        ImGui.Indent();
        if(ImGui.Button(s.PicturePath.Length == 0 ? "Pick a picture...###flatbg_pic_pick" : "Another picture...###flatbg_pic_pick"))
            PickPicture(s);
        if(s.PicturePath.Length > 0)
        {
            ImGui.SameLine();
            ImGui.TextDisabled(Path.GetFileName(s.PicturePath));
        }
        if(FlatBackgroundRenderer.PictureTrouble.Length > 0)
            ImGui.TextColored(new Vector4(1f, 0.5f, 0.5f, 1f), FlatBackgroundRenderer.PictureTrouble);
        if(s.PicturePath.Length > 0)
        {
            if(Slider("Zoom###flatbg_pic_zoom", s.PictureZoom, 1f, 4f, "%.2fx", "1 = it just covers the screen.", out var zoom))
                s.PictureZoom = zoom;
            if(Slider("Left / Right###flatbg_pic_x", s.PictureX, -1f, 1f, "%.2f", "Which side of it you see, when it's wider than the screen or zoomed in.", out var x))
                s.PictureX = x;
            if(Slider("Up / Down###flatbg_pic_y", s.PictureY, -1f, 1f, "%.2f", "Which part of it you see, when it's taller than the screen or zoomed in.", out var y))
                s.PictureY = y;
            if(Slider("Blur###flatbg_pic_blur", s.PictureBlur, 0f, 1f, "%.2f", "Out of focus, like behind someone in a real photo. A little makes your character stand out.", out var blur))
                s.PictureBlur = blur;
            if(Slider("Brightness###flatbg_pic_light", s.PictureBrightness, 0f, 2f, "%.2f", "Darker or lighter, to match the light on your character.", out var light))
                s.PictureBrightness = light;
            bool flip = s.PictureFlip;
            if(ImBrio.Checkbox("Mirrored###flatbg_pic_flip", ref flip))
                s.PictureFlip = flip;
            ImGui.SameLine();
            if(ImGui.SmallButton("Reset picture###flatbg_pic_reset"))
                (s.PictureZoom, s.PictureX, s.PictureY, s.PictureBlur, s.PictureBrightness, s.PictureFlip) = (1f, 0f, 0f, 0f, 1f, false);
        }
        ImGui.Unindent();
    }

    private static void PickPicture(FlatBackgroundSettings s)
        => UIManager.Instance.FileDialogManager.OpenFileDialog("Pick a backdrop picture###flatbg_pic_dialog", "Pictures{.png,.jpg,.jpeg,.webp,.bmp}", (picked, path) =>
        {
            if(picked)
                (s.PicturePath, s.PictureEnabled) = (path, true);
            else if(s.PicturePath.Length == 0)
                s.PictureEnabled = false;
        });

    private static void DrawStudioWall(FlatBackgroundSettings s)
    {
        bool on = s.StudioEnabled;
        if(ImBrio.Checkbox("Curved studio wall###flatbg_studio", ref on))
            s.StudioEnabled = on;
        ImBrio.AttachToolTip("The floor bends up into the wall without a line, like the paper roll in a photo studio.\nTransparent screenshots leave it out.");
        if(!s.StudioEnabled)
            return;
        ImGui.Indent();
        if(Slider("Strength###flatbg_studio_strength", s.StudioStrength, 0f, 1f, "%.2f", "How much you see of it.", out var strength))
            s.StudioStrength = strength;
        if(Slider("Floor light###flatbg_studio_floor", s.StudioFloor, -1f, 1f, "%.2f", "Below 0 the floor is darker than the wall, above 0 it's lighter.", out var floor))
            s.StudioFloor = floor;
        if(Slider("Distance###flatbg_studio_distance", s.StudioDistance, 0.5f, 12f, "%.1f m", "How far behind your characters the wall is.", out var distance))
            s.StudioDistance = distance;
        if(Slider("Curve###flatbg_studio_curve", s.StudioCurve, 0.1f, 6f, "%.1f m", "Low = a corner, high = one long bend.", out var curve))
            s.StudioCurve = curve;
        if(ImGui.SmallButton("Reset wall###flatbg_studio_reset"))
            (s.StudioStrength, s.StudioFloor, s.StudioDistance, s.StudioCurve) = (0.7f, 0.5f, 3f, 2f);
        ImGui.Unindent();
    }

    private static void DrawShadow(FlatBackgroundSettings s)
    {
        bool on = s.ShadowEnabled;
        if(ImBrio.Checkbox("Soft shadow###flatbg_shadow", ref on))
            s.ShadowEnabled = on;
        ImBrio.AttachToolTip("A soft shadow on the floor under your characters and the things you spawned, so they stand instead of float.\nIt follows the pose. You don't see it on a black backdrop, and transparent screenshots leave it out.");
        if(!s.ShadowEnabled)
            return;
        ImGui.Indent();
        if(Slider("Darkness###flatbg_shadow_strength", s.ShadowStrength, 0f, 1f, "%.2f", "How dark it gets.", out var strength))
            s.ShadowStrength = strength;
        if(Slider("Spread###flatbg_shadow_reach", s.ShadowReach, 0f, 1f, "%.2f", "Low = only where they touch the floor, high = wide and soft.", out var reach))
            s.ShadowReach = reach;
        if(ImGui.SmallButton("Reset shadow###flatbg_shadow_reset"))
            (s.ShadowStrength, s.ShadowReach) = (0.6f, 0.5f);
        ImGui.Unindent();
    }

    private static void DrawGlow(FlatBackgroundSettings s)
    {
        bool on = s.GlowEnabled;
        if(ImBrio.Checkbox("Backdrop light###flatbg_glow", ref on))
            s.GlowEnabled = on;
        ImBrio.AttachToolTip("A soft light on the backdrop behind your character. Drag the little sun on the screen to move it.\nIt only lights the backdrop. Transparent screenshots leave it out.");
        if(!s.GlowEnabled)
            return;
        ImGui.Indent();
        var color = s.GlowColor;
        ImGui.SetNextItemWidth(SliderWidth);
        if(ImBrio.ColorEdit3("Color###flatbg_glow_color", ref color))
            s.GlowColor = color;
        if(Slider("Strength###flatbg_glow_strength", s.GlowStrength, 0f, 1f, "%.2f", "How bright it is.", out var strength))
            s.GlowStrength = strength;
        if(Slider("Size###flatbg_glow_size", s.GlowSize, 0.05f, 2f, "%.2f", "1 = about as big as the screen is tall.", out var size))
            s.GlowSize = size;
        bool follow = s.GlowFollow;
        if(ImBrio.Checkbox("Stay behind my characters###flatbg_glow_follow", ref follow))
        {
            s.GlowFollow = follow;
            (s.GlowX, s.GlowY) = (0f, 0f);
        }
        ImBrio.AttachToolTip("On: it moves along when the camera or your characters move.\nOff: it stays at the same spot on the screen.");
        ImGui.SameLine();
        if(ImGui.SmallButton("Reset light###flatbg_glow_reset"))
            (s.GlowStrength, s.GlowSize, s.GlowX, s.GlowY, s.GlowFollow, s.GlowColor) = (0.6f, 0.5f, 0f, 0f, true, new Vector3(1f, 0.93f, 0.82f));
        ImGui.Unindent();
        DrawSun(s);
    }

    /// <summary>The handle on the screen, while these settings are open.</summary>
    private static void DrawSun(FlatBackgroundSettings s)
    {
        if(FlatBackgroundRenderer.IsCapturing || FlatBackgroundRenderer.Instance is not { } renderer || FlatBackgroundService.Instance is not { } service)
            return;
        var screen = ImGui.GetMainViewport();
        float radius = 13f * ImGuiHelpers.GlobalScale;
        var at = screen.Pos + (Vector2.Clamp(renderer.GlowSpot(service), new Vector2(0.02f), new Vector2(0.98f)) * screen.Size);

        ImGui.SetNextWindowPos(at, ImGuiCond.Always, new Vector2(0.5f));
        ImGui.SetNextWindowSize(new Vector2(radius * 2.6f));
        using var tight = Dalamud.Interface.Utility.Raii.ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, Vector2.Zero).Push(ImGuiStyleVar.WindowMinSize, Vector2.One);
        if(ImGui.Begin("###flatbg_glow_sun", ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoMove
            | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoNav))
        {
            ImGui.InvisibleButton("###flatbg_glow_drag", new Vector2(radius * 2.6f));
            bool held = ImGui.IsItemActive(), hovered = ImGui.IsItemHovered();
            if(held && screen.Size.Y > 0)
            {
                var moved = ImGui.GetIO().MouseDelta / screen.Size.Y;
                (s.GlowX, s.GlowY) = (Math.Clamp(s.GlowX + moved.X, -3f, 3f), Math.Clamp(s.GlowY + moved.Y, -3f, 3f));
            }
            else if(hovered)
                ImGui.SetTooltip("The backdrop light. Drag it.");
            var draw = ImGui.GetWindowDrawList();
            uint fill = ImGui.GetColorU32(new Vector4(s.GlowColor, 1f)), edge = ImGui.GetColorU32(new Vector4(0f, 0f, 0f, held || hovered ? 0.9f : 0.55f));
            draw.AddCircleFilled(at, radius * 0.55f, fill);
            draw.AddCircle(at, radius * 0.55f, edge, 0, 2f);
            for(int i = 0; i < 8; i++)
            {
                var way = new Vector2(MathF.Cos(i * MathF.PI / 4f), MathF.Sin(i * MathF.PI / 4f));
                draw.AddLine(at + (way * radius * 0.78f), at + (way * radius * 1.12f), edge, 4f);
                draw.AddLine(at + (way * radius * 0.8f), at + (way * radius * 1.08f), fill, 2f);
            }
        }
        ImGui.End();
    }
}

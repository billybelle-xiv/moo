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
        bool changed = ImBrio.FillSlider(label, ref now, min, max, format, ImGuiSliderFlags.AlwaysClamp);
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
            DrawPicturePlace(s);
            DrawPictureDepth(s);
            if(Slider("Brightness###flatbg_pic_light", s.PictureBrightness, 0f, 2f, "%.2f", "Darker or lighter, to match the light on your character.", out var light))
                s.PictureBrightness = light;
            if(Slider("Your lights###flatbg_pic_lit", s.PictureLit, 0f, 2f, "%.2f", "How much the lights you set up in BillyBrio shine on the picture: color, place, reach and flicker.\nLike on a painted wall behind your characters, so a light has to reach that far.\nMake the picture darker with Brightness first and it shows a lot better.", out var lit))
                s.PictureLit = Math.Clamp(lit, 0f, 4f);
            bool flip = s.PictureFlip;
            if(ImBrio.Checkbox("Mirrored###flatbg_pic_flip", ref flip))
                s.PictureFlip = flip;
            ImGui.SameLine();
            if(ImGui.SmallButton("Reset picture###flatbg_pic_reset"))
            {
                (s.PictureZoom, s.PictureMoveX, s.PictureMoveY, s.PictureBlur, s.PictureBrightness, s.PictureFlip) = (1f, 0f, 0f, 0f, 1f, false);
                (s.PictureYaw, s.PicturePitch, s.PictureRoll, s.PictureInWorld, s.PicturePlaced) = (0f, 0f, 0f, false, false);
                (s.PictureDepth, s.PictureHorizon, s.PictureSharp, s.PictureGlow, s.PictureLit) = (0f, 0.5f, 1f, 0.4f, 0f);
            }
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

    private static readonly string[] s_studioShapes = ["Paper roll", "White room"], s_floorKinds = ["Glossy", "Clear water"];

    private static void DrawStudioWall(FlatBackgroundSettings s)
    {
        bool on = s.StudioEnabled;
        if(ImBrio.Checkbox("Photo studio set###flatbg_studio", ref on))
        {
            s.StudioEnabled = on;
            s.StudioPlaced = false;
        }
        ImBrio.AttachToolTip("A real studio backdrop that stands behind your characters, in your backdrop color.\nIt stays where it is, so you can walk around it with the camera.\nTransparent screenshots leave it out.");
        if(!s.StudioEnabled)
            return;
        ImGui.Indent();
        int shape = Math.Clamp(s.StudioShape, 0, 1);
        if(ImBrio.ButtonSelectorStrip("flatbg_studio_shape", Vector2.Zero, ref shape, s_studioShapes))
        {
            s.StudioShape = shape;
            (s.StudioWidth, s.StudioDistance, s.StudioCurve) = shape == 0 ? (3.2f, 2f, 1f) : (8f, 3f, 1.2f);
        }
        ImBrio.AttachToolTip("Paper roll: hangs from a stand and rolls out under their feet.\nWhite room: walls on three sides with no corners, as far as you can see.");
        if(ImGui.Button("Put it behind them###flatbg_studio_place"))
        {
            s.StudioPlaced = false;
            s.StudioTwist = 0f;
        }
        ImBrio.AttachToolTip("Puts it down again: behind your characters, the way you're looking now.");

        if(Slider("Turn###flatbg_studio_twist", s.StudioTwist, -180f, 180f, "%.0f\u00b0", "Turns it around your characters.", out var twist))
            s.StudioTwist = twist;
        if(Slider("Width###flatbg_studio_width", s.StudioWidth, 1f, 20f, "%.1f m", "How wide it is.", out var width))
            s.StudioWidth = width;
        if(Slider("Distance###flatbg_studio_distance", s.StudioDistance, 0.3f, 12f, "%.1f m", "How far behind your characters the wall is.", out var distance))
            s.StudioDistance = distance;
        if(Slider("Curve###flatbg_studio_curve", s.StudioCurve, 0.05f, 6f, "%.2f m", "How round the floor bends up. Low = nearly a corner.", out var curve))
            s.StudioCurve = curve;
        if(s.StudioShape == 0)
        {
            if(Slider("Height###flatbg_studio_height", s.StudioHeight, 1f, 10f, "%.1f m", "How high the roll hangs.", out var height))
                s.StudioHeight = height;
            if(Slider("Front###flatbg_studio_front", s.StudioFront, 0f, 10f, "%.1f m", "How far the paper comes to the front.", out var front))
                s.StudioFront = front;
            if(Slider("Around it###flatbg_studio_around", s.StudioAround, 0f, 1f, "%.2f", "How bright it is next to the paper. 0 = black.", out var around))
                s.StudioAround = around;
            bool stand = s.StudioStand;
            if(ImBrio.Checkbox("Show the stand###flatbg_studio_stand", ref stand))
                s.StudioStand = stand;
        }
        if(Slider("Depth###flatbg_studio_strength", s.StudioStrength, 0f, 1f, "%.2f", "How strong the light and dark on it is. 0 = just the flat color.", out var strength))
            s.StudioStrength = strength;
        if(Slider("Floor light###flatbg_studio_floor", s.StudioFloor, -1f, 1f, "%.2f", "Below 0 the floor is darker, above 0 it's lighter.", out var floor))
            s.StudioFloor = floor;
        if(ImGui.SmallButton("Reset set###flatbg_studio_reset"))
        {
            var fresh = new FlatBackgroundSettings();
            (s.StudioStrength, s.StudioFloor, s.StudioTwist, s.StudioHeight, s.StudioFront, s.StudioAround, s.StudioStand) = (fresh.StudioStrength, fresh.StudioFloor, 0f, fresh.StudioHeight, fresh.StudioFront, fresh.StudioAround, true);
            (s.StudioWidth, s.StudioDistance, s.StudioCurve) = s.StudioShape == 0 ? (3.2f, 2f, 1f) : (8f, 3f, 1.2f);
        }
        ImGui.Unindent();
    }

    private static void DrawShadow(FlatBackgroundSettings s)
    {
        bool on = s.ShadowEnabled;
        if(ImBrio.Checkbox("Shadow###flatbg_shadow", ref on))
        {
            s.ShadowEnabled = on;
            s.ShadowPlaced = false;
        }
        ImBrio.AttachToolTip("A shadow under your characters and the things you spawned, on the floor and up the studio wall.\nIt follows the pose. On a black backdrop, pick a lighter color for it. Transparent screenshots leave it out.");
        if(!s.ShadowEnabled)
            return;
        ImGui.Indent();
        var color = s.ShadowColor;
        ImGui.SetNextItemWidth(SliderWidth);
        if(ImBrio.ColorEdit3("Color###flatbg_shadow_color", ref color))
            s.ShadowColor = color;
        ImBrio.AttachToolTip("A dark version of your backdrop color looks the most real. Bright ones look like a glow.");
        if(Slider("Strength###flatbg_shadow_strength", s.ShadowStrength, 0f, 1f, "%.2f", "How dark it gets.", out var strength))
            s.ShadowStrength = strength;
        if(Slider("Softness###flatbg_shadow_reach", s.ShadowReach, 0f, 1f, "%.2f", "Low = sharp and close to their feet, high = wide and soft.", out var reach))
            s.ShadowReach = reach;
        if(Slider("To one side###flatbg_shadow_side", s.ShadowSide, 0f, 1f, "%.2f", "0 = only under them, like on a cloudy day. 1 = falls to one side, like from a lamp.", out var one))
            s.ShadowSide = one;
        if(s.ShadowSide > 0f)
        {
            if(Slider("Light from###flatbg_shadow_angle", s.ShadowAngle, -180f, 180f, "%.0f\u00b0", "Where the lamp is. The shadow falls the other way.", out var angle))
                s.ShadowAngle = angle;
            if(Slider("Light height###flatbg_shadow_height", s.ShadowHeight, 10f, 90f, "%.0f\u00b0", "Low = a long shadow, 90 = right above them.", out var height))
                s.ShadowHeight = height;
        }
        if(ImGui.SmallButton("Reset shadow###flatbg_shadow_reset"))
            (s.ShadowStrength, s.ShadowReach, s.ShadowSide, s.ShadowAngle, s.ShadowHeight, s.ShadowColor) = (0.75f, 0.5f, 0.8f, 35f, 50f, Vector3.Zero);
        ImGui.Unindent();
    }

    private static void DrawWater(FlatBackgroundSettings s)
    {
        if(Slider("Mirror###flatbg_floor_strength", s.FloorStrength, 0f, 1f, "%.2f", "How clearly it mirrors. From low down it always does more than from above, like real water.", out var strength))
            s.FloorStrength = strength;
        if(Slider("Ripples###flatbg_water_ripples", s.FloorRipples, 0f, 1f, "%.2f", "0 = perfectly still.", out var ripples))
            s.FloorRipples = ripples;
        if(s.FloorRipples > 0f)
        {
            if(Slider("Ripple size###flatbg_water_size", s.FloorRippleSize, 0.2f, 4f, "%.2f", "Small = a pond, big = open water.", out var size))
                s.FloorRippleSize = size;
            if(Slider("Ripple speed###flatbg_water_speed", s.FloorRippleSpeed, 0f, 3f, "%.2f", "0 = frozen. They hold still for a screenshot by themselves.", out var speed))
                s.FloorRippleSpeed = speed;
        }
        var color = s.FloorTint;
        ImGui.SetNextItemWidth(SliderWidth);
        if(ImBrio.ColorEdit3("Water color###flatbg_water_color", ref color))
            s.FloorTint = color;
        if(Slider("Color strength###flatbg_water_tint", s.FloorTintAmount, 0f, 1f, "%.2f", "0 = completely clear.", out var tint))
            s.FloorTintAmount = tint;
        if(ImGui.SmallButton("Reset water###flatbg_water_reset"))
            (s.FloorStrength, s.FloorRipples, s.FloorRippleSize, s.FloorRippleSpeed, s.FloorTint, s.FloorTintAmount) = (0.6f, 0.35f, 1f, 1f, new Vector3(0.45f, 0.75f, 0.85f), 0.18f);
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

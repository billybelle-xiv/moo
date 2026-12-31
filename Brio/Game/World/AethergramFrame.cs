using Brio.UI.Controls.Stateless;
using Brio.Config;
using Brio.Game.GPose;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Plugin;
using System;
using System.Numerics;

namespace Brio.Game.World;

/// <summary>
/// BillyBrio: a frame for the shape your post will be (Aethergram, the photo app in the
/// Aetherphone plugin, or anywhere else): square, portrait 4:5, landscape, story 9:16 or a
/// round profile picture. Everything outside the frame is dimmed while you pose, and
/// BillyBrio's screenshots can be saved cropped to it. Only draws: it never catches clicks.
/// </summary>
public class AethergramFrame : IDisposable
{
    public static AethergramFrame? Instance { get; private set; }

    public enum Shape
    {
        Off = 0, Square = 1, Portrait = 2, Landscape = 3, Story = 4, ProfilePicture = 5, FullPortrait = 6,
        // More shapes (in the dropdown)
        Portrait45 = 7, Widescreen = 8, Portrait23 = 9, Landscape32 = 10, PhoneWallpaper = 11,
        Cinematic = 12, BannerX = 13, BannerDiscord = 14, Landscape43 = 15,
    }

    public static readonly (Shape Shape, string Name, string Hint, float Ratio)[] Shapes =
    [
        (Shape.Square, "Square (1:1)", "A regular square post.", 1f),
        (Shape.Portrait, "Portrait (3:4)", "Tall post. Aethergram's profile grid and Explore use 3:4 tiles,\nso this fills them exactly.", 3f / 4f),
        (Shape.Landscape, "Landscape (1.91:1)", "Wide post.", 1.91f),
        (Shape.Story, "Story / Reel (9:16)", "Full-screen phone shape. The shaded strips at the top and bottom are where\nthe app's name, buttons and caption usually sit, so keep faces out of them.", 9f / 16f),
        (Shape.FullPortrait, "Full portrait (your screen, upright)", "Your screen's own shape turned on its side (1440 x 2560 on a 2560 x 1440 screen),\nwith nothing drawn over it. Best with Portrait Mode, which fills it completely.", 0f),
        (Shape.ProfilePicture, "Profile picture (circle)", "Shows the round crop a profile picture gets.\nThe saved picture is the square around the circle.", 1f),
    ];

    /// <summary>Less common shapes, kept in a dropdown so the main list stays short.</summary>
    public static readonly (Shape Shape, string Name, string Hint, float Ratio)[] MoreShapes =
    [
        (Shape.Portrait45, "Portrait (4:5)", "The classic tall Instagram post. Also a good tall shape for X, Bluesky and Discord.", 4f / 5f),
        (Shape.Widescreen, "Widescreen (16:9)", "YouTube thumbnails, desktop wallpapers and wide posts.", 16f / 9f),
        (Shape.Portrait23, "Photo portrait (2:3)", "The classic photo and print shape (4x6 prints). Pinterest's favorite.", 2f / 3f),
        (Shape.Landscape32, "Photo landscape (3:2)", "The classic photo and print shape, wide.", 3f / 2f),
        (Shape.PhoneWallpaper, "Phone wallpaper (9:19.5)", "Modern phones are taller than 9:16, so a wallpaper needs this shape to not get cut off.", 9f / 19.5f),
        (Shape.Cinematic, "Cinematic (21:9)", "The movie still letterbox look.", 21f / 9f),
        (Shape.BannerX, "X / Twitter header (3:1)", "A profile header banner.", 3f),
        (Shape.BannerDiscord, "Discord profile banner (5:2)", "A Discord profile banner.", 5f / 2f),
        (Shape.Landscape43, "Landscape (4:3)", "The older camera, vintage look.", 4f / 3f),
    ];

    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly GPoseService _gPoseService;
    private readonly ConfigurationService _config;

    public AethergramFrame(IDalamudPluginInterface pluginInterface, GPoseService gPoseService, ConfigurationService config)
    {
        _pluginInterface = pluginInterface;
        _gPoseService = gPoseService;
        _config = config;
        // Drawn by BillyDrop's renderer right after the portrait previewer, so it sits on top of it.
        Instance = this;
    }

    private InterfaceConfiguration Cfg => _config.Configuration.Interface;

    /// <summary>How dark the outside of the frame is (0 when dimming is turned off).</summary>
    private float DimAmount => Cfg.FrameDimOn ? Cfg.FrameDim : 0f;

    private global::Brio.Game.Camera.CameraFrameSettings? _noCameraFrame;

    /// <summary>
    /// The frame settings in use: the current camera's own (each camera remembers its frame,
    /// and it's saved with it). A camera without one yet starts from the frame you used last.
    /// </summary>
    private global::Brio.Game.Camera.CameraFrameSettings F
    {
        get
        {
            var cam = global::Brio.Game.Camera.VirtualCameraManager.Instance?.CurrentCamera;
            if(cam is not null)
                return cam.Frame ??= global::Brio.Game.Camera.CameraFrameSettings.From(Cfg);
            return _noCameraFrame ??= global::Brio.Game.Camera.CameraFrameSettings.From(Cfg);
        }
    }

    /// <summary>A frame setting changed: also remember it as "the frame you used last".</summary>
    private void Changed()
    {
        F.CopyTo(Cfg);
        _config.ApplyChange();
    }

    public Shape Current
    {
        get => (Shape)F.Shape;
        set
        {
            if(value != Shape.Off)
                F.LastShape = (int)value;
            F.Shape = (int)value;
            Changed();
        }
    }

    public bool IsOn => Current != Shape.Off;

    public void Toggle() => Current = IsOn ? Shape.Off : (Shape)Math.Clamp(F.LastShape, 1, 15);

    private static float RatioOf(Shape s)
    {
        if(s == Shape.FullPortrait)
        {
            var screen = ScreenPixels(); // your screen, turned on its side
            return screen.X > 0 && screen.Y > 0 ? Math.Min(screen.X, screen.Y) / Math.Max(screen.X, screen.Y) : 9f / 16f;
        }
        foreach(var x in Shapes)
            if(x.Shape == s)
                return x.Ratio;
        foreach(var x in MoreShapes)
            if(x.Shape == s)
                return x.Ratio;
        return 1f;
    }

    /// <summary>
    /// What a cropped screenshot keeps. <paramref name="rotate"/>: turn the shot by this angle
    /// first (Portrait Mode: the game draws the tall shot sideways, using the screen's full width
    /// as its height), then keep <paramref name="min01"/>..<paramref name="max01"/> of the result.
    /// </summary>
    public static bool TryGetCrop(bool normalShot, out Vector2 min01, out Vector2 max01, out float rotate)
    {
        min01 = Vector2.Zero;
        max01 = Vector2.One;
        rotate = 0;
        var inst = Instance;
        if(inst is null || !inst.IsOn || !inst.Cfg.FrameCropShots)
            return false;

        var screen = ScreenPixels();
        if(PortraitAngle() is { } angle)
        {
            if(normalShot && inst.Cfg.FramePreviewerOnAtShot && !BuiltInPreviewer)
            {
                // The Vertical Previewer is still on: the shot is the upright preview on screen.
                var (dmin, dmax) = inst.DisplayBox(screen, angle);
                min01 = Vector2.Clamp(dmin / screen, Vector2.Zero, Vector2.One);
                max01 = Vector2.Clamp(dmax / screen, Vector2.Zero, Vector2.One);
                return true;
            }
            // The sideways full-size shot: turn it upright, then cut.
            var upright = UprightSize(screen, angle);
            var (umin, umax) = inst.Rect(upright);
            min01 = umin / upright;
            max01 = umax / upright;
            rotate = angle;
            return true;
        }

        var (min, max) = inst.Rect(screen);
        min01 = min / screen;
        max01 = max / screen;
        return true;
    }

    // ---------- Portrait Mode (camera turned on its side + ReShade's Vertical Previewer) ----------

    /// <summary>The previewer's turn, when Portrait Mode is on with the Vertical Previewer fix.</summary>
    private static float? PortraitAngle()
    {
        if(!global::Brio.UI.VerticalPreviewMapping.IsPortraitPreviewOn)
            return null;
        float a = global::Brio.UI.VerticalPreviewMapping.AngleRadiansFor(ConfigurationService.Instance.Configuration.Posing);
        return MathF.Abs(a) < 0.01f ? null : a;
    }

    /// <summary>
    /// Zoom to fill: with BillyBrio's own previewer in Portrait Mode, the preview grows and moves
    /// so the frame's edges reach the edges of your screen. Null when it's not zooming.
    /// </summary>
    public static (float K, Vector2 Center)? ZoomPlacement(Vector2 screen)
    {
        var inst = Instance;
        if(inst is null || !inst.IsOn || !inst.F.Zoom || !BuiltInPreviewer)
            return null;
        if(PortraitAngle() is not { } angle || screen.X < 1 || screen.Y < 1)
            return null;
        var upright = UprightSize(screen, angle);
        var (fmin, fmax) = inst.Rect(upright);
        var f = fmax - fmin;
        if(f.X < 1 || f.Y < 1)
            return null;
        // Turned upright, the frame keeps its width and height: fit it to the screen.
        float k = MathF.Min(screen.X / f.X, screen.Y / f.Y);
        var frameCenter = (fmin + fmax) / 2f;
        var center = screen / 2f - k * (frameCenter - upright / 2f);
        return (k, center);
    }

    /// <summary>BillyBrio's own previewer: never in the shot.</summary>
    private static bool BuiltInPreviewer => ConfigurationService.Instance.Configuration.Posing.BuiltInVerticalPreview;

    /// <summary>The size of the upright picture (the sideways one turned back up).</summary>
    private static Vector2 UprightSize(Vector2 screen, float angle)
        => MathF.Abs(MathF.Round(MathF.Sin(angle))) > 0.5f ? new Vector2(screen.Y, screen.X) : screen;

    /// <summary>A point in the upright picture → the game's (sideways) screen. Same turn as the previewer shader.</summary>
    private static Vector2 UprightToGame(Vector2 p, Vector2 upright, Vector2 screen, float angle)
    {
        float c = MathF.Round(MathF.Cos(angle)), sn = MathF.Round(MathF.Sin(angle));
        var d = p - upright / 2f;
        return screen / 2f + new Vector2(d.X * c + d.Y * sn, -d.X * sn + d.Y * c);
    }

    /// <summary>A point in the upright picture → where you see it inside the previewer on screen.</summary>
    private static Vector2 UprightToDisplay(Vector2 p, Vector2 upright, Vector2 screen, float angle)
        => global::Brio.UI.VerticalPreviewMapping.GameToDisplay(UprightToGame(p, upright, screen, angle), screen, ConfigurationService.Instance.Configuration.Posing);

    private (Vector2 Min, Vector2 Max) DisplayBox(Vector2 screen, float angle)
    {
        var upright = UprightSize(screen, angle);
        var (umin, umax) = Rect(upright);
        var a = UprightToDisplay(umin, upright, screen, angle);
        var b = UprightToDisplay(umax, upright, screen, angle);
        return (Vector2.Min(a, b), Vector2.Max(a, b));
    }

    /// <summary>The frame's rectangle on a picture of this size (in pixels).</summary>
    private (Vector2 Min, Vector2 Max) Rect(Vector2 px)
    {
        float ratio = RatioOf(Current);
        float size = Math.Clamp(F.Size, 0.3f, 1f);
        float w, h;
        if(px.X / px.Y > ratio)
        {
            h = px.Y * size;
            w = h * ratio;
        }
        else
        {
            w = px.X * size;
            h = w / ratio;
        }
        var room = new Vector2(px.X - w, px.Y - h) / 2f;
        var center = px / 2f + new Vector2(Math.Clamp(F.OffsetX, -1f, 1f), Math.Clamp(F.OffsetY, -1f, 1f)) * room; // (a typed number can be anything)
        var min = center - new Vector2(w, h) / 2f;
        var max = center + new Vector2(w, h) / 2f;
        return (min, max);
    }

    /// <summary>The biggest the saved shot can be right now (before Custom Resolution / double size).</summary>
    public Vector2 ShotSize()
    {
        var screen = ScreenPixels();
        if(PortraitAngle() is { } angle && (!Cfg.FramePreviewerOnAtShot || BuiltInPreviewer))
        {
            var (a, b) = Rect(UprightSize(screen, angle));
            return b - a;
        }
        if(PortraitAngle() is { } angle2)
        {
            var (a, b) = DisplayBox(screen, angle2);
            return b - a;
        }
        var (min, max) = Rect(screen);
        return max - min;
    }

    private static Vector2 ScreenPixels()
    {
        var vp = ImGui.GetMainViewport();
        return vp.Size;
    }

    public void DrawOverlay()
    {
        try
        {
            if(!IsOn || !_gPoseService.IsGPosing || FlatBackgroundRenderer.IsCapturing)
                return;

            var vp = ImGui.GetMainViewport();
            var screen = vp.Size;
            var s0 = vp.Pos;
            var s1 = vp.Pos + screen;

            // Normally the frame sits on the screen as is. In Portrait Mode it's worked out on the
            // upright picture and shown inside the Vertical Previewer (same mapping as the posing tools).
            float? portrait = PortraitAngle();
            Vector2 canvas = portrait is { } pa ? UprightSize(screen, pa) : screen;
            var origin = vp.Pos;
            Func<Vector2, Vector2> map = portrait is { } angle
                ? p => origin + UprightToDisplay(p, canvas, screen, angle)
                : p => origin + p;

            var (fmin, fmax) = Rect(canvas);
            var c0 = map(fmin);
            var c1 = map(fmax);
            var min = Vector2.Min(c0, c1);
            var max = Vector2.Max(c0, c1);

            var draw = ImGui.GetBackgroundDrawList();
            uint dim = ImGui.GetColorU32(new Vector4(0f, 0f, 0f, Math.Clamp(DimAmount, 0f, 1f)));
            uint line = ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.85f));
            uint soft = ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.3f));

            // Dim everything outside the frame
            draw.AddRectFilled(s0, new Vector2(s1.X, min.Y), dim);
            draw.AddRectFilled(new Vector2(s0.X, max.Y), s1, dim);
            draw.AddRectFilled(new Vector2(s0.X, min.Y), new Vector2(min.X, max.Y), dim);
            draw.AddRectFilled(new Vector2(max.X, min.Y), new Vector2(s1.X, max.Y), dim);

            var size = max - min;

            if(Current == Shape.ProfilePicture)
            {
                var c = (min + max) / 2f;
                float r = size.X / 2f;
                // Dim the corners outside the circle
                var corner = ImGui.GetColorU32(new Vector4(0f, 0f, 0f, Math.Clamp(DimAmount * 0.8f, 0f, 1f)));
                draw.PushClipRect(min, max, true); // only the corners inside the square
                draw.PathClear();
                for(int i = 0; i <= 64; i++)
                {
                    float a = MathF.PI * 2f * i / 64f;
                    draw.PathLineTo(c + new Vector2(MathF.Cos(a), MathF.Sin(a)) * (r + size.X * 0.15f));
                }
                draw.PathStroke(corner, size.X * 0.3f);
                draw.PopClipRect();
                draw.AddCircle(c, r, line, 96, 2f);
            }
            else
            {
                draw.AddRect(min, max, line, 0f, ImDrawFlags.None, 2f);
            }

            var fsize = fmax - fmin;

            if(Current == Shape.Story)
            {
                // Where the app's own name/buttons and caption usually go (in the upright picture)
                uint band = ImGui.GetColorU32(new Vector4(1f, 0.85f, 0.4f, 0.14f));
                float top = fsize.Y * 0.13f, bottom = fsize.Y * 0.2f;
                FilledBox(draw, map, fmin, new Vector2(fmax.X, fmin.Y + top), band);
                FilledBox(draw, map, new Vector2(fmin.X, fmax.Y - bottom), fmax, band);
                if(portrait is null)
                {
                    draw.AddText(min + new Vector2(8, 6), soft, "name & buttons");
                    draw.AddText(new Vector2(min.X + 8, max.Y - bottom + 6), soft, "caption & replies");
                }
            }

            if(Cfg.FrameLevelLine && Lean() is { } lean)
            {
                var middle = (fmin + fmax) * 0.5f;
                var spot = map(middle);
                var right = Vector2.Normalize(map(middle + new Vector2(0.05f, 0f)) - spot);
                var down = Vector2.Normalize(map(middle + new Vector2(0f, 0.05f)) - spot);
                float unit = Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale, half = 90f * unit, degrees = lean * 180f / MathF.PI;
                bool level = MathF.Abs(degrees) < 0.4f;
                uint color = level ? 0xFF8CF29Eu : 0xFF6EC8FFu;
                draw.AddLine(spot - (right * half), spot - (right * half * 0.7f), soft, 2f * unit); // where level is
                draw.AddLine(spot + (right * half * 0.7f), spot + (right * half), soft, 2f * unit);
                var along = (right * MathF.Cos(lean)) + (down * MathF.Sin(lean));
                draw.AddLine(spot - (along * half * 0.66f), spot + (along * half * 0.66f), color, 2f * unit);
                if(!level)
                    draw.AddText(spot + (down * 8f * unit), color, $"{MathF.Abs(degrees):0.0}\u00b0");
            }

            if(F.Grid)
            {
                if(F.Guide == 2)
                {
                    draw.AddLine(map(fmin), map(fmax), soft, 1f);
                    draw.AddLine(map(new Vector2(fmax.X, fmin.Y)), map(new Vector2(fmin.X, fmax.Y)), soft, 1f);
                }
                for(int i = 1; i <= 2 && F.Guide != 2; i++)
                {
                    float at = F.Guide == 1 ? (i == 1 ? 0.381966f : 0.618034f) : i / 3f;
                    float x = fmin.X + (fsize.X * at);
                    float y = fmin.Y + (fsize.Y * at);
                    draw.AddLine(map(new Vector2(x, fmin.Y)), map(new Vector2(x, fmax.Y)), soft, 1f);
                    draw.AddLine(map(new Vector2(fmin.X, y)), map(new Vector2(fmax.X, y)), soft, 1f);
                }
            }

            if(portrait is not null)
            {
                var shot = ShotSize();
                draw.AddText(new Vector2(min.X + 6, max.Y + 4), soft,
                    Cfg.FramePreviewerOnAtShot && !BuiltInPreviewer ? $"{shot.X:0} x {shot.Y:0} (the previewer is on in the shot)" : $"{shot.X:0} x {shot.Y:0} upright (before Custom Resolution)");
            }
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "[Frame] Drawing the frame failed, so it was turned off.");
            F.Shape = 0;
        }
    }

    /// <summary>How far the horizon leans in the picture (radians), or null when you look straight up or down.</summary>
    private static unsafe float? Lean()
    {
        var cameras = FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager.Instance();
        var camera = cameras == null ? null : cameras->GetActiveCamera();
        if(camera == null)
            return null;
        var viewport = ImGui.GetMainViewport();
        var middle = viewport.Pos + (viewport.Size * 0.5f);
        float step = viewport.Size.Y * 0.1f;
        Vector3 Towards(Vector2 spot) => camera->CameraBase.SceneCamera.ScreenPointToRay(spot).Direction;
        var right = Vector3.Normalize(Towards(middle + new Vector2(step, 0f)) - Towards(middle - new Vector2(step, 0f)));
        var up = Vector3.Normalize(Towards(middle - new Vector2(0f, step)) - Towards(middle + new Vector2(0f, step)));
        if(!float.IsFinite(right.Y + up.Y) || (right.Y * right.Y) + (up.Y * up.Y) < 0.04f)
            return null;
        // A camera on its side for tall pictures is level too.
        return MathF.IEEERemainder(MathF.Atan2(right.Y, up.Y), MathF.PI / 2f);
    }

    /// <summary>What's around BillyBrio's preview: black, or the sideways picture like ReShade's previewer.</summary>
    public static void DrawBehindChoice(PosingConfiguration posing)
    {
        ImGui.TextDisabled("Around the preview:");
        ImGui.SameLine();
        if(ImGui.RadioButton("Black###prev_behind_black", !posing.BuiltInPreviewShowBehind))
        {
            posing.BuiltInPreviewShowBehind = false;
            ConfigurationService.Instance.ApplyChange();
        }
        ImGui.SameLine();
        if(ImGui.RadioButton("The sideways picture###prev_behind_pic", posing.BuiltInPreviewShowBehind))
        {
            posing.BuiltInPreviewShowBehind = true;
            ConfigurationService.Instance.ApplyChange();
        }
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("Shows the game's real picture (your pose lying on its side) behind the upright preview,\nthe way ReShade's Vertical Previewer does.");
    }

    private static void FilledBox(ImDrawListPtr draw, Func<Vector2, Vector2> map, Vector2 a, Vector2 b, uint col)
    {
        var p0 = map(a);
        var p1 = map(b);
        draw.AddRectFilled(Vector2.Min(p0, p1), Vector2.Max(p0, p1), col);
    }

    /// <summary>The right-click menu next to the frame button.</summary>
    public void DrawControls()
    {
        ImGui.TextUnformatted("Post frame");
        ImGui.TextDisabled("Shows the shape your post will be. Everything outside is dimmed.");
        ImGui.Separator();

        if(ImGui.RadioButton("Off###frame_off", Current == Shape.Off))
            Current = Shape.Off;
        foreach(var (shape, name, hint, _) in Shapes)
        {
            if(ImGui.RadioButton($"{name}###frame_{shape}", Current == shape))
                Current = shape;
            if(ImGui.IsItemHovered())
                ImGui.SetTooltip(hint);
        }

        // The rest, tucked into a dropdown
        string moreLabel = "More shapes...";
        bool usingMore = false;
        foreach(var x in MoreShapes)
            if(x.Shape == Current) { moreLabel = x.Name; usingMore = true; }
        ImGui.RadioButton("###frame_more_radio", usingMore);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(220);
        using(var combo = ImRaii.Combo("###frame_more", moreLabel))
        {
            if(combo.Success)
            {
                foreach(var (shape, name, hint, _) in MoreShapes)
                {
                    if(ImGui.Selectable($"{name}###frame_more_{shape}", Current == shape))
                        Current = shape;
                    if(ImGui.IsItemHovered())
                        ImGui.SetTooltip(hint);
                }
            }
        }

        ImGui.Separator();
        float sz = F.Size * 100f;
        ImGui.SetNextItemWidth(180);
        if(ImBrio.FillSlider("Size###frame_size", ref sz, 30f, 100f, "%.0f%%"))
        {
            F.Size = sz / 100f;
            Changed();
        }
        float ox = F.OffsetX, oy = F.OffsetY;
        ImGui.SetNextItemWidth(180);
        if(ImBrio.FillSlider("Left / right###frame_ox", ref ox, -1f, 1f, "%.2f"))
        {
            F.OffsetX = ox;
            Changed();
        }
        ImGui.SetNextItemWidth(180);
        if(ImBrio.FillSlider("Up / down###frame_oy", ref oy, -1f, 1f, "%.2f"))
        {
            F.OffsetY = oy;
            Changed();
        }
        if(ImGui.SmallButton("Center it###frame_center"))
        {
            F.OffsetX = 0;
            F.OffsetY = 0;
            Changed();
        }

        bool dimOn = Cfg.FrameDimOn;
        if(ImBrio.Checkbox("###frame_dim_on", ref dimOn))
        {
            Cfg.FrameDimOn = dimOn;
            Changed();
        }
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("Dim everything outside the frame (on/off). The amount is kept for next time.");
        ImGui.SameLine();
        float dimAmt = Cfg.FrameDim * 100f;
        ImGui.SetNextItemWidth(180 - ImGui.GetFrameHeight() - ImGui.GetStyle().ItemSpacing.X);
        using(ImRaii.Disabled(!Cfg.FrameDimOn))
        {
            if(ImBrio.FillSlider("Dim outside###frame_dim", ref dimAmt, 0f, 100f, "%.0f%%"))
            {
                Cfg.FrameDim = dimAmt / 100f;
                Changed();
            }
        }

        bool zoom = F.Zoom;
        using(ImRaii.Disabled(!BuiltInPreviewer))
        {
            if(ImBrio.Checkbox("Zoom to fill the screen###frame_zoom", ref zoom))
            {
                F.Zoom = zoom;
                Changed();
            }
        }
        if(ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(BuiltInPreviewer
                ? "In Portrait Mode, the preview zooms in so the frame's edges reach the edges of your screen,\nfor the biggest view of what you're shooting. Posing tools follow it. Your screenshot isn't affected."
                : "Needs BillyBrio's own previewer (below), since BillyBrio can't resize ReShade's.\nWithout Portrait Mode, set Size to 100% for the biggest frame.");

        bool grid = F.Grid;
        if(ImBrio.Checkbox("Guide lines###frame_grid", ref grid))
        {
            F.Grid = grid;
            Changed();
        }
        if(grid)
        {
            foreach(var (kind, name, tip) in new[] { (0, "Thirds", "Two lines each way. Put eyes or your subject where they cross."),
                (1, "Golden ratio", "Like thirds, but closer to the middle: softer and more classic."),
                (2, "Diagonals", "From corner to corner. Lovely for arms, legs, swords and leaning poses.") })
            {
                ImGui.SameLine();
                if(ImGui.RadioButton($"{name}###frame_guide_{kind}", F.Guide == kind))
                {
                    F.Guide = kind;
                    Changed();
                }
                if(ImGui.IsItemHovered())
                    ImGui.SetTooltip(tip);
            }
        }
        bool levelLine = Cfg.FrameLevelLine;
        if(ImBrio.Checkbox("Level line###frame_level", ref levelLine))
        {
            Cfg.FrameLevelLine = levelLine;
            Changed();
        }
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("Shows how far your camera leans, and turns green when it's straight.\nNever in your screenshots.");
        bool crop = Cfg.FrameCropShots;
        if(ImBrio.Checkbox("Crop BillyBrio screenshots to the frame###frame_crop", ref crop))
        {
            Cfg.FrameCropShots = crop;
            Changed();
        }
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("Screenshots taken with BillyBrio's screenshot button come out already cut to the frame,\nready to post. (The game's own screenshot key isn't cropped.)");

        if(IsOn)
        {
            var shot = ShotSize();
            ImGui.TextDisabled($"Saved size: {shot.X:0} x {shot.Y:0} (bigger with Custom Resolution)");
        }

        ImGui.Separator();
        ImGui.TextUnformatted("Portrait Mode (crisper tall shots)");
        var posing = ConfigurationService.Instance.Configuration.Posing;
        bool builtIn = posing.BuiltInVerticalPreview;
        if(ImBrio.Checkbox("Use BillyBrio's own previewer (no ReShade)###frame_builtin_prev", ref builtIn))
        {
            posing.BuiltInVerticalPreview = builtIn;
            if(builtIn)
                posing.VerticalPreviewCompat = true; // the posing tools line up with it the same way
            Changed();
        }
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("In Portrait Mode, BillyBrio shows the sideways picture upright itself, no ReShade shader needed\n(turn ReShade's Vertical Previewer off). It's never in the shot, so screenshots always come out\nfull size. Angle, scale and position are in Settings > Overlay > ReShade Vertical Previewer.");
        if(builtIn)
        {
            using(ImRaii.PushIndent())
                DrawBehindChoice(posing);
        }
        if(PortraitAngle() is null)
        {
            ImGui.TextDisabled("Turn on the camera's Portrait Mode (with Fix Gizmo for Vertical Previewer\non in Settings), and the frame moves into the previewer. Tall shots\nthen use your screen's full width as their height.");
        }
        else if(BuiltInPreviewer)
        {
            ImGui.TextDisabled("On: the frame is in BillyBrio's previewer, and tall shots are saved\nupright at full size.");
            ImGui.TextColored(new Vector4(1f, 0.85f, 0.4f, 1f), "Tip: see a faint box in the preview? Close the game's GPose settings for the cleanest view.");
            ImGui.TextDisabled("It's only on screen: screenshots are taken before the preview and hide the game's windows.");
        }
        else
        {
            ImGui.TextDisabled("On: the frame is in the Vertical Previewer, and tall shots are saved\nupright at full size.");
            bool previewerOn = Cfg.FramePreviewerOnAtShot;
            if(ImBrio.Checkbox("I leave the Vertical Previewer on for the shot###frame_prev_on", ref previewerOn))
            {
                Cfg.FramePreviewerOnAtShot = previewerOn;
                Changed();
            }
            if(ImGui.IsItemHovered())
                ImGui.SetTooltip("Normal screenshots include ReShade. For the crisp, full-size shot, turn the Vertical Previewer\noff (its ReShade key) right after you click the screenshot button, and back on after.\nTick this if you leave it on instead: the shot is then cut from the smaller upright preview.\n(Transparent shots don't include ReShade, so they're always full size.)");
        }
    }

    public void Dispose()
    {
        if(Instance == this)
            Instance = null;
    }
}

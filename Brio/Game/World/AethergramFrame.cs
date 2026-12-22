using Brio.Config;
using Brio.Game.GPose;
using Dalamud.Bindings.ImGui;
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

    public enum Shape { Off = 0, Square = 1, Portrait = 2, Landscape = 3, Story = 4, ProfilePicture = 5, FullPortrait = 6 }

    public static readonly (Shape Shape, string Name, string Hint, float Ratio)[] Shapes =
    [
        (Shape.Square, "Square (1:1)", "A regular square post.", 1f),
        (Shape.Portrait, "Portrait (3:4)", "Tall post. Aethergram's profile grid and Explore use 3:4 tiles,\nso this fills them exactly.", 3f / 4f),
        (Shape.Landscape, "Landscape (1.91:1)", "Wide post.", 1.91f),
        (Shape.Story, "Story / Reel (9:16)", "Full-screen phone shape. The shaded strips at the top and bottom are where\nthe app's name, buttons and caption usually sit, so keep faces out of them.", 9f / 16f),
        (Shape.FullPortrait, "Full portrait (your screen, upright)", "Your screen's own shape turned on its side (1440 x 2560 on a 2560 x 1440 screen),\nwith nothing drawn over it. Best with Portrait Mode, which fills it completely.", 0f),
        (Shape.ProfilePicture, "Profile picture (circle)", "Shows the round crop a profile picture gets.\nThe saved picture is the square around the circle.", 1f),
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

    public Shape Current
    {
        get => (Shape)Cfg.FrameShape;
        set
        {
            if(value != Shape.Off)
                Cfg.FrameLastShape = (int)value;
            Cfg.FrameShape = (int)value;
            _config.ApplyChange();
        }
    }

    public bool IsOn => Current != Shape.Off;

    public void Toggle() => Current = IsOn ? Shape.Off : (Shape)Math.Clamp(Cfg.FrameLastShape, 1, 6);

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
        float size = Math.Clamp(Cfg.FrameSize, 0.3f, 1f);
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
        var center = px / 2f + new Vector2(Cfg.FrameOffsetX, Cfg.FrameOffsetY) * room;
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
            uint dim = ImGui.GetColorU32(new Vector4(0f, 0f, 0f, Math.Clamp(Cfg.FrameDim, 0f, 1f)));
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
                var corner = ImGui.GetColorU32(new Vector4(0f, 0f, 0f, Math.Clamp(Cfg.FrameDim * 0.8f, 0f, 1f)));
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

            if(Cfg.FrameGrid)
            {
                for(int i = 1; i <= 2; i++)
                {
                    float x = fmin.X + fsize.X * i / 3f;
                    float y = fmin.Y + fsize.Y * i / 3f;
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
            Cfg.FrameShape = 0;
        }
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

        ImGui.Separator();
        float sz = Cfg.FrameSize * 100f;
        ImGui.SetNextItemWidth(180);
        if(ImGui.SliderFloat("Size###frame_size", ref sz, 30f, 100f, "%.0f%%"))
        {
            Cfg.FrameSize = sz / 100f;
            _config.ApplyChange();
        }
        float ox = Cfg.FrameOffsetX, oy = Cfg.FrameOffsetY;
        ImGui.SetNextItemWidth(180);
        if(ImGui.SliderFloat("Left / right###frame_ox", ref ox, -1f, 1f, "%.2f"))
        {
            Cfg.FrameOffsetX = ox;
            _config.ApplyChange();
        }
        ImGui.SetNextItemWidth(180);
        if(ImGui.SliderFloat("Up / down###frame_oy", ref oy, -1f, 1f, "%.2f"))
        {
            Cfg.FrameOffsetY = oy;
            _config.ApplyChange();
        }
        if(ImGui.SmallButton("Center it###frame_center"))
        {
            Cfg.FrameOffsetX = 0;
            Cfg.FrameOffsetY = 0;
            _config.ApplyChange();
        }

        float dimAmt = Cfg.FrameDim * 100f;
        ImGui.SetNextItemWidth(180);
        if(ImGui.SliderFloat("Dim outside###frame_dim", ref dimAmt, 0f, 100f, "%.0f%%"))
        {
            Cfg.FrameDim = dimAmt / 100f;
            _config.ApplyChange();
        }

        bool grid = Cfg.FrameGrid;
        if(ImGui.Checkbox("Thirds grid###frame_grid", ref grid))
        {
            Cfg.FrameGrid = grid;
            _config.ApplyChange();
        }
        bool crop = Cfg.FrameCropShots;
        if(ImGui.Checkbox("Crop BillyBrio screenshots to the frame###frame_crop", ref crop))
        {
            Cfg.FrameCropShots = crop;
            _config.ApplyChange();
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
        if(ImGui.Checkbox("Use BillyBrio's own previewer (no ReShade)###frame_builtin_prev", ref builtIn))
        {
            posing.BuiltInVerticalPreview = builtIn;
            if(builtIn)
                posing.VerticalPreviewCompat = true; // the posing tools line up with it the same way
            _config.ApplyChange();
        }
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("In Portrait Mode, BillyBrio shows the sideways picture upright itself, no ReShade shader needed\n(turn ReShade's Vertical Previewer off). It's never in the shot, so screenshots always come out\nfull size. Angle, scale and position are in Settings > Overlay > ReShade Vertical Previewer.");
        if(PortraitAngle() is null)
        {
            ImGui.TextDisabled("Turn on the camera's Portrait Mode (with Fix Gizmo for Vertical Previewer\non in Settings), and the frame moves into the previewer. Tall shots\nthen use your screen's full width as their height.");
        }
        else if(BuiltInPreviewer)
        {
            ImGui.TextDisabled("On: the frame is in BillyBrio's previewer, and tall shots are saved\nupright at full size.");
        }
        else
        {
            ImGui.TextDisabled("On: the frame is in the Vertical Previewer, and tall shots are saved\nupright at full size.");
            bool previewerOn = Cfg.FramePreviewerOnAtShot;
            if(ImGui.Checkbox("I leave the Vertical Previewer on for the shot###frame_prev_on", ref previewerOn))
            {
                Cfg.FramePreviewerOnAtShot = previewerOn;
                _config.ApplyChange();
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

using Brio.Capabilities.World;
using Brio.Game.World;
using Brio.UI.Controls.Stateless;
using Brio.UI.Widgets.Core;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using System;
using System.Numerics;

namespace Brio.UI.Widgets.World;

/// <summary>BillyDrop: the solid color backdrop's settings (its own entity in the list).</summary>
public class BillydropWidget(BillydropCapability capability) : Widget<BillydropCapability>(capability)
{
    public override string HeaderName => "BillyDrop";
    public override WidgetFlags Flags => WidgetFlags.DefaultOpen | WidgetFlags.DrawBody;

    public override void DrawBody() => DrawFlatBackground();

    /// <summary>The little popup from the color square next to Spawn (right-click).</summary>
    public static void DrawQuickPopup()
    {
        var service = FlatBackgroundService.Instance;
        if(service is null)
            return;
        var s = service.Settings;

        bool on = s.Enabled;
        if(ImGui.Checkbox("BillyDrop on###billydrop_quick_on", ref on))
            s.Enabled = on;

        var color = s.Color;
        ImGui.SetNextItemWidth(220 * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale);
        if(ImGui.ColorPicker3("###billydrop_quick_color", ref color, ImGuiColorEditFlags.NoSidePreview | ImGuiColorEditFlags.NoSmallPreview))
        {
            s.Color = color;
            s.Enabled = true;
        }

        bool hideWorld = s.HideWorld;
        if(ImGui.Checkbox("Hide the world###billydrop_quick_void", ref hideWorld))
            s.HideWorld = hideWorld;
        bool hideCreatures = s.HideCreatures;
        if(ImGui.Checkbox("Hide people, NPCs, mobs and minions###billydrop_quick_creatures", ref hideCreatures))
            s.HideCreatures = hideCreatures;
        ImGui.TextDisabled("All settings: click BillyDrop in the list.");
    }

    private static float _lastHue;


    private static void DrawExactColorControls(FlatBackgroundSettings s)
    {
        bool exact = s.ExactColor;
        if(ImGui.Checkbox("Solid color (no gradient)###flatbg_exact", ref exact))
            s.ExactColor = exact;
        ImBrio.AttachToolTip("On: the whole background is exactly this one color, pixel for pixel, with your hair\nrendered exactly like the game draws it.\nOff: a soft gradient from the sky, which can look nice in a picture too.");

        var renderer = FlatBackgroundRenderer.Instance;
        if(!s.ExactColor || renderer is null)
            return;

        bool keepProps = s.KeepSpawnedProps;
        if(ImGui.Checkbox("Show my spawned props###flatbg_keepprops", ref keepProps))
            s.KeepSpawnedProps = keepProps;
        ImBrio.AttachToolTip("On: props you spawned stay visible in front of the color.\nOff: only characters are kept (the cleanest background).");

        bool keepWindows = s.KeepGameWindows;
        if(ImGui.Checkbox("Keep the game's windows visible###flatbg_windows", ref keepWindows))
            s.KeepGameWindows = keepWindows;
        ImBrio.AttachToolTip("On: the game's own windows (like Group Pose Settings) stay readable while the HUD is on.\nOff: the color covers them too. With the HUD hidden, it makes no difference.");

        // Only say something when the pass couldn't start.
        if(renderer.Failed)
        {
            ImGui.TextColored(new Vector4(1f, 0.5f, 0.5f, 1f), renderer.Status);
            if(ImGui.Button("Try again###flatbg_retry"))
                renderer.Retry();
        }
    }

    private static void RgbToHsl(Vector3 rgb, out float h, out float s, out float l)
    {
        float r = Math.Clamp(rgb.X, 0f, 1f), g = Math.Clamp(rgb.Y, 0f, 1f), b = Math.Clamp(rgb.Z, 0f, 1f);
        float max = MathF.Max(r, MathF.Max(g, b));
        float min = MathF.Min(r, MathF.Min(g, b));
        l = (max + min) / 2f;

        if(max - min < 1e-6f)
        {
            h = 0f;
            s = 0f;
            return;
        }

        float d = max - min;
        s = l > 0.5f ? d / (2f - max - min) : d / (max + min);

        if(max == r)
            h = ((g - b) / d + (g < b ? 6f : 0f)) / 6f;
        else if(max == g)
            h = ((b - r) / d + 2f) / 6f;
        else
            h = ((r - g) / d + 4f) / 6f;
    }

    private static Vector3 HslToRgb(float h, float s, float l)
    {
        if(s <= 0f)
            return new Vector3(l, l, l);

        float q = l < 0.5f ? l * (1f + s) : l + s - l * s;
        float p = 2f * l - q;

        static float Channel(float p, float q, float t)
        {
            if(t < 0f) t += 1f;
            if(t > 1f) t -= 1f;
            if(t < 1f / 6f) return p + (q - p) * 6f * t;
            if(t < 1f / 2f) return q;
            if(t < 2f / 3f) return p + (q - p) * (2f / 3f - t) * 6f;
            return p;
        }

        return new Vector3(Channel(p, q, h + 1f / 3f), Channel(p, q, h), Channel(p, q, h - 1f / 3f));
    }

    public static void DrawFlatBackground()
    {
        var service = FlatBackgroundService.Instance;
        if(service is null)
            return;

        var s = service.Settings;

        if(ImBrio.SeparatorTextButton("BillyDrop", FontAwesomeIcon.PowerOff,
            s.Enabled ? "Turn the BillyDrop off" : "Turn the BillyDrop on", toggled: s.Enabled))
        {
            s.Enabled = !s.Enabled;
        }

        if(!s.Enabled)
        {
            ImGui.TextWrapped("A solid color backdrop behind your characters. Your hair renders exactly like the game draws it.");
            ImGui.TextDisabled("Turn it on with the power button above, or the color square next to Spawn.");
            return;
        }

        // Color: RGB picker, then hue / saturation / light-dark sliders that stay in step with it.
        var color = s.Color;
        ImGui.SetNextItemWidth(ImBrio.GetRemainingWidth());
        if(ImGui.ColorEdit3("###flatbg_color", ref color))
            s.Color = color;

        RgbToHsl(s.Color, out var hue, out var saturation, out var lightness);
        // Grey has no hue of its own; remember the last one so the slider doesn't jump.
        if(saturation < 0.001f || lightness <= 0.001f || lightness >= 0.999f)
            hue = _lastHue;
        else
            _lastHue = hue;

        bool hslChanged = false;
        float hueDegrees = hue * 360f;
        ImGui.SetNextItemWidth(ImBrio.GetRemainingWidth() - 90);
        if(ImGui.SliderFloat("Hue###flatbg_hue", ref hueDegrees, 0f, 360f, "%.0f"))
        {
            hue = hueDegrees / 360f;
            _lastHue = hue;
            hslChanged = true;
        }

        float saturationPercent = saturation * 100f;
        ImGui.SetNextItemWidth(ImBrio.GetRemainingWidth() - 90);
        if(ImGui.SliderFloat("Saturation###flatbg_sat", ref saturationPercent, 0f, 100f, "%.0f%%"))
        {
            saturation = saturationPercent / 100f;
            hslChanged = true;
        }

        float lightnessPercent = lightness * 100f;
        ImGui.SetNextItemWidth(ImBrio.GetRemainingWidth() - 90);
        if(ImGui.SliderFloat("Light / Dark###flatbg_light", ref lightnessPercent, 0f, 100f, "%.0f%%"))
        {
            lightness = lightnessPercent / 100f;
            hslChanged = true;
        }
        ImBrio.AttachToolTip("0% = black, 50% = the pure color, 100% = white");

        if(hslChanged)
            s.Color = HslToRgb(hue, saturation, lightness);

        DrawExactColorControls(s);

        // Only for the soft gradient look (solid color off).
        if(!s.ExactColor)
        {
            float opacity = s.Opacity;
            ImGui.SetNextItemWidth(ImBrio.GetRemainingWidth() - 90);
            if(ImGui.SliderFloat("Opacity###flatbg_opacity", ref opacity, 0f, 1f, "%.2f"))
                s.Opacity = opacity;
            ImBrio.AttachToolTip("How strongly the color covers the sky. 0 = the normal sky, 1 = fully your color.");

            float softness = s.Softness;
            ImGui.SetNextItemWidth(ImBrio.GetRemainingWidth() - 90);
            if(ImGui.SliderFloat("Softness###flatbg_softness", ref softness, 0.01f, 50f, "%.2f"))
                s.Softness = softness;
            ImBrio.AttachToolTip("How gradually the background fades in. Low = a crisp edge.");
        }

        bool hideWorld = s.HideWorld;
        if(ImGui.Checkbox("Hide the world###flatbg_void", ref hideWorld))
            s.HideWorld = hideWorld;
        ImBrio.AttachToolTip("Stops drawing the ground, buildings, scenery and weather.\nOff: they're still covered by the color, but they keep casting their shadows and light on your characters.");

        bool hideCreatures = s.HideCreatures;
        if(ImGui.Checkbox("Hide people, NPCs, mobs and minions###flatbg_creatures", ref hideCreatures))
            s.HideCreatures = hideCreatures;
        ImBrio.AttachToolTip("Hides everything out in the world while the BillyDrop is on: other players, NPCs,\nmonsters, minions, mounts, objects, and anything they're holding. Your actors and props stay.\nTo hide only some kinds (or without the BillyDrop): Settings > GPose & Camera.");

        float worldLight = s.WorldLight * 100f;
        ImGui.SetNextItemWidth(ImBrio.GetRemainingWidth() - 90);
        if(ImGui.SliderFloat("World light###flatbg_worldlight", ref worldLight, 0f, 200f, "%.0f%%"))
            s.WorldLight = worldLight / 100f;
        ImBrio.AttachToolTip("Sun, moon and ambient light on your characters.\n0% = off (only your own lights), 100% = normal.");

        if(s.Enabled)
        {
            var perf = FlatBackgroundRenderer.Perf.GpuKnown
                ? $"BillyDrop cost per frame: CPU {FlatBackgroundRenderer.Perf.CpuMs:0.00} ms, GPU {FlatBackgroundRenderer.Perf.GpuMs:0.00} ms"
                : $"BillyDrop cost per frame: CPU {FlatBackgroundRenderer.Perf.CpuMs:0.00} ms, GPU measuring...";
            ImGui.TextDisabled(perf);
            ImBrio.AttachToolTip("How much time BillyDrop itself adds to each frame (smoothed).\nAt 60 FPS a frame has 16.7 ms in total, so anything under about 1 ms is barely noticeable.");
            ImGui.TextDisabled($"Game: {FlatBackgroundRenderer.Perf.Fps:0} FPS, slowest frame in the last second {FlatBackgroundRenderer.Perf.WorstFrameMs:0} ms");
            ImBrio.AttachToolTip("Low FPS = everything is slow. A slowest frame much bigger than 1000 / FPS = hitches (choppy).");
            for(int i = 0; i < FlatBackgroundRenderer.Perf.PartNames.Length; i++)
                ImGui.TextDisabled($"  {FlatBackgroundRenderer.Perf.PartNames[i]}: {FlatBackgroundRenderer.Perf.PartMs[i]:0.00} ms (worst {FlatBackgroundRenderer.Perf.PartWorstMs[i]:0.0} ms)");
            ImGui.TextDisabled($"  Game draws passing the hooks: {FlatBackgroundRenderer.Perf.HookCallsShown} this frame");
            ImGui.TextDisabled($"  Hidden people the game tried to show again: {FlatBackgroundRenderer.Perf.GameReshowsPerSecond}/s");
            ImBrio.AttachToolTip("BillyBrio's work on the CPU, part by part (average per frame, and the slowest single time in the last second).\nA big 'worst' number points at what makes the camera choppy.");
        }

        // Posing quality: lower 3D resolution while posing, full for screenshots.
        var cfg = global::Brio.Config.ConfigurationService.Instance.Configuration.Interface;
        bool posingOn = cfg.PosingQualityEnabled;
        if(ImGui.Checkbox("Smoother posing (lower resolution while posing)###flatbg_posingquality_on", ref posingOn))
        {
            cfg.PosingQualityEnabled = posingOn;
            global::Brio.Config.ConfigurationService.Instance.Save();
            global::Brio.Game.Core.PosingQualityService.Instance?.SettingChanged();
        }
        ImBrio.AttachToolTip("On: the 3D scene is drawn at a lower resolution while you pose, so the camera moves smoothly\n(the game's own 3D Resolution Scaling; windows and text stay sharp).\nScreenshots always switch to 100% for the shot by themselves, so they stay perfect.\nOff: full quality all the time (slower camera on older PCs).\nYour own setting comes back when you leave GPose.");
        if(posingOn)
        {
            int posingPct = Math.Clamp(cfg.PosingRenderScale, 50, 99);
            ImGui.SetNextItemWidth(ImBrio.GetRemainingWidth() - 90);
            if(ImGui.SliderInt("Posing resolution###flatbg_posingquality", ref posingPct, 50, 99, "%d%%"))
            {
                cfg.PosingRenderScale = posingPct;
                global::Brio.Config.ConfigurationService.Instance.Save();
                global::Brio.Game.Core.PosingQualityService.Instance?.SettingChanged();
            }
            ImBrio.AttachToolTip("Lower = smoother camera, softer picture while posing. 70% is a good start.\nScreenshots are always taken at 100%.");
        }

        ImBrio.SeparatorText("Screenshots");
        FlatBackgroundRenderer.DrawPngFolderControls();
    }

}

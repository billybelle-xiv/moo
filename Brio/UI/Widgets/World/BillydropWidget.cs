using Dalamud.Interface.Utility;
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
public partial class BillydropWidget(BillydropCapability capability) : Widget<BillydropCapability>(capability)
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
        if(ImBrio.Checkbox("BillyDrop on###billydrop_quick_on", ref on))
            s.Enabled = on;

        var color = s.Color;
        ImGui.SetNextItemWidth(220 * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale);
        bool picked = ImGui.ColorPicker3("###billydrop_quick_color", ref color, ImGuiColorEditFlags.NoSidePreview | ImGuiColorEditFlags.NoSmallPreview);
        if(picked)
            ImBrio.Picking(ImGui.GetID("###billydrop_quick_color"), color);
        if(ImBrio.RecentColors(ref color) || picked)
        {
            s.Color = color;
            s.Enabled = true;
        }

        bool hideWorld = s.HideWorld;
        if(ImBrio.Checkbox("Hide the world###billydrop_quick_void", ref hideWorld))
            s.HideWorld = hideWorld;
        bool hideCreatures = s.HideCreatures;
        if(ImBrio.Checkbox("Hide people, NPCs, mobs and minions###billydrop_quick_creatures", ref hideCreatures))
            s.HideCreatures = hideCreatures;
        DrawSwatches(s, "quick");
        ImGui.TextDisabled("All settings: click BillyDrop in the list.");
    }

    private static float _lastHue, _lastSaturation;

    // ---------- Shot presets ----------

    private static readonly System.Text.Json.JsonSerializerOptions s_presetJson = new() { IncludeFields = true };
    private static string s_newPresetName = "";
    private static bool s_newPresetCamera = true;

    /// <summary>
    /// Saved looks for a set of pictures: BillyDrop's whole setup (color, gradient, world light,
    /// hiding...) and, if ticked, the camera's zoom (field of view) and tilt. One click applies it.
    /// </summary>
    private static readonly SettingsCompare<FlatBackgroundSettings> s_compare = new(
        () => FlatBackgroundService.Instance?.Settings,
        s =>
        {
            if(FlatBackgroundService.Instance is { } service)
                service.Settings = s;
        },
        s => s.Clone(),
        (from, to) => to.Enabled = from.Enabled);

    private static void DrawShotPresets(FlatBackgroundService service)
    {
        var config = global::Brio.Config.ConfigurationService.Instance;
        if(config is null)
            return;
        var presets = config.Configuration.Interface.ShotPresets;

        ImBrio.Icon(FontAwesomeIcon.Images);
        ImGui.SameLine();
        float addW = ImGui.GetFrameHeight();
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - addW - ImGui.GetStyle().ItemSpacing.X);
        using(var combo = ImRaii.Combo("###billybrio_shot_presets", presets.Count == 0 ? "Shot presets (none saved yet)" : "Shot presets"))
        {
            if(combo.Success)
            {
                int remove = -1;
                for(int i = 0; i < presets.Count; i++)
                {
                    var p = presets[i];
                    if(ImGui.Selectable($"{p.Name}{(p.HasCamera ? "  (with camera)" : "")}###shot_preset_{i}"))
                        ApplyShotPreset(service, p);
                    if(ImGui.IsItemHovered())
                        ImGui.SetTooltip("Click: apply this look.  Right-click: delete it.");
                    if(ImGui.IsItemClicked(ImGuiMouseButton.Right))
                        remove = i;
                }
                if(presets.Count == 0)
                    ImGui.TextDisabled("Set up a look you like, then press + to save it.");
                if(remove >= 0)
                {
                    Brio.Log.Info($"[Shot presets] Deleted \"{presets[remove].Name}\".");
                    presets.RemoveAt(remove);
                    config.ApplyChange();
                }
            }
        }
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("Saved looks for a photo set: BillyDrop's color, gradient, world light and hiding,\nplus (optionally) the camera's zoom and tilt. Pick one to apply it in one click.");

        ImGui.SameLine();
        if(ImBrio.FontIconButton("shot_preset_add", FontAwesomeIcon.Plus, "Save the current look as a shot preset"))
        {
            s_newPresetName = $"Look {presets.Count + 1}";
            ImGui.OpenPopup("###billybrio_shot_preset_save");
        }
        using(var popup = ImRaii.Popup("###billybrio_shot_preset_save"))
        {
            if(popup.Success)
            {
                ImGui.TextUnformatted("Save this look as:");
                ImGui.SetNextItemWidth(220 * ImGuiHelpers.GlobalScale);
                bool enter = ImGui.InputText("###shot_preset_name", ref s_newPresetName, 60, ImGuiInputTextFlags.EnterReturnsTrue);
                ImBrio.Checkbox("Include the camera's zoom and tilt###shot_preset_cam", ref s_newPresetCamera);
                using(ImRaii.Disabled(string.IsNullOrWhiteSpace(s_newPresetName)))
                {
                    if((ImGui.Button("Save###shot_preset_save") || enter) && !string.IsNullOrWhiteSpace(s_newPresetName))
                    {
                        SaveShotPreset(service, s_newPresetName.Trim(), s_newPresetCamera);
                        ImGui.CloseCurrentPopup();
                    }
                }
            }
        }
    }

    private static void SaveShotPreset(FlatBackgroundService service, string name, bool withCamera)
    {
        var config = global::Brio.Config.ConfigurationService.Instance;
        if(config is null)
            return;
        var preset = new global::Brio.Config.BillyShotPreset
        {
            Name = name,
            BillyDrop = System.Text.Json.JsonSerializer.Serialize(service.Settings, s_presetJson),
        };
        var camera = global::Brio.Game.Camera.VirtualCameraManager.Instance?.CurrentCamera;
        if(withCamera && camera is not null)
        {
            preset.HasCamera = true;
            preset.FoV = camera.FoV;
            preset.Tilt = camera.PivotRotation;
        }
        var presets = config.Configuration.Interface.ShotPresets;
        presets.RemoveAll(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)); // same name: replace it
        presets.Add(preset);
        config.ApplyChange();
        Brio.Log.Info($"[Shot presets] Saved \"{name}\"{(preset.HasCamera ? " (with camera)" : "")}.");
    }

    private static void ApplyShotPreset(FlatBackgroundService service, global::Brio.Config.BillyShotPreset preset)
    {
        try
        {
            var loaded = System.Text.Json.JsonSerializer.Deserialize<FlatBackgroundSettings>(preset.BillyDrop, s_presetJson);
            if(loaded is not null)
            {
                // Copied onto the current settings (other parts of BillyBrio hold on to that object).
                foreach(var prop in typeof(FlatBackgroundSettings).GetProperties())
                    if(prop.CanRead && prop.CanWrite)
                        prop.SetValue(service.Settings, prop.GetValue(loaded));
            }
            var camera = global::Brio.Game.Camera.VirtualCameraManager.Instance?.CurrentCamera;
            if(preset.HasCamera && camera is not null && !camera.IsCutsceneCamera
                && global::Brio.Game.Camera.VirtualCameraManager.Instance?.IsCurrentCameraHardLocked != true)
            {
                camera.FoV = preset.FoV;
                camera.PivotRotation = preset.Tilt;
            }
            Brio.Log.Info($"[Shot presets] Applied \"{preset.Name}\".");
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, $"[Shot presets] Couldn't apply \"{preset.Name}\".");
            Brio.PopToast($"Couldn't apply the shot preset \"{preset.Name}\".", "Brio", Dalamud.Interface.ImGuiNotification.NotificationType.Warning);
        }
    }

    // ---------- Saved colors ----------

    private static string ToHex(Vector3 c) =>
        $"#{(int)MathF.Round(Math.Clamp(c.X, 0f, 1f) * 255):X2}{(int)MathF.Round(Math.Clamp(c.Y, 0f, 1f) * 255):X2}{(int)MathF.Round(Math.Clamp(c.Z, 0f, 1f) * 255):X2}";

    private static bool TryFromHex(string hex, out Vector3 c)
    {
        c = default;
        hex = hex.TrimStart('#');
        if(hex.Length != 6 || !int.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out int v))
            return false;
        c = new Vector3(((v >> 16) & 255) / 255f, ((v >> 8) & 255) / 255f, (v & 255) / 255f);
        return true;
    }

    /// <summary>Saved backdrop colors: click to use, + to save the current one, right-click to remove.</summary>
    private static void DrawSwatches(FlatBackgroundSettings s, string id)
    {
        var cfg = global::Brio.Config.ConfigurationService.Instance;
        if(cfg is null)
            return;
        var list = cfg.Configuration.Interface.BillyDropSwatches;
        float size = ImGui.GetFrameHeight();
        float right = ImGui.GetContentRegionAvail().X;
        float used = 0;
        string? remove = null;

        for(int i = 0; i < list.Count; i++)
        {
            if(!TryFromHex(list[i], out var c))
                continue;
            if(used > 0 && used + size + 4 < right)
                ImGui.SameLine(0, 4);
            else if(used > 0)
                used = 0;
            if(ImGui.ColorButton($"{list[i]}###swatch_{id}_{i}", new Vector4(c, 1f), ImGuiColorEditFlags.NoTooltip, new Vector2(size)))
            {
                s.Color = c;
                s.Enabled = true;
            }
            if(ImGui.IsItemHovered())
                ImGui.SetTooltip($"{list[i]}\nClick: use this color.  Right-click: remove it.");
            if(ImGui.IsItemClicked(ImGuiMouseButton.Right))
                remove = list[i];
            used += size + 4;
        }

        if(used > 0 && used + size + 4 < right)
            ImGui.SameLine(0, 4);
        if(ImGui.Button($"+###swatch_add_{id}", new Vector2(size)))
        {
            var hex = ToHex(s.Color);
            if(!list.Contains(hex))
            {
                list.Add(hex);
                cfg.ApplyChange();
            }
        }
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("Save the current color as a swatch.");

        if(remove != null)
        {
            list.Remove(remove);
            cfg.ApplyChange();
        }
    }

    // ---------- Gradient ----------

    private static void DrawGradientControls(FlatBackgroundSettings s)
    {
        bool on = s.GradientEnabled;
        if(ImBrio.Checkbox("Gradient###flatbg_grad_on", ref on))
            s.GradientEnabled = on;
        ImBrio.AttachToolTip("Blends from the color above into a second color, for a studio backdrop look.\nTransparent screenshots ignore it (they have no background); normal screenshots include it.");
        if(!s.GradientEnabled)
            return;

        ImGui.Indent();

        var c2 = s.GradientColor;
        // Leave room for the label and the Swap button so nothing ends up under the scrollbar.
        var style = ImGui.GetStyle();
        float swapW = ImGui.CalcTextSize("Swap").X + style.FramePadding.X * 2f;
        float labelW = ImGui.CalcTextSize("Second color").X;
        float pickerW = ImGui.GetContentRegionAvail().X - labelW - swapW - style.ItemInnerSpacing.X - style.ItemSpacing.X - 2f;
        ImGui.SetNextItemWidth(Math.Max(60f * ImGuiHelpers.GlobalScale, pickerW));
        if(ImBrio.ColorEdit3("Second color###flatbg_grad_color", ref c2))
            s.GradientColor = c2;
        ImGui.SameLine();
        if(ImGui.SmallButton("Swap###flatbg_grad_swap"))
        {
            var first = s.Color;
            s.Color = s.GradientColor;
            s.GradientColor = first;
        }
        ImBrio.AttachToolTip("Swap the two colors.");

        int type = s.GradientRadial ? 1 : 0;
        if(ImGui.RadioButton("Straight###flatbg_grad_linear", ref type, 0))
            s.GradientRadial = false;
        ImGui.SameLine();
        if(ImGui.RadioButton("Circle (spotlight)###flatbg_grad_radial", ref type, 1))
            s.GradientRadial = true;

        if(!s.GradientRadial)
        {
            float angle = s.GradientAngle;
            ImGui.SetNextItemWidth(ImBrio.GetRemainingWidth() - (90 * ImGuiHelpers.GlobalScale));
            if(ImBrio.FillSlider("Angle###flatbg_grad_angle", ref angle, -180f, 180f, "%.0f°", ImGuiSliderFlags.AlwaysClamp))
                s.GradientAngle = angle;
            ImBrio.AttachToolTip("0° = first color at the top, second at the bottom. 90° = left to right.");
        }
        else
        {
            float cx = s.GradientCenterX, cy = s.GradientCenterY;
            ImGui.SetNextItemWidth(ImBrio.GetRemainingWidth() - (90 * ImGuiHelpers.GlobalScale));
            if(ImBrio.FillSlider("Center left/right###flatbg_grad_cx", ref cx, 0f, 1f, "%.2f", ImGuiSliderFlags.AlwaysClamp))
                s.GradientCenterX = cx;
            ImGui.SetNextItemWidth(ImBrio.GetRemainingWidth() - (90 * ImGuiHelpers.GlobalScale));
            if(ImBrio.FillSlider("Center up/down###flatbg_grad_cy", ref cy, 0f, 1f, "%.2f", ImGuiSliderFlags.AlwaysClamp))
                s.GradientCenterY = cy;
            float size = s.GradientSize;
            ImGui.SetNextItemWidth(ImBrio.GetRemainingWidth() - (90 * ImGuiHelpers.GlobalScale));
            if(ImBrio.FillSlider("Size###flatbg_grad_size", ref size, 0.05f, 2f, "%.2f", ImGuiSliderFlags.AlwaysClamp))
                s.GradientSize = size;
            ImBrio.AttachToolTip("How far the first color reaches from the center (1 = the screen's height).");
        }

        float mid = s.GradientMidpoint;
        ImGui.SetNextItemWidth(ImBrio.GetRemainingWidth() - (90 * ImGuiHelpers.GlobalScale));
        if(ImBrio.FillSlider("Midpoint###flatbg_grad_mid", ref mid, 0f, 1f, "%.2f", ImGuiSliderFlags.AlwaysClamp))
            s.GradientMidpoint = mid;
        ImBrio.AttachToolTip("Where the two colors meet half-way.");

        float soft = s.GradientSoftness;
        ImGui.SetNextItemWidth(ImBrio.GetRemainingWidth() - (90 * ImGuiHelpers.GlobalScale));
        if(ImBrio.FillSlider("Softness###flatbg_grad_soft", ref soft, 0.01f, 2f, "%.2f", ImGuiSliderFlags.AlwaysClamp))
            s.GradientSoftness = soft;
        ImBrio.AttachToolTip("How wide the blend is. Low = a crisp line between the colors, high = a long, gentle fade.");

        float curve = s.GradientCurve;
        ImGui.SetNextItemWidth(ImBrio.GetRemainingWidth() - (90 * ImGuiHelpers.GlobalScale));
        if(ImBrio.FillSlider("Balance###flatbg_grad_curve", ref curve, 0.2f, 4f, "%.2f", ImGuiSliderFlags.Logarithmic | ImGuiSliderFlags.AlwaysClamp))
            s.GradientCurve = curve;
        ImBrio.AttachToolTip("Above 1: the first color holds on longer. Below 1: the second color takes over sooner.");

        if(ImGui.SmallButton("Reset gradient###flatbg_grad_reset"))
        {
            s.GradientAngle = 0f; s.GradientMidpoint = 0.5f; s.GradientSoftness = 1f;
            s.GradientCenterX = 0.5f; s.GradientCenterY = 0.45f; s.GradientSize = 0.75f; s.GradientCurve = 1f;
        }

        ImGui.Unindent();
    }


    // ---------- Wall textures ----------

    public static readonly string[] WallTextureNames =
    [
        "Flat (no texture)", "Paper", "Canvas", "Venetian plaster", "Orange peel", "Knockdown",
        "Sponged", "Rag rolled", "Brushed", "Concrete", "Film grain",
    ];

    private static readonly string[] WallTextureTips =
    [
        "Plain color.",
        "Soft paper grain with faint fibers.",
        "Woven canvas threads, like a painting.",
        "Smooth, cloudy, polished plaster.",
        "Lots of small soft bumps, like a sprayed wall.",
        "Flattened splotches of plaster, lit from the top left.",
        "Soft dabs of a sponge in two sizes.",
        "Crumpled, folded streaks from rolling a rag over wet paint.",
        "Long brush strokes going across.",
        "Gentle waves with little pits.",
        "Fine photo grain.",
    ];

    private static void DrawWallTextureControls(FlatBackgroundSettings s)
    {
        int type = Math.Clamp(s.WallTexture, 0, WallTextureNames.Length - 1);
        ImGui.SetNextItemWidth(ImBrio.GetRemainingWidth() - (90 * ImGuiHelpers.GlobalScale));
        if(ImGui.BeginCombo("Texture###flatbg_wt", WallTextureNames[type]))
        {
            for(int i = 0; i < WallTextureNames.Length; i++)
            {
                if(ImGui.Selectable($"{WallTextureNames[i]}###flatbg_wt_{i}", i == type))
                    s.WallTexture = i;
                if(ImGui.IsItemHovered())
                    ImGui.SetTooltip(WallTextureTips[i]);
            }
            ImGui.EndCombo();
        }
        ImBrio.AttachToolTip("Gives the backdrop a bit of surface, like the different ways you can paint a wall.\nWorks with the gradient too. Transparent screenshots ignore it; normal screenshots include it.\n(With a texture the background isn't one exact color any more.)");
        if(s.WallTexture <= 0)
            return;

        ImGui.Indent();
        float strength = s.WallTextureStrength;
        ImGui.SetNextItemWidth(ImBrio.GetRemainingWidth() - (90 * ImGuiHelpers.GlobalScale));
        if(ImBrio.FillSlider("Strength###flatbg_wt_strength", ref strength, 0f, 1f, "%.2f", ImGuiSliderFlags.AlwaysClamp))
            s.WallTextureStrength = strength;
        ImBrio.AttachToolTip("How much the texture shows. Low = barely there, high = bold.");

        float size = s.WallTextureScale;
        ImGui.SetNextItemWidth(ImBrio.GetRemainingWidth() - (90 * ImGuiHelpers.GlobalScale));
        if(ImBrio.FillSlider("Size###flatbg_wt_size", ref size, 0.25f, 4f, "%.2f", ImGuiSliderFlags.Logarithmic | ImGuiSliderFlags.AlwaysClamp))
            s.WallTextureScale = size;
        ImBrio.AttachToolTip("How big the pattern is. It's measured against the screen, so screenshots at any size look the same.");

        if(ImGui.SmallButton("Shuffle###flatbg_wt_shuffle"))
            s.WallTextureSeed = (s.WallTextureSeed + 1 + Random.Shared.Next(97)) % 1000;
        ImBrio.AttachToolTip("Same texture, different random layout (e.g. to move a blotch away from a face).");
        ImGui.SameLine();
        if(ImGui.SmallButton("Reset texture###flatbg_wt_reset"))
        {
            s.WallTextureStrength = 0.3f; s.WallTextureScale = 1f; s.WallTextureSeed = 0;
        }
        ImGui.Unindent();
    }

    private static void DrawFloorControls(FlatBackgroundSettings s)
    {
        bool on = s.FloorEnabled;
        if(ImBrio.Checkbox("Glossy floor or water###flatbg_floor", ref on))
            s.FloorEnabled = on;
        ImBrio.AttachToolTip("Your characters are mirrored softly in the floor under them, like in a photo studio.\nIt's in normal screenshots and clips; transparent screenshots leave it out.\nIt can only mirror what the camera sees, so keep some floor under their feet in the picture.");
        if(!s.FloorEnabled)
            return;

        ImGui.Indent();
        int kind = s.FloorWater ? 1 : 0;
        if(ImBrio.ButtonSelectorStrip("flatbg_floor_kind", Vector2.Zero, ref kind, s_floorKinds))
            s.FloorWater = kind == 1;
        if(s.FloorWater)
        {
            DrawWater(s);
            ImGui.Unindent();
            return;
        }
        float width = ImBrio.GetRemainingWidth() - (90 * ImGuiHelpers.GlobalScale);

        float strength = s.FloorStrength;
        ImGui.SetNextItemWidth(width);
        if(ImBrio.FillSlider("Shine###flatbg_floor_strength", ref strength, 0f, 1f, "%.2f", ImGuiSliderFlags.AlwaysClamp))
            s.FloorStrength = strength;
        ImBrio.AttachToolTip("How clearly the reflection shows.");

        float blur = s.FloorBlur;
        ImGui.SetNextItemWidth(width);
        if(ImBrio.FillSlider("Softness###flatbg_floor_blur", ref blur, 0f, 1f, "%.2f", ImGuiSliderFlags.AlwaysClamp))
            s.FloorBlur = blur;
        ImBrio.AttachToolTip("0 = a mirror, 1 = satin. It always gets softer the higher up something is.");

        float reach = s.FloorReach;
        ImGui.SetNextItemWidth(width);
        if(ImBrio.FillSlider("Reach###flatbg_floor_reach", ref reach, 0.1f, 3f, "%.2f m", ImGuiSliderFlags.AlwaysClamp))
            s.FloorReach = reach;
        ImBrio.AttachToolTip("How far up your character is mirrored before it fades. Low = just the shoes.");

        if(ImGui.SmallButton("Reset floor###flatbg_floor_reset"))
        {
            s.FloorStrength = 0.45f; s.FloorBlur = 0.35f; s.FloorReach = 0.8f;
        }
        ImGui.Unindent();
    }

    // The shadow, the studio wall and the glossy floor all lie on it.
    private static void DrawFloorHeight(FlatBackgroundSettings s)
    {
        if(!s.FloorEnabled && !s.ShadowEnabled && !s.StudioEnabled)
            return;
        float offset = s.FloorOffset;
        ImGui.SetNextItemWidth(ImBrio.GetRemainingWidth() - (90 * ImGuiHelpers.GlobalScale));
        if(ImGui.DragFloat("Floor height###flatbg_floor_offset", ref offset, 0.002f, -3f, 3f, "%.3f m"))
            s.FloorOffset = Math.Clamp(offset, -3f, 3f);
        ImBrio.AttachToolTip("Is there a gap under the shoes, or do they sink in? Drag this until they touch\n(long heels, sitting poses). Hold Alt for small steps. Right-click: back to 0.");
        if(ImGui.IsItemClicked(ImGuiMouseButton.Right))
            s.FloorOffset = 0f;
    }

    private static void DrawExactColorControls(FlatBackgroundSettings s)
    {
        bool exact = s.ExactColor;
        if(ImBrio.Checkbox("Solid color (no gradient)###flatbg_exact", ref exact))
            s.ExactColor = exact;
        ImBrio.AttachToolTip("On: the whole background is exactly this one color, pixel for pixel, with your hair\nrendered exactly like the game draws it.\nOff: a soft gradient from the sky, which can look nice in a picture too.");

        var renderer = FlatBackgroundRenderer.Instance;
        if(!s.ExactColor || renderer is null)
            return;

        bool keepProps = s.KeepSpawnedProps;
        if(ImBrio.Checkbox("Show my spawned props###flatbg_keepprops", ref keepProps))
            s.KeepSpawnedProps = keepProps;
        ImBrio.AttachToolTip("On: props you spawned stay visible in front of the color.\nOff: only characters are kept (the cleanest background).");

        bool keepWindows = s.KeepGameWindows;
        if(ImBrio.Checkbox("Keep the game's windows visible###flatbg_windows", ref keepWindows))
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

        s_compare.Draw("flatbg_compare");
        ImGui.SameLine();
        DrawShotPresets(service);
        s = service.Settings;

        if(!s.Enabled)
        {
            ImGui.TextWrapped("A solid color backdrop behind your characters. Your hair renders exactly like the game draws it.");
            ImGui.TextDisabled("Turn it on with the power button above, or the color square next to Spawn.");
            return;
        }

        // Color: RGB picker, then hue / saturation / light-dark sliders that stay in step with it.
        var color = s.Color;
        ImGui.SetNextItemWidth(ImBrio.GetRemainingWidth());
        if(ImBrio.ColorEdit3("###flatbg_color", ref color))
            s.Color = color;

        RgbToHsl(s.Color, out var hue, out var saturation, out var lightness);
        // Grey has no hue of its own; remember the last one so the slider doesn't jump.
        if(saturation < 0.001f || lightness <= 0.001f || lightness >= 0.999f)
            hue = _lastHue;
        else
            _lastHue = hue;
        // Black and white have no saturation either: sliding away from them brings your color back.
        if(lightness <= 0.001f || lightness >= 0.999f)
            saturation = _lastSaturation;
        else
            _lastSaturation = saturation;

        bool hslChanged = false;
        float hueDegrees = hue * 360f;
        ImGui.SetNextItemWidth(ImBrio.GetRemainingWidth() - (90 * ImGuiHelpers.GlobalScale));
        if(ImBrio.FillSlider("Hue###flatbg_hue", ref hueDegrees, 0f, 360f, "%.0f", ImGuiSliderFlags.AlwaysClamp))
        {
            hue = hueDegrees / 360f;
            _lastHue = hue;
            hslChanged = true;
        }

        float saturationPercent = saturation * 100f;
        ImGui.SetNextItemWidth(ImBrio.GetRemainingWidth() - (90 * ImGuiHelpers.GlobalScale));
        if(ImBrio.FillSlider("Saturation###flatbg_sat", ref saturationPercent, 0f, 100f, "%.0f%%", ImGuiSliderFlags.AlwaysClamp))
        {
            saturation = saturationPercent / 100f;
            _lastSaturation = saturation;
            hslChanged = true;
        }

        float lightnessPercent = lightness * 100f;
        ImGui.SetNextItemWidth(ImBrio.GetRemainingWidth() - (90 * ImGuiHelpers.GlobalScale));
        if(ImBrio.FillSlider("Light / Dark###flatbg_light", ref lightnessPercent, 0f, 100f, "%.0f%%", ImGuiSliderFlags.AlwaysClamp))
        {
            lightness = lightnessPercent / 100f;
            hslChanged = true;
        }
        ImBrio.AttachToolTip("0% = black, 50% = the pure color, 100% = white");

        if(hslChanged)
            s.Color = HslToRgb(hue, saturation, lightness);

        DrawSwatches(s, "main");

        DrawExactColorControls(s);

        if(s.ExactColor)
        {
            DrawGradientControls(s);
            DrawWallTextureControls(s);
            DrawStudioControls(s);
            DrawFloorControls(s);
            DrawFloorHeight(s);
        }

        // Only for the soft gradient look (solid color off).
        if(!s.ExactColor)
        {
            float opacity = s.Opacity;
            ImGui.SetNextItemWidth(ImBrio.GetRemainingWidth() - (90 * ImGuiHelpers.GlobalScale));
            if(ImBrio.FillSlider("Opacity###flatbg_opacity", ref opacity, 0f, 1f, "%.2f", ImGuiSliderFlags.AlwaysClamp))
                s.Opacity = opacity;
            ImBrio.AttachToolTip("How strongly the color covers the sky. 0 = the normal sky, 1 = fully your color.");

            float softness = s.Softness;
            ImGui.SetNextItemWidth(ImBrio.GetRemainingWidth() - (90 * ImGuiHelpers.GlobalScale));
            if(ImBrio.FillSlider("Softness###flatbg_softness", ref softness, 0.01f, 50f, "%.2f", ImGuiSliderFlags.AlwaysClamp))
                s.Softness = softness;
            ImBrio.AttachToolTip("How gradually the background fades in. Low = a crisp edge.");
        }

        bool hideWorld = s.HideWorld;
        if(ImBrio.Checkbox("Hide the world###flatbg_void", ref hideWorld))
            s.HideWorld = hideWorld;
        ImBrio.AttachToolTip("Stops drawing the ground, buildings, scenery and weather.\nOff: they're still covered by the color, but they keep casting their shadows and light on your characters.");

        bool hideCreatures = s.HideCreatures;
        if(ImBrio.Checkbox("Hide people, NPCs, mobs and minions###flatbg_creatures", ref hideCreatures))
            s.HideCreatures = hideCreatures;
        ImBrio.AttachToolTip("Hides everything out in the world while the BillyDrop is on: other players, NPCs,\nmonsters, minions, mounts, objects, and anything they're holding. Your actors and props stay.\nTo hide only some kinds (or without the BillyDrop): Settings > GPose & Camera.");

        float worldLight = s.WorldLight * 100f;
        ImGui.SetNextItemWidth(ImBrio.GetRemainingWidth() - (90 * ImGuiHelpers.GlobalScale));
        if(ImBrio.FillSlider("World light###flatbg_worldlight", ref worldLight, 0f, 200f, "%.0f%%", ImGuiSliderFlags.AlwaysClamp))
            s.WorldLight = worldLight / 100f;
        ImBrio.AttachToolTip("Sun, moon and ambient light on your characters.\n0% = off (only your own lights), 100% = normal.");

        // Posing quality: lower 3D resolution while posing, full for screenshots.
        var cfg = global::Brio.Config.ConfigurationService.Instance.Configuration.Interface;
        bool posingOn = cfg.PosingQualityEnabled;
        if(ImBrio.Checkbox("Smoother posing (lower resolution while posing)###flatbg_posingquality_on", ref posingOn))
        {
            cfg.PosingQualityEnabled = posingOn;
            if(posingOn)
                cfg.FullResolutionInGPose = false; // the opposite setting
            global::Brio.Config.ConfigurationService.Instance.Save();
            global::Brio.Game.Core.PosingQualityService.Instance?.SettingChanged();
        }
        ImBrio.AttachToolTip("On: the 3D scene is drawn at a lower resolution while you pose, so the camera moves smoothly\n(the game's own 3D Resolution Scaling; windows and text stay sharp).\nScreenshots always switch to 100% for the shot by themselves, so they stay perfect.\nOff: full quality all the time (slower camera on older PCs).\nYour own setting comes back when you leave GPose.");
        if(posingOn)
        {
            int posingPct = Math.Clamp(cfg.PosingRenderScale, 50, 99);
            ImGui.SetNextItemWidth(ImBrio.GetRemainingWidth() - (90 * ImGuiHelpers.GlobalScale));
            if(ImBrio.FillSlider("Posing resolution###flatbg_posingquality", ref posingPct, 50, 99, "%d%%", ImGuiSliderFlags.AlwaysClamp))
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

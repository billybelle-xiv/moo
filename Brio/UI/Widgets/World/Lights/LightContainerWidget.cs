using Brio.UI.Controls.Stateless;
using System;
﻿using Brio.Capabilities.World;
using Brio.Game.World.Interop;
using Brio.UI.Widgets.Core;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using System.Linq;

namespace Brio.UI.Widgets.World.Lights;

public class LightContainerWidget(LightContainerCapability capability) : Widget<LightContainerCapability>(capability)
{
    public override string HeaderName => "Lights";

    public override WidgetFlags Flags => WidgetFlags.DrawPopup | WidgetFlags.DrawBody;

    private static System.Numerics.Vector3 _harmonyColor = new(1f, 0.55f, 0.3f);

    // BillyBrio: scene-wide film looks
    public override void DrawBody()
    {
        float level = global::Brio.Game.World.LightTools.AllLights * 100f;
        ImGui.SetNextItemWidth(-1);
        if(ImBrio.FillSlider("###all_lights", ref level, 10f, 300f, "All lights %.0f%%", ImGuiSliderFlags.Logarithmic | ImGuiSliderFlags.AlwaysClamp))
            global::Brio.Game.World.LightTools.SetAllLights(level / 100f);
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("Makes every light brighter or dimmer together, and keeps the balance between them.\nRight-click to go back to 100%.");
        if(ImGui.IsItemClicked(ImGuiMouseButton.Right))
            global::Brio.Game.World.LightTools.SetAllLights(1f);

        ImGui.Button("Before / after (hold)###cf_compare", new System.Numerics.Vector2(-(25f * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale) - ImGui.GetStyle().ItemSpacing.X, 0));
        if(ImGui.IsItemActive())
            global::Brio.Game.World.CameraFilter.Compare();
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("Hold it to see the picture without your camera filter and BillyBloom.");
        ImGui.SameLine();
        using(ImRaii.PushColor(ImGuiCol.Button, UI.Theming.ThemeManager.CurrentTheme.Accent.AccentColor, global::Brio.Game.World.CameraFilter.CompareOn))
            if(ImBrio.FontIconButton("cf_compare_eye", Dalamud.Interface.FontAwesomeIcon.Eye))
                global::Brio.Game.World.CameraFilter.CompareOn = !global::Brio.Game.World.CameraFilter.CompareOn;
        ImBrio.AttachToolTip(global::Brio.Game.World.CameraFilter.CompareOn ? "Without your camera filter and BillyBloom. Click to bring them back."
            : "The same, but it stays: click for the picture without your camera filter and BillyBloom, click again to come back.");
        if(ImGui.Button("Moods...###open_moods"))
            global::Brio.UI.Windows.Specialized.StudioWindow.Instance?.Show(3);
        ImBrio.AttachToolTip("Weather, time, lights and filter together, with one click.");
        ImGui.SameLine();
        if(ImGui.Button("Sparkling eyes...###open_eyes"))
            global::Brio.UI.Windows.Specialized.StudioWindow.Instance?.Show(4);
        ImBrio.AttachToolTip("A tiny light that makes the eyes shine.");
        DrawLightSetups();
        DrawColorSchemes();
        ImGui.Spacing();
        ImGui.BeginGroup();
        DrawCameraFilter();
        DrawBackgroundBloom();
        ImGui.EndGroup();
        if(ImGui.IsItemActive())
            global::Brio.Game.World.CameraFilter.CompareOn = false; // you want to see what you're changing
        ImGui.Spacing();
        ImGui.TextUnformatted("Film looks");

        bool haze = global::Brio.Game.World.FilmLook.HazeOn;
        bool blocked = global::Brio.Game.World.FilmLook.HazeBlockedByBillyDrop;
        using(ImRaii.Disabled(blocked))
        {
            if(ImBrio.Checkbox("Haze###film_haze", ref haze))
                global::Brio.Game.World.FilmLook.HazeOn = haze;
        }
        if(ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(blocked
                ? "Haze uses the game's fog, and BillyDrop is using it right now.\nTurn BillyDrop off to use haze."
                : "A thin atmospheric haze, like a hazer on a film set: things farther away soften\ninto it, which gives depth and makes rim light read.");
        if(haze && !blocked)
        {
            ImGui.Indent();
            ImGui.SetNextItemWidth(-1);
            ImBrio.FillSlider("###film_haze_amount", ref global::Brio.Game.World.FilmLook.HazeAmount, 0f, 1f, "Amount %.2f", ImGuiSliderFlags.AlwaysClamp);
            ImGui.SetNextItemWidth(-1);
            ImBrio.FillSlider("###film_haze_start", ref global::Brio.Game.World.FilmLook.HazeStart, 0f, 30f, "Starts at %.1f m", ImGuiSliderFlags.AlwaysClamp);
            ImGui.SetNextItemWidth(-1);
            ImBrio.FillSlider("###film_haze_depth", ref global::Brio.Game.World.FilmLook.HazeDepth, 1f, 200f, "Builds over %.0f m", ImGuiSliderFlags.Logarithmic | ImGuiSliderFlags.AlwaysClamp);
            ImBrio.ColorEdit3("Haze color###film_haze_color", ref global::Brio.Game.World.FilmLook.HazeColor, ImGuiColorEditFlags.NoInputs);
            ImGui.Unindent();
        }

        bool night = global::Brio.Game.World.FilmLook.NightOn;
        if(ImBrio.Checkbox("Day-for-night###film_night", ref night))
            global::Brio.Game.World.FilmLook.NightOn = night;
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("The classic film trick: shoot in daylight, make it read as night.\nThe sun and ambient light turn darker and moonlight blue, colors get quieter.\nAdd a cool rim light and a warm practical (a lamp, a candle) to sell it.");
        if(night)
        {
            ImGui.Indent();
            ImGui.SetNextItemWidth(-1);
            ImBrio.FillSlider("###film_night_amount", ref global::Brio.Game.World.FilmLook.NightAmount, 0f, 1f, "Amount %.2f", ImGuiSliderFlags.AlwaysClamp);
            ImGui.Unindent();
        }
    }

    // A folding header the guide can open and point at.
    private static bool Header(string label, string spotlight)
    {
        if(Spotlight.Opening(spotlight))
        {
            ImGui.SetNextItemOpen(true);
            ImGui.SetScrollHereY(0.3f);
        }
        bool open = ImGui.CollapsingHeader(label);
        Spotlight.Mark(spotlight);
        return open;
    }

    // Two versions of the lighting to flip between.
    private static void DrawLightSetups()
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("Light setup");
        for(int i = 0; i < 2; i++)
        {
            ImGui.SameLine();
            bool current = global::Brio.Game.World.LightTools.Setup == i;
            using(ImRaii.PushColor(ImGuiCol.Button, UI.Theming.ThemeManager.CurrentTheme.Accent.AccentColor, current))
                if(ImGui.Button($"{(i == 0 ? "A" : "B")}###light_setup_{i}", new System.Numerics.Vector2(ImGui.GetFrameHeight() * 1.6f, 0)))
                    global::Brio.Game.World.LightTools.UseSetup(i);
            if(ImGui.IsItemClicked(ImGuiMouseButton.Right) && !current)
                global::Brio.Game.World.LightTools.ClearSetup(i);
            ImBrio.AttachToolTip(current ? "The lights you're looking at now. Everything you change belongs to this one."
                : global::Brio.Game.World.LightTools.HasSetup(i) ? "Switch to your other lighting.\nRight-click: throw it away and start it over from what you see now.\nScenes save the one you're looking at."
                : "Try a second lighting without losing this one. It starts as a copy: change it however you like, then flip between A and B.\nScenes save the one you're looking at.");
        }
    }

    private void DrawColorSchemes()
    {
        if(!ImGui.CollapsingHeader("Color scheme (all lights)###light_schemes"))
            return;
        ImGui.TextDisabled("Recolors every light by its role (set a light's role in its Color section).\nWithout roles: the brightest is the key, the next the fill, the rest rims.\nBrightness stays as it is.");
        var schemes = global::Brio.Game.World.LightColors.Schemes;
        float avail = ImGui.GetContentRegionAvail().X;
        float x = 0;
        for(int i = 0; i < schemes.Length; i++)
        {
            var sc = schemes[i];
            float w = ImGui.CalcTextSize(sc.Name).X + (ImGui.GetStyle().FramePadding.X * 2);
            if(i > 0 && x + w + ImGui.GetStyle().ItemSpacing.X < avail)
                ImGui.SameLine();
            else if(i > 0)
                x = 0;
            if(ImGui.Button($"{sc.Name}###light_scheme_{i}"))
            {
                int n = global::Brio.Game.World.LightColors.ApplyToRig(Capability.LightingService.SpawnedLightEntities, sc.Key, sc.Fill, sc.Rim, sc.Back);
                Brio.Log.Info($"[Lights] {sc.Name}: recolored {n} light(s).");
            }
            if(ImGui.IsItemHovered())
                ImGui.SetTooltip(sc.Tip);
            x += w + ImGui.GetStyle().ItemSpacing.X;
        }

        ImGui.TextUnformatted("From a color:");
        ImGui.SameLine();
        ImBrio.ColorEdit3("###light_harmony_color", ref _harmonyColor, ImGuiColorEditFlags.NoInputs);
        var names = global::Brio.Game.World.LightColors.HarmonyNames;
        for(int i = 0; i < names.Length; i++)
        {
            ImGui.SameLine();
            if(ImGui.SmallButton($"{names[i]}###light_harmony_{i}"))
            {
                var (k, f, r, b) = global::Brio.Game.World.LightColors.Harmony(_harmonyColor, i);
                global::Brio.Game.World.LightColors.ApplyToRig(Capability.LightingService.SpawnedLightEntities, k, f, r, b);
            }
            if(ImGui.IsItemHovered())
                ImGui.SetTooltip(i switch
                {
                    0 => "Key in your color, rim in its opposite on the color wheel.",
                    1 => "Key in your color, rim and background in the two colors beside its opposite.",
                    2 => "Key, rim and background spread evenly around the color wheel.",
                    _ => "Key, rim and background in neighbouring colors: calm and harmonious.",
                });
        }
    }

    // BillyBrio: bloom on the background only
    private static void DrawBackgroundBloom()
    {
        if(!Header("BillyBloom (background only)###background_bloom", "bloom"))
            return;
        var config = global::Brio.Config.ConfigurationService.Instance;
        var s = config.Configuration.Interface.BackgroundBloom;
        bool changed = false;

        ImGui.TextDisabled("Bright parts of the background glow, your characters stay clean.\nIt's added before ReShade, so ReShade still works on everything.");
        bool on = s.Enabled;
        if(ImBrio.Checkbox("On###bb_on", ref on))
        {
            s.Enabled = on;
            changed = true;
        }
        ImGui.SameLine();
        if(ImGui.SmallButton("Reset###bb_reset"))
        {
            config.Configuration.Interface.BackgroundBloom = new() { Enabled = s.Enabled, Style = s.Style };
            s = config.Configuration.Interface.BackgroundBloom;
            changed = true;
        }
        if(s.Enabled)
        {
            if(global::Brio.Game.World.BackgroundBloom.BlockedByBillyDrop)
                ImGui.TextColored(new System.Numerics.Vector4(1f, 0.8f, 0.4f, 1f), "Paused while BillyDrop is on (there's no background to glow).");
            else if(global::Brio.Game.World.BackgroundBloom.Instance is { Status: { Length: > 0 } st })
                ImGui.TextColored(new System.Numerics.Vector4(1f, 0.6f, 0.6f, 1f), st);

            var names = global::Brio.Game.World.BackgroundBloom.StyleNames;
            int style = Math.Clamp(s.Style, 0, names.Length - 1);
            ImGui.SetNextItemWidth(-1);
            if(ImGui.BeginCombo("###bb_style", $"Style: {names[style]}"))
            {
                for(int i = 0; i < names.Length; i++)
                {
                    if(ImGui.Selectable($"{names[i]}###bb_style_{i}", i == style))
                    {
                        s.Style = i;
                        changed = true;
                    }
                    if(ImGui.IsItemHovered())
                        ImGui.SetTooltip(i == 0
                            ? "PD80's bloom: only things brighter than the threshold glow."
                            : "A very wide, soft glow over the whole background, like ReShade's hyperblur.");
                }
                ImGui.EndCombo();
            }

            bool Slider(string id, float value, float min, float max, string format, string tip, Action<float> set)
            {
                ImGui.SetNextItemWidth(-1);
                if(ImBrio.FillSlider($"###bb_{id}", ref value, min, max, format, ImGuiSliderFlags.AlwaysClamp)) // (Ctrl+click lets you type anything)
                    set(value);
                bool done = ImGui.IsItemDeactivatedAfterEdit();
                if(ImGui.IsItemHovered())
                    ImGui.SetTooltip(tip);
                return done;
            }

            if(s.Style == 1)
            {
                changed |= Slider("blend", s.HyperBlend, 0f, 1f, "Strength %.3f", "ReShade calls this Blend. Low values work best (around 0.1 to 0.3).", x => s.HyperBlend = x);
                changed |= Slider("white", s.HyperWhitepoint, 1f, 3f, "Bright lights %.2f", "ReShade calls this Log HDR Whitepoint.\nHigher makes the brightest spots glow much stronger.", x => s.HyperWhitepoint = x);
                changed |= Slider("size", s.HyperSize, 1f, 4f, "Size %.2f", "ReShade calls this Offset. Higher spreads the glow wider.\nAbove about 2 it can start to look blocky.", x => s.HyperSize = x);
            }
            else
            {
                changed |= Slider("mix", s.Amount, 0f, 1f, "Strength %.2f", "ReShade calls this Bloom Mix.", x => s.Amount = x);
                changed |= Slider("limit", s.Threshold, 0f, 1f, "Threshold %.3f", "How bright something has to be before it glows. Higher means only the brightest parts do.", x => s.Threshold = x);
                changed |= Slider("width", s.Width, 10f, 300f, "Width %.0f", "How far the glow spreads.", x => s.Width = x);
                changed |= Slider("exposure", s.Exposure, -1f, 5f, "Exposure %.2f", "Makes the glow itself brighter.", x => s.Exposure = x);
                changed |= Slider("grey", s.GreyValue, 0f, 1f, "Grey value %.3f", "ReShade calls this Bloom Exposure 50%% Greyvalue. Another way to make the glow brighter or darker.", x => s.GreyValue = x);
                changed |= Slider("sat", s.Saturation, 0f, 2f, "Extra color %.2f", "ReShade calls this Bloom Add Saturation.", x => s.Saturation = x);
            }
            ImGui.Separator();
            bool streaks = s.Streaks;
            if(ImBrio.Checkbox("Light streaks###bb_streaks", ref streaks))
            {
                s.Streaks = streaks;
                changed = true;
            }
            if(ImGui.IsItemHovered())
                ImGui.SetTooltip("Stretches street lamps, neon and headlights into long lines, like a rainy night through glass.\nBest at night: it looks for small bright lights with darker things around them.\nOnly want the streaks? Set the glow's Strength to 0.");
            if(s.Streaks)
            {
                ReadOnlySpan<string> kinds = ["One line", "Cross", "6-point star", "8-point star"];
                int lines = Math.Clamp(s.StreakLines, 1, 4);
                ImGui.SetNextItemWidth(-1);
                if(ImGui.BeginCombo("###bb_streak_lines", $"Shape: {kinds[lines - 1]}"))
                {
                    for(int i = 0; i < kinds.Length; i++)
                        if(ImGui.Selectable($"{kinds[i]}###bb_streak_{i}", i == lines - 1))
                        {
                            s.StreakLines = i + 1;
                            changed = true;
                        }
                    ImGui.EndCombo();
                }
                changed |= Slider("st_power", s.StreakStrength, 0f, 2f, "Streak strength %.2f", "How bright the lines are.", x => s.StreakStrength = x);
                changed |= Slider("st_length", s.StreakLength, 0.02f, 1f, "Length %.2f", "How far they reach. 1 goes across the whole picture.", x => s.StreakLength = x);
                changed |= Slider("st_angle", s.StreakAngle, 0f, 180f, "Angle %.0f\u00b0", "Which way they lean. 0 is sideways, 90 is straight up and down.", x => s.StreakAngle = x);
                changed |= Slider("st_fan", s.StreakFan, 0f, 15f, "Smear %.1f\u00b0", "0 gives clean, straight lines, like a star filter.\nHigher fans them out a little, like a wet windshield.", x => s.StreakFan = x);
                changed |= Slider("st_limit", s.StreakLimit, 0f, 0.98f, "Only lights above %.2f", "How bright a light has to be. Lower it if some lamps don't streak, raise it if too much does.", x => s.StreakLimit = x);
            }
            ImGui.Separator();
            changed |= Slider("spill", s.Spill, 0f, 1f, "Spill onto characters %.2f", "How much of the background's glow lands on your characters.\n0 keeps them completely clean, 1 is like normal bloom.\nA little helps them sit in the scene.", x => s.Spill = x);
            changed |= Slider("edge", s.SoftEdge, 0.5f, 12f, "Soft edge %.1f px", "How gently the glow fades out at your characters' outlines.", x => s.SoftEdge = x);
            ImGui.TextDisabled("Using the same bloom in ReShade? Turn it off there,\nor you get it twice (and on your characters).");
        }
        if(changed)
            config.ApplyChange();
    }

    private static void DrawCameraFilter()
    {
        if(!Header("Camera filter (whole picture)###camera_filter", "filter"))
            return;
        ImGui.TextDisabled("Like a filter on the lens: shown live in GPose and in normal screenshots.\nTransparent screenshots are left as they are.");
        ImBrio.Checkbox("On###cf_on", ref global::Brio.Game.World.CameraFilter.Enabled);
        ImGui.SameLine();
        if(ImGui.SmallButton("Reset###cf_reset"))
            global::Brio.Game.World.CameraFilter.Reset();
        if(global::Brio.Game.World.CameraFilterRenderer.Instance is { Status: { Length: > 0 } st } && st != "Ready.")
            ImGui.TextColored(new System.Numerics.Vector4(1f, 0.6f, 0.6f, 1f), st);
        if(!global::Brio.Game.World.CameraFilter.Enabled)
            return;

        int look = global::Brio.Game.World.CameraFilter.Look;
        var lookNames = global::Brio.Game.World.CameraFilter.LookNames;
        ImGui.SetNextItemWidth(-1);
        if(ImGui.BeginCombo("###cf_look", $"Look: {lookNames[Math.Clamp(look, 0, lookNames.Length - 1)]}"))
        {
            for(int i = 0; i < lookNames.Length; i++)
            {
                if(ImGui.Selectable($"{lookNames[i]}###cf_look_{i}", i == look))
                    global::Brio.Game.World.CameraFilter.Look = i;
                if(ImGui.IsItemHovered())
                    ImGui.SetTooltip(global::Brio.Game.World.CameraFilter.LookTips[i]);
            }
            ImGui.EndCombo();
        }
        if(look > 0)
        {
            ImGui.SetNextItemWidth(-1);
            ImBrio.FillSlider("###cf_look_amount", ref global::Brio.Game.World.CameraFilter.LookAmount, 0f, 1f, "Look strength %.2f", ImGuiSliderFlags.AlwaysClamp);
        }

        ImGui.SetNextItemWidth(-1);
        ImBrio.FillSlider("###cf_temp", ref global::Brio.Game.World.CameraFilter.Temperature, -1f, 1f, "Cool  <  %.2f  >  Warm", ImGuiSliderFlags.AlwaysClamp);
        ImGui.SetNextItemWidth(-1);
        ImBrio.FillSlider("###cf_tint", ref global::Brio.Game.World.CameraFilter.Tint, -1f, 1f, "Green  <  %.2f  >  Magenta", ImGuiSliderFlags.AlwaysClamp);
        ImGui.SetNextItemWidth(-1);
        ImBrio.FillSlider("###cf_exposure", ref global::Brio.Game.World.CameraFilter.Exposure, -2f, 2f, "Exposure %.2f stops", ImGuiSliderFlags.AlwaysClamp);
        ImGui.SetNextItemWidth(-1);
        ImBrio.FillSlider("###cf_contrast", ref global::Brio.Game.World.CameraFilter.Contrast, 0.5f, 1.5f, "Contrast %.2f", ImGuiSliderFlags.AlwaysClamp);
        ImGui.SetNextItemWidth(-1);
        ImBrio.FillSlider("###cf_saturation", ref global::Brio.Game.World.CameraFilter.Saturation, 0f, 2f, "Saturation %.2f", ImGuiSliderFlags.AlwaysClamp);

        ImGui.TextUnformatted("Split toning");
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("Tints the dark parts one color and the bright parts another (Duotone uses these colors too).");
        ImGui.SameLine();
        ImBrio.ColorEdit3("Shadows###cf_shadow", ref global::Brio.Game.World.CameraFilter.ShadowColor, ImGuiColorEditFlags.NoInputs);
        ImGui.SameLine();
        ImBrio.ColorEdit3("Highlights###cf_high", ref global::Brio.Game.World.CameraFilter.HighlightColor, ImGuiColorEditFlags.NoInputs);
        ImGui.SetNextItemWidth(-1);
        ImBrio.FillSlider("###cf_split", ref global::Brio.Game.World.CameraFilter.SplitAmount, 0f, 1f, "Split toning %.2f", ImGuiSliderFlags.AlwaysClamp);
        ImGui.SetNextItemWidth(-1);
        ImBrio.FillSlider("###cf_balance", ref global::Brio.Game.World.CameraFilter.SplitBalance, -1f, 1f, "Shadows  <  %.2f  >  Highlights", ImGuiSliderFlags.AlwaysClamp);

        ImGui.SetNextItemWidth(-1);
        ImBrio.FillSlider("###cf_glow", ref global::Brio.Game.World.CameraFilter.Glow, 0f, 1f, "Glow (pro-mist) %.2f", ImGuiSliderFlags.AlwaysClamp);
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("A soft bloom around bright parts, like a Pro-Mist filter: dreamy, glowy skin and lights.");
        if(global::Brio.Game.World.CameraFilter.Glow > 0)
        {
            ImGui.SetNextItemWidth(-1);
            ImBrio.FillSlider("###cf_glow_thr", ref global::Brio.Game.World.CameraFilter.GlowThreshold, 0.3f, 0.95f, "Glow from brightness %.2f", ImGuiSliderFlags.AlwaysClamp);
        }
        ImGui.SetNextItemWidth(-1);
        ImBrio.FillSlider("###cf_vignette", ref global::Brio.Game.World.CameraFilter.Vignette, 0f, 1f, "Vignette %.2f", ImGuiSliderFlags.AlwaysClamp);
    }

    public override void DrawPopup()
    {
        using(ImRaii.Disabled(Capability.IsAllowed == false))
        {
            if(ImGui.BeginMenu("Add from World...###containerwidgetpopup_add"))
            {
                if(ImGui.BeginMenu("World Light...###containerwidgetpopup_addWorldLight"))
                {
                    var worldLights = Capability.GetWorldLights().OrderBy(x => x.distance).ToList();
                    if(worldLights.Count == 0)
                    {
                        ImGui.TextDisabled("No world lights found");
                    }
                    else
                    {
                        if(ImGui.MenuItem($"Add All ({worldLights.Count})###containerwidgetpopup_addAllWorldLights"))
                        {
                            Capability.AddAllWorldLights();
                        }
                        ImGui.Separator();
                        foreach(var (light, distance) in worldLights)
                        {
                            if(ImGui.MenuItem($"Light: {distance:F1}y##worldlight_{light}"))
                            {
                                Capability.AddWorldLight(light);
                            }
                        }
                    }
                    ImGui.EndMenu();
                }
                ImGui.EndMenu();
            }

            if(ImGui.MenuItem("Open Light Window###containerwidgetpopup_openWindow"))
            {
                Capability.OpenLightWindow();
            }

            if(ImGui.BeginMenu("New...###containerwidgetpopup_new"))
            {
                ImGui.Separator();

                if(ImGui.MenuItem("Spot Light###containerwidgetpopup_spawn_SpotLight"))
                {
                    Capability.LightingService.SpawnLight(LightType.SpotLight);
                }
                if(ImGui.MenuItem("Point Light###containerwidgetpopup_spawn_PointLight"))
                {
                    Capability.LightingService.SpawnLight(LightType.PointLight);
                }
                if(ImGui.MenuItem("Flat Light###containerwidgetpopup_spawn_FlatLight"))
                {
                    Capability.LightingService.SpawnLight(LightType.FlatLight);
                }
                ImGui.EndMenu();
            }

            if(ImGui.BeginMenu("Destroy All...###containerwidgetpopup_destroy"))
            {
                if(ImGui.BeginMenu("Lights###containerwidgetpopup_destroyLights"))
                {
                    if(ImGui.MenuItem("Confirm Destruction##containerwidgetpopup_destroyallLights"))
                    {
                        Capability.LightingService.DestroyAll();
                    }
                    ImGui.EndMenu();
                }
                ImGui.EndMenu();
            }
        }
    }
}

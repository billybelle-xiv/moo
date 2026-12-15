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
        DrawColorSchemes();
        ImGui.Spacing();
        DrawCameraFilter();
        ImGui.Spacing();
        ImGui.TextUnformatted("Film looks");

        bool haze = global::Brio.Game.World.FilmLook.HazeOn;
        bool blocked = global::Brio.Game.World.FilmLook.HazeBlockedByBillyDrop;
        using(ImRaii.Disabled(blocked))
        {
            if(ImGui.Checkbox("Haze###film_haze", ref haze))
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
            ImGui.SliderFloat("###film_haze_amount", ref global::Brio.Game.World.FilmLook.HazeAmount, 0f, 1f, "Amount %.2f");
            ImGui.SetNextItemWidth(-1);
            ImGui.SliderFloat("###film_haze_start", ref global::Brio.Game.World.FilmLook.HazeStart, 0f, 30f, "Starts at %.1f m");
            ImGui.SetNextItemWidth(-1);
            ImGui.SliderFloat("###film_haze_depth", ref global::Brio.Game.World.FilmLook.HazeDepth, 1f, 200f, "Builds over %.0f m", ImGuiSliderFlags.Logarithmic);
            ImGui.ColorEdit3("Haze color###film_haze_color", ref global::Brio.Game.World.FilmLook.HazeColor, ImGuiColorEditFlags.NoInputs);
            ImGui.Unindent();
        }

        bool night = global::Brio.Game.World.FilmLook.NightOn;
        if(ImGui.Checkbox("Day-for-night###film_night", ref night))
            global::Brio.Game.World.FilmLook.NightOn = night;
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("The classic film trick: shoot in daylight, make it read as night.\nThe sun and ambient light turn darker and moonlight blue, colors get quieter.\nAdd a cool rim light and a warm practical (a lamp, a candle) to sell it.");
        if(night)
        {
            ImGui.Indent();
            ImGui.SetNextItemWidth(-1);
            ImGui.SliderFloat("###film_night_amount", ref global::Brio.Game.World.FilmLook.NightAmount, 0f, 1f, "Amount %.2f");
            ImGui.Unindent();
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
        ImGui.ColorEdit3("###light_harmony_color", ref _harmonyColor, ImGuiColorEditFlags.NoInputs);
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

    private static void DrawCameraFilter()
    {
        if(!ImGui.CollapsingHeader("Camera filter (whole picture)###camera_filter"))
            return;
        ImGui.TextDisabled("Like a filter on the lens: shown live in GPose and in normal screenshots.\nTransparent screenshots are left as they are.");
        ImGui.Checkbox("On###cf_on", ref global::Brio.Game.World.CameraFilter.Enabled);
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
            ImGui.SliderFloat("###cf_look_amount", ref global::Brio.Game.World.CameraFilter.LookAmount, 0f, 1f, "Look strength %.2f");
        }

        ImGui.SetNextItemWidth(-1);
        ImGui.SliderFloat("###cf_temp", ref global::Brio.Game.World.CameraFilter.Temperature, -1f, 1f, "Cool  <  %.2f  >  Warm");
        ImGui.SetNextItemWidth(-1);
        ImGui.SliderFloat("###cf_tint", ref global::Brio.Game.World.CameraFilter.Tint, -1f, 1f, "Green  <  %.2f  >  Magenta");
        ImGui.SetNextItemWidth(-1);
        ImGui.SliderFloat("###cf_exposure", ref global::Brio.Game.World.CameraFilter.Exposure, -2f, 2f, "Exposure %.2f stops");
        ImGui.SetNextItemWidth(-1);
        ImGui.SliderFloat("###cf_contrast", ref global::Brio.Game.World.CameraFilter.Contrast, 0.5f, 1.5f, "Contrast %.2f");
        ImGui.SetNextItemWidth(-1);
        ImGui.SliderFloat("###cf_saturation", ref global::Brio.Game.World.CameraFilter.Saturation, 0f, 2f, "Saturation %.2f");

        ImGui.TextUnformatted("Split toning");
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("Tints the dark parts one color and the bright parts another (Duotone uses these colors too).");
        ImGui.SameLine();
        ImGui.ColorEdit3("Shadows###cf_shadow", ref global::Brio.Game.World.CameraFilter.ShadowColor, ImGuiColorEditFlags.NoInputs);
        ImGui.SameLine();
        ImGui.ColorEdit3("Highlights###cf_high", ref global::Brio.Game.World.CameraFilter.HighlightColor, ImGuiColorEditFlags.NoInputs);
        ImGui.SetNextItemWidth(-1);
        ImGui.SliderFloat("###cf_split", ref global::Brio.Game.World.CameraFilter.SplitAmount, 0f, 1f, "Split toning %.2f");
        ImGui.SetNextItemWidth(-1);
        ImGui.SliderFloat("###cf_balance", ref global::Brio.Game.World.CameraFilter.SplitBalance, -1f, 1f, "Shadows  <  %.2f  >  Highlights");

        ImGui.SetNextItemWidth(-1);
        ImGui.SliderFloat("###cf_glow", ref global::Brio.Game.World.CameraFilter.Glow, 0f, 1f, "Glow (pro-mist) %.2f");
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("A soft bloom around bright parts, like a Pro-Mist filter: dreamy, glowy skin and lights.");
        if(global::Brio.Game.World.CameraFilter.Glow > 0)
        {
            ImGui.SetNextItemWidth(-1);
            ImGui.SliderFloat("###cf_glow_thr", ref global::Brio.Game.World.CameraFilter.GlowThreshold, 0.3f, 0.95f, "Glow from brightness %.2f");
        }
        ImGui.SetNextItemWidth(-1);
        ImGui.SliderFloat("###cf_vignette", ref global::Brio.Game.World.CameraFilter.Vignette, 0f, 1f, "Vignette %.2f");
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
                if(ImGui.MenuItem("Area Light###containerwidgetpopup_spawn_SpotLight"))
                {
                    Capability.LightingService.SpawnLight(LightType.PointLight);
                }
                if(ImGui.MenuItem("Flat Light###containerwidgetpopup_spawn_SpotLight"))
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

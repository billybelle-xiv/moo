using Brio.Capabilities.World;
using Brio.Game.World.Interop;
using Brio.Input;
using Brio.Services;
using Brio.UI.Controls.Stateless;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using System;
using System.Numerics;
using LightFx = Brio.Game.World.LightFxService;
using LightCol = Brio.Game.World.LightColors;

namespace Brio.UI.Controls.Editors;

public class LightEditor
{
    public static unsafe void DrawAdvancedShadows(LightRenderingCapability Capability)
    {
        var light = Capability.GameLight.GameLight != null ? Capability.GameLight.GameLight->RenderLight : null;
        if(light == null) return;

        // Falloff Mode
        ImGui.Text("Light Falloff Mode:"u8);
        ImBrio.CenterNextElementWithPadding(15);
        if(ImGui.BeginCombo("###falloffMode"u8, $"{light->FalloffType.ToString()}"))
        {
            foreach(var value in Enum.GetValues<FalloffType>())
            {
                if(ImGui.Selectable(value.ToString(), light->FalloffType == value))
                {
                    light->FalloffType = value;
                }
            }
            ImGui.EndCombo();
        }
        ImBrio.AttachToolTip("Light Falloff Mode");

        // Shadows
        //

        ImGui.Text("Character Shadow Range:"u8);
        ImBrio.CenterNextElementWithPadding(15);
        ImGui.DragFloat("###shadowRange"u8, ref light->CharacterShadowRange, 0.1f, 0.001f, 1000.0f);

        ImGui.Text("Shadow Plane Near:"u8);
        ImBrio.CenterNextElementWithPadding(15);
        ImGui.DragFloat("###shadowNear"u8, ref light->ShadowPlaneNear, 0.01f, 0.001f, 1000.0f);

        ImGui.Text("Shadow Plane Far:"u8);
        ImBrio.CenterNextElementWithPadding(15);
        ImGui.DragFloat("###shadowFar"u8, ref light->ShadowPlaneFar, 0.01f, 0.001f, 1000.0f);
    }

    public static unsafe void DrawAdvancedSettings(LightRenderingCapability Capability)
    {
        var light = Capability.GameLight.GameLight != null ? Capability.GameLight.GameLight->RenderLight : null;
        if(light == null) return;

        ImBrio.VerticalPadding(5);
        ImGui.Text("Falloff Mode / Power & Light Range"u8);


        ImBrio.VerticalPadding(5);
    }

    public static unsafe void DrawLightProperties(LightRenderingCapability Capability)
    {

        //
        // Hedder Buttons


        //ImGui.SameLine();

        //if(ImBrio.FontIconButtonRight("reset", FontAwesomeIcon.Undo, 1, "Reset Light Properties", Capability.HasOverride))
        //{
        //    Capability.Reset();
        //}

        //
        // Body 

        var light = Capability.GameLight.GameLight != null ? Capability.GameLight.GameLight->RenderLight : null;
        if(light == null) return;

        // Read every time: a preset, a scene or undo can change it too.
        {
            switch(light->EmissionType)
            {
                case LightType.SpotLight:
                    Capability.SelectedLightType = 0;
                    break;
                case LightType.PointLight:
                    Capability.SelectedLightType = 1;
                    break;
                case LightType.FlatLight:
                    Capability.SelectedLightType = 2;
                    break;
                case LightType.WorldLight:
                    Capability.SelectedLightType = 3;
                    break;
            }
        }

        if(ImBrio.ButtonSelectorStrip("light_type", Vector2.Zero, ref Capability.SelectedLightType, ["Spot", "Point", "Flat", "World"]))
        {
            switch(Capability.SelectedLightType)
            {
                case 0:
                    light->EmissionType = LightType.SpotLight;
                    break;
                case 1:
                    light->EmissionType = LightType.PointLight;
                    break;
                case 2:
                    light->EmissionType = LightType.FlatLight;
                    break;
                case 3:
                    light->EmissionType = LightType.WorldLight;
                    break;
            }
        }

        switch(light->EmissionType)
        {
            case LightType.SpotLight:
                ImBrio.CenterNextElementWithPadding(15);
                ImBrio.FillSlider("###lightAngle"u8, ref light->SpotLightAngleDegrees, 0.0f, 180.0f, "%0.0f Degrees"u8, ImGuiSliderFlags.AlwaysClamp);
                ImBrio.AttachToolTip("Spot Light Angle");

                ImBrio.CenterNextElementWithPadding(15);
                ImBrio.FillSlider("###lightSmothing"u8, ref light->AngularFalloffDegrees, 0.0f, 180.0f, "%0.0f Degrees"u8, ImGuiSliderFlags.AlwaysClamp);
                ImBrio.AttachToolTip("Spot Light Smoothing");
                break;

            case LightType.FlatLight:
                float spacing = ImGui.GetStyle().ItemInnerSpacing.X;
                float padding = 10f;
                float full = ImGui.GetContentRegionAvail().X - ImGui.GetStyle().WindowPadding.X - padding;
                float half = (full - spacing) / 2;

                ImBrio.CenterNextElementWithPadding(15);
                using(ImRaii.ItemWidth(half))
                {
                    ImGui.SliderAngle("###lightAngle_x"u8, ref light->FlatLightSkewAngleDegrees.X, -90, 90);
                    ImBrio.AttachToolTip("Flat Light X");

                    ImGui.SameLine(0, spacing);

                    ImGui.SliderAngle("###lightAngle_y"u8, ref light->FlatLightSkewAngleDegrees.Y, -90, 90);
                    ImBrio.AttachToolTip("Flat Light Y");
                }

                ImBrio.CenterNextElementWithPadding(15);
                ImBrio.FillSlider("###lightAngleSlider"u8, ref light->AngularFalloffDegrees, 0.0f, 180.0f, "%0.0f Degrees"u8, ImGuiSliderFlags.AlwaysClamp);
                ImBrio.AttachToolTip("Flat Light Falloff");
                break;
        }

        // Falloff Power
        ImBrio.CenterNextElementWithPadding(15);
        ImGui.DragFloat("###falloffPower"u8, ref light->FalloffFactor, 0.01f, 0.0f, 1000.0f);
        ImBrio.AttachToolTip("Light Falloff Factor Power");

        // Range
        ImBrio.CenterNextElementWithPadding(15);
        if(ImGui.DragFloat("###lightRange"u8, ref light->Range, 0.1f, 0, 900))
            Capability.GameLight.NeedsUpdate = true;
        ImBrio.AttachToolTip("Light Range");

        //

        ImBrio.VerticalPadding(5);
        ImBrio.SeparatorText("Color & Intensity");

        // With an effect on, the light itself changes all the time: show and change what you set.
        var live = LightFx.Instance is { } effects && effects.TryGet(Capability.GameLight, out var running) && running.HasBase ? running : null;
        var color = Vector3.SquareRoot((live?.BaseColor ?? (Vector3)light->Color) / 6);
        ImBrio.CenterNextElementWithPadding(15);
        if(ImBrio.ColorEdit3("###colorEdit3"u8, ref color, ImGuiColorEditFlags.Hdr))
        {
            if(live is not null)
                live.BaseColor = color * color * 6;
            else
                light->Color = color * color * 6;
        }
        ImBrio.AttachToolTip("Light Color");

        // BillyBrio: negative fill. The brightness slider shows the amount; the checkbox makes it take light away.
        float set = live?.BaseIntensity ?? light->Intensity;
        bool negative = float.IsNegative(set); // stays on at zero too
        var intensity = MathF.Abs(set);
        void SetIntensity(float value)
        {
            if(live is not null)
                live.BaseIntensity = value;
            else
                light->Intensity = value;
        }
        ImBrio.CenterNextElementWithPadding(15);
        if(ImGui.DragFloat("###intensity"u8, ref intensity, 0.01f, 0.0f, 100.0f))
        {
            SetIntensity(negative ? -intensity : intensity);
        }
        ImBrio.AttachToolTip("Intensity");

        if(ImBrio.Checkbox("Negative fill (takes light away)###light_negative", ref negative))
            SetIntensity(negative ? -MathF.Abs(set) : MathF.Abs(set));
        ImBrio.AttachToolTip("A film trick: instead of adding light, this light darkens what it reaches,\nlike a black flag next to the face for more shape and contrast.\nExperimental: if the game ignores negative light, nothing changes.");

        //

        ImBrio.VerticalPadding(5);
        ImBrio.SeparatorText("Shadows & Reflections");

        var flag = light->LightFlags.HasFlag(LightFlags.Reflection);
        if(ImBrio.Checkbox("Enable Material Reflections"u8, ref flag))
        {
            light->LightFlags ^= LightFlags.Reflection;
        }

        bool[] bools =
        [
            light->LightFlags.HasFlag(LightFlags.CharaShadow),
            light->LightFlags.HasFlag(LightFlags.ObjectShadow),
            light->LightFlags.HasFlag(LightFlags.Dynamic),
        ];
        if(ImBrio.ToggleSelecterStrip("shadows_enable", Vector2.Zero, ref bools, ["Character", "Object", "Dynamic"], "Shadows"))
        {
            SetFlag(light, LightFlags.CharaShadow, bools[0]);
            SetFlag(light, LightFlags.ObjectShadow, bools[1]);
            SetFlag(light, LightFlags.Dynamic, bools[2]);

            static void SetFlag(LightRenderObject* light, LightFlags flag, bool enabled)
            {
                if(enabled) light->LightFlags |= flag;
                else light->LightFlags &= ~flag;
            }
        }
    }

    // ---------- BillyBrio: film tools ----------

    private static readonly (string Name, string Tip, LightType Type, float Angle, float Soft)[] Modifiers =
    [
        ("Softbox", "Big and soft: gentle shadows, flattering on skin.", LightType.SpotLight, 110f, 70f),
        ("Umbrella", "Very broad, spills everywhere: an easy, even fill.", LightType.SpotLight, 150f, 90f),
        ("Beauty dish", "Crisp but smooth: the classic beauty and fashion look.", LightType.SpotLight, 70f, 25f),
        ("Ring light", "Even, shadowless light from the front (put it right behind the camera) with round catchlights.", LightType.SpotLight, 90f, 45f),
        ("Fresnel", "A focused film light with a defined but soft edge.", LightType.SpotLight, 40f, 8f),
        ("Grid", "A tight, controlled beam: light just one part (hair, a face) without spill.", LightType.SpotLight, 30f, 12f),
        ("Snoot", "A tiny, hard circle of light: a slash across the eyes, a spotlight on a detail.", LightType.SpotLight, 15f, 4f),
        ("Bare bulb", "No modifier: light everywhere with hard shadows.", LightType.PointLight, 0f, 0f),
    ];

    public static unsafe void DrawFilmTools(LightRenderingCapability Capability)
    {
        var gameLight = Capability.GameLight;
        var light = gameLight.GameLight != null ? gameLight.GameLight->RenderLight : null;
        var fxService = LightFx.Instance;
        if(light == null || fxService is null)
            return;

        DrawColorTools(Capability, fxService.Get(gameLight));

        if(ImGui.CollapsingHeader("Light shape (modifiers)###light_modifiers"u8))
        {
            ImGui.TextDisabled("Like putting a modifier on a real light. Sets the light's type, angle and softness.");
            float avail = ImGui.GetContentRegionAvail().X;
            float x = 0;
            for(int i = 0; i < Modifiers.Length; i++)
            {
                var m = Modifiers[i];
                float w = ImGui.CalcTextSize(m.Name).X + (ImGui.GetStyle().FramePadding.X * 2);
                if(i > 0 && x + w + ImGui.GetStyle().ItemSpacing.X < avail)
                    ImGui.SameLine();
                else if(i > 0)
                    x = 0;
                if(ImGui.Button($"{m.Name}###light_mod_{i}"))
                {
                    light->EmissionType = m.Type;
                    Capability.SelectedLightType = m.Type == LightType.PointLight ? 1 : 0;
                    if(m.Type == LightType.SpotLight)
                    {
                        light->SpotLightAngleDegrees = m.Angle;
                        light->AngularFalloffDegrees = m.Soft;
                    }
                    light->FalloffType = FalloffType.Quadratic;
                    gameLight.NeedsUpdate = true;
                }
                ImBrio.AttachToolTip(m.Tip);
                x += w + ImGui.GetStyle().ItemSpacing.X;
            }
        }

        var fx = fxService.Get(gameLight);

        if(ImGui.CollapsingHeader("Effects (flicker and more)###light_effects"u8))
        {
            ImGui.SetNextItemWidth(-1);
            if(ImGui.BeginCombo("###light_effect", LightFx.EffectNames[Math.Clamp(fx.Effect, 0, LightFx.EffectNames.Length - 1)]))
            {
                for(int i = 0; i < LightFx.EffectNames.Length; i++)
                {
                    if(ImGui.Selectable($"{LightFx.EffectNames[i]}###light_effect_{i}", fx.Effect == i))
                        fxService.SetEffect(gameLight, i);
                    if(ImGui.IsItemHovered())
                        ImGui.SetTooltip(LightFx.EffectTips[i]);
                }
                ImGui.EndCombo();
            }
            ImBrio.AttachToolTip("Animates the light, like a practical light on a film set (a candle, a TV, neon...).\nIt plays live in GPose and works with any color and brightness you set.");

            if(fx.Effect != 0)
            {
                ImGui.SetNextItemWidth(-1);
                ImBrio.FillSlider("###light_fx_speed", ref fx.Speed, 0.1f, 4f, "Speed %.2f", ImGuiSliderFlags.Logarithmic | ImGuiSliderFlags.AlwaysClamp);
                ImGui.SetNextItemWidth(-1);
                ImBrio.FillSlider("###light_fx_amount", ref fx.Amount, 0f, 2f, "Amount %.2f", ImGuiSliderFlags.AlwaysClamp);
                if(LightFx.UsesSecondColor(fx.Effect))
                {
                    var c2 = Vector3.SquareRoot(fx.Color2 / 6);
                    if(ImBrio.ColorEdit3("Second color###light_fx_color2", ref c2, ImGuiColorEditFlags.NoInputs))
                        fx.Color2 = c2 * c2 * 6;
                    ImBrio.AttachToolTip("The light swaps between its own color and this one.");
                }
                if(fx.Effect == 5)
                    ImGui.TextDisabled("The light's brightness is how bright the flashes get.");
            }
        }

        if(ImGui.CollapsingHeader("Motion (moving light)###light_motion"u8))
        {
            ImGui.TextColored(new Vector4(0.95f, 0.62f, 0.25f, 1f), "Early version: expect some bugs.");
            ImGui.SetNextItemWidth(-1);
            if(ImGui.BeginCombo("###light_motion_pick", LightFx.MotionNames[Math.Clamp(fx.Motion, 0, LightFx.MotionNames.Length - 1)]))
            {
                for(int i = 0; i < LightFx.MotionNames.Length; i++)
                {
                    if(ImGui.Selectable($"{LightFx.MotionNames[i]}###light_motion_{i}", fx.Motion == i))
                        fxService.SetMotion(Capability.Entity as global::Brio.Entities.World.LightEntity, gameLight, i);
                    if(ImGui.IsItemHovered())
                        ImGui.SetTooltip(LightFx.MotionTips[i]);
                }
                ImGui.EndCombo();
            }
            ImBrio.AttachToolTip("Moves the light by itself. Move it by hand any time: it carries on from the new spot.\nIt goes around the actor picked under Follow and aim, or whoever is closest.\nIn clips every round is timed to fit, so it loops.");
            if(fx.Motion != 0)
            {
                ImGui.SetNextItemWidth(-1);
                ImBrio.FillSlider("###light_motion_time", ref fx.MotionTime, 0.5f, 30f, "One round: %.1f s", ImGuiSliderFlags.Logarithmic | ImGuiSliderFlags.AlwaysClamp);
                if(fx.Motion != 1)
                {
                    ImGui.SetNextItemWidth(-1);
                    ImBrio.FillSlider("###light_motion_size", ref fx.MotionSize, 0.02f, 5f, "How far: %.2f m", ImGuiSliderFlags.Logarithmic | ImGuiSliderFlags.AlwaysClamp);
                }
                ImBrio.Checkbox("Other way around###light_motion_back", ref fx.MotionBack);
                if(!fx.Aim)
                    ImGui.TextDisabled("Spot light? Turn on Aim at it below, so it stays on your character.");
            }
        }

        if(ImGui.CollapsingHeader("Follow and aim###light_follow"u8))
        {
            ImGui.TextDisabled("Keep this light with an actor: a candle in a hand, a hair light\nthat moves with the head, a spot that stays on the face.");
            var actors = new System.Collections.Generic.List<global::Brio.Entities.Actor.ActorEntity>();
            if(Brio.TryGetService<global::Brio.Entities.EntityManager>(out var entities))
                actors.AddRange(entities.TryGetAllActors());

            string current = fx.Target?.FriendlyName ?? fx.TargetName ?? "Pick an actor";
            ImGui.SetNextItemWidth(-1);
            if(ImGui.BeginCombo("###light_follow_actor", current))
            {
                foreach(var actor in actors)
                    if(ImGui.Selectable($"{actor.FriendlyName}###light_follow_{actor.Id}", ReferenceEquals(actor, fx.Target)))
                        fxService.SetFollow(gameLight, fx.Follow, actor, fx.Bone);
                ImGui.EndCombo();
            }

            int bone = fx.Bone;
            ImGui.SetNextItemWidth(-1);
            if(ImGui.BeginCombo("###light_follow_bone", LightFx.Bones[Math.Clamp(bone, 0, LightFx.Bones.Length - 1)].Name))
            {
                for(int i = 0; i < LightFx.Bones.Length; i++)
                    if(ImGui.Selectable($"{LightFx.Bones[i].Name}###light_follow_bone_{i}", i == bone))
                        fxService.SetFollow(gameLight, fx.Follow, fx.Target, i);
                ImGui.EndCombo();
            }

            using(ImRaii.Disabled(fx.Target is null && fx.TargetName is null))
            {
                bool follow = fx.Follow;
                if(ImBrio.Checkbox("Follow###light_follow_on", ref follow))
                    fxService.SetFollow(gameLight, follow, fx.Target, fx.Bone);
                ImBrio.AttachToolTip("The light keeps its place next to that part of the actor and turns with them.\nMove the light by hand any time: it keeps following from its new spot.");
                ImGui.SameLine();
                bool aim = fx.Aim;
                if(ImBrio.Checkbox("Aim at it###light_aim_on", ref aim))
                    fx.Aim = aim;
                ImBrio.AttachToolTip("The light keeps pointing at that part of the actor (best with a spot light),\nhowever you move the light or the actor.");
            }
        }
    }

    private static unsafe void DrawColorTools(LightRenderingCapability Capability, LightFx.Fx fx)
    {
        var gameLight = Capability.GameLight;
        var light = gameLight.GameLight->RenderLight;
        if(!ImGui.CollapsingHeader("Color: temperature, gels and role###light_colortools"u8))
            return;

        bool changed = false;

        ImGui.SetNextItemWidth(-1);
        if(ImBrio.FillSlider("###light_kelvin", ref fx.Kelvin, 1500f, 12000f, $"%.0fK  ({LightCol.KelvinName(fx.Kelvin)})", ImGuiSliderFlags.AlwaysClamp))
            changed = true;
        ImBrio.AttachToolTip("Color temperature, like on a real light: 1900K candle, 2700K home lamp, 3200K tungsten,\n4300K golden hour, 5600K daylight, 6500K overcast, 8000K+ shade and blue hour.");

        ImGui.SetNextItemWidth(-1);
        if(ImBrio.FillSlider("###light_tint", ref fx.Tint, -1f, 1f, fx.Tint < -0.01f ? "Tint %.2f (green)" : fx.Tint > 0.01f ? "Tint %.2f (magenta)" : "Tint 0 (neutral)"))
            changed = true;
        ImBrio.AttachToolTip("Green to magenta, like Plus Green / Minus Green correction gels.");

        ImGui.TextUnformatted("Gels");
        ImGui.SameLine();
        if(ImGui.SmallButton(fx.Gel < 0 ? "No gel (on)###light_gel_none" : "No gel###light_gel_none"))
        {
            fx.Gel = -1;
            changed = true;
        }
        string? group = null;
        var gels = LightCol.Gels;
        for(int i = 0; i < gels.Length; i++)
        {
            var g = gels[i];
            if(g.Group != group)
            {
                group = g.Group;
                ImGui.TextDisabled(group);
                ImGui.SameLine();
            }
            else
            {
                ImGui.SameLine();
            }
            bool on = fx.Gel == i;
            using(ImRaii.PushStyle(ImGuiStyleVar.FrameBorderSize, on ? 2f : 0f))
            using(ImRaii.PushColor(ImGuiCol.Border, new Vector4(1f, 1f, 1f, 1f), on))
            {
                if(ImGui.ColorButton($"{g.Name}###light_gel_{i}", new Vector4(g.Color, 1f), ImGuiColorEditFlags.NoTooltip, new Vector2(20 * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale)))
                {
                    fx.Gel = on ? -1 : i;
                    changed = true;
                }
            }
            if(ImGui.IsItemHovered())
                ImGui.SetTooltip($"{g.Name}\n{g.Tip}");
        }
        if(fx.Gel >= 0)
        {
            ImGui.SetNextItemWidth(-1);
            if(ImBrio.FillSlider("###light_gel_strength", ref fx.GelStrength, 0.1f, 1f, $"{gels[fx.Gel].Name}: strength %.2f", ImGuiSliderFlags.AlwaysClamp))
                changed = true;
            ImBrio.AttachToolTip("1/4, 1/2 or full strength, like stacking real gels.");
        }

        if(changed)
        {
            light->Color = LightCol.ToLight(LightCol.Build(fx.Kelvin, fx.Tint, fx.Gel, fx.GelStrength));
            gameLight.NeedsUpdate = true;
        }

        int role = fx.Role;
        ImGui.SetNextItemWidth(-1);
        if(ImGui.BeginCombo("###light_role", $"Role: {LightFx.RoleNames[Math.Clamp(role, 0, 5)]}"))
        {
            for(int i = 0; i < LightFx.RoleNames.Length; i++)
                if(ImGui.Selectable($"{LightFx.RoleNames[i]}###light_role_{i}", i == role))
                    fx.Role = i;
            ImGui.EndCombo();
        }
        ImBrio.AttachToolTip("What this light does in your setup. Color schemes (select Lights in the list)\ncolor each light by its role. Practicals (lamps, candles) keep their own color.");
    }

    public static unsafe void DrawLightTransformHeader(LightTransformCapability Capability)
    {
        var overlayOpen = Capability.OverlayOpen;
        if(ImBrio.FontIconButton($"overlay_{Capability.Entity.Id}", overlayOpen ? FontAwesomeIcon.EyeSlash : FontAwesomeIcon.Eye, overlayOpen ? "Close Overlay" : "Open Overlay"))
        {
            Capability.OverlayOpen = !overlayOpen;
        }

        ImBrio.VerticalSeparator(24);

        if(ImBrio.ToggelFontIconButton($"save_{Capability.Entity.Id}", FontAwesomeIcon.BookBookmark, new Vector2(25, 0), false, tooltip: "Light Presets"))
        {
            ImGui.OpenPopup($"DrawPresetPopup");
        }

        FileUIHelpers.DrawPresetPopup(PresetType.Light, Capability.Entity);

        ImBrio.VerticalSeparator(24);

        if(ImBrio.FontIconButton($"undo_{Capability.Entity.Id}", FontAwesomeIcon.Reply, "Undo", Capability.CanUndo) || InputManagerService.ActionKeysPressedOnce(InputAction.Posing_Undo, Capability.CanUndo))
        {
            Capability.Undo();
        }

        ImGui.SameLine();

        if(ImBrio.FontIconButton($"redo_{Capability.Entity.Id}", FontAwesomeIcon.Share, "Redo", Capability.CanRedo) || InputManagerService.ActionKeysPressedOnce(InputAction.Posing_Redo, Capability.CanRedo))
        {
            Capability.Redo();
        }

        ImGui.SameLine();

        ImBrio.CompareEye($"compare_{Capability.Entity.Id}", Capability.Entity.EntityManager.CanCompareSelected, Capability.Entity.EntityManager.IsShowingBeforeSelected, Capability.Entity.EntityManager.CompareSelected, Capability.Entity.EntityManager.CompareSelectedFromHere);

        ImBrio.VerticalSeparator(24);

        if(ImBrio.ToggelFontIconButton($"###togglegizmo_{Capability.Entity.Id}", FontAwesomeIcon.CompressArrowsAlt, Vector2.Zero, Capability.IsAdvancedGismoVisible, tooltip: Capability.IsAdvancedGismoVisible ? "Disable Advanced Gizmo" : "Enable Advanced Gizmo"))
        {
            Capability.IsAdvancedGismoVisible = !Capability.IsAdvancedGismoVisible;
        }

        ImGui.SameLine();

        if(ImBrio.ToggelFontIconButton("togglelight", FontAwesomeIcon.Lightbulb, Vector2.Zero, Capability.GameLight.IsVisible, tooltip: Capability.GameLight.IsVisible ? "Turn Light Off" : "Turn Light On"))
        {
            Capability.GameLight.ToggleLight();
        }

        ImGui.SameLine();

        if(ImBrio.FontIconButtonRight($"reset_{Capability.Entity.Id}", FontAwesomeIcon.Undo, 1, "Reset Light Transform", Capability.HasOverride))
        {
            Capability.Reset();
        }
    }
}

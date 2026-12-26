using Brio.Capabilities.World;
using Brio.Game.World;
using Brio.UI.Controls.Selectors;
using Brio.UI.Controls.Stateless;
using Brio.UI.Widgets.Core;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using System;
using System.Numerics;

namespace Brio.UI.Widgets.World;

public class EnvironmentEditorWidget(EnvironmentEditorCapability capability) : Widget<EnvironmentEditorCapability>(capability)
{
    public override string HeaderName => "Environment";
    public override WidgetFlags Flags => WidgetFlags.DrawBody;

    int selected = 0;
    private readonly TextureSelector _textureSelector = new("particle_texture_selector", TextureType.Particle, 20);

    public unsafe override void DrawBody()
    {

        ImBrio.VerticalPadding(5);
        ImBrio.ButtonSelectorStrip("environment_filters_selector", new Vector2(ImBrio.GetRemainingWidth(), ImBrio.GetLineHeight()), ref selected, ["Particles", "Rain", "Wind", "Fog"]);

        var env = BrioEnvManager.Instance();
        if(env == null) return;

        switch(selected)
        {
            case 0:
                ImBrio.VerticalPadding(3);

                if(ImBrio.SeparatorTextButton("Particles", FontAwesomeIcon.Redo, "Reset All Particle Properties",
                     Capability.Environment.EnvironmentOverrideState.HasFlag(EnvironmentOverrideState.Particles)))
                {
                    Capability.Environment.EnvironmentOverrideState &= ~EnvironmentOverrideState.Particles;
                }

                var path = $"bgcommon/nature/dust/texture/dust_{Math.Max(0, (int)env->EnvState.Particles.TextureId - 2):D3}.tex";
                if(ImBrio.BorderedGameTex("##particleTexturePreview", path))
                {
                    _textureSelector.Select(new TextureId(env->EnvState.Particles.TextureId));
                    ImGui.OpenPopup("particle_texture_selector"u8);
                }
                ImBrio.AttachToolTip("Click to open texture selector");

                bool didParticlesChange = false;

                using(var popup = ImRaii.Popup("particle_texture_selector"u8))
                {
                    if(popup.Success)
                    {
                        _textureSelector.Draw();

                        if(_textureSelector.SoftSelectionChanged && _textureSelector.SoftSelected != null)
                        {
                            env->EnvState.Particles.TextureId = _textureSelector.SoftSelected.Id;
                            Capability.Environment.EnvironmentOverrideState |= EnvironmentOverrideState.Particles;
                            didParticlesChange = true;
                        }

                        if(_textureSelector.SelectionChanged)
                            ImGui.CloseCurrentPopup();
                    }
                }

                ImGui.SameLine();
                ImBrio.CenterNextElementWithPadding(10);
                ImBrio.VerticalPadding(5);
                didParticlesChange |= ImGui.InputUInt("###particleTexture"u8, ref env->EnvState.Particles.TextureId);
                ImBrio.AttachToolTip("Particle Texture ID");

                ImBrio.VerticalPadding(5);
                ImBrio.SeparatorText("Particle Properties");

                ImBrio.CenterNextElementWithPadding(15);
                didParticlesChange |= ImBrio.FillSlider("###particleIntensity"u8, ref env->EnvState.Particles.Intensity, 0.0f, 1.0f);
                ImBrio.AttachToolTip("Particle Count");

                ImBrio.CenterNextElementWithPadding(15);
                didParticlesChange |= ImBrio.FillSlider("###particleSize"u8, ref env->EnvState.Particles.Size, 0.0f, 20.0f);
                ImBrio.AttachToolTip("Particle Size");

                ImBrio.CenterNextElementWithPadding(15);
                didParticlesChange |= ImBrio.ColorEdit4("###particleColor"u8, ref env->EnvState.Particles.Color);
                ImBrio.AttachToolTip("Particle Color");

                ImBrio.CenterNextElementWithPadding(15);
                didParticlesChange |= ImBrio.FillSlider("###particleGlow"u8, ref env->EnvState.Particles.Glow, 0.0f, 10.0f);
                ImBrio.AttachToolTip("Particle Glow");

                ImBrio.VerticalPadding(5);
                ImBrio.SeparatorText("Particle Sub-Properties");

                ImBrio.CenterNextElementWithPadding(15);
                didParticlesChange |= ImBrio.FillSlider("###particleSpread"u8, ref env->EnvState.Particles.Spread, 0.0f, 10.0f);
                ImBrio.AttachToolTip("Particle Spread");

                ImBrio.CenterNextElementWithPadding(15);
                didParticlesChange |= ImBrio.FillSlider("###particleWeight"u8, ref env->EnvState.Particles.Weight, 0.0f, 10.0f);
                ImBrio.AttachToolTip("Particle Weight");

                ImBrio.CenterNextElementWithPadding(15);
                didParticlesChange |= ImBrio.FillSlider("###particleSpeed"u8, ref env->EnvState.Particles.Speed, 0.0f, 1.0f);
                ImBrio.AttachToolTip("Particle Speed");

                ImBrio.CenterNextElementWithPadding(15);
                didParticlesChange |= ImBrio.FillSlider("###particleSpin"u8, ref env->EnvState.Particles.Spin, 0.05f, 5.0f);
                ImBrio.AttachToolTip("Particle Spin");

                ImBrio.VerticalPadding(3);

                if(didParticlesChange)
                    Capability.Environment.EnvironmentOverrideState |= EnvironmentOverrideState.Particles;

                break;
            case 1:
                ImBrio.VerticalPadding(3);

                if(ImBrio.SeparatorTextButton("Rain", FontAwesomeIcon.Redo, "Reset All Rain Properties",
                    Capability.Environment.EnvironmentOverrideState.HasFlag(EnvironmentOverrideState.Rain)))
                {
                    Capability.Environment.EnvironmentOverrideState &= ~EnvironmentOverrideState.Rain;
                }

                ImBrio.CenterNextElementWithPadding(15);
                var didRainChange = ImBrio.FillSlider("###rainIntensity"u8, ref env->EnvState.Rain.Intensity, 0.0f, 1.0f);
                ImBrio.AttachToolTip("Rain Intensity");

                ImBrio.CenterNextElementWithPadding(15);
                didRainChange |= ImBrio.FillSlider("###rainThickness"u8, ref env->EnvState.Rain.Size, 0.0f, 1.0f);
                ImBrio.AttachToolTip("Rain Line Thickness");

                ImBrio.CenterNextElementWithPadding(15);
                didRainChange |= ImBrio.FillSlider("###rainWeight"u8, ref env->EnvState.Rain.Weight, 0.0f, 10.0f);
                ImBrio.AttachToolTip("Rain Weight");

                ImBrio.VerticalPadding(5);
                ImBrio.SeparatorText("Color");

                ImBrio.CenterNextElementWithPadding(15);
                didRainChange |= ImBrio.ColorEdit4("###rainColor"u8, ref env->EnvState.Rain.Color);
                ImBrio.AttachToolTip("Rain Color");

                ImBrio.VerticalPadding(5);
                ImBrio.SeparatorText("Advanced");

                ImBrio.CenterNextElementWithPadding(15);
                didRainChange |= ImBrio.FillSlider("###rainScattering"u8, ref env->EnvState.Rain.Scatter, 0.0f, 10.0f);
                ImBrio.AttachToolTip("Rain Scattering");

                ImBrio.CenterNextElementWithPadding(15);
                didRainChange |= ImBrio.FillSlider("###rainRaindrops"u8, ref env->EnvState.Rain.Raindrops, 0.0f, 1.0f);
                ImBrio.AttachToolTip("Raindrops");

                ImBrio.VerticalPadding(3);

                if(didRainChange)
                    Capability.Environment.EnvironmentOverrideState |= EnvironmentOverrideState.Rain;

                break;
            case 2:
                ImBrio.VerticalPadding(3);

                if(ImBrio.SeparatorTextButton("Wind", FontAwesomeIcon.Redo, "Reset All Wind Properties.",
                    Capability.Environment.EnvironmentOverrideState.HasFlag(EnvironmentOverrideState.Wind)))
                {
                    Capability.Environment.EnvironmentOverrideState &= ~EnvironmentOverrideState.Wind;
                }

                ImBrio.CenterNextElementWithPadding(15);
                var didWindChange = ImBrio.SliderAngle("###windDirectionu", ref env->EnvState.Wind.Direction, 0.0f, 360.0f);
                ImBrio.AttachToolTip("Wind Direction");

                ImBrio.CenterNextElementWithPadding(15);
                didWindChange |= ImBrio.SliderAngle("###windAngle", ref env->EnvState.Wind.Angle, 0.0f, 180.0f);
                ImBrio.AttachToolTip("Wind Angle");

                ImBrio.CenterNextElementWithPadding(15);
                didWindChange |= ImBrio.FillSlider("###windSpeed"u8, ref env->EnvState.Wind.Speed, -30.0f, 100f);
                ImBrio.AttachToolTip("Wind Speed");

                ImBrio.VerticalPadding(3);

                if(didWindChange)
                    Capability.Environment.EnvironmentOverrideState |= EnvironmentOverrideState.Wind;

                break;
            case 3:
                ImBrio.VerticalPadding(3);

                if(ImBrio.SeparatorTextButton("Fog", FontAwesomeIcon.Redo, "Reset All Fog Properties",
                     Capability.Environment.EnvironmentOverrideState.HasFlag(EnvironmentOverrideState.Fog)))
                {
                    Capability.Environment.EnvironmentOverrideState &= ~EnvironmentOverrideState.Fog;
                }

                ImBrio.CenterNextElementWithPadding(15);
                var didFogChange = ImBrio.ColorEdit4("###fogColor"u8, ref env->EnvState.Fog.Color);
                ImBrio.AttachToolTip("Fog Color");

                ImBrio.CenterNextElementWithPadding(15);
                didFogChange |= ImBrio.FillSlider("###fogDistance"u8, ref env->EnvState.Fog.Distance, 0.0f, 1000f);
                ImBrio.AttachToolTip("Fog Distance");

                ImBrio.CenterNextElementWithPadding(15);
                didFogChange |= ImBrio.FillSlider("###fogThickness"u8, ref env->EnvState.Fog.Thickness, 0.0f, 50f);
                ImBrio.AttachToolTip("Fog Thickness");

                ImBrio.CenterNextElementWithPadding(15);
                didFogChange |= ImBrio.FillSlider("###fogOpacity"u8, ref env->EnvState.Fog.FogOpacity, 0.0f, 10f);
                ImBrio.AttachToolTip("Fog Opacity");

                ImBrio.VerticalPadding(5);
                ImBrio.SeparatorText("Sky Opacity & Smoothness");

                ImBrio.CenterNextElementWithPadding(15);
                didFogChange |= ImBrio.FillSlider("###skyOpacity"u8, ref env->EnvState.Fog.SkyOpacity, 0.0f, 10f);
                ImBrio.AttachToolTip("Sky Opacity");

                ImBrio.CenterNextElementWithPadding(15);
                didFogChange |= ImBrio.FillSlider("###skySmoothness"u8, ref env->EnvState.Fog.SkySmoothness, 0.0f, 1000f);
                ImBrio.AttachToolTip("Sky Smoothness");

                ImBrio.VerticalPadding(3);

                if(didFogChange)
                    Capability.Environment.EnvironmentOverrideState |= EnvironmentOverrideState.Fog;

                break;
        }
    }
}

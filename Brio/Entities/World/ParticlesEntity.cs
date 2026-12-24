using Brio.Capabilities.World;
using Brio.Config;
using Brio.Entities.Core;
using Brio.Game.World;
using Brio.UI.Controls.Stateless;
using Brio.UI.Theming;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using Microsoft.Extensions.DependencyInjection;
using System;

namespace Brio.Entities.World;

/// <summary>
/// BillyBrio particles (snow, petals, sparkles...), as their own entry in the list. Click it for
/// the looks and sliders; the eye turns them on and off.
/// </summary>
public class ParticlesEntity(IServiceProvider provider) : Entity(FixedId, provider)
{
    public const string FixedId = "billyparticles";

    public override string FriendlyName => "Particles";
    public override FontAwesomeIcon Icon => FontAwesomeIcon.Snowflake;

    public override int ContextButtonCount => 2;
    public override EntityFlags Flags => EntityFlags.HasContextButton | EntityFlags.DefaultOpen;

    public override void DrawContextButton()
    {
        var renderer = ParticleRenderer.Instance;
        if(renderer is null)
            return;
        bool on = renderer.Settings.Enabled;
        bool paused = renderer.Settings.Frozen;

        using(ImRaii.Disabled(!on))
        using(ImRaii.PushColor(ImGuiCol.Text, paused ? ThemeManager.CurrentTheme.Accent.AccentColorLight : ThemeManager.CurrentTheme.Text.TextDisabled))
            if(ImBrio.FontIconButtonRight($"###{Id}_pause", paused ? FontAwesomeIcon.Play : FontAwesomeIcon.Pause, 2f,
                paused ? "Let the particles move again" : "Pause the particles", bordered: false))
                renderer.TogglePause();

        ImGui.SameLine();
        using(ImRaii.PushColor(ImGuiCol.Text, on ? ThemeManager.CurrentTheme.Accent.AccentColorLight : ThemeManager.CurrentTheme.Text.TextDisabled))
        {
            if(ImBrio.FontIconButtonRight($"###{Id}_toggle", on ? FontAwesomeIcon.Eye : FontAwesomeIcon.EyeSlash, 1f,
                on ? "Turn the particles off" : "Turn the particles on", bordered: false))
                SetVisibility(!on);
        }
    }

    public override void SetVisibility(bool visible)
    {
        if(ParticleRenderer.Instance is not { } renderer)
            return;
        renderer.Settings.Enabled = visible;
        ConfigurationService.Instance.ApplyChange();
    }

    public override void OnAttached()
    {
        AddCapability(ActivatorUtilities.CreateInstance<ParticlesCapability>(_serviceProvider, this));
    }
}

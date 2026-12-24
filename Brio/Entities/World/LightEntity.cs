using Brio.Capabilities.Timeline;
using Brio.Capabilities.World;
using Brio.Config;
using Brio.Core;
using Brio.Entities.Core;
using Brio.Game.World;
using Brio.Game.World.Lights;
using Brio.UI;
using Brio.UI.Controls.Stateless;
using Brio.UI.Theming;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using Microsoft.Extensions.DependencyInjection;
using System;

namespace Brio.Entities.World;

public class LightEntity(IGameLight gameLight, IServiceProvider provider) : TransformableEntity(new EntityId(gameLight), provider), ITransformable
{
    public string RawName = "";
    public override string FriendlyName
    {
        get
        {
            var indexName = 1 + GameLight.Index;

            if(string.IsNullOrEmpty(RawName))
            {
                if(GameLight.IsGPoseLight)
                    return $"GPose Light ({indexName})";

                return $"Light ({indexName})";
            }

            return $"{RawName} ({indexName})";
        }
        set
        {
            RawName = value;
        }
    }

    public override int ContextButtonCount => 2;

    public override bool IsVisible => true;

    public override EntityFlags Flags =>
        EntityFlags.AllowDoubleClick | EntityFlags.HasContextButton | EntityFlags.DefaultOpen | EntityFlags.AllowMultiSelect
        | (ConfigurationService.Instance.Configuration.Posing.IfLightWindowisOpenDontUseSceneManager && UIManager.IsLightWindowOpen
            ? EntityFlags.DisableSelection
            : EntityFlags.None);

    public override FontAwesomeIcon Icon => FontAwesomeIcon.Lightbulb;

    public IGameLight GameLight => gameLight;

    public override bool IsWidgetBodyHidden => (ConfigurationService.Instance.Configuration.Posing.IfLightWindowisOpenDontUseSceneManager && UIManager.IsLightWindowOpen);

    public override void DrawContextButton()
    {
        // BillyBrio: solo, to see what one light does.
        bool solo = LightTools.IsSolo(this);
        using(ImRaii.PushColor(ImGuiCol.Text, solo ? 0xFF4CC8FFu : ThemeManager.CurrentTheme.Text.TextDisabled))
        using(ImRaii.Disabled(GameLight.IsWorldLight))
            if(ImBrio.FontIconButtonRight($"###{Id}_soloLight", FontAwesomeIcon.Bullseye, 2f,
                solo ? "Bring the other lights back" : "Solo: hides every other light, so you see what this one does", bordered: false))
                LightTools.ToggleSolo(this);
        ImGui.SameLine();

        using(ImRaii.PushColor(ImGuiCol.Text, GameLight.IsVisible ? ThemeManager.CurrentTheme.Accent.AccentColorLight : ThemeManager.CurrentTheme.Text.TextDisabled))
        {
            string toolTip = !GameLight.IsVisible ? $"Show {FriendlyName}" : $"Hide {FriendlyName}";
            if(ImBrio.FontIconButtonRight($"###{Id}_hideLight", !GameLight.IsVisible ? FontAwesomeIcon.EyeSlash : FontAwesomeIcon.Eye, 1f, toolTip, bordered: false))
            {
                GameLight.ToggleLight();
            }
        }
    }

    public override void OnDoubleClick()
    {
        ModalManager.Instance.OpenRenameModal(this);
    }

    public override void OnSelected()
    {
        if(ConfigurationService.Instance.Configuration.Posing.IfLightWindowisOpenDontUseSceneManager && UIManager.IsLightWindowOpen)
        {
            _serviceProvider.GetRequiredService<LightingService>().SelectedLightEntity = this;
            return;
        }

        base.OnSelected();
    }

    public unsafe override void SetVisibility(bool visible)
    {
        if(!GameLight.IsValid) return;

        if(GameLight.IsWorldLight)
        {
            if(visible)
                GameLight.GameLight->RenderLight->Intensity = 0f;
            else
                GameLight.GameLight->RenderLight->Intensity = 1f;

            return;
        }

        GameLight.SetVisibility(visible);
    }

    public override void Snapshot()
        => Transformable?.Snapshot();

    public override void OnAttached()
    {
        AddCapability(ActivatorUtilities.CreateInstance<LightLifetimeCapability>(_serviceProvider, this));

        AddTransformable<LightTransformCapability>();

        AddCapability(ActivatorUtilities.CreateInstance<LightRenderingCapability>(_serviceProvider, this));

        AddCapability(ActivatorUtilities.CreateInstance<LightDebugCapability>(_serviceProvider, this));

        AddCapability(LightTimelineCapability.CreateIfEligible(_serviceProvider, this));
    }
}

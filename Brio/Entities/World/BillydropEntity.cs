using Brio.Capabilities.World;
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
/// BillyDrop: the solid color backdrop, as its own entry in the list. Click it for its
/// settings; the eye turns it on and off.
/// </summary>
public class BillydropEntity(IServiceProvider provider) : Entity(FixedId, provider)
{
    public const string FixedId = "billydrop";

    public override string FriendlyName => "BillyDrop";
    public override FontAwesomeIcon Icon => FontAwesomeIcon.FillDrip;

    public override int ContextButtonCount => 1;
    public override EntityFlags Flags => EntityFlags.HasContextButton | EntityFlags.DefaultOpen;

    public override void DrawContextButton()
    {
        var service = FlatBackgroundService.Instance;
        if(service is null)
            return;
        bool on = service.Settings.Enabled;
        using(ImRaii.PushColor(ImGuiCol.Text, on ? ThemeManager.CurrentTheme.Accent.AccentColorLight : ThemeManager.CurrentTheme.Text.TextDisabled))
        {
            if(ImBrio.FontIconButtonRight($"###{Id}_toggle", on ? FontAwesomeIcon.Eye : FontAwesomeIcon.EyeSlash, 1f,
                on ? "Turn the BillyDrop off" : "Turn the BillyDrop on", bordered: false))
            {
                service.Settings.Enabled = !on;
            }
        }
    }

    public override void SetVisibility(bool visible)
    {
        var service = FlatBackgroundService.Instance;
        if(service is not null)
            service.Settings.Enabled = visible;
    }

    public override void OnAttached()
    {
        AddCapability(ActivatorUtilities.CreateInstance<BillydropCapability>(_serviceProvider, this));
    }
}

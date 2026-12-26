using Brio.Capabilities.Folder;
using Brio.UI;
using Brio.UI.Controls.Stateless;
using Brio.UI.Theming;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using Microsoft.Extensions.DependencyInjection;
using System;

namespace Brio.Entities.Core;

public class FolderEntity : Entity
{
    public override string FriendlyName
    {
        get;
        set => field = string.IsNullOrWhiteSpace(value) ? "Folder" : value; // Reset Name left it without one
    } = "Folder";

    public override FontAwesomeIcon Icon => FontAwesomeIcon.Folder;
    public override EntityFlags Flags => EntityFlags.IsFolder | EntityFlags.AllowDoubleClick | EntityFlags.HasContextButton;
    public override int ContextButtonCount => 1;

    public bool AreChildrenHidden { get; set; }
    public bool IsEditable { get; set; } = true;
    public bool StartCollapsed { get; set; } // the list closes it the first time it sees it

    public FolderEntity(string name, IServiceProvider serviceProvider) : base($"folder_{Guid.NewGuid():N}", serviceProvider)
    {
        FriendlyName = name;
    }

    public override void OnAttached()
    {
        AddCapability(ActivatorUtilities.CreateInstance<FolderCapability>(_serviceProvider, this));
    }

    public override void OnDoubleClick()
    {
        ModalManager.Instance.OpenRenameModal(this);
    }

    public override void DrawContextButton()
    {
        if(!TryGetCapability<FolderCapability>(out var cap))
            return;

        using(ImRaii.PushColor(ImGuiCol.Text, !AreChildrenHidden ? ThemeManager.CurrentTheme.Accent.AccentColorLight : ThemeManager.CurrentTheme.Text.TextDisabled))
        {
            string toolTip = AreChildrenHidden ? "Show All Children" : "Hide All Children";
            if(ImBrio.FontIconButtonRight($"###{Id}_hideChildren", AreChildrenHidden ? FontAwesomeIcon.EyeSlash : FontAwesomeIcon.Eye, 1f, toolTip, bordered: false))
            {
                cap.ToggleChildrenVisibility();
            }
        }
    }
}

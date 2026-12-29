using Brio.UI.Modals;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Game.Gui.ContextMenu;
using Dalamud.Plugin.Services;
using System;

namespace Brio.Game.Core;

/// <summary>
/// Right-click a player in the world (or in GPose) → "BillyBrio: Save MCDF..." → name it and keep the look.
/// </summary>
public class SaveMcdfContextMenuService : IDisposable
{
    private readonly IContextMenu _contextMenu;
    private readonly SaveMcdfNameModal _modal;

    public SaveMcdfContextMenuService(IContextMenu contextMenu, SaveMcdfNameModal modal)
    {
        _contextMenu = contextMenu;
        _modal = modal;
        _contextMenu.OnMenuOpened += OnMenuOpened;
    }

    private void OnMenuOpened(IMenuOpenedArgs args)
    {
        if(args.MenuType != ContextMenuType.Default)
            return;
        if(args.Target is not MenuTargetDefault target)
            return;

        var obj = target.TargetObject;
        if(obj is null || obj.Address == 0)
            return;
        // Player characters only (world PCs and GPose copies that are still Pc).
        if(obj.ObjectKind != ObjectKind.Pc)
            return;
        if(obj is not ICharacter)
            return;

        var playerName = string.IsNullOrWhiteSpace(obj.Name.TextValue)
            ? target.TargetName
            : obj.Name.TextValue;

        AddSaveItem(false);
        AddSaveItem(true);

        void AddSaveItem(bool vanilla) => args.AddMenuItem(new MenuItem
        {
            Name = vanilla ? "BillyBrio: Save Vanilla MCDF..." : "BillyBrio: Save MCDF...",
            PrefixChar = 'B',
            Priority = vanilla ? 901 : 900,
            IsEnabled = true,
            OnClicked = _ =>
            {
                // Capture the object now; the menu closes after the click.
                if(obj.Address != 0)
                    _modal.Open(obj, playerName, vanilla);
            },
        });
    }

    public void Dispose()
    {
        _contextMenu.OnMenuOpened -= OnMenuOpened;
    }
}

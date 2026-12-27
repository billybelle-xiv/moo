using Brio.Capabilities.World;
using Brio.UI.Controls.Stateless;
using Brio.UI.Widgets.Core;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using System.Linq;

namespace Brio.UI.Widgets.World.Lights;

public class LightLifetimeWidget(LightLifetimeCapability lightLifetimeCapability) : Widget<LightLifetimeCapability>(lightLifetimeCapability)
{
    public override string HeaderName => "Lifetime";
    public override WidgetFlags Flags => WidgetFlags.DrawPopup | WidgetFlags.DrawQuickIcons;

    public override void DrawQuickIcons()
    {
        if(ImBrio.FontIconButton("lifetimewidget_clone", FontAwesomeIcon.Clone, "Clone Light", Capability.CanClone))
        {
            Capability.Clone();
        }

        ImGui.SameLine();

        if(ImBrio.FontIconButton("lifetimewidget_move_to_camera", FontAwesomeIcon.CaretSquareDown, "Move to Camera"))
        {
            Capability.MoveToCamera();
        }

        ImBrio.VerticalSeparator(24, 1);

        if(ImBrio.HoldButton("lifetimewidget_destroy", "", FontAwesomeIcon.Trash, 1f, new(40 * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale, 0), centerTest: true, tooltip: "[HOLD TO DESTROY]", onlyIcon: true))
        {
            Capability.Destroy();
        }

        ImBrio.VerticalSeparator(24, 1);

        if(Capability.Entity is global::Brio.Entities.World.LightEntity light)
        {
            if(ImBrio.FontIconButton("lifetimewidget_copy_settings", FontAwesomeIcon.Copy, "Copy this light's settings (color, brightness, shape and effect)"))
                global::Brio.Game.World.LightTools.Copy(light);

            ImGui.SameLine();

            if(ImBrio.FontIconButton("lifetimewidget_paste_settings", FontAwesomeIcon.Paste, "Paste the copied settings\nIt stays where it is, and keeps who it follows and how it moves.\nWith several lights selected, use the right-click menu to paste onto all of them.", global::Brio.Game.World.LightTools.CanPaste))
                global::Brio.Game.World.LightTools.Paste(light);

            ImGui.SameLine();
        }

        if(ImBrio.FontIconButton("lifetimewidget_rename", FontAwesomeIcon.Signature, "Rename Light"))
        {
            ModalManager.Instance.OpenRenameModal(Capability.Entity);
        }
    }

    public override void DrawPopup()
    {
        if(ImGui.MenuItem($"Rename {Capability.Entity.FriendlyName}###lightlifetime_rename"))
        {
            ImGui.CloseCurrentPopup();

            ModalManager.Instance.OpenRenameModal(Capability.Entity);
        }

        if(Capability.CanClone)
        {
            if(ImGui.MenuItem("Clone###lightlifetime_clone"))
            {
                Capability.Clone();
            }
        }

        if(Capability.Entity is global::Brio.Entities.World.LightEntity light)
        {
            if(ImGui.MenuItem("Copy settings###lightlifetime_copy"))
                global::Brio.Game.World.LightTools.Copy(light);

            var manager = light.EntityManager;
            var targets = new System.Collections.Generic.List<global::Brio.Entities.World.LightEntity>();
            if(manager.SelectedEntities.Contains(light.Id))
                foreach(var id in manager.SelectedEntities)
                    if(manager.TryGetEntity(id, out var other) && other is global::Brio.Entities.World.LightEntity otherLight)
                        targets.Add(otherLight);
            if(targets.Count == 0)
                targets.Add(light);
            if(ImGui.MenuItem($"{(targets.Count > 1 ? $"Paste settings onto {targets.Count} lights" : "Paste settings")}###lightlifetime_paste", "", false, global::Brio.Game.World.LightTools.CanPaste))
                foreach(var target in targets)
                    global::Brio.Game.World.LightTools.Paste(target);
        }

        if(ImGui.MenuItem("Move to Camera###lightlifetime_move_to_camera"))
        {
            Capability.MoveToCamera();
        }

        var togglenText = Capability.GameLight.IsVisible ? $"Turn OFF {Capability.Entity.FriendlyName}" : $"Turn ON {Capability.Entity.FriendlyName}";
        if(ImGui.MenuItem($"{togglenText}###lightlifetime_toggle"))
        {
            Capability.GameLight.ToggleLight();
        }

        if(ImGui.MenuItem("Open Light Window###lightlifetime_lightwindow"))
        {
            Capability.OpenLightWindow();
        }

        if(Capability.CanDestroy)
        {
            ImGui.Separator();

            if(ImGui.BeginMenu("Destroy###lightlifetime_destroy"))
            {
                if(ImGui.MenuItem("Confirm Destruction###lightlifetime_destroy_confirm"))
                {
                    Capability.Destroy();
                }

                ImGui.EndMenu();
            }
        }
    }
}

using Brio.Game.Actor;
using Brio.Game.GPose;
using Brio.UI.Controls.Editors;
using Brio.UI.Controls.Stateless;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using System;

namespace Brio.UI.Windows.Specialized;

/// <summary>BillyBrio: the Yoink menu as a window of its own, so it can stay open while you grab people.</summary>
public class YoinkWindow : Window, IDisposable
{
    public static YoinkWindow? Instance { get; private set; }

    private readonly GPoseService _gPose;
    private readonly IObjectTable _objects;

    public YoinkWindow(GPoseService gPose, IObjectTable objects)
        : base("Yoink###billybrio_yoink_window", ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.AlwaysAutoResize)
    {
        Instance = this;
        Namespace = "billybrio_yoink_namespace";
        RespectCloseHotkey = false; // it stays until you close it
        AllowBackgroundBlur = false;
        _gPose = gPose;
        _objects = objects;
    }

    // Outside GPose it only hides: next time it's back where you left it.
    public override bool DrawConditions() => _gPose.IsGPosing && base.DrawConditions();

    public override void OnClose() => HoverNamesService.Yoinking = false;

    public override void Draw()
    {
        ImBrio.BlurWindow();
        YoinkPicker.Draw(_objects, inWindow: true);
    }

    public void Dispose()
    {
        if(Instance == this)
            Instance = null;
    }
}

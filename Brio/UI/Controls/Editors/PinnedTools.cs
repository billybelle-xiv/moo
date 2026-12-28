using Brio.Config;
using Brio.Game.Input;
using Brio.Game.Posing;
using Brio.Game.World;
using Brio.Game.World.Clips;
using Brio.UI.Controls.Stateless;
using Brio.UI.Windows.Specialized;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using System;
using System.Linq;
using System.Numerics;

namespace Brio.UI.Controls.Editors;

/// <summary>BillyBrio: your favorite tools as a row of buttons on the main window.</summary>
public static class PinnedTools
{
    private sealed record Tool(string Id, FontAwesomeIcon Icon, string Name, string Tip, Action Use, Func<bool>? IsOn = null, bool Hold = false);

    private static InterfaceConfiguration Ui => ConfigurationService.Instance.Configuration.Interface;

    private static readonly Tool[] s_tools =
    [
        new("particles", FontAwesomeIcon.Snowflake, "PixieDot", "Turns PixieDot on or off.",
            () => Flip(() => { if(ParticleRenderer.Instance is { } p) p.Settings.Enabled = !p.Settings.Enabled; }), () => ParticleRenderer.Instance?.Settings.Enabled == true),
        new("freeze", FontAwesomeIcon.Pause, "Pause PixieDot", "Holds PixieDot still, or lets it go on.",
            () => ParticleRenderer.Instance?.TogglePause(), () => ParticleRenderer.Instance?.Settings.Frozen == true),
        new("bloom", FontAwesomeIcon.Sun, "BillyBloom", "Turns the glowing background on or off.",
            () => Flip(() => Ui.BackgroundBloom.Enabled = !Ui.BackgroundBloom.Enabled), () => Ui.BackgroundBloom.Enabled),
        new("filter", FontAwesomeIcon.Adjust, "Camera filter", "Turns the camera filter on or off.",
            () => CameraFilter.Enabled = !CameraFilter.Enabled, () => CameraFilter.Enabled),
        new("compare", FontAwesomeIcon.EyeSlash, "Before / after", "Hold it to see the picture without your camera filter and BillyBloom.",
            CameraFilter.Compare, () => CameraFilter.Comparing, Hold: true),
        new("pause", FontAwesomeIcon.UserClock, "Pause everyone", "Pauses every actor, or plays them all.",
            () => BillyBrioHotkeys.Instance?.TogglePauseAll()),
        new("stoptime", FontAwesomeIcon.Stopwatch, "Stop time", "Freezes the whole world, or lets it go on.",
            () => WorldStop.Instance?.Toggle(), () => WorldStop.IsOn),
        new("falling", FontAwesomeIcon.CloudShowersHeavy, "Hide snow and rain", "Hides the weather's falling snow, rain and dust. The weather itself stays.",
            () => { if(Brio.TryGetService<EnvironmentService>(out var env)) env.HideFalling = !env.HideFalling; }, () => Brio.TryGetService<EnvironmentService>(out var env) && env.HideFalling),
        new("grab", FontAwesomeIcon.HandPaper, "Grab tool", "Drag actors, props and lights around in the scene.",
            () => { if(Brio.TryGetService<PosingService>(out var posing)) posing.GrabMode = !posing.GrabMode; }, () => Brio.TryGetService<PosingService>(out var posing) && posing.GrabMode),
        new("ground", FontAwesomeIcon.LevelDownAlt, "Snap to ground", "Drops what you selected onto the floor under it.",
            () => BillyBrioHotkeys.Instance?.SnapSelection()),
        new("preview", FontAwesomeIcon.Play, "Preview clip", "Plays the camera move, moving lights and PixieDot without recording.",
            () => ClipRecorder.Instance?.TogglePreview(), () => ClipRecorder.Instance?.Previewing == true),
        new("record", FontAwesomeIcon.Video, "Record clip", "Starts or stops recording with your last clip settings.",
            () => ClipRecorder.Instance?.Toggle(), () => ClipRecorder.Instance?.Recording == true),
        new("yoink", FontAwesomeIcon.HandSparkles, "Yoink", "Opens or closes the Yoink window.",
            () => { if(YoinkWindow.Instance is { } yoink) yoink.IsOpen = !yoink.IsOpen; }, () => YoinkWindow.Instance?.IsOpen == true),
        new("catalog", FontAwesomeIcon.Couch, "Catalog", "Everything you can spawn: furniture, objects, effects and creatures.", () => UIManager.Instance.ToggleCatalogWindow()),
        new("timeline", FontAwesomeIcon.Stream, "Timeline", "Opens the timeline.", () => UIManager.Instance.ToggleTimelineWindow()),
        new("paint", FontAwesomeIcon.Palette, "Paint", "Opens BillyBrio Paint.", () => TexturePaintService.Instance?.Open()),
        new("autosaves", FontAwesomeIcon.History, "Auto-saves", "Opens the list of auto-saves.", () => UIManager.Instance.ToggleAutoSaveWindow()),
    ];

    private static void Flip(Action change)
    {
        change();
        ConfigurationService.Instance.ApplyChange();
    }

    /// <summary>The pin button: tick what you want on the main window.</summary>
    public static void DrawPinButton()
    {
        if(ImBrio.FontIconButton("billybrio_pins", FontAwesomeIcon.Thumbtack, "Pin your favorite tools\nTick the ones you want as buttons on this window."))
            ImGui.OpenPopup("billybrio_pins_popup");
        Spotlight.Mark("search");
        using var popup = ImRaii.Popup("billybrio_pins_popup");
        if(!popup.Success)
            return;
        ImGui.TextDisabled("Pinned tools");
        var pinned = Ui.PinnedTools;
        foreach(var tool in s_tools)
        {
            bool on = pinned.Contains(tool.Id);
            if(ImBrio.Checkbox($"{tool.Name}###pin_{tool.Id}", ref on))
            {
                if(on)
                    pinned.Add(tool.Id);
                else
                    pinned.RemoveAll(x => x == tool.Id);
                ConfigurationService.Instance.ApplyChange();
            }
            ImBrio.AttachToolTip(tool.Tip);
        }
    }

    /// <summary>The row itself, in the order you pinned them. Takes no room while nothing is pinned.</summary>
    public static void DrawRow(bool inGPose)
    {
        var pinned = Ui.PinnedTools;
        if(pinned.Count == 0)
            return;
        float size = 25f * ImGuiHelpers.GlobalScale, right = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X;
        bool first = true;
        using var off = ImRaii.Disabled(!inGPose);
        foreach(var id in pinned.ToArray())
        {
            var tool = Array.Find(s_tools, t => t.Id == id);
            if(tool is null)
                continue;
            if(!first)
            {
                ImGui.SameLine();
                if(ImGui.GetCursorPosX() + size > right)
                    ImGui.NewLine();
            }
            first = false;
            bool on = tool.IsOn?.Invoke() ?? false;
            using(ImRaii.PushColor(ImGuiCol.Text, ImGui.GetStyle().Colors[(int)ImGuiCol.CheckMark], on))
            {
                bool clicked = ImBrio.FontIconButton($"pinned_{tool.Id}", tool.Icon);
                bool held = ImGui.IsItemActive();
                if(ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    ImGui.SetTooltip($"{tool.Name}{(tool.IsOn is not null && !tool.Hold ? on ? " (on)" : " (off)" : "")}\n{tool.Tip}");
                if(tool.Hold ? held : clicked)
                    tool.Use();
            }
        }
    }
}

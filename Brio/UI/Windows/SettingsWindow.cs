using Brio.Config;
using Brio.Game.Posing;
using Brio.Input;
using Brio.IPC;
using Brio.Resources;
using Brio.UI.Controls.Core;
using Brio.UI;
using Brio.UI.Controls.Editors;
using Brio.UI.Controls.Stateless;
using Brio.UI.Theming;
using Brio.Web;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;

using static Brio.Game.Posing.BoneCategories;

namespace Brio.UI.Windows;
// UIManager is Brio.UI.UIManager

public class SettingsWindow : Window
{
    private static readonly string[] VerticalPreviewAngleNames = ["-90 Degree", "0 Degree", "90 Degree (shader default)", "180 Degree"];
    private string _gposeRecLabel = string.Empty;

    // Read-only recorder that finds where the game keeps its own GPose settings.
    private void DrawGPoseSettingsRecorder()
    {
        var recorder = global::Brio.Game.GPose.GPoseSettingsRecorder.Instance;
        if(recorder is null)
            return;

        ImGui.TextWrapped("Finds where the game keeps its own GPose settings, so they can be saved with scenes. Read-only: it never changes anything in the game.");
        ImGui.TextWrapped("In GPose: press Start and don't touch anything for 3 seconds. Then change every setting in the game's GPose menus once, any order (pause about a second between settings). Don't move the camera while recording. Press Stop and send the saved file.");

        switch(recorder.State)
        {
            case global::Brio.Game.GPose.GPoseSettingsRecorder.RecorderState.Idle:
                if(ImGui.Button("Start recording###gposerec_start"))
                    recorder.Start();
                if(recorder.LastSavedFile is not null)
                {
                    ImGui.TextWrapped($"Saved {recorder.Groups.Count} changes to:");
                    ImGui.TextWrapped(recorder.LastSavedFile);
                    if(ImGui.SmallButton("Copy path###gposerec_copy"))
                        ImGui.SetClipboardText(recorder.LastSavedFile);
                }
                break;

            case global::Brio.Game.GPose.GPoseSettingsRecorder.RecorderState.Calibrating:
                ImGui.TextColored(new System.Numerics.Vector4(1f, 0.85f, 0.3f, 1f), $"Calibrating... don't touch anything ({System.Math.Max(0, 3 - recorder.Elapsed):0.0}s)");
                break;

            case global::Brio.Game.GPose.GPoseSettingsRecorder.RecorderState.Recording:
                ImGui.TextColored(new System.Numerics.Vector4(0.4f, 1f, 0.5f, 1f), $"Recording: {recorder.Groups.Count} changes so far. Change the GPose settings now.");

                ImGui.SetNextItemWidth(240 * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale);
                if(ImGui.InputTextWithHint("###gposerec_label", "Optional: what you're changing now", ref _gposeRecLabel, 80))
                    recorder.Label = _gposeRecLabel;

                ImGui.TextDisabled($"Watching {recorder.AreaCount} areas, ignoring {recorder.IgnoredCount} noisy values.");
                foreach(var group in System.Linq.Enumerable.TakeLast(recorder.Groups, 4))
                    ImGui.TextDisabled($"#{group.Number} at {group.Time:0.0}s: {group.Lines.Count} value(s) - {(group.UiEvents.Count > 0 ? group.UiEvents[0] : "")}");

                if(ImGui.Button("Stop and save###gposerec_stop"))
                {
                    recorder.Stop();
                    _gposeRecLabel = string.Empty;
                }
                break;
        }
    }

    private static readonly string[] VerticalPreviewThumbnailModeNames = ["Rotate upright", "Crop to the preview area", "Leave as is"];

    private readonly ConfigurationService _configurationService;
    private readonly PenumbraService _penumbraService;
    private readonly GlamourerService _glamourerService;
    private readonly WebService _webService;
    private readonly CustomizePlusService _customizePlusService;
    private readonly PosingService _posingService;

    public SettingsWindow(
        ConfigurationService configurationService,
        PenumbraService penumbraService,
        GlamourerService glamourerService,
        WebService webService,
        CustomizePlusService customizePlusService,
        PosingService posingService) : base($"{Brio.Name} Settings###brio_settings_window", ImGuiWindowFlags.NoResize)
    {
        Namespace = "brio_settings_namespace";

        _configurationService = configurationService;
        _penumbraService = penumbraService;
        _glamourerService = glamourerService;
        _webService = webService;
        _customizePlusService = customizePlusService;
        _posingService = posingService;

        this.AllowBackgroundBlur = false;

        Size = new Vector2(540, 580);
    }

    private bool _isModal = false;
    private float? _libraryPadding = null;
    public void OpenAsLibraryTab()
    {
        _libraryPadding = 35;

        Flags = ImGuiWindowFlags.Modal | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoResize;
        IsOpen = true;

        BringToFront();

        _isModal = true;
    }

    public override void PreDraw()
    {
        ImGui.SetNextWindowPos(ImGui.GetMainViewport().Pos + new Vector2((ImGui.GetIO().DisplaySize.X - (Size!.Value.X * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale)) / 2, (ImGui.GetIO().DisplaySize.Y - (Size!.Value.Y * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale)) / 2), ImGuiCond.Appearing);

        base.PreDraw();
    }

    public override void OnClose()
    {
        Flags = ImGuiWindowFlags.NoResize;
        _isModal = false;

        _libraryPadding = null;
    }

    /// <summary>Opens on one of the tabs, in the order they're shown.</summary>
    public void OpenOn(int tab)
    {
        selected = tab;
        _search = "";
        IsOpen = true;
        BringToFront();
    }

    // ---------- Search ----------

    private record Findable(string Name, string Key, int Tab, string? Header, string Section);

    private static readonly string[] TabNames = ["Look", "General", "Posing", "Library", "Auto-Save", "Input", "Advanced"];
    private string _search = "";
    private string _find = "";         // what was clicked in the results
    private string? _findHeader;
    private List<Findable>? _findable;

    // Right before the control: scrolls to it and outlines it.
    private void FindHere(string key)
    {
        if(_find != key || !Spotlight.Is("setting"))
            return;
        if(Spotlight.Opening("setting"))
            ImGui.SetScrollHereY(0.3f);
        var at = ImGui.GetCursorScreenPos();
        Spotlight.Outline(at, at + new Vector2(ImGui.GetContentRegionAvail().X - (6f * ImGuiHelpers.GlobalScale), ImGui.GetFrameHeight()));
    }

    // Right before a switch: its parts are only there while it's on, so until then the search shows you the switch.
    private void FindParts(bool shown, params ReadOnlySpan<string> parts)
    {
        if(!shown && parts.Contains(_find))
            FindHere(_find);
    }

    private void FindHeader(string header)
    {
        if(_findHeader == header && Spotlight.Opening("setting"))
            ImGui.SetNextItemOpen(true);
        if(_find == header)
            FindHere(header);
    }

    private List<Findable> EverythingToFind()
    {
        List<Findable> all = [.. Findables];
        void Keys(string header, params InputAction[] keys)
        {
            foreach(var key in keys)
                all.Add(new(KeyName(key), KeyName(key), 5, header, "Key Bindings"));
        }
        Keys("Free Camera", [.. Enum.GetValues<InputAction>().Where(x => x.ToString().StartsWith("FreeCamera_", StringComparison.Ordinal))]);
        Keys("Interface", InputAction.Interface_ToggleBrioWindow, InputAction.Posing_Undo, InputAction.Posing_Redo, InputAction.Interface_IncrementSmallModifier);
        Keys("XAT Cutscene", InputAction.Interface_StopCutscene, InputAction.Interface_StartAllActorsAnimations, InputAction.Interface_StopAllActorsAnimations);
        Keys("Posing", [.. Enum.GetValues<InputAction>().Where(x => x.ToString().StartsWith("Posing_", StringComparison.Ordinal) && x is not (InputAction.Posing_Undo or InputAction.Posing_Redo or InputAction.Posing_Esc))]);
        Keys("BillyBrio", [.. Enum.GetValues<InputAction>().Where(x => x.ToString().StartsWith("BillyBrio_", StringComparison.Ordinal))]);
        return all;
    }

    private void DrawSearchResults()
    {
        _findable ??= EverythingToFind();
        var words = _search.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        int shown = 0;
        // The ones with it in their own name first.
        foreach(var x in _findable
            .Where(x => words.All(w => $"{x.Name} {x.Header} {x.Section} {TabNames[x.Tab]}".Contains(w, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(x => words.All(w => x.Name.Contains(w, StringComparison.OrdinalIgnoreCase))))
        {
            if(ImGui.Selectable($"{x.Name}###found_{shown++}"))
            {
                selected = x.Tab;
                _find = x.Key;
                _findHeader = x.Header;
                _search = "";
                Spotlight.Show("setting");
            }
            var place = TabNames[x.Tab] + (x.Header is null || x.Header == x.Name ? "" : $" > {x.Header}") + (x.Section.Length == 0 ? "" : $" > {x.Section}");
            ImGui.Indent();
            ImGui.TextDisabled(place);
            ImGui.Unindent();
        }
        if(shown == 0)
            ImGui.TextDisabled("Nothing with that name. Try one word, like \"camera\" or \"names\".");
    }

    private static readonly Findable[] Findables =
    [
        new("Other players", "Other players", 1, null, "Hide people and things in GPose"),
        new("NPCs and retainers", "NPCs and retainers", 1, null, "Hide people and things in GPose"),
        new("Monsters, pets and chocobos", "Monsters, pets and chocobos", 1, null, "Hide people and things in GPose"),
        new("Minions, mounts and fashion accessories", "Minions, mounts and fashion accessories", 1, null, "Hide people and things in GPose"),
        new("Aetherytes, gathering points and other objects", "Aetherytes, gathering points and other objects", 1, null, "Hide people and things in GPose"),
        new("Leftover weapons and props", "Leftover weapons and props", 1, null, "Hide people and things in GPose"),
        new("Hide all effects except my actors'", "Hide all effects except my actors'", 1, null, "Hide people and things in GPose"),
        new("Library folders", "Library folders", 3, null, "Where your poses and characters are"),
        new("Enable [ Reset Settings to Default ] Button", "Enable [ Reset Settings to Default ] Button", 6, "Settings", ""),
        new("Brio's classic themes", "Brio's classic themes", 0, null, "Colorway"),
        new("Window opacity", "###look_opacity", 0, null, "Windows"),
        new("Blur what's behind the windows", "Blur what's behind the windows", 0, null, "Windows"),
        new("Library", "Library", 1, "Library", ""),
        new("Use the Library when importing a file", "Use the Library when importing a file", 1, "Library", ""),
        new("Open Library to the last Location I was previously", "Open Library to the last Location I was previously", 1, "Library", ""),
        new("Use the Character Filename as the Actor Name", "Use the Character Filename as the Actor Name", 1, "Library", ""),
        new("Transform Slider Speed", "Transform Slider Speed", 1, "Transform Slider Speed", ""),
        new("Transform Movement Speed", "Transform Movement Speed", 1, "Transform Slider Speed", ""),
        new("Bone Transform Movement Speed", "Bone Transform Movement Speed", 1, "Transform Slider Speed", ""),
        new("Free Camera Movement Speed", "Free Camera Movement Speed", 1, "Transform Slider Speed", ""),
        new("Free Camera Mouse Sensitivity", "Free Camera Mouse Sensitivity", 1, "Transform Slider Speed", ""),
        new("Speed change per scroll", "Speed change per scroll", 1, null, "Mouse wheel changes free camera speed"),
        new("Allow NPC Appearance on Players", "Allow NPC Appearance on Players", 6, "Appearance", ""),
        new("Open Brio", "Open Brio", 6, "Scene Manager", ""),
        new("Show in GPose", "Show in GPose", 6, "Scene Manager", ""),
        new("Show in Cutscenes", "Show in Cutscenes", 6, "Scene Manager", ""),
        new("Show when UI Hidden", "Show when UI Hidden", 6, "Scene Manager", ""),
        new("Censor Actor Names Across Brio", "Censor Actor Names Across Brio", 1, null, ""),
        new("Hide Name in 'Group Pose Settings' Window", "Hide Name in 'Group Pose Settings' Window", 1, null, ""),
        new("Third-Party IPC", "Third-Party IPC", 1, "Third-Party IPC", ""),
        new("Allow Penumbra Integration", "Allow Penumbra Integration", 1, "Third-Party IPC", ""),
        new("Allow Glamourer Integration", "Allow Glamourer Integration", 1, "Third-Party IPC", ""),
        new("Allow Customize+ Integration", "Allow Customize+ Integration", 1, "Third-Party IPC", ""),
        new("Auto-Save Enabled", "Auto-Save Enabled", 4, null, ""),
        new("Save Individual Poses", "Save Individual Poses", 4, null, ""),
        new("Clean AutoSaves When Leaving GPose", "Clean AutoSaves When Leaving GPose", 4, null, ""),
        new("Auto-Save Interval", "Auto-Save Interval", 4, null, ""),
        new("Max Auto-Saves", "Max Auto-Saves", 4, null, ""),
        new("Brio API & IPC", "Brio API & IPC", 1, "Brio API & IPC", ""),
        new("Enable Brio IPC", "Enable Brio IPC", 1, "Brio API & IPC", ""),
        new("Enable Brio API", "Enable Brio API", 1, "Brio API & IPC", ""),
        new("Appearance", "Appearance", 6, "Appearance", ""),
        new("Enable Brio Color", "Enable Brio Color", 6, "Appearance", ""),
        new("Enable Brio Scale", "Enable Brio Scale", 6, "Appearance", ""),
        new("Enable Tinting", "Enable Tinting", 6, "Appearance", ""),
        new("GPose", "GPose", 2, "GPose", ""),
        new("Disable GPose Mouse Select", "Disable GPose Mouse Select", 2, "GPose", ""),
        new("Brio Target Changes with GPose Target", "Brio Target Changes with GPose Target", 2, "GPose", ""),
        new("GPose Target Changes with Brio Target", "GPose Target Changes with Brio Target", 2, "GPose", ""),
        new("Select Light in Light Window when Clicking a Light Entity", "Select Light in Light Window when Clicking a Light Entity", 2, "GPose", ""),
        new("If Light Window is Open, Don't Show Light Widget in the Scene Manager", "If Light Window is Open, Don't Show Light Widget in the Scene Manager", 2, "GPose", ""),
        new("Overlay", "Overlay", 2, "Overlay", ""),
        new("Overlay Defaults On", "Overlay Defaults On", 2, "Overlay", ""),
        new("Enable Advanced Gizmo by Default", "Enable Advanced Gizmo by Default", 2, "Overlay", "Gizmo"),
        new("Allow Gizmo Axis Flip", "Allow Gizmo Axis Flip", 2, "Overlay", "Gizmo"),
        new("Hide Gizmo while Advanced Posing", "Hide Gizmo while Advanced Posing", 2, "Overlay", "Gizmo"),
        new("Hide Toolbar while Advanced Posing", "Hide Toolbar while Advanced Posing", 2, "Overlay", "Gizmo"),
        new("Fix Gizmo for Vertical Previewer (Portrait Mode)", "Fix Gizmo for Vertical Previewer (Portrait Mode)", 2, "Overlay", "ReShade Vertical Previewer"),
        new("Use BillyBrio's own previewer (no ReShade needed)", "Use BillyBrio's own previewer (no ReShade needed)", 2, "Overlay", "ReShade Vertical Previewer"),
        new("Vertical Preview (shader angle)", "Vertical Preview (shader angle)", 2, "Overlay", "ReShade Vertical Previewer"),
        new("Scale (shader)", "Scale (shader)", 2, "Overlay", "ReShade Vertical Previewer"),
        new("Position X (shader)", "Position X (shader)", 2, "Overlay", "ReShade Vertical Previewer"),
        new("Position Y (shader)", "Position Y (shader)", 2, "Overlay", "ReShade Vertical Previewer"),
        new("Project preview pictures", "Project preview pictures", 2, "Overlay", "ReShade Vertical Previewer"),
        new("Reset to shader defaults", "Reset to shader defaults", 2, "Overlay", "ReShade Vertical Previewer"),
        new("Show Skeleton Lines", "Show Skeleton Lines", 2, "Overlay", "Skeleton"),
        new("Draw skeleton line to edge of bone circle", "Draw skeleton line to edge of bone circle", 2, "Overlay", "Skeleton"),
        new("Hide Skeleton when Gizmo Active", "Hide Skeleton when Gizmo Active", 2, "Overlay", "Skeleton"),
        new("Line Thickness", "Line Thickness", 2, "Overlay", "Skeleton"),
        new("Circle Size", "Circle Size", 2, "Overlay", "Skeleton"),
        new("Normal", "Normal##bone", 2, "Overlay", "Overlay Colors"),
        new("Inactive", "Inactive##bone", 2, "Overlay", "Overlay Colors"),
        new("Hovered", "Hovered##bone", 2, "Overlay", "Overlay Colors"),
        new("Selected", "Selected##bone", 2, "Overlay", "Overlay Colors"),
        new("Make the entity selections standout", "Make the entity selections standout", 2, "Overlay", "Overlay Colors"),
        new("Actor Standout Color", "Actor Standout Color##model_transform", 2, "Overlay", "Overlay Colors"),
        new("Light Standout Color", "Light Standout Color##light", 2, "Overlay", "Overlay Colors"),
        new("World Object Standout Color", "World Object Standout Color##entitytype", 2, "Overlay", "Overlay Colors"),
        new("Active", "Active##line", 2, "Overlay", "Overlay Colors"),
        new("Inactive", "Inactive##line", 2, "Overlay", "Overlay Colors"),
        new("Color Bone's by Category", "Color Bone's by Category", 2, "Overlay", "Overlay Colors"),
        new("Enable Overlay Offsets", "Enable Overlay Offsets", 2, "Overlay", ""),
        new("Undo History", "Undo History", 2, null, ""),
        new("Swap Rotation X and Y in Transform Editors", "Swap Rotation X and Y in Transform Editors", 2, null, ""),
        new("Hide people and things in GPose", "Hide people and things in GPose", 1, null, ""),
        new("Mute everyone who isn't in my scene", "Mute everyone who isn't in my scene", 1, null, ""),
        new("Save power when nothing moves (GPose)", "Save power when nothing moves (GPose)", 1, null, ""),
        new("Power saving frame rate", "###idle_cap_fps", 1, null, ""),
        new("Start GPose in your idle stance", "Start GPose in your idle stance", 1, null, ""),
        new("Full resolution while in GPose (lines up ReShade's depth)", "Full resolution while in GPose (lines up ReShade's depth)", 1, null, ""),
        new("Hide the game's windows in GPose", "Hide the game's windows in GPose", 1, null, ""),
        new("Keep the chat", "Keep the chat", 1, null, ""),
        new("Start GPose with the game's depth of field off", "Start GPose with the game's depth of field off", 1, null, ""),
        new("Save the game's own GPose settings with scenes", "Save the game's own GPose settings with scenes", 1, null, ""),
        new("Reset the game's GPose settings to default", "Reset the game's GPose settings to default", 1, null, ""),
        new("Default camera starts as a Free Camera", "Default camera starts as a Free Camera", 1, null, ""),
        new("Clean up after GPose", "Clean up after GPose", 1, null, ""),
        new("Clean up now", "Clean up now###cleanup_now", 1, null, ""),
        new("Spawn in front of the camera", "Spawn in front of the camera", 1, null, ""),
        new("Automatically save GPose MCDFs", "Automatically save GPose MCDFs", 1, null, ""),
        new("MCDF save folder", "###mcdf_save_folder", 1, null, ""),
        new("Browse MCDF folder", "Browse###mcdf_browse_folder", 1, null, ""),
        new("Open MCDF folder", "Open MCDF folder###nearby_mcdf_folder", 1, null, ""),
        new("Show names when I hover people (GPose)", "Show names when I hover people (GPose)", 1, null, ""),
        new("Mouse wheel changes free camera speed", "Mouse wheel changes free camera speed", 1, null, ""),
        new("Steady camera speed at any FPS", "Steady camera speed at any FPS", 1, null, ""),
        new("Copy Support Info to Clipboard", "Copy Support Info to Clipboard", 6, null, "Support"),
        new("Copy Log to Clipboard", "Copy Log to Clipboard", 6, null, "Support"),
        new("Scene Manager", "Scene Manager", 6, "Scene Manager", ""),
        new("Settings", "Settings", 6, "Settings", ""),
        new("Reset Settings to Default", "Reset Settings to Default", 6, "Settings", ""),
        new("Environment", "Environment", 6, "Environment", ""),
        new("Reset Time on GPose Exit", "Reset Time on GPose Exit", 6, "Environment", ""),
        new("Reset Weather on GPose Exit", "Reset Weather on GPose Exit", 6, "Environment", ""),
        new("Reset Water on GPose Exit", "Reset Water on GPose Exit", 6, "Environment", ""),
        new("Reset Advanced Environment on GPose Exit", "Reset Advanced Environment on GPose Exit", 6, "Environment", ""),
        new("Enable keyboard shortcuts", "Enable keyboard shortcuts", 5, null, "Options"),
        new("Consume [SPACE], [Shift], [Ctrl] & [Alt] when moving a FreeCam", "Consume [SPACE], [Shift], [Ctrl] & [Alt] when moving a FreeCam", 5, null, "Options"),
        new("Consume all game input when in G-Pose", "Consume all game input when in G-Pose", 5, null, "Options"),
        new("Show prompts in GPose", "Show prompts in GPose", 5, null, "Options"),
        new("Free Camera", "Free Camera", 5, "Free Camera", ""),
        new("Interface", "Interface", 5, "Interface", ""),
        new("XAT Cutscene", "XAT Cutscene", 5, "XAT Cutscene", ""),
        new("Posing", "Posing", 5, "Posing", ""),
        new("BillyBrio", "BillyBrio", 5, "BillyBrio", ""),
        new("Advanced", "Advanced", 5, "Advanced", ""),
        new("Flip Free Camera Keybinds Past -90/90 Degrees", "Flip Free Camera Keybinds Past -90/90 Degrees", 5, "Advanced", ""),
    ];

    int selected;
    public override void Draw()
    {
        ImBrio.BlurWindow();

        using(ImRaii.PushId("brio_settings"))
        {
            if(_isModal)
            {
                DrawLibrarySection();

                if(ImBrio.Button("Close", FontAwesomeIcon.Times, new Vector2(100 * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale, 0)))
                {
                    IsOpen = false;
                }
            }
            else
            {
                ImBrio.ButtonSelectorStrip("settings_filters_selector", new Vector2(ImBrio.GetRemainingWidth(), ImBrio.GetLineHeight()), ref selected, TabNames);

                ImGui.SetNextItemWidth(-1);
                ImGui.InputTextWithHint("###settings_search", "Search settings...", ref _search, 60);

                using(var child = ImRaii.Child("###settingsPane"))
                {
                    if(child.Success && _search.Trim().Length > 0)
                    {
                        DrawSearchResults();
                    }
                    else if(child.Success)
                    {
                        switch(selected)
                        {
                            case 0:
                                DrawLookTab();
                                break;
                            case 1:
                                DrawGeneralTab();
                                break;
                            case 2:
                                DrawPosingTab();
                                break;
                            case 3:
                                DrawLibraryTab();
                                break;
                            case 4:
                                DrawSceneTab();
                                break;
                            case 5:
                                DrawKeysTab();
                                break;
                            case 6:
                                DrawAdvancedTab();
                                break;
                        }
                    }
                }
            }
        }
    }

    private void DrawLookTab()
    {
        var appearance = _configurationService.Configuration.Appearance;

        ImBrio.SeparatorText("Colorway");
        DrawColorwayCards();

        ImGui.SetNextItemWidth(230 * ImGuiHelpers.GlobalScale);
        FindHere("Brio's classic themes");
        using(var combo = ImRaii.Combo("Brio's classic themes", ThemeManager.CurrentTheme.Preview is null ? ThemeManager.CurrentTheme.Name : "Pick one..."))
        {
            if(combo.Success)
            {
                foreach(var theme in ThemeManager.Themes)
                    if(ImGui.Selectable(theme.Name, theme == ThemeManager.CurrentTheme))
                        PickTheme(theme);
            }
        }

        ImBrio.SeparatorText("Windows");

        float opacity = appearance.WindowOpacity * 100f;
        ImGui.SetNextItemWidth(230 * ImGuiHelpers.GlobalScale);
        FindHere("###look_opacity");
        if(ImBrio.FillSlider("###look_opacity", ref opacity, 35f, 100f, "Solid %.0f%%"))
            appearance.WindowOpacity = Math.Clamp(opacity / 100f, 0.35f, 1f);
        if(ImGui.IsItemDeactivatedAfterEdit())
            _configurationService.ApplyChange();
        ImBrio.AttachToolTip("How solid the windows are. Lower lets more of the game show through.");

        bool blur = appearance.EnableBlur;
        FindHere("Blur what's behind the windows");
        if(ImBrio.Checkbox("Blur what's behind the windows", ref blur))
        {
            appearance.EnableBlur = blur;
            _configurationService.ApplyChange();
        }
        ImBrio.AttachToolTip("The frosted glass look. Turning it off is a little lighter on your graphics card.");
    }

    private void PickTheme(Theme theme)
    {
        _configurationService.Configuration.Appearance.Theme = theme.Name;
        ThemeManager.CurrentTheme = theme;
        _configurationService.ApplyChange();
    }

    // One small card per colorway, painted in its own colors.
    private void DrawColorwayCards()
    {
        const int perRow = 4;
        float scale = ImGuiHelpers.GlobalScale;
        float gap = 8 * scale;
        var origin = ImGui.GetCursorPos();
        var card = new Vector2((ImGui.GetContentRegionAvail().X - (gap * perRow)) / perRow, 74 * scale);
        var drawList = ImGui.GetWindowDrawList();

        for(int i = 0; i < Colorways.All.Length; i++)
        {
            var theme = Colorways.All[i];
            if(theme.Preview is not { } colors)
                continue;

            ImGui.SetCursorPos(origin + new Vector2((2 * scale) + ((i % perRow) * (card.X + gap)), (2 * scale) + ((i / perRow) * (card.Y + gap))));
            var a = ImGui.GetCursorScreenPos();
            var b = a + card;

            if(ImGui.InvisibleButton($"###colorway_{theme.Name}", card))
                PickTheme(theme);
            bool hovered = ImGui.IsItemHovered();
            if(hovered)
                ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);

            drawList.AddRectFilled(a, b, colors.Window, 9 * scale);
            Bar(9, 0.62f, 8, colors.Accent);
            Bar(22, 0.92f, 6, colors.Line);
            Bar(33, 0.75f, 6, colors.Line);
            drawList.AddCircleFilled(new Vector2(b.X - (14 * scale), a.Y + (13 * scale)), 4.5f * scale, colors.Soft, 16);

            // Long names stay inside their card.
            drawList.PushClipRect(a, b - new Vector2(4 * scale, 0), true);
            drawList.AddText(new Vector2(a.X + (9 * scale), b.Y - ImGui.GetTextLineHeight() - (7 * scale)), colors.Text, theme.Name);
            drawList.PopClipRect();

            if(theme == ThemeManager.CurrentTheme)
                drawList.AddRect(a - new Vector2(2 * scale), b + new Vector2(2 * scale), ImGui.GetColorU32(ImGuiCol.CheckMark), 11 * scale, ImDrawFlags.None, 2 * scale);
            else
                drawList.AddRect(a, b, hovered ? colors.Soft : ImGui.GetColorU32(ImGuiCol.Border), 9 * scale);

            void Bar(float top, float width, float height, uint color)
            {
                var start = a + (new Vector2(9, top) * scale);
                drawList.AddRectFilled(start, new Vector2(a.X + (card.X * width), start.Y + (height * scale)), color, height * 0.5f * scale);
            }
        }

        int rows = (Colorways.All.Length + perRow - 1) / perRow;
        ImGui.SetCursorPos(origin);
        ImGui.Dummy(new Vector2(1, (rows * (card.Y + gap)) + (2 * scale)));
    }

    private void DrawGeneralTab()
    {
        ImBrio.SeparatorText("Options");

        DrawGeneralSettings();

        ImBrio.SeparatorText("IPC");

        DrawBrioIPC();
        DrawThirdPartyIPC();

        ImBrio.SeparatorText("GPose & Camera");

        DrawGPoseExtrasSection();

        ImBrio.SeparatorText("Other");

        FindHeader("Library");
        if(ImGui.CollapsingHeader("Library", ImGuiTreeNodeFlags.DefaultOpen))
        {
            bool useLibraryWhenImporting = _configurationService.Configuration.UseLibraryWhenImporting;
            const string label1 = "Use the Library when importing a file";
            ImGui.SetNextItemWidth(-ImGui.CalcTextSize(label1).X - 15);
            FindHere(label1);
            if(ImBrio.Checkbox(label1, ref useLibraryWhenImporting))
            {
                _configurationService.Configuration.UseLibraryWhenImporting = useLibraryWhenImporting;
                _configurationService.ApplyChange();
            }

            bool returnToLastLocation = _configurationService.Configuration.Library.ReturnLibraryToLastLocation;
            const string label2 = "Open Library to the last Location I was previously";
            ImGui.SetNextItemWidth(-ImGui.CalcTextSize(label2).X - 15);
            FindHere(label2);
            if(ImBrio.Checkbox(label2, ref returnToLastLocation))
            {
                _configurationService.Configuration.Library.ReturnLibraryToLastLocation = returnToLastLocation;
                _configurationService.ApplyChange();
            }

            bool useFilenameAsActorName = _configurationService.Configuration.Library.UseFilenameAsActorName;
            const string label3 = "Use the Character Filename as the Actor Name";
            ImGui.SetNextItemWidth(-ImGui.CalcTextSize(label3).X - 15);
            FindHere(label3);
            if(ImBrio.Checkbox(label3, ref useFilenameAsActorName))
            {
                _configurationService.Configuration.Library.UseFilenameAsActorName = useFilenameAsActorName;
                _configurationService.ApplyChange();
            }
        }

        FindHeader("Transform Slider Speed");
        if(ImGui.CollapsingHeader("Transform Slider Speed"))
        {
            DrawOffsetSection();
        }
    }

    private void DrawOpenBrioSetting()
    {
        var selectedBrioOpenBehavior = _configurationService.Configuration.Interface.OpenBrioBehavior;
        const string label = "Open Brio";
        ImGui.SetNextItemWidth(-ImGui.CalcTextSize(label).X - 20);
        FindHere("Open Brio");
        using(var combo = ImRaii.Combo(label, selectedBrioOpenBehavior.ToString()))
        {
            if(combo.Success)
            {
                foreach(var openBrioBehavior in Enum.GetValues<OpenBrioBehavior>())
                {
                    if(ImGui.Selectable($"{openBrioBehavior}", openBrioBehavior == selectedBrioOpenBehavior))
                    {
                        _configurationService.Configuration.Interface.OpenBrioBehavior = openBrioBehavior;
                        _configurationService.ApplyChange();
                    }
                }
            }
        }
    }

    private void DrawHideSettings()
    {
        bool showInGPose = _configurationService.Configuration.Interface.ShowInGPose;
        FindHere("Show in GPose");
        if(ImBrio.Checkbox("Show in GPose", ref showInGPose))
        {
            _configurationService.Configuration.Interface.ShowInGPose = showInGPose;
            _configurationService.ApplyChange();
        }

        bool showInCutscene = _configurationService.Configuration.Interface.ShowInCutscene;
        FindHere("Show in Cutscenes");
        if(ImBrio.Checkbox("Show in Cutscenes", ref showInCutscene))
        {
            _configurationService.Configuration.Interface.ShowInCutscene = showInCutscene;
            _configurationService.ApplyChange();
        }

        bool showWhenUIHidden = _configurationService.Configuration.Interface.ShowWhenUIHidden;
        FindHere("Show when UI Hidden");
        if(ImBrio.Checkbox("Show when UI Hidden", ref showWhenUIHidden))
        {
            _configurationService.Configuration.Interface.ShowWhenUIHidden = showWhenUIHidden;
            _configurationService.ApplyChange();
        }
    }

    private void DrawGeneralSettings()
    {
        bool censorActorNames = _configurationService.Configuration.Interface.CensorActorNames;
        FindHere("Censor Actor Names Across Brio");
        if(ImBrio.Checkbox("Censor Actor Names Across Brio", ref censorActorNames))
        {
            _configurationService.Configuration.Interface.CensorActorNames = censorActorNames;
            _configurationService.ApplyChange();
        }

        bool hideNames = _configurationService.Configuration.Posing.HideNameOnGPoseSettingsWindow;
        FindHere("Hide Name in 'Group Pose Settings' Window");
        if(ImBrio.Checkbox("Hide Name in 'Group Pose Settings' Window", ref hideNames))
        {
            _configurationService.Configuration.Posing.HideNameOnGPoseSettingsWindow = hideNames;
            _configurationService.ApplyChange();
        }
    }

    private void DrawSceneTab()
    {
        ImBrio.SeparatorText("Options");

        DrawAutoSaveSettings();
    }

    private void DrawThirdPartyIPC()
    {
        FindHeader("Third-Party IPC");
        if(ImGui.CollapsingHeader("Third-Party IPC"))
        {
            var penumbraStatus = _penumbraService.CheckStatus();
            var penumbraUnavailable = penumbraStatus is IPCStatus.None or IPCStatus.NotInstalled or IPCStatus.VersionMismatch or IPCStatus.Error;

            if(penumbraUnavailable)
            {
                using(ImRaii.PushColor(ImGuiCol.Text, UIConstants.GizmoRed))
                    ImGui.Text("Please Install Penumbra");
            }

            using(ImRaii.Disabled(penumbraUnavailable))
            {
                bool enablePenumbra = _configurationService.Configuration.IPC.AllowPenumbraIntegration;
                FindHere("Allow Penumbra Integration");
                if(ImBrio.Checkbox("Allow Penumbra Integration", ref enablePenumbra))
                {
                    _configurationService.Configuration.IPC.AllowPenumbraIntegration = enablePenumbra;
                    _configurationService.ApplyChange();
                    _penumbraService.CheckStatus(true);
                }

                ImGui.Text($"Penumbra Status: {penumbraStatus}");
                ImGui.SameLine();
                if(ImBrio.FontIconButton("refresh_penumbra", FontAwesomeIcon.Sync, "Refresh Penumbra Status"))
                {
                    _penumbraService.CheckStatus(true);
                }
            }

            bool enableGlamourer = _configurationService.Configuration.IPC.AllowGlamourerIntegration;
            FindHere("Allow Glamourer Integration");
            if(ImBrio.Checkbox("Allow Glamourer Integration", ref enableGlamourer))
            {
                _configurationService.Configuration.IPC.AllowGlamourerIntegration = enableGlamourer;
                _configurationService.ApplyChange();
                _glamourerService.CheckStatus(true);
            }

            var glamourerStatus = _glamourerService.CheckStatus();
            using(ImRaii.Disabled(!enableGlamourer))
            {
                ImGui.Text($"Glamourer Status: {glamourerStatus}");
                ImGui.SameLine();
                if(ImBrio.FontIconButton("refresh_glamourer", FontAwesomeIcon.Sync, "Refresh Glamourer Status"))
                {
                    _glamourerService.CheckStatus(true);
                }
            }

            bool enableCustomizePlus = _configurationService.Configuration.IPC.AllowCustomizePlusIntegration;
            FindHere("Allow Customize+ Integration");
            if(ImBrio.Checkbox("Allow Customize+ Integration", ref enableCustomizePlus))
            {
                _configurationService.Configuration.IPC.AllowCustomizePlusIntegration = enableCustomizePlus;
                _configurationService.ApplyChange();
                _customizePlusService.CheckStatus(true);
            }

            var customizePlusStatus = _customizePlusService.CheckStatus();
            using(ImRaii.Disabled(!enableCustomizePlus))
            {
                ImGui.Text($"Customize+ Status: {customizePlusStatus}");
                ImGui.SameLine();
                if(ImBrio.FontIconButton("refresh_Customize", FontAwesomeIcon.Sync, "Refresh Customize+ Status"))
                {
                    _customizePlusService.CheckStatus(true);
                }
            }
        }
    }

    private void DrawAutoSaveSettings()
    {
        var enabled = _configurationService.Configuration.AutoSave.AutoSaveSystemEnabled;
        FindHere("Auto-Save Enabled");
        if(ImBrio.Checkbox("Auto-Save Enabled", ref enabled))
        {
            _configurationService.Configuration.AutoSave.AutoSaveSystemEnabled = enabled;
            _configurationService.ApplyChange();
        }

        using(ImRaii.Disabled(!enabled))
        {
            var individual = _configurationService.Configuration.AutoSave.AutoSaveIndividualPoses;
            FindHere("Save Individual Poses");
            if(ImBrio.Checkbox("Save Individual Poses", ref individual))
            {
                _configurationService.Configuration.AutoSave.AutoSaveIndividualPoses = individual;
                _configurationService.ApplyChange();
            }

            var autoGPoseClear = _configurationService.Configuration.AutoSave.CleanAutoSaveOnLeavingGpose;
            FindHere("Clean AutoSaves When Leaving GPose");
            if(ImBrio.Checkbox("Clean AutoSaves When Leaving GPose", ref autoGPoseClear))
            {
                _configurationService.Configuration.AutoSave.CleanAutoSaveOnLeavingGpose = autoGPoseClear;
                _configurationService.ApplyChange();
            }

            var saveInterval = _configurationService.Configuration.AutoSave.AutoSaveInterval;
            FindHere("Auto-Save Interval");
            if(ImBrio.FillSlider("Auto-Save Interval", ref saveInterval, 15, 500, "%d seconds", ImGuiSliderFlags.AlwaysClamp))
            {
                _configurationService.Configuration.AutoSave.AutoSaveInterval = saveInterval;
                _configurationService.ApplyChange();
            }

            var maxSaves = _configurationService.Configuration.AutoSave.MaxAutoSaves;
            FindHere("Max Auto-Saves");
            if(ImBrio.FillSlider("Max Auto-Saves", ref maxSaves, 3, 80, "%d", ImGuiSliderFlags.AlwaysClamp))
            {
                _configurationService.Configuration.AutoSave.MaxAutoSaves = maxSaves;
                _configurationService.ApplyChange();
            }
        }
    }

    private void DrawBrioIPC()
    {
        FindHeader("Brio API & IPC");
        if(ImGui.CollapsingHeader("Brio API & IPC"))
        {
            bool enableBrioIpc = _configurationService.Configuration.IPC.EnableBrioIPC;
            FindHere("Enable Brio IPC");
            if(ImBrio.Checkbox("Enable Brio IPC", ref enableBrioIpc))
            {
                _configurationService.Configuration.IPC.EnableBrioIPC = enableBrioIpc;
                _configurationService.ApplyChange();
            }
            ImGui.Text($"Brio IPC Status: {(enableBrioIpc ? "Active" : "Inactive")}");

            bool enableWebApi = _configurationService.Configuration.IPC.AllowWebAPI;
            FindHere("Enable Brio API");
            if(ImBrio.Checkbox("Enable Brio API", ref enableWebApi))
            {
                _configurationService.Configuration.IPC.AllowWebAPI = enableWebApi;
                _configurationService.ApplyChange();
            }

            ImGui.Text($"Brio API Status: {(_webService.IsRunning ? "Active" : "Inactive")}");
        }
    }

    private void DrawNPCAppearanceHack()
    {
        FindHeader("Appearance");
        if(ImGui.CollapsingHeader("Appearance", ImGuiTreeNodeFlags.DefaultOpen))
        {
            bool enableBrioColor = _configurationService.Configuration.Appearance.EnableBrioColor;
            FindHere("Enable Brio Color");
            if(ImBrio.Checkbox("Enable Brio Color", ref enableBrioColor))
            {
                _configurationService.Configuration.Appearance.EnableBrioColor = enableBrioColor;
                _configurationService.ApplyChange();
            }

            bool enableBrioScale = _configurationService.Configuration.Appearance.EnableBrioScale;
            FindHere("Enable Brio Scale");
            if(ImBrio.Checkbox("Enable Brio Scale", ref enableBrioScale))
            {
                _configurationService.Configuration.Appearance.EnableBrioScale = enableBrioScale;
                _configurationService.ApplyChange();
            }

            var allowNPCHackBehavior = _configurationService.Configuration.Appearance.ApplyNPCHack;
            const string label = "Allow NPC Appearance on Players";
            FindHere(label);
            ImGui.SetNextItemWidth(-ImGui.CalcTextSize(label).X - 15);
            using(var combo = ImRaii.Combo(label, allowNPCHackBehavior.ToString()))
            {
                if(combo.Success)
                {
                    foreach(var npcHack in Enum.GetValues<ApplyNPCHack>())
                    {
                        if(ImGui.Selectable($"{npcHack}", npcHack == allowNPCHackBehavior))
                        {
                            _configurationService.Configuration.Appearance.ApplyNPCHack = npcHack;
                            _configurationService.ApplyChange();
                        }
                    }
                }
            }

            bool enableTinting = _configurationService.Configuration.Appearance.EnableTinting;
            FindHere("Enable Tinting");
            if(ImBrio.Checkbox("Enable Tinting", ref enableTinting))
            {
                _configurationService.Configuration.Appearance.EnableTinting = enableTinting;
                _configurationService.ApplyChange();
            }
        }
    }

    private void DrawPosingTab()
    {
        ImBrio.SeparatorText("Options");

        DrawPosingGeneralSection();
        DrawGPoseSection();
        DrawOverlaySection();
    }

    private void DrawGPoseSection()
    {
        FindHeader("GPose");
        if(ImGui.CollapsingHeader("GPose", ImGuiTreeNodeFlags.DefaultOpen))
        {
            bool enableMouseHook = _configurationService.Configuration.Posing.DisableGPoseMouseSelect;
            FindHere("Disable GPose Mouse Select");
            if(ImBrio.Checkbox("Disable GPose Mouse Select", ref enableMouseHook))
            {
                _configurationService.Configuration.Posing.DisableGPoseMouseSelect = enableMouseHook;
                _configurationService.ApplyChange();
            }

            bool enableBrioTargetChange = _configurationService.Configuration.Posing.BrioTargetChangesWithGPose;
            FindHere("Brio Target Changes with GPose Target");
            if(ImBrio.Checkbox("Brio Target Changes with GPose Target", ref enableBrioTargetChange))
            {
                _configurationService.Configuration.Posing.BrioTargetChangesWithGPose = enableBrioTargetChange;
                _configurationService.ApplyChange();
            }

            bool enableGPoseTargetChange = _configurationService.Configuration.Posing.GPoseTargetChangesWithBrio;
            FindHere("GPose Target Changes with Brio Target");
            if(ImBrio.Checkbox("GPose Target Changes with Brio Target", ref enableGPoseTargetChange))
            {
                _configurationService.Configuration.Posing.GPoseTargetChangesWithBrio = enableGPoseTargetChange;
                _configurationService.ApplyChange();
            }

            bool autoSelectLight = _configurationService.Configuration.Posing.AutoSelectLightWhenClickingOnALight;
            FindHere("Select Light in Light Window when Clicking a Light Entity");
            if(ImBrio.Checkbox("Select Light in Light Window when Clicking a Light Entity", ref autoSelectLight))
            {
                _configurationService.Configuration.Posing.AutoSelectLightWhenClickingOnALight = autoSelectLight;
                _configurationService.ApplyChange();
            }

            bool ifLightWindowOpenDontUseSceneManager = _configurationService.Configuration.Posing.IfLightWindowisOpenDontUseSceneManager;
            FindHere("If Light Window is Open, Don't Show Light Widget in the Scene Manager");
            if(ImBrio.Checkbox("If Light Window is Open, Don't Show Light Widget in the Scene Manager", ref ifLightWindowOpenDontUseSceneManager))
            {
                _configurationService.Configuration.Posing.IfLightWindowisOpenDontUseSceneManager = ifLightWindowOpenDontUseSceneManager;
                _configurationService.ApplyChange();
            }
        }
    }

    private void DrawOverlaySection()
    {
        FindHeader("Overlay");
        if(ImGui.CollapsingHeader("Overlay", ImGuiTreeNodeFlags.DefaultOpen))
        {
            bool defaultsOn = _configurationService.Configuration.Posing.OverlayDefaultsOn;
            FindHere("Overlay Defaults On");
            if(ImBrio.Checkbox("Overlay Defaults On", ref defaultsOn))
            {
                _configurationService.Configuration.Posing.OverlayDefaultsOn = defaultsOn;
                _configurationService.ApplyChange();
            }

            ImBrio.SeparatorText("Gizmo");

            bool enableAdvanedGizmo = _configurationService.Configuration.Posing.IsAdvancedGizmoEnabled;
            FindHere("Enable Advanced Gizmo by Default");
            if(ImBrio.Checkbox("Enable Advanced Gizmo by Default", ref enableAdvanedGizmo))
            {
                _configurationService.Configuration.Posing.IsAdvancedGizmoEnabled = enableAdvanedGizmo;
                _configurationService.ApplyChange();
            }

            bool allowGizmoAxisFlip = _configurationService.Configuration.Posing.AllowGizmoAxisFlip;
            FindHere("Allow Gizmo Axis Flip");
            if(ImBrio.Checkbox("Allow Gizmo Axis Flip", ref allowGizmoAxisFlip))
            {
                _configurationService.Configuration.Posing.AllowGizmoAxisFlip = allowGizmoAxisFlip;
                _configurationService.ApplyChange();
            }

            bool hideGizmoWhenAdvancedPosingOpen = _configurationService.Configuration.Posing.HideGizmoWhenAdvancedPosingOpen;
            FindHere("Hide Gizmo while Advanced Posing");
            if(ImBrio.Checkbox("Hide Gizmo while Advanced Posing", ref hideGizmoWhenAdvancedPosingOpen))
            {
                _configurationService.Configuration.Posing.HideGizmoWhenAdvancedPosingOpen = hideGizmoWhenAdvancedPosingOpen;
                _configurationService.ApplyChange();
            }

            bool hideToolbarWhenAdvancedPosingOpen = _configurationService.Configuration.Posing.HideToolbarWhenAdvandedPosingOpen;
            FindHere("Hide Toolbar while Advanced Posing");
            if(ImBrio.Checkbox("Hide Toolbar while Advanced Posing", ref hideToolbarWhenAdvancedPosingOpen))
            {
                _configurationService.Configuration.Posing.HideToolbarWhenAdvandedPosingOpen = hideToolbarWhenAdvancedPosingOpen;
                _configurationService.ApplyChange();
            }

            ImBrio.SeparatorText("Vanilla GPose Settings Recorder (helper)");
            DrawGPoseSettingsRecorder();

            ImBrio.SeparatorText("ReShade Vertical Previewer");

            var posingConfig = _configurationService.Configuration.Posing;

            bool verticalPreviewCompat = posingConfig.VerticalPreviewCompat;
            FindHere("Fix Gizmo for Vertical Previewer (Portrait Mode)");
            FindParts(verticalPreviewCompat, "Vertical Preview (shader angle)", "Scale (shader)", "Position X (shader)", "Position Y (shader)",
                "Project preview pictures", "Reset to shader defaults");
            if(ImBrio.Checkbox("Fix Gizmo for Vertical Previewer (Portrait Mode)", ref verticalPreviewCompat))
            {
                posingConfig.VerticalPreviewCompat = verticalPreviewCompat;
                _configurationService.ApplyChange();
            }

            if(ImGui.IsItemHovered())
                ImGui.SetTooltip("While Portrait Mode is on, lines the skeleton and gizmo up with\nthe 'Vertical Previewer and Composition' ReShade shader.\nSet the values below to match the shader's own settings.");

            // BillyBrio: our own previewer (no ReShade needed)
            bool builtInPreview = posingConfig.BuiltInVerticalPreview;
            FindHere("Use BillyBrio's own previewer (no ReShade needed)");
            if(ImBrio.Checkbox("Use BillyBrio's own previewer (no ReShade needed)", ref builtInPreview))
            {
                posingConfig.BuiltInVerticalPreview = builtInPreview;
                if(builtInPreview)
                    posingConfig.VerticalPreviewCompat = verticalPreviewCompat = true;
                _configurationService.ApplyChange();
            }
            if(ImGui.IsItemHovered())
                ImGui.SetTooltip("In Portrait Mode, BillyBrio shows the sideways picture upright itself, the same way the\nReShade shader does (turn the shader off). The settings below set its angle, size and position.\nIt's never in your screenshots, so they always come out full size, no toggling needed.");
            if(builtInPreview)
            {
                using(ImRaii.PushIndent())
                    global::Brio.Game.World.AethergramFrame.DrawBehindChoice(posingConfig);
            }

            if(verticalPreviewCompat)
            {
                using(ImRaii.PushIndent())
                {
                    int angle = posingConfig.VerticalPreviewAngle;
                    FindHere("Vertical Preview (shader angle)");
                    if(ImGui.Combo("Vertical Preview (shader angle)", ref angle, VerticalPreviewAngleNames))
                    {
                        posingConfig.VerticalPreviewAngle = angle;
                        _configurationService.ApplyChange();
                    }

                    float scale = posingConfig.VerticalPreviewScale;
                    FindHere("Scale (shader)");
                    if(ImBrio.FillSlider("Scale (shader)", ref scale, 0.5f, 1.0f, "%.3f", ImGuiSliderFlags.AlwaysClamp))
                    {
                        posingConfig.VerticalPreviewScale = scale;
                        _configurationService.ApplyChange();
                    }

                    float posX = posingConfig.VerticalPreviewPosX;
                    FindHere("Position X (shader)");
                    if(ImBrio.FillSlider("Position X (shader)", ref posX, 0.0f, 1.0f, "%.3f", ImGuiSliderFlags.AlwaysClamp))
                    {
                        posingConfig.VerticalPreviewPosX = posX;
                        _configurationService.ApplyChange();
                    }

                    float posY = posingConfig.VerticalPreviewPosY;
                    FindHere("Position Y (shader)");
                    if(ImBrio.FillSlider("Position Y (shader)", ref posY, 0.0f, 1.0f, "%.3f", ImGuiSliderFlags.AlwaysClamp))
                    {
                        posingConfig.VerticalPreviewPosY = posY;
                        _configurationService.ApplyChange();
                    }

                    int thumbMode = posingConfig.VerticalPreviewThumbnailMode;
                    FindHere("Project preview pictures");
                    if(ImGui.Combo("Project preview pictures", ref thumbMode, VerticalPreviewThumbnailModeNames))
                    {
                        posingConfig.VerticalPreviewThumbnailMode = thumbMode;
                        _configurationService.ApplyChange();
                    }

                    if(ImGui.IsItemHovered())
                        ImGui.SetTooltip("How a project's preview picture is made upright when it's taken in Portrait Mode.\nIf it comes out sideways, try 'Crop to the preview area'.");

                    FindHere("Reset to shader defaults");
                    if(ImGui.Button("Reset to shader defaults"))
                    {
                        posingConfig.VerticalPreviewAngle = 2;
                        posingConfig.VerticalPreviewScale = 0.75f;
                        posingConfig.VerticalPreviewPosX = 0.5f;
                        posingConfig.VerticalPreviewPosY = 0.5f;
                        _configurationService.ApplyChange();
                    }
                }
            }

            ImBrio.SeparatorText("Skeleton");

            bool showSkeletonLines = _configurationService.Configuration.Posing.ShowSkeletonLines;
            FindHere("Show Skeleton Lines");
            if(ImBrio.Checkbox("Show Skeleton Lines", ref showSkeletonLines))
            {
                _configurationService.Configuration.Posing.ShowSkeletonLines = showSkeletonLines;
                _configurationService.ApplyChange();
            }

            using(ImRaii.Disabled(!showSkeletonLines))
            {
                bool skeletonLineToCircle = _configurationService.Configuration.Posing.SkeletonLineToCircle;
                FindHere("Draw skeleton line to edge of bone circle");
                if(ImBrio.Checkbox("Draw skeleton line to edge of bone circle", ref skeletonLineToCircle))
                {
                    _configurationService.Configuration.Posing.SkeletonLineToCircle = skeletonLineToCircle;
                    _configurationService.ApplyChange();
                }

                bool hideSkeletonWhenGizmoActive = _configurationService.Configuration.Posing.HideSkeletonWhenGizmoActive;
                FindHere("Hide Skeleton when Gizmo Active");
                if(ImBrio.Checkbox("Hide Skeleton when Gizmo Active", ref hideSkeletonWhenGizmoActive))
                {
                    _configurationService.Configuration.Posing.HideSkeletonWhenGizmoActive = hideSkeletonWhenGizmoActive;
                    _configurationService.ApplyChange();
                }

                float lineThickness = _configurationService.Configuration.Posing.SkeletonLineThickness;
                FindHere("Line Thickness");
                if(ImGui.DragFloat("Line Thickness", ref lineThickness, 0.01f, 0.01f, 20f, "%.3f", ImGuiSliderFlags.AlwaysClamp))
                {
                    _configurationService.Configuration.Posing.SkeletonLineThickness = lineThickness;
                    _configurationService.ApplyChange();
                }
            }

            float circleSize = _configurationService.Configuration.Posing.BoneCircleSize;
            FindHere("Circle Size");
            if(ImGui.DragFloat("Circle Size", ref circleSize, 0.01f, 0.01f, 20f, "%.3f", ImGuiSliderFlags.AlwaysClamp))
            {
                _configurationService.Configuration.Posing.BoneCircleSize = circleSize;
                _configurationService.ApplyChange();
            }

            ImBrio.SeparatorText("Overlay Colors");

            ImGui.TextDisabled("Bone Circles");

            using(ImRaii.PushIndent())
            {
                Vector4 boneCircleNormalColor = ImGui.ColorConvertU32ToFloat4(_configurationService.Configuration.Posing.BoneCircleNormalColor);
                FindHere("Normal##bone");
                if(ImBrio.ColorEdit4("Normal##bone", ref boneCircleNormalColor, ImGuiColorEditFlags.NoInputs))
                {
                    _configurationService.Configuration.Posing.BoneCircleNormalColor = ImGui.ColorConvertFloat4ToU32(boneCircleNormalColor);
                    _configurationService.ApplyChange();
                }

                Vector4 boneCircleInactiveColor = ImGui.ColorConvertU32ToFloat4(_configurationService.Configuration.Posing.BoneCircleInactiveColor);
                FindHere("Inactive##bone");
                if(ImBrio.ColorEdit4("Inactive##bone", ref boneCircleInactiveColor, ImGuiColorEditFlags.NoInputs))
                {
                    _configurationService.Configuration.Posing.BoneCircleInactiveColor = ImGui.ColorConvertFloat4ToU32(boneCircleInactiveColor);
                    _configurationService.ApplyChange();
                }

                Vector4 boneCircleHoveredColor = ImGui.ColorConvertU32ToFloat4(_configurationService.Configuration.Posing.BoneCircleHoveredColor);
                FindHere("Hovered##bone");
                if(ImBrio.ColorEdit4("Hovered##bone", ref boneCircleHoveredColor, ImGuiColorEditFlags.NoInputs))
                {
                    _configurationService.Configuration.Posing.BoneCircleHoveredColor = ImGui.ColorConvertFloat4ToU32(boneCircleHoveredColor);
                    _configurationService.ApplyChange();
                }

                Vector4 boneCircleSelectedColor = ImGui.ColorConvertU32ToFloat4(_configurationService.Configuration.Posing.BoneCircleSelectedColor);
                FindHere("Selected##bone");
                if(ImBrio.ColorEdit4("Selected##bone", ref boneCircleSelectedColor, ImGuiColorEditFlags.NoInputs))
                {
                    _configurationService.Configuration.Posing.BoneCircleSelectedColor = ImGui.ColorConvertFloat4ToU32(boneCircleSelectedColor);
                    _configurationService.ApplyChange();
                }
            }

            ImGui.Spacing();
            ImGui.TextDisabled("Entity Colors");

            bool standout = _configurationService.Configuration.Posing.ModelTransformStandout;
            FindHere("Make the entity selections standout");
            if(ImBrio.Checkbox("Make the entity selections standout", ref standout))
            {
                _configurationService.Configuration.Posing.ModelTransformStandout = standout;
                _configurationService.ApplyChange();
            }
            using(ImRaii.Disabled(!standout))
            using(ImRaii.PushIndent())
            {
                Vector4 modelTransformCircleStandOut = ImGui.ColorConvertU32ToFloat4(_configurationService.Configuration.Posing.ModelTransformCircleStandOutColor);
                FindHere("Actor Standout Color##model_transform");
                if(ImBrio.ColorEdit4("Actor Standout Color##model_transform", ref modelTransformCircleStandOut, ImGuiColorEditFlags.NoInputs))
                {
                    _configurationService.Configuration.Posing.ModelTransformCircleStandOutColor = ImGui.ColorConvertFloat4ToU32(modelTransformCircleStandOut);
                    _configurationService.ApplyChange();
                }

                Vector4 lightCircleNormalColor = ImGui.ColorConvertU32ToFloat4(_configurationService.Configuration.Posing.LightCircleNormalColor);
                FindHere("Light Standout Color##light");
                if(ImBrio.ColorEdit4("Light Standout Color##light", ref lightCircleNormalColor, ImGuiColorEditFlags.NoInputs))
                {
                    _configurationService.Configuration.Posing.LightCircleNormalColor = ImGui.ColorConvertFloat4ToU32(lightCircleNormalColor);
                    _configurationService.ApplyChange();
                }

                Vector4 worldObjectTypeOverlayColor = ImGui.ColorConvertU32ToFloat4(_configurationService.Configuration.Posing.WorldObjectOverlayColor);
                FindHere("World Object Standout Color##entitytype");
                if(ImBrio.ColorEdit4("World Object Standout Color##entitytype", ref worldObjectTypeOverlayColor, ImGuiColorEditFlags.NoInputs))
                {
                    _configurationService.Configuration.Posing.WorldObjectOverlayColor = ImGui.ColorConvertFloat4ToU32(worldObjectTypeOverlayColor);
                    _configurationService.ApplyChange();
                }
            }

            ImGui.Spacing();
            ImGui.TextDisabled("Skeleton Lines");

            using(ImRaii.PushIndent())
            {
                Vector4 skeletonLineActive = ImGui.ColorConvertU32ToFloat4(_configurationService.Configuration.Posing.SkeletonLineActiveColor);
                FindHere("Active##line");
                if(ImBrio.ColorEdit4("Active##line", ref skeletonLineActive, ImGuiColorEditFlags.NoInputs))
                {
                    _configurationService.Configuration.Posing.SkeletonLineActiveColor = ImGui.ColorConvertFloat4ToU32(skeletonLineActive);
                    _configurationService.ApplyChange();
                }

                Vector4 skeletonLineInactive = ImGui.ColorConvertU32ToFloat4(_configurationService.Configuration.Posing.SkeletonLineInactiveColor);
                FindHere("Inactive##line");
                if(ImBrio.ColorEdit4("Inactive##line", ref skeletonLineInactive, ImGuiColorEditFlags.NoInputs))
                {
                    _configurationService.Configuration.Posing.SkeletonLineInactiveColor = ImGui.ColorConvertFloat4ToU32(skeletonLineInactive);
                    _configurationService.ApplyChange();
                }
            }

            ImGui.Spacing();
            ImGui.TextDisabled("Custom Bone Colors");

            bool usePerCategoryLineColors = _configurationService.Configuration.Posing.UsePerCategoryLineColors;
            FindHere("Color Bone's by Category");
            if(ImBrio.Checkbox("Color Bone's by Category", ref usePerCategoryLineColors))
            {
                _configurationService.Configuration.Posing.UsePerCategoryLineColors = usePerCategoryLineColors;
                _configurationService.ApplyChange();
            }

            if(usePerCategoryLineColors)
            {
                using(ImRaii.PushIndent())
                {
                    var categoryColors = _configurationService.Configuration.Posing.BoneCategoryLineColors;
                    foreach(var category in _posingService.BoneCategories.Categories)
                    {
                        if(category.Type != BoneCategoryTypes.Filter)
                            continue;

                        if(!categoryColors.TryGetValue(category.Id, out var existingColor))
                            existingColor = _configurationService.Configuration.Posing.SkeletonLineActiveColor;

                        Vector4 catColor = ImGui.ColorConvertU32ToFloat4(existingColor);
                        if(ImBrio.ColorEdit4($"{category.Name}##cat_{category.Id}", ref catColor, ImGuiColorEditFlags.NoInputs))
                        {
                            categoryColors[category.Id] = ImGui.ColorConvertFloat4ToU32(catColor);
                            _configurationService.ApplyChange();
                        }
                        ImBrio.AttachToolTip(category.Name);
                    }
                }
            }

            ImBrio.SeparatorText("Bone Offsets");
            DrawBoneOverlayOffsets();
        }
    }

    // Bone Overlay Offsets

    private string _newBoneOffsetName = string.Empty;
    private string _boneOffsetSearch = string.Empty;

    private void DrawBoneOverlayOffsets()
    {
        ImGui.TextDisabled("Offsets a given bone's selection `dot` in the overlay");
    
        bool useOverlayOffset = _configurationService.Configuration.Posing.UseOverlayOffset;
        FindHere("Enable Overlay Offsets");
        if(ImBrio.Checkbox("Enable Overlay Offsets", ref useOverlayOffset))
        {
            _configurationService.Configuration.Posing.UseOverlayOffset = useOverlayOffset;
            _configurationService.ApplyChange();
        }

        ImBrio.VerticalPadding(5);

        using(ImRaii.Disabled(!useOverlayOffset))
        {
            var boneOffsets = _configurationService.Configuration.Posing.BoneOverlayOffsets;

            DrawOffsetTable(boneOffsets);

            ImGui.Spacing();

            DrawOffsetAddRow(boneOffsets);
        }

        ImBrio.VerticalPadding(10);
    }

    private void DrawOffsetTable(IDictionary<string, Vector3> boneOffsets)
    {
        if(boneOffsets.Count == 0)
        {
            ImGui.TextDisabled("No offsets. Add one below.");
            return;
        }

        var flags = ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingFixedFit;
        using var table = ImRaii.Table("##dotoffsets", 3, flags);
        if(!table.Success)
            return;

        ImGui.TableSetupColumn("###bone", ImGuiTableColumnFlags.WidthFixed, 180 * ImGuiHelpers.GlobalScale);
        ImGui.TableSetupColumn("###offset", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("###button", ImGuiTableColumnFlags.WidthFixed, 28 * ImGuiHelpers.GlobalScale);

        string? toRemove = null;
        foreach(var bone in boneOffsets)
        {
            using var id = ImRaii.PushId(bone.Key);

            ImGui.TableNextRow();
            ImGui.TableNextColumn();
         
            ImGui.AlignTextToFramePadding();
     
            bool known = IsKnownBone(bone.Key);
            var friendlyName = Localize.Get($"bones.{bone.Key}", bone.Key);
            if(known)
            {
                ImGui.Text(friendlyName);
                ImBrio.AttachToolTip(friendlyName);
            }
            else
            {
                ImGui.TextDisabled(friendlyName);
                ImBrio.AttachToolTip(friendlyName);
            }

            ImGui.TableNextColumn();
            ImGui.SetNextItemWidth(-1);
            var offset = bone.Value;
            if(ImGui.DragFloat3("##offset", ref offset, 0.0001f, -10f, 10f, "%.4f"))
            {
                boneOffsets[bone.Key] = offset;
                _configurationService.ApplyChange();
            }
            ImBrio.AttachToolTip($"{friendlyName}'s offset");

            ImGui.TableNextColumn();
            if(ImBrio.FontIconButton("###delButton", FontAwesomeIcon.Trash, $"Remove offset for: {friendlyName} ('{bone.Key}')"))
                toRemove = bone.Key;
        }

        if(toRemove is not null)
        {
            boneOffsets.Remove(toRemove);
            _configurationService.ApplyChange();
        }
    }
    private void DrawOffsetAddRow(IDictionary<string, Vector3> boneOffsets)
    {
        ImGui.SetNextItemWidth(150 * ImGuiHelpers.GlobalScale);
        DrawBonePickerCombo(boneOffsets);

        ImGui.SameLine();
        ImGui.SetNextItemWidth(150 * ImGuiHelpers.GlobalScale);
        ImGui.InputTextWithHint("###new_dotoffset", "or type a bone name", ref _newBoneOffsetName, 128);

        ImGui.SameLine();
        var canAdd = !string.IsNullOrWhiteSpace(_newBoneOffsetName) && !boneOffsets.ContainsKey(_newBoneOffsetName.Trim());
        if(ImBrio.FontIconButton("###add_dotoffset", FontAwesomeIcon.Plus, "Add bone dot offset", canAdd))
        {
            boneOffsets[_newBoneOffsetName.Trim()] = Vector3.Zero;
            _configurationService.ApplyChange();
            _newBoneOffsetName = string.Empty;
            _boneOffsetSearch = string.Empty;
        }
    }
    private void DrawBonePickerCombo(IDictionary<string, Vector3> boneOffsets)
    {
        var preview = string.IsNullOrEmpty(_newBoneOffsetName) ? "Pick a bone" : _newBoneOffsetName;
        using var combo = ImRaii.Combo("##bonepicker", preview, ImGuiComboFlags.HeightLargest);
        if(!combo.Success)
            return;

        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("###bonesearch", "Search", ref _boneOffsetSearch, 64);

        ImGui.Separator();

        var allCategories = _posingService.BoneCategories.Categories;
        string? lastCategory = null;
        foreach(var category in allCategories)
        {
            if(category.Type != BoneCategoryTypes.Filter)
                continue;

            var matches = category.Bones.Where(b =>
                _boneOffsetSearch.Length == 0 ||
                b.Contains(_boneOffsetSearch, StringComparison.OrdinalIgnoreCase) ||
                Localize.Get($"bones.{b}", b).Contains(_boneOffsetSearch, StringComparison.OrdinalIgnoreCase));

            bool headerDrawn = false;
            foreach(var b in matches)
            {
                if(!headerDrawn)
                {
                    var parentCategory = allCategories.FirstOrDefault(c =>
                        c.Type == BoneCategoryTypes.Category && c.Bones.Contains(category.Id));

                    if(parentCategory != null && parentCategory.Name != lastCategory)
                    {
                        ImBrio.SeparatorText(parentCategory.Name);
                        lastCategory = parentCategory.Name;
                    }
                    ImGui.TextDisabled($"  {category.Name}");
                    headerDrawn = true;
                }

                using(ImRaii.PushIndent())
                {
                    bool used = boneOffsets.ContainsKey(b);
                    var friendlyName = Localize.Get($"bones.{b}", b);
                    using(ImRaii.Disabled(used))
                    {
                        if(ImGui.Selectable($"{friendlyName}{(used ? "  (added)" : "")}###bone_offset_{b}"))
                            _newBoneOffsetName = b;
                    }
                }
            }
        }
    }

    private bool IsKnownBone(string bone)
    {
        foreach(var category in _posingService.BoneCategories.Categories)
        {
            if(category.Type != BoneCategoryTypes.Filter)
                continue;

            foreach(var prefix in category.Bones)
                if(bone.StartsWith(prefix, StringComparison.Ordinal))
                    return true;
        }
        return false;
    }

    //
    private void DrawPosingGeneralSection()
    {
        var undoStackSize = _configurationService.Configuration.Posing.UndoStackSize;
        FindHere("Undo History");
        if(ImGui.DragInt("Undo History", ref undoStackSize, 1, 0, 100, "%d", ImGuiSliderFlags.AlwaysClamp))
        {
            _configurationService.Configuration.Posing.UndoStackSize = undoStackSize;
            _configurationService.ApplyChange();
        }

        bool swapRotationXandY = _configurationService.Configuration.Posing.SwapRotationXandY;
        FindHere("Swap Rotation X and Y in Transform Editors");
        if(ImBrio.Checkbox("Swap Rotation X and Y in Transform Editors", ref swapRotationXandY))
        {
            _configurationService.Configuration.Posing.SwapRotationXandY = swapRotationXandY;
            _configurationService.ApplyChange();
        }
    }

    // The game's own GPose settings + default camera, kept together and easy to find.
    private void DrawHideToggle(string label, bool value, Action<bool> set)
    {
        FindHere(label);
        if(ImBrio.Checkbox(label, ref value))
        {
            set(value);
            _configurationService.ApplyChange();
        }
    }

    private void DrawGPoseExtrasSection()
    {
        var iface = _configurationService.Configuration.Interface;

        bool hideWorld = iface.HideOverworldInGPose;
        FindHere("Hide people and things in GPose");
        FindParts(hideWorld, "Other players", "NPCs and retainers", "Monsters, pets and chocobos", "Minions, mounts and fashion accessories",
            "Aetherytes, gathering points and other objects", "Leftover weapons and props", "Hide all effects except my actors'");
        if(ImBrio.Checkbox("Hide people and things in GPose", ref hideWorld))
        {
            iface.HideOverworldInGPose = hideWorld;
            _configurationService.ApplyChange();
        }
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("Hides what's out in the world while you're in GPose (along with anything they're holding),\nso only your own actors and props are left. Pick what to hide below.\nEverything comes back when you turn this off or leave GPose.");

        if(hideWorld)
        {
            ImGui.Indent();
            DrawHideToggle("Other players", iface.HidePlayers, v => iface.HidePlayers = v);
            DrawHideToggle("NPCs and retainers", iface.HideNpcs, v => iface.HideNpcs = v);
            DrawHideToggle("Monsters, pets and chocobos", iface.HideMonsters, v => iface.HideMonsters = v);
            DrawHideToggle("Minions, mounts and fashion accessories", iface.HideCompanions, v => iface.HideCompanions = v);
            DrawHideToggle("Aetherytes, gathering points and other objects", iface.HideObjects, v => iface.HideObjects = v);
            DrawHideToggle("Leftover weapons and props", iface.HideStrayModels, v => iface.HideStrayModels = v);
            if(ImGui.IsItemHovered())
                ImGui.SetTooltip("Weapons, emote props and other bits that don't belong to any of your actors.");
            DrawHideToggle("Hide all effects except my actors'", iface.HideAllOtherEffects, v => iface.HideAllOtherEffects = v);
            ImBrio.AttachToolTip("Quick fix for stubborn effects: every effect that isn't clearly from one of your GPose actors is hidden,\neven when BillyBrio can't tell whose it is. The world's own effects (torches, waterfalls, weather sparkles) go too.\nYour actors' effects (within about 4 m of them) and BillyBrio props stay. Needs \"Leftover weapons and props\" on.");
            ImGui.Unindent();
        }

        DrawHideToggle("Mute everyone who isn't in my scene", iface.MuteHiddenPeople, v => iface.MuteHiddenPeople = v);
        ImBrio.AttachToolTip("In GPose, other players, NPCs, monsters and everyone Clear Scene took away make no sound,\nwhether you hide them or not. Your own actors keep theirs.\nThe game's Other PCs volume is 0 meanwhile, and everything comes back when you leave GPose.");

        bool idleCap = _configurationService.Configuration.Interface.IdleFrameCap;
        FindHere("Save power when nothing moves (GPose)");
        FindParts(idleCap, "###idle_cap_fps");
        if(ImBrio.Checkbox("Save power when nothing moves (GPose)", ref idleCap))
        {
            _configurationService.Configuration.Interface.IdleFrameCap = idleCap;
            _configurationService.ApplyChange();
        }
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("When the camera hasn't moved and you haven't touched the mouse or keyboard for a moment,\nthe game draws fewer frames: your PC runs cooler and quieter.\nFull speed again the moment you move anything. Never during screenshots.");
        if(idleCap)
        {
            ImGui.SameLine();
            int capFps = _configurationService.Configuration.Interface.IdleFrameCapFps;
            ImGui.SetNextItemWidth(110 * ImGuiHelpers.GlobalScale);
            FindHere("###idle_cap_fps");
            if(ImBrio.FillSlider("###idle_cap_fps", ref capFps, 10, 60, "%d FPS while still", ImGuiSliderFlags.AlwaysClamp))
            {
                _configurationService.Configuration.Interface.IdleFrameCapFps = capFps;
                _configurationService.ApplyChange();
            }
        }

        bool startIdle = _configurationService.Configuration.Interface.StartGPoseIdle;
        FindHere("Start GPose in your idle stance");
        if(ImBrio.Checkbox("Start GPose in your idle stance", ref startIdle))
        {
            _configurationService.Configuration.Interface.StartGPoseIdle = startIdle;
            _configurationService.ApplyChange();
        }
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("When you enter GPose, your character starts in its normal idle stance instead of carrying over\nwhatever emote or animation you were doing in the game. (Mounts and instruments are left alone.)");

        bool fullRes = _configurationService.Configuration.Interface.FullResolutionInGPose;
        FindHere("Full resolution while in GPose (lines up ReShade's depth)");
        if(ImBrio.Checkbox("Full resolution while in GPose (lines up ReShade's depth)", ref fullRes))
        {
            _configurationService.Configuration.Interface.FullResolutionInGPose = fullRes;
            if(fullRes)
                _configurationService.Configuration.Interface.PosingQualityEnabled = false; // the opposite setting
            _configurationService.ApplyChange();
            global::Brio.Game.Core.PosingQualityService.Instance?.SettingChanged();
        }
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("Sets the game's 3D Resolution Scaling to 100 and turns off its dynamic resolution while you're in GPose.\nTurn this on if ReShade's ambient occlusion, haze or depth of field doesn't line up with your character:\nthat happens when the game draws the scene smaller than your screen.\nYour own settings come back when you leave GPose. It can cost some fps.");

        bool hideWindows = _configurationService.Configuration.Interface.HideGameWindowsInGPose;
        FindHere("Hide the game's windows in GPose");
        FindParts(hideWindows, "Keep the chat");
        if(ImBrio.Checkbox("Hide the game's windows in GPose", ref hideWindows))
        {
            _configurationService.Configuration.Interface.HideGameWindowsInGPose = hideWindows;
            _configurationService.ApplyChange();
        }
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("Hides Group Pose Settings, the GPose tips panel, the chat and the rest of the game's UI\nwhile you're in GPose, so only BillyBrio's windows are on screen (other plugins stay too).\nThe End Group Pose window always stays, so you can always leave GPose.\nHidden windows can't be clicked. They come back when you turn this off or leave GPose.");

        if(hideWindows)
        {
            ImGui.Indent();
            bool keepChat = _configurationService.Configuration.Interface.KeepChatWhenHidingGameWindows;
            FindHere("Keep the chat");
            if(ImBrio.Checkbox("Keep the chat", ref keepChat))
            {
                _configurationService.Configuration.Interface.KeepChatWhenHidingGameWindows = keepChat;
                _configurationService.ApplyChange();
            }
            ImGui.Unindent();
        }


        bool blurOff = _configurationService.Configuration.Interface.VanillaBlurStartsOff;
        FindHere("Start GPose with the game's depth of field off");
        if(ImBrio.Checkbox("Start GPose with the game's depth of field off", ref blurOff))
        {
            _configurationService.Configuration.Interface.VanillaBlurStartsOff = blurOff;
            _configurationService.ApplyChange();
            if(global::Brio.Game.GPose.VanillaBlurService.Instance is { } blur)
                blur.On = !blurOff;
        }
        ImBrio.AttachToolTip("The game's own blur is off every time you open GPose. You can still switch it on in the game's GPose settings\n(if it doesn't come on, press it once more: its box may have stayed ticked).\nBillyBrio's own depth of field is with each camera.");

        bool saveVanilla = _configurationService.Configuration.Interface.SaveVanillaGPoseSettings;
        FindHere("Save the game's own GPose settings with scenes");
        if(ImBrio.Checkbox("Save the game's own GPose settings with scenes", ref saveVanilla))
        {
            _configurationService.Configuration.Interface.SaveVanillaGPoseSettings = saveVanilla;
            _configurationService.ApplyChange();
        }
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("Saves depth of field, the light colors/types and other sliders from the game's GPose menu,\nand puts them back when the scene loads (same game version only).\nFilters, frames and stamps aren't included yet.");

        using(ImRaii.Disabled(!global::Brio.Game.GPose.VanillaGPoseSettings.HasDefaults))
        {
            FindHere("Reset the game's GPose settings to default");
            if(ImGui.Button("Reset the game's GPose settings to default"))
                global::Brio.Game.GPose.VanillaGPoseSettings.ResetToDefaults();
        }
        if(ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("Puts depth of field, the light colors/types and the other saved sliders back\nto how they were when you entered GPose (the game's defaults).");

        bool defaultIsFreeCam = _configurationService.Configuration.Interface.DefaultCameraStartsAsFreeCamera;
        FindHere("Default camera starts as a Free Camera");
        if(ImBrio.Checkbox("Default camera starts as a Free Camera", ref defaultIsFreeCam))
        {
            _configurationService.Configuration.Interface.DefaultCameraStartsAsFreeCamera = defaultIsFreeCam;
            _configurationService.ApplyChange();
        }
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("When you enter GPose or clear the scene, the default camera is a free camera.\nYou can still switch any camera between Brio and Free in its camera editor.");

        DrawMoreGPoseOptions();
    }

    // (These were folded away under Transform Slider Speed, where the search couldn't show them either.)
    private void DrawMoreGPoseOptions()
    {
        bool cleanUp = _configurationService.Configuration.Interface.CleanUpAfterGPose;
        FindHere("Clean up after GPose");
        if(ImBrio.Checkbox("Clean up after GPose", ref cleanUp))
        {
            _configurationService.Configuration.Interface.CleanUpAfterGPose = cleanUp;
            _configurationService.ApplyChange();
        }
        ImBrio.AttachToolTip("A few seconds after you leave GPose or destroy actors, BillyBrio removes leftover\ntemporary Penumbra collections and MCDF temp files, and frees the memory it was holding.\n(It can't make the game drop textures it has cached: a zone change or restart does that.)");
        ImGui.SameLine();
        FindHere("Clean up now###cleanup_now");
        if(ImGui.Button("Clean up now###cleanup_now"))
            _ = global::Brio.Game.Core.CleanupService.Instance?.RunAsync(full: global::Brio.MCDF.Game.Services.MCDFService.Instance?.IsApplyingMCDF != true);

        bool inFront = _configurationService.Configuration.Interface.SpawnInFrontOfCamera;
        FindHere("Spawn in front of the camera");
        if(ImBrio.Checkbox("Spawn in front of the camera", ref inFront))
        {
            _configurationService.Configuration.Interface.SpawnInFrontOfCamera = inFront;
            _configurationService.ApplyChange();
        }
        ImBrio.AttachToolTip("New actors, clones, objects, furniture and effects appear about 3 m in front of the camera,\non the floor and facing it. Off: they appear where the person they're copied from is standing.");

        bool nearbyMcdf = _configurationService.Configuration.Interface.SaveNearbyPlayerMcdfs;
        FindHere("Automatically save GPose MCDFs");
        if(ImBrio.Checkbox("Automatically save GPose MCDFs", ref nearbyMcdf))
        {
            _configurationService.Configuration.Interface.SaveNearbyPlayerMcdfs = nearbyMcdf;
            _configurationService.ApplyChange();
        }
        ImBrio.AttachToolTip("Save modded player actors, Nearby Player copies and Yoink copies in the background.\nProjects and autosaves use these files to restore their looks. Keep the files with your projects.\nEach MCDF can take hundreds of MB. Turning this off keeps existing files.");

        FindHere("###mcdf_save_folder");
        ImGui.TextUnformatted("MCDF save folder");
        ImBrio.AttachToolTip("Manual saves from /bb and right-click Save MCDF go here. Automatic snapshots stay with autosaves and projects.\nLeave empty for Documents\\BillyBrio\\Saved MCDFs.");
        var mcdfFolder = _configurationService.Configuration.Interface.McdfSaveFolder ?? string.Empty;
        ImGui.SetNextItemWidth(-120 * ImGuiHelpers.GlobalScale);
        if(ImGui.InputTextWithHint("###mcdf_save_folder", global::Brio.Config.InterfaceConfiguration.ResolveMcdfSaveFolder(), ref mcdfFolder, 500))
        {
            _configurationService.Configuration.Interface.McdfSaveFolder = mcdfFolder.Trim();
            _configurationService.ApplyChange();
        }
        ImGui.SameLine();
        FindHere("Browse###mcdf_browse_folder");
        if(ImGui.Button("Browse###mcdf_browse_folder"))
        {
            var start = global::Brio.Config.InterfaceConfiguration.ResolveMcdfSaveFolder();
            global::Brio.UI.UIManager.Instance.FileDialogManager.OpenFolderDialog(
                "MCDF save folder",
                (success, path) =>
                {
                    if(success && !string.IsNullOrEmpty(path))
                    {
                        _configurationService.Configuration.Interface.McdfSaveFolder = path;
                        _configurationService.ApplyChange();
                    }
                },
                start,
                true);
        }
        FindHere("Open MCDF folder###nearby_mcdf_folder");
        if(ImGui.Button("Open MCDF folder###nearby_mcdf_folder"))
        {
            try
            {
                var folder = global::Brio.Config.InterfaceConfiguration.ResolveMcdfSaveFolder();
                System.IO.Directory.CreateDirectory(folder);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = folder, UseShellExecute = true });
            }
            catch(System.Exception ex)
            {
                Brio.Log.Warning(ex, "Couldn't open the MCDF save folder.");
            }
        }

        bool hoverNames = _configurationService.Configuration.Interface.HoverNames;
        FindHere("Show names when I hover people (GPose)");
        if(ImBrio.Checkbox("Show names when I hover people (GPose)", ref hoverNames))
        {
            _configurationService.Configuration.Interface.HoverNames = hoverNames;
            _configurationService.ApplyChange();
        }
        ImBrio.AttachToolTip("In GPose, point at another player and their name (and world) shows next to your mouse.\nHandy in a crowd before spawning a copy of someone. Only shows names: it doesn't catch clicks.\nAlso in the Nearby Player list, and /brio names turns it on and off.");

        bool scrollSpeed = _configurationService.Configuration.Interface.ScrollChangesCameraSpeed;
        FindHere("Mouse wheel changes free camera speed");
        FindParts(scrollSpeed, "Speed change per scroll");
        if(ImBrio.Checkbox("Mouse wheel changes free camera speed", ref scrollSpeed))
        {
            _configurationService.Configuration.Interface.ScrollChangesCameraSpeed = scrollSpeed;
            _configurationService.ApplyChange();
        }
        ImBrio.AttachToolTip("While you're using a free camera, scroll up to move faster and down to move slower.\nScrolling over a window still scrolls the window.");

        bool steady = _configurationService.Configuration.Interface.SteadyCameraSpeed;
        FindHere("Steady camera speed at any FPS");
        if(ImBrio.Checkbox("Steady camera speed at any FPS", ref steady))
        {
            _configurationService.Configuration.Interface.SteadyCameraSpeed = steady;
            _configurationService.ApplyChange();
        }
        ImBrio.AttachToolTip("On: the free camera covers the same distance per second at any frame rate\n(at a low frame rate each frame then moves further, which can look choppier).\nOff (default): Brio's original small step every frame: slower at a low frame rate, but smoother.");

        if(scrollSpeed)
        {
            float step = _configurationService.Configuration.Interface.ScrollCameraSpeedStep;
            const string stepLabel = "Speed change per scroll";
            FindHere(stepLabel);
            ImGui.SetNextItemWidth(-ImGui.CalcTextSize(stepLabel).X - 15);
            if(ImBrio.FillSlider(stepLabel, ref step, 1f, 50f, "%.0f%%", ImGuiSliderFlags.AlwaysClamp))
            {
                _configurationService.Configuration.Interface.ScrollCameraSpeedStep = step;
                _configurationService.ApplyChange();
            }
            ImBrio.AttachToolTip("How much each scroll notch speeds up or slows down the free camera.\nLower = finer control, higher = gets fast quicker. Default 15%.");
        }
    }

    private void DrawOffsetSection()
    {
        var defaultTransformMovementSpeed = _configurationService.Configuration.Interface.DefaultTransformMovementSpeed;
        const string label1 = "Transform Movement Speed";
        FindHere(label1);
        ImGui.SetNextItemWidth(-ImGui.CalcTextSize(label1).X - 15);
        if(ImGui.DragFloat(label1, ref defaultTransformMovementSpeed, 0.001f, 0.001f, 10f, "%.3f", ImGuiSliderFlags.AlwaysClamp))
        {
            _configurationService.Configuration.Interface.DefaultTransformMovementSpeed = defaultTransformMovementSpeed;
            _configurationService.ApplyChange();
        }

        var defaultBoneTransformMovementSpeed = _configurationService.Configuration.Interface.DefaultBoneTransformMovementSpeed;
        const string label2 = "Bone Transform Movement Speed";
        FindHere(label2);
        ImGui.SetNextItemWidth(-ImGui.CalcTextSize(label2).X - 15);
        if(ImGui.DragFloat(label2, ref defaultBoneTransformMovementSpeed, 0.001f, 0.001f, 10f, "%.3f", ImGuiSliderFlags.AlwaysClamp))
        {
            _configurationService.Configuration.Interface.DefaultBoneTransformMovementSpeed = defaultBoneTransformMovementSpeed;
            _configurationService.ApplyChange();
        }

        var defaultFreeCamMovementSpeed = _configurationService.Configuration.Interface.DefaultFreeCameraMovementSpeed;
        const string label3 = "Free Camera Movement Speed";
        FindHere(label3);
        ImGui.SetNextItemWidth(-ImGui.CalcTextSize(label3).X - 15);
        if(ImGui.DragFloat(label3, ref defaultFreeCamMovementSpeed, 0.001f, 0.005f, 0.3f, "%.3f", ImGuiSliderFlags.AlwaysClamp))
        {
            _configurationService.Configuration.Interface.DefaultFreeCameraMovementSpeed = defaultFreeCamMovementSpeed;
            _configurationService.ApplyChange();
        }

        var defaultFreeCamMouseSensitivity = _configurationService.Configuration.Interface.DefaultFreeCameraMouseSensitivity;
        const string label4 = "Free Camera Mouse Sensitivity";
        FindHere(label4);
        ImGui.SetNextItemWidth(-ImGui.CalcTextSize(label4).X - 15);
        if(ImGui.DragFloat(label4, ref defaultFreeCamMouseSensitivity, 0.001f, 0.001f, 0.2f, "%.3f", ImGuiSliderFlags.AlwaysClamp))
        {
            _configurationService.Configuration.Interface.DefaultFreeCameraMouseSensitivity = defaultFreeCamMouseSensitivity;
            _configurationService.ApplyChange();
        }
    }

    bool resetSettings = false;
    private void DrawAdvancedTab()
    {
        ImBrio.SeparatorText("Support");

        FindHere("Copy Support Info to Clipboard");
        if(ImGui.Button("Copy Support Info to Clipboard"))
        {
            ImGui.SetClipboardText(Brio.GetDebugInfo());
        }

        ImGui.SameLine();

        FindHere("Copy Log to Clipboard");
        if(ImGui.Button("Copy Log to Clipboard"))
        {
            var base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(Brio.GetDebugInfo())));
            Brio.Log.Warning("BRIOSUPPORT:" + base64);

            var logPath = Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "XIVLauncher", "dalamud.log");

            try
            {
                using var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var sr = new StreamReader(fs, Encoding.UTF8);
                ImGui.SetClipboardText(sr.ReadToEnd());
            }
            catch(Exception ex)
            {
                Brio.Log.Warning(ex, "Couldn't read the log.");
                Brio.NotifyError("The log couldn't be read.");
            }
        }

        ImBrio.SeparatorText("Speed");

        double total = Core.SpeedMeter.TotalMs;
        float fps = ImGui.GetIO().Framerate;
        ImGui.TextUnformatted($"BillyBrio's own work: {total:0.00} ms per frame ({total * fps / 10.0:0.0}% of the frame)");
        for(int i = 0; i < Core.SpeedMeter.Names.Length; i++)
            ImGui.TextDisabled($"{Core.SpeedMeter.Names[i]}: {Core.SpeedMeter.Ms((Core.SpeedMeter.Part)i):0.000} ms");
        ImGui.TextWrapped("This is processor time. Blur, BillyBloom and PixieDot use the graphics card instead.");

        ImBrio.SeparatorText("Advanced");

        FindHeader("Scene Manager");
        if(ImGui.CollapsingHeader("Scene Manager"))
        {
            DrawOpenBrioSetting();
            DrawHideSettings();
        }

        DrawNPCAppearanceHack();

        DrawEnvironmentSection();

        FindHeader("Settings");
        if(ImGui.CollapsingHeader("Settings", ImGuiTreeNodeFlags.DefaultOpen))
        {
            FindHere("Enable [ Reset Settings to Default ] Button");
            ImBrio.Checkbox("Enable [ Reset Settings to Default ] Button", ref resetSettings);

            using(ImRaii.Disabled(!resetSettings))
            {
                FindHere("Reset Settings to Default");
                if(ImGui.Button("Reset Settings to Default", new(170 * ImGuiHelpers.GlobalScale, 0)))
                {
                    _configurationService.Reset();
                    resetSettings = false;
                }
            }
        }
    }

    private void DrawEnvironmentSection()
    {
        FindHeader("Environment");
        if(ImGui.CollapsingHeader("Environment"))
        {
            var resetTimeOnGPoseExit = _configurationService.Configuration.Environment.ResetTimeOnGPoseExit;
            FindHere("Reset Time on GPose Exit");
            if(ImBrio.Checkbox("Reset Time on GPose Exit", ref resetTimeOnGPoseExit))
            {
                _configurationService.Configuration.Environment.ResetTimeOnGPoseExit = resetTimeOnGPoseExit;
                _configurationService.ApplyChange();
            }

            var resetWeatherOnGPoseExit = _configurationService.Configuration.Environment.ResetWeatherOnGPoseExit;
            FindHere("Reset Weather on GPose Exit");
            if(ImBrio.Checkbox("Reset Weather on GPose Exit", ref resetWeatherOnGPoseExit))
            {
                _configurationService.Configuration.Environment.ResetWeatherOnGPoseExit = resetWeatherOnGPoseExit;
                _configurationService.ApplyChange();
            }

            var resetWaterOnGPoseExit = _configurationService.Configuration.Environment.ResetWaterOnGPoseExit;
            FindHere("Reset Water on GPose Exit");
            if(ImBrio.Checkbox("Reset Water on GPose Exit", ref resetWaterOnGPoseExit))
            {
                _configurationService.Configuration.Environment.ResetWaterOnGPoseExit = resetWaterOnGPoseExit;
                _configurationService.ApplyChange();
            }

            var resetAdvancedOnGPoseExit = _configurationService.Configuration.Environment.ResetAdvancedOnGPoseExit;
            FindHere("Reset Advanced Environment on GPose Exit");
            if(ImBrio.Checkbox("Reset Advanced Environment on GPose Exit", ref resetAdvancedOnGPoseExit))
            {
                _configurationService.Configuration.Environment.ResetAdvancedOnGPoseExit = resetAdvancedOnGPoseExit;
                _configurationService.ApplyChange();
            }
        }
    }

    private void DrawLibraryTab()
    {
        FindHere("Library folders");
        DrawLibrarySection();
    }

    private void DrawLibrarySection()
    {
        LibrarySourcesEditor.Draw(null, _configurationService, _configurationService.Configuration.Library, _libraryPadding);
    }

    private void DrawKeysTab()
    {
        ImBrio.SeparatorText("Options");

        bool enableKeybinds = _configurationService.Configuration.InputManager.Enable;
        FindHere("Enable keyboard shortcuts");
        if(ImBrio.Checkbox("Enable keyboard shortcuts", ref enableKeybinds))
        {
            _configurationService.Configuration.InputManager.Enable = enableKeybinds;
            _configurationService.ApplyChange();
        }

        bool enableKeyHandlingOnKeyMod = _configurationService.Configuration.InputManager.EnableKeyHandlingOnKeyMod;
        FindHere("Consume [SPACE], [Shift], [Ctrl] & [Alt] when moving a FreeCam");
        if(ImBrio.Checkbox("Consume [SPACE], [Shift], [Ctrl] & [Alt] when moving a FreeCam", ref enableKeyHandlingOnKeyMod))
        {
            _configurationService.Configuration.InputManager.EnableKeyHandlingOnKeyMod = enableKeyHandlingOnKeyMod;
            _configurationService.ApplyChange();
        }

        bool handlingAllOnKeys = _configurationService.Configuration.InputManager.EnableConsumeAllInput;
        FindHere("Consume all game input when in G-Pose");
        if(ImBrio.Checkbox("Consume all game input when in G-Pose", ref handlingAllOnKeys))
        {
            _configurationService.Configuration.InputManager.EnableConsumeAllInput = handlingAllOnKeys;
            _configurationService.ApplyChange();
        }

        bool showPrompts = _configurationService.Configuration.InputManager.ShowPromptsInGPose;
        FindHere("Show prompts in GPose");
        if(ImBrio.Checkbox("Show prompts in GPose", ref showPrompts))
        {
            _configurationService.Configuration.InputManager.ShowPromptsInGPose = showPrompts;
            _configurationService.ApplyChange();
        }

        ImBrio.SeparatorText("Key Bindings");

        FindHeader("Free Camera");
        if(ImGui.CollapsingHeader("Free Camera"))
        {
            DrawKeyBind(InputAction.FreeCamera_Forward);
            DrawKeyBind(InputAction.FreeCamera_Backward);
            DrawKeyBind(InputAction.FreeCamera_Left);
            DrawKeyBind(InputAction.FreeCamera_Right);
            DrawKeyBind(InputAction.FreeCamera_Up);
            DrawKeyBind(InputAction.FreeCamera_UpAlt);
            DrawKeyBind(InputAction.FreeCamera_Down);
            DrawKeyBind(InputAction.FreeCamera_DownAlt);
            DrawKeyBind(InputAction.FreeCamera_IncreaseCamMovement);
            DrawKeyBind(InputAction.FreeCamera_DecreaseCamMovement);
        }

        using(ImRaii.Disabled(!enableKeybinds))
        {
            FindHeader("Interface");
            if(ImGui.CollapsingHeader("Interface"))
            {
                DrawKeyBind(InputAction.Interface_ToggleBrioWindow);
                DrawKeyBind(InputAction.Posing_Undo);
                DrawKeyBind(InputAction.Posing_Redo);
                DrawKeyBind(InputAction.Interface_IncrementSmallModifier);
            }

            FindHeader("XAT Cutscene");
            if(ImGui.CollapsingHeader("XAT Cutscene"))
            {
                DrawKeyBind(InputAction.Interface_StopCutscene);
                DrawKeyBind(InputAction.Interface_StartAllActorsAnimations);
                DrawKeyBind(InputAction.Interface_StopAllActorsAnimations);
            }

            FindHeader("Posing");
            if(ImGui.CollapsingHeader("Posing"))
            {
                DrawKeyBind(InputAction.Posing_ToggleOverlay);
                DrawKeyBind(InputAction.Posing_HideOverlay);
                DrawKeyBind(InputAction.Posing_Freeze);
                DrawKeyBind(InputAction.Posing_DisableGizmo);
                DrawKeyBind(InputAction.Posing_DisableSkeleton);
                DrawKeyBind(InputAction.Posing_ToggleLink);
                DrawKeyBind(InputAction.Posing_Translate);
                DrawKeyBind(InputAction.Posing_Rotate);
                DrawKeyBind(InputAction.Posing_Scale);
                DrawKeyBind(InputAction.Posing_Universal);
                DrawKeyBind(InputAction.Posing_ToggleWorld);
            }

            FindHeader("BillyBrio");
            if(ImGui.CollapsingHeader("BillyBrio"))
            {
                DrawKeyBind(InputAction.BillyBrio_GrabTool);
                DrawKeyBind(InputAction.BillyBrio_PauseAll);
                DrawKeyBind(InputAction.BillyBrio_StopTime);
                DrawKeyBind(InputAction.BillyBrio_Screenshot);
                DrawKeyBind(InputAction.BillyBrio_SnapToGround);
                DrawKeyBind(InputAction.BillyBrio_FlyTo);
                DrawKeyBind(InputAction.BillyBrio_PauseParticles);
                DrawKeyBind(InputAction.BillyBrio_RecordClip);
                for(int i = 0; i < 5; i++)
                    DrawKeyBind(InputAction.BillyBrio_Camera1 + i);
            }
        }

        ImBrio.SeparatorText("Advanced");

        FindHeader("Advanced");
        if(ImGui.CollapsingHeader("Advanced"))
        {
            bool flipKeybindsPastNinety = _configurationService.Configuration.InputManager.FlipKeyBindsPastNinety;
            FindHere("Flip Free Camera Keybinds Past -90/90 Degrees");
            if(ImBrio.Checkbox("Flip Free Camera Keybinds Past -90/90 Degrees", ref flipKeybindsPastNinety))
            {
                _configurationService.Configuration.InputManager.FlipKeyBindsPastNinety = flipKeybindsPastNinety;
                _configurationService.ApplyChange();
            }
        }
    }

    private static string KeyName(InputAction keyAction)
        => keyAction switch
        {
            InputAction.BillyBrio_GrabTool => "Grab tool on/off",
            InputAction.BillyBrio_PauseAll => "Pause / play all actors",
            InputAction.BillyBrio_StopTime => "Stop time / let it go on",
            InputAction.BillyBrio_Screenshot => "Take screenshot (transparent or normal, as picked)",
            InputAction.BillyBrio_SnapToGround => "Snap selection to the ground",
            InputAction.BillyBrio_FlyTo => "Fly to what's selected",
            InputAction.BillyBrio_PauseParticles => "Pause / play PixieDot",
            InputAction.BillyBrio_RecordClip => "Start / stop recording a clip",
            >= InputAction.BillyBrio_Camera1 and <= InputAction.BillyBrio_Camera5 => $"Jump to camera {(int)(keyAction - InputAction.BillyBrio_Camera1) + 1} (in the order of the list)",
            _ => Localize.Get($"keys.{keyAction}") ?? keyAction.ToString(),
        };

    private void DrawKeyBind(InputAction keyAction)
    {
        string evtText = KeyName(keyAction);
        FindHere(evtText);

        if(KeybindEditor.KeySelector(evtText, keyAction, _configurationService.Configuration.InputManager))
        {
            _configurationService.ApplyChange();
            _configurationService.Save();
        }
    }
}

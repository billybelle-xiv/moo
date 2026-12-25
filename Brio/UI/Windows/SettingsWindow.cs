using Brio.Config;
using Brio.Game.Posing;
using Brio.Input;
using Brio.IPC;
using Brio.Resources;
using Brio.UI.Controls.Core;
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

                ImGui.SetNextItemWidth(240);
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
        ImGui.SetNextWindowPos(new Vector2((ImGui.GetIO().DisplaySize.X - Size!.Value.X) / 2, (ImGui.GetIO().DisplaySize.Y - Size!.Value.Y) / 2), ImGuiCond.Appearing);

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
        IsOpen = true;
        BringToFront();
    }

    int selected;
    public override void Draw()
    {
        ImBrio.BlurWindow();

        using(ImRaii.PushId("brio_settings"))
        {
            if(_isModal)
            {
                DrawLibrarySection();

                if(ImBrio.Button("Close", FontAwesomeIcon.Times, new Vector2(100, 0)))
                {
                    IsOpen = false;
                }
            }
            else
            {
                ImBrio.ButtonSelectorStrip("settings_filters_selector", new Vector2(ImBrio.GetRemainingWidth(), ImBrio.GetLineHeight()), ref selected, ["Look", "General", "Posing", "Library", "Auto-Save", "Input", "Advanced"]);

                using(var child = ImRaii.Child("###settingsPane"))
                {
                    if(child.Success)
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
        if(ImBrio.FillSlider("###look_opacity", ref opacity, 35f, 100f, "Solid %.0f%%"))
            appearance.WindowOpacity = Math.Clamp(opacity / 100f, 0.35f, 1f);
        if(ImGui.IsItemDeactivatedAfterEdit())
            _configurationService.ApplyChange();
        ImBrio.AttachToolTip("How solid the windows are. Lower lets more of the game show through.");

        bool blur = appearance.EnableBlur;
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

        if(ImGui.CollapsingHeader("Library", ImGuiTreeNodeFlags.DefaultOpen))
        {
            bool useLibraryWhenImporting = _configurationService.Configuration.UseLibraryWhenImporting;
            const string label1 = "Use the Library when importing a file";
            ImGui.SetNextItemWidth(-ImGui.CalcTextSize(label1).X - 15);
            if(ImBrio.Checkbox(label1, ref useLibraryWhenImporting))
            {
                _configurationService.Configuration.UseLibraryWhenImporting = useLibraryWhenImporting;
                _configurationService.ApplyChange();
            }

            bool returnToLastLocation = _configurationService.Configuration.Library.ReturnLibraryToLastLocation;
            const string label2 = "Open Library to the last Location I was previously";
            ImGui.SetNextItemWidth(-ImGui.CalcTextSize(label2).X - 15);
            if(ImBrio.Checkbox(label2, ref returnToLastLocation))
            {
                _configurationService.Configuration.Library.ReturnLibraryToLastLocation = returnToLastLocation;
                _configurationService.ApplyChange();
            }

            bool useFilenameAsActorName = _configurationService.Configuration.Library.UseFilenameAsActorName;
            const string label3 = "Use the Character Filename as the Actor Name";
            ImGui.SetNextItemWidth(-ImGui.CalcTextSize(label3).X - 15);
            if(ImBrio.Checkbox(label3, ref useFilenameAsActorName))
            {
                _configurationService.Configuration.Library.UseFilenameAsActorName = useFilenameAsActorName;
                _configurationService.ApplyChange();
            }
        }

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
        if(ImBrio.Checkbox("Show in GPose", ref showInGPose))
        {
            _configurationService.Configuration.Interface.ShowInGPose = showInGPose;
            _configurationService.ApplyChange();
        }

        bool showInCutscene = _configurationService.Configuration.Interface.ShowInCutscene;
        if(ImBrio.Checkbox("Show in Cutscenes", ref showInCutscene))
        {
            _configurationService.Configuration.Interface.ShowInCutscene = showInCutscene;
            _configurationService.ApplyChange();
        }

        bool showWhenUIHidden = _configurationService.Configuration.Interface.ShowWhenUIHidden;
        if(ImBrio.Checkbox("Show when UI Hidden", ref showWhenUIHidden))
        {
            _configurationService.Configuration.Interface.ShowWhenUIHidden = showWhenUIHidden;
            _configurationService.ApplyChange();
        }
    }

    private void DrawGeneralSettings()
    {
        bool censorActorNames = _configurationService.Configuration.Interface.CensorActorNames;
        if(ImBrio.Checkbox("Censor Actor Names Across Brio", ref censorActorNames))
        {
            _configurationService.Configuration.Interface.CensorActorNames = censorActorNames;
            _configurationService.ApplyChange();
        }

        bool hideNames = _configurationService.Configuration.Posing.HideNameOnGPoseSettingsWindow;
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
        if(ImBrio.Checkbox("Auto-Save Enabled", ref enabled))
        {
            _configurationService.Configuration.AutoSave.AutoSaveSystemEnabled = enabled;
            _configurationService.ApplyChange();
        }

        using(ImRaii.Disabled(!enabled))
        {
            var individual = _configurationService.Configuration.AutoSave.AutoSaveIndividualPoses;
            if(ImBrio.Checkbox("Save Individual Poses", ref individual))
            {
                _configurationService.Configuration.AutoSave.AutoSaveIndividualPoses = individual;
                _configurationService.ApplyChange();
            }

            var autoGPoseClear = _configurationService.Configuration.AutoSave.CleanAutoSaveOnLeavingGpose;
            if(ImBrio.Checkbox("Clean AutoSaves When Leaving GPose", ref autoGPoseClear))
            {
                _configurationService.Configuration.AutoSave.CleanAutoSaveOnLeavingGpose = autoGPoseClear;
                _configurationService.ApplyChange();
            }

            var saveInterval = _configurationService.Configuration.AutoSave.AutoSaveInterval;
            if(ImBrio.FillSlider("Auto-Save Interval", ref saveInterval, 15, 500, "%d seconds"))
            {
                _configurationService.Configuration.AutoSave.AutoSaveInterval = saveInterval;
                _configurationService.ApplyChange();
            }

            var maxSaves = _configurationService.Configuration.AutoSave.MaxAutoSaves;
            if(ImBrio.FillSlider("Max Auto-Saves", ref maxSaves, 3, 80))
            {
                _configurationService.Configuration.AutoSave.MaxAutoSaves = maxSaves;
                _configurationService.ApplyChange();
            }
        }
    }

    private void DrawBrioIPC()
    {
        if(ImGui.CollapsingHeader("Brio API & IPC"))
        {
            bool enableBrioIpc = _configurationService.Configuration.IPC.EnableBrioIPC;
            if(ImBrio.Checkbox("Enable Brio IPC", ref enableBrioIpc))
            {
                _configurationService.Configuration.IPC.EnableBrioIPC = enableBrioIpc;
                _configurationService.ApplyChange();
            }
            ImGui.Text($"Brio IPC Status: {(enableBrioIpc ? "Active" : "Inactive")}");

            bool enableWebApi = _configurationService.Configuration.IPC.AllowWebAPI;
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
        if(ImGui.CollapsingHeader("Appearance", ImGuiTreeNodeFlags.DefaultOpen))
        {
            bool enableBrioColor = _configurationService.Configuration.Appearance.EnableBrioColor;
            if(ImBrio.Checkbox("Enable Brio Color", ref enableBrioColor))
            {
                _configurationService.Configuration.Appearance.EnableBrioColor = enableBrioColor;
                _configurationService.ApplyChange();
            }

            bool enableBrioScale = _configurationService.Configuration.Appearance.EnableBrioScale;
            if(ImBrio.Checkbox("Enable Brio Scale", ref enableBrioScale))
            {
                _configurationService.Configuration.Appearance.EnableBrioScale = enableBrioScale;
                _configurationService.ApplyChange();
            }

            var allowNPCHackBehavior = _configurationService.Configuration.Appearance.ApplyNPCHack;
            const string label = "Allow NPC Appearance on Players";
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
        if(ImGui.CollapsingHeader("GPose", ImGuiTreeNodeFlags.DefaultOpen))
        {
            bool enableMouseHook = _configurationService.Configuration.Posing.DisableGPoseMouseSelect;
            if(ImBrio.Checkbox("Disable GPose Mouse Select", ref enableMouseHook))
            {
                _configurationService.Configuration.Posing.DisableGPoseMouseSelect = enableMouseHook;
                _configurationService.ApplyChange();
            }

            bool enableBrioTargetChange = _configurationService.Configuration.Posing.BrioTargetChangesWithGPose;
            if(ImBrio.Checkbox("Brio Target Changes with GPose Target", ref enableBrioTargetChange))
            {
                _configurationService.Configuration.Posing.BrioTargetChangesWithGPose = enableBrioTargetChange;
                _configurationService.ApplyChange();
            }

            bool enableGPoseTargetChange = _configurationService.Configuration.Posing.GPoseTargetChangesWithBrio;
            if(ImBrio.Checkbox("GPose Target Changes with Brio Target", ref enableGPoseTargetChange))
            {
                _configurationService.Configuration.Posing.GPoseTargetChangesWithBrio = enableGPoseTargetChange;
                _configurationService.ApplyChange();
            }

            bool autoSelectLight = _configurationService.Configuration.Posing.AutoSelectLightWhenClickingOnALight;
            if(ImBrio.Checkbox("Select Light in Light Window when Clicking a Light Entity", ref autoSelectLight))
            {
                _configurationService.Configuration.Posing.AutoSelectLightWhenClickingOnALight = autoSelectLight;
                _configurationService.ApplyChange();
            }

            bool ifLightWindowOpenDontUseSceneManager = _configurationService.Configuration.Posing.IfLightWindowisOpenDontUseSceneManager;
            if(ImBrio.Checkbox("If Light Window is Open, Don't Show Light Widget in the Scene Manager", ref ifLightWindowOpenDontUseSceneManager))
            {
                _configurationService.Configuration.Posing.IfLightWindowisOpenDontUseSceneManager = ifLightWindowOpenDontUseSceneManager;
                _configurationService.ApplyChange();
            }
        }
    }

    private void DrawOverlaySection()
    {
        if(ImGui.CollapsingHeader("Overlay", ImGuiTreeNodeFlags.DefaultOpen))
        {
            bool defaultsOn = _configurationService.Configuration.Posing.OverlayDefaultsOn;
            if(ImBrio.Checkbox("Overlay Defaults On", ref defaultsOn))
            {
                _configurationService.Configuration.Posing.OverlayDefaultsOn = defaultsOn;
                _configurationService.ApplyChange();
            }

            ImBrio.SeparatorText("Gizmo");

            bool enableAdvanedGizmo = _configurationService.Configuration.Posing.IsAdvancedGizmoEnabled;
            if(ImBrio.Checkbox("Enable Advanced Gizmo by Default", ref enableAdvanedGizmo))
            {
                _configurationService.Configuration.Posing.IsAdvancedGizmoEnabled = enableAdvanedGizmo;
                _configurationService.ApplyChange();
            }

            bool allowGizmoAxisFlip = _configurationService.Configuration.Posing.AllowGizmoAxisFlip;
            if(ImBrio.Checkbox("Allow Gizmo Axis Flip", ref allowGizmoAxisFlip))
            {
                _configurationService.Configuration.Posing.AllowGizmoAxisFlip = allowGizmoAxisFlip;
                _configurationService.ApplyChange();
            }

            bool hideGizmoWhenAdvancedPosingOpen = _configurationService.Configuration.Posing.HideGizmoWhenAdvancedPosingOpen;
            if(ImBrio.Checkbox("Hide Gizmo while Advanced Posing", ref hideGizmoWhenAdvancedPosingOpen))
            {
                _configurationService.Configuration.Posing.HideGizmoWhenAdvancedPosingOpen = hideGizmoWhenAdvancedPosingOpen;
                _configurationService.ApplyChange();
            }

            bool hideToolbarWhenAdvancedPosingOpen = _configurationService.Configuration.Posing.HideToolbarWhenAdvandedPosingOpen;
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
            if(ImBrio.Checkbox("Fix Gizmo for Vertical Previewer (Portrait Mode)", ref verticalPreviewCompat))
            {
                posingConfig.VerticalPreviewCompat = verticalPreviewCompat;
                _configurationService.ApplyChange();
            }

            if(ImGui.IsItemHovered())
                ImGui.SetTooltip("While Portrait Mode is on, lines the skeleton and gizmo up with\nthe 'Vertical Previewer and Composition' ReShade shader.\nSet the values below to match the shader's own settings.");

            // BillyBrio: our own previewer (no ReShade needed)
            bool builtInPreview = posingConfig.BuiltInVerticalPreview;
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
                    if(ImGui.Combo("Vertical Preview (shader angle)", ref angle, VerticalPreviewAngleNames))
                    {
                        posingConfig.VerticalPreviewAngle = angle;
                        _configurationService.ApplyChange();
                    }

                    float scale = posingConfig.VerticalPreviewScale;
                    if(ImBrio.FillSlider("Scale (shader)", ref scale, 0.5f, 1.0f, "%.3f"))
                    {
                        posingConfig.VerticalPreviewScale = scale;
                        _configurationService.ApplyChange();
                    }

                    float posX = posingConfig.VerticalPreviewPosX;
                    if(ImBrio.FillSlider("Position X (shader)", ref posX, 0.0f, 1.0f, "%.3f"))
                    {
                        posingConfig.VerticalPreviewPosX = posX;
                        _configurationService.ApplyChange();
                    }

                    float posY = posingConfig.VerticalPreviewPosY;
                    if(ImBrio.FillSlider("Position Y (shader)", ref posY, 0.0f, 1.0f, "%.3f"))
                    {
                        posingConfig.VerticalPreviewPosY = posY;
                        _configurationService.ApplyChange();
                    }

                    int thumbMode = posingConfig.VerticalPreviewThumbnailMode;
                    if(ImGui.Combo("Project preview pictures", ref thumbMode, VerticalPreviewThumbnailModeNames))
                    {
                        posingConfig.VerticalPreviewThumbnailMode = thumbMode;
                        _configurationService.ApplyChange();
                    }

                    if(ImGui.IsItemHovered())
                        ImGui.SetTooltip("How a project's preview picture is made upright when it's taken in Portrait Mode.\nIf it comes out sideways, try 'Crop to the preview area'.");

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
            if(ImBrio.Checkbox("Show Skeleton Lines", ref showSkeletonLines))
            {
                _configurationService.Configuration.Posing.ShowSkeletonLines = showSkeletonLines;
                _configurationService.ApplyChange();
            }

            using(ImRaii.Disabled(!showSkeletonLines))
            {
                bool skeletonLineToCircle = _configurationService.Configuration.Posing.SkeletonLineToCircle;
                if(ImBrio.Checkbox("Draw skeleton line to edge of bone circle", ref skeletonLineToCircle))
                {
                    _configurationService.Configuration.Posing.SkeletonLineToCircle = skeletonLineToCircle;
                    _configurationService.ApplyChange();
                }

                bool hideSkeletonWhenGizmoActive = _configurationService.Configuration.Posing.HideSkeletonWhenGizmoActive;
                if(ImBrio.Checkbox("Hide Skeleton when Gizmo Active", ref hideSkeletonWhenGizmoActive))
                {
                    _configurationService.Configuration.Posing.HideSkeletonWhenGizmoActive = hideSkeletonWhenGizmoActive;
                    _configurationService.ApplyChange();
                }

                float lineThickness = _configurationService.Configuration.Posing.SkeletonLineThickness;
                if(ImGui.DragFloat("Line Thickness", ref lineThickness, 0.01f, 0.01f, 20f))
                {
                    _configurationService.Configuration.Posing.SkeletonLineThickness = lineThickness;
                    _configurationService.ApplyChange();
                }
            }

            float circleSize = _configurationService.Configuration.Posing.BoneCircleSize;
            if(ImGui.DragFloat("Circle Size", ref circleSize, 0.01f, 0.01f, 20f))
            {
                _configurationService.Configuration.Posing.BoneCircleSize = circleSize;
                _configurationService.ApplyChange();
            }

            ImBrio.SeparatorText("Overlay Colors");

            ImGui.TextDisabled("Bone Circles");

            using(ImRaii.PushIndent())
            {
                Vector4 boneCircleNormalColor = ImGui.ColorConvertU32ToFloat4(_configurationService.Configuration.Posing.BoneCircleNormalColor);
                if(ImGui.ColorEdit4("Normal##bone", ref boneCircleNormalColor, ImGuiColorEditFlags.NoInputs))
                {
                    _configurationService.Configuration.Posing.BoneCircleNormalColor = ImGui.ColorConvertFloat4ToU32(boneCircleNormalColor);
                    _configurationService.ApplyChange();
                }

                Vector4 boneCircleInactiveColor = ImGui.ColorConvertU32ToFloat4(_configurationService.Configuration.Posing.BoneCircleInactiveColor);
                if(ImGui.ColorEdit4("Inactive##bone", ref boneCircleInactiveColor, ImGuiColorEditFlags.NoInputs))
                {
                    _configurationService.Configuration.Posing.BoneCircleInactiveColor = ImGui.ColorConvertFloat4ToU32(boneCircleInactiveColor);
                    _configurationService.ApplyChange();
                }

                Vector4 boneCircleHoveredColor = ImGui.ColorConvertU32ToFloat4(_configurationService.Configuration.Posing.BoneCircleHoveredColor);
                if(ImGui.ColorEdit4("Hovered##bone", ref boneCircleHoveredColor, ImGuiColorEditFlags.NoInputs))
                {
                    _configurationService.Configuration.Posing.BoneCircleHoveredColor = ImGui.ColorConvertFloat4ToU32(boneCircleHoveredColor);
                    _configurationService.ApplyChange();
                }

                Vector4 boneCircleSelectedColor = ImGui.ColorConvertU32ToFloat4(_configurationService.Configuration.Posing.BoneCircleSelectedColor);
                if(ImGui.ColorEdit4("Selected##bone", ref boneCircleSelectedColor, ImGuiColorEditFlags.NoInputs))
                {
                    _configurationService.Configuration.Posing.BoneCircleSelectedColor = ImGui.ColorConvertFloat4ToU32(boneCircleSelectedColor);
                    _configurationService.ApplyChange();
                }
            }

            ImGui.Spacing();
            ImGui.TextDisabled("Entity Colors");

            bool standout = _configurationService.Configuration.Posing.ModelTransformStandout;
            if(ImBrio.Checkbox("Make the entity selections standout", ref standout))
            {
                _configurationService.Configuration.Posing.ModelTransformStandout = standout;
                _configurationService.ApplyChange();
            }
            using(ImRaii.Disabled(!standout))
            using(ImRaii.PushIndent())
            {
                Vector4 modelTransformCircleStandOut = ImGui.ColorConvertU32ToFloat4(_configurationService.Configuration.Posing.ModelTransformCircleStandOutColor);
                if(ImGui.ColorEdit4("Actor Standout Color##model_transform", ref modelTransformCircleStandOut, ImGuiColorEditFlags.NoInputs))
                {
                    _configurationService.Configuration.Posing.ModelTransformCircleStandOutColor = ImGui.ColorConvertFloat4ToU32(modelTransformCircleStandOut);
                    _configurationService.ApplyChange();
                }

                Vector4 lightCircleNormalColor = ImGui.ColorConvertU32ToFloat4(_configurationService.Configuration.Posing.LightCircleNormalColor);
                if(ImGui.ColorEdit4("Light Standout Color##light", ref lightCircleNormalColor, ImGuiColorEditFlags.NoInputs))
                {
                    _configurationService.Configuration.Posing.LightCircleNormalColor = ImGui.ColorConvertFloat4ToU32(lightCircleNormalColor);
                    _configurationService.ApplyChange();
                }

                Vector4 worldObjectTypeOverlayColor = ImGui.ColorConvertU32ToFloat4(_configurationService.Configuration.Posing.WorldObjectOverlayColor);
                if(ImGui.ColorEdit4("World Object Standout Color##entitytype", ref worldObjectTypeOverlayColor, ImGuiColorEditFlags.NoInputs))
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
                if(ImGui.ColorEdit4("Active##line", ref skeletonLineActive, ImGuiColorEditFlags.NoInputs))
                {
                    _configurationService.Configuration.Posing.SkeletonLineActiveColor = ImGui.ColorConvertFloat4ToU32(skeletonLineActive);
                    _configurationService.ApplyChange();
                }

                Vector4 skeletonLineInactive = ImGui.ColorConvertU32ToFloat4(_configurationService.Configuration.Posing.SkeletonLineInactiveColor);
                if(ImGui.ColorEdit4("Inactive##line", ref skeletonLineInactive, ImGuiColorEditFlags.NoInputs))
                {
                    _configurationService.Configuration.Posing.SkeletonLineInactiveColor = ImGui.ColorConvertFloat4ToU32(skeletonLineInactive);
                    _configurationService.ApplyChange();
                }
            }

            ImGui.Spacing();
            ImGui.TextDisabled("Custom Bone Colors");

            bool usePerCategoryLineColors = _configurationService.Configuration.Posing.UsePerCategoryLineColors;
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
                        if(ImGui.ColorEdit4($"{category.Name}##cat_{category.Id}", ref catColor, ImGuiColorEditFlags.NoInputs))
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
                        if(ImGui.Selectable($"{friendlyName}{(used ? "  (added)" : "")}"))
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
                if(bone.StartsWith(prefix))
                    return true;
        }
        return false;
    }

    //
    private void DrawPosingGeneralSection()
    {
        var undoStackSize = _configurationService.Configuration.Posing.UndoStackSize;
        if(ImGui.DragInt("Undo History", ref undoStackSize, 1, 0, 100))
        {
            _configurationService.Configuration.Posing.UndoStackSize = undoStackSize;
            _configurationService.ApplyChange();
        }

        bool swapRotationXandY = _configurationService.Configuration.Posing.SwapRotationXandY;
        if(ImBrio.Checkbox("Swap Rotation X and Y in Transform Editors", ref swapRotationXandY))
        {
            _configurationService.Configuration.Posing.SwapRotationXandY = swapRotationXandY;
            _configurationService.ApplyChange();
        }
    }

    // The game's own GPose settings + default camera, kept together and easy to find.
    private void DrawHideToggle(string label, bool value, Action<bool> set)
    {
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
            DrawHideToggle("Hide all effects except my actors'", iface.HideAllOtherEffects, v => iface.HideAllOtherEffects = v);
            ImBrio.AttachToolTip("Quick fix for stubborn effects: every effect that isn't clearly from one of your GPose actors is hidden,\neven when BillyBrio can't tell whose it is. The world's own effects (torches, waterfalls, weather sparkles) go too.\nYour actors' effects (within about 4 m of them) and BillyBrio props stay. Needs \"Leftover weapons and props\" on.");
            DrawHideToggle("Mute hidden people", iface.MuteHiddenPeople, v => iface.MuteHiddenPeople = v);
            ImBrio.AttachToolTip("While other players are hidden in GPose, the game's Other PCs volume is turned to 0\n(your own actors keep their sound), and put back when hiding stops.");
            if(ImGui.IsItemHovered())
                ImGui.SetTooltip("Weapons, emote props and other bits that don't belong to any of your actors.");
            ImGui.Unindent();
        }

        bool idleCap = _configurationService.Configuration.Interface.IdleFrameCap;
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
            if(ImBrio.FillSlider("###idle_cap_fps", ref capFps, 10, 60, "%d FPS while still"))
            {
                _configurationService.Configuration.Interface.IdleFrameCapFps = capFps;
                _configurationService.ApplyChange();
            }
        }

        bool startIdle = _configurationService.Configuration.Interface.StartGPoseIdle;
        if(ImBrio.Checkbox("Start GPose in your idle stance", ref startIdle))
        {
            _configurationService.Configuration.Interface.StartGPoseIdle = startIdle;
            _configurationService.ApplyChange();
        }
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("When you enter GPose, your character starts in its normal idle stance instead of carrying over\nwhatever emote or animation you were doing in the game. (Mounts and instruments are left alone.)");

        bool fullRes = _configurationService.Configuration.Interface.FullResolutionInGPose;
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
            if(ImBrio.Checkbox("Keep the chat", ref keepChat))
            {
                _configurationService.Configuration.Interface.KeepChatWhenHidingGameWindows = keepChat;
                _configurationService.ApplyChange();
            }
            ImGui.Unindent();
        }


        bool saveVanilla = _configurationService.Configuration.Interface.SaveVanillaGPoseSettings;
        if(ImBrio.Checkbox("Save the game's own GPose settings with scenes", ref saveVanilla))
        {
            _configurationService.Configuration.Interface.SaveVanillaGPoseSettings = saveVanilla;
            _configurationService.ApplyChange();
        }
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("Saves depth of field, the light colors/types and other sliders from the game's GPose menu,\nand puts them back when the scene loads (same game version only).\nFilters, frames and stamps aren't included yet.");

        using(ImRaii.Disabled(!global::Brio.Game.GPose.VanillaGPoseSettings.HasDefaults))
        {
            if(ImGui.Button("Reset the game's GPose settings to default"))
                global::Brio.Game.GPose.VanillaGPoseSettings.ResetToDefaults();
        }
        if(ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("Puts depth of field, the light colors/types and the other saved sliders back\nto how they were when you entered GPose (the game's defaults).");

        bool defaultIsFreeCam = _configurationService.Configuration.Interface.DefaultCameraStartsAsFreeCamera;
        if(ImBrio.Checkbox("Default camera starts as a Free Camera", ref defaultIsFreeCam))
        {
            _configurationService.Configuration.Interface.DefaultCameraStartsAsFreeCamera = defaultIsFreeCam;
            _configurationService.ApplyChange();
        }
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("When you enter GPose or clear the scene, the default camera is a free camera.\nYou can still switch any camera between Brio and Free in its camera editor.");

    }

    private void DrawOffsetSection()
    {
        var defaultTransformMovementSpeed = _configurationService.Configuration.Interface.DefaultTransformMovementSpeed;
        const string label1 = "Transform Movement Speed";
        ImGui.SetNextItemWidth(-ImGui.CalcTextSize(label1).X - 15);
        if(ImGui.DragFloat(label1, ref defaultTransformMovementSpeed, 0.001f, 0.001f, 10f))
        {
            _configurationService.Configuration.Interface.DefaultTransformMovementSpeed = defaultTransformMovementSpeed;
            _configurationService.ApplyChange();
        }

        var defaultBoneTransformMovementSpeed = _configurationService.Configuration.Interface.DefaultBoneTransformMovementSpeed;
        const string label2 = "Bone Transform Movement Speed";
        ImGui.SetNextItemWidth(-ImGui.CalcTextSize(label2).X - 15);
        if(ImGui.DragFloat(label2, ref defaultBoneTransformMovementSpeed, 0.001f, 0.001f, 10f))
        {
            _configurationService.Configuration.Interface.DefaultBoneTransformMovementSpeed = defaultBoneTransformMovementSpeed;
            _configurationService.ApplyChange();
        }

        var defaultFreeCamMovementSpeed = _configurationService.Configuration.Interface.DefaultFreeCameraMovementSpeed;
        const string label3 = "Free Camera Movement Speed";
        ImGui.SetNextItemWidth(-ImGui.CalcTextSize(label3).X - 15);
        if(ImGui.DragFloat(label3, ref defaultFreeCamMovementSpeed, 0.001f, 0.005f, 0.3f))
        {
            _configurationService.Configuration.Interface.DefaultFreeCameraMovementSpeed = defaultFreeCamMovementSpeed;
            _configurationService.ApplyChange();
        }

        bool cleanUp = _configurationService.Configuration.Interface.CleanUpAfterGPose;
        if(ImBrio.Checkbox("Clean up after GPose", ref cleanUp))
        {
            _configurationService.Configuration.Interface.CleanUpAfterGPose = cleanUp;
            _configurationService.ApplyChange();
        }
        ImBrio.AttachToolTip("A few seconds after you leave GPose or destroy actors, BillyBrio removes leftover\ntemporary Penumbra collections and MCDF temp files, and frees the memory it was holding.\n(It can't make the game drop textures it has cached: a zone change or restart does that.)");
        ImGui.SameLine();
        if(ImGui.Button("Clean up now###cleanup_now"))
            _ = global::Brio.Game.Core.CleanupService.Instance?.RunAsync(full: global::Brio.MCDF.Game.Services.MCDFService.Instance?.IsApplyingMCDF != true);

        bool inFront = _configurationService.Configuration.Interface.SpawnInFrontOfCamera;
        if(ImBrio.Checkbox("Spawn in front of the camera", ref inFront))
        {
            _configurationService.Configuration.Interface.SpawnInFrontOfCamera = inFront;
            _configurationService.ApplyChange();
        }
        ImBrio.AttachToolTip("New actors, clones and Nearby Player copies appear about 3 m in front of the camera,\non the floor and facing it. Off: they appear where the person they're copied from is standing.");

        bool nearbyMcdf = _configurationService.Configuration.Interface.SaveNearbyPlayerMcdfs;
        if(ImBrio.Checkbox("Save an MCDF of Nearby Player copies", ref nearbyMcdf))
        {
            _configurationService.Configuration.Interface.SaveNearbyPlayerMcdfs = nearbyMcdf;
            _configurationService.ApplyChange();
        }
        ImBrio.AttachToolTip("When you copy someone with Nearby Player, BillyBrio saves an MCDF of them to\nDocuments\\BillyBrio\\Nearby Player MCDFs. Scenes then bring them back exactly,\neven after they've left. MCDFs can be big (tens to hundreds of MB each).");
        if(ImGui.Button("Open MCDF folder###nearby_mcdf_folder"))
        {
            try
            {
                var folder = global::Brio.UI.Controls.Editors.NearbyPlayerPicker.NearbyMcdfFolder;
                System.IO.Directory.CreateDirectory(folder);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = folder, UseShellExecute = true });
            }
            catch(System.Exception ex)
            {
                Brio.Log.Warning(ex, "Couldn't open the Nearby Player MCDF folder.");
            }
        }

        bool hoverNames = _configurationService.Configuration.Interface.HoverNames;
        if(ImBrio.Checkbox("Show names when I hover people (GPose)", ref hoverNames))
        {
            _configurationService.Configuration.Interface.HoverNames = hoverNames;
            _configurationService.ApplyChange();
        }
        ImBrio.AttachToolTip("In GPose, point at another player and their name (and world) shows next to your mouse.\nHandy in a crowd before spawning a copy of someone. Only shows names: it doesn't catch clicks.\nAlso in the Nearby Player list, and /brio names turns it on and off.");

        bool scrollSpeed = _configurationService.Configuration.Interface.ScrollChangesCameraSpeed;
        if(ImBrio.Checkbox("Mouse wheel changes free camera speed", ref scrollSpeed))
        {
            _configurationService.Configuration.Interface.ScrollChangesCameraSpeed = scrollSpeed;
            _configurationService.ApplyChange();
        }
        ImBrio.AttachToolTip("While you're using a free camera, scroll up to move faster and down to move slower.\nScrolling over a window still scrolls the window.");

        bool steady = _configurationService.Configuration.Interface.SteadyCameraSpeed;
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
            ImGui.SetNextItemWidth(-ImGui.CalcTextSize(stepLabel).X - 15);
            if(ImBrio.FillSlider(stepLabel, ref step, 1f, 50f, "%.0f%%"))
            {
                _configurationService.Configuration.Interface.ScrollCameraSpeedStep = step;
                _configurationService.ApplyChange();
            }
            ImBrio.AttachToolTip("How much each scroll notch speeds up or slows down the free camera.\nLower = finer control, higher = gets fast quicker. Default 15%.");
        }

        var defaultFreeCamMouseSensitivity = _configurationService.Configuration.Interface.DefaultFreeCameraMouseSensitivity;
        const string label4 = "Free Camera Mouse Sensitivity";
        ImGui.SetNextItemWidth(-ImGui.CalcTextSize(label4).X - 15);
        if(ImGui.DragFloat(label4, ref defaultFreeCamMouseSensitivity, 0.001f, 0.001f, 0.2f))
        {
            _configurationService.Configuration.Interface.DefaultFreeCameraMouseSensitivity = defaultFreeCamMouseSensitivity;
            _configurationService.ApplyChange();
        }
    }

    bool resetSettings = false;
    private void DrawAdvancedTab()
    {
        ImBrio.SeparatorText("Support");

        if(ImGui.Button("Copy Support Info to Clipboard"))
        {
            ImGui.SetClipboardText(Brio.GetDebugInfo());
        }

        ImGui.SameLine();

        if(ImGui.Button("Copy Log to Clipboard"))
        {
            var base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(Brio.GetDebugInfo())));
            Brio.Log.Warning("BRIOSUPPORT:" + base64);

            var logPath = Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "XIVLauncher", "dalamud.log");

            using var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            var log = sr.ReadToEnd();
            ImGui.SetClipboardText(log);
        }

        ImBrio.SeparatorText("Speed");

        double total = Core.SpeedMeter.TotalMs;
        float fps = ImGui.GetIO().Framerate;
        ImGui.TextUnformatted($"BillyBrio's own work: {total:0.00} ms per frame ({total * fps / 10.0:0.0}% of the frame)");
        for(int i = 0; i < Core.SpeedMeter.Names.Length; i++)
            ImGui.TextDisabled($"{Core.SpeedMeter.Names[i]}: {Core.SpeedMeter.Ms((Core.SpeedMeter.Part)i):0.000} ms");
        ImGui.TextWrapped("This is processor time. Blur, BillyBloom and particles use the graphics card instead.");

        ImBrio.SeparatorText("Advanced");

        if(ImGui.CollapsingHeader("Scene Manager"))
        {
            DrawOpenBrioSetting();
            DrawHideSettings();
        }

        DrawNPCAppearanceHack();

        DrawEnvironmentSection();

        if(ImGui.CollapsingHeader("Settings", ImGuiTreeNodeFlags.DefaultOpen))
        {
            ImBrio.Checkbox("Enable [ Reset Settings to Default ] Button", ref resetSettings);

            using(ImRaii.Disabled(!resetSettings))
            {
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
        if(ImGui.CollapsingHeader("Environment"))
        {
            var resetTimeOnGPoseExit = _configurationService.Configuration.Environment.ResetTimeOnGPoseExit;
            if(ImBrio.Checkbox("Reset Time on GPose Exit", ref resetTimeOnGPoseExit))
            {
                _configurationService.Configuration.Environment.ResetTimeOnGPoseExit = resetTimeOnGPoseExit;
                _configurationService.ApplyChange();
            }

            var resetWeatherOnGPoseExit = _configurationService.Configuration.Environment.ResetWeatherOnGPoseExit;
            if(ImBrio.Checkbox("Reset Weather on GPose Exit", ref resetWeatherOnGPoseExit))
            {
                _configurationService.Configuration.Environment.ResetWeatherOnGPoseExit = resetWeatherOnGPoseExit;
                _configurationService.ApplyChange();
            }

            var resetWaterOnGPoseExit = _configurationService.Configuration.Environment.ResetWaterOnGPoseExit;
            if(ImBrio.Checkbox("Reset Water on GPose Exit", ref resetWaterOnGPoseExit))
            {
                _configurationService.Configuration.Environment.ResetWaterOnGPoseExit = resetWaterOnGPoseExit;
                _configurationService.ApplyChange();
            }

            var resetAdvancedOnGPoseExit = _configurationService.Configuration.Environment.ResetAdvancedOnGPoseExit;
            if(ImBrio.Checkbox("Reset Advanced Environment on GPose Exit", ref resetAdvancedOnGPoseExit))
            {
                _configurationService.Configuration.Environment.ResetAdvancedOnGPoseExit = resetAdvancedOnGPoseExit;
                _configurationService.ApplyChange();
            }
        }
    }

    private void DrawLibraryTab()
    {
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
        if(ImBrio.Checkbox("Enable keyboard shortcuts", ref enableKeybinds))
        {
            _configurationService.Configuration.InputManager.Enable = enableKeybinds;
            _configurationService.ApplyChange();
        }

        bool enableKeyHandlingOnKeyMod = _configurationService.Configuration.InputManager.EnableKeyHandlingOnKeyMod;
        if(ImBrio.Checkbox("Consume [SPACE], [Shift], [Ctrl] & [Alt] when moving a FreeCam", ref enableKeyHandlingOnKeyMod))
        {
            _configurationService.Configuration.InputManager.EnableKeyHandlingOnKeyMod = enableKeyHandlingOnKeyMod;
            _configurationService.ApplyChange();
        }

        bool handlingAllOnKeys = _configurationService.Configuration.InputManager.EnableConsumeAllInput;
        if(ImBrio.Checkbox("Consume all game input when in G-Pose", ref handlingAllOnKeys))
        {
            _configurationService.Configuration.InputManager.EnableConsumeAllInput = handlingAllOnKeys;
            _configurationService.ApplyChange();
        }

        bool showPrompts = _configurationService.Configuration.InputManager.ShowPromptsInGPose;
        if(ImBrio.Checkbox("Show prompts in GPose", ref showPrompts))
        {
            _configurationService.Configuration.InputManager.ShowPromptsInGPose = showPrompts;
            _configurationService.ApplyChange();
        }

        ImBrio.SeparatorText("Key Bindings");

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
            if(ImGui.CollapsingHeader("Interface"))
            {
                DrawKeyBind(InputAction.Interface_ToggleBrioWindow);
                DrawKeyBind(InputAction.Posing_Undo);
                DrawKeyBind(InputAction.Posing_Redo);
                DrawKeyBind(InputAction.Interface_IncrementSmallModifier);
            }

            if(ImGui.CollapsingHeader("XAT Cutscene"))
            {
                DrawKeyBind(InputAction.Interface_StopCutscene);
                DrawKeyBind(InputAction.Interface_StartAllActorsAnimations);
                DrawKeyBind(InputAction.Interface_StopAllActorsAnimations);
            }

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

            if(ImGui.CollapsingHeader("BillyBrio"))
            {
                DrawKeyBind(InputAction.BillyBrio_GrabTool);
                DrawKeyBind(InputAction.BillyBrio_PauseAll);
                DrawKeyBind(InputAction.BillyBrio_StopTime);
                DrawKeyBind(InputAction.BillyBrio_Screenshot);
                DrawKeyBind(InputAction.BillyBrio_SnapToGround);
                DrawKeyBind(InputAction.BillyBrio_PauseParticles);
                DrawKeyBind(InputAction.BillyBrio_RecordClip);
                for(int i = 0; i < 5; i++)
                    DrawKeyBind(InputAction.BillyBrio_Camera1 + i);
            }
        }

        ImBrio.SeparatorText("Advanced");

        if(ImGui.CollapsingHeader("Advanced"))
        {
            bool flipKeybindsPastNinety = _configurationService.Configuration.InputManager.FlipKeyBindsPastNinety;
            if(ImBrio.Checkbox("Flip Free Camera Keybinds Past -90/90 Degrees", ref flipKeybindsPastNinety))
            {
                _configurationService.Configuration.InputManager.FlipKeyBindsPastNinety = flipKeybindsPastNinety;
                _configurationService.ApplyChange();
            }
        }
    }

    private void DrawKeyBind(InputAction keyAction)
    {
        string evtText = keyAction switch
        {
            InputAction.BillyBrio_GrabTool => "Grab tool on/off",
            InputAction.BillyBrio_PauseAll => "Pause / play all actors",
            InputAction.BillyBrio_StopTime => "Stop time / let it go on",
            InputAction.BillyBrio_Screenshot => "Take screenshot (transparent or normal, as picked)",
            InputAction.BillyBrio_SnapToGround => "Snap selection to the ground",
            InputAction.BillyBrio_PauseParticles => "Pause / play the particles",
            InputAction.BillyBrio_RecordClip => "Start / stop recording a clip",
            >= InputAction.BillyBrio_Camera1 and <= InputAction.BillyBrio_Camera5 => $"Jump to camera {(int)(keyAction - InputAction.BillyBrio_Camera1) + 1} (in the order of the list)",
            _ => Localize.Get($"keys.{keyAction}") ?? keyAction.ToString(),
        };

        if(KeybindEditor.KeySelector(evtText, keyAction, _configurationService.Configuration.InputManager))
        {
            _configurationService.ApplyChange();
            _configurationService.Save();
        }
    }
}

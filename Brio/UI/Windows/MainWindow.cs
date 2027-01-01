using Brio.Config;
using Brio.Entities;
using Brio.Entities.Core;
using Brio.Game.Core;
using Brio.Game.GPose;
using Brio.MCDF.Game.Services;
using Brio.Services;
using Brio.UI.Controls.Core;
using Brio.UI.Controls.Editors;
using Brio.UI.Controls.Stateless;
using Brio.UI.Entitites;
using Brio.UI.Windows.Specialized;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using System;
using System.Numerics;

namespace Brio.UI.Windows;

public class MainWindow : Window, IDisposable
{
    private readonly SettingsWindow _settingsWindow;
    private readonly UpdateWindow _infoWindow;
    private readonly BillyBrioWindow _billyBrioWindow;
    private readonly LibraryWindow _libraryWindow;
    private readonly ConfigurationService _configurationService;
    private readonly EntityManager _entityManager;
    private readonly EntityHierarchyView _entitySelector;
    private readonly SceneService _sceneService;
    private readonly ProjectWindow _projectWindow;
    private readonly GPoseService _gPoseService;
    private readonly AutoSaveService _autoSaveService;
    private readonly MCDFService _mCDFService;
    private readonly EntitySectionWindow _entitySectionWindow;
    private readonly ProjectSystem _projectSystem;

    private const string WindowId = "###brio_main_window";

    private float MaxHeight => (1050 * ImGuiHelpers.GlobalScale);

    public MainWindow(
        ConfigurationService configService,
        SettingsWindow settingsWindow,
        UpdateWindow infoWindow,
        BillyBrioWindow billyBrioWindow,
        LibraryWindow libraryWindow,
        EntityManager entityManager,
        SceneService sceneService,
        GPoseService gPoseService,
        ProjectWindow projectWindow,
        AutoSaveService autoSaveService,
        MCDFService mCDFService,
        EntitySectionWindow entitySectionWindow,
        ProjectSystem projectSystem
        )
        : base($"{Brio.Name} [{configService.Version}]{WindowId}", ImGuiWindowFlags.None)
    //: base($" {Brio.Name} [0.8.0.0]###brio_main_window", ImGuiWindowFlags.AlwaysAutoResize)
    {
        Namespace = "brio_main_namespace";

        _configurationService = configService;
        _settingsWindow = settingsWindow;
        _libraryWindow = libraryWindow;
        _infoWindow = infoWindow;
        _billyBrioWindow = billyBrioWindow;
        _entityManager = entityManager;
        _gPoseService = gPoseService;
        _entitySelector = new(_entityManager, _gPoseService);
        _sceneService = sceneService;
        _projectWindow = projectWindow;
        _autoSaveService = autoSaveService;
        _mCDFService = mCDFService;
        _entitySectionWindow = entitySectionWindow;
        _projectSystem = projectSystem;

        RespectCloseHotkey = false;
        AllowBackgroundBlur = false;

        // Resizable: drag any edge or corner. Starts at Brio's usual size.
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(280, 200),
            MaximumSize = new Vector2(1600, 4000)
        };
        Size = new Vector2(300, 600);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    public override void OnOpen()
    {
        base.OnOpen();
        _billyBrioWindow.ShowIfNeeded();
    }

    // ---------- The little cow in the title bar ----------
    private float _titleFontSize;

    public override void PreDraw()
    {
        base.PreDraw();
        ImGui.PushStyleVar(ImGuiStyleVar.WindowTitleAlign, new Vector2(0f, 0.5f)); // the name always starts right after the cow

        // Leave room for her in front of the name (the title is plain text, so with spaces).
        float fontSize = ImGui.GetFontSize();
        if(_titleFontSize != fontSize)
        {
            _titleFontSize = fontSize;
            int spaces = (int)MathF.Ceiling(fontSize * 1.45f / MathF.Max(1f, ImGui.CalcTextSize(" ").X));
            WindowName = $"{new string(' ', spaces)}{Brio.Name} [{_configurationService.Version}]{WindowId}";
        }
    }

    // After the window is finished, so she's there when it's collapsed too.
    public override void PostDraw()
    {
        ImGui.PopStyleVar();
        base.PostDraw();

        var window = ImGuiP.FindWindowByName(WindowName);
        if(window.IsNull || !window.Active || window.Hidden)
            return;

        var style = ImGui.GetStyle();
        float fontSize = ImGui.GetFontSize();
        float barHeight = fontSize + (style.FramePadding.Y * 2f);

        // With the collapse arrow on the left, the title starts after it.
        float x = window.Pos.X + style.FramePadding.X;
        if(style.WindowMenuButtonPosition == ImGuiDir.Left)
            x += fontSize + style.ItemInnerSpacing.X;

        var drawList = window.DrawList;
        drawList.PushClipRect(window.Pos, window.Pos + new Vector2(window.Size.X, barHeight), false);
        ImBrio.DrawCow(drawList, new Vector2(x + (fontSize * 0.62f), window.Pos.Y + (barHeight * 0.5f) + (fontSize * 0.04f)), fontSize * 0.49f);
        drawList.PopClipRect();
    }

    private long _lastError = -10_000;

    public override void Draw()
    {
        ImBrio.BlurWindow(ImGuiWindowFlags.None);

        //

        DrawHeaderButtons();

        if(_gPoseService.IsGPosing == false)
        {
            using(ImRaii.PushColor(ImGuiCol.Text, UIConstants.GizmoRed))
                ImGui.Text("Open GPose to use Brio!");
        }

        var rootEntity = _entityManager.RootEntity;
        if(rootEntity is null)
            return;

        try
        {
            DrawSearchRow();
            DrawEntitySelector(rootEntity);

            var selected = _entityManager.SelectedEntity;
            var isUndocked = _entitySectionWindow.IsOpen;

            var pos = ImGui.GetCursorPos();
            // The undock button sits at the end of the first line.
            float rowRight = pos.X + ImGui.GetContentRegionAvail().X - (29f * ImGuiHelpers.GlobalScale);

            if(ImBrio.FontIconButtonRight("undock_entity_section", isUndocked ? FontAwesomeIcon.Compress : FontAwesomeIcon.WindowRestore, 1,
                tooltip: isUndocked ? "Redock Entity Widgets" : "Undock Entity Widgets into their own Window"))
                _entitySectionWindow.IsOpen = !_entitySectionWindow.IsOpen;

            ImGui.SetCursorPos(pos);

            using(ImRaii.Disabled(_gPoseService.IsGPosing == false || selected?.IsLoading == true))
                if(ImBrio.FontIconButton("lifetimewidget_spawnnew", FontAwesomeIcon.Plus, "Spawn New..."))
                {
                    SpawnMenu.OpenUnifiedSpawnMenu();
                }
            Spotlight.Mark("spawn");

            // BillyBrio: transparent screenshot, right next to Spawn.
            ImGui.SameLine();
            bool shotArmed = global::Brio.Game.World.FlatBackgroundRenderer.IsArmed;
            using(ImRaii.PushColor(ImGuiCol.Text, new System.Numerics.Vector4(1f, 0.85f, 0.3f, 1f), shotArmed))
            using(ImRaii.Disabled(_gPoseService.IsGPosing == false || global::Brio.Game.World.FlatBackgroundRenderer.IsCapturing))
                if(ImBrio.FontIconButton("billybrio_transparent_png",
                    shotArmed ? FontAwesomeIcon.Check : global::Brio.Game.World.FlatBackgroundRenderer.NormalScreenshotMode ? FontAwesomeIcon.Camera : FontAwesomeIcon.FileImage,
                    shotArmed ? "Click again to take it" : global::Brio.Game.World.FlatBackgroundRenderer.NormalScreenshotMode
                        ? "Take a screenshot\nExactly what's on screen, ReShade included: many frames averaged for an extra clean shot,\nat the size you picked (with Custom Resolution). Motion, physics and the HUD are handled for you.\nRight-click: transparent or normal, size, and where they're saved."
                        : "Save transparent PNG\nYour characters and props with no background at all (hair strands and soft edges included),\nready to drop into Photoshop. Motion and physics are frozen for you while it works.\nRight-click: transparent or normal, size, and where they're saved.\n\nThe HUD is hidden for you too. The screen flashes through a few colors for a few seconds."))
                {
                    global::Brio.Game.World.FlatBackgroundRenderer.RequestCaptureConfirmed();
                }
            Spotlight.Mark("shot");
            if(ImGui.IsItemClicked(ImGuiMouseButton.Right))
                ImGui.OpenPopup("billybrio_png_popup");
            using(var pngPopup = ImRaii.Popup("billybrio_png_popup"))
            {
                if(pngPopup.Success)
                    global::Brio.Game.World.FlatBackgroundRenderer.DrawPngFolderControls();
            }

            ImGui.SameLine();
            if(ImBrio.FontIconButton("billybrio_open_folder", FontAwesomeIcon.FolderOpen, "Open the folder with your screenshots and clips"))
                global::Brio.Game.World.FlatBackgroundRenderer.OpenFolder(global::Brio.Game.World.FlatBackgroundRenderer.TransparentPngFolder);

            // BillyBrio: clips. Click = the window with everything, or stop while one is being recorded.
            if(global::Brio.Game.World.Clips.ClipRecorder.Instance is { } clips)
            {
                NextInRow(rowRight);
                using(ImRaii.PushColor(ImGuiCol.Text, new System.Numerics.Vector4(1f, 0.35f, 0.45f, 1f), clips.Busy || clips.Previewing))
                using(ImRaii.Disabled(_gPoseService.IsGPosing == false))
                    if(ImBrio.FontIconButton("billybrio_clips", clips.Recording ? FontAwesomeIcon.Stop : FontAwesomeIcon.Film,
                        clips.Recording ? "Stop recording" : "Clips and camera moves\nRecord a video, a looping GIF, or only the moving PixieDot to lay over an edited still."))
                    {
                        if(clips.Recording)
                            clips.Toggle();
                        else
                            UIManager.Instance.ToggleClipWindow();
                    }
                Spotlight.Mark("clips");
            }

            // BillyBrio: post frame (Aethergram and friends). Click = on/off, right-click = shape and options.
            if(global::Brio.Game.World.AethergramFrame.Instance is { } frame)
            {
                NextInRow(rowRight);
                using(ImRaii.PushColor(ImGuiCol.Text, new System.Numerics.Vector4(1f, 0.55f, 0.8f, 1f), frame.IsOn))
                using(ImRaii.Disabled(_gPoseService.IsGPosing == false))
                    if(ImBrio.FontIconButton("billybrio_post_frame", FontAwesomeIcon.CropAlt,
                        frame.IsOn ? "Post frame: on\nClick to hide it. Right-click: shape (square, portrait, story...), size and cropping."
                                   : "Post frame\nShows the shape your Aethergram (or any) post will be, and dims the rest,\nso you can pose for the crop. Right-click: shape, size and cropping."))
                    {
                        frame.Toggle();
                    }
                Spotlight.Mark("frame");
                if(ImGui.IsItemClicked(ImGuiMouseButton.Right))
                    ImGui.OpenPopup("billybrio_frame_popup");
                using(var framePopup = ImRaii.Popup("billybrio_frame_popup"))
                {
                    if(framePopup.Success)
                        frame.DrawControls();
                }
            }

            // BillyBrio: stops time for the whole world.
            if(global::Brio.Game.World.WorldStop.Instance is { } world)
            {
                NextInRow(rowRight);
                bool stopped = global::Brio.Game.World.WorldStop.IsOn;
                using(ImRaii.PushColor(ImGuiCol.Text, new System.Numerics.Vector4(0.45f, 0.85f, 1f, 1f), stopped))
                using(ImRaii.Disabled(_gPoseService.IsGPosing == false || global::Brio.Game.World.FlatBackgroundRenderer.IsCapturing))
                    if(ImBrio.FontIconButton("billybrio_stop_time", FontAwesomeIcon.Stopwatch,
                        stopped ? "Time is stopped\nClick to let the world go on."
                                : "Stop time\nFreezes the whole world: everyone, hair and cloth, weather, effects, water, lights and PixieDot.\nYou can still move the camera and pose. Early version: expect some bugs."))
                        world.Toggle();
                Spotlight.Mark("stoptime");
            }

            // BillyDrop: a color square showing the backdrop color. Click = on/off,
            // right-click = quick color and options.
            NextInRow(rowRight);
            DrawBillydropSwatch();

            // Optional helper plugin: a small, quiet hint until it's installed.
            if(!global::Brio.Game.World.CustomResolutionLink.IsInstalled)
            {
                NextInRow(rowRight);
                using(ImRaii.PushColor(ImGuiCol.Text, ImGui.GetColorU32(ImGuiCol.TextDisabled)))
                    if(ImBrio.FontIconButton("billybrio_get_cres", FontAwesomeIcon.Expand,
                        "Optional: get Custom Resolution (free plugin by 0x0ade)\nBillyBrio uses it to render transparent PNGs at double size for super smooth edges.\nClick to open the plugin installer.", bordered: false))
                    {
                        global::Brio.Game.World.CustomResolutionLink.OpenInstaller();
                    }
            }

            PinnedTools.DrawRow(_gPoseService.IsGPosing);

            // What you can do with the selected thing gets a line of its own.

            var sectionEntity = _entityManager.SelectedEntities.Count > 1 ? _entityManager.EntityManagerContainer : selected;

            EntityHelpers.DrawEntitySection(sectionEntity, isUndocked);
        }
        catch(Exception ex)
        {
            if(Environment.TickCount64 - _lastError > 10_000) // not every frame: that filled the log in no time
                Brio.Log.Error(ex, $"Failed to draw entity section: [ {(global::Brio.Services.ProblemReport.Who(_entityManager?.SelectedEntity?.FriendlyName))} ] ");
        }
    }

    // The next button goes on the same line, or on a new one when the window is too narrow.
    private static void NextInRow(float right)
    {
        ImGui.SameLine();
        if(ImGui.GetCursorPosX() + (25f * ImGuiHelpers.GlobalScale) > right)
            ImGui.NewLine();
    }

    // Search, how long ago your scene was auto-saved, and the pin button.
    private void DrawSearchRow()
    {
        float spacing = ImGui.GetStyle().ItemSpacing.X, pin = 25f * ImGuiHelpers.GlobalScale;
        string saved = "";
        if(_gPoseService.IsGPosing && _autoSaveService.LastSaved is { } at && _configurationService.Configuration.AutoSave.AutoSaveSystemEnabled)
        {
            var ago = DateTime.Now - at;
            saved = ago.TotalSeconds < 60 ? $"saved {Math.Max(0, (int)ago.TotalSeconds)}s ago" : ago.TotalMinutes < 60 ? $"saved {(int)ago.TotalMinutes}m ago" : "saved a while ago";
        }
        float savedWidth = saved.Length > 0 ? MathF.Max(ImGui.CalcTextSize("saved 59m ago").X, ImGui.CalcTextSize(saved).X) + spacing : 0f;
        bool searching = _entitySelector.Search.Length > 0;
        float clear = searching ? pin + spacing : 0f;

        ImGui.SetNextItemWidth(MathF.Max(60f * ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().X - savedWidth - clear - pin - spacing));
        ImGui.InputTextWithHint("###brio_list_search", "Search", ref _entitySelector.Search, 60);
        Spotlight.Mark("search");
        if(searching)
        {
            ImGui.SameLine();
            if(ImBrio.FontIconButton("brio_list_search_clear", FontAwesomeIcon.Times, "Show everything again"))
                _entitySelector.Search = "";
        }
        if(saved.Length > 0)
        {
            ImGui.SameLine();
            ImGui.AlignTextToFramePadding();
            float x = ImGui.GetCursorPosX();
            ImGui.TextDisabled(saved);
            if(ImGui.IsItemHovered())
                ImGui.SetTooltip("Your scene was auto-saved. Find them under Project > Auto-saves.");
            ImGui.SameLine();
            ImGui.SetCursorPosX(x + savedWidth);
        }
        else
            ImGui.SameLine();
        PinnedTools.DrawPinButton();
    }

    private float? _entitySelectorHeight;
    private bool _isDraggingEntitySelector = false;
    public void DrawEntitySelector(Entity rootEntity)
    {
        var containerHeight = _entitySelectorHeight ?? (ImGui.GetTextLineHeight() * 18f);

        using(ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, 8f))
        using(var container = ImRaii.Child("###entity_hierarchy_container", new Vector2(-1, containerHeight), true))
        {
            if(container.Success)
            {
                _entitySelector.Draw(rootEntity, _entityManager.DebugEntity, _entityManager.TimelineEntity);
            }
        }

        // Dragging of the bottom edge of the EntitySelector
        var childMax = ImGui.GetItemRectMax();
        var childX = ImGui.GetContentRegionAvail().X;
        var dragZoneMin = new Vector2(childMax.X - childX, childMax.Y - 4);
        var dragZoneSize = new Vector2(childX, 8);

        // Invisible button to capture input
        ImGui.SetCursorScreenPos(dragZoneMin);
        ImGui.InvisibleButton("###entity_hierarchy_resize_handler", dragZoneSize);
        bool isHovered = ImGui.IsItemHovered();

        if(isHovered)
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeNs);

            if(isHovered && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
            {
                _isDraggingEntitySelector = true;
            }
        }

        if(_isDraggingEntitySelector)
        {
            if(ImGui.IsMouseDown(ImGuiMouseButton.Left))
            {
                containerHeight += ImGui.GetIO().MouseDelta.Y;
                containerHeight = Math.Clamp(containerHeight, ImGui.GetTextLineHeight() * 5f, ImGui.GetTextLineHeight() * 35f);

                _entitySelectorHeight = containerHeight;

                ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeNs);
            }
            else
            {
                _isDraggingEntitySelector = false;
            }
        }
    }

    private void DrawClearSceneConfirm()
    {
        using var popup = ImRaii.Popup("brio_clear_scene_confirm");
        if(!popup.Success)
            return;

        ImGui.Text("Clear the scene?");
        ImGui.TextDisabled("Removes every actor, camera, light and prop Brio added.");
        ImGui.TextDisabled("Your own character stays. Unsaved changes are lost.");

        ImGui.Spacing();

        if(ImBrio.Button("Clear", FontAwesomeIcon.Broom, new Vector2(110 * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale, 0), centerTest: true))
        {
            _sceneService.ClearScene();
            ImGui.CloseCurrentPopup();
        }

        ImGui.SameLine();
        if(ImBrio.Button("Cancel", FontAwesomeIcon.Times, new Vector2(110 * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale, 0), centerTest: true))
            ImGui.CloseCurrentPopup();
    }

    private void DrawHeaderButtons()
    {
        float buttonWidths = 25;
        // Room for three small icon buttons now: Clear Scene, Info and Settings.
        float line1FinalWidth = ImBrio.GetRemainingWidth() - (((buttonWidths * 3) * ImGuiHelpers.GlobalScale) + (ImGui.GetStyle().ItemSpacing.X * 3) + ImGui.GetStyle().WindowBorderSize);

        float line1Width = (line1FinalWidth / 2) - 3;

        using(ImRaii.Disabled(_gPoseService.IsGPosing == false))
        {
            // This fixes a bug with text scaling
            {
                Vector2 startPos = ImGui.GetCursorPos();
                ImGui.SetCursorPos(new(-100, -100));
                ImBrio.Button("0000", FontAwesomeIcon.Bug, new Vector2(0, 0));
                ImGui.SetCursorPos(startPos);
            }

            if(ImBrio.Button("Project", FontAwesomeIcon.FileAlt, new Vector2(line1Width, 0), centerTest: true))
                ImGui.OpenPopup("DrawProjectPopup");
            Spotlight.Mark("project");

            ImGui.SameLine();
            if(ImBrio.Button("Library", FontAwesomeIcon.BookBookmark, new Vector2(line1Width, 0), centerTest: true))
                _libraryWindow.Toggle();

            // Clear Scene: a fresh start for a new project, with a quick confirm.
            ImGui.SameLine();
            if(ImBrio.FontIconButton(FontAwesomeIcon.Broom, new(buttonWidths, 0)))
                ImGui.OpenPopup("brio_clear_scene_confirm");

            if(ImGui.IsItemHovered())
                ImGui.SetTooltip("Clear Scene\nRemoves every actor, camera, light and prop Brio added.\nYour own character stays.");

            DrawClearSceneConfirm();
        }

        ImGui.SameLine();
        if(ImBrio.FontIconButton(FontAwesomeIcon.InfoCircle, new(buttonWidths, 0)))
            _billyBrioWindow.ToggleWhatsNew();

        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("What's new & everything BillyBrio adds");

        ImGui.SameLine();
        if(ImBrio.FontIconButton(FontAwesomeIcon.Cog, new(buttonWidths, 0)))
            _settingsWindow.Toggle();

        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("Settings");

        //

        //if(ImBrio.Button("Open Vivacity Timeline BETA", FontAwesomeIcon.Timeline, new Vector2(-1, 0), centerTest: true))
        //{

        //}

        //

        using(ImRaii.Disabled(_mCDFService.IsApplyingMCDF))
            FileUIHelpers.DrawProjectPopup(_sceneService, _entityManager, _projectWindow, _autoSaveService, _projectSystem);
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
    }

    private void DrawBillydropSwatch()
    {
        var service = global::Brio.Game.World.FlatBackgroundService.Instance;
        if(service is null)
            return;
        var st = service.Settings;
        float size = ImGui.GetFrameHeight();
        var pos = ImGui.GetCursorScreenPos();

        using(ImRaii.Disabled(_gPoseService.IsGPosing == false))
        {
            var c = st.Color;
            var swatch = st.Enabled ? new Vector4(c, 1f) : new Vector4(c, 0.35f);
            if(ImGui.ColorButton("###billydrop_swatch", swatch,
                ImGuiColorEditFlags.NoTooltip | ImGuiColorEditFlags.AlphaPreview | ImGuiColorEditFlags.NoDragDrop,
                new Vector2(size, size)))
            {
                st.Enabled = !st.Enabled;
            }
            if(ImGui.IsItemClicked(ImGuiMouseButton.Right))
                ImGui.OpenPopup("billydrop_quick_popup");
            ImBrio.AttachToolTip(st.Enabled
                ? "BillyDrop is on\nClick: turn it off\nRight-click: change the color"
                : "BillyDrop (solid color backdrop)\nClick: turn it on\nRight-click: change the color");

            // A slash across the square while it's off.
            if(!st.Enabled)
            {
                var dl = ImGui.GetWindowDrawList();
                dl.AddLine(new Vector2(pos.X + 3, pos.Y + size - 3), new Vector2(pos.X + size - 3, pos.Y + 3),
                    ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.85f)), 2f);
            }
        }

        using(var popup = ImRaii.Popup("billydrop_quick_popup"))
        {
            if(popup.Success)
                global::Brio.UI.Widgets.World.BillydropWidget.DrawQuickPopup();
        }
    }
}

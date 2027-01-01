using Brio.Config;
using Brio.Core;
using Brio.Game.GPose;
using Brio.Input;
using Brio.IPC;
using Brio.Services;
using Brio.UI.Controls.Editors;
using Brio.UI.Windows;
using Brio.UI.Windows.Specialized;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using System;
using System.Collections.Generic;

namespace Brio.UI;

public class UIManager : IDisposable
{
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly GPoseService _gPoseService;
    private readonly ConfigurationService _configurationService;

    private readonly MainWindow _mainWindow;
    private readonly SettingsWindow _settingsWindow;
    private readonly ProjectWindow _projectWindow;
    private readonly UpdateWindow _updateWindow;
    private readonly BillyBrioWindow _billyBrioWindow;
    private readonly AutoSaveWindow _autoSaveWindow;
    private readonly MCDFWindow _mCDFWindow;
    private readonly LibraryWindow _libraryWindow;
    private readonly ActorAppearanceWindow _actorAppearanceWindow;
    private readonly ActionTimelineWindow _actionTimelineWindow;
    private readonly PosingOverlayWindow _overlayWindow;
    private readonly KeyBindPromptWindow _keyBindPromptWindow;
    private readonly PosingOverlayToolbarWindow _overlayToolbarWindow;
    private readonly PosingTransformWindow _overlayTransformWindow;
    private readonly PosingGraphicalWindow _graphicalWindow;
    private readonly CameraWindow _cameraWindow;
    private readonly LightWindow _lightWindow;
    private readonly EntitySectionWindow _entitySectionWindow;
    private readonly TimelineWindow _timelineWindow;
    private readonly ClipWindow _clipWindow;
    private readonly ReportWindow _reportWindow;

    private readonly CatalogWindow _catalogWindow;
    private readonly ReferenceImageService _referenceImageService;

    private readonly ModalManager _modalManager;

    private readonly ITextureProvider _textureProvider;
    private readonly IToastGui _toastGui;

    private readonly IFramework _framework;

    private readonly PenumbraService _penumbraService;
    private readonly GlamourerService _glamourerService;

    private readonly WindowSystem _windowSystem;

    public readonly FileDialogManager FileDialogManager = new()
    {
        AddedWindowFlags = ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoDocking,
        CustomSideBarItems = { KnownFolders.DownloadsShortcut },
    };

    private FileSearchKeeper? _searches; // what you searched for stays when you go into a folder and back

    private readonly List<Window> _hiddenWindows = [];

    public ITextureProvider TextureProvider => _textureProvider;

    public static UIManager Instance { get; private set; } = null!;

    public static bool IsOverlayWindowOpen => Instance._overlayWindow.IsOpen;
    public static bool IsPosingGraphicalWindowOpen => Instance._graphicalWindow.IsOpen;

    public static bool IsAnyPosingWindowOpen => Instance._overlayWindow.IsOpen || Instance._graphicalWindow.IsOpen;
    public static bool IsLightWindowOpen => Instance._lightWindow.IsOpen;
    public static bool IsCameraWindowOpen => Instance._cameraWindow.IsOpen;

    public bool IsActorAppearanceWindowOpen => _actorAppearanceWindow.IsOpen;
    public bool IsActorPoseWindowOpen => _graphicalWindow.IsOpen;

    public UIManager
        (
            IDalamudPluginInterface pluginInterface,
            GPoseService gPoseService,
            ConfigurationService configurationService,
            ITextureProvider textureProvider,
            IToastGui toast,
            IFramework framework,
            MainWindow mainWindow,
            SettingsWindow settingsWindow,
            UpdateWindow updateWindow,
            BillyBrioWindow billyBrioWindow,
            LibraryWindow libraryWindow,
            ProjectWindow projectWindow,
            ActorAppearanceWindow appearanceWindow,
            ActionTimelineWindow actionTimelineWindow,
            PosingOverlayWindow overlayWindow,
            KeyBindPromptWindow keyBindPromptWindow,
            PosingOverlayToolbarWindow overlayToolbarWindow,
            PosingTransformWindow overlayTransformWindow,
            PosingGraphicalWindow graphicalWindow,
            CameraWindow cameraWindow,
            AutoSaveWindow autoSaveWindow,
            MCDFWindow mCDFWindow,
            LightWindow lightWindow,
            EntitySectionWindow entitySectionWindow,
            TimelineWindow timelineWindow,
            ClipWindow clipWindow,
            ReportWindow reportWindow,
            CatalogWindow furnitureCatalogWindow,
            ScatterBrushWindow scatterBrushWindow,
            YoinkWindow yoinkWindow,
            MissingWindow missingWindow,
            StudioWindow studioWindow,
            ReferenceImageService referenceImageService,

            ModalManager modalManager,

            PenumbraService penumbraService,
            GlamourerService glamourerService
        )
    {
        Instance = this;

        _pluginInterface = pluginInterface;
        _gPoseService = gPoseService;
        _configurationService = configurationService;
        _textureProvider = textureProvider;
        _toastGui = toast;

        _mainWindow = mainWindow;
        _settingsWindow = settingsWindow;
        _libraryWindow = libraryWindow;
        _updateWindow = updateWindow;
        _billyBrioWindow = billyBrioWindow;
        _projectWindow = projectWindow;
        _actorAppearanceWindow = appearanceWindow;
        _actionTimelineWindow = actionTimelineWindow;
        _overlayWindow = overlayWindow;
        _keyBindPromptWindow = keyBindPromptWindow;
        _overlayToolbarWindow = overlayToolbarWindow;
        _overlayTransformWindow = overlayTransformWindow;
        _graphicalWindow = graphicalWindow;
        _cameraWindow = cameraWindow;
        _autoSaveWindow = autoSaveWindow;
        _mCDFWindow = mCDFWindow;
        _lightWindow = lightWindow;
        _entitySectionWindow = entitySectionWindow;
        _timelineWindow = timelineWindow;
        _clipWindow = clipWindow;
        _reportWindow = reportWindow;
        _catalogWindow = furnitureCatalogWindow;
        _referenceImageService = referenceImageService;

        _modalManager = modalManager;

        _framework = framework;

        _penumbraService = penumbraService;
        _glamourerService = glamourerService;

        _windowSystem = new(Brio.Name);

        _windowSystem.AddWindow(_mainWindow);
        _windowSystem.AddWindow(_settingsWindow);
        _windowSystem.AddWindow(_libraryWindow);
        _windowSystem.AddWindow(_projectWindow);
        _windowSystem.AddWindow(_updateWindow);
        _windowSystem.AddWindow(_billyBrioWindow);
        _windowSystem.AddWindow(_actorAppearanceWindow);
        _windowSystem.AddWindow(_actionTimelineWindow);
        _windowSystem.AddWindow(_overlayWindow);
        _windowSystem.AddWindow(_keyBindPromptWindow);
        _windowSystem.AddWindow(_overlayToolbarWindow);
        _windowSystem.AddWindow(_overlayTransformWindow);
        _windowSystem.AddWindow(_graphicalWindow);
        _windowSystem.AddWindow(_cameraWindow);
        _windowSystem.AddWindow(_autoSaveWindow);
        _windowSystem.AddWindow(_mCDFWindow);
        _windowSystem.AddWindow(_lightWindow);
        _windowSystem.AddWindow(_entitySectionWindow);
        _windowSystem.AddWindow(_timelineWindow);
        _windowSystem.AddWindow(_clipWindow);
        _windowSystem.AddWindow(_reportWindow);
        _windowSystem.AddWindow(_catalogWindow);
        _windowSystem.AddWindow(scatterBrushWindow);
        _windowSystem.AddWindow(yoinkWindow);
        _windowSystem.AddWindow(missingWindow);
        _windowSystem.AddWindow(studioWindow);

        _gPoseService.OnGPoseStateChange += OnGPoseStateChange;
        _configurationService.OnConfigurationChanged += ApplySettings;

        _pluginInterface.UiBuilder.Draw += DrawUI;
        _pluginInterface.UiBuilder.OpenConfigUi += ShowSettingsWindow;
        _pluginInterface.UiBuilder.OpenMainUi += ShowMainWindow;

        ApplySettings();
    }

    public void ToggleAppearanceWindow()
    {
        _actorAppearanceWindow.IsOpen = !_actorAppearanceWindow.IsOpen;
    }

    public void ToggleActionTimelineWindow()
    {
        _actionTimelineWindow.IsOpen = !_actionTimelineWindow.IsOpen;
    }

    public void ToggleGraphicalPosingWindow()
    {
        _graphicalWindow.IsOpen = !_graphicalWindow.IsOpen;
    }

    public void ToggleEntitySectionWindow()
    {
        _entitySectionWindow.IsOpen = !_entitySectionWindow.IsOpen;
    }

    public void ToggleClipWindow() => _clipWindow.IsOpen = !_clipWindow.IsOpen;

    public void ToggleTimelineWindow()
    {
        _timelineWindow.IsOpen = !_timelineWindow.IsOpen;
    }

    public void ToggleCatalogWindow()
    {
        _catalogWindow.IsOpen = !_catalogWindow.IsOpen;
    }

    public void ShowOtherPlaces() => _catalogWindow.ShowPlaces();
    public void ShowCreatures() => _catalogWindow.ShowCreatures();

    public void ToggleProjectWindow()
    {
        _projectWindow.IsOpen = !_projectWindow.IsOpen;
    }

    public void ToggleMCDFWindow()
    {
        _mCDFWindow.IsOpen = !_mCDFWindow.IsOpen;
    }

    public void ToggleAutoSaveWindow()
    {
        _autoSaveWindow.IsOpen = !_autoSaveWindow.IsOpen;
    }

    public void ShowSettingsWindow(int tab) => _settingsWindow.OpenOn(tab);

    public void ShowClipWindow() => Show(_clipWindow);
    public void ShowReportWindow(bool idea) => _reportWindow.Show(idea);
    public void ShowActionTimelineWindow() => Show(_actionTimelineWindow);
    public void ShowAutoSaveWindow() => Show(_autoSaveWindow);

    private static void Show(Dalamud.Interface.Windowing.Window window)
    {
        window.IsOpen = true;
        window.BringToFront();
    }

    public void ShowSettingsWindow()
    {
        _settingsWindow.IsOpen = true;
    }

    public void ShowMainWindow()
    {
        _mainWindow.IsOpen = true;
    }

    public void NotifyError(string message)
    {
        _toastGui.ShowError(message);
    }

    public void NotifyInfo(string message)
    {
        _toastGui.ShowNormal(message);
    }

    public void ToggleMainWindow() => _mainWindow.IsOpen = !_mainWindow.IsOpen;
    public void ToggleSettingsWindow() => _settingsWindow.IsOpen = !_settingsWindow.IsOpen;
    public void ToggleWelcomeWindow() => _updateWindow.IsOpen = !_updateWindow.IsOpen;
    public void ToggleOverlayWindow() => _overlayWindow.IsOpen = !_overlayWindow.IsOpen;

    private void OnGPoseStateChange(bool newState)
    {
        if(_configurationService.Configuration.Interface.OpenBrioBehavior == OpenBrioBehavior.OnGPoseEnter)
            _mainWindow.IsOpen = newState;
    }

    // While Flat Background is on, Dalamud must keep calling Draw even with the game
    // UI hidden (otherwise the background pass stops). Brio's own windows still hide.
    private bool _keepDrawingWhenHidden;

    public void SetKeepDrawingWhenHidden(bool keep)
    {
        if(_keepDrawingWhenHidden == keep)
            return;

        _keepDrawingWhenHidden = keep;
        ApplySettings();
    }

    /// <summary>
    /// You hid the game's UI, and Dalamud only still calls us for BillyDrop. For what draws outside the window list.
    /// </summary>
    public static bool HiddenWithGame => global::Brio.Game.World.FlatBackgroundRenderer.IsGameUiHidden
        && !ConfigurationService.Instance.Configuration.Interface.ShowWhenUIHidden;

    private void ApplySettings()
    {
        BrioStyle.EnableStyle = _configurationService.Configuration.Appearance.EnableBrioStyle;

        _pluginInterface.UiBuilder.DisableGposeUiHide = _configurationService.Configuration.Interface.ShowInGPose;
        _pluginInterface.UiBuilder.DisableAutomaticUiHide = _configurationService.Configuration.Interface.ShowWhenUIHidden || _keepDrawingWhenHidden;
        _pluginInterface.UiBuilder.DisableUserUiHide = _configurationService.Configuration.Interface.ShowWhenUIHidden || _keepDrawingWhenHidden;
        if(_keepDrawingWhenHidden)
            _pluginInterface.UiBuilder.DisableGposeUiHide = true;
        _pluginInterface.UiBuilder.DisableCutsceneUiHide = _configurationService.Configuration.Interface.ShowInCutscene;
    }

    private void DrawUI()
    {
        global::Brio.Core.SpeedMeter.EndFrame();
        using var speed = global::Brio.Core.SpeedMeter.Measure(global::Brio.Core.SpeedMeter.Part.Windows);

        try
        {
            BrioStyle.PushStyle();

            // Hidden UI: Dalamud only kept calling us for the flat background pass,
            // so Brio's windows stay hidden like normal.
            if(_keepDrawingWhenHidden && !_configurationService.Configuration.Interface.ShowWhenUIHidden
                && global::Brio.Game.World.FlatBackgroundRenderer.IsGameUiHidden)
                return;

            _windowSystem.Draw();
            _referenceImageService.DrawWindows();
            FileDialogManager.Draw();
            (_searches ??= new FileSearchKeeper(FileDialogManager)).Look();
            _modalManager.Draw();
            NearbyMcdfSaver.Draw();
            UpdateKeyBinds();

            if(SpawnMenu.NeedsActivation)
            {
                ImGui.OpenPopup("UnifiedSpawnMenuPopup");
            }

            SpawnMenu.DrawUnifiedSpawnMenu();

        }
        catch(Exception ex)
        {
            Brio.Log.Error($"Exception while drawing UI: {ex}");
        }
        finally
        {
            BrioStyle.PopStyle();
        }
    }

    private void UpdateKeyBinds()
    {
        if(InputManagerService.ActionKeysPressedLastFrame(InputAction.Interface_ToggleBrioWindow))
        {
            _mainWindow.IsOpen = !_mainWindow.IsOpen;
        }
        if(InputManagerService.ActionKeysPressedLastFrame(InputAction.Interface_ToggleBindPromptWindow))
        {
            _configurationService.Configuration.InputManager.ShowPromptsInGPose = !_configurationService.Configuration.InputManager.ShowPromptsInGPose;
            _configurationService.ApplyChange();
        }
        if(InputManagerService.ActionKeysPressedLastFrame(InputAction.Posing_ToggleOverlay))
        {
            _overlayWindow.IsOpen = !_overlayWindow.IsOpen;
        }
    }

    public void TemporarilyHideAllOpenWindows()
    {
        foreach(var window in _windowSystem.Windows)
        {
            if(window.IsOpen == true && window is Window win)
            {
                _hiddenWindows.Add(win);
                window.IsOpen = false;
            }
        }
    }

    public void ReopenAllTemporarilyHiddenWindows()
    {
        foreach(var window in _hiddenWindows)
        {
            // GPose ended while it played: those windows belong to GPose, so they stay closed.
            if(!_gPoseService.IsGPosing && (window != _mainWindow || _configurationService.Configuration.Interface.OpenBrioBehavior == OpenBrioBehavior.OnGPoseEnter))
                continue;
            window.IsOpen = true;
        }
        _hiddenWindows.Clear();
    }

    public void Dispose()
    {
        _gPoseService.OnGPoseStateChange -= OnGPoseStateChange;
        _configurationService.OnConfigurationChanged -= ApplySettings;
        _pluginInterface.UiBuilder.Draw -= DrawUI;
        _pluginInterface.UiBuilder.OpenConfigUi -= ShowSettingsWindow;
        _pluginInterface.UiBuilder.OpenMainUi -= ShowMainWindow;

        _mainWindow.Dispose();

        _windowSystem.RemoveAllWindows();

        Instance = null!;

        GC.SuppressFinalize(this);
    }

    public IDalamudTextureWrap LoadImage(byte[] data)
    {
        var imgTask = _textureProvider.CreateFromImageAsync(data);
        imgTask.Wait(); // TODO: Don't block
        var img = imgTask.Result;
        return img;
    }
}

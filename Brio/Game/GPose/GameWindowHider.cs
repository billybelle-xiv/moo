using Brio.Config;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using System;
using System.Collections.Generic;

namespace Brio.Game.GPose;

/// <summary>
/// BillyBrio: hides the game's own windows while in GPose (Group Pose Settings, the
/// GPose tips panel, the chat and the rest), so only BillyBrio's windows are on screen.
/// Hidden windows are switched off the same way the game hides them, so they can't be
/// clicked either. They come back when you turn it off or leave GPose.
/// </summary>
public unsafe class GameWindowHider : IDisposable
{
    private readonly IFramework _framework;
    private readonly GPoseService _gPoseService;
    private readonly ConfigurationService _configService;

    // Windows we hid -> whether they were already on screen before GPose started.
    private readonly Dictionary<nint, bool> _hidden = [];

    // Windows on screen in the normal game (outside GPose), refreshed every frame.
    private readonly HashSet<nint> _shownOutsideGPose = [];

    public int HiddenCount => _hidden.Count;

    /// <summary>
    /// While true (a BillyBrio screenshot is being taken), every game window and HUD element
    /// is hidden; they all come back when it's set back to false.
    /// </summary>
    public static volatile bool CaptureHideAll;
    private readonly HashSet<nint> _captureHidden = [];

    public GameWindowHider(IFramework framework, GPoseService gPoseService, ConfigurationService configService)
    {
        _framework = framework;
        _gPoseService = gPoseService;
        _configService = configService;

        _framework.Update += OnFrameworkUpdate;
        _gPoseService.OnGPoseStateChange += OnGPoseStateChange;
    }

    private static bool IsChat(string name) => name.StartsWith("ChatLog", StringComparison.Ordinal);

    private void OnFrameworkUpdate(IFramework framework)
    {
        var manager = RaptureAtkUnitManager.Instance();
        if(manager == null)
            return;

        var list = manager->AtkUnitManager.AllLoadedUnitsList;
        int count = Math.Min((int)list.Count, 256);

        if(!_gPoseService.IsGPosing)
        {
            // Remember what the normal game shows, so leaving GPose can put back
            // exactly that (and not GPose's own windows, which the game closes itself).
            _shownOutsideGPose.Clear();
            for(int i = 0; i < count; i++)
            {
                var addon = list.Entries[i].Value;
                if(addon != null && addon->IsVisible)
                    _shownOutsideGPose.Add((nint)addon);
            }
            return;
        }

        // Screenshot in progress: hide the whole HUD (put back right after).
        if(CaptureHideAll)
        {
            for(int i = 0; i < count; i++)
            {
                var addon = list.Entries[i].Value;
                if(addon == null || !addon->IsVisible)
                    continue;
                addon->IsVisible = false;
                _captureHidden.Add((nint)addon);
            }
            return;
        }
        if(_captureHidden.Count > 0)
        {
            for(int i = 0; i < count; i++)
            {
                var addon = list.Entries[i].Value;
                if(addon != null && _captureHidden.Contains((nint)addon))
                    addon->IsVisible = true;
            }
            _captureHidden.Clear();
        }

        var config = _configService.Configuration.Interface;
        if(!config.HideGameWindowsInGPose)
        {
            RestoreAll(onlyNormalGameWindows: false);
            return;
        }

        var screen = Dalamud.Bindings.ImGui.ImGui.GetIO().DisplaySize;
        float screenArea = Math.Max(1f, screen.X * screen.Y);

        for(int i = 0; i < count; i++)
        {
            var addon = list.Entries[i].Value;
            if(addon == null || !addon->IsVisible)
                continue;

            if(config.KeepChatWhenHidingGameWindows && IsChat(addon->NameString))
                continue;

            // Only real windows: leave full-screen layers (fades, loading screens,
            // name plates) and invisible helpers alone.
            if(!global::Brio.Game.World.FlatBackgroundRenderer.VisibleBounds(addon, out var x0, out var y0, out var x1, out var y1))
                continue;
            float area = (x1 - x0) * (y1 - y0);
            if(area > screenArea * 0.5f)
                continue;

            addon->IsVisible = false;
            _hidden[(nint)addon] = _shownOutsideGPose.Contains((nint)addon);
        }

        // Turned chat back on: show it again.
        if(config.KeepChatWhenHidingGameWindows && _hidden.Count > 0)
        {
            for(int i = 0; i < count; i++)
            {
                var addon = list.Entries[i].Value;
                if(addon != null && _hidden.ContainsKey((nint)addon) && IsChat(addon->NameString))
                {
                    addon->IsVisible = true;
                    _hidden.Remove((nint)addon);
                }
            }
        }
    }

    /// <summary>Shows the windows we hid that are still loaded.</summary>
    private void RestoreAll(bool onlyNormalGameWindows)
    {
        if(_hidden.Count == 0)
            return;

        var manager = RaptureAtkUnitManager.Instance();
        if(manager != null)
        {
            var list = manager->AtkUnitManager.AllLoadedUnitsList;
            int count = Math.Min((int)list.Count, 256);
            for(int i = 0; i < count; i++)
            {
                var addon = list.Entries[i].Value;
                if(addon == null || !_hidden.TryGetValue((nint)addon, out var wasNormal))
                    continue;
                if(onlyNormalGameWindows && !wasNormal)
                    continue;
                addon->IsVisible = true;
            }
        }

        _hidden.Clear();
    }

    private void OnGPoseStateChange(bool newState)
    {
        // Leaving GPose: bring back the normal game's windows (chat etc.);
        // GPose's own windows are closed by the game.
        if(!newState)
            RestoreAll(onlyNormalGameWindows: true);
    }

    public void Dispose()
    {
        _framework.Update -= OnFrameworkUpdate;
        _gPoseService.OnGPoseStateChange -= OnGPoseStateChange;
        RestoreAll(onlyNormalGameWindows: !_gPoseService.IsGPosing);
        GC.SuppressFinalize(this);
    }
}

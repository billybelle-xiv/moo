using Brio.Game.Camera;
using Dalamud.Bindings.ImGui;
using Dalamud.Plugin;
using FFXIVClientStructs.FFXIV.Client.UI;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace Brio.Game.GPose;

/// <summary>
/// BillyBrio: while the camera you're looking through is hard locked, the game's own GPose
/// windows (its settings: zoom, angle, filters, depth of field...) get a see-through cover
/// that catches clicks. You can still read them, but nothing in them can be changed.
/// (When the mouse is over one of our windows, the game doesn't get the click.)
/// </summary>
public unsafe class GPoseSettingsLock : IDisposable
{
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly GPoseService _gPoseService;
    private readonly VirtualCameraManager _cameras;
    private readonly HashSet<string> _logged = [];

    public GPoseSettingsLock(IDalamudPluginInterface pluginInterface, GPoseService gPoseService, VirtualCameraManager cameras)
    {
        _pluginInterface = pluginInterface;
        _gPoseService = gPoseService;
        _cameras = cameras;
        _pluginInterface.UiBuilder.Draw += OnDraw;
    }

    private static bool IsGPoseWindow(string name)
        => name.Contains("GPose", StringComparison.OrdinalIgnoreCase) || name.Contains("GroupPose", StringComparison.OrdinalIgnoreCase);

    private static bool IsEndWindow(string name)
        => name.Contains("End", StringComparison.OrdinalIgnoreCase) || name.Contains("Exit", StringComparison.OrdinalIgnoreCase);

    // Full-screen layers (the photo frame/stamp image and the like) aren't settings: never cover those.
    private static bool IsOverlayLayer(string name)
        => name.Contains("Stamp", StringComparison.OrdinalIgnoreCase) || name.Contains("Image", StringComparison.OrdinalIgnoreCase)
        || name.Contains("Frame", StringComparison.OrdinalIgnoreCase) || name.Contains("Filter", StringComparison.OrdinalIgnoreCase);

    private void OnDraw()
    {
        try
        {
            if(!_gPoseService.IsGPosing || !_cameras.IsCurrentCameraHardLocked || global::Brio.UI.UIManager.HiddenWithGame)
                return;

            var manager = RaptureAtkUnitManager.Instance();
            if(manager == null)
                return;
            var list = manager->AtkUnitManager.AllLoadedUnitsList;
            int count = Math.Min((int)list.Count, 256);
            for(int i = 0; i < count; i++)
            {
                var addon = list.Entries[i].Value;
                if(addon == null || !addon->IsVisible || addon->RootNode == null)
                    continue;
                var name = addon->NameString;
                if(!IsGPoseWindow(name) || IsEndWindow(name) || IsOverlayLayer(name))
                    continue;

                float scale = addon->Scale <= 0 ? 1f : addon->Scale;
                var pos = new Vector2(addon->X, addon->Y);
                var size = new Vector2(addon->RootNode->Width * scale, addon->RootNode->Height * scale);
                if(size.X < 4 || size.Y < 4)
                    continue;
                // Anything taking up a big part of the screen isn't a settings window either.
                var screen = ImGui.GetMainViewport().Size;
                if(size.X * size.Y > screen.X * screen.Y * 0.3f)
                    continue;
                if(_logged.Add(name))
                    Brio.Log.Info($"[Camera] Hard lock covers the game window \"{name}\".");

                ImGui.SetNextWindowPos(pos);
                ImGui.SetNextWindowSize(size);
                ImGui.SetNextWindowBgAlpha(0.35f);
                const ImGuiWindowFlags flags = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoResize
                    | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoNav
                    | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse;
                if(ImGui.Begin($"###billybrio_gpose_lock_{name}", flags | ImGuiWindowFlags.NoBringToFrontOnFocus))
                {
                    // Always underneath BillyBrio's own windows, so they stay clickable.
                    ImGuiP.BringWindowToDisplayBack(ImGuiP.GetCurrentWindow());
                    const string label = "Camera hard locked";
                    var textSize = ImGui.CalcTextSize(label);
                    ImGui.SetCursorPos(new Vector2(Math.Max(4f, (size.X - textSize.X) / 2f), 6f));
                    ImGui.TextColored(new Vector4(1f, 0.6f, 0.6f, 1f), label);
                    if(ImGui.IsWindowHovered())
                        ImGui.SetTooltip("This camera is hard locked, so the game's GPose settings can't be changed.\nUnlock it (the lock icon next to the camera, or /brio unlock) to change them again.");
                }
                ImGui.End();
            }
        }
        catch(Exception ex)
        {
            Brio.Log.Debug(ex, "[Camera] Couldn't cover the game's GPose windows.");
        }
    }

    public void Dispose()
    {
        _pluginInterface.UiBuilder.Draw -= OnDraw;
        GC.SuppressFinalize(this);
    }
}

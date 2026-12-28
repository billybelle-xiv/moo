using Brio.Capabilities.Actor;
using Brio.Entities;
using Brio.Game.GPose;
using Brio.Game.Posing;
using Brio.Input;
using Dalamud.Plugin.Services;
using System;
using System.Linq;

namespace Brio.Game.Input;

/// <summary>
/// BillyBrio's own hotkeys (rebindable in Brio's keybind settings): Grab tool on/off,
/// pause/play every actor, take the screenshot, snap the selection to the ground.
/// </summary>
public class BillyBrioHotkeys : IDisposable
{
    private readonly IFramework _framework;
    private readonly GPoseService _gPoseService;
    private readonly EntityManager _entityManager;
    private readonly PosingService _posingService;

    public static BillyBrioHotkeys? Instance { get; private set; }

    public BillyBrioHotkeys(IFramework framework, GPoseService gPoseService, EntityManager entityManager, PosingService posingService)
    {
        Instance = this;
        _framework = framework;
        _gPoseService = gPoseService;
        _entityManager = entityManager;
        _posingService = posingService;
        _framework.Update += OnUpdate;
    }

    private void OnUpdate(IFramework framework)
    {
        if(!_gPoseService.IsGPosing)
            return;

        try
        {
            if(InputManagerService.ActionKeysPressedLastFrame(InputAction.BillyBrio_GrabTool))
            {
                _posingService.GrabMode = !_posingService.GrabMode;
                Brio.PopToast(_posingService.GrabMode ? "Grab tool on" : "Grab tool off", "BillyBrio");
            }

            if(InputManagerService.ActionKeysPressedLastFrame(InputAction.BillyBrio_PauseAll))
                TogglePauseAll();

            if(InputManagerService.ActionKeysPressedLastFrame(InputAction.BillyBrio_StopTime))
                global::Brio.Game.World.WorldStop.Instance?.Toggle();

            if(InputManagerService.ActionKeysPressedLastFrame(InputAction.BillyBrio_Screenshot))
                global::Brio.Game.World.FlatBackgroundRenderer.RequestCaptureConfirmed();

            if(InputManagerService.ActionKeysPressedLastFrame(InputAction.BillyBrio_RecordClip))
                global::Brio.Game.World.Clips.ClipRecorder.Instance?.Toggle();

            if(InputManagerService.ActionKeysPressedLastFrame(InputAction.BillyBrio_PauseParticles)
                && global::Brio.Game.World.ParticleRenderer.Instance is { Settings.Enabled: true } particles)
            {
                particles.TogglePause();
                Brio.PopToast(particles.Settings.Frozen ? "PixieDot paused" : "PixieDot playing", "BillyBrio");
            }

            if(InputManagerService.ActionKeysPressedLastFrame(InputAction.BillyBrio_SnapToGround))
                SnapSelection();

            if(InputManagerService.ActionKeysPressedLastFrame(InputAction.BillyBrio_FlyTo) && !IsTyping() && !global::Brio.Game.World.FlatBackgroundRenderer.IsCapturing
                && _entityManager.SelectedEntity is { } selected && global::Brio.Game.Camera.CameraView.CanFlyTo(selected))
                global::Brio.Game.Camera.VirtualCameraManager.Instance?.FlyTo(selected);

            // Your cameras, in the order of the list. Not while you're typing a number, or in the middle of a shot.
            for(int i = 0; i < 5; i++)
                if(InputManagerService.ActionKeysPressedLastFrame(InputAction.BillyBrio_Camera1 + i) && !IsTyping() && !global::Brio.Game.World.FlatBackgroundRenderer.IsCapturing)
                    GoToCamera(i);
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "[BillyBrio] A hotkey failed.");
        }
    }

    /// <summary>Drops everything selected onto the floor under it.</summary>
    public void SnapSelection()
    {
        var targets = _entityManager.GetAllSelectedTransformables();
        int snapped = targets.Count(t => GroundSnap.Snap(t.target));
        if(snapped > 0)
            global::Brio.Core.TransformHelper.SnapshotAll(targets.Select(t => t.target));
    }

    private static unsafe bool IsTyping()
    {
        if(Dalamud.Bindings.ImGui.ImGui.GetIO().WantTextInput)
            return true;
        var ui = FFXIVClientStructs.FFXIV.Client.UI.RaptureAtkModule.Instance();
        return ui != null && ui->AtkModule.IsTextInputActive();
    }

    private void GoToCamera(int number)
    {
        if(_entityManager.RootEntity is not { } root || global::Brio.Game.Camera.VirtualCameraManager.Instance is not { } manager)
            return;
        var cameras = new System.Collections.Generic.List<global::Brio.Entities.Camera.CameraEntity>();
        void Look(global::Brio.Entities.Core.Entity entity)
        {
            if(entity is global::Brio.Entities.Camera.CameraEntity camera)
                cameras.Add(camera);
            foreach(var child in entity.Children)
                Look(child);
        }
        Look(root);
        if(number >= cameras.Count || cameras[number].VirtualCamera is not { } next || manager.CurrentCamera == next)
            return;
        manager.SelectCamera(next);
        Brio.PopToast(cameras[number].FriendlyName, "BillyBrio");
    }

    /// <summary>Anything playing: pause everyone. Everyone paused: play everyone.</summary>
    public void TogglePauseAll()
    {
        var caps = _entityManager.TryGetAllActors()
            .OrderBy(a => a.Parent is global::Brio.Entities.Actor.ActorEntity) // riders before what they ride
            .Select(a => a.TryGetCapability<ActionTimelineCapability>(out var c) ? c : null)
            .Where(c => c != null)
            .ToList();
        if(caps.Count == 0)
            return;

        bool anyPlaying = caps.Any(c => c!.SpeedMultiplier != 0f);
        foreach(var cap in caps)
        {
            if(anyPlaying)
                cap!.SetOverallSpeedOverride(0f);
            else
                cap!.ResetOverallSpeedOverride();
        }
        Brio.PopToast(anyPlaying ? "Paused all actors" : "Playing all actors", "BillyBrio");
    }

    public void Dispose()
    {
        _framework.Update -= OnUpdate;
        Instance = null;
        GC.SuppressFinalize(this);
    }
}

using Brio.Capabilities.Actor;
using Brio.Entities;
using Brio.Game.GPose;
using Brio.Game.Posing;
using Dalamud.Plugin.Services;
using System;
using System.Collections.Generic;
using GameFramework = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework;

namespace Brio.Game.World;

/// <summary>
/// BillyBrio: stops time. The game's own clock is slowed down until nothing moves any more (weather, effects,
/// passers-by, water), and what doesn't listen to that clock is held on its own: your actors, hair and cloth,
/// the time of day, BillyBrio's particles and moving lights. Cameras still work. A clip's camera move, lights and
/// particles do too, for a frozen moment you fly through.
/// </summary>
public sealed unsafe class WorldStop : IDisposable
{
    public static WorldStop? Instance { get; private set; }

    /// <summary>Time is standing still right now.</summary>
    public static bool IsOn { get; private set; }

    /// <summary>What's only frozen because time is stopped. Scenes don't save that as your own choice.</summary>
    public static bool HoldsPhysics => Instance is { _heldPhysics: true };
    public static bool HoldsTime => Instance is { _heldTime: true };
    public static bool HoldsWater => Instance is { _heldWater: true };

    /// <summary>Time goes on again (a scene is being loaded: people can't appear while it stands still).</summary>
    public static void LetGo() => Instance?.Release();

    /// <summary>You picked a time or weather while everything stood still: that's yours now, so it stays.</summary>
    public static void KeepTime() { if(Instance is { } stop) stop._heldTime = false; }
    public static void KeepWeather() { if(Instance is { } stop) stop._heldWeather = false; }

    // Never exactly zero: the game divides by it here and there, and zero means "not set".
    private const float Crawl = 0.0001f;

    private readonly IFramework _framework;
    private readonly GPoseService _gPose;
    private readonly EntityManager _entities;
    private readonly PhysicsService _physics;
    private readonly TimeService _time;
    private readonly EnvironmentService _environment;
    private readonly WorldRenderingService _rendering;

    // Only what was switched here is switched back.
    private readonly List<(ActionTimelineCapability Cap, float? Before)> _actors = [];
    private bool _heldPhysics, _heldTime, _heldWeather, _heldWater;
    private float _factorBefore;

    public WorldStop(IFramework framework, GPoseService gPose, EntityManager entities, PhysicsService physics, TimeService time, EnvironmentService environment, WorldRenderingService rendering)
    {
        Instance = this;
        _framework = framework;
        _gPose = gPose;
        _entities = entities;
        _physics = physics;
        _time = time;
        _environment = environment;
        _rendering = rendering;
        _framework.Update += OnUpdate;
        _gPose.OnGPoseStateChange += OnGPose;
    }

    public void Toggle()
    {
        if(FlatBackgroundRenderer.IsCapturing)
            return; // the shot holds things still by itself, and puts them back
        if(FlatBackgroundRenderer.IsSaving)
        {
            Brio.PopToast("Your screenshot is still being saved. Try again in a moment.", "BillyBrio");
            return;
        }
        if(IsOn)
            Release();
        else if(_gPose.IsGPosing)
            Stop();
        else
            return;
        Brio.PopToast(IsOn ? "Time stands still. You can still move the camera and pose." : "Time moves again.", "BillyBrio");
    }

    private void Stop()
    {
        var game = GameFramework.Instance();
        if(game == null)
            return;
        IsOn = true;
        _factorBefore = game->FrameDeltaFactor;
        game->FrameDeltaFactor = Crawl;

        Try("the actors", () =>
        {
            foreach(var actor in _entities.TryGetAllActors())
                if(actor.TryGetCapability<ActionTimelineCapability>(out var cap) && cap.SpeedMultiplierOverride != 0f)
                {
                    _actors.Add((cap, cap.SpeedMultiplierOverride));
                    cap.SetOverallSpeedOverride(0f);
                }
        });
        Try("hair and cloth", () => { if(!_physics.IsFreezeEnabled) _heldPhysics = _physics.FreezeEnable(); });
        Try("the time of day", () => { if(!_time.IsTimeFrozen) _time.IsTimeFrozen = _heldTime = true; });
        Try("the weather", () => { if(!_environment.WeatherOverrideEnabled) _environment.WeatherOverrideEnabled = _heldWeather = true; });
        Try("the water", () => { if(!_rendering.IsWaterFrozen) _rendering.IsWaterFrozen = _heldWater = true; });
    }

    private void Release()
    {
        if(!IsOn)
            return;
        IsOn = false;
        var game = GameFramework.Instance();
        if(game != null)
            game->FrameDeltaFactor = _factorBefore == Crawl ? 0f : _factorBefore;

        foreach(var (cap, before) in _actors)
            Try("an actor", () =>
            {
                if(!cap.Entity.IsAttached || cap.SpeedMultiplierOverride != 0f)
                    return; // gone, or you already let them play
                if(before.HasValue)
                    cap.SetOverallSpeedOverride(before.Value);
                else
                    cap.ResetOverallSpeedOverride();
            });
        _actors.Clear();
        Try("hair and cloth", () => { if(_heldPhysics && _physics.IsFreezeEnabled) _physics.FreezeRevert(); });
        Try("the time of day", () => { if(_heldTime) _time.IsTimeFrozen = false; });
        Try("the weather", () => { if(_heldWeather) _environment.WeatherOverrideEnabled = false; });
        Try("the water", () => { if(_heldWater) _rendering.IsWaterFrozen = false; });
        _heldPhysics = _heldTime = _heldWeather = _heldWater = false;
    }

    private static void Try(string what, Action action)
    {
        try
        {
            action();
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, $"[WorldStop] Couldn't switch {what}.");
        }
    }

    private void OnUpdate(IFramework framework)
    {
        if(!IsOn)
            return;
        if(!_gPose.IsGPosing)
        {
            Release();
            return;
        }
        var game = GameFramework.Instance();
        if(game != null)
            game->FrameDeltaFactor = Crawl;
    }

    private void OnGPose(bool inGPose)
    {
        if(!inGPose)
            Release(); // the real game always runs normally
    }

    public void Dispose()
    {
        _framework.Update -= OnUpdate;
        _gPose.OnGPoseStateChange -= OnGPose;
        Release();
        if(Instance == this)
            Instance = null;
    }
}

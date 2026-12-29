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
/// the time of day, BillyBrio's particles and moving lights. Cameras still work, and so does
/// a clip's camera move: a frozen moment you fly through.
/// </summary>
public sealed unsafe class WorldStop : IDisposable
{
    public static WorldStop? Instance { get; private set; }

    /// <summary>Time is standing still right now.</summary>
    public static bool IsOn { get; private set; }

    /// <summary>What's only frozen because time is stopped. Scenes don't save that as your own choice.</summary>
    public static bool HoldsPhysics => Instance is { _heldPhysics: true };
    public static bool HoldsTime => Instance is { _heldTime: true };
    public static bool HoldsWeather => Instance is { _heldWeather: true };
    public static bool HoldsWater => Instance is { _heldWater: true };

    /// <summary>Time goes on again (a scene is being loaded: people can't appear while it stands still).</summary>
    public static void LetGo()
    {
        LetGoOfShot();
        Instance?.Release();
    }

    // ---------- For a screenshot ----------
    // One screenshot is many pictures of the same moment, so water, effects, weather and passers-by have to hold still too.
    // (Your actors, hair and cloth are held by the screenshot itself.)

    /// <summary>The world is standing still for a screenshot (also between a first and a second try).</summary>
    public static bool HeldForShot { get; private set; }
    private bool _shotTime, _shotWater;
    private float _shotFactor;

    public static void HoldForShot()
    {
        if(HeldForShot || IsOn || Instance is not { } stop || !stop._gPose.IsGPosing)
            return;
        var game = GameFramework.Instance();
        if(game == null)
            return;
        HeldForShot = true;
        stop._shotFactor = game->FrameDeltaFactor;
        game->FrameDeltaFactor = Crawl;
        Try("the time of day", () => { if(!stop._time.IsTimeFrozen) stop._time.IsTimeFrozen = stop._shotTime = true; });
        Try("the water", () => { if(!stop._rendering.IsWaterFrozen) stop._rendering.IsWaterFrozen = stop._shotWater = true; });
    }

    public static void LetGoOfShot()
    {
        if(!HeldForShot)
            return;
        HeldForShot = false;
        if(Instance is not { } stop)
            return;
        var game = GameFramework.Instance();
        if(game != null)
            game->FrameDeltaFactor = stop._shotFactor == Crawl ? 0f : stop._shotFactor;
        Try("the time of day", () => { if(stop._shotTime) stop._time.IsTimeFrozen = false; });
        Try("the water", () => { if(stop._shotWater) stop._rendering.IsWaterFrozen = false; });
        stop._shotTime = stop._shotWater = false;
    }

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

    // The game's own windows fade in and out on the same clock. While time stands still, End group pose? would open
    // and stay invisible. So when a window opens or closes, or you press Escape, the clock runs for a moment.
    // Your actors, hair, weather and so on are held on their own and stay as they are.
    private readonly IAddonLifecycle _windows;
    private long _breatheUntil;

    private void Breathe(double seconds)
        => _breatheUntil = Math.Max(_breatheUntil, System.Diagnostics.Stopwatch.GetTimestamp() + (long)(seconds * System.Diagnostics.Stopwatch.Frequency));

    private void OnWindow(Dalamud.Game.Addon.Lifecycle.AddonEvent type, Dalamud.Game.Addon.Lifecycle.AddonArgTypes.AddonArgs args)
    {
        if(IsOn)
            Breathe(1.0);
    }

    private static bool QuestionIsOpen()
    {
        var windows = FFXIVClientStructs.FFXIV.Client.UI.RaptureAtkUnitManager.Instance();
        if(windows == null)
            return false;
        var question = windows->GetAddonByName("SelectYesno");
        return question != null && question->IsVisible;
    }

    public WorldStop(IFramework framework, GPoseService gPose, EntityManager entities, PhysicsService physics, TimeService time, EnvironmentService environment, WorldRenderingService rendering, IAddonLifecycle windows)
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
        _windows = windows;
        _windows.RegisterListener(Dalamud.Game.Addon.Lifecycle.AddonEvent.PostSetup, OnWindow);
        _windows.RegisterListener(Dalamud.Game.Addon.Lifecycle.AddonEvent.PreFinalize, OnWindow);
        _windows.RegisterListener(Dalamud.Game.Addon.Lifecycle.AddonEvent.PostOpen, OnWindow);
        _windows.RegisterListener(Dalamud.Game.Addon.Lifecycle.AddonEvent.PreClose, OnWindow);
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
        _breatheUntil = 0;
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
        if(HeldForShot)
        {
            if(!_gPose.IsGPosing || (!FlatBackgroundRenderer.IsCapturing && !FlatBackgroundRenderer.IsSaving))
                LetGoOfShot(); // whatever happened to it: the world never stays stuck
            else if(GameFramework.Instance() is var held && held != null)
                held->FrameDeltaFactor = Crawl;
            return;
        }
        if(!IsOn)
            return;
        if(!_gPose.IsGPosing)
        {
            Release();
            return;
        }
        if(QuestionIsOpen())
            Breathe(4.0); // and a bit longer: after Yes the picture fades out on that clock too
        else if((GetAsyncKeyState(0x1B) & 0x8000) != 0)
            Breathe(1.5);
        var game = GameFramework.Instance();
        if(game != null)
            game->FrameDeltaFactor = System.Diagnostics.Stopwatch.GetTimestamp() < _breatheUntil && !FlatBackgroundRenderer.IsCapturing
                ? (_factorBefore == Crawl ? 0f : _factorBefore) : Crawl;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    private void OnGPose(bool inGPose)
    {
        if(!inGPose)
        {
            LetGoOfShot();
            Release(); // the real game always runs normally
        }
    }

    public void Dispose()
    {
        _framework.Update -= OnUpdate;
        _windows.UnregisterListener(Dalamud.Game.Addon.Lifecycle.AddonEvent.PostSetup, OnWindow);
        _windows.UnregisterListener(Dalamud.Game.Addon.Lifecycle.AddonEvent.PreFinalize, OnWindow);
        _windows.UnregisterListener(Dalamud.Game.Addon.Lifecycle.AddonEvent.PostOpen, OnWindow);
        _windows.UnregisterListener(Dalamud.Game.Addon.Lifecycle.AddonEvent.PreClose, OnWindow);
        _gPose.OnGPoseStateChange -= OnGPose;
        LetGoOfShot();
        Release();
        if(Instance == this)
            Instance = null;
    }
}

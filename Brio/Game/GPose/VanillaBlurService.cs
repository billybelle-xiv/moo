using Brio.Config;
using Brio.Game.Posing;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.PostEffect;
using System;

namespace Brio.Game.GPose;

/// <summary>
/// BillyBrio: the game's own depth of field starts switched off in GPose. Found with the settings recorder: the box
/// in the game's GPose settings does nothing else than switch this one mark on and off.
/// </summary>
public unsafe class VanillaBlurService : IDisposable
{
    // The game's GPose settings window, and its buttons for the blur (the kind, and on or off).
    private const string SettingsWindow = "CameraSetting";
    private const int BlurKindButton = 11, BlurButton = 12;

    public static VanillaBlurService? Instance { get; private set; }

    private readonly GPoseService _gPose;
    private readonly IFramework _framework;
    private readonly IAddonLifecycle _windows;
    private readonly SkeletonService _skeletons;
    private readonly ConfigurationService _config;
    private readonly IGameConfig _gameConfig;

    private bool _keptOff, _wasOn;

    public VanillaBlurService(GPoseService gPose, IFramework framework, IAddonLifecycle windows, SkeletonService skeletons, ConfigurationService config, IGameConfig gameConfig)
    {
        Instance = this;
        (_gPose, _framework, _windows, _skeletons, _config, _gameConfig) = (gPose, framework, windows, skeletons, config, gameConfig);
        _gPose.OnGPoseStateChange += OnGPose;
        _framework.Update += OnUpdate;
        SkeletonService.LateFrame += KeepOff;
        _skeletons.SkeletonUpdateEnd += KeepOff; // (as late as we can: the game may have switched it on again)
        _windows.RegisterListener(AddonEvent.PreReceiveEvent, SettingsWindow, OnButton);
    }

    /// <summary>Is the game's own depth of field on?</summary>
    public bool On
    {
        get
        {
            var effects = PostEffectManager.Instance();
            return effects != null && !_keptOff && effects->Flags.HasFlag(PostEffectFlags.DepthOfField);
        }
        set
        {
            var effects = PostEffectManager.Instance();
            if(effects == null)
                return;
            _keptOff = !value;
            if(value)
                effects->Flags |= PostEffectFlags.DepthOfField;
            else
                KeepOff();
        }
    }

    private void OnGPose(bool inGPose)
    {
        if(inGPose)
        {
            _wasOn = false;
            _keptOff = _config.Configuration.Interface.VanillaBlurStartsOff;
            return;
        }
        LetGo();
    }

    private void OnUpdate(IFramework framework) => KeepOff();

    private void KeepOff()
    {
        if(!_keptOff || !_gPose.IsGPosing)
            return;
        var effects = PostEffectManager.Instance();
        if(effects == null || !effects->Flags.HasFlag(PostEffectFlags.DepthOfField))
            return;
        if(!_wasOn)
            Brio.Log.Debug("[Blur] The game's own depth of field is off.");
        _wasOn = true;
        effects->Flags &= ~PostEffectFlags.DepthOfField;
    }

    // You press it in the game's own window: from here on it's yours.
    private void OnButton(AddonEvent type, AddonArgs args)
    {
        if(!_keptOff || args is not AddonReceiveEventArgs { EventParam: BlurKindButton or BlurButton } pressed || (int)pressed.AtkEventType != 25) // 25 = a button was clicked
            return;
        _keptOff = false;
        _wasOn = false; // the game switches it itself now
    }

    private void LetGo()
    {
        // Only for who has it on outside GPose as well: GPose switches it on for everyone, and it mustn't stay on for you then.
        if(_wasOn && _keptOff && PostEffectManager.Instance() is var effects && effects != null
            && _gameConfig.TryGet(Dalamud.Game.Config.SystemConfigOption.DepthOfField_DX11, out bool always) && always)
            effects->Flags |= PostEffectFlags.DepthOfField;
        _keptOff = _wasOn = false;
    }

    public void Dispose()
    {
        _windows.UnregisterListener(AddonEvent.PreReceiveEvent, SettingsWindow, OnButton);
        _skeletons.SkeletonUpdateEnd -= KeepOff;
        SkeletonService.LateFrame -= KeepOff;
        _framework.Update -= OnUpdate;
        _gPose.OnGPoseStateChange -= OnGPose;
        LetGo();
        if(Instance == this)
            Instance = null;
        GC.SuppressFinalize(this);
    }
}

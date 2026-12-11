using Brio.Config;
using Brio.Game.GPose;
using Dalamud.Game.Config;
using Dalamud.Plugin.Services;
using System;

namespace Brio.Game.Core;

/// <summary>
/// BillyBrio: "Posing quality". While you pose in GPose, the game draws the 3D scene at a
/// lower resolution (its own 3D Resolution Scaling setting), so the camera moves smoothly.
/// Screenshots always switch back to 100% (and turn off dynamic resolution) for the shot,
/// and your own settings come back when you leave GPose.
/// </summary>
public class PosingQualityService : IDisposable
{
    private readonly IGameConfig _gameConfig;
    private readonly GPoseService _gPoseService;
    private readonly ConfigurationService _configurationService;
    private readonly IFramework _framework;

    private uint? _originalScale;      // your own 3D resolution scale (while BillyBrio changed it)
    private uint? _originalDynamic;    // your own dynamic resolution setting (during a screenshot)
    private bool _fullForScreenshot;

    public static PosingQualityService? Instance { get; private set; }

    public PosingQualityService(IGameConfig gameConfig, GPoseService gPoseService, ConfigurationService configurationService, IFramework framework)
    {
        _gameConfig = gameConfig;
        _gPoseService = gPoseService;
        _configurationService = configurationService;
        _framework = framework;
        Instance = this;

        _gPoseService.OnGPoseStateChange += OnGPoseStateChange;

        // The game (or BillyBrio) closed while it was lowered: put your setting back.
        _framework.RunOnFrameworkThread(() =>
        {
            var cfg = _configurationService.Configuration.Interface;
            if(!_gPoseService.IsGPosing)
            {
                if(cfg.PosingQualitySavedScale > 0)
                    SetUInt(SystemConfigOption.GraphicsRezoScale, (uint)cfg.PosingQualitySavedScale);
                if(cfg.PosingQualitySavedDynamic >= 0)
                    SetUInt(SystemConfigOption.DynamicRezoType, (uint)cfg.PosingQualitySavedDynamic);
                ClearSaved();
            }
            else
            {
                Apply();
            }
        });
    }

    /// <summary>The chosen 3D resolution while posing, in percent (100 = off).</summary>
    public int PosingPercent => _configurationService.Configuration.Interface.PosingQualityEnabled
        ? Math.Clamp(_configurationService.Configuration.Interface.PosingRenderScale, 50, 100)
        : 100;

    private void OnGPoseStateChange(bool inGPose)
    {
        if(inGPose)
            Apply();
        else
            RestoreAll();
    }

    /// <summary>Call after changing the posing quality setting.</summary>
    public void SettingChanged() => _framework.RunOnFrameworkThread(Apply);

    /// <summary>Screenshots: full 3D resolution and no dynamic resolution for the shot, then back.</summary>
    public void FullQualityForScreenshot(bool full)
    {
        _framework.RunOnFrameworkThread(() =>
        {
            _fullForScreenshot = full;
            if(full)
            {
                // Dynamic resolution would lower the shot's quality when the game gets slow
                // (and big screenshots are slow): off for the shot.
                if(_originalDynamic is null && TryGetUInt(SystemConfigOption.DynamicRezoType, out var dyn) && dyn != 0)
                {
                    _originalDynamic = dyn;
                    _configurationService.Configuration.Interface.PosingQualitySavedDynamic = (int)dyn;
                    _configurationService.Save();
                    SetUInt(SystemConfigOption.DynamicRezoType, 0);
                }
            }
            else if(_originalDynamic is uint dynBack)
            {
                SetUInt(SystemConfigOption.DynamicRezoType, dynBack);
                _originalDynamic = null;
                _configurationService.Configuration.Interface.PosingQualitySavedDynamic = -1;
                _configurationService.Save();
            }
            Apply();
        });
    }

    private void Apply()
    {
        if(!_gPoseService.IsGPosing)
            return;

        int pct = PosingPercent;
        bool wantLower = pct < 100;

        if(!wantLower && !_fullForScreenshot)
        {
            RestoreScale();
            return;
        }

        if(_originalScale is null)
        {
            if(!TryGetUInt(SystemConfigOption.GraphicsRezoScale, out var current))
                return;
            uint target = _fullForScreenshot ? 100u : (uint)pct;
            if(current == target)
                return; // nothing to change
            _originalScale = current;
            _configurationService.Configuration.Interface.PosingQualitySavedScale = (int)current;
            _configurationService.Save();
        }

        // Never lower than your own setting already is (only ever makes it cheaper while posing).
        uint own = _originalScale.Value;
        uint wanted = _fullForScreenshot ? 100u : Math.Min(own, (uint)pct);
        SetUInt(SystemConfigOption.GraphicsRezoScale, wanted);
    }

    private void RestoreScale()
    {
        if(_originalScale is uint own)
        {
            SetUInt(SystemConfigOption.GraphicsRezoScale, own);
            _originalScale = null;
            _configurationService.Configuration.Interface.PosingQualitySavedScale = 0;
            _configurationService.Save();
        }
    }

    private void RestoreAll()
    {
        _fullForScreenshot = false;
        RestoreScale();
        if(_originalDynamic is uint dyn)
        {
            SetUInt(SystemConfigOption.DynamicRezoType, dyn);
            _originalDynamic = null;
        }
        ClearSaved();
    }

    private void ClearSaved()
    {
        var cfg = _configurationService.Configuration.Interface;
        if(cfg.PosingQualitySavedScale != 0 || cfg.PosingQualitySavedDynamic != -1)
        {
            cfg.PosingQualitySavedScale = 0;
            cfg.PosingQualitySavedDynamic = -1;
            _configurationService.Save();
        }
    }

    private bool TryGetUInt(SystemConfigOption option, out uint value)
    {
        value = 0;
        try
        {
            return _gameConfig.TryGet(option, out value);
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, $"[BillyBrio] Couldn't read the game setting {option}.");
            return false;
        }
    }

    private void SetUInt(SystemConfigOption option, uint value)
    {
        try
        {
            _gameConfig.Set(option, value);
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, $"[BillyBrio] Couldn't change the game setting {option}.");
        }
    }

    public void Dispose()
    {
        _gPoseService.OnGPoseStateChange -= OnGPoseStateChange;
        try { RestoreAll(); } catch { }
        if(Instance == this)
            Instance = null;
    }
}

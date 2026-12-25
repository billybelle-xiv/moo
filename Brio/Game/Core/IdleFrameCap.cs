using Brio.Config;
using Brio.Game.Camera;
using Brio.Game.GPose;
using Dalamud.Bindings.ImGui;
using Dalamud.Plugin.Services;
using System;
using System.Diagnostics;
using System.Numerics;
using System.Threading;

namespace Brio.Game.Core;

/// <summary>
/// BillyBrio: in GPose, when the camera hasn't moved and you haven't touched the mouse or
/// keyboard for a moment, draw fewer frames (cooler, quieter PC). Full speed again the
/// moment anything changes. Never during screenshots.
/// </summary>
public unsafe class IdleFrameCap : IDisposable
{
    private readonly IFramework _framework;
    private readonly GPoseService _gPoseService;
    private readonly CameraService _cameraService;
    private readonly ConfigurationService _configService;
    private readonly IKeyState _keyState;

    private readonly Stopwatch _sinceActivity = Stopwatch.StartNew();
    private readonly Stopwatch _frame = Stopwatch.StartNew();
    private Matrix4x4 _lastView;
    private Vector2 _lastMouse;
    private Dalamud.Game.ClientState.Keys.VirtualKey[]? _keys;

    private const double IdleAfterSeconds = 1.5;

    public static bool IsCapping { get; private set; }

    public IdleFrameCap(IFramework framework, GPoseService gPoseService, CameraService cameraService, ConfigurationService configService, IKeyState keyState)
    {
        _framework = framework;
        _gPoseService = gPoseService;
        _cameraService = cameraService;
        _configService = configService;
        _keyState = keyState;
        _framework.Update += OnUpdate;
    }

    private void OnUpdate(IFramework framework)
    {
        var ui = _configService.Configuration.Interface;
        if(!ui.IdleFrameCap || !_gPoseService.IsGPosing || global::Brio.Game.World.FlatBackgroundRenderer.IsCapturing || global::Brio.Game.World.Clips.ClipClock.Active)
        {
            IsCapping = false;
            _sinceActivity.Restart();
            _frame.Restart();
            return;
        }

        try
        {
            if(SomethingChanged())
                _sinceActivity.Restart();
        }
        catch
        {
            _sinceActivity.Restart();
        }

        IsCapping = _sinceActivity.Elapsed.TotalSeconds >= IdleAfterSeconds;
        if(IsCapping)
        {
            double targetMs = 1000.0 / Math.Clamp(ui.IdleFrameCapFps, 10, 60);
            double left = targetMs - _frame.Elapsed.TotalMilliseconds;
            if(left > 1.0)
                Thread.Sleep((int)Math.Min(left, 100));
        }
        _frame.Restart();
    }

    private bool SomethingChanged()
    {
        bool changed = false;

        // The camera.
        var camera = _cameraService.GetCurrentCamera();
        if(camera != null)
        {
            var view = camera->GetViewMatrix();
            if(!NearlyEqual(view, _lastView))
                changed = true;
            _lastView = view;
        }

        // The mouse.
        var io = ImGui.GetIO();
        var mouse = io.MousePos;
        if(Vector2.DistanceSquared(mouse, _lastMouse) > 0.25f || io.MouseWheel != 0 || io.MouseWheelH != 0
            || io.MouseDown[0] || io.MouseDown[1] || io.MouseDown[2])
            changed = true;
        _lastMouse = mouse;

        // Any key held.
        foreach(var key in _keys ??= [.. _keyState.GetValidVirtualKeys()])
        {
            if(_keyState[key])
            {
                changed = true;
                break;
            }
        }

        return changed;
    }

    private static bool NearlyEqual(Matrix4x4 a, Matrix4x4 b)
    {
        const float e = 1e-5f;
        return MathF.Abs(a.M11 - b.M11) < e && MathF.Abs(a.M12 - b.M12) < e && MathF.Abs(a.M13 - b.M13) < e
            && MathF.Abs(a.M21 - b.M21) < e && MathF.Abs(a.M22 - b.M22) < e && MathF.Abs(a.M23 - b.M23) < e
            && MathF.Abs(a.M31 - b.M31) < e && MathF.Abs(a.M32 - b.M32) < e && MathF.Abs(a.M33 - b.M33) < e
            && MathF.Abs(a.M41 - b.M41) < e && MathF.Abs(a.M42 - b.M42) < e && MathF.Abs(a.M43 - b.M43) < e;
    }

    public void Dispose()
    {
        _framework.Update -= OnUpdate;
        IsCapping = false;
        GC.SuppressFinalize(this);
    }
}

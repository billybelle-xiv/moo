using Brio.Capabilities.Actor;
using Brio.Entities;
using Brio.Files;
using Brio.Game.Actor.Extensions;
using Brio.Game.Camera;
using Brio.Game.GPose;
using Brio.UI;
using Brio.UI.Controls.Editors;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using System;
using System.Diagnostics;
using System.Numerics;

namespace Brio.Game.Cutscene;

public class CutsceneManager : IDisposable
{
    private const double FRAME_STEP = 33.33333333333333;

    private readonly EntityManager _entityManager;
    private readonly GPoseService _gPoseService;
    private readonly ITargetManager _targetManager;
    private readonly IFramework _framework;

    private bool _animationStarted;
    private bool _actorsStarted;
    private bool _windowsHidden;
    public float? PlaybackFov { get; private set; }
    public string LoadedPath { get; private set; } = string.Empty;
    private bool _waiting; // the delay before the camera starts; the setting itself stays how you set it

    //

    private Vector3 BasePosition { get; set; }
    private Quaternion BaseRotation { get; set; }

    private readonly Stopwatch Stopwatch = new();

    //

    public bool CloseWindowsOnPlay = false;
    public bool StartAllActorAnimationsOnPlay = false;

    public bool IsRunning => Stopwatch.IsRunning;

    public int DelayTime = 0;
    public bool DelayStart = false;

    public int DelayAnimationTime = 0;
    public bool DelayAnimationStart = false;

    public CutsceneCameraSettings CameraSettings { get; } = new();
    public XATCameraFile? CameraPath { get; private set; }

    public CutsceneManager(GPoseService gPoseService, EntityManager entityManager, ITargetManager targetManager, IFramework framework)
    {
        _targetManager = targetManager;
        _gPoseService = gPoseService;
        _entityManager = entityManager;

        _gPoseService.OnGPoseStateChange += OnGPoseStateChange;
        _framework = framework;
    }

    public void OnGPoseStateChange(bool newState)
    {
        if(newState == false && IsRunning)
            StopPlayback();
    }

    public void StartAllActors()
    {
        _framework.RunOnFrameworkThread(() =>
        {
            foreach(var actor in _entityManager.TryGetAllActors())
            {
                if(actor.TryGetCapability<ActionTimelineCapability>(out ActionTimelineCapability? atCap))
                {
                    if(atCap is null)
                        return;

                    ActionTimelineEditor.ApplyBaseOverride(atCap, true);
                }
            }
        });
    }
    public void StopAllActors()
    {
        _framework.RunOnFrameworkThread(() =>
        {
            foreach(var actor in _entityManager.TryGetAllActors())
            {
                if(actor.TryGetCapability<ActionTimelineCapability>(out ActionTimelineCapability? atCap))
                {
                    if(atCap is null)
                        return;

                    atCap.Stop();
                }
            }
        });
    }

    public void StartPlayback()
    {
        _framework.RunOnFrameworkThread(() =>
        {
            if(IsRunning) return;
            if(CameraPath is not { CameraFrames.Count: > 1 })
            {
                Brio.NotifyError("That camera file has no movement in it.");
                return;
            }

            unsafe
            {
                IGameObject? gameObject = _targetManager.GPoseTarget;

                var nativeGameObj = gameObject == null ? null : gameObject.Native();
                if(nativeGameObj == null || nativeGameObj->DrawObject == null)
                {
                    Brio.NotifyError("Target a character first: the camera moves around them.");
                    return;
                }

                BasePosition = new Vector3(nativeGameObj->DrawObject->Object.Position.X, nativeGameObj->DrawObject->Object.Position.Y, nativeGameObj->DrawObject->Object.Position.Z);
                BaseRotation = new Quaternion(nativeGameObj->DrawObject->Object.Rotation.X, nativeGameObj->DrawObject->Object.Rotation.Y, nativeGameObj->DrawObject->Object.Rotation.Z, nativeGameObj->DrawObject->Object.Rotation.W);
            }

            // Only once it really starts, or they'd stay hidden.
            _windowsHidden = CloseWindowsOnPlay;
            if(_windowsHidden)
            {
                UIManager.Instance.TemporarilyHideAllOpenWindows();
            }

            _waiting = DelayStart;
            _animationStarted = false;
            Stopwatch.Reset();
            Stopwatch.Start();
        });
    }
    public void StopPlayback()
    {
        _framework.RunOnFrameworkThread(() =>
        {
            if(IsRunning)
            {
                if(_windowsHidden)
                {
                    UIManager.Instance.ReopenAllTemporarilyHiddenWindows();
                }

                PlaybackFov = null;
                Stopwatch.Reset();
                _animationStarted = false;
                if(_actorsStarted)
                {
                    _actorsStarted = false;
                    StopAllActors();
                }
            }
        });
    }

    public void ClearPath()
    {
        StopPlayback();
        LoadedPath = string.Empty;
        CameraPath = null;
    }

    /// <summary>Opens a camera file. False (and a message) when it isn't one.</summary>
    public bool TryLoadPath(string path)
    {
        try
        {
            // All of it at once, so the file isn't kept locked.
            using var reader = new System.IO.BinaryReader(new System.IO.MemoryStream(System.IO.File.ReadAllBytes(path)));
            var candidate = new XATCameraFile(reader);
            if(candidate.CameraFrames.Count < 2)
                throw new System.IO.InvalidDataException("No camera movement.");
            if(IsRunning) StopPlayback();
            CameraPath = candidate;
            LoadedPath = path;
            return true;
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "Couldn't read the camera file.");
            Brio.NotifyError("That isn't a camera file BillyBrio can read.");
            return false;
        }
    }

    public Matrix4x4? UpdateCamera()
    {
        if(IsRunning is false || CameraPath is null)
            return null;

        if(CameraPath.CameraFrames is not { Count: > 1 })
        {
            StopPlayback();
            return null;
        }

        if(_waiting)
        {
            if(Stopwatch.ElapsedMilliseconds > DelayTime)
            {
                _waiting = false;
                Stopwatch.Restart();
            }
            else
            {
                return null;
            }
        }

        double totalMillis = Stopwatch.ElapsedMilliseconds;

        if(_animationStarted == false && (DelayAnimationStart == false || totalMillis > DelayAnimationTime))
        {
            _animationStarted = true;

            if(StartAllActorAnimationsOnPlay)
            {
                _actorsStarted = true;
                StartAllActors();
            }
        }

        // Around again: straight to the start, without a frame of the normal camera in between.
        double duration = CameraPath.CameraFrames[^1].Frame * FRAME_STEP;
        if(CameraSettings.Loop && duration > 0)
            totalMillis %= duration;

        CameraKeyframe? previousKey = CameraPath.CameraFrames[0];
        CameraKeyframe? nextKey = null;

        foreach(var key in CameraPath.CameraFrames)
        {
            double frameStart = key.Frame * FRAME_STEP;
            if(frameStart > totalMillis)
            {
                nextKey = key;
                break;
            }
            else
            {
                previousKey = key;
            }
        }

        if(previousKey == null || nextKey == null)
        {
            StopPlayback();
            return null;
        }

        double previousFrameStart = previousKey.Frame * FRAME_STEP;
        double nextFrameStart = nextKey.Frame * FRAME_STEP;
        double blendLength = nextFrameStart - previousFrameStart;
        double pastPreviousKey = totalMillis - previousFrameStart;
        // A path that doesn't start at 0: wait at its first view (dividing by nothing lost the camera).
        float frameProgress = blendLength > 0 ? (float)Math.Clamp(pastPreviousKey / blendLength, 0, 1) : 0f;

        // First we calculate the raw position/rotation/fov based on the frame progress
        var rawPosition = Vector3.Lerp(previousKey.Position, nextKey.Position, frameProgress);
        var rawRotation = Quaternion.Lerp(previousKey.Rotation, nextKey.Rotation, frameProgress);
        float rawFoV = previousKey.FoV + (nextKey.FoV - previousKey.FoV) * frameProgress;

        // Apply the user adjustments for the position 
        var adjustedPosition = (rawPosition * CameraSettings.Scale) + CameraSettings.Offset;

        // Now we apply the rotation from the base to the raw values and get a matrix for each
        Vector3 rotatedLocalPosition = BaseRotation.RotatePosition(adjustedPosition);
        Quaternion localRotation = BaseRotation * rawRotation;
        var localRotationMatrix = Matrix4x4.CreateFromQuaternion(localRotation);
        Matrix4x4.Invert(localRotationMatrix, out Matrix4x4 invertedLocalRotationMatrix);
        var localTranslationMatrix = Matrix4x4.CreateTranslation(-rotatedLocalPosition);

        // Create a matrix with the base position
        var basePositionMatrix = Matrix4x4.CreateTranslation(-BasePosition);

        PlaybackFov = rawFoV;

        // Create the final matrix
        return basePositionMatrix * (localTranslationMatrix * invertedLocalRotationMatrix);
    }

    public void Dispose()
    {
        _gPoseService.OnGPoseStateChange -= OnGPoseStateChange;

        if(IsRunning)
            StopPlayback();

        GC.SuppressFinalize(this);
    }
}

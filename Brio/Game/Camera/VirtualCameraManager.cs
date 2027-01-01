using Brio.Config;
using Brio.Core;
using Brio.Entities;
using Brio.Entities.Camera;
using Brio.Entities.Core;
using Brio.Game.GPose;
using Brio.Game.Input;
using Brio.Input;
using Brio.Services.Models;
using Dalamud.Plugin.Services;
using Swan;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace Brio.Game.Camera;

public partial class VirtualCameraManager : IDisposable
{
    public VirtualCamera? CurrentCamera { get; private set; }
    public FreeCamValues FreeCamValues => CurrentCamera?.FreeCamValues!;

    public int CamerasCount => _createdCameras.Count;

    private readonly IServiceProvider _serviceProvider;
    private readonly GPoseService _gPoseService;
    private readonly EntityManager _entityManager;
    private readonly ConfigurationService _configurationService;

    private CameraEntity? DefaultCamera;
    private float _moveSpeed = 0.03f;
    private float DefaultMovementSpeed => _configurationService.Configuration.Interface.DefaultFreeCameraMovementSpeed;
    private float DefaultMouseSensitivity => _configurationService.Configuration.Interface.DefaultFreeCameraMouseSensitivity;

    // Lets static UI helpers (like the vertical preview fix) check portrait mode.
    public static VirtualCameraManager? Instance { get; private set; }

    /// <summary>
    /// The camera used for a project's preview picture.
    /// null = whichever camera you're looking through when you save.
    /// </summary>
    public VirtualCamera? PreviewCamera { get; set; }

    public bool IsPreviewCamera(VirtualCamera camera) => PreviewCamera == camera;

    public void TogglePreviewCamera(VirtualCamera camera)
        => PreviewCamera = PreviewCamera == camera ? null : camera;

    /// <summary>The chosen preview camera if it still exists, otherwise null.</summary>
    public VirtualCamera? GetPreviewCamera()
    {
        if(PreviewCamera is not null && !CameraExists(PreviewCamera))
            PreviewCamera = null;

        return PreviewCamera;
    }

    private bool CameraExists(VirtualCamera camera)
    {
        if(camera == GetDefaultCamera()?.VirtualCamera)
            return true;

        foreach(var entity in _createdCameras.Values)
        {
            if(entity.VirtualCamera == camera)
                return true;
        }

        return false;
    }

    /// <summary>Where actors look in Dynamic Face Control's "Camera" mode: the camera you're looking through.</summary>
    public Vector3? GetFaceTargetPosition() => CurrentCamera?.ViewPosition;

    /// <summary>
    /// Where a camera is right now. A free cam keeps its own position; any other
    /// camera only has one while you're looking through it, so this is null for those.
    /// </summary>
    public Vector3? TryGetCameraPosition(VirtualCamera camera)
    {
        if(camera == CurrentCamera)
            return camera.ViewPosition;

        if(camera.IsFreeCamera)
            return camera.Position;

        return null;
    }

    private readonly IFramework _framework;

    public VirtualCameraManager(IServiceProvider serviceProvider, GPoseService gPoseService, EntityManager entityManager, ConfigurationService configurationService, IFramework framework)
    {
        Instance = this;
        _framework = framework;
        _serviceProvider = serviceProvider;
        _gPoseService = gPoseService;
        _entityManager = entityManager;
        _configurationService = configurationService;

        _gPoseService.OnGPoseStateChange += OnGPoseStateChange;
        _framework.Update += OnFlightUpdate;
        _moveSpeed = configurationService.Configuration.Interface.DefaultFreeCameraMovementSpeed;
    }

    /// <summary>BillyBrio: /brio unlock: takes every lock (soft and hard) off every camera.</summary>
    public int UnlockAll()
    {
        int n = 0;
        var all = new System.Collections.Generic.List<CameraEntity>(_createdCameras.Values);
        if(GetDefaultCamera() is { } def && !all.Contains(def))
            all.Add(def);
        foreach(var cam in all)
        {
            if(cam.IsLocked) n++;
            cam.IsLocked = false;
            cam.HardLocked = false;
        }
        return n;
    }

    /// <summary>BillyBrio: the camera you're looking through is hard locked.</summary>
    public bool IsCurrentCameraHardLocked
    {
        get
        {
            if(CurrentCamera?.CameraID == 0)
                return GetDefaultCamera()?.HardLocked ?? false;
            if(CurrentCamera is null || !_createdCameras.TryGetValue(CurrentCamera.CameraID, out var cam))
                return false;
            return cam.HardLocked;
        }
    }

    public bool IsCurrentCameraLocked
    {
        get
        {
            if(CurrentCamera?.CameraID == 0)
                return GetDefaultCamera()?.IsLocked ?? false;

            if(_createdCameras is null || _createdCameras.Count == 0 || CurrentCamera is null)
                return false;

            return _createdCameras.TryGetValue(CurrentCamera.CameraID, out var cam) && cam.IsLocked;
        }
    }

    private readonly Vector3 Up = new(0f, 1f, 0f);

    private int _nextCameraId = 1;
    private readonly Dictionary<int, CameraEntity> _createdCameras = [];

    public List<CameraEntity> SpawnedCameraEntities => [.. _createdCameras.Values];

    public CameraEntity? SelectedCameraEntity;

    public (bool, int) CreateCamera(CameraType cameraType, bool selectCamera = true, bool targetNewInHierarch = true, VirtualCamera? virtualCamera = null)
    {
        if(cameraType == CameraType.Default)
            cameraType = virtualCamera?.IsFreeCamera == true ? CameraType.Free : CameraType.Game;
        if(cameraType is not (CameraType.Game or CameraType.Free or CameraType.Cutscene))
            return (false, -1);

        var oldCam = CurrentCamera;
        CurrentCamera?.DeactivateCamera();

        int cameraId = _nextCameraId + 1;

        var camEnt = _entityManager.CreateEntityOnEntityContainer<CameraEntity>(cameraId, cameraType);
        bool lastCameraIsFreeCam = oldCam?.IsFreeCamera ?? false;

        if(virtualCamera is null)
        {
            switch(cameraType)
            {
                case CameraType.Free:
                    camEnt.VirtualCamera.FreeCamValues.MovementSpeed = DefaultMovementSpeed;
                    camEnt.VirtualCamera.FreeCamValues.MouseSensitivity = DefaultMouseSensitivity;
                    camEnt.VirtualCamera.IsFreeCamera = true;
                    camEnt.VirtualCamera.ToFreeCam();

                    // preserve the rotation from a BrioCamera if switching to a free cam
                    if(!lastCameraIsFreeCam && oldCam is not null)
                    {
                        camEnt.VirtualCamera.Rotation = oldCam.RotationAsVector3;
                    }

                    camEnt.VirtualCamera.ActivateCamera();
                    camEnt.VirtualCamera.DeactivateCamera();
                    _createdCameras.Add(cameraId, camEnt);
                    break;
                case CameraType.Game:
                    camEnt.VirtualCamera.IsFreeCamera = false;
                    camEnt.VirtualCamera.ActivateCamera();
                    camEnt.VirtualCamera.DeactivateCamera();
                    _createdCameras.Add(cameraId, camEnt);
                    break;
                case CameraType.Cutscene:
                    camEnt.VirtualCamera.IsCutsceneCamera = true;
                    camEnt.VirtualCamera.ActivateCamera();
                    camEnt.VirtualCamera.DeactivateCamera();
                    _createdCameras.Add(cameraId, camEnt);
                    break;
                default:
                    Brio.Log.Error($"Unknown camera type: {cameraType}");
                    break;
            }
        }
        else
        {
            var id = camEnt.SetVirtualCamera(virtualCamera);

            if(_createdCameras.TryAdd(id, camEnt) == false)
            {
                _createdCameras[id] = camEnt;
            }
        }

        CurrentCamera?.ActivateCamera();


        if(targetNewInHierarch)
            _entityManager.SetSelectedEntity(camEnt);
        else if(selectCamera)
            SelectCamera(camEnt.VirtualCamera);

        _nextCameraId = cameraId;
        return (true, cameraId);
    }

    public void LoadCameraFromDTO(CameraDTO dto, CameraEntity entity)
    {
        if(dto.Camera is null)
            return;

        bool wasActive = CurrentCamera == entity.VirtualCamera;
        if(wasActive)
            CurrentCamera?.DeactivateCamera();

        bool wasPreview = IsPreviewCamera(entity.VirtualCamera);
        entity.SetVirtualCamera(dto.Camera);
        if(wasPreview)
            PreviewCamera = entity.VirtualCamera;

        // The default camera can be either kind; keep the editor in step with what was saved.
        if(entity.IsDefaultCamera && !dto.Camera.IsCutsceneCamera)
            entity.CameraType = dto.Camera.IsFreeCamera ? CameraType.Free : CameraType.Default;

        if(wasActive)
            SelectCamera(entity.VirtualCamera);
    }

    public (bool, int) CloneCamera(int cameraID)
    {
        CameraEntity? oldCameraEntity;

        if(cameraID == 0)
        {
            Brio.Log.Verbose("Cloning default camera.");

            var defaultCam = GetDefaultCamera();
            if(defaultCam == null)
            {
                Brio.Log.Error("Default camera not found.");
                return (false, -1);
            }

            oldCameraEntity = defaultCam;
        }
        else
        {
            Brio.Log.Verbose($"Cloning camera {cameraID}");

            if(!_createdCameras.TryGetValue(cameraID, out CameraEntity? oldCamEnt))
            {
                Brio.Log.Error($"Camera with ID {cameraID} not found");
                return (false, -1);
            }
            oldCameraEntity = oldCamEnt;
        }

        if(oldCameraEntity == null)
        {
            Brio.Log.Error("No camera found to clone");
            return (false, -1);
        }

        CurrentCamera?.DeactivateCamera();
        int newCameraId = _nextCameraId + 1;

        var oldCamera = oldCameraEntity.VirtualCamera;
        var newCamera = _entityManager.CreateEntityOnEntityContainer<CameraEntity>(newCameraId, oldCameraEntity.CameraType == CameraType.Default ? CameraType.Game : oldCameraEntity.CameraType);

        oldCamera.CopyPropertiesTo(newCamera.VirtualCamera);
        newCamera.VirtualCamera.Rotation = oldCamera.Rotation;
        newCamera.VirtualCamera.Dolly = oldCamera.Dolly?.Clone(); // its own copy, not a shared one
        newCamera.VirtualCamera.Frame = oldCamera.Frame?.Clone();
        newCamera.VirtualCamera.Lens = oldCamera.Lens?.Clone();

        if(oldCameraEntity.CameraType == CameraType.Free)
        {
            newCamera.VirtualCamera.Position = oldCamera.Position;
            newCamera.VirtualCamera.IsFreeCamera = true;
        }
        else
        {
            newCamera.VirtualCamera.PositionOffset = oldCamera.PositionOffset;
            newCamera.VirtualCamera.TargetOffset = oldCamera.TargetOffset; // who it's looking at
            newCamera.VirtualCamera.SelectedActorName = oldCamera.SelectedActorName;
            newCamera.VirtualCamera.Angle = oldCamera.Angle;
            newCamera.VirtualCamera.Pan = oldCamera.Pan;
        }

        _createdCameras.Add(newCameraId, newCamera);
        CurrentCamera?.ActivateCamera();
        _entityManager.SetSelectedEntity(newCamera);

        if(oldCameraEntity.CameraType == CameraType.Free)
        {
            newCamera.VirtualCamera.FreeCamValues.DelimitAngle = oldCamera.FreeCamValues.DelimitAngle;
            newCamera.VirtualCamera.FreeCamValues.Move2D = oldCamera.FreeCamValues.Move2D;
            newCamera.VirtualCamera.FreeCamValues.IsMovementEnabled = oldCamera.FreeCamValues.IsMovementEnabled;
            newCamera.VirtualCamera.FreeCamValues.MovementSpeed = oldCamera.FreeCamValues.MovementSpeed;
            newCamera.VirtualCamera.FreeCamValues.MouseSensitivity = oldCamera.FreeCamValues.MouseSensitivity;
        }
        else
        {
            newCamera.VirtualCamera.DisableCollision = oldCamera.DisableCollision;
            newCamera.VirtualCamera.DelimitCamera = oldCamera.DelimitCamera;
        }

        _nextCameraId = newCameraId;
        return (true, newCameraId);
    }

    public bool DestroyCamera(int cameraID)
    {
        if(cameraID == 0)
            return false;

        Brio.Log.Verbose("Destroying Brio camera " + cameraID);

        if(_createdCameras.TryGetValue(cameraID, out CameraEntity? camEnt))
        {
            // Only if it's the one you're looking through (or have selected): deleting another one used to throw you out of your view.
            if(_entityManager.TryGetEntity(new CameraId(0), out var defaultCamEnt) && defaultCamEnt is CameraEntity cameraEnt)
            {
                if(CurrentCamera is null || CurrentCamera == camEnt.VirtualCamera)
                    SelectCamera(cameraEnt.VirtualCamera);
                if(System.Linq.Enumerable.Contains(_entityManager.SelectedEntities, camEnt.Id))
                    _entityManager.SetSelectedEntity(defaultCamEnt);
            }
            if(PreviewCamera == camEnt.VirtualCamera)
                PreviewCamera = null;

            _entityManager.RemoveEntityFromEntityContainer(camEnt);

            // destroy the camera from the dictionary
            // prevents cameras using old camera positions/rotations
            _createdCameras.Remove(cameraID);

            return true;
        }
        return false;
    }

    public CameraEntity? GetDefaultCamera()
    {
        if(DefaultCamera is { IsAttached: true })
            return DefaultCamera;

        if(!_entityManager.TryGetEntity<CameraEntity>(new CameraId(0), out var camEntity))
        {
            return null;
        }

        return DefaultCamera = camEntity;
    }

    private int _viewRevision;

    internal void DiscardInput()
    {
        _forward = Vector3.Zero;
        _lastMousePosition = Vector2.Zero;
        _lastMoveTime = 0;
    }

    private void CancelCameraMotion()
    {
        ++_viewRevision;
        StopFlying();
        DiscardInput();
    }

    public void SelectCamera(VirtualCamera virtualCamera)
    {
        CancelCameraMotion();
        CurrentCamera?.DeactivateCamera();

        CurrentCamera = virtualCamera;

        CurrentCamera.ActivateCamera();
    }

    public void DestroyAll()
    {
        CancelCameraMotion();
        PreviewCamera = null;
        if(CurrentCamera?.CameraID != 0)
        {
            CurrentCamera?.DeactivateCamera(); // gives the game its normal zoom limits back
            CurrentCamera = null;
        }
        foreach(var item in _createdCameras.Values)
        {
            DestroyCamera(item.CameraID);
        }
        _nextCameraId = 1;
    }

    public void SelectInHierarchy(CameraEntity selectedEntity)
    {
        if(selectedEntity is not null)
            _entityManager.SetSelectedEntity(new Entities.Core.CameraId(selectedEntity.CameraID));
    }

    public IEnumerable<CameraEntity> GetAllCameras()
    {
        foreach(var item in _createdCameras.Values)
        {
            yield return item;
        }
    }

    //
    // Free Cam
    //

    public Vector3 _forward;
    public Vector2 _lastMousePosition;
    private double _lastMoveTime;

    /// <summary>
    /// BillyBrio: set while the Grab tool is dragging something, so the free camera doesn't move
    /// (Shift lifts the grabbed thing, and is also the free camera's "down" key).
    /// </summary>
    public static bool HoldFreeCamMovement
    {
        // Renewed every frame while dragging; lapses by itself if the overlay stops drawing.
        get => Environment.TickCount64 - s_holdTicks < 250;
        set => s_holdTicks = value ? Environment.TickCount64 : 0;
    }
    private static long s_holdTicks;

    internal static bool FlipAxes(float pivot)
        => MathF.Abs(MathF.IEEERemainder(pivot, MathF.Tau)) > MathF.PI / 2;

    public unsafe void Update(MouseFrame* mouseFrame)
    {
        if(mouseFrame is null || CurrentCamera is null || IsCurrentCameraLocked)
        {
            DiscardInput();
            return;
        }

        if(HoldFreeCamMovement)
        {
            DiscardInput();
            mouseFrame->ScrollValue = 0; // the wheel turns what you're dragging instead
            return;
        }

        // BillyBrio: the mouse wheel speeds the free cam up or slows it down
        // (not while the mouse is over a window, so scrolling lists still works).
        if(_configurationService.Configuration.Interface.ScrollChangesCameraSpeed && mouseFrame->ScrollValue != 0
            && !Dalamud.Bindings.ImGui.ImGui.GetIO().WantCaptureMouse)
        {
            var values = CurrentCamera.FreeCamValues;
            float speed = values.MovementSpeed > 0 ? values.MovementSpeed : DefaultMovementSpeed;
            float step = 1f + Math.Clamp(_configurationService.Configuration.Interface.ScrollCameraSpeedStep, 1f, 100f) / 100f;
            speed *= mouseFrame->ScrollValue > 0 ? step : 1f / step;
            values.MovementSpeed = Math.Clamp(speed, 0.001f, 2f);
            _moveSpeed = values.MovementSpeed;
            mouseFrame->ScrollValue = 0;
        }

        //
        // Handle mouse input
        //

        if(mouseFrame->IsKeyDown(MouseState.Right))
        {
            _lastMousePosition += mouseFrame->GetDeltaAsVector2();

            mouseFrame->HandleDelta();
        }

        //
        // Handle keyboard input
        //

        if(!FreeCamValues.IsMovementEnabled)
        {
            _forward = Vector3.Zero;
            return;
        }

        // BillyBrio: while you're typing in a text box (renaming, searching...), the keys are for
        // the text, not the camera (so Shift, W, A, S, D don't fly the camera off).
        bool typing = Dalamud.Bindings.ImGui.ImGui.GetIO().WantTextInput;
        bool CamKey(InputAction action) => !typing && InputManagerService.ActionKeysPressed(action);

        // Initialize forward and lateral movement variables
        var forwardBackward = 0;
        var leftRight = 0;
        var upDown = 0;

        // Check for forward and backward movement
        if(CamKey(InputAction.FreeCamera_Forward))
            forwardBackward -= 1;
        if(CamKey(InputAction.FreeCamera_Backward))
            forwardBackward += 1;

        // Check for lateral movement
        bool flipAxes = _configurationService.Configuration.InputManager.FlipKeyBindsPastNinety && FlipAxes(CurrentCamera.PivotRotation);
        // (Similar to XIV's Default Camera)
        if(CamKey(InputAction.FreeCamera_Left))
            if(CurrentCamera.IsFreeCamera)
                if(flipAxes)
                    leftRight += 1;
                else
                    leftRight -= 1;
            else
                leftRight += 1;

        if(CamKey(InputAction.FreeCamera_Right))
            if(CurrentCamera.IsFreeCamera)
                if(flipAxes)
                    leftRight -= 1;
                else
                    leftRight += 1;
            else
                leftRight -= 1;

        // Handle vertical movement (up and down)
        // Invert logic around the 90 degree pivot points (like lateral movement)
        if(CamKey(InputAction.FreeCamera_Up) || CamKey(InputAction.FreeCamera_UpAlt))
            if(CurrentCamera.IsFreeCamera)
                if(flipAxes)
                    upDown -= 1;
                else
                    upDown += 1;
            else
                upDown -= 1;
        else if(CamKey(InputAction.FreeCamera_Down) || CamKey(InputAction.FreeCamera_DownAlt))
            if(CurrentCamera.IsFreeCamera)
                if(flipAxes)
                    upDown += 1;
                else
                    upDown -= 1;
            else
                upDown += 1;

        _moveSpeed = FreeCamValues.MovementSpeed;
        if(CamKey(InputAction.FreeCamera_IncreaseCamMovement))
            _moveSpeed = CurrentCamera.FreeCamValues.MovementSpeed * 3;
        else if(CamKey(InputAction.FreeCamera_DecreaseCamMovement))
            _moveSpeed = CurrentCamera.FreeCamValues.MovementSpeed * 0.3f;

        // Brio's portrait handling assumes you're looking at the sideways image.
        // With the Vertical Previewer fix on, the picture is shown upright, so
        // the normal (non-portrait) controls are the ones that feel right.
        bool sidewaysPortrait = CurrentCamera.IsPortraitMode && !_configurationService.Configuration.Posing.VerticalPreviewCompat;

        if(sidewaysPortrait)
            leftRight = -leftRight;

        var inputVector = new Vector3(leftRight, upDown, forwardBackward);
        if(sidewaysPortrait)
            inputVector = Vector3.Transform(inputVector, Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2f));

        _forward = Vector3.Transform(inputVector,
            Quaternion.CreateFromYawPitchRoll(CurrentCamera!.Rotation.X, FreeCamValues.Move2D ? 0 : -CurrentCamera.Rotation.Y, CurrentCamera.Rotation.Z));
    }
    public Matrix4x4 UpdateMatrix()
    {
        if(CurrentCamera is null)
        {
            throw new NullReferenceException("CurrentCamera can not be null");
        }

        if(_flight is not null && (_forward != Vector3.Zero || _lastMousePosition.LengthSquared() > 9f))
            StopFlying();

        _lastMousePosition *= CurrentCamera.FreeCamValues.MouseSensitivity * MathHelpers.DegreesToRadians;

        // See Update(): skip the sideways remap when the image is shown upright.
        if(CurrentCamera.IsPortraitMode && !_configurationService.Configuration.Posing.VerticalPreviewCompat)
            _lastMousePosition = new Vector2(-_lastMousePosition.Y, _lastMousePosition.X);

        // BillyBrio: move by time, not by frame. Brio moved a fixed step every frame, so at a
        // lower frame rate (big scenes, BillyDrop, Custom Resolution) the camera crawled.
        // The speed setting still means the same thing: the distance per frame at 60 FPS.
        // Optional (off by default): at a low frame rate every frame then jumps further, which
        // looks choppier, so Brio's original small step per frame is the default.
        double now = System.Diagnostics.Stopwatch.GetTimestamp();
        float frames60 = 1f;
        if(_configurationService.Configuration.Interface.SteadyCameraSpeed && _lastMoveTime > 0)
            frames60 = (float)Math.Clamp((now - _lastMoveTime) / System.Diagnostics.Stopwatch.Frequency * 60.0, 0.0, 2.0); // a hitch moves 2 frames' worth at most
        _lastMoveTime = now;
        CurrentCamera.Position += _forward * _moveSpeed * frames60;

        CurrentCamera.Rotation.X -= _lastMousePosition.X;
        CurrentCamera.Rotation.Y = FreeCamValues.DelimitAngle ? CurrentCamera.Rotation.Y + _lastMousePosition.Y : Math.Clamp(CurrentCamera.Rotation.Y + _lastMousePosition.Y, -1.5f, 1.5f);

        _moveSpeed = CurrentCamera.FreeCamValues.MovementSpeed;
        _lastMousePosition = Vector2.Zero;
        _forward = Vector3.Zero;

        var lookVector = new Vector3(
            MathF.Sin(CurrentCamera.Rotation.X) * MathF.Cos(CurrentCamera.Rotation.Y),
            MathF.Sin(CurrentCamera.Rotation.Y),
            MathF.Cos(CurrentCamera.Rotation.X) * MathF.Cos(CurrentCamera.Rotation.Y));

        // Normalize the look direction
        var lookDirection = Vector3.Normalize(lookVector);
        var rightVector = Vector3.Normalize(Vector3.Cross(Up, lookDirection));
        var upVector = Vector3.Cross(lookDirection, rightVector);

        // Create the view matrix
        var matrix = new Matrix4x4
        (
            rightVector.X, upVector.X, lookDirection.X, 0.0f,
            rightVector.Y, upVector.Y, lookDirection.Y, 0.0f,
            rightVector.Z, upVector.Z, lookDirection.Z, 0.0f,

            (-CurrentCamera.Position.X * rightVector.X) - (CurrentCamera.Position.Y * rightVector.Y) - (CurrentCamera.Position.Z * rightVector.Z),
            (-CurrentCamera.Position.X * upVector.X) - (CurrentCamera.Position.Y * upVector.Y) - (CurrentCamera.Position.Z * upVector.Z),
            (-CurrentCamera.Position.X * lookDirection.X) - (CurrentCamera.Position.Y * lookDirection.Y) - (CurrentCamera.Position.Z * lookDirection.Z),
            1f
        );

        // apply the Z axis rotation
        var viewMatrix = Matrix4x4.Transform(matrix, Quaternion.CreateFromAxisAngle(Vector3.UnitZ, CurrentCamera.PivotRotation));
        return viewMatrix;
    }

    private void OnGPoseStateChange(bool newState)
    {
        if(newState == false)
        {
            DestroyAll();

            // Leave GPose with a normal camera, so next time starts fresh.
            var defaultCam = GetDefaultCamera();
            if(defaultCam is not null)
                defaultCam.VirtualCamera.Lens = null;
            if(defaultCam is not null && defaultCam.VirtualCamera.IsFreeCamera)
            {
                defaultCam.VirtualCamera.IsFreeCamera = false;
                defaultCam.VirtualCamera.Position = Vector3.Zero;
                defaultCam.CameraType = CameraType.Default;
            }
        }
        else
        {
            var defaultCam = _entityManager.GetEntity<CameraEntity>(new CameraId(0));
            if(defaultCam is not null)
            {
                defaultCam.VirtualCamera.SaveCameraState();
                SelectCamera(defaultCam.VirtualCamera);
                defaultCam.IsLocked = false;
                defaultCam.HardLocked = false;
            }

            ApplyDefaultCameraStartMode();
        }
    }

    /// <summary>
    /// Makes the default camera a free cam (if that setting is on), starting from
    /// where the normal camera is. Used on entering GPose and after Clear Scene.
    /// </summary>
    public void ApplyDefaultCameraStartMode()
    {
        if(!_configurationService.Configuration.Interface.DefaultCameraStartsAsFreeCamera)
            return;

        int revision = _viewRevision;
        // Give the game camera a couple of frames to settle at its GPose start spot.
        _framework.RunOnTick(() =>
        {
            if(!_gPoseService.IsGPosing || revision != _viewRevision)
                return;

            var defaultCam = GetDefaultCamera();
            if(defaultCam is not null && !defaultCam.VirtualCamera.IsFreeCamera)
                SetFreeCamera(defaultCam, true);
        }, delayTicks: 3);
    }

    /// <summary>
    /// Switches a camera between a Brio (orbit) camera and a free camera.
    /// The camera you switch becomes the one you're looking through, so the
    /// free cam can start exactly where the view is.
    /// </summary>
    public void SetFreeCamera(CameraEntity entity, bool free)
    {
        var camera = entity.VirtualCamera;
        if(camera.IsCutsceneCamera || camera.IsFreeCamera == free)
            return;

        if(CurrentCamera != camera)
            SelectCamera(camera);
        else
            CancelCameraMotion();

        if(free)
        {
            if(camera.FreeCamValues.MovementSpeed <= 0)
                camera.FreeCamValues.MovementSpeed = DefaultMovementSpeed;
            if(camera.FreeCamValues.MouseSensitivity <= 0)
                camera.FreeCamValues.MouseSensitivity = DefaultMouseSensitivity;

            // Start exactly where the view is, facing the same way.
            camera.Position = camera.RealPosition;
            camera.Rotation = camera.RotationAsVector3;
            camera.IsFreeCamera = true;
            entity.CameraType = CameraType.Free;
        }
        else
        {
            camera.IsFreeCamera = false;
            entity.CameraType = entity.IsDefaultCamera ? CameraType.Default : CameraType.Game;
        }

        Brio.Log.Info($"[Camera] {entity.FriendlyName} is now a {(free ? "free camera" : "Brio camera")}.");
    }

    /// <summary>
    /// Points a camera at something in the world (an actor, a prop...), centered on it,
    /// so you can always find your actors again. Free cameras are moved there too.
    /// </summary>
    public unsafe void FocusOn(CameraEntity entity, Vector3 point, string name) => FocusOn(entity, point, name, 3.5f);

    /// <summary>Like <see cref="FocusOn(CameraEntity, Vector3, string)"/>, from <paramref name="distance"/> metres away.</summary>
    public unsafe void FocusOn(CameraEntity entity, Vector3 point, string name, float distance)
    {
        var camera = entity.VirtualCamera;
        if(camera.IsCutsceneCamera)
            return;

        if(CurrentCamera != camera)
            SelectCamera(camera);
        else
            CancelCameraMotion();

        bool wasFree = camera.IsFreeCamera;
        if(wasFree)
            SetFreeCamera(entity, false);

        var brioCamera = camera.BrioCamera;
        if(brioCamera == null)
            return;

        // What the game camera orbits on its own, without Brio's offsets.
        System.Numerics.Vector3 lookAt = brioCamera->Camera.CameraBase.SceneCamera.LookAtVector;
        var orbitCenter = lookAt - (camera.PositionOffset + camera.TargetOffset);

        camera.PositionOffset = Vector3.Zero;
        camera.TargetOffset = point - orbitCenter;
        camera.Pan = Vector2.Zero;
        camera.Zoom = distance;
        camera.SelectedActorName = $"Selected: [ {name} ]";

        Brio.Log.Info($"[Camera] {entity.FriendlyName} now looks at {(global::Brio.Services.ProblemReport.Who(name))}.");

        // Give the view a moment to move, then turn the free camera back on from there.
        if(wasFree)
        {
            int revision = _viewRevision;
            _framework.RunOnTick(() =>
            {
                if(revision == _viewRevision && entity.IsAttached && CurrentCamera == camera && entity.VirtualCamera == camera)
                    SetFreeCamera(entity, true);
            }, delayTicks: 3);
        }
    }

    public void Dispose()
    {
        _framework.Update -= OnFlightUpdate;
        _gPoseService.OnGPoseStateChange -= OnGPoseStateChange;
    }
}

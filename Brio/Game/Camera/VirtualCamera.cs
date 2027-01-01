using Brio.Config;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using MessagePack;
using System;
using System.Numerics;

namespace Brio.Game.Camera;

[MessagePackObject(keyAsPropertyName: true)]
public unsafe partial class VirtualCamera
{
    private readonly Vector3 Up = new(0f, 1f, 0f);

    public VirtualCamera() { }
    public VirtualCamera(int cameraID)
    {
        CameraID = cameraID;

        SpawnPosition = BrioCamera->GetPosition();

        ResetCamera();
    }

    public FreeCamValues FreeCamValues { get; private set; } = new FreeCamValues();
    public CutsceneCamValues CutsceneCamValues { get; private set; } = new CutsceneCamValues();

    [IgnoreMember] public BrioCamera* BrioCamera => (BrioCamera*)CameraManager.Instance()->GetActiveCamera();

    [IgnoreMember]
    public unsafe bool IsOverridden => DisableCollision || DelimitCamera || PositionOffset != Vector3.Zero
            | PivotRotation != 0 | FoV != 0 | Pan != Vector2.Zero | Zoom != 2.5f; // (its own, not that of the one you're looking through)

    // (settable, so scenes and presets bring it back)
    public bool HasDelimitOverride { get => delimitCameraHasOverride; set => delimitCameraHasOverride = value; }

    [IgnoreMember] public bool IsActiveCamera { get; set; } = false;
    public bool IsFreeCamera { get; set; } = false;
    public bool IsCutsceneCamera { get; set; } = false;
    public bool IsPortraitMode { get; set; } = false; // public set so it's saved/loaded with scenes

    // BillyBrio: this camera's post frame (shape, size, position...), saved with the camera in scenes.
    public CameraFrameSettings? Frame { get; set; }

    // BillyBrio: its own depth of field, saved with it too.
    public global::Brio.Game.World.CameraLensSettings? Lens { get; set; }

    // BillyBrio: how this camera moves in clips.
    public DollySettings? Dolly { get; set; }

    [IgnoreMember] public int CameraID { get; private set; } = -1;

    public Vector3 SpawnPosition = Vector3.Zero;

    public Vector3 RealPosition => BrioCamera->GetPosition();

    // Where this camera actually views from. In free cam Brio drives the view
    // from Position, while the game camera (RealPosition) stays behind.
    [IgnoreMember] public Vector3 ViewPosition => IsFreeCamera ? Position : RealPosition;

    public Vector3 Position = Vector3.Zero;
    public Vector3 PositionOffset = Vector3.Zero;
    public Vector3 TargetOffset = Vector3.Zero;
    public Vector3 Rotation = Vector3.Zero;

    public bool IsSelectingActor => TargetOffset != Vector3.Zero;
    public string SelectedActorName = "Select an actor to track";

    public float PivotRotation
    {
        get => IsActiveCamera ? BrioCamera->Roll : (field);
        set
        {
            _ = IsActiveCamera ? (BrioCamera->Roll = field = value) : (field = value);
        }
    }

    public float Zoom
    {
        get => IsActiveCamera ? BrioCamera->Camera.Distance : (field);
        set
        {
            _ = IsActiveCamera ? (BrioCamera->Camera.Distance = field = value) : (field = value);
        }
    } = 0;

    public float FoV
    {
        get => IsActiveCamera ? BrioCamera->Zoom : (field);
        set
        {
            _ = IsActiveCamera ? (BrioCamera->Zoom = field = value) : (field = value);
        }
    } = 0;

    public Vector2 Pan
    {
        get => IsActiveCamera ? BrioCamera->Pan : (field);
        set
        {
            _ = IsActiveCamera ? (BrioCamera->Pan = field = value) : (field = value);
        }
    }
    public Vector2 Angle
    {
        get => IsActiveCamera ? BrioCamera->Angle : (field);
        set
        {
            _ = IsActiveCamera ? (BrioCamera->Angle = field = value) : (field = value);
        }
    }

    public bool DisableCollision = false;

    private Vector2? _originalZoomLimits { get; set; } = null;
    bool delimitCameraHasOverride = false;
    [IgnoreMember]
    public bool DelimitCamera
    {
        get => delimitCameraHasOverride;
        set
        {
            delimitCameraHasOverride = value;

            // The limits are the game's, shared by every camera: only touched while looking through this one.
            if(IsActiveCamera == false)
                return;

            if(value)
                DelimitCameraStart();
            else
                DelimitCameraStop();
        }
    }

    public Vector3 RotationAsVector3 => BrioCamera->RotationAsVector3;

    public Quaternion FreeCameraRotationAsQuaternion
        => Quaternion.CreateFromYawPitchRoll(Rotation.X + MathF.PI - Pan.X, Rotation.Y + Pan.Y, PivotRotation);

    private void DelimitCameraStop()
    {
        if(_originalZoomLimits.HasValue)
        {
            BrioCamera->Camera.MinDistance = _originalZoomLimits.Value.X;
            BrioCamera->Camera.MaxDistance = _originalZoomLimits.Value.Y;

            BrioCamera->Camera.Distance = Math.Clamp(BrioCamera->Camera.Distance,
                BrioCamera->Camera.MinDistance, BrioCamera->Camera.MaxDistance);

            _originalZoomLimits = null;
        }
    }
    private void DelimitCameraStart()
    {
        if(_originalZoomLimits.HasValue)
            return; // twice would remember the lifted limits as the game's own

        _originalZoomLimits = new Vector2(BrioCamera->Camera.MinDistance, BrioCamera->Camera.MaxDistance);

        BrioCamera->Camera.MinDistance = 0f;
        BrioCamera->Camera.MaxDistance = 500f;
    }

    public void ActivateCamera()
    {
        if(IsActiveCamera)
            return;

        LoadCameraState();

        IsActiveCamera = true;
        if(delimitCameraHasOverride)
            DelimitCameraStart();
    }
    public void DeactivateCamera()
    {
        if(IsActiveCamera is false)
            return;
        IsActiveCamera = false;

        SaveCameraState();
        DelimitCameraStop(); // the next camera gets the normal limits back
    }

    public unsafe void ResetCamera()
    {
        PositionOffset = Vector3.Zero;

        DisableCollision = false;
        DelimitCamera = false;

        IsPortraitMode = false;
        PivotRotation = 0;
        Zoom = 2.5f;
        FoV = 0f;
        Angle = Vector2.Zero;
        Pan = Vector2.Zero;

        SelectedActorName = "Select an actor to track";
        TargetOffset = Vector3.Zero;
    }

    public void SaveCameraState()
    {
        PivotRotation = BrioCamera->Roll;
        Zoom = BrioCamera->Camera.Distance;
        FoV = BrioCamera->Zoom;

        Angle = BrioCamera->Angle;
        Pan = BrioCamera->Pan;
    }
    public void LoadCameraState()
    {
        BrioCamera->Roll = PivotRotation;
        BrioCamera->Camera.Distance = Zoom;
        BrioCamera->Zoom = FoV;

        BrioCamera->Angle = Angle;
        BrioCamera->Pan = Pan;
    }

    public void SetCameraID(int id)
    {
        CameraID = id;
    }

    /// <summary>Level: on its side in portrait mode, so resetting the tilt there doesn't leave it crooked afterwards.</summary>
    [IgnoreMember] public float LevelPivot => IsPortraitMode ? MathF.PI / 2f : 0f;

    public void TogglePortraitMode()
    {
        IsPortraitMode = !IsPortraitMode;
        PivotRotation += IsPortraitMode ? MathF.PI / 2f : -MathF.PI / 2f;
    }

    public void ToFreeCam()
    {
        if(Position == Vector3.Zero)
            Position = RealPosition;
        IsFreeCamera = true;
    }
}

[MessagePackObject(keyAsPropertyName: true)]
public class FreeCamValues
{
    public bool IsMovementEnabled = ConfigurationService.Instance.Configuration.Posing.FreeCameraHasMovementEnabledByDefault;
    public bool Move2D = false;

    public float MouseSensitivity { get; set; } = 0f;
    public float MovementSpeed { get; set; } = 0f;

    public bool DelimitAngle = false;
}

[MessagePackObject(keyAsPropertyName: true)]
public class CutsceneCamValues
{
    public bool StartAnimationOnSelect = true;

    public Vector3 Scale = Vector3.One;
    public Vector3 Offset = Vector3.Zero;
    public bool Loop = false;
    public bool EnableFOV = true;

}

/// <summary>BillyBrio: a camera's own post frame. Saved with the camera (and so with scenes and camera presets).</summary>
[MessagePackObject(keyAsPropertyName: true)]
public class CameraFrameSettings
{
    public int Shape { get; set; }
    public int LastShape { get; set; } = 2;
    public float Size { get; set; } = 0.92f;
    public float OffsetX { get; set; }
    public float OffsetY { get; set; }
    public bool Grid { get; set; } = true;
    public int Guide { get; set; } // which lines: 0 = thirds, 1 = golden ratio, 2 = diagonals
    public bool Zoom { get; set; }

    public CameraFrameSettings Clone() => (CameraFrameSettings)MemberwiseClone();

    public static CameraFrameSettings From(InterfaceConfiguration c) => new()
    {
        Shape = c.FrameShape,
        LastShape = c.FrameLastShape,
        Size = c.FrameSize,
        OffsetX = c.FrameOffsetX,
        OffsetY = c.FrameOffsetY,
        Grid = c.FrameGrid,
        Guide = c.FrameGuide,
        Zoom = c.FrameZoom,
    };

    /// <summary>Remembered as "the frame you used last", for new cameras.</summary>
    public void CopyTo(InterfaceConfiguration c)
    {
        c.FrameShape = Shape;
        c.FrameLastShape = LastShape;
        c.FrameSize = Size;
        c.FrameOffsetX = OffsetX;
        c.FrameOffsetY = OffsetY;
        c.FrameGrid = Grid;
        c.FrameGuide = Guide;
        c.FrameZoom = Zoom;
    }
}

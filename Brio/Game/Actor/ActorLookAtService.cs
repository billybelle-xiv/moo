
//
// Some code in this file is based on and inspired from FFXIVClientStructs
// https://github.com/aers/FFXIVClientStructs/blob/5da3308ee50128f7de894793e41231f48e1a1d0c/FFXIVClientStructs/FFXIV/Client/Game/Character/LookAtContainer.cs
// https://github.com/aers/FFXIVClientStructs/blob/main/FFXIVClientStructs/FFXIV/Client/Game/Control/CharacterLookAtTargetParam.cs
//

#nullable disable

using Brio.Game.Actor.Extensions;
using Brio.Game.Camera;
using Brio.Game.GPose;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Brio.Game.Actor;

public unsafe class ActorLookAtService : IDisposable
{
    private readonly IFramework _framework;
    private readonly IObjectTable _objectTable;

    private readonly ActorRedrawService _redrawService;
    private readonly GPoseService _gPoseService;
    private readonly VirtualCameraManager _virtualCameraManager;

    private delegate* unmanaged<CharacterLookAtController*, LookAtTarget*, uint, nint, void> _updateLookAt;

    public delegate nint ActorLookAtLoopDelegate(ContainerInterface* args);
    public Hook<ActorLookAtLoopDelegate> _actorLookAtLoop = null!;

    Dictionary<ulong, LookAtDataHolder> _lookAtHandles = [];

    public ActorLookAtService(IFramework framework, IObjectTable objectTable, VirtualCameraManager virtualCameraManager, GPoseService gPoseService, ActorRedrawService redrawService, ISigScanner sigScanner, IGameInteropProvider hooks)
    {
        _framework = framework;
        _redrawService = redrawService;
        _gPoseService = gPoseService;
        _objectTable = objectTable;
        _virtualCameraManager = virtualCameraManager;

        var updateFaceTrackerAddress = sigScanner.ScanText("E8 ?? ?? ?? ?? 8B D7 48 8B CB E8 ?? ?? ?? ?? 41 ?? ?? 8B D7 48 ?? ?? 48 ?? ?? ?? ?? 48 83 ?? ?? 5F");
        _updateLookAt = (delegate* unmanaged<CharacterLookAtController*, LookAtTarget*, uint, nint, void>)updateFaceTrackerAddress;

        var actorLookAtLoopAddress = sigScanner.ScanText("E8 ?? ?? ?? ?? 48 83 C3 08 48 83 EF 01 75 CF 48 ?? ?? ?? ?? 48");
        _actorLookAtLoop = hooks.HookFromAddress<ActorLookAtLoopDelegate>(actorLookAtLoopAddress, ActorLookAtDetour);
        _actorLookAtLoop.Enable();

        _gPoseService.OnGPoseStateChange += OnGPoseStateChange;
    }

    public nint ActorLookAtDetour(ContainerInterface* args)
    {
        // The game asks for everyone around you, every frame. Only GPose's own people can be told where to look.
        if(_lookAtHandles.Count == 0 || !_gPoseService.IsGPosing || args->OwnerObject == null
            || args->OwnerObject->ObjectIndex is < ActorTableHelpers.GPoseStart - 1 or > ActorTableHelpers.GPoseEnd)
            return _actorLookAtLoop.Original(args);

        nint result = 0;
        bool asked = false;
        try
        {
            return LookAt(args, ref result, ref asked);
        }
        catch(Exception ex)
        {
            global::Brio.Core.HookGuard.Caught(ex, "turning someone's head");
            return asked ? result : _actorLookAtLoop.Original(args);
        }
    }

    // (asked: the game's own part has run. It may only do that once.)
    private nint LookAt(ContainerInterface* args, ref nint result, ref bool asked)
    {
        {
            var targetActor = _objectTable.CreateObjectReference((nint)args->OwnerObject);
            if(targetActor is not null && targetActor.IsValid() && targetActor.IsGPose()
                && ((Character*)targetActor.Address)->GameObject.DrawObject != null // hidden, or still loading
                && _lookAtHandles.TryGetValue(targetActor.GameObjectId, out LookAtDataHolder lookAtDataHolder))
            {
                LookAtSource lookAt = lookAtDataHolder.Target;

                if(lookAtDataHolder.TurnsBones)
                {
                    // BillyBrio turns the bones: the game's own look-at only has to stay out of the way.
                    lookAt.Eyes.LookAtTarget.LookMode = lookAt.Head.LookAtTarget.LookMode = lookAt.Body.LookAtTarget.LookMode = LookMode.Position;
                    AimAhead(targetActor, ref lookAt);
                }
                else if(lookAtDataHolder.TargetMode == LookAtTargetMode.Camera)
                {
                    // The camera you're looking through (free cams included), or the
                    // one marked "Actors face this camera".
                    var faceTarget = _virtualCameraManager?.GetFaceTargetPosition();

                    if(faceTarget is not Vector3 cameraPosition)
                        return _actorLookAtLoop.Original(args);

                    if(lookAtDataHolder.TargetType.HasFlag(LookAtTargetType.Eyes) && lookAtDataHolder.EyesTargetLock is false)
                        lookAt.Eyes.LookAtTarget.Position = cameraPosition;
                    if(lookAtDataHolder.TargetType.HasFlag(LookAtTargetType.Body) && lookAtDataHolder.BodyTargetLock is false)
                        lookAt.Body.LookAtTarget.Position = cameraPosition;
                    if(lookAtDataHolder.TargetType.HasFlag(LookAtTargetType.Head) && lookAtDataHolder.HeadTargetLock is false)
                        lookAt.Head.LookAtTarget.Position = cameraPosition;
                }
                else if(lookAtDataHolder.TargetMode == LookAtTargetMode.None)
                    return _actorLookAtLoop.Original(args);
                else if(lookAtDataHolder.StraightAhead)
                {
                    // BillyBrio: "straight ahead" worked out again every frame from the model's own
                    // position and rotation (tilts included), so turning the model carries it along
                    // instead of the head snapping back toward an old spot in the world.
                    AimAhead(targetActor, ref lookAt);
                }

                var lookAtController = &((Character*)targetActor.Address)->LookAt.Controller;

                ApplyLookAt(lookAtController, lookAtDataHolder, &lookAt);

                // The game's own look-at code (run by Original) aims at the game
                // camera, which can fight Brio's target (actors snapping back and
                // forth, or turning back toward the default camera).
                // Apply Brio's target again afterwards so it's the one that sticks.
                asked = true;
                result = _actorLookAtLoop.Original(args);

                if(lookAtDataHolder.TurnsBones || lookAtDataHolder.TargetMode is LookAtTargetMode.Camera or LookAtTargetMode.Position)
                    ApplyLookAt(lookAtController, lookAtDataHolder, &lookAt);

                return result;
            }
        }

        return _actorLookAtLoop.Original(args);
    }

    private static void AimAhead(IGameObject actor, ref LookAtSource lookAt)
    {
        var draw = ((Character*)actor.Address)->GameObject.DrawObject;
        if(draw == null)
            return;
        Vector3 origin = draw->Object.Position;
        var rot = new Quaternion(draw->Object.Rotation.X, draw->Object.Rotation.Y, draw->Object.Rotation.Z, draw->Object.Rotation.W);
        var ahead = origin + Vector3.Transform(new Vector3(0f, 1.5f, 20f), rot);
        lookAt.Eyes.LookAtTarget.Position = ahead;
        lookAt.Head.LookAtTarget.Position = ahead;
        lookAt.Body.LookAtTarget.Position = ahead;
    }

    private void ApplyLookAt(CharacterLookAtController* lookAtController, LookAtDataHolder lookAtDataHolder, LookAtSource* lookAt)
    {
        if(lookAtDataHolder.TurnsBones || lookAtDataHolder.TargetType.HasFlag(LookAtTargetType.Body))
            _updateLookAt(lookAtController, &lookAt->Body.LookAtTarget, 0, 0); // 0 == Body
        if(lookAtDataHolder.TurnsBones || lookAtDataHolder.TargetType.HasFlag(LookAtTargetType.Head))
            _updateLookAt(lookAtController, &lookAt->Head.LookAtTarget, 1, 0); // 1 == Head
        if(lookAtDataHolder.TurnsBones || lookAtDataHolder.TargetType.HasFlag(LookAtTargetType.Eyes))
            _updateLookAt(lookAtController, &lookAt->Eyes.LookAtTarget, 2, 0); // 2 == Eyes
    }

    public void StopLookAt(IGameObject gameobj)
    {
        if(_lookAtHandles.TryGetValue(gameobj.GameObjectId, out var obj))
        {
            obj.LookMode = LookMode.None;
            obj.TargetType = LookAtTargetType.None;
            obj.TargetMode = LookAtTargetMode.None;
        }
    }

    public void AddObjectToLook(IGameObject gameobj)
    {
        var camera = _virtualCameraManager?.CurrentCamera;

        if(camera is null)
            return;

        if(!_lookAtHandles.TryGetValue(gameobj.GameObjectId, out LookAtDataHolder obj))
        {
            obj = new LookAtDataHolder();
            _lookAtHandles.Add(gameobj.GameObjectId, obj);
        }

        obj.LookMode = LookMode.Position;
        obj.TargetType = LookAtTargetType.None;
        obj.TargetMode = LookAtTargetMode.None;
        obj.Target = new()
        {
            Body = new LookAtType
            {
                LookAtTarget = new LookAtTarget
                {
                    LookMode = LookMode.Position,
                    Position = _virtualCameraManager?.GetFaceTargetPosition() ?? camera.RealPosition
                }
            },
            Eyes = new LookAtType
            {
                LookAtTarget = new LookAtTarget
                {
                    LookMode = LookMode.Position,
                    Position = _virtualCameraManager?.GetFaceTargetPosition() ?? camera.RealPosition
                }
            },
            Head = new LookAtType
            {
                LookAtTarget = new LookAtTarget
                {
                    LookMode = LookMode.Position,
                    Position = _virtualCameraManager?.GetFaceTargetPosition() ?? camera.RealPosition
                }
            },
        };
    }

    public void RemoveObjectFromLook(IGameObject gameobj)
    {
        _lookAtHandles.Remove(gameobj.GameObjectId);
    }

    public void SetTargetType(IGameObject obj, LookAtTargetType lookAtTarget)
    {
        if(obj is not null && _lookAtHandles.TryGetValue(obj.GameObjectId, out LookAtDataHolder value))
        {
            value.TargetType = lookAtTarget;
        }
    }
    public void SetTargetMode(IGameObject obj, LookAtTargetMode lookAtTargetMode)
    {
        if(obj is not null && _lookAtHandles.TryGetValue(obj.GameObjectId, out LookAtDataHolder value))
        {
            value.TargetMode = lookAtTargetMode;
            value.StraightAhead = false;
        }
    }

    public void SetTargetLock(IGameObject obj, bool doLock, LookAtTargetType targetType, Vector3 Target)
    {
        if(obj is not null && _lookAtHandles.TryGetValue(obj.GameObjectId, out LookAtDataHolder value))
        {
            value.SetTargetLock(doLock, targetType, Target);
            value.StraightAhead = false;
        }
    }
    public unsafe void SetActorTarget(IGameObject obj, bool doLock, LookAtTargetType targetType, GameObjectId targetActorID)
    {
        if(obj is not null && _lookAtHandles.TryGetValue(obj.GameObjectId, out LookAtDataHolder value))
        {
            value.SetActorLock(doLock, targetType, targetActorID);
            value.StraightAhead = false;

            if(obj is ICharacter actor)
            {
                actor.Native()->SetTargetId(targetActorID);
            }
        }
    }

#nullable enable
    public LookAtDataHolder? GetTargetDataHolder(IGameObject obj)
    {
        if(obj is not null && _lookAtHandles.TryGetValue(obj.GameObjectId, out LookAtDataHolder? value))
        {
            return value;
        }

        return null;
    }
#nullable disable

    private void OnGPoseStateChange(bool newState)
    {
        if(newState == false)
        {
            _lookAtHandles.Clear();
        }
    }

    public void Dispose()
    {
        _actorLookAtLoop.Dispose();

        _gPoseService.OnGPoseStateChange -= OnGPoseStateChange;

        GC.SuppressFinalize(this);
    }
}

public class LookAtDataHolder
{
    /// <summary>BillyBrio: look straight ahead of the model, worked out fresh each frame (Face camera's neutral setting).</summary>
    public bool StraightAhead;
    /// <summary>BillyBrio: Dynamic Face Control turns the bones itself (see ActorDynamicPoseCapability).</summary>
    public bool TurnsBones;
    public LookAtTargetMode TargetMode;
    public LookAtTargetType TargetType;

    public LookAtSource Target;

    public LookMode LookMode
    {
        set
        {
            Target.Eyes.LookAtTarget.LookMode = value;
            Target.Head.LookAtTarget.LookMode = value;
            Target.Body.LookAtTarget.LookMode = value;
        }
    }

    public Vector3 EyesTarget { get => Target.Eyes.LookAtTarget.Position; set => Target.Eyes.LookAtTarget.Position = value; }
    public Vector3 BodyTarget { get => Target.Body.LookAtTarget.Position; set => Target.Body.LookAtTarget.Position = value; }
    public Vector3 HeadTarget { get => Target.Head.LookAtTarget.Position; set => Target.Head.LookAtTarget.Position = value; }

    public GameObjectId EyesActorTarget { get => Target.Eyes.LookAtTarget.ActorTarget; set => Target.Eyes.LookAtTarget.ActorTarget = value; }
    public GameObjectId BodyActorTarget { get => Target.Body.LookAtTarget.ActorTarget; set => Target.Body.LookAtTarget.ActorTarget = value; }
    public GameObjectId HeadActorTarget { get => Target.Head.LookAtTarget.ActorTarget; set => Target.Head.LookAtTarget.ActorTarget = value; }

    public bool EyesTargetLock;
    public bool BodyTargetLock;
    public bool HeadTargetLock;

    public bool HasActorLock;

    public bool EyesActorTargetLock;
    public bool BodyActorTargetLock;
    public bool HeadActorTargetLock;

    public void SetTargetLock(bool doLock, LookAtTargetType targetType, Vector3 Target)
    {
        LookMode = LookMode.Position;

        if(targetType.HasFlag(LookAtTargetType.Eyes))
        {
            EyesTarget = Target;
            EyesTargetLock = doLock;
        }
        if(targetType.HasFlag(LookAtTargetType.Body))
        {
            BodyTarget = Target;
            BodyTargetLock = doLock;
        }
        if(targetType.HasFlag(LookAtTargetType.Head))
        {
            HeadTarget = Target;
            HeadTargetLock = doLock;
        }
    }

    public void SetActorLock(bool doLock, LookAtTargetType targetType, GameObjectId TargetID)
    {
        LookMode = LookMode.Target;

        EyesActorTarget = TargetID;
        EyesTargetLock = doLock;
        EyesActorTargetLock = doLock;

        BodyActorTarget = TargetID;
        BodyTargetLock = doLock;
        BodyActorTargetLock = doLock;

        HeadActorTarget = TargetID;
        HeadTargetLock = doLock;
        HeadActorTargetLock = doLock;
    }
}

public enum LookAtTargetMode
{
    None,
    Target,
    Camera,
    Position
}

[Flags]
public enum LookAtTargetType
{
    None = 0,
    Body = 1,
    Head = 2,
    Eyes = 4,

    All = (Eyes | Head | Body)
}

[StructLayout(LayoutKind.Sequential)]
public struct LookAtSource
{
    public LookAtType Body;
    public LookAtType Head;
    public LookAtType Eyes;
    public LookAtType Unknown;
}

[StructLayout(LayoutKind.Explicit)]
public struct LookAtType
{
    [FieldOffset(0x30)] public LookAtTarget LookAtTarget;
}

[StructLayout(LayoutKind.Explicit)]
public struct LookAtTarget
{
    [FieldOffset(0x08)] public LookMode LookMode;
    [FieldOffset(0x10)] public Vector3 Position;
    [FieldOffset(0x10)] public GameObjectId ActorTarget;
}

public enum LookMode
{
    None = 0,
    Target = 1,
    Pivot = 2,
    Position = 3,
}

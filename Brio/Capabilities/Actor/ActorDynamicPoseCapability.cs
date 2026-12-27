using Brio.Capabilities.Posing;
using Brio.Entities;
using Brio.Entities.Actor;
using Brio.Game.Actor;
using Brio.Game.Camera;
using Brio.Game.GPose;
using Brio.Game.Posing;
using Brio.UI.Widgets.Actor;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Numerics;

namespace Brio.Capabilities.Actor;

public class ActorDynamicPoseCapability : ActorCharacterCapability
{
    private readonly ActorLookAtService _actorLookAtService;
    private readonly ActorAppearanceService _actorAppearanceService;
    private readonly GPoseService _gposeService;
    private readonly VirtualCameraManager _virtualCameraManager;
    private readonly EntityManager _entityManager;

    public VirtualCamera? Camera => _virtualCameraManager.CurrentCamera;

    public System.Numerics.Vector3? FaceTargetPosition => _virtualCameraManager.GetFaceTargetPosition();
    public bool IsEnabled { get; set; }

    public string SelectedActorName = "Select an actor to track";
    public bool IsSelectingActor;

    public EntityManager EntityManager => _entityManager;

    public ActorDynamicPoseCapability(ActorEntity parent, EntityManager entityManager, ActorLookAtService actorLookAtService, VirtualCameraManager virtualCameraManager, ActorAppearanceService actorAppearanceService, GPoseService gPoseService) : base(parent)
    {
        _actorLookAtService = actorLookAtService;
        _actorAppearanceService = actorAppearanceService;
        _gposeService = gPoseService;
        _virtualCameraManager = virtualCameraManager;
        _entityManager = entityManager;

        Widget = new ActorDynamicPoseWidget(this);
    }

    public unsafe void StartLookAt()
    {
        _actorLookAtService.AddObjectToLook(GameObject);
    }

    public unsafe void StopLookAt()
    {
        _actorLookAtService.RemoveObjectFromLook(GameObject);
        TurnBones();
    }

    public unsafe void SetMode(LookAtTargetMode lookAtTargetMode)
    {
        _actorLookAtService.SetTargetMode(GameObject, lookAtTargetMode);
        TurnBones();
    }

    public void SetTargetLock(bool doLock, LookAtTargetType targetType, Vector3 target)
    {
        _actorLookAtService.SetTargetLock(GameObject, doLock, targetType, target);
        TurnBones();
    }

    public void SetTargetType(LookAtTargetType lookAtTarget)
    {
        _actorLookAtService.SetTargetType(GameObject, lookAtTarget);
        TurnBones();
    }

    public void SetActorTarget(bool doLock, LookAtTargetType targetType, GameObjectId targetActorID)
    {
        _actorLookAtService.SetActorTarget(GameObject, doLock, targetType, targetActorID);
        TurnBones();
    }

    // ---------- BillyBrio: Dynamic Face Control turns the bones itself ----------
    // The game's own look-at doesn't show on everyone (people you yoinked, for one). This is the same
    // way Face camera does it: on top of the pose, whatever they're doing.

    private bool _turning;
    private bool _faceCamera; // Face camera is using the look-at: it does its own turning

    private void TurnBones()
    {
        if(_faceCamera)
            return;
        var data = GetData();
        var parts = FaceCameraParts.None;
        if(data is not null && data.TargetMode != LookAtTargetMode.None)
        {
            if(data.TargetType.HasFlag(LookAtTargetType.Eyes)) parts |= FaceCameraParts.Eyes;
            if(data.TargetType.HasFlag(LookAtTargetType.Head)) parts |= FaceCameraParts.Head;
            if(data.TargetType.HasFlag(LookAtTargetType.Body)) parts |= FaceCameraParts.Chest | FaceCameraParts.Waist;
        }

        var skeleton = Actor.TryGetCapability<SkeletonPosingCapability>(out var posing) ? posing.CharacterSkeleton : null;
        bool turn = parts != FaceCameraParts.None && skeleton is not null;
        if(data is not null)
            data.TurnsBones = turn;
        if(turn)
            FaceCameraAim.SetOwn(skeleton!, parts, WhereToLook);
        else if(_turning && skeleton is not null)
            FaceCameraAim.Clear(skeleton);
        _turning = turn;
    }

    private Vector3? WhereToLook(FaceCameraParts part)
    {
        if(GetData() is not { } data)
            return null;
        var (target, locked) = part switch
        {
            FaceCameraParts.Eyes => (data.Target.Eyes.LookAtTarget, data.EyesTargetLock),
            FaceCameraParts.Head => (data.Target.Head.LookAtTarget, data.HeadTargetLock),
            _ => (data.Target.Body.LookAtTarget, data.BodyTargetLock),
        };
        if(data.TargetMode == LookAtTargetMode.Camera && !locked)
            return FaceTargetPosition;
        if(target.LookMode != LookMode.Target)
            return data.TargetMode == LookAtTargetMode.Target ? null : target.Position; // no actor picked yet
        foreach(var other in _entityManager.TryGetAllActors())
            if(other != Actor && other.GameObject.GameObjectId == target.ActorTarget)
                return FaceCameraService.HeadOf(other);
        return null;
    }

    /// <summary>Bumped when something outside the Face Control widget changes it, so the widget can catch up.</summary>
    public int ExternalChangeVersion { get; private set; }

    /// <summary>Which body parts the last "Face this camera" click turned.</summary>
    public LookAtTargetType LastFaceCameraParts { get; private set; } = LookAtTargetType.Head | LookAtTargetType.Eyes;

    /// <summary>
    /// Like the game's own Face Camera: head and eyes turn to look at
    /// <paramref name="position"/> and stay there, even if the camera moves later.
    /// </summary>
    public void FaceCameraAt(Vector3 position, LookAtTargetType parts)
    {
        if(parts == LookAtTargetType.None)
            return;
        _faceCamera = true;
        try { AimAt(position, parts); }
        finally { _faceCamera = false; }
    }

    private void AimAt(Vector3 position, LookAtTargetType parts)
    {
        if(!IsEnabled || GetData() is null)
        {
            StartLookAt();
            IsEnabled = GetData() is not null;
            if(!IsEnabled)
                return;
        }

        SetMode(LookAtTargetMode.Position);
        SetTargetType(parts);
        SetTargetLock(true, LookAtTargetType.All, position);

        if(GetData() is { } data)
            data.TurnsBones = false;
        _turning = false;

        LastFaceCameraParts = parts;
        ExternalChangeVersion++;
    }

    /// <summary>Turns Dynamic Face Control back off for this actor.</summary>
    public void StopFacingCamera()
    {
        if(!IsEnabled)
            return;

        StopLookAt();
        IsEnabled = false;
        ExternalChangeVersion++;
    }

    public LookAtDataHolder? GetData()
    {
        return _actorLookAtService.GetTargetDataHolder(GameObject);
    }

    public static ActorDynamicPoseCapability? CreateIfEligible(IServiceProvider provider, ActorEntity entity)
    {
        if(entity.GameObject is IBattleChara)
            return ActivatorUtilities.CreateInstance<ActorDynamicPoseCapability>(provider, entity);

        return null;
    }

}

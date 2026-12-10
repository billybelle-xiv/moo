using Brio.Entities;
using Brio.Entities.Actor;
using Brio.Game.Actor;
using Brio.Game.Camera;
using Brio.Game.GPose;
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
    }

    public unsafe void SetMode(LookAtTargetMode lookAtTargetMode)
    {
        _actorLookAtService.SetTargetMode(GameObject, lookAtTargetMode);
    }

    public void SetTargetLock(bool doLock, LookAtTargetType targetType, Vector3 target)
    {
        _actorLookAtService.SetTargetLock(GameObject, doLock, targetType, target);
    }

    public void SetTargetType(LookAtTargetType lookAtTarget)
    {
        _actorLookAtService.SetTargetType(GameObject, lookAtTarget);
    }

    public void SetActorTarget(bool doLock, LookAtTargetType targetType, GameObjectId targetActorID)
    {
        _actorLookAtService.SetActorTarget(GameObject, doLock, targetType, targetActorID);
    }

    /// <summary>Bumped when something outside the Face Control widget changes it, so the widget can catch up.</summary>
    public int ExternalChangeVersion { get; private set; }

    /// <summary>Which body parts the last "Face this camera" click turned.</summary>
    public LookAtTargetType FaceCameraParts { get; private set; } = LookAtTargetType.Head | LookAtTargetType.Eyes;

    /// <summary>
    /// Like the game's own Face Camera: head and eyes turn to look at
    /// <paramref name="position"/> and stay there, even if the camera moves later.
    /// </summary>
    public void FaceCameraAt(Vector3 position, LookAtTargetType parts)
    {
        if(parts == LookAtTargetType.None)
            return;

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

        FaceCameraParts = parts;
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

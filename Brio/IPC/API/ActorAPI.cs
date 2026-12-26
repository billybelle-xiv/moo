using Brio.API;
using Brio.API.Interface;
using Brio.Capabilities.Actor;
using Brio.Entities;
using Brio.Entities.Core;
using Brio.Game.Actor;
using Brio.Game.Actor.Extensions;
using Brio.Game.Core;
using Brio.Game.GPose;
using Brio.MCDF.Game.Services;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;

namespace Brio.IPC.API;

public unsafe class ActorAPI(ActorSpawnService actorSpawnService, MCDFService mCDFService, IFramework framework, GPoseService gPoseService, EntityManager entityManager) : IActor
{
    private readonly MCDFService _mCDFService = mCDFService;
    private readonly GPoseService _gPoseService = gPoseService;
    private readonly ActorSpawnService _actorSpawnService = actorSpawnService;
    private readonly EntityManager _entityManager = entityManager;
    private readonly IFramework _framework = framework;

    public bool Despawn(IGameObject gameObject)
    {
        if(_gPoseService.IsGPosing == false) return false;

        return _actorSpawnService.DestroyObject(gameObject);
    }

    public bool Exists(IGameObject gameObject)
    {
        if(_gPoseService.IsGPosing == false) return false;

        return _entityManager.EntityExists(gameObject.Native());
    }

    public IGameObject[]? GetAllActors()
    {
        if(_gPoseService.IsGPosing == false) return null;

        return [.. _entityManager.TryGetAllActorsAsGameObject()];
    }

    // The work needs the game to keep going. Waiting for it on the game's own thread would freeze the game forever,
    // so there it only gets started.
    private BrioApiResult WithoutWaiting(System.Threading.Tasks.Task<BrioApiResult> work)
        => work.IsCompleted || !_framework.IsInFrameworkUpdateThread ? work.GetAwaiter().GetResult() : BrioApiResult.Success;

    public BrioApiResult LoadMCDF(IGameObject gameObject, string path)
    {
        if(_gPoseService.IsGPosing == false) return BrioApiResult.IsNotInGPose;

        if(_entityManager.TryGetEntity(gameObject.Native(), out var entity))
        {
            if(entity.TryGetCapability<ActorAppearanceCapability>(out var actorAppearanceCapability))
            {
                return WithoutWaiting(actorAppearanceCapability.LoadMCDF(path, newActorIfSelf: false));
            }
        }

        return BrioApiResult.UnknownError;
    }

    public BrioApiResult SaveMCDF(IGameObject gameObject, string path, string description)
    {
        if(_gPoseService.IsGPosing == false) return BrioApiResult.IsNotInGPose;

        if(_entityManager.TryGetEntity(gameObject.Native(), out var entity))
        {
            if(entity.TryGetCapability<ActorAppearanceCapability>(out var actorAppearanceCapability))
            {
                return WithoutWaiting(actorAppearanceCapability.SaveMcdf(path, description));
            }
        }

        return BrioApiResult.UnknownError;
    }

    public IGameObject? Spawn(global::Brio.API.Enums.SpawnFlags spawnFlags, bool selectInHierarchy, bool spawnFrozen)
    {
        if(_gPoseService.IsGPosing == false) return null;

        var flags = (SpawnFlags)(ulong)spawnFlags;

        if(_actorSpawnService.CreateCharacter(out var character, flags, disableSpawnCompanion: !flags.HasFlag(SpawnFlags.ReserveCompanionSlot)))
        {
            if(selectInHierarchy)
            {
                _entityManager.SetSelectedEntity(character);
            }

            if(spawnFrozen)
            {
                var id = new EntityId(character);
                _framework.RunUntilSatisfied(
                    () => _entityManager.EntityExists(id) && character.Native()->IsReadyToDraw(),
                    (__) =>
                    {
                        if(_entityManager.TryGetEntity(id, out var entity))
                        {
                            if(entity.TryGetCapability<ActionTimelineCapability>(out var actionTimeline))
                            {
                                actionTimeline.SetOverallSpeedOverride(0);
                            }
                        }
                    },
                    100,
                    dontStartFor: 2
                );
            }

            return character;
        }

        return null;
    }
}

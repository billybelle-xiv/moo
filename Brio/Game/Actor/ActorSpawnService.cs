using Brio.Entities;
using Brio.Entities.Actor;
using Brio.Entities.Core;
using Brio.Game.Actor.Extensions;
using Brio.Game.Core;
using Brio.Game.GPose;
using Brio.Game.Posing;
using Brio.Game.Types;
using Brio.IPC;
using Brio.Services;
using Brio.Services.MediatorMessages;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

using CharacterCopyFlags = FFXIVClientStructs.FFXIV.Client.Game.Character.CharacterSetupContainer.CopyFlags;
using ClientObjectManager = FFXIVClientStructs.FFXIV.Client.Game.Object.ClientObjectManager;
using NativeCharacter = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;
using StructsObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace Brio.Game.Actor;

public class ActorSpawnService : MediatorSubscriberBase
{
    private readonly ObjectMonitorService _monitorService;
    private readonly IObjectTable _objectTable;
    private readonly IClientState _clientState;
    private readonly IFramework _framework;
    private readonly IServiceProvider _serviceProvider;
    private readonly GPoseService _gPoseService;
    private readonly ActorRedrawService _actorRedrawService;
    private readonly GlamourerService _glamourerService;
    private readonly TargetService _targetService;
    private readonly EntityManager _entityManager;
    private readonly PosingService _posingService;
    private readonly ActorAppearanceService _actorAppearanceService;
    private readonly CustomizePlusService _customizePlusService;
    private readonly ActorLookAtService _actorLookAtService;
    private readonly CharacterHandlerService _characterHandlerService;

    private readonly Dictionary<ushort, SpawnFlags> _createdIndexes = [];

    public unsafe ActorSpawnService(Mediator mediator, ObjectMonitorService monitorService, CustomizePlusService customizePlusService, ActorLookAtService actorLookAtService, CharacterHandlerService characterHandlerService,
        ActorAppearanceService actorAppearanceService, PosingService posingService, GlamourerService glamourerService,
        EntityManager entityManager, IObjectTable objectTable, IClientState clientState, IServiceProvider serviceProvider, IFramework framework,
        GPoseService gPoseService, ActorRedrawService actorRedrawService, TargetService targetService) : base(mediator)
    {
        _monitorService = monitorService;
        _objectTable = objectTable;
        _clientState = clientState;
        _serviceProvider = serviceProvider;
        _framework = framework;
        _gPoseService = gPoseService;
        _actorRedrawService = actorRedrawService;
        _glamourerService = glamourerService;
        _targetService = targetService;
        _entityManager = entityManager;
        _posingService = posingService;
        _actorAppearanceService = actorAppearanceService;
        _customizePlusService = customizePlusService;

        _actorLookAtService = actorLookAtService;
        _characterHandlerService = characterHandlerService;

        _monitorService.CharacterDestroyed += OnCharacterDestroyed;
        _gPoseService.OnGPoseStateChange += OnGPoseStateChanged;
        _clientState.TerritoryChanged += OnTerritoryChanged;
    }

    public unsafe void AddFromWorld(IGameObject go)
    {
        if(go.Native()->IsCharacter())
        {
            if(_entityManager.TryGetEntity(new EntityId(go), out var entity))
            {

            }
            else
            {
                entity = ActivatorUtilities.CreateInstance<ActorEntity>(_serviceProvider, go);
                entity.SetSpawnFlags(SpawnFlags.WorldActor);
                _entityManager.AttachEntity(entity, _entityManager.EntityManagerContainer, true);

                _gPoseService.AddCharacterToGPose((ICharacter)go);
            }
        }
    }

    public bool CreateCharacter([MaybeNullWhen(false)] out ICharacter outCharacter, SpawnFlags flags = SpawnFlags.Default, bool disableSpawnCompanion = false)
    {
        outCharacter = null;

        var localPlayer = _objectTable.LocalPlayer;
        if(localPlayer != null)
        {
            if(CloneCharacter(localPlayer, out outCharacter, flags, disableSpawnCompanion: disableSpawnCompanion))
            {
                return true;
            }
        }

        return false;
    }

    public unsafe bool CloneCharacter(ICharacter sourceCharacter, [MaybeNullWhen(false)] out ICharacter outCharacter, SpawnFlags flags = SpawnFlags.Default, bool disableSpawnCompanion = false)
    {
        outCharacter = null;

        CharacterCopyFlags copyFlags = CharacterCopyFlags.WeaponHiding;

        bool hasCompanion = sourceCharacter.HasSpawnedCompanion();
        if(disableSpawnCompanion == false && hasCompanion)
        {
            flags |= SpawnFlags.ReserveCompanionSlot;
            copyFlags |= CharacterCopyFlags.Companion | CharacterCopyFlags.Ornament | CharacterCopyFlags.Mount;
        }

        if(flags.HasFlag(SpawnFlags.CopyPosition))
            copyFlags |= CharacterCopyFlags.Position;


        if(CreateEmptyCharacter(out outCharacter, flags))
        {

            var sourceNative = sourceCharacter.Native();
            var targetNative = outCharacter.Native();

            // This double copy from self is needed for some tools like Penumbra/Glamourer.
            // We first copy the real source, then we copy ourselves onto ourselves.
            targetNative->CharacterSetup.CopyFromCharacter(sourceCharacter.Native(), copyFlags);
            targetNative->CharacterSetup.CopyFromCharacter(outCharacter.Native(), CharacterCopyFlags.None);

            // Copy position if requested
            if(flags.HasFlag(SpawnFlags.CopyPosition))
            {
                var position = sourceNative->GameObject.Position;
                var rotation = sourceNative->GameObject.Rotation;

                // TODO: This is only needed for Anamnesis and Ktisis. 
                if(sourceNative->GameObject.DrawObject != null && sourceNative->GameObject.DrawObject->IsVisible)
                {
                    // TODO: This is weird if you are mounted
                    position = sourceNative->GameObject.DrawObject->Object.Position;
                }

                // BillyBrio: in front of the camera, on the floor, facing it (unless turned off).
                if(flags.HasFlag(SpawnFlags.InFrontOfCamera) && TryInFrontOfCamera(new System.Numerics.Vector3(position.X, position.Y, position.Z), out var front, out var facing))
                {
                    position.X = front.X;
                    position.Y = front.Y;
                    position.Z = front.Z;
                    rotation = facing;
                }

                targetNative->GameObject.DefaultPosition = position;
                targetNative->GameObject.Position = position;
                targetNative->GameObject.Rotation = rotation;
                targetNative->GameObject.DefaultRotation = rotation;
            }

            // Start drawing
            _actorRedrawService.DrawWhenReady(outCharacter);

            if(disableSpawnCompanion == false && hasCompanion)
            {
                // We need to wait for the companion to be ready before we can draw it.
                var companion = _objectTable.CreateObjectReference((nint)targetNative->ChildObject);
                if(companion != null)
                    _actorRedrawService.DrawWhenReady(companion);
            }

            Mediator.Publish(new ActorSpawnedMessage(outCharacter));

            return true;
        }

        return false;
    }

    /// <summary>
    /// About 3 m in front of the current GPose camera, dropped onto the floor below, turned to
    /// face the camera. False if there's no camera (or the option is off).
    /// </summary>
    internal static unsafe bool TryInFrontOfCamera(System.Numerics.Vector3 fallback, out System.Numerics.Vector3 position, out float rotation)
    {
        position = fallback;
        rotation = 0;
        try
        {
            if(global::Brio.Config.ConfigurationService.Instance?.Configuration.Interface.SpawnInFrontOfCamera != true)
                return false;
            if(!global::Brio.Brio.TryGetService<global::Brio.Game.Camera.CameraService>(out var cameraService))
                return false;
            var camera = cameraService.GetCurrentCamera();
            if(camera == null)
                return false;

            var scene = &camera->Camera.CameraBase.SceneCamera;
            System.Numerics.Vector3 camPos = new(scene->Position.X, scene->Position.Y, scene->Position.Z);
            System.Numerics.Vector3 lookAt = new(scene->LookAtVector.X, scene->LookAtVector.Y, scene->LookAtVector.Z);
            var forward = lookAt - camPos;
            forward.Y = 0;
            if(forward.LengthSquared() < 1e-6f)
                return false;
            forward = System.Numerics.Vector3.Normalize(forward);

            var spot = camPos + forward * 3f;
            // Stand on whatever is below (floor, stairs, a table top); else at the camera's
            // height minus a typical eye height, but never under the old spot's floor level.
            if(global::Brio.Game.Posing.GroundSnap.FloorBelow(spot, lookFromAbove: 1.0f, maxDrop: 20f) is float floor)
                spot.Y = floor;
            else
                spot.Y = MathF.Max(camPos.Y - 1.5f, fallback.Y);

            position = spot;
            rotation = MathF.Atan2(-forward.X, -forward.Z); // face back toward the camera
            return true;
        }
        catch(Exception ex)
        {
            Brio.Log.Debug(ex, "[Spawn] Couldn't work out the spot in front of the camera.");
            return false;
        }
    }

    /// <param name="hideYou">
    /// BillyBrio: also hide your own GPose character (a scene load that shows only what the scene has).
    /// Your character is never deleted: it's the game's, and BillyBrio can't remove it.
    /// </param>
    public void ClearAll(bool hideYou = false)
    {
        if(AnyGPoseActorStillLoading(out var loadingName))
        {
            Brio.Log.Info($"[Clear] Skipped destroying all: {ProblemReport.Who(loadingName)} is still loading.");
            Brio.PopToast($"{loadingName} is still loading. Give it a moment, then try again.", "Brio", Dalamud.Interface.ImGuiNotification.NotificationType.Warning);
            return;
        }

        for(int i = ActorTableHelpers.GPoseStart; i <= ActorTableHelpers.GPoseEnd; i++)
        {
            var obj = _objectTable[i];
            if(obj == null)
                continue;

            // Your own GPose character: never "destroyed" (that silently does nothing and left you
            // standing in every loaded scene). Hidden when the scene should show only its own people.
            if(IsYou(obj))
            {
                if(hideYou && global::Brio.Brio.TryGetService<OverworldHideService>(out var hideMe))
                {
                    hideMe.HideGPoseActor(obj);
                    Brio.Log.Info("[Scene] Your own GPose character isn't in this scene, so it's hidden (until GPose ends).");
                }
                continue;
            }

            if(!IsBrioMade(obj))
            {
                if(global::Brio.Brio.TryGetService<OverworldHideService>(out var hide))
                    hide.HideGPoseActor(obj);
                continue;
            }
            DestroyObject(obj);
        }
    }

    // (the game counts its own list from 0, the object table has those from 200 on)
    private bool WasCreatedHere(IGameObject obj) => obj.ObjectIndex >= 200 && _createdIndexes.ContainsKey((ushort)(obj.ObjectIndex - 200));

    private bool IsYou(IGameObject obj)
    {
        var me = _objectTable.LocalPlayer;
        return me is not null
            && obj.ObjectKind == Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Pc
            && obj.PlainName() == me.PlainName()
            && !WasCreatedHere(obj); // a spawned copy of you isn't you
    }

    /// <summary>
    /// BillyBrio: an actor BillyBrio spawned: this session, named like one ("Brio One"...),
    /// or one BillyBrio is managing as a spawned actor (scenes, clones, nearby copies).
    /// Other GPose actors are the game's or another plugin's (sync plugins make copies of your
    /// synced people); deleting those while they're being worked on can freeze GPose.
    /// </summary>
    public bool IsBrioMade(IGameObject obj)
    {
        if(obj is null)
            return false;
        if(WasCreatedHere(obj))
            return true;
        if(obj.Name.TextValue.StartsWith("Brio ", StringComparison.Ordinal))
            return true;
        try
        {
            if(_entityManager.TryGetEntity(new EntityId(obj), out var entity)
                && entity is ActorEntity actor
                && actor.SpawnFlag != SpawnFlags.None)
                return true;
        }
        catch { }
        return false;
    }

    /// <summary>
    /// BillyBrio: true while any GPose actor's model is still being loaded (deleting one
    /// mid-load can leave GPose on an endless loading screen).
    /// </summary>
    public unsafe bool AnyGPoseActorStillLoading(out string name)
    {
        name = "";
        for(int i = ActorTableHelpers.GPoseStart; i <= ActorTableHelpers.GPoseEnd; i++)
        {
            var obj = _objectTable[i];
            if(obj == null || !obj.IsValid())
                continue;
            var native = obj.Native();
            if(!native->IsCharacter() || !IsBrioMade(obj))
                continue;
            // (Not RenderFlags: an actor you hid with the eye button has them set too.)
            if(native->DrawObject == null || !native->IsReadyToDraw())
            {
                name = obj.Name.TextValue.Length > 0 ? obj.Name.TextValue : "An actor";
                return true;
            }
        }
        return false;
    }

    public bool DestroyObject(int objectIndex)
    {
        var go = _objectTable[objectIndex];

        if(go != null)
            return DestroyObject(go);

        return false;
    }

    public unsafe bool DestroyObject(IGameObject go)
    {
        if(go is null)
            return false;

        CleanObject(go, false);

        var com = ClientObjectManager.Instance();
        var native = go.Native();
        var idx = com->GetIndexByObject(native);
        if(idx != 0xFFFFFFFF)
        {
            com->DeleteObjectByIndex((ushort)idx, 0);
            return true;
        }

        return false;
    }

    public unsafe void DestroyAllCreated(bool disposing)
    {
        Brio.Log.Debug("Destroying all created gameobjects.");

        // Copy the keys first: deleting an object fires OnCharacterDestroyed, which
        // removes it from _createdIndexes while we'd still be looping over it.
        ushort[] indexes = [.. _createdIndexes.Keys];
        var com = ClientObjectManager.Instance();
        foreach(var idx in indexes)
        {
            var obj = com->GetObjectByIndex(idx);
            if(obj is null)
                continue; // nobody there (a yoinked person who hasn't arrived yet)
            {
                try
                {
                    var go = _objectTable.CreateObjectReference((nint)obj);

                    if(obj is not null)
                        CleanObject(go, disposing);
                    else
                        Brio.Log.Fatal($"CleanObject could not be called because the object was null idx:{idx}");
                }
                catch(Exception ex)
                {
                    Brio.Log.Warning(ex, $"Exception while destroying all the created objects idx:{idx}");
                }
            }
            com->DeleteObjectByIndex(idx, 0);
        }
        _createdIndexes.Clear();
    }

    public void CleanObject(IGameObject? go, bool disposing)
    {
        if(go is null) return;

        Brio.Log.Debug($"Destroying gameobject: {go.ObjectIndex}...");

        _actorLookAtService.RemoveObjectFromLook(go);

        _ = _characterHandlerService.Revert(go, disposing);

        Mediator.Publish(new ActorDespawnedMessage(go));
    }

    public void DestroyCompanion(ICharacter character)
    {
        if(character.CalculateCompanionInfo(out var info))
        {
            publicSetCompanion(character, info.Kind, 0);
        }
    }

    public unsafe void CreateCompanion(ICharacter character, CompanionContainer container)
    {
        DestroyCompanion(character);
        if(container.Kind == CompanionKind.None || character.Native()->ChildObject == null)
            return; // just taking it away: nothing to wait for
        publicSetCompanion(character, container.Kind, (short)container.Id);

        var owner = new EntityId(character);

        // We need to wait for the companion to be ready before we can draw it.
        var companionNative = &((FFXIVClientStructs.FFXIV.Client.Game.Character.Companion*)character.Native()->ChildObject)->Character.GameObject;
        _framework.RunUntilSatisfied(
            () => character.IsValid() && _entityManager.EntityExists(owner) && character.CalculateCompanionInfo(out var info) && info.Kind == container.Kind && info.Id == container.Id && companionNative->IsReadyToDraw(),
            (ready) =>
            {
                // Deleted in the meantime, or it never showed up: there's nothing there to draw.
                if(ready && character.IsValid() && _entityManager.EntityExists(owner))
                    companionNative->EnableDraw();
            },
            1000,
            dontStartFor: 1
        );
    }

    private unsafe void publicSetCompanion(ICharacter character, CompanionKind kind, short id)
    {
        var native = character.Native();
        switch(kind)
        {
            case CompanionKind.Companion:
                native->CompanionData.SetupCompanion(id, 0);
                break;

            case CompanionKind.Mount:
                native->Mount.CreateAndSetupMount(id, 0, 0, 0, 0, 0, 0);
                break;

            case CompanionKind.Ornament:
                native->OrnamentData.SetupOrnament(id, 0);
                break;
        }
    }

    private bool CreateEmptyCharacter([MaybeNullWhen(false)] out ICharacter outCharacter, SpawnFlags flags)
    {
        outCharacter = null;

        Brio.Log.Debug("Creating Brio character...");

        unsafe
        {
            var com = ClientObjectManager.Instance();
            uint idCheck = com->CreateBattleCharacter(param: (byte)(flags.HasFlag(SpawnFlags.ReserveCompanionSlot) ? 1 : 0));
            if(idCheck == 0xffffffff)
            {
                Brio.Log.Warning("Failed to create character, invalid ID was returned.");
                Brio.NotifyError("Failed to create character.");
                return false;
            }
            ushort newId = (ushort)idCheck;

            _createdIndexes[newId] = flags; // (the game can hand out a number again)

            var newObject = com->GetObjectByIndex(newId);
            if(newObject == null) return false;

            var newPlayer = newObject;

            ((StructsObject*)newObject)->CalculateAndSetName(newId); // Brio One etc

            _gPoseService.AddCharacterToGPose(newPlayer);

            var character = _objectTable.CreateObjectReference((nint)newObject);
            if(character is null or not ICharacter)
                return false;

            outCharacter = (ICharacter)character;
        }

        if(_gPoseService.IsGPosing && _targetService.HasGPoseTarget == false)
            _targetService.GPoseTarget = outCharacter;

        return true;
    }

    /// <summary>BillyBrio: an actor the game is making for us (Yoink), so it counts as BillyBrio's.</summary>
    internal void RememberIndex(int objectIndex) => _createdIndexes[(ushort)(objectIndex - 200)] = SpawnFlags.CopyPosition;

    /// <summary>...and it didn't show up there after all.</summary>
    internal void ForgetIndex(int objectIndex) => _createdIndexes.Remove((ushort)(objectIndex - 200));

    public unsafe SpawnFlags GetSpawnFlagsByIndex(ushort objectIndex)
    {
        if(_createdIndexes.TryGetValue(objectIndex, out var spawnFlags))
        {
            Brio.Log.Verbose($"GetSpawnFlagsByIndex {objectIndex} {spawnFlags}");
            return spawnFlags;
        }

        return SpawnFlags.None;
    }

    private void OnGPoseStateChanged(bool newState)
    {
        if(newState == false)
        {
            DestroyAllCreated(newState);

            foreach(var entity in _entityManager.TransformableEntities)
            {
                if(entity is ActorEntity actorEntity && actorEntity.SpawnFlag.HasFlag(SpawnFlags.WorldActor))
                {
                    _entityManager.DetachEntity(actorEntity, true);
                }
            }
        }
    }

    private unsafe void OnCharacterDestroyed(NativeCharacter* chara)
    {
        var go = _objectTable.CreateObjectReference((nint)chara);
        if(go != null && go.IsGPose())
        {
            var com = ClientObjectManager.Instance();
            var idx = com->GetIndexByObject(go.Native());
            if(idx < ushort.MaxValue)
                _createdIndexes.Remove((ushort)idx);
        }
    }

    private void OnTerritoryChanged(uint obj)
    {
        _createdIndexes.Clear();
    }

    public unsafe override void Dispose()
    {
        _monitorService.CharacterDestroyed -= OnCharacterDestroyed;
        _gPoseService.OnGPoseStateChange -= OnGPoseStateChanged;
        _clientState.TerritoryChanged -= OnTerritoryChanged;

        DestroyAllCreated(true);

        base.Dispose();
    }
}

[Flags]
public enum SpawnFlags
{
    None = 0,
    ReserveCompanionSlot = 1 << 1,
    CopyPosition = 1 << 2,
    WorldActor = 1 << 4,
    InFrontOfCamera = 1 << 5,      // BillyBrio: with CopyPosition, put it in front of the camera instead
    SetDefaultAppearance = 1 << 16,

    WithCompanionSlot = ReserveCompanionSlot | CopyPosition | InFrontOfCamera,
    Default = CopyPosition | InFrontOfCamera,
}

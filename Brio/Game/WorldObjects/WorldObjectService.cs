using Brio.Core;
using Brio.Entities;
using Brio.Entities.Core;
using Brio.Entities.WorldObjects;
using Brio.Game.Camera;
using Brio.Game.Core;
using Brio.Game.GPose;
using Brio.Game.WorldObjects.Objects;
using Brio.Resources.Extra;
using Brio.Services;
using Brio.Services.MediatorMessages;
using Brio.Services.Models;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace Brio.Game.WorldObjects;

public unsafe class WorldObjectService : MediatorSubscriberBase
{
    private readonly IServiceProvider _serviceProvider;
    private readonly IObjectTable _gameObjects;
    private readonly IFramework _framework;
    private readonly VirtualCameraManager _cameraManager;
    private readonly EntityManager _entityManager;
    private readonly GPoseService _gPoseService;
    private readonly VFXService _vfxService;
    private readonly SGLService _sglService;

    private readonly ComponentSet<IWorldObject> _spawnedObjects = [];
    private readonly ComponentSet<WorldObjectEntity> _worldObjectEntities = [];

    public int SpawnedCount => _worldObjectEntities.ActiveCount;
    private static readonly List<(nint, Vector3)> s_noSpots = [];
    private readonly List<(nint, Vector3)> _spots = [];
    private readonly List<Vector3> _furnitureSpots = [];

    public List<WorldObjectEntity> SpawnedEntities => [.. _worldObjectEntities];

    public WorldObjectService(IServiceProvider serviceProvider, IObjectTable gameObjects, IFramework framework, EntityManager entityManager, GPoseService gPoseService, VFXService vFXService, SGLService sGLService, VirtualCameraManager cameraManager, Mediator mediator) : base(mediator)
    {
        _serviceProvider = serviceProvider;
        _entityManager = entityManager;
        _framework = framework;
        _cameraManager = cameraManager;
        _gPoseService = gPoseService;
        _gameObjects = gameObjects;
        _vfxService = vFXService;
        _sglService = sGLService;

        mediator.Subscribe<FrameworkUpdateMessage>(this, (_) => OnFrameworkUpdate());
        mediator.Subscribe<GposeStateChangedMessage>(this, (state) => OnGPoseStateChanged(state.NewState));
    }

    private void OnGPoseStateChanged(bool state)
    {
        if(state == false)
        {
            DestroyAll();
        }
    }

    private void OnFrameworkUpdate()
    {
        if(_framework.IsFrameworkUnloading) return;

        if(_gPoseService.IsGPosing is false)
            return;

        float delta = (float)_framework.UpdateDelta.TotalSeconds;
        for(var i = _spawnedObjects.Reach - 1; i >= 0; i--)
        {
            var obj = _spawnedObjects.Components[i];

            switch(obj)
            {
                case StaticVfxObject vfx:
                    if(vfx.IsValid is false)
                        break;

                    bool fresh = vfx.IsDirty;
                    if(fresh)
                    {
                        vfx.IsDirty = false;

                        vfx.VFX->SomeFlags = 0xF7;
                        vfx.VFX->Update(0.0f);
                    }

                    bool moved = vfx.Moved;
                    vfx.Moved = false;
                    if((moved || fresh) && vfx.ShouldStartWithoutSpeed)
                    {
                        vfx.SetSpeed(0f);
                    }

                    vfx.Tick(delta);
                    if(vfx.IsLooping && vfx.HeldAt is null && vfx.Speed != 0f && vfx.Expires < DateTime.Now)
                    {
                        vfx.Expires = DateTime.Now.AddSeconds(vfx.VfxRefreshIntervalSeconds);
                        vfx.Resume();
                    }

                    break;

                case BrioPropObject prop:
                    if(prop.IsValid && prop.IsDirty)
                    {
                        prop.Reload();
                    }
                    break;

                case BGOObject bgObj:
                    bgObj.Settle();
                    if(bgObj.IsValid && bgObj.IsDirty)
                    {
                        bgObj.BgObject->UpdateCulling();
                    }
                    break;

                case MapObject map:
                    if(map.IsValid && map.BgObject != null && map.IsDirty && map.BgObject->ModelResourceHandle != null)
                        map.BgObject->UpdateCulling();
                    map.Keep(); // event objects: keep them how you set them
                    break;

                case FurnitureObject furniture:
                    if(furniture.IsValid && furniture.IsDirty)
                    {
                        furniture.Settle();
                    }
                    break;
            }
        }
    }

    //

    /// <summary>Where Brio's own spawned props are, so the flat background's void keeps them.</summary>
    public bool HasAny => _spawnedObjects.ActiveCount > 0;

    public List<(nint Address, Vector3 Position)> GetSpawnedObjectSpots()
    {
        if(!HasAny)
            return s_noSpots;
        var spots = _spots; // (asked for every frame)
        spots.Clear();
        for(int i = 0; i < _spawnedObjects.Reach; i++)
        {
            var obj = _spawnedObjects.Components[i];
            if(obj is null || !obj.IsValid)
                continue;

            var position = obj is WorldObject worldObject ? worldObject.GetTransform().Position : obj.Transform.Position;
            spots.Add((obj.Address, position));
        }
        return spots;
    }

    /// <summary>
    /// BillyBrio: the space every solid thing in your scene takes up, and where your effects are. The BillyDrop keeps what's in there.
    /// </summary>
    public void GetSpawnedBoxes(List<PieceBounds.Box> solid, List<PieceBounds.Box> effects)
    {
        solid.Clear();
        effects.Clear();
        for(int i = 0; i < _spawnedObjects.Reach; i++)
        {
            if(_spawnedObjects.Components[i] is not WorldObject { IsValid: true } obj || !obj.IsVisible)
                continue;
            var at = obj.GetTransform();
            if(!float.IsFinite(at.Position.X + at.Position.Y + at.Position.Z))
                continue;
            if(obj is StaticVfxObject)
            {
                // (an effect's file doesn't say how far it reaches)
                var reach = new Vector3(4f * MathF.Max(0.1f, MathF.Max(at.Scale.X, MathF.Max(at.Scale.Y, at.Scale.Z))));
                effects.Add(new(at.Position - reach, at.Position + reach));
                continue;
            }
            var size = obj is BrioPropObject ? null : PieceBounds.Known(obj.Path);
            solid.Add((size ?? new(new(-2.5f), new(2.5f))).Placed(at.Position, at.Rotation, at.Scale));
        }
    }

    /// <summary>BillyBrio: every piece of the groups you spawned (a market stall is a roof, a table, crates...), as the game draws them.</summary>
    public void AddGroupPieces(HashSet<nint> into)
    {
        for(int i = 0; i < _spawnedObjects.Reach; i++)
            if(_spawnedObjects.Components[i] is FurnitureObject { IsValid: true } group)
                group.AddPieces(into);
    }

    /// <summary>Where furniture you spawned is (its own effects, like a lamp's glow, sit right on it).</summary>
    public List<Vector3> GetSpawnedFurnitureSpots()
    {
        var spots = _furnitureSpots;
        spots.Clear();
        for(int i = 0; i < _spawnedObjects.Reach; i++)
            if(_spawnedObjects.Components[i] is FurnitureObject { IsValid: true } furniture)
                spots.Add(furniture.GetTransform().Position);
        return spots;
    }

    public void SpawnBgObject(string path) =>
        _framework.RunOnFrameworkThread(() => SpawnBgObjectInternal(path));
    public void SpawnProp(WeaponCreateInfo path) =>
        _framework.RunOnFrameworkThread(() => SpawnPropInternal(path));
    public void SpawnStaticVfx(string path) =>
        _framework.RunOnFrameworkThread(() => SpawnStaticVfxInternal(path));
    public void SpawnFurniture(string path) =>
        _framework.RunOnFrameworkThread(() => SpawnFurnitureInternal(path));

    public Task<BGOObject?> SpawnBgObjectAsync(string path) =>
        _framework.RunOnFrameworkThread(() => SpawnBgObjectInternal(path));
    public Task<StaticVfxObject?> SpawnStaticVfxAsync(string path) =>
        _framework.RunOnFrameworkThread(() => SpawnStaticVfxInternal(path));

    /// <summary>
    /// BillyBrio: something from the Other Places list, as big as it is there. With "instead" it takes that one's place.
    /// Null when the game couldn't make it (then "instead" stays).
    /// </summary>
    public Task<IWorldObject?> SpawnPieceAsync(ObjectPathKind kind, string path, string name, Vector3 scale, IWorldObject? instead, PieceBounds.Box? size = null) =>
        _framework.RunOnFrameworkThread(() =>
        {
            if(!_gPoseService.IsGPosing) return null;
            IWorldObject? made = kind switch
            {
                ObjectPathKind.Model => SpawnBgObjectInternal(path),
                ObjectPathKind.SharedGroup => SpawnFurnitureInternal(path),
                ObjectPathKind.VFX => SpawnStaticVfxInternal(path),
                _ => null
            };
            if(made is null)
                return null;
            if(!made.IsValid)
            {
                Destroy(made);
                return null;
            }

            made.SetName(name);
            var spot = made.Transform;
            spot.Scale = scale;
            // Trying things one by one: the next one is in front of the camera too, unless you gave the last one a place.
            if(instead is WorldObject { IsValid: true } last && Moved(last))
            {
                var had = last.GetTransform();
                spot.Position = had.Position;
                spot.Rotation = had.Rotation;
                // It goes where the last one really stood, not where that one's own middle is.
                if(size is { } next && PieceBounds.Known(last.Path) is { } before)
                {
                    var stood = before.Placed(had.Position, had.Rotation, had.Scale);
                    spot.Position = OnTheGround(next, new Vector3(stood.Middle.X, stood.Min.Y, stood.Middle.Z), spot);
                }
            }
            else if(size is { } box)
                spot.Position = OutOfTheWay(box, spot);
            made.OriginalTransform = spot;
            made.SetTransform(spot);

            if(instead is { IsValid: true })
            {
                if(_entityManager.SelectedEntity is WorldObjectEntity selected && ReferenceEquals(selected.GameBgObject, instead) && _worldObjectEntities.Components[made.EntityIndex] is { } entity)
                    _entityManager.SetSelectedEntity(entity.Id);
                DestroyWhenLoaded(instead);
            }
            return made;
        });

    /// <summary>BillyBrio: one thing from the scatter brush, right into its folder. Only on the game's own thread.</summary>
    public IWorldObject? SpawnPainted(ObjectPathKind kind, string path, string name, Transform transform, FolderEntity folder)
    {
        IWorldObject? made = kind == ObjectPathKind.SharedGroup ? SpawnFurnitureInternal(path) : SpawnBgObjectInternal(path);
        if(made is null)
            return null;
        if(!made.IsValid)
        {
            Destroy(made);
            return null;
        }
        made.SetName(name);
        made.OriginalTransform = transform;
        made.SetTransform(transform);
        MoveToFolder(made, folder);
        return made;
    }

    public void RemovePainted(IWorldObject obj) => DestroyWhenLoaded(obj);

    private static bool Moved(WorldObject thing)
    {
        var (now, was) = (thing.GetTransform(), thing.OriginalTransform);
        return Vector3.DistanceSquared(now.Position, was.Position) > 1e-6f || Vector3.DistanceSquared(now.Scale, was.Scale) > 1e-6f
            || MathF.Abs(Quaternion.Dot(now.Rotation, was.Rotation)) < 0.99999f;
    }

    // Its middle above this spot, its bottom on the ground.
    private static Vector3 OnTheGround(PieceBounds.Box size, Vector3 ground, Transform spot)
    {
        var around = size.Placed(Vector3.Zero, spot.Rotation, spot.Scale);
        // A floor goes under your feet. (A rug or a mat lies on the ground.)
        bool floor = MathF.Max(around.Size.X, around.Size.Z) > 2f && around.Size.Y is > 0.15f and < 0.8f;
        return ground - new Vector3(around.Middle.X, floor ? around.Max.Y : around.Min.Y, around.Middle.Z);
    }

    // Something big would stand around the camera, and from the inside you can't see it: it goes further back, until its front is 2 metres away.
    private static Vector3 OutOfTheWay(PieceBounds.Box size, Transform spot)
    {
        var ground = spot.Position;
        var whole = size.Size * spot.Scale;
        float half = MathF.Max(MathF.Abs(whole.X), MathF.Abs(whole.Z)) * 0.5f;
        if(half > 1f && MathF.Abs(whole.Y) >= 0.8f && global::Brio.Game.Camera.CameraView.TryGet(out _, out var way, out _))
        {
            way.Y = 0f;
            if(way.LengthSquared() > 1e-4f && float.IsFinite(way.X))
                ground += Vector3.Normalize(way) * (half - 1f);
        }
        return OnTheGround(size, ground, spot);
    }

    // Taking a group away while the game is still loading its pieces is asking for trouble.
    private void DestroyWhenLoaded(IWorldObject obj)
    {
        if(obj is not FurnitureObject furniture || furniture.IsReady())
        {
            Destroy(obj);
            return;
        }
        _ = _framework.RunUntilSatisfied(
            () => !furniture.IsValid || furniture.IsReady(),
            (_) =>
            {
                if(furniture.IsValid)
                    Destroy(furniture);
            },
            600);
    }

    /// <summary>BillyBrio: where something new appears: right in front of the camera, on the floor and facing it, just like a new actor.</summary>
    private Transform SpawnPlace()
    {
        bool front = global::Brio.Game.Actor.ActorSpawnService.TryInFrontOfCamera(_gameObjects.LocalPlayer?.Position ?? Vector3.Zero, out var spot, out var facing);
        return new Transform
        {
            Position = front ? spot : SpawnSpot(),
            Rotation = front ? Quaternion.CreateFromAxisAngle(Vector3.UnitY, facing) : Quaternion.Identity,
            Scale = Vector3.One
        };
    }

    /// <summary>
    /// BillyBrio: with "Spawn in front of the camera" off, where a new object, VFX or furniture appears: at the actor you have selected. Otherwise where
    /// your real character stands, unless the camera is somewhere else (a scene built further away): then right
    /// in front of the camera, so it's never spawned out of sight.
    /// </summary>
    private Vector3 SpawnSpot()
    {
        if(_entityManager.SelectedEntity is global::Brio.Entities.Actor.ActorEntity { GameObject: { } go } && go.IsValid())
        {
            var native = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)go.Address;
            if(native != null)
            {
                // Where the model really is (posing can move it away from the character's own spot).
                Vector3 at = native->DrawObject != null ? native->DrawObject->Object.Position : native->Position;
                if(!float.IsNaN(at.X))
                    return at;
            }
        }

        Vector3 player = _gameObjects.LocalPlayer?.Position ?? Vector3.Zero;
        var cameras = FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager.Instance();
        var camera = cameras == null ? null : cameras->GetActiveCamera();
        if(camera == null)
            return player;
        var viewport = Dalamud.Bindings.ImGui.ImGui.GetMainViewport();
        var ray = camera->CameraBase.SceneCamera.ScreenPointToRay(viewport.Pos + (viewport.Size / 2));
        Vector3 eye = ray.Origin, dir = ray.Direction;
        if(float.IsNaN(eye.X) || float.IsNaN(dir.X) || dir.LengthSquared() < 0.0001f || Vector3.Distance(eye, player) < 15f)
            return player;
        return eye + (Vector3.Normalize(dir) * 3f);
    }

    private BGOObject? SpawnBgObjectInternal(string path)
    {
        if(string.IsNullOrWhiteSpace(path)) return null;

        var handle = new BGOObject(path, SpawnPlace());
        if(!handle.IsValid)
        {
            handle.Dispose();
            return null;
        }
        handle.SetIndex(_spawnedObjects.Add(handle));
        CreateAndAttachEntity(handle);

        return handle;
    }
    private StaticVfxObject? SpawnStaticVfxInternal(string path)
    {
        if(string.IsNullOrWhiteSpace(path)) return null;

        var handle = new StaticVfxObject(path, _vfxService, SpawnPlace());
        if(!handle.IsValid)
        {
            handle.Dispose();
            return null;
        }
        handle.LoopLikeItsFile();
        handle.SetIndex(_spawnedObjects.Add(handle));
        CreateAndAttachEntity(handle);

        return handle;
    }
    private BrioPropObject? SpawnPropInternal(WeaponCreateInfo? wci)
    {
        if(wci is null) return null;

        var handle = new BrioPropObject(wci.Value, SpawnPlace());
        if(!handle.IsValid)
        {
            handle.Dispose();
            return null;
        }
        handle.SetIndex(_spawnedObjects.Add(handle));
        CreateAndAttachEntity(handle);

        return handle;
    }
    private FurnitureObject? SpawnFurnitureInternal(string path)
    {
        var handle = new FurnitureObject(path, _sglService, SpawnPlace());
        if(!handle.IsValid)
        {
            handle.Dispose();
            return null;
        }
        handle.SetIndex(_spawnedObjects.Add(handle));
        CreateAndAttachEntity(handle);

        return handle;
    }

    // ---------- BillyBrio: pieces of the map itself ----------

    /// <summary>Is this map piece already in your scene?</summary>
    public bool HasMapObject(nint address)
    {
        foreach(var obj in _spawnedObjects)
            if(obj is MapObject map && map.Address == address)
                return true;
        return false;
    }

    /// <summary>Is this one of Brio's own spawned objects (not a piece of the map)?</summary>
    public bool IsSpawnedByBrio(nint address)
    {
        foreach(var obj in _spawnedObjects)
            if(obj is not MapObject && obj.Address == address)
                return true;
        return false;
    }

    public IEnumerable<MapObject> MapObjects
    {
        get
        {
            foreach(var obj in _spawnedObjects)
                if(obj is MapObject map)
                    yield return map;
        }
    }

    /// <summary>Selects the object in your scene that uses this address (a map piece or one you spawned).</summary>
    public bool SelectByAddress(nint address)
    {
        foreach(var obj in _spawnedObjects)
        {
            if(obj.Address != address)
                continue;
            var entity = _worldObjectEntities.Components[obj.EntityIndex];
            if(entity is null)
                return false;
            _entityManager.SetSelectedEntity(entity.Id);
            return true;
        }
        return false;
    }

    /// <summary>Adds a piece of the map to your scene (and selects it), so you can hide, move or resize it.</summary>
    public MapObject? AddMapObject(nint address, string path, bool hide = false, bool select = true, nint gameObject = 0, string? name = null)
    {
        if(address == 0 || HasMapObject(address))
            return null;

        var handle = new MapObject(address, path, gameObject, name);
        handle.SetIndex(_spawnedObjects.Add(handle));
        CreateAndAttachEntity(handle);

        if(hide)
            handle.IsVisible = false;

        if(select)
        {
            var entity = _worldObjectEntities.Components[handle.EntityIndex];
            if(entity is not null)
                _entityManager.SetSelectedEntity(entity.Id);
        }
        return handle;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void CreateAndAttachEntity(IWorldObject obj)
    {
        var entity = _entityManager.CreateEntityOnEntityContainer<WorldObjectEntity>(obj);
        obj.SetEntityIndex(_worldObjectEntities.Add(entity));
    }

    //

    public void SpawnFromDTO(WorldObjectDTO dto, Vector3? anchor = null, FolderEntity? folder = null, Action<string>? missing = null)
    {
        var transform = dto.Transform;
        transform.Position = anchor.HasValue ? anchor.Value + dto.RelativePosition : dto.Transform.Position;

        switch(dto.ObjectType)
        {
            case WorldObjectType.MapObject:
                // A piece of the map: find the same piece again (same model, same spot on the map).
                // Only works on the same map, so elsewhere it's quietly skipped.
                _framework.RunOnFrameworkThread(() =>
                {
                    if(dto.MapPosition is not { } mapPos)
                    {
                        missing?.Invoke("The saved map piece has no location.");
                        return;
                    }
                    var found = global::Brio.Game.WorldObjects.MapObjectPicker.Instance?.FindOnMap(dto.Path, mapPos);
                    if(found is not { } piece)
                    {
                        Brio.Log.Debug($"[Map objects] A saved map piece ({dto.Path}) isn't on this map, so it was skipped.");
                        missing?.Invoke("This piece of the map wasn't found where it was.");
                        return;
                    }
                    if(HasMapObject(piece.Draw))
                    {
                        missing?.Invoke("This map piece is already being edited.");
                        return;
                    }
                    var worldObj = AddMapObject(piece.Draw, dto.Path, hide: dto.Hidden, select: false, gameObject: piece.Game, name: piece.Name);
                    worldObj?.SetTransform(dto.Transform); // map pieces always go back to their exact spot
                    if(worldObj is not null && _worldObjectEntities.Components[worldObj.EntityIndex] is { } mapEntity && mapEntity.TryGetCapability<global::Brio.Capabilities.WorldObjects.WorldObjectTransformCapability>(out var spot))
                        spot.Snapshot(); // Reset is the map's own spot, but undo comes back here first
                    GiveName(worldObj, dto.FriendlyName, null);
                    MoveToFolder(worldObj, folder, dto.IsTransformFrozen, dto.ColorTag);
                });
                break;
            case WorldObjectType.BgObject:
                _framework.RunOnFrameworkThread(() =>
                {
                    var worldObj = SpawnBgObjectInternal(dto.Path);
                    if(worldObj is null)
                        missing?.Invoke("The game couldn't make this object.");
                    PutAt(worldObj, transform);
                    GiveName(worldObj, dto.FriendlyName, dto.GivenName);
                    MoveToFolder(worldObj, folder, dto.IsTransformFrozen, dto.ColorTag);
                    HideAgain(worldObj, dto);
                });
                break;
            case WorldObjectType.StaticVfx:
                _framework.RunOnFrameworkThread(() =>
                {
                    var worldObj = SpawnStaticVfxInternal(dto.Path);
                    if(worldObj is null)
                        missing?.Invoke("The game couldn't make this effect.");
                    PutAt(worldObj, transform);
                    GiveName(worldObj, dto.FriendlyName, dto.GivenName);

                    // All zeros: saved while it was wrongly blacked out (before 1.0.70). Keep its normal color.
                    if(dto.Color.HasValue && dto.Color.Value != Vector4.Zero && worldObj is { IsValid: true })
                        worldObj.VFX->Color = dto.Color.Value;
                    GiveVfx(worldObj, dto);

                    MoveToFolder(worldObj, folder, dto.IsTransformFrozen, dto.ColorTag);
                    HideAgain(worldObj, dto);
                });
                break;
            case WorldObjectType.Furniture:
                _framework.RunOnFrameworkThread(() =>
                {
                    var worldObj = SpawnFurnitureInternal(dto.Path);
                    if(worldObj is null)
                        missing?.Invoke("The game couldn't make this furniture.");
                    PutAt(worldObj, transform);
                    GiveName(worldObj, dto.FriendlyName, dto.GivenName);

                    if(worldObj == null) return;
                    RestoreFurniture(worldObj, dto.Color, (byte)dto.StainID, dto.SeeThrough, dto);
                    MoveToFolder(worldObj, folder, dto.IsTransformFrozen, dto.ColorTag);
                });
                break;
            case WorldObjectType.Prop:
                if(dto.PropModel is null)
                {
                    missing?.Invoke("The saved prop has no model data.");
                    break;
                }
                _framework.RunOnFrameworkThread(() =>
                {
                    var worldObj = SpawnPropInternal(dto.PropModel.ToWeaponCreateInfo());
                    if(worldObj is null)
                        missing?.Invoke("The game couldn't make this prop.");
                    PutAt(worldObj, transform);
                    GiveName(worldObj, dto.FriendlyName, dto.GivenName);
                    MoveToFolder(worldObj, folder, dto.IsTransformFrozen, dto.ColorTag);
                    HideAgain(worldObj, dto);
                });
                break;
        }
    }

    private void RestoreFurniture(FurnitureObject obj, Vector4? color, byte stain, float transparency, WorldObjectDTO? dto = null)
    {
        var path = obj.Path;
        var address = obj.Address;
        bool Current() => obj.IsValid && obj.Address == address && obj.Path == path;
        _ = _framework.RunUntilSatisfied(() => !Current() || !obj.VsualStateDirty, _ =>
        {
            if(!Current()) return;
            if(color.HasValue) obj.SetCustomColor(color.Value);
            else if(stain != 0) obj.SetStain(stain);
            if(transparency > 0f) obj.SetTransparency(transparency);
            if(dto != null) HideAgain(obj, dto);
        }, 1000, dontStartFor: 1);
    }

    private void GiveVfx(StaticVfxObject? vfx, WorldObjectDTO dto)
    {
        if(vfx is not { IsValid: true })
            return;
        dto.GiveVfx(vfx);
        var path = vfx.Path;
        var address = vfx.Address;
        bool Current() => vfx.IsValid && vfx.Path == path && vfx.Address == address;
        _ = _framework.RunUntilSatisfied(() => !Current() || vfx.HasResource, ready =>
        {
            if(ready && Current() && vfx.HasResource)
                dto.GiveVfxLook(vfx);
        }, 600, dontStartFor: 5);
    }

    // BillyBrio: it was hidden when the scene was saved. A moment later, because props are built once more right after they appear.
    private void HideAgain(IWorldObject? obj, WorldObjectDTO dto)
    {
        HeldObjects.Give(obj, dto);
        if(obj is null || !dto.Hidden)
            return;
        var path = obj.Path;
        var address = obj.Address;
        _ = _framework.RunOnTick(() =>
        {
            if(obj.IsValid && obj.Address == address && obj.Path == path)
                obj.IsVisible = false;
        }, delayTicks: 5);
    }

    // The names were written into scenes all along, but never read back.
    private void GiveName(IWorldObject? obj, string? called, string? given)
    {
        if(obj is null)
            return;
        if(!string.IsNullOrEmpty(given))
            obj.SetName(given);
        if(!string.IsNullOrEmpty(called) && _worldObjectEntities.Components[obj.EntityIndex] is { } entity)
            entity.RawName = called;
    }

    // This is where it belongs now: Reset and the first undo go here, not to where it popped up.
    private static void PutAt(IWorldObject? obj, Transform transform)
    {
        if(obj is null)
            return;
        obj.OriginalTransform = transform;
        obj.SetTransform(transform);
    }

    private void MoveToFolder(IWorldObject? obj, FolderEntity? folder, bool isTransformFrozen = false, int colorTag = 0)
    {
        if(obj is null)
            return;

        var entity = _worldObjectEntities.Components[obj.EntityIndex];
        if(entity is null)
            return;

        entity.ColorTag = colorTag;
        if(isTransformFrozen && entity.TryGetCapability<global::Brio.Capabilities.WorldObjects.WorldObjectTransformCapability>(out var objectTransform))
            objectTransform.IsTransformFrozen = true;

        if(folder is not null)
            _entityManager.MoveEntity(entity, folder);
    }

    public void Clone(IWorldObject obj)
    {
        var currentTransform = obj.Transform;
        string? called = _worldObjectEntities.Components[obj.EntityIndex] is { } named && ReferenceEquals(named.GameBgObject, obj) ? named.RawName : null;
        string? given = (obj as WorldObject)?.GivenName;
        switch(obj.ObjectType)
        {
            case WorldObjectType.BgObject:
            case WorldObjectType.MapObject: // a copy of a map piece is a regular spawned object
                if(!obj.Path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase))
                    break; // event objects with their own kind of model can't be copied
                _framework.RunOnFrameworkThread(() =>
                {
                    var worldObj = SpawnBgObjectInternal(obj.Path);
                    PutAt(worldObj, currentTransform);
                    GiveName(worldObj, called, given);
                });
                break;
            case WorldObjectType.StaticVfx:
                _framework.RunOnFrameworkThread(() =>
                {
                    var worldObj = SpawnStaticVfxInternal(obj.Path);
                    PutAt(worldObj, currentTransform);
                    GiveName(worldObj, called, given);
                    if(obj is StaticVfxObject { IsValid: true } from && worldObj is { IsValid: true } && (Vector4)from.VFX->Color != Vector4.Zero)
                        worldObj.VFX->Color = from.VFX->Color; // the color you gave it
                    if(obj is StaticVfxObject { IsValid: true } same)
                    {
                        var settings = new WorldObjectDTO();
                        settings.TakeVfx(same);
                        GiveVfx(worldObj, settings);
                    }
                });
                break;
            case WorldObjectType.Furniture:
                _framework.RunOnFrameworkThread(() =>
                {
                    var worldObj = SpawnFurnitureInternal(obj.Path);
                    PutAt(worldObj, currentTransform);
                    GiveName(worldObj, called, given);

                    if(obj is FurnitureObject furniture && worldObj != null)
                    {
                        // Snapshot now. The original may be edited or deleted while this copy loads.
                        var color = furniture.IsCustomColor ? furniture.CustomColor : (Vector4?)null;
                        RestoreFurniture(worldObj, color, (byte)furniture.StainID, furniture.Transparency);
                    }
                });
                break;
            case WorldObjectType.Prop:
                _framework.RunOnFrameworkThread(() =>
                {
                    var wci = (obj as BrioPropObject)!.WeaponInfo;
                    var worldObj = SpawnPropInternal(wci);
                    PutAt(worldObj, currentTransform);
                    GiveName(worldObj, called, given);
                });
                break;
        }
    }

    public void MoveToCamera(IWorldObject obj)
    {
        if(_cameraManager.CurrentCamera is null) return;

        var cam = _cameraManager.CurrentCamera;
        Vector3 position;

        if(cam.IsFreeCamera)
        {
            position = cam.Position;
        }
        else
        {
            position = cam.BrioCamera->Position;
        }

        var current = obj.Transform;
        current.Position = position;
        obj.SetTransform(current);
    }

    public void DestroyAll()
    {
        if(_framework.IsFrameworkUnloading) return;

        _framework.RunOnFrameworkThread(() =>
        {
            foreach(var obj in _spawnedObjects)
                Destroy(obj);

            _spawnedObjects.Clear();
            _worldObjectEntities.Clear();
        });
    }
    public void Destroy(IWorldObject obj)
    {
        _spawnedObjects.Remove(obj.Index, obj);

        _framework.RunOnFrameworkThread(() =>
        {
            var entity = _worldObjectEntities.Components[obj.EntityIndex];
            if(entity is not null && ReferenceEquals(entity.GameBgObject, obj)) // (that spot can be another one's by now)
            {
                _entityManager.DetachEntity(entity, true);
                _worldObjectEntities.Remove(obj.EntityIndex);
            }
            MapObjectPicker.Instance?.Forget();
            obj.Dispose();
        });
    }

    public override void Dispose()
    {
        DestroyAll();

        base.Dispose();

        GC.SuppressFinalize(this);
    }
}

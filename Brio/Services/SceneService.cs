using Brio.Capabilities.Actor;
using Brio.Capabilities.Posing;
using Brio.Capabilities.World;
using Brio.Config;
using Brio.Core;
using Brio.Entities;
using Brio.Entities.Actor;
using Brio.Entities.Camera;
using Brio.Entities.Core;
using Brio.Entities.World;
using Brio.Entities.WorldObjects;
using Brio.Game.Actor;
using Brio.Game.Actor.Appearance;
using Brio.Game.Actor.Extensions;
using Brio.Game.Camera;
using Brio.Game.Core;
using Brio.Game.Posing;
using Brio.Game.Types;
using Brio.Game.World;
using Brio.Game.WorldObjects;
using Brio.IPC;
using Brio.Services.Models;
using Dalamud.Interface.ImGuiNotification;
using Dalamud.Plugin.Services;
using MessagePack;
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

namespace Brio.Services;

public enum SceneChunkType : int
{
    Manifest = 1,
    Actors = 2,
    Cameras = 3,
    Environment = 4,
    Lights = 5,
    WorldObjects = 6,
    Folders = 7,
}

public class BrioScene
{
    public SceneManifestDTO Manifest { get; set; } = new();
    public List<ActorDTO> Actors { get; set; } = [];
    public List<CameraDTO> Cameras { get; set; } = [];
    public EnvironmentDTO? Environment { get; set; }
    public List<LightDTO> Lights { get; set; } = [];
    public List<WorldObjectDTO> WorldObjects { get; set; } = [];
    public List<FolderDTO> Folders { get; set; } = [];
}

public class SceneService(EntityManager _entityManager, GlamourerService _glamourerService, PenumbraService _penumbraService, CustomizePlusService _customizePlusService, VirtualCameraManager _virtualCameraManager, IFramework _framework, LightingService _lightingService, WorldObjectService _worldObjectService, IObjectTable _objectTable, ActorRedrawService _redrawService, IClientState _clientState, OverworldHideService _overworldHideService, ActorSpawnService _actorSpawnService, PhysicsService _physicsService, global::Brio.Game.GPose.GPoseService _gpose)
{
    private const int FormatVersion = 1;
    private static readonly byte[] Magic = "BRIOSCN"u8.ToArray();

    public byte[] Serialize(BrioScene scene)
    {
        var writer = new SceneWriter();

        writer.AddChunk(SceneChunkType.Manifest, scene.Manifest);
        writer.AddChunk(SceneChunkType.Actors, scene.Actors);
        writer.AddChunk(SceneChunkType.Cameras, scene.Cameras);
        writer.AddChunk(SceneChunkType.Lights, scene.Lights);
        writer.AddChunk(SceneChunkType.WorldObjects, scene.WorldObjects);
        writer.AddChunk(SceneChunkType.Folders, scene.Folders);

        if(scene.Environment is not null)
            writer.AddChunk(SceneChunkType.Environment, scene.Environment);

        return writer.Build();
    }

    public BrioScene Deserialize(byte[] data)
    {
        if(HasMagic(data))
            return ReadData(data);

        return ReadLegacy(data);
    }

    private BrioScene ReadData(byte[] data)
    {
        var reader = new SceneReader(data);
        var scene = new BrioScene();

        if(!reader.TryGet<SceneManifestDTO>(SceneChunkType.Manifest, out var manifest) || manifest is null)
            throw new InvalidDataException("Missing scene manifest.");
        scene.Manifest = manifest;

        if(reader.TryGet<List<ActorDTO>>(SceneChunkType.Actors, out var actors) && actors is not null)
            scene.Actors = actors;

        if(reader.TryGet<List<CameraDTO>>(SceneChunkType.Cameras, out var cameras) && cameras is not null)
            scene.Cameras = cameras;

        if(reader.TryGet<List<LightDTO>>(SceneChunkType.Lights, out var lights) && lights is not null)
            scene.Lights = lights;

        if(reader.TryGet<List<WorldObjectDTO>>(SceneChunkType.WorldObjects, out var worldObjects) && worldObjects is not null)
            scene.WorldObjects = worldObjects;

        if(reader.TryGet<List<FolderDTO>>(SceneChunkType.Folders, out var folders) && folders is not null)
            scene.Folders = folders;

        if(reader.TryGet<EnvironmentDTO>(SceneChunkType.Environment, out var environment))
            scene.Environment = environment;

        return scene;
    }
    private BrioScene ReadLegacy(byte[] data)
    {
        var legacy = MessagePackSerializer.Deserialize<SceneFileLegacy>(data);

        var scene = new BrioScene
        {
            Actors = legacy.Actors ?? [],
            Cameras = legacy.GameCameras ?? [],
            Manifest = new SceneManifestDTO
            {
                Author = legacy.FileMetaData?.Author,
                Description = legacy.FileMetaData?.Description,
                Base64Image = legacy.FileMetaData?.Base64Image,
            }
        };

        if(legacy.MetaData is not null)
        {
            scene.Manifest.MetaData = new SceneMetaDataDTO
            {
                Map = legacy.MetaData.Map,
                Territory = legacy.MetaData.Territory,
                World = legacy.MetaData.World,
            };
        }

        if(legacy.EnvironmentData is not null)
        {
            scene.Environment = new EnvironmentDTO
            {
                IsTimeFrozen = legacy.EnvironmentData.IsTimeFrozen,
                EorzeaTime = legacy.EnvironmentData.EorzeaTime,
                MinuteOfDay = legacy.EnvironmentData.MinuteOfDay,
                DayOfMonth = legacy.EnvironmentData.DayOfMonth,
                CurrentWeather = legacy.EnvironmentData.CurrentWeather,
                IsWaterFrozen = legacy.EnvironmentData.IsWaterFrozen,
            };
        }

        return scene;
    }

    private bool HasMagic(byte[] data)
    {
        if(data.Length < Magic.Length)
            return false;

        for(int i = 0; i < Magic.Length; i++)
        {
            if(data[i] != Magic[i])
                return false;
        }

        return true;
    }

    //

    private class SceneWriter
    {
        private readonly List<(SceneChunkType Type, int Version, byte[] Payload)> _chunks = [];

        public void AddChunk<T>(SceneChunkType type, T payload, int version = 1)
        {
            _chunks.Add((type, version, MessagePackSerializer.Serialize(payload)));
        }

        public byte[] Build()
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);

            writer.Write(Magic);
            writer.Write(FormatVersion);
            writer.Write(_chunks.Count);

            foreach(var (type, version, payload) in _chunks)
            {
                writer.Write((int)type);
                writer.Write(version);
                writer.Write(payload.Length);
                writer.Write(payload);
            }

            writer.Flush();
            return stream.ToArray();
        }
    }

    private class SceneReader
    {
        private readonly Dictionary<SceneChunkType, byte[]> _chunks = [];
        public int Version { get; private set; }
        public int ChunkCount { get; private set; }

        public SceneReader(byte[] data)
        {
            using var stream = new MemoryStream(data);
            using var reader = new BinaryReader(stream);

            reader.ReadBytes(Magic.Length);
            Version = reader.ReadInt32();
            ChunkCount = reader.ReadInt32();
            if(Version != FormatVersion || ChunkCount <= 0 || ChunkCount > (stream.Length - stream.Position) / 12)
                throw new InvalidDataException("Invalid scene header or unsupported version.");

            for(int i = 0; i < ChunkCount; i++)
            {
                var type = (SceneChunkType)reader.ReadInt32();
                _ = reader.ReadInt32();
                var length = reader.ReadInt32();
                if(length < 0 || length > stream.Length - stream.Position || _chunks.ContainsKey(type))
                    throw new InvalidDataException("Invalid or duplicate scene chunk.");
                var payload = reader.ReadBytes(length);

                _chunks[type] = payload;
            }
            if(stream.Position != stream.Length)
                throw new InvalidDataException("Incomplete scene.");
        }

        public bool TryGet<T>(SceneChunkType type, out T? value)
        {
            if(_chunks.TryGetValue(type, out var payload))
            {
                value = MessagePackSerializer.Deserialize<T>(payload);
                return true;
            }

            value = default;
            return false;
        }
    }


    //
    //


    private int _loadSession;
    public bool IsLoading { get => field && _loadSession == _gpose.Session; private set; }

    /// <summary>How many things couldn't be put in the last scene that was saved.</summary>
    public int LastSkipped { get; private set; }

    /// <summary>Tells you when a save is missing something.</summary>
    public void WarnIfSkipped()
    {
        if(LastSkipped > 0)
            Brio.PopToast($"Saved, but {LastSkipped} thing(s) in the scene couldn't be read and aren't in it. If someone was still loading, save again.", "BillyBrio", NotificationType.Warning);
    }

    public BrioScene CaptureScene()
    {
        BeforeView.EndAll(); // a "before" that's only being looked at isn't what you want to keep
        BrioScene scene = new();

        // Remember which zone this was saved in, so loading it in the same zone
        // can put everything back at its exact world position.
        var defaultCamera = _virtualCameraManager.GetDefaultCamera();

        scene.Manifest.MetaData = new SceneMetaDataDTO
        {
            Territory = (ushort)_clientState.TerritoryType,
            Map = _clientState.MapId,
            DefaultCameraLocked = defaultCamera?.IsLocked ?? false,
            DefaultCameraHardLocked = defaultCamera?.HardLocked ?? false,
            DefaultCameraColorTag = defaultCamera?.ColorTag ?? 0,
            DefaultCameraWasActive = _virtualCameraManager.CurrentCamera is null || _virtualCameraManager.CurrentCamera.CameraID == 0,
            DefaultCameraIsPreviewCamera = defaultCamera is not null && _virtualCameraManager.IsPreviewCamera(defaultCamera.VirtualCamera),
            DefaultCameraState = defaultCamera?.VirtualCamera,
            PhysicsFrozen = _physicsService.IsFreezeEnabled && !global::Brio.Game.World.WorldStop.HoldsPhysics && !global::Brio.Game.World.FlatBackgroundRenderer.HoldsPhysics,
            FlatBackground = global::Brio.Game.World.FlatBackgroundService.Instance?.Settings.Clone(),
            Particles = global::Brio.Game.World.ParticleRenderer.Instance?.Settings.Clone(),
            Decor = DecorNow(),
            VanillaGPose = ConfigurationService.Instance.Configuration.Interface.SaveVanillaGPoseSettings
                ? global::Brio.Game.GPose.VanillaGPoseSettings.Capture()
                : null,
        };

        Vector3 anchor = _objectTable.LocalPlayer?.Position ?? Vector3.Zero;
        scene.Manifest.MetaData.SavedAround = _objectTable.LocalPlayer?.Position;

        static string? FolderOf(Entity e)
            => e.Parent is FolderEntity f && f.IsEditable ? f.Id.Unique : null;

        Dictionary<Guid, string>? collections = null, profiles = null;
        int skipped = 0;
        foreach(var entity in EnumerateEntities(_entityManager.EntityManagerContainer))
        {
            try
            {
                Add(entity);
            }
            catch(Exception ex)
            {
                // One thing that can't be read right now must not cost you everything else.
                skipped++;
                Brio.Log.Warning(ex, $"Couldn't save one {entity.GetType().Name}; the rest is saved.");
            }
        }
        LastSkipped = skipped;

        void Add(Entity entity)
        {
            switch(entity)
            {
                case ActorEntity actorEntity:

                    if(EntityManager.IsClearedAway(actorEntity))
                        break; // Clear Scene took them away: loading this scene must not bring them back

                    ActorDTO actorDto = actorEntity;
                    actorDto.ParentFolderId = FolderOf(actorEntity);
                    actorDto.ColorTag = actorEntity.ColorTag;
                    if(actorEntity.TryGetCapability<PosingCapability>(out var actorPosing))
                        actorDto.IsTransformFrozen = actorPosing.ModelPosing.IsTransformFrozen;
                    if(actorEntity.TryGetCapability<SkeletonPosingCapability>(out var actorSkeletonPosing))
                    {
                        actorDto.ExpressionWeights = global::Brio.Game.Posing.ExpressionSliders.GetAllWeights(actorSkeletonPosing);
                        if(global::Brio.Game.Posing.Alive.Get(actorSkeletonPosing) is { } alive)
                        {
                            actorDto.Breathing = alive.Breath;
                            actorDto.Blinking = alive.Blink;
                        }
                        if(global::Brio.Game.Posing.MovingFace.Get(actorSkeletonPosing) is { } face)
                        {
                            actorDto.MovingFace = face.Look.Id;
                            actorDto.MovingFaceStrength = face.Strength;
                            actorDto.MovingFaceSpeed = face.Speed;
                            actorDto.MovingFacePosition = face.Position;
                            actorDto.MovingFacePlaying = face.Playing;
                        }
                    }

                    // ActorDTO already read the active profile. Fetch the two name
                    // lists at most once per scene, even for crowded autosaves.
                    try
                    {
                        if(actorDto.PenumbraCollection is Guid collection)
                        {
                            collections ??= _penumbraService.IsAvailable ? _penumbraService.GetCollections() : [];
                            actorDto.PenumbraCollectionName = collections.GetValueOrDefault(collection);
                        }
                        if(actorDto.CustomizePlusProfile is Guid ownProfile)
                        {
                            if(profiles == null)
                            {
                                profiles = [];
                                if(_customizePlusService.IsAvailable)
                                    foreach(var known in _customizePlusService.GetProfiles())
                                        profiles[known.UniqueId] = known.Name;
                            }
                            actorDto.CustomizePlusProfileName = profiles.GetValueOrDefault(ownProfile);
                        }
                    }
                    catch(Exception ex)
                    {
                        Brio.Log.Debug(ex, "Couldn't read the names of a collection or profile.");
                    }

                    scene.Actors.Add(actorDto);

                    break;
                case LightEntity lightEntity:

                    if(lightEntity.GameLight.IsWorldLight)
                        break;

                    var lightDto = LightDTO.ToDTO(lightEntity, _lightingService, anchor);
                    if(lightDto is not null)
                    {
                        lightDto.ParentFolderId = FolderOf(lightEntity);
                        scene.Lights.Add(lightDto);
                    }

                    break;
                case WorldObjectEntity worldObjectEntity:

                    var worldObjectDto = WorldObjectDTO.ToDTO(worldObjectEntity, anchor);
                    worldObjectDto.ParentFolderId = FolderOf(worldObjectEntity);
                    if(worldObjectEntity.TryGetCapability<global::Brio.Capabilities.WorldObjects.WorldObjectTransformCapability>(out var objectTransform))
                        worldObjectDto.IsTransformFrozen = objectTransform.IsTransformFrozen;
                    scene.WorldObjects.Add(worldObjectDto);

                    break;
                case FolderEntity folderEntity:

                    if(folderEntity.IsEditable)
                        scene.Folders.Add(new FolderDTO
                        {
                            Id = folderEntity.Id.Unique,
                            ParentId = FolderOf(folderEntity),
                            FriendlyName = folderEntity.FriendlyName,
                            AreChildrenHidden = folderEntity.AreChildrenHidden,
                            ColorTag = folderEntity.ColorTag
                        });

                    break;
                case CameraEntity cameraEntity:
                    if(cameraEntity.IsDefaultCamera)
                        return;

                    scene.Cameras.Add(new CameraDTO
                    {
                        Camera = cameraEntity.VirtualCamera,
                        CameraType = cameraEntity.CameraType,
                        ParentFolderId = FolderOf(cameraEntity),
                        ColorTag = cameraEntity.ColorTag,
                        IsLocked = cameraEntity.IsLocked,
                        IsHardLocked = cameraEntity.HardLocked,
                        Name = cameraEntity.RawName,
                        WasActive = _virtualCameraManager.CurrentCamera == cameraEntity.VirtualCamera,
                        IsPreviewCamera = _virtualCameraManager.IsPreviewCamera(cameraEntity.VirtualCamera),
                    });

                    break;
            }
        }

        var environmentEntity = _entityManager.GetEntity<EnvironmentContainerEntity>("environment");

        if(environmentEntity is not null)
        {
            var wc = environmentEntity.GetCapability<TimeWeatherCapability>();
            var wrc = environmentEntity.GetCapability<WorldRenderingCapability>();

            scene.Environment = new EnvironmentDTO
            {
                CurrentWeather = wc.EnvironmentService.CurrentWeather,
                IsWeatherLocked = wc.EnvironmentService.WeatherOverrideEnabled && !global::Brio.Game.World.WorldStop.HoldsWeather,
                IsTimeFrozen = wc.TimeService.IsTimeFrozen && !global::Brio.Game.World.WorldStop.HoldsTime,
                EorzeaTime = wc.TimeService.EorzeaTime,
                DayOfMonth = wc.TimeService.DayOfMonth,
                MinuteOfDay = wc.TimeService.MinuteOfDay,
                IsWaterFrozen = wrc.WorldRenderingService.IsWaterFrozen && !global::Brio.Game.World.WorldStop.HoldsWater
            };
        }

        return scene;

        static IEnumerable<Entity> EnumerateEntities(Entity root)
        {
            foreach(var child in root.Children)
            {
                yield return child;

                foreach(var descendant in EnumerateEntities(child))
                    yield return descendant;
            }
        }
    }

    private int _loadNumber;

    /// <summary>False: it didn't start (someone is still loading), and it said so.</summary>
    public bool ImportScene(BrioScene scene, bool destroyAll = true, bool useRelativeLightPositions = true, bool useRelativeWorldObjectPositions = true, SceneImportOptions importOptions = SceneImportOptions.All)
    {
        if(!_gpose.IsGPosing) return false;
        if((importOptions & SceneImportOptions.All) == SceneImportOptions.None)
        {
            Brio.NotifyError("Select at least one scene category before importing.");
            return false;
        }
        if(IsLoading)
        {
            Brio.NotifyError("Wait for the current scene to finish loading.");
            return false;
        }
        // Someone who's still loading can't be taken away yet. It used to go on anyway, and the new scene ended up on top of the old one.
        var config = ConfigurationService.Instance.Configuration;
        bool replaces = destroyAll || config.SceneDestoryActorsBeforeImport || (config.Import.OnlyLoadSceneEntities && importOptions.HasFlag(SceneImportOptions.Actors));
        if(replaces && _actorSpawnService.AnyGPoseActorStillLoading(out var loadingName))
        {
            Brio.Log.Info($"[Scene] Not loaded: {ProblemReport.Who(loadingName)} is still loading.");
            Brio.PopToast($"{loadingName} is still loading. Give it a moment, then load the scene again.", "BillyBrio", NotificationType.Warning);
            return false;
        }

        _loadSession = _gpose.Session;
        int number = ++_loadNumber;
        IsLoading = true;
        try
        {
            ImportNow(scene, number, destroyAll, useRelativeLightPositions, useRelativeWorldObjectPositions, importOptions);
            return true;
        }
        catch
        {
            ++_loadNumber; // retire callbacks queued by the failed import
            IsLoading = false; // or auto-saving and clearing would wait for it forever
            throw;
        }
    }

    private unsafe void ImportNow(BrioScene scene, int number, bool destroyAll, bool useRelativeLightPositions, bool useRelativeWorldObjectPositions, SceneImportOptions importOptions)
    {
        bool Current() => number == _loadNumber && _loadSession == _gpose.Session && _gpose.IsGPosing;
        global::Brio.Game.World.WorldStop.LetGo();

        // "Only load what's in the scene": replace the whole current scene and
        // hide leftover open-world characters. Skipped for partial imports
        // (e.g. lights only) so those still add on top of what you have.
        bool onlySceneEntities = ConfigurationService.Instance.Configuration.Import.OnlyLoadSceneEntities
            && importOptions.HasFlag(SceneImportOptions.Actors);
        if(onlySceneEntities)
            destroyAll = true;

        // ("Clear first" is a setting too. The new ones have to wait for the old ones to be gone either way.)
        destroyAll |= ConfigurationService.Instance.Configuration.SceneDestoryActorsBeforeImport;

        bool exactPositions = ShouldUseExactWorldPositions(scene);
        MissingThings.Clear(); // what the scene before this one missed

        // Put Freeze Physics back the way it was when saved. Only flip it when it
        // differs: enabling twice would lose the game's original physics code.
        // (It belongs to the characters: loading only the lights leaves yours alone.)
        if(importOptions.HasFlag(SceneImportOptions.Actors) && scene.Manifest.MetaData?.PhysicsFrozen is bool savedFrozen && savedFrozen != _physicsService.IsFreezeEnabled)
        {
            if(savedFrozen)
                _physicsService.FreezeEnable();
            else
                _physicsService.FreezeRevert();
        }
        if(exactPositions)
        {
            // Absolute positions for everything; ignore where the player is standing.
            useRelativeLightPositions = false;
            useRelativeWorldObjectPositions = false;
        }

        Vector3? lightAnchor = useRelativeLightPositions ? _objectTable.LocalPlayer?.Position ?? Vector3.Zero : null;
        Vector3? worldObjectAnchor = useRelativeWorldObjectPositions ? _objectTable.LocalPlayer?.Position ?? Vector3.Zero : null;

        var actorCapability = _entityManager.EntityManagerContainer.GetCapability<ActorContainerCapability>();

        if(ConfigurationService.Instance.Configuration.SceneDestoryActorsBeforeImport || destroyAll)
        {
            actorCapability.DestroyAll(hideYou: onlySceneEntities);
            Cleared?.Invoke(); // a replacement autosave or partial import has no project to overwrite

            _virtualCameraManager.DestroyAll();
            _lightingService.DestroyAll();
            _worldObjectService.DestroyAll();

            _entityManager.DestroyAllFolders(); //Do this last to everything is already gone by the time we get here
        }

        // Hide leftover open-world characters only once every scene actor has
        // finished loading and posing. Hiding them earlier breaks the pose import.
        int pendingActors = importOptions.HasFlag(SceneImportOptions.Actors) ? scene.Actors.Count : 0;
        bool overworldHidden = false;

        if(onlySceneEntities)
        {
            if(pendingActors == 0)
                _framework.RunOnTick(HideOverworldOnce, delayTicks: 5);
            else
                _framework.RunOnTick(HideOverworldOnce, delayTicks: 3600); // safety net (~1 min) if an actor never finishes
        }

        var folderMap = new Dictionary<string, FolderEntity>();
        if(importOptions.HasFlag(SceneImportOptions.Folders))
        {
            foreach(var folderDto in scene.Folders)
            {
                var folder = _entityManager.CreateEntityOnEntityContainer<FolderEntity>(folderDto.FriendlyName);

                folder.IsLoadedFromProject = true;
                folder.AreChildrenHidden = folderDto.AreChildrenHidden;
                folder.ColorTag = folderDto.ColorTag;

                folderMap[folderDto.Id] = folder;
            }

            foreach(var folderDto in scene.Folders)
            {
                if(folderDto.ParentId is not null
                    && folderMap.TryGetValue(folderDto.ParentId, out var parent)
                    && folderMap.TryGetValue(folderDto.Id, out var child))

                    _entityManager.MoveEntity(child, parent);
            }
        }

        if(importOptions.HasFlag(SceneImportOptions.Actors))
        {
            foreach(ActorDTO actorFile in scene.Actors)
            {
                if(destroyAll)
                {
                    _framework.RunOnTick(() =>
                    {
                        SpawnActor();
                    }, delayTicks: 5);
                }
                else
                {
                    SpawnActor();
                }

                void SpawnActor()
                {
                    if(!Current()) return;
                    Entities.Core.EntityId actorId;
                    Dalamud.Game.ClientState.Objects.Types.ICharacter actor;
                    try
                    {
                        (actorId, actor) = actorCapability.CreateCharacter(actorFile.HasChild, false, forceSpawnActorWithoutCompanion: !actorFile.HasChild);
                    }
                    catch(Exception ex)
                    {
                        // One who can't come (GPose is full, for example) mustn't stop the rest of the scene.
                        Brio.Log.Warning(ex, $"Couldn't spawn {ProblemReport.Who(actorFile.Name)}.");
                        MissingThings.Add(new() { Kind = MissingThings.Kind.Person, Who = actorFile.Name, What = "Couldn't be spawned. GPose may be full.", Tip = "Remove someone you don't need, then load the scene again." });
                        ActorFinished();
                        return;
                    }

                    ActorEntity? target = null;
                    _framework.RunUntilSatisfied(
                        () =>
                        {
                            if(!Current()) return true;
                            target = _entityManager.GetEntity<ActorEntity>(actorId);
                            return target != null && actor.IsValid() && actor.Native()->IsReadyToDraw();
                        },
                        ready =>
                        {
                            _framework.RunOnTick(() =>
                            {
                                if(!Current()) return;
                                if(!ready || target is not { IsAttached: true } entity || !actor.IsValid()
                                    || !ReferenceEquals(entity, _entityManager.GetEntity<ActorEntity>(actorId)))
                                {
                                    MissingThings.Add(new() { Kind = MissingThings.Kind.Person, Who = actorFile.Name,
                                        What = "The actor disappeared or did not finish loading." });
                                    ActorFinished();
                                    return;
                                }
                                entity.IsLoading = true;
                                entity.LoadingDescription = $"Loading {actorFile.Name}...";
                                entity.IsLoadedFromProject = true;
                                Reparent(entity, actorFile.ParentFolderId);
                                _ = ApplyDataToActor(entity, actorFile, exactPositions, ActorFinished);
                            });
                        },
                        600,
                        dontStartFor: 3
                    );
                }
            }
        }

        if(importOptions.HasFlag(SceneImportOptions.Cameras))
        {
            CameraEntity? cameraToActivate = null;

            // Somewhere else than where it was saved, everyone and everything comes to where you are. Free cameras stayed behind at the old spot.
            Vector3? cameraShift = useRelativeLightPositions && scene.Manifest.MetaData?.SavedAround is { } around && _objectTable.LocalPlayer?.Position is { } here
                ? here - around : null;
            void Along(VirtualCamera? camera)
            {
                if(camera is null || cameraShift is not { } shift)
                    return;
                if(camera.IsFreeCamera)
                    camera.Position += shift;
                camera.SpawnPosition += shift;
                foreach(var point in camera.Dolly?.Points ?? [])
                    point.Position += shift;
            }

            foreach(CameraDTO item in scene.Cameras)
            {
                Along(item.Camera);
                var (_, cameraId) = _virtualCameraManager.CreateCamera(item.CameraType, false, false, item.Camera);
                var cameraEntity = _entityManager.GetEntity<CameraEntity>(new CameraId(cameraId));
                Reparent(cameraEntity, item.ParentFolderId);

                if(cameraEntity is not null)
                {
                    cameraEntity.IsLocked = item.IsLocked;
                    cameraEntity.HardLocked = item.IsHardLocked;
                    if(!string.IsNullOrEmpty(item.Name))
                        cameraEntity.RawName = item.Name;
                    cameraEntity.ColorTag = item.ColorTag;
                    if(item.WasActive)
                        cameraToActivate = cameraEntity;
                    if(item.IsPreviewCamera)
                        _virtualCameraManager.PreviewCamera = cameraEntity.VirtualCamera;
                }
            }

            // Put the cameras back the way they were when the scene was saved:
            // the same camera active, with the same lock state.
            var savedMeta = scene.Manifest.MetaData;
            var defaultCamera = _virtualCameraManager.GetDefaultCamera();

            // Default camera settings (FoV, pivot, zoom, free cam spot...).
            if(defaultCamera is not null && savedMeta?.DefaultCameraState is not null)
            {
                try
                {
                    Along(savedMeta.DefaultCameraState);
                    _virtualCameraManager.LoadCameraFromDTO(new CameraDTO { Camera = savedMeta.DefaultCameraState, CameraType = defaultCamera.CameraType }, defaultCamera);
                }
                catch(Exception ex)
                {
                    Brio.Log.Warning(ex, "Couldn't restore the default camera's settings.");
                }
            }

            if(defaultCamera is not null && savedMeta?.DefaultCameraLocked is bool defaultLocked)
            {
                defaultCamera.IsLocked = defaultLocked;
                defaultCamera.HardLocked = savedMeta.DefaultCameraHardLocked ?? false;
                if(savedMeta.DefaultCameraColorTag is int tag)
                    defaultCamera.ColorTag = tag;
            }

            if(defaultCamera is not null && savedMeta?.DefaultCameraIsPreviewCamera is bool preview)
            {
                if(preview)
                    _virtualCameraManager.PreviewCamera = defaultCamera.VirtualCamera;
                else if(_virtualCameraManager.IsPreviewCamera(defaultCamera.VirtualCamera))
                    _virtualCameraManager.PreviewCamera = null;
            }

            // Flat color background (only scenes saved with this build have it).
            if(savedMeta?.FlatBackground is not null && global::Brio.Game.World.FlatBackgroundService.Instance is { } flatBackground)
                flatBackground.Settings = savedMeta.FlatBackground.Clone();
            if(savedMeta?.Particles is not null && global::Brio.Game.World.ParticleRenderer.Instance is { } particles)
            {
                particles.Settings = savedMeta.Particles.Clone();
                particles.RestoreSpot();
            }
            if(savedMeta?.Decor is not null && global::Brio.Game.World.ParticleRenderer.Instance is { } hung)
            {
                var decor = savedMeta.Decor.Clone();
                if(!exactPositions)
                    decor.MoveBy((_objectTable.LocalPlayer?.Position ?? decor.SavedAround) - decor.SavedAround);
                hung.Decor = decor;
            }

            // The game's own GPose settings.
            if(savedMeta?.VanillaGPose is not null && ConfigurationService.Instance.Configuration.Interface.SaveVanillaGPoseSettings)
            {
                try
                {
                    global::Brio.Game.GPose.VanillaGPoseSettings.Restore(savedMeta.VanillaGPose);
                }
                catch(Exception ex)
                {
                    Brio.Log.Warning(ex, "[GPose] Couldn't restore the vanilla GPose settings.");
                }
            }

            if(cameraToActivate is not null)
                _virtualCameraManager.SelectCamera(cameraToActivate.VirtualCamera);
            else if(defaultCamera is not null && savedMeta?.DefaultCameraWasActive == true)
                _virtualCameraManager.SelectCamera(defaultCamera.VirtualCamera);
        }

        // I really hate this Folder shit. But I don't know anyother way to do it atm

        if(importOptions.HasFlag(SceneImportOptions.Lights))
        {
            foreach(LightDTO light in scene.Lights)
            {
                _lightingService.SpawnFromDTO(light, lightAnchor, FolderFor(light.ParentFolderId));
            }
        }

        if(importOptions.HasFlag(SceneImportOptions.WorldObjects))
        {
            foreach(WorldObjectDTO worldObject in scene.WorldObjects)
            {
                _worldObjectService.SpawnFromDTO(worldObject, worldObjectAnchor, FolderFor(worldObject.ParentFolderId), why =>
                {
                    // Pieces of another map are never here, that's normal.
                    if(worldObject.ObjectType != global::Brio.Game.WorldObjects.WorldObjectType.MapObject || exactPositions)
                        MissingThings.Add(new() { Kind = MissingThings.Kind.Thing, Who = string.IsNullOrEmpty(worldObject.FriendlyName) ? worldObject.GivenName ?? "Something" : worldObject.FriendlyName, What = why, Tip = worldObject.Path });
                });
            }
        }

        if(importOptions.HasFlag(SceneImportOptions.Environment) && scene.Environment is not null)
        {
            var environmentEntity = _entityManager.GetEntity<EnvironmentContainerEntity>("environment")!;
            var wc = environmentEntity.GetCapability<TimeWeatherCapability>();
            var wrc = environmentEntity.GetCapability<WorldRenderingCapability>();

            wc.EnvironmentService.CurrentWeather = scene.Environment.CurrentWeather;
            if(scene.Environment.IsWeatherLocked is { } locked)
                wc.EnvironmentService.WeatherOverrideEnabled = locked;
            wc.TimeService.IsTimeFrozen = scene.Environment.IsTimeFrozen;
            wc.TimeService.EorzeaTime = scene.Environment.EorzeaTime;
            wc.TimeService.DayOfMonth = scene.Environment.DayOfMonth;
            wc.TimeService.MinuteOfDay = scene.Environment.MinuteOfDay;
            wrc.WorldRenderingService.IsWaterFrozen = scene.Environment.IsWaterFrozen;
        }

        // Done once everyone has arrived too (an MCDF can take a while), or after about a minute.
        void CheckDone(int waited)
        {
            if(!Current())
                return; // another scene is being loaded by now
            if(Volatile.Read(ref pendingActors) > 0 && waited < 3600)
                _framework.RunOnTick(() => CheckDone(waited + 30), delayTicks: 30);
            else
            {
                IsLoading = false;
                MissingThings.Show();
            }
        }
        _framework.RunOnTick(() => CheckDone(250), delayTicks: 250);

        //

        void Reparent(Entity? entity, string? parentFolderId)
        {
            if(entity is null || parentFolderId is null)
                return;

            if(folderMap.TryGetValue(parentFolderId, out var folder))
                _entityManager.MoveEntity(entity, folder);
        }

        FolderEntity? FolderFor(string? parentFolderId)
            => parentFolderId is not null && folderMap.TryGetValue(parentFolderId, out var folder) ? folder : null;

        void HideOverworldOnce()
        {
            if(!Current() || !onlySceneEntities || overworldHidden)
                return;

            overworldHidden = true;
            _overworldHideService.HideAllOverworldCharacters();
        }

        void ActorFinished()
        {
            if(Interlocked.Decrement(ref pendingActors) <= 0)
                _framework.RunOnTick(HideOverworldOnce, delayTicks: 30);
        }
    }

    private static string Named(string? name) => string.IsNullOrEmpty(name) ? "" : $" \"{name}\"";

    /// <summary>From "What's missing?": gives one person their saved look and pose again.</summary>
    public void TryActorAgain(ActorEntity actor, ActorDTO saved, bool exactPositions)
    {
        if(IsLoading || actor.IsLoading)
            return;
        MissingThings.Forget(actor);
        actor.IsLoading = true;
        actor.LoadingDescription = $"Loading {saved.Name}...";
        _ = ApplyDataToActor(actor, saved, exactPositions, () => _framework.RunOnTick(MissingThings.Show));
    }

    private void ApplySavedCustomizePlusProfile(ActorEntity actorEntity, ActorAppearanceCapability appearance, ActorDTO actorFile, bool quiet = false, bool exactPositions = false)
    {
        if(!actorEntity.IsAttached || (quiet && (!appearance.IsProfileOverridden || appearance.HasMCDF
            || appearance.SelectedDesign.id != actorFile.CustomizePlusProfile)))
            return;
        if(!actorFile.HasCustomizePlus || actorFile.CustomizePlusProfile is not Guid profileId || profileId == Guid.Empty)
        {
            if(!quiet)
                Brio.Log.Info($"[C+] No Customize+ profile was saved for actor: {ProblemReport.Who(actorFile.Name)}");
            return;
        }

        if(!_customizePlusService.IsAvailable)
        {
            if(!quiet)
            {
                Brio.Log.Info($"[C+] Customize+ isn't available; skipping profile for {ProblemReport.Who(actorFile.Name)}.");
                MissingThings.Add(new() { Kind = MissingThings.Kind.Profile, Who = actorFile.Name, What = $"Their Customize+ profile{Named(actorFile.CustomizePlusProfileName)} isn't on: Customize+ isn't running, or it's turned off in BillyBrio's settings.", PluginOff = true, Actor = actorEntity, Saved = actorFile, Exact = exactPositions });
            }
            return;
        }

        try
        {
            var (_, data) = _customizePlusService.GetProfile(profileId);
            if(string.IsNullOrEmpty(data))
            {
                if(quiet)
                    return;

                Brio.Log.Warning($"[C+] Saved Customize+ profile {profileId} for {ProblemReport.Who(actorFile.Name)} wasn't found.");
                MissingThings.Add(new() { Kind = MissingThings.Kind.Profile, Who = actorFile.Name, What = $"Their Customize+ profile{Named(actorFile.CustomizePlusProfileName)} wasn't found. It may have been deleted.", Actor = actorEntity, Saved = actorFile, Exact = exactPositions });
                return;
            }

            string profileName = "Profile";
            foreach(var profile in _customizePlusService.GetProfiles())
            {
                if(profile.UniqueId == profileId)
                {
                    profileName = profile.Name;
                    break;
                }
            }

            if(!actorEntity.GameObject.IsValid())
                return;

            Brio.Log.Info($"[C+] Applying Customize+ profile '{profileName}' to actor: {ProblemReport.Who(actorEntity.FriendlyName)}");
            appearance.SelectedDesign = (profileName, profileId);
            appearance.SetProfile(data);
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "[C+] Couldn't apply Customize+ profile for actor: " + ProblemReport.Who(actorFile.Name));
        }
    }

    /// <summary>
    /// Clears the scene for a fresh start: removes every actor Brio spawned plus all
    /// Brio cameras, lights, props and folders. Your own GPose character stays.
    /// </summary>
    /// <summary>The scene was emptied for a new project.</summary>
    public event Action? Cleared;

    public void ClearScene()
    {
        if(IsLoading)
        {
            Brio.Log.Info("[Clear] Skipped: a scene is still loading.");
            Brio.PopToast("Wait for the scene to finish loading before clearing it.", "Brio", NotificationType.Warning);
            return;
        }

        // Deleting an actor while its model is still loading can leave GPose stuck on an endless
        // loading screen, so wait until BillyBrio's own actors have finished loading.
        if(_actorSpawnService.AnyGPoseActorStillLoading(out var loadingName))
        {
            Brio.Log.Info($"[Clear] Skipped: {ProblemReport.Who(loadingName)} is still loading.");
            Brio.PopToast($"{loadingName} is still loading. Give it a moment, then clear again.", "Brio", NotificationType.Warning);
            return;
        }

        ++_loadNumber;
        Brio.Log.Info("[Clear] Clearing the scene...");

        try
        {
            // Brio's own list of spawned actors isn't reliable (it can end up empty),
            // so go by what's actually in GPose: remove every GPose actor except
            // your own character, like "Override Current Scene" does minus you.
            var playerName = _objectTable.LocalPlayer?.PlainName();
            int removed = 0, kept = 0, hiddenOthers = 0;

            for(int i = ActorTableHelpers.GPoseStart; i <= ActorTableHelpers.GPoseEnd; i++)
            {
                var obj = _objectTable[i];
                if(obj is null)
                    continue;

                bool isYou = playerName is not null
                    && obj.ObjectKind == Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Pc
                    && obj.PlainName() == playerName;

                if(isYou)
                {
                    kept++;
                    continue;
                }

                // Not BillyBrio's (sync plugins make GPose copies of your synced people and keep
                // working on them): hide instead of deleting, which could freeze GPose.
                if(!_actorSpawnService.IsBrioMade(obj))
                {
                    _overworldHideService.HideGPoseActor(obj);
                    hiddenOthers++;
                    continue;
                }


                if(_actorSpawnService.DestroyObject(obj))
                    removed++;
            }

            Brio.Log.Info($"[Clear] Removed {removed} actors, kept {kept} (your character), hid {hiddenOthers} made by other plugins (they stay hidden until GPose ends).");
            _virtualCameraManager.DestroyAll();
            _lightingService.DestroyAll();
            _worldObjectService.DestroyAll();
            _entityManager.DestroyAllFolders(); // last, so everything inside is already gone

            _virtualCameraManager.ApplyDefaultCameraStartMode();

            MissingThings.Clear();
            Cleared?.Invoke();
            Brio.Log.Info("[Clear] Cleared the scene for a new project.");
            Brio.PopToast("Scene cleared. Ready for a new project!", "Brio", NotificationType.Success);
        }
        catch(Exception ex)
        {
            Brio.Log.Error(ex, "[Clear] Failed to clear the scene.");
            Brio.PopToast("Something went wrong while clearing the scene. Check /xllog.", "Brio", NotificationType.Error);
        }
    }

    private bool ShouldUseExactWorldPositions(BrioScene scene)
    {
        if(!ConfigurationService.Instance.Configuration.Import.UseExactWorldPositions)
            return false;

        uint savedTerritory = scene.Manifest.MetaData?.Territory ?? 0;
        uint currentTerritory = _clientState.TerritoryType;

        if(savedTerritory == 0)
        {
            Brio.Log.Info("Scene has no saved zone (saved with an older Brio), loading relative to the player.");
            Brio.PopToast("This scene was saved without zone info, so it was placed around your character. Re-save it to get exact positions next time.", "Brio Scene Import", NotificationType.Info);
            return false;
        }

        if(savedTerritory != currentTerritory)
        {
            Brio.Log.Info($"Scene was saved in territory {savedTerritory}, current is {currentTerritory}; loading relative to the player.");
            Brio.PopToast("This scene was saved in a different zone, so it was placed around your character instead.", "Brio Scene Import", NotificationType.Info);
            return false;
        }

        Brio.Log.Info($"Loading scene at exact saved world positions (territory {savedTerritory}).");
        return true;
    }

    private global::Brio.Game.World.DecorSettings? DecorNow()
    {
        var decor = global::Brio.Game.World.ParticleRenderer.Instance?.Decor.Clone();
        if(decor is not null)
            decor.SavedAround = _objectTable.LocalPlayer?.Position ?? Vector3.Zero;
        return decor;
    }

    // Only one MCDF can load at a time, so scene actors take turns.
    private static readonly System.Threading.SemaphoreSlim _mcdfGate = new(1, 1);

    private static void entityLoadingText(ActorEntity entity, string text) => entity.LoadingDescription = text;

    private async Task ApplyDataToActor(ActorEntity actorEntity, ActorDTO actorFile, bool exactPositions = false, Action? onFinished = null)
    {
        var posingCapability = actorEntity.GetCapability<PosingCapability>();
        var appearanceCapability = actorEntity.GetCapability<ActorAppearanceCapability>();
        var actionTimeline = actorEntity.GetCapability<ActionTimelineCapability>();

        actorEntity.FriendlyName = actorFile.Name;
        actorEntity.ColorTag = actorFile.ColorTag;

        actionTimeline.SetOverallSpeedOverride(0);

        await _framework.RunOnTick(async () =>
        {
            bool finishScheduled = false;
            try
            {
                if(!actorEntity.IsAttached) return;
                Brio.Log.Verbose("Applying data to actor: " + actorEntity.Id);

                var pem = actorFile.HasPenumbra;
                var wasSync = actorFile.WasMCDF && actorFile.WasOtherPlayer;

                // BillyBrio: an actor loaded from an .mcdf file gets that file loaded again,
                // and only then its pose and face (so the face is posed on the right face).
                bool mcdfReloaded = false;
                if(actorFile.WasMCDF && !string.IsNullOrEmpty(actorFile.McdfPath))
                    await global::Brio.MCDF.Game.Services.CopySnapshots.WaitForWrite(actorFile.McdfPath);

                if(actorFile.WasMCDF && !string.IsNullOrEmpty(actorFile.McdfPath) && System.IO.File.Exists(actorFile.McdfPath))
                {
                    await _mcdfGate.WaitAsync();
                    try
                    {
                        entityLoadingText(actorEntity, $"Loading {actorFile.Name}'s MCDF...");
                        var deadline = DateTime.UtcNow.AddSeconds(60);
                        while(global::Brio.MCDF.Game.Services.MCDFService.Instance?.IsApplyingMCDF == true && DateTime.UtcNow < deadline)
                            await Task.Delay(250);

                        if(!actorEntity.IsAttached) return;
                        var result = await appearanceCapability.LoadMCDF(actorFile.McdfPath, newActorIfSelf: false);
                        mcdfReloaded = result == global::Brio.API.BrioApiResult.Success;
                        if(mcdfReloaded)
                        {
                            await _redrawService.WaitForDrawing(actorEntity.GameObject);
                            await Task.Delay(500); // let the new face and skeleton settle before posing
                        }
                    }
                    catch(Exception ex)
                    {
                        Brio.Log.Warning(ex, $"Couldn't reload the MCDF for {ProblemReport.Who(actorFile.Name)}.");
                    }
                    finally
                    {
                        _mcdfGate.Release();
                    }

                    if(!mcdfReloaded)
                        MissingThings.Add(new() { Kind = MissingThings.Kind.Mcdf, Who = actorFile.Name, What = $"Their MCDF was found but couldn't be loaded ({System.IO.Path.GetFileName(actorFile.McdfPath)}).", Tip = "It may be damaged. Pick another copy, or the same one to try again.", Actor = actorEntity, Saved = actorFile, Exact = exactPositions });
                }
                else if(actorFile.WasMCDF)
                {
                    Brio.Log.Info($"Actor {ProblemReport.Who(actorFile.Name)} - m:{actorFile.WasMCDF} - s:{wasSync} was locked at the time of saving. Appearance will not be imported.");
                    MissingThings.Add(string.IsNullOrEmpty(actorFile.McdfPath)
                        ? new() { Kind = MissingThings.Kind.Mcdf, Who = actorFile.Name, What = "This save has no MCDF for their synced look.", Tip = "Have an .mcdf of them? Pick it here.", Actor = actorEntity, Saved = actorFile, Exact = exactPositions }
                        : new() { Kind = MissingThings.Kind.Mcdf, Who = actorFile.Name, What = $"Their MCDF isn't where it was: {System.IO.Path.GetFileName(actorFile.McdfPath)}", Tip = actorFile.McdfPath, Actor = actorEntity, Saved = actorFile, Exact = exactPositions });
                }

                if(!actorEntity.IsAttached) return;
                if(!mcdfReloaded)
                {
                    var applyGlamourer = _glamourerService.IsAvailable && actorFile.HasGlamourer
                        && (!string.IsNullOrEmpty(actorFile.GlamourerDesignBase64) || actorFile.GlamourerDesign is not null);

                    if(applyGlamourer)
                    {
                        Brio.Log.Verbose("Applying glamourer design for actor: " + ProblemReport.Who(actorEntity.FriendlyName));
                        if(!string.IsNullOrEmpty(actorFile.GlamourerDesignBase64))
                        {
                            _glamourerService.SetState(actorEntity.GameObject, actorFile.GlamourerDesignBase64);
                        }
                        else
                        {
                            _glamourerService.ApplyDesign(actorFile.GlamourerDesign!.Value, actorEntity.GameObject);
                        }
                    }
                    else
                    {
                        if(actorFile.AnamnesisCharaFile.IsExtendedAppearanceValid)
                        {
                            BrioUtilities.ImportShadersFromFile(ref appearanceCapability._modelShaderOverride, actorFile.AnamnesisCharaFile);
                            await appearanceCapability.SetAppearance(actorFile.AnamnesisCharaFile, AppearanceImportOptions.All);
                        }
                        else
                        {
                            await appearanceCapability.SetAppearance(actorFile.AnamnesisCharaFile, AppearanceImportOptions.All);
                        }
                    }

                    if(!applyGlamourer && actorFile.HasGlamourer && !actorFile.WasMCDF && !_glamourerService.IsAvailable)
                        MissingThings.Add(new() { Kind = MissingThings.Kind.Glamourer, Who = actorFile.Name, What = "Their Glamourer look isn't on: Glamourer isn't running, or it's turned off in BillyBrio's settings.", Tip = "They got the game's own version of the look.", PluginOff = true, Actor = actorEntity, Saved = actorFile, Exact = exactPositions });

                    if(pem && actorFile.PenumbraCollection is Guid wanted && wanted != Guid.Empty && !actorFile.WasMCDF)
                    {
                        bool running = _penumbraService.IsAvailable;
                        bool collectionHere = running && _penumbraService.GetCollections().ContainsKey(wanted);
                        if(!collectionHere)
                            MissingThings.Add(new() { Kind = MissingThings.Kind.Collection, Who = actorFile.Name, What = running
                                ? $"Their Penumbra collection{Named(actorFile.PenumbraCollectionName)} wasn't found. It may have been deleted."
                                : $"Their Penumbra collection{Named(actorFile.PenumbraCollectionName)} isn't on: Penumbra isn't running, or it's turned off in BillyBrio's settings.",
                                PluginOff = !running, Actor = actorEntity, Saved = actorFile, Exact = exactPositions });
                    }

                    if(pem && actorFile.PenumbraCollection.HasValue && _penumbraService.IsAvailable)
                    {
                        Brio.Log.Verbose($"Applying penumbra collection for actor: {ProblemReport.Who(actorEntity.FriendlyName)} - P:{actorFile.PenumbraCollection.Value}");
                        appearanceCapability.UseCollection(actorFile.PenumbraCollection.Value);
                    }

                    await _redrawService.WaitForDrawing(actorEntity.GameObject);

                    // Brio used to only log the saved Customize+ profile here.
                    // Apply it for real. The draw wait above often times out before
                    // the actor is fully drawn, so apply again once it has settled.
                    ApplySavedCustomizePlusProfile(actorEntity, appearanceCapability, actorFile, exactPositions: exactPositions);
                    _ = _framework.RunOnTick(() => ApplySavedCustomizePlusProfile(actorEntity, appearanceCapability, actorFile, quiet: true), delayTicks: 60);
                    _ = _framework.RunOnTick(() => ApplySavedCustomizePlusProfile(actorEntity, appearanceCapability, actorFile, quiet: true), delayTicks: 180);
                }

                Brio.Log.Verbose("Importing pose for actor: " + ProblemReport.Who(actorFile.Name));

                var mountPose = false;
                if(actorFile.Child is not null && actorFile.Child.Companion.Kind == CompanionKind.Mount)
                    mountPose = true;

                if(mountPose == false)
                    posingCapability.ImportPose(actorFile.PoseFile, asScene: true, forceAbsolutePosition: exactPositions);

                if(actorEntity.HasCapability<CompanionCapability>() == true && actorFile.HasChild && actorFile.Child is not null)
                {
                    var companionCapability = actorEntity.GetCapability<CompanionCapability>();

                    companionCapability.SetCompanion(actorFile.Child.Companion);

                    var expected = actorFile.Child.Companion;
                    bool MatchesChild() => actorEntity.IsAttached && companionCapability.Character.IsValid()
                        && companionCapability.Character.CalculateCompanionInfo(out var actual)
                        && actual.Kind == expected.Kind && actual.Id == expected.Id
                        && companionCapability.GetCompanionAsEntity() is not null;
                    await _framework.RunUntilSatisfied(
                        () => !actorEntity.IsAttached || MatchesChild(),
                        ready =>
                        {
                            if(!actorEntity.IsAttached) return;
                            Brio.Log.Verbose("Importing pose for companion: " + actorFile.Child);

                            if(ready && MatchesChild() && actorFile.Child.PoseFile is not null)
                            {
                                var companionEntity = companionCapability.GetCompanionAsEntity();

                                if(companionEntity is not null && companionEntity.TryGetCapability<PosingCapability>(out var companionPosing))
                                {
                                    companionPosing.ImportPose(actorFile.Child.PoseFile, asScene: true, freezeOnLoad: true, forceAbsolutePosition: exactPositions);
                                }
                            }

                            if(mountPose == true)
                                posingCapability.ImportPose(actorFile.PoseFile, asScene: true, forceAbsolutePosition: exactPositions);
                        },
                        100,
                        dontStartFor: 3
                    );
                }
                else if(mountPose) // no room for the mount this time: the rider still gets their pose
                {
                    posingCapability.ImportPose(actorFile.PoseFile, asScene: true, forceAbsolutePosition: exactPositions);
                }

                // Once the pose has landed: restore the transform lock, then report
                // done (the open-world hide waits for every actor to report done).
                _ = _framework.RunOnTick(() =>
                {
                    try
                    {
                        if(!actorEntity.IsAttached) return;
                        if(actorFile.IsTransformFrozen && actorEntity.TryGetCapability<PosingCapability>(out var frozenPosing))
                            frozenPosing.ModelPosing.IsTransformFrozen = true;

                        if(actorEntity.TryGetCapability<SkeletonPosingCapability>(out var sliderPosing))
                        {
                            global::Brio.Game.Posing.ExpressionSliders.SetAllWeights(sliderPosing, actorFile.ExpressionWeights);
                            global::Brio.Game.Posing.Alive.Set(sliderPosing, actorFile.Breathing, actorFile.Blinking);
                            global::Brio.Game.Posing.MovingFace.Restore(sliderPosing, actorFile.MovingFace, actorFile.MovingFaceStrength, actorFile.MovingFaceSpeed, actorFile.MovingFacePosition, actorFile.MovingFacePlaying);
                        }

                    }
                    finally { onFinished?.Invoke(); }
                }, delayTicks: 20);
                finishScheduled = true;

                Brio.Log.Debug("Finished applying data to actor: " + ProblemReport.Who(actorFile.Name));
            }
            catch(Exception ex)
            {
                Brio.Log.Error(ex, "Failed applying data to actor: " + ProblemReport.Who(actorFile.Name));
                MissingThings.Add(new() { Kind = MissingThings.Kind.Person, Who = actorFile.Name, What = "Something went wrong while they were being put together, so part of their look or pose may be missing.", Actor = actorEntity, Saved = actorFile, Exact = exactPositions });
            }
            finally
            {
                actorEntity.IsLoading = false;
                if(!finishScheduled)
                    onFinished?.Invoke();
            }

        }, delayTicks: 10);
    }
}

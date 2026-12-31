using Brio.Capabilities.Core;
using Brio.Config;
using Brio.Core;
using Brio.Entities.Actor;
using Brio.Entities.Camera;
using Brio.Entities.Core;
using Brio.Entities.Debug;
using Brio.Entities.World;
using Brio.Services;
using Brio.Services.MediatorMessages;
using Dalamud.Game.ClientState.Objects.Types;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;

namespace Brio.Entities;

public partial class EntityManager : MediatorSubscriberBase
{
    private readonly IServiceProvider _serviceProvider;

    public Entity? RootEntity => _worldEntity;
    private WorldEntity? _worldEntity;

    public Entity? DebugEntity => _debugEntity;
    private DebugEntity? _debugEntity;

    public Entity? TimelineEntity => _timelineEntity;
    private Vivacity.TimelineEntity? _timelineEntity;
    private bool _showTimelineEntity = true;

    public EntityManagerContainer EntityManagerContainer => _entityContainerEntity!;
    private EntityManagerContainer? _entityContainerEntity;

    public IReadOnlyList<EntityId> SelectedEntities => _selectedEntities;
    private readonly List<EntityId> _selectedEntities = [];

    public int SelectedEntitiesCount => _selectedEntities.Count;

    public EntityId? SelectedEntityById => _selectedEntities.Count > 0 ? _selectedEntities[0] : (EntityId?)null;
    public Entity? SelectedEntity
    {
        get
        {
            if(SelectedEntityById.HasValue)
            {
                if(TryGetEntity(SelectedEntityById.Value, out var entity))
                {
                    return entity;
                }
            }
            return null;
        }
    }

    public HashSet<TransformableEntity> TransformableEntities => _transformableEntities;

    private readonly HashSet<TransformableEntity> _transformableEntities = [];
    private readonly Dictionary<EntityId, Entity> _entityMap = [];

    private readonly ConfigurationService _configurationService;
    private readonly HistoryService _historyService;

    public EntityManager(IServiceProvider serviceProvider, Mediator mediator, ConfigurationService configurationService, HistoryService historyService) : base(mediator)
    {
        _serviceProvider = serviceProvider;
        _configurationService = configurationService;
        _historyService = historyService;

        mediator.Subscribe<GposeStateChangedMessage>(this, OnGPoseChanged);
    }

    private void OnGPoseChanged(GposeStateChangedMessage message)
    {
        try
        {
            // remove folders on Gpose close. 
            if(message.NewState == false)
            {
                var folders = _entityMap.Values.Where(e => e is FolderEntity).ToArray();
                for(int i = 0; i < folders.Length; i++)
                {
                    var entity = folders[i];
                    RemoveFolder(entity);
                }
            }
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "OnGPoseChanged");
        }
    }

    public void SetupDefaultEntities()
    {
        _worldEntity = ActivatorUtilities.CreateInstance<WorldEntity>(_serviceProvider);
        _entityMap[_worldEntity.Id] = _worldEntity;

        RefreshDebugEntity();
        RefreshTimelineEntity();

        // BillyDrop (the solid color backdrop) sits at the very top of the list.
        var billydropEntity = ActivatorUtilities.CreateInstance<BillydropEntity>(_serviceProvider);
        AttachEntity(billydropEntity, _worldEntity);

        // Particles (snow, petals, sparkles...) right under it.
        var particlesEntity = ActivatorUtilities.CreateInstance<ParticlesEntity>(_serviceProvider);
        AttachEntity(particlesEntity, _worldEntity);

        var environmentEntity = ActivatorUtilities.CreateInstance<EnvironmentContainerEntity>(_serviceProvider);
        AttachEntity(environmentEntity, _worldEntity);

        _entityContainerEntity = ActivatorUtilities.CreateInstance<EntityManagerContainer>(_serviceProvider);
        AttachEntity(_entityContainerEntity, _worldEntity);

        var defaultCameraEntity = ActivatorUtilities.CreateInstance<CameraEntity>(_serviceProvider, 0, CameraType.Default);
        defaultCameraEntity.VirtualCamera.SaveCameraState();
        AttachEntity(defaultCameraEntity, _entityContainerEntity);
    }

    public T CreateEntityOnEntityContainer<T>(params object[] args) where T : Entity
    {
        var entity = ActivatorUtilities.CreateInstance<T>(_serviceProvider, args);
        AttachEntity(entity, _entityContainerEntity);
        return entity;
    }

    public void RemoveEntityFromEntityContainer(Entity entity, bool dispose = false)
    {
        DetachEntity(entity, dispose);
    }

    public void AttachEntity(Entity entity, Entity? parent, bool autoDetach = false)
    {
        if(entity.Parent != null)
        {
            if(autoDetach)
            {
                DetachEntity(entity, false);
            }
            else
            {
                throw new InvalidOperationException("Entity is already attached to a parent.");
            }
        }

        parent ??= RootEntity;

        _entityMap[entity.Id] = entity;

        if(entity is TransformableEntity transformableEntity)
            _transformableEntities.Add(transformableEntity);

        parent?.AddChild(entity);
        entity.OnAttached();
    }

    public void DetachEntity(Entity entity, bool dispose)
    {
        entity.OnDetached();

        if(entity is TransformableEntity transformableEntity)
        {
            _transformableEntities.Remove(transformableEntity);
            _historyService.Forget(entity.Id);
        }

        _entityMap.Remove(entity.Id);
        entity.Parent?.RemoveChild(entity);
        ForgetSelectionLater(entity.Id);
        if(dispose)
        {
            foreach(var child in entity.Children.ToArray()) // detaching takes them off this list
                DetachEntity(child, true);

            entity.Dispose();
        }
    }

    // Something that's gone doesn't stay selected (it counted as one of "several selected").
    // A moment later, because an actor that's drawn again leaves and comes back under the same id.
    private void ForgetSelectionLater(EntityId id)
    {
        if(!_selectedEntities.Contains(id))
            return;

        global::Brio.Brio.Framework?.RunOnTick(() =>
        {
            if(!_entityMap.ContainsKey(id))
                _selectedEntities.Remove(id);
        }, delayTicks: 30);
    }

    public bool MoveEntity(Entity entity, Entity newParent)
    {
        if(entity == newParent || entity == RootEntity)
            return false;

        var ancestor = newParent;
        while(ancestor != null)
        {
            if(ancestor == entity)
                return false;
            ancestor = ancestor.Parent;
        }

        entity.Parent?.RemoveChild(entity);
        newParent.AddChild(entity);
        return true;
    }

    public void MoveEntities(IEnumerable<Entity> entities, Entity newParent)
    {
        foreach(var entity in entities.ToList())
            MoveEntity(entity, newParent);
    }

    public bool TryGetEntity(EntityId id, [MaybeNullWhen(false)] out Entity entity)
    {
        return _entityMap.TryGetValue(id, out entity);
    }

    public bool TryGetEntity<T>(EntityId id, [MaybeNullWhen(false)] out T entity) where T : Entity
    {
        if(TryGetEntity(id, out var e))
        {
            if(e is T t)
            {
                entity = t;
                return true;
            }
        }
        entity = null;
        return false;
    }

    public Entity? GetEntity(EntityId id)
    {
        _entityMap.TryGetValue(id, out var entity);
        return entity;
    }

    public T? GetEntity<T>(EntityId id) where T : Entity
    {
        _entityMap.TryGetValue(id, out var entity);

        if(entity is T t)
        {
            return t;
        }
        return null;
    }

    public bool EntityExists(EntityId id)
    {
        return _entityMap.ContainsKey(id);
    }

    public void SetSelectedEntity(EntityId? id)
    {
        if(id.HasValue == false)
            return;

        foreach(var eId in _selectedEntities.ToArray())
        {
            if(TryGetEntity(eId, out var ent))
            {
                ent.OnDeselected();
            }
        }

        _selectedEntities.Clear();
        _selectedEntities.Add(id.Value);

        SelectedEntity?.OnSelected();
    }

    public void SetSelectedEntity(IGameObject go)
    {
        SetSelectedEntity(new EntityId(go));
    }

    public void AddSelectedEntity(EntityId id)
    {
        if(_selectedEntities.Contains(id))
            return;

        if(TryGetEntity(id, out var ent))
        {
            _selectedEntities.Add(id);
            ent.OnSelected();
        }
    }

    public void RemoveSelectedEntity(EntityId id)
    {
        if(_selectedEntities.Contains(id))
        {
            if(TryGetEntity(id, out var ent))
                ent.OnDeselected();

            _selectedEntities.Remove(id);
        }
    }

    public void ClearSelectedEntities()
    {
        foreach(var eId in _selectedEntities.ToArray())
        {
            if(TryGetEntity(eId, out var ent))
                ent.OnDeselected();
        }
        _selectedEntities.Clear();
    }

    public void SelectAllSelectable()
    {
        ClearSelectedEntities();

        foreach(var entity in _entityMap.Values)
        {
            if(entity.Flags.HasFlag(EntityFlags.AllowMultiSelect) && entity.Flags.HasFlag(EntityFlags.DisableSelection) == false)
                AddSelectedEntity(entity.Id);
        }
    }

    // What's still in it goes back to the list, or it would be gone from there for good (the default camera, for one).
    private void RemoveFolder(Entity folder)
    {
        if(((Entity?)_entityContainerEntity ?? _worldEntity) is { } list)
            foreach(var child in folder.Children.ToArray())
                MoveEntity(child, list);
        DetachEntity(folder, false);
        folder.Dispose();
    }

    public void DestroyAllFolders()
    {
        var folders = _entityMap.Values.Where(e => e is FolderEntity).ToArray();
        for(int i = 0; i < folders.Length; i++)
        {
            var entity = folders[i];
            Brio.Log.Debug($"Removing folder entity {entity.FriendlyName} ({entity.Id})");
            RemoveFolder(entity);
        }
    }

    public bool SelectedHasCapability<T>(bool considerChildren = false, bool considerParents = true) where T : Capability
    {
        return TryGetCapabilitiesFromSelectedEntities<T>(out _, considerChildren, considerParents);
    }

    public List<(EntityId id, ITransformable target, Transform snapshot)> GetAllSelectedTransformables()
    {
        var result = new List<(EntityId, ITransformable, Transform)>();
        foreach(var id in _selectedEntities)
        {
            if(!TryGetEntity(id, out var entity))
                continue;

            if(entity is ITransformable transformable)
                result.Add((id, transformable, transformable.Transform));
        }
        return result;
    }

    public bool CanUndoSelected => AnySelected(_historyService.CanUndo);
    public bool CanRedoSelected => AnySelected(_historyService.CanRedo);

    // Asked several times a frame, so without reading where everything stands.
    private bool AnySelected(Func<EntityId, bool> what)
    {
        foreach(var id in _selectedEntities)
            if(TryGetEntity(id, out var entity) && entity is ITransformable && what(id))
                return true;
        return false;
    }

    public void UndoSelected()
    {
        foreach(var (id, _, _) in GetAllSelectedTransformables())
            if(_historyService.CanUndo(id))
                _historyService.Undo(id);
    }

    public void RedoSelected()
    {
        foreach(var (id, _, _) in GetAllSelectedTransformables())
            if(_historyService.CanRedo(id))
                _historyService.Redo(id);
    }

    // The compare eye, for everything that's selected.
    public bool CanCompareSelected => AnySelected(_historyService.CanCompare);
    public bool IsShowingBeforeSelected => AnySelected(_historyService.IsShowingBefore);

    public void CompareSelected()
    {
        bool show = !IsShowingBeforeSelected;
        foreach(var (id, _, _) in GetAllSelectedTransformables())
            if(_historyService.IsShowingBefore(id) != show)
                _historyService.ToggleBefore(id);
    }

    public void CompareSelectedFromHere()
    {
        foreach(var (id, _, _) in GetAllSelectedTransformables())
            _historyService.CompareFromHere(id);
    }

    public IEnumerable<TransformableEntity> TryGetAllTransformableActors()
    {
        foreach(var entity in _entityMap.Values)
        {
            if(entity is TransformableEntity transformableEntity)
                yield return transformableEntity;
        }
    }

    /// <summary>Everyone in your scene. BillyBrio: without the people Clear Scene took away; they're only hidden, but no longer part of it.</summary>
    public IEnumerable<ActorEntity> TryGetAllActors() => TryGetAllActors(false);
    public IEnumerable<ActorEntity> TryGetAllActors(bool clearedToo)
    {
        foreach(var entity in _entityMap.Values)
        {
            if(entity is ActorEntity actor && (clearedToo || !IsClearedAway(actor)))
            {
                yield return actor;
            }
        }
    }

    /// <summary>They, or whoever they belong to (a mount, a minion), were taken away by Clear Scene.</summary>
    public static bool IsClearedAway(Entity entity)
    {
        for(var e = entity; e is not null; e = e.Parent)
            if(e is ActorEntity actor && Game.Actor.OverworldHideService.IsClearedActor(actor.GameObject))
                return true;
        return false;
    }

    public IEnumerable<LightEntity> TryGetAllLights()
    {
        foreach(var entity in _entityMap.Values)
        {
            if(entity is LightEntity light)
            {
                yield return light;
            }
        }
    }

    public IEnumerable<CameraEntity> TryGetAllCameras()
    {
        foreach(var entity in _entityMap.Values)
        {
            if(entity is CameraEntity camera)
            {
                yield return camera;
            }
        }
    }

    public IEnumerable<IGameObject> TryGetAllActorsAsGameObject()
    {
        foreach(var entity in _entityMap.Values)
        {
            if(entity is ActorEntity actor)
            {
                yield return actor.GameObject;
            }
        }
    }

    public bool TryGetCapabilityFromSelectedEntity<T>([MaybeNullWhen(false)] out T capability, bool considerChildren = false, bool considerParents = true) where T : Capability
    {
        capability = null;
        return SelectedEntity is { IsAttached: true } selected && selected.TryGetCapability(out capability, considerChildren, considerParents);
    }

    public bool TryGetCapabilitiesFromSelectedEntity<T>([MaybeNullWhen(false)] out IEnumerable<T> capabilities, bool considerChildren = false, bool considerParents = true) where T : Capability
    {
        capabilities = null;

        var selected = SelectedEntity;
        if(selected != null)
        {
            if(!selected.IsAttached)
                return false;

            if(selected.TryGetCapabilities<T>(out capabilities, considerChildren, considerParents))
            {
                return true;
            }
        }

        return false;
    }

    public bool TryGetCapabilitiesFromSelectedEntities<T>([MaybeNullWhen(false)] out IEnumerable<T> capabilities, bool considerChildren = false, bool considerParents = true) where T : Capability
    {
        var results = new List<T>();
        capabilities = results;

        foreach(var id in _selectedEntities)
        {
            if(!TryGetEntity(id, out var entity))
                continue;

            if(!entity.IsAttached)
                continue;

            if(entity.TryGetCapabilities<T>(out var caps, considerChildren, considerParents))
                results.AddRange(caps);
        }

        return results.Count != 0;
    }

    private void RefreshDebugEntity()
    {
        if(_configurationService.IsDebug)
        {
            _debugEntity = ActivatorUtilities.CreateInstance<DebugEntity>(_serviceProvider);
            _debugEntity.OnAttached();

            _entityMap[Debug.DebugEntity.FixedId] = _debugEntity;
        }
        else
        {
            if(TryGetEntity(Debug.DebugEntity.FixedId, out var entity))
            {
                _entityMap.Remove(Debug.DebugEntity.FixedId);
                _debugEntity = null;
            }
        }
    }

    private void RefreshTimelineEntity()
    {
        if(_showTimelineEntity)
        {
            _timelineEntity = ActivatorUtilities.CreateInstance<Vivacity.TimelineEntity>(_serviceProvider);
            _timelineEntity.OnAttached();

            _entityMap[Vivacity.TimelineEntity.FixedId] = _timelineEntity;
        }
        else
        {
            if(TryGetEntity(Vivacity.TimelineEntity.FixedId, out var entity))
            {
                _entityMap.Remove(Vivacity.TimelineEntity.FixedId);
                _timelineEntity = null;
            }
        }
    }

    public void ToggleTimelineEntityVisibility()
    {
        _showTimelineEntity = !_showTimelineEntity;
        RefreshTimelineEntity();
    }

    public override void Dispose()
    {
        base.Dispose();

        foreach(var entity in _entityMap.Values)
            entity.Dispose();
    }
}

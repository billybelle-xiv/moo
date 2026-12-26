using Brio.Capabilities.Actor;
using Brio.Capabilities.Folder;
using Brio.Capabilities.World;
using Brio.Capabilities.WorldObjects;
using Brio.Config;
using Brio.Core;
using Brio.Capabilities.Posing;
using Brio.Entities;
using Brio.Entities.Actor;
using Brio.Game.Camera;
using Brio.Entities.Core;
using Brio.Game.Core;
using Brio.Game.GPose;
using Brio.Game.WorldObjects;
using Brio.UI.Controls.Stateless;
using Brio.UI.Widgets.Core;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Brio.Capabilities.Core;

public class EntitManagerCapability : Capability
{
    private readonly EntityManager _entityManager;
    private readonly GPoseService _gPoseService;
    private readonly ObjectMonitorService _objectMonitorService;
    private readonly WorldObjectService _worldObjectService;

    public bool CanControlCharacters => _gPoseService.IsGPosing;

    private Transform? _trackingTransform;
    private Vector3? _trackingEuler;

    public EntitManagerCapability(Entity parent, EntityManager entityManager, GPoseService gPoseService, ObjectMonitorService objectMonitorService, WorldObjectService worldObjectService) : base(parent)
    {
        _entityManager = entityManager;
        _gPoseService = gPoseService;
        _objectMonitorService = objectMonitorService;
        _worldObjectService = worldObjectService;

        Widget = new EntityManagerWidget(this);
    }

    public bool HasFolders
        => Entity.Children.OfType<FolderEntity>().Any();
    public bool HasWorldObjects
        => _worldObjectService.SpawnedCount > 0;

    public void DestroyAllWorldObjects()
        => _worldObjectService.DestroyAll();

    public void ReturnAllFolderChildren()
    {
        var folders = new List<FolderEntity>(Entity.Children.OfType<FolderEntity>());

        foreach(var folder in folders)
        {
            if(folder.TryGetCapability<FolderCapability>(out var cap))
                cap.DeleteFolderReturnChildren();
        }
    }
    public void DestroyAllFolderChildren()
    {
        var folders = new List<FolderEntity>(Entity.Children.OfType<FolderEntity>());

        foreach(var folder in folders)
        {
            if(folder.TryGetCapability<FolderCapability>(out var cap))
                cap.DeleteFolderDestroyChildren();
        }
    }

    public void CloneSelected()
    {
        foreach(var id in _entityManager.SelectedEntities.ToList())
        {
            if(!_entityManager.TryGetEntity(id, out var entity))
                continue;

            if(entity.TryGetCapability<ActorLifetimeCapability>(out var actor) && actor.CanClone)
                actor.Clone(false);
            else if(entity.TryGetCapability<LightLifetimeCapability>(out var light) && light.CanClone)
                light.Clone();
            else if(entity.TryGetCapability<WorldObjectLifetimeCapability>(out var worldObj) && worldObj.CanClone)
                worldObj.Clone();
        }
    }
    public void DestroyAllSelected()
    {
        foreach(var id in _entityManager.SelectedEntities.ToList())
        {
            if(!_entityManager.TryGetEntity(id, out var entity))
                continue;

            if(entity.TryGetCapability<ActorLifetimeCapability>(out var actor) && actor.CanDestroy)
                actor.Destroy();
            else if(entity.TryGetCapability<LightLifetimeCapability>(out var light) && light.CanDestroy)
                light.Destroy();
            else if(entity.TryGetCapability<WorldObjectLifetimeCapability>(out var worldObj) && worldObj.CanDestroy)
                worldObj.Destroy();
        }
    }

    public void SelectAllInHierarchy()
    {
        _entityManager.SelectAllSelectable();
    }
    public void MoveSelectedToFolder(FolderEntity folder)
    {
        var entities = _entityManager.SelectedEntities
            .Select(id => _entityManager.TryGetEntity(id, out var entity) ? entity : null)
            .Where(entity => entity is not null && entity != folder)
            .Cast<Entity>().ToList();

        _entityManager.MoveEntities(entities, folder);
    }
    public void MoveSelectedToNewFolder()
    {
        var folder = _entityManager.CreateEntityOnEntityContainer<FolderEntity>("Folder");

        MoveSelectedToFolder(folder);
    }

    //

    // ---------- Swap places and line up ----------

    private List<ActorEntity> SelectedActors()
        => [.. _entityManager.SelectedEntities.Select(id => _entityManager.TryGetEntity(id, out var entity) ? entity : null)
            .OfType<ActorEntity>().Where(actor => actor.Transformable is not null && !actor.IsTransformFrozen)];

    private static float s_spacing = 0.8f;
    private static bool s_turn = true;
    private int _shape = -1;           // the last one you picked, so the spacing slider keeps working on it
    private List<ActorEntity> _linedUp = [];
    private Vector3 _middle;

    public void DrawPlaces()
    {
        var actors = SelectedActors();
        if(actors.Count < 2)
            return;
        ImBrio.VerticalPadding(5);
        ImBrio.SeparatorText("Places");

        using(ImRaii.Disabled(actors.Count != 2))
            if(ImBrio.Button("Swap places###places_swap", FontAwesomeIcon.ExchangeAlt, new Vector2(130 * ImGuiHelpers.GlobalScale, 0)))
                SwapPlaces(actors[0], actors[1]);
        ImBrio.AttachToolTip(actors.Count == 2 ? "The two of them trade spots, and which way they face. Poses stay as they are." : "Select exactly two characters to swap them.");

        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("Line up");
        string[] shapes = ["Row", "Circle", "V"];
        for(int i = 0; i < shapes.Length; i++)
        {
            ImGui.SameLine();
            if(ImGui.Button($"{shapes[i]}###places_{i}"))
            {
                _shape = i;
                _linedUp = actors;
                _middle = actors.Aggregate(Vector3.Zero, (sum, actor) => sum + actor.Transform.Position) / actors.Count;
                LineUp();
                SnapshotLinedUp();
            }
            ImBrio.AttachToolTip(i switch
            {
                0 => "Side by side, across your picture.",
                1 => "Around the middle of the group.",
                _ => "The middle one in front, the others stepping back on both sides.",
            } + " Everyone keeps their own height and pose.\nCtrl+Z puts them back.");
        }

        ImGui.SetNextItemWidth(-1);
        bool again = ImBrio.FillSlider("###places_spacing", ref s_spacing, 0.2f, 4f, "%.2f m apart", ImGuiSliderFlags.AlwaysClamp);
        bool done = ImGui.IsItemDeactivatedAfterEdit();
        if(ImBrio.Checkbox("Turn them too###places_turn", ref s_turn))
            again = done = true;
        ImBrio.AttachToolTip("Row and V: everyone looks toward the camera. Circle: everyone looks at the middle.\nOff: they keep facing the way they do.");

        // The slider works on the last shape, as long as it's still the same people.
        if(_shape < 0 || _linedUp.Count != actors.Count || !_linedUp.All(actors.Contains))
            return;
        if(again)
            LineUp();
        if(done)
            SnapshotLinedUp();
    }

    private void SnapshotLinedUp()
    {
        foreach(var actor in _linedUp)
            if(actor.TryGetCapability<PosingCapability>(out var posing))
                posing.RememberForUndo();
    }

    private static void Put(ActorEntity actor, Vector3 position, Quaternion rotation)
    {
        var transform = actor.Transform;
        transform.Position = position;
        transform.Rotation = rotation;
        actor.Transform = transform;
    }

    private static void SwapPlaces(ActorEntity a, ActorEntity b)
    {
        var (first, second) = (a.Transform, b.Transform);
        Put(a, second.Position, second.Rotation);
        Put(b, first.Position, first.Rotation);
        foreach(var actor in new[] { a, b })
            if(actor.TryGetCapability<PosingCapability>(out var posing))
                posing.RememberForUndo();
    }

    private void LineUp()
    {
        int count = _linedUp.Count;
        // Toward the camera, along the floor.
        var front = (VirtualCameraManager.Instance?.CurrentCamera?.ViewPosition ?? (_middle + Vector3.UnitZ)) - _middle;
        front.Y = 0f;
        front = front.LengthSquared() < 0.0001f ? Vector3.UnitZ : Vector3.Normalize(front);
        var side = new Vector3(front.Z, 0f, -front.X);

        Vector3 From(ActorEntity actor) => actor.Transform.Position - _middle;
        float Around(ActorEntity actor) => System.MathF.Atan2(Vector3.Dot(From(actor), side), Vector3.Dot(From(actor), front));

        // Everyone goes to the spot nearest to where they already are, in the same order.
        var order = _shape == 1 ? _linedUp.OrderBy(Around).ToList() : [.. _linedUp.OrderBy(actor => Vector3.Dot(From(actor), side))];
        _linedUp = order;
        float radius = s_spacing / (2f * System.MathF.Sin(System.MathF.PI / count));
        for(int i = 0; i < count; i++)
        {
            float place = i - ((count - 1) * 0.5f);
            Vector3 offset, look = front;
            if(_shape == 1)
            {
                float angle = (i + 0.5f - (count * 0.5f)) / count * System.MathF.Tau;
                offset = ((side * System.MathF.Sin(angle)) + (front * System.MathF.Cos(angle))) * radius;
                look = -offset;
            }
            else
            {
                offset = side * place * s_spacing;
                if(_shape == 2)
                    offset -= front * System.MathF.Abs(place) * s_spacing * 0.8f;
            }
            var now = order[i].Transform;
            var rotation = s_turn ? Quaternion.CreateFromAxisAngle(Vector3.UnitY, System.MathF.Atan2(look.X, look.Z)) : now.Rotation;
            Put(order[i], new Vector3(_middle.X + offset.X, now.Position.Y, _middle.Z + offset.Z), rotation);
        }
    }

    public void DrawMultiTransform()
    {
        var allTransformables = _entityManager.GetAllSelectedTransformables();
        if(allTransformables.Count == 0)
            return;

        var centroid = TransformHelper.GetCentroidForGivenTransforms(allTransformables.Select(x => x.target.Transform));

        var offset = ConfigurationService.Instance.Configuration.Interface.DefaultTransformMovementSpeed;
        var primaryTransform = _trackingTransform ?? allTransformables.First().target.Transform;
        var beforeMods = primaryTransform;
        var realEuler = _trackingEuler ?? primaryTransform.Rotation.ToEuler();

        var swapRotationXandY = ConfigurationService.Instance.Configuration.Posing.SwapRotationXandY;
        var displayEuler = swapRotationXandY ? realEuler.SwapXY() : realEuler;

        bool didChange = false;
        bool anyActive = false;

        (var pdidChange, var panyActive) = ImBrio.DragFloat3($"###_transformPosition_1", ref primaryTransform.Position, offset, FontAwesomeIcon.ArrowsUpDownLeftRight, "Position (Group)");
        ImBrio.VerticalPadding(2);
        (var rdidChange, var ranyActive) = ImBrio.DragFloat3($"###_transformRotation_1", ref displayEuler, offset * 100, FontAwesomeIcon.ArrowsSpin, "Rotation (Pivot)");
        ImBrio.VerticalPadding(2);
        (var sdidChange, var sanyActive) = ImBrio.DragFloat3($"###_transformScale_1", ref primaryTransform.Scale, offset, FontAwesomeIcon.ExpandAlt, "Scale (Group)");
        ImBrio.VerticalPadding(2);

        didChange |= pdidChange || rdidChange || sdidChange;
        anyActive |= panyActive || ranyActive || sanyActive;

        realEuler = swapRotationXandY ? displayEuler.SwapXY() : displayEuler;
        primaryTransform.Rotation = realEuler.ToQuaternion();

        if(didChange)
        {
            var delta = primaryTransform.CalculateDiff(beforeMods);

            TransformHelper.ApplyDeltaToMultiple(allTransformables, delta, centroid, rdidChange);
        }

        if(anyActive)
        {
            _trackingTransform = primaryTransform;
            _trackingEuler = realEuler;
        }
        else
        {
            if(_trackingEuler.HasValue || _trackingTransform.HasValue || didChange)
            {
                TransformHelper.SnapshotAll(allTransformables.Select(x => x.target));
            }

            _trackingTransform = null;
            _trackingEuler = null;
        }
    }
}

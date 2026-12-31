using Brio.Entities;
using Brio.Entities.Core;
using Brio.Game.GPose;
using Brio.Input;
using Brio.UI.Controls.Stateless;
using Brio.UI.Theming;
using Brio.UI.Widgets.Core;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Brio.UI.Entitites;

public class EntityHierarchyView(EntityManager entityManager, GPoseService gPoseService)
{
    private const float OffsetWidth = 18f;
    private static float ButtonWidth => ImGui.GetWindowContentRegionMax().X;

    private readonly List<(Entity entity, float offset, bool disabled)> _visibleItems = [];
    private readonly HashSet<EntityId> _collapsedFolders = [];

    private EntityId? _draggedEntityId;
    private EntityId? _lastSelectedId;

    /// <summary>Only shows what has this in its name (folders are looked into, open or not).</summary>
    public string Search = "";

    public void Draw(Entity root, Entity? debug, Entity? timeline)
    {
        if(root.IsVisible is false)
            return;

        var selectedEntityId = entityManager.SelectedEntityById;

        if(_lastSelectedId != null && selectedEntityId != null && !_lastSelectedId.Equals(selectedEntityId))
        {
            // The change must have come from outside of this control
            _lastSelectedId = selectedEntityId;
        }

        if(ImGui.IsWindowHovered())
        {
            if(InputManagerService.ActionKeysPressed(InputAction.Interface_SelectAllActors))
            {
                entityManager.ClearSelectedEntities();
                foreach(var e in entityManager.TryGetAllActors())
                {
                    if(global::Brio.Game.Actor.OverworldHideService.IsClearedActor(e.GameObject))
                        continue; // not in the list, so not selected either
                    entityManager.AddSelectedEntity(e.Id);
                }
            }
        }

        using(ImRaii.PushId($"entity_hierarchy_{root.Id}"))
        {
            BuildVisibleEtities(root, debug, timeline);
            if(_visibleItems.Count == 0 && Search.Length > 0)
                ImGui.TextDisabled("Nothing with that name.");

            var entityHeight = 24 * ImGuiHelpers.GlobalScale;

            unsafe
            {
                var clipper = new ImGuiListClipperPtr(ImGuiNative.ImGuiListClipper());
                clipper.Begin(_visibleItems.Count, entityHeight + ImGui.GetStyle().ItemSpacing.Y);
                while(clipper.Step())
                {
                    for(int i = clipper.DisplayStart; i < clipper.DisplayEnd; i++)
                    {
                        var (entity, offset, disabled) = _visibleItems[i];

                        try
                        {
                            using(ImRaii.Disabled(disabled))
                            {
                                if(entity.Flags.HasFlag(EntityFlags.IsFolder))
                                {
                                    DrawFolder(entity, selectedEntityId);
                                    continue;
                                }

                                DrawEntity(entity, selectedEntityId, offset);

                            }
                        }
                        catch(Exception ex)
                        {
                            Brio.Log.Error($"Error drawing entity {(global::Brio.Services.ProblemReport.Who(entity.FriendlyName))} ({entity.Id}): {ex}");
                        }
                    }
                }
                clipper.End();
                clipper.Destroy();
            }
        }
    }

    private void BuildVisibleEtities(Entity root, Entity? debug, Entity? timeline)
    {
        _visibleItems.Clear();
        var search = Search.Trim();

        if(debug is not null)
            AppendRow(debug, 0, false);

        if(timeline is not null)
            AppendRow(timeline, 0, false);

        AppendRow(root, 0, false, recurseChildren: false);

        foreach(var child in root.Children)
        {
            var disabled = gPoseService.IsGPosing == false && child.Flags.HasFlag(EntityFlags.AllowOutsideGpose) == false;
            AppendRow(child, 0, disabled);
        }

        void AppendRow(Entity entity, float offset, bool disabled, bool recurseChildren = true)
        {
            // Other plugins' actors that Clear scene hid: off the list.
            if(entity is global::Brio.Entities.Actor.ActorEntity clearedActor && global::Brio.Game.Actor.OverworldHideService.IsClearedActor(clearedActor.GameObject))
                return;

            var draw = entity.Flags.HasFlag(EntityFlags.DisableDraw) == false;

            if(search.Length > 0)
            {
                if(draw && entity.FriendlyName.Contains(search, StringComparison.OrdinalIgnoreCase))
                    _visibleItems.Add((entity, 0, disabled));
                if(recurseChildren && !entity.Flags.HasFlag(EntityFlags.DisableChildren))
                    foreach(var child in entity.Children)
                        AppendRow(child, 0, disabled);
                return;
            }

            if(draw)
            {
                _visibleItems.Add((entity, offset, disabled));

                if(entity is FolderEntity { StartCollapsed: true } fresh)
                {
                    fresh.StartCollapsed = false;
                    _collapsedFolders.Add(entity.Id);
                }

                if(entity.Flags.HasFlag(EntityFlags.IsFolder) && _collapsedFolders.Contains(entity.Id))
                    return;
            }

            if(recurseChildren == false || entity.Flags.HasFlag(EntityFlags.DisableChildren))
                return;

            var childOffset = draw == false ? offset : offset == 0 ? 8 : offset + OffsetWidth;

            foreach(var child in entity.Children)
                AppendRow(child, childOffset, disabled);
        }
    }

    private void DrawEntity(Entity entity, EntityId? selectedEntityId, float lastOffset)
    {
        bool isSelected = false;
        bool hasOffset = false;
        bool isMutiSelected = false;

        if(lastOffset > 0)
            hasOffset = true;
        if(selectedEntityId != null && entity.Id.Equals(selectedEntityId))
            isSelected = true;

        var currentSelected = entityManager.SelectedEntity;
        var currentSupportsMultiSelect = currentSelected?.Flags.HasFlag(EntityFlags.AllowMultiSelect) ?? false;

        var entityAllowsMultiSelect = entity.Flags.HasFlag(EntityFlags.AllowMultiSelect);

        if(entityManager.SelectedEntities.Contains(entity.Id) && entityAllowsMultiSelect)
            isMutiSelected = true;

        var highlighted = isSelected || isMutiSelected;
        var rowStart = ImGui.GetCursorScreenPos();

        using(ImRaii.PushColor(ImGuiCol.Button, 0))
        using(ImRaii.PushColor(ImGuiCol.ButtonHovered, 0))
        using(ImRaii.PushColor(ImGuiCol.ButtonActive, 0))
        {
            var invsButtonPos = ImGui.GetCursorPos();
            float width = ButtonWidth;

            if(ButtonsOf(entity) is > 0 and var buttons)
                width -= (33 * ImGuiHelpers.GlobalScale * buttons);
            else
                width -= 5;

            if(ImGui.Button($"###{entity.Id}_invs_button", new(width, 24 * ImGuiHelpers.GlobalScale)))
            {
                if(ImGui.GetIO().KeyShift && SelectRange(entity))
                {
                    // done: everything from the last one you clicked to this one
                }
                else if(InputManagerService.ActionKeysPressed(InputAction.Brio_Ctrl) && entityAllowsMultiSelect)
                {
                    _rangeStart = entity.Id;
                    var diableSelection = entity.Flags.HasFlag(EntityFlags.DisableSelection);

                    if(!currentSupportsMultiSelect && currentSelected != null)
                    {
                        if(diableSelection is false)
                            Select(entity);
                    }
                    else if(diableSelection is false)
                    {
                        if(entityManager.SelectedEntities.Contains(entity.Id))
                            entityManager.RemoveSelectedEntity(entity.Id);
                        else
                            entityManager.AddSelectedEntity(entity.Id);
                    }
                }
                else
                {
                    Select(entity);
                }
            }

            DrawRowBackground(rowStart, highlighted, ImGui.IsItemHovered(), dots: entity is global::Brio.Entities.World.ParticlesEntity);
            if(IsSpotlit(entity, isSelected))
                Spotlight.Outline(rowStart, rowStart + new Vector2(ImGui.GetWindowContentRegionMax().X - ImGui.GetWindowContentRegionMin().X, 24 * ImGuiHelpers.GlobalScale));

            if(ImGui.IsItemHovered())
            {
                if(entity.Flags.HasFlag(EntityFlags.AllowDoubleClick) && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
                {
                    entity.OnDoubleClick();
                }
            }
            if(ImGui.IsItemClicked(ImGuiMouseButton.Right))
            {
                ImGui.OpenPopup($"context_popup{entity.Id}");
            }

            if(CanDrag(entity) && ImGui.BeginDragDropSource())
            {
                _draggedEntityId = entity.Id;
                unsafe
                {
                    ImGui.SetDragDropPayload("BRIO_ENTITY", [134]);
                }

                using(ImRaii.PushFont(UiBuilder.IconFont))
                    ImGui.Text(entity.Icon.ToIconString());

                ImGui.SameLine();
                ImGui.Text(entity.FriendlyName);
                ImGui.EndDragDropSource();
            }

            if(entity == entityManager.EntityManagerContainer)
            {
                if(ImGui.BeginDragDropTarget())
                {
                    unsafe
                    {
                        var released = ImGui.IsMouseReleased(ImGuiMouseButton.Left);
                        var payload = ImGui.AcceptDragDropPayload("BRIO_ENTITY");

                        if(payload.IsNull == false && _draggedEntityId.HasValue && released &&
                            entityManager.TryGetEntity(_draggedEntityId.Value, out var draggedEntity))
                        {
                            MoveDraggedSelectionTo(draggedEntity, entity);
                            _draggedEntityId = null;
                        }
                    }
                    ImGui.EndDragDropTarget();
                }
            }

            ImGui.SetCursorPos(invsButtonPos);
        }

        if(hasOffset)
        {
            var curPos = ImGui.GetCursorPos();

            ImGui.SetCursorPos(new Vector2(curPos.X + lastOffset, curPos.Y));
        }

        using(ImRaii.PushColor(ImGuiCol.Button, 0)) // only keeps the spacing; the row draws its own marker
        {
            using(ImRaii.Disabled(true))
            {
                ImGui.Button($"###tab_{entity.Id}", new Vector2(8 * ImGuiHelpers.GlobalScale, 24 * ImGuiHelpers.GlobalScale));
            }
        }

        DrawNode(entity, highlighted);
        DrawFlyButton(entity);

        if(entity.Flags.HasFlag(EntityFlags.HasContextButton))
        {
            ImGui.SameLine();

            entity.DrawContextButton();
        }

        using(var popup = ImRaii.Popup($"context_popup{entity.Id}"))
        {
            if(popup.Success)
            {
                DrawColorTags(entity);
                foreach(var v in entity.Capabilities)
                {
                    if(v.Widget is not null && v.Widget.Flags.HasFlag(WidgetFlags.DrawPopup))
                    {
                        v.Widget.DrawPopup();
                    }
                }
            }
        }
    }

    private void DrawFolder(Entity entity, EntityId? selectedEntityId)
    {
        bool isFolderCollapsed = _collapsedFolders.Contains(entity.Id);

        var arrow = isFolderCollapsed
            ? FontAwesomeIcon.CaretRight.ToIconString()
            : FontAwesomeIcon.CaretDown.ToIconString();

        var startPos = ImGui.GetCursorPos();
        float rowHeight = 24 * ImGuiHelpers.GlobalScale;

        var rowStart = ImGui.GetCursorScreenPos();

        using(ImRaii.PushColor(ImGuiCol.ButtonActive, 0))
        using(ImRaii.PushColor(ImGuiCol.ButtonHovered, 0))
        using(ImRaii.PushColor(ImGuiCol.Button, 0))
        {
            float folderBtnWidth = ButtonsOf(entity) >= 1
                ? ButtonWidth - (33 * ImGuiHelpers.GlobalScale * ButtonsOf(entity))
                : ButtonWidth - 5;
            if(ImGui.Button($"###{entity.Id}_invs_button", new(folderBtnWidth, rowHeight)))
            {
            }
            DrawRowBackground(rowStart, false, ImGui.IsItemHovered());
        }

        if(ImGui.IsItemHovered())
        {
            if(entity.Flags.HasFlag(EntityFlags.AllowDoubleClick) && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
            {
                entity.OnDoubleClick();
            }
        }
        if(ImGui.IsItemClicked(ImGuiMouseButton.Left))
        {
            if(isFolderCollapsed)
                _collapsedFolders.Remove(entity.Id);
            else
                _collapsedFolders.Add(entity.Id);
        }
        if(ImGui.IsItemClicked(ImGuiMouseButton.Right))
        {
            ImGui.OpenPopup($"context_popup{entity.Id}");
        }

        if(entity is FolderEntity folderEntity && folderEntity.IsEditable)
        {
            if(ImGui.BeginDragDropTarget())
            {
                unsafe
                {
                    var released = ImGui.IsMouseReleased(ImGuiMouseButton.Left);
                    var payload = ImGui.AcceptDragDropPayload("BRIO_ENTITY");

                    if(payload.IsNull == false && _draggedEntityId.HasValue && released &&
                        entityManager.TryGetEntity(_draggedEntityId.Value, out var draggedEntity))
                    {
                        MoveDraggedSelectionTo(draggedEntity, entity);
                        _collapsedFolders.Remove(entity.Id); // Auto-expand on drop
                        _draggedEntityId = null;
                    }
                }
                ImGui.EndDragDropTarget();
            }
        }

        ImGui.SetCursorPos(startPos);

        using(ImRaii.PushColor(ImGuiCol.Button, 0))
        using(ImRaii.PushFont(UiBuilder.IconFont))
            ImGui.Button($"{arrow}###{entity.Id}_folder_toggle", new Vector2(24 * ImGuiHelpers.GlobalScale, rowHeight));

        DrawNode(entity);
        DrawFlyButton(entity);

        if(entity.Flags.HasFlag(EntityFlags.HasContextButton))
        {
            ImGui.SameLine();
            entity.DrawContextButton();
        }

        using(var popup = ImRaii.Popup($"context_popup{entity.Id}"))
        {
            if(popup.Success)
            {
                DrawColorTags(entity);
                foreach(var v in entity.Capabilities)
                {
                    if(v.Widget is not null && v.Widget.Flags.HasFlag(WidgetFlags.DrawPopup))
                    {
                        v.Widget.DrawPopup();
                    }
                }
            }
        }
    }

    // ---------- Color dots ----------
    private static readonly Vector4[] TagColors =
    [
        new(0.96f, 0.36f, 0.42f, 1f), new(1f, 0.62f, 0.26f, 1f), new(0.98f, 0.83f, 0.30f, 1f), new(0.45f, 0.80f, 0.46f, 1f),
        new(0.33f, 0.72f, 0.96f, 1f), new(0.66f, 0.52f, 0.98f, 1f), new(1f, 0.56f, 0.78f, 1f),
    ];

    private static bool CanTag(Entity entity) => entity is FolderEntity or global::Brio.Entities.Actor.ActorEntity or global::Brio.Entities.World.LightEntity
        or global::Brio.Entities.Camera.CameraEntity or global::Brio.Entities.WorldObjects.WorldObjectEntity;

    // The top of the right-click menu: pick a color, for everything that's selected with it.
    private void DrawColorTags(Entity entity)
    {
        if(!CanTag(entity))
            return;
        float size = ImGui.GetTextLineHeight();
        for(int i = 0; i <= TagColors.Length; i++)
        {
            if(i > 0)
                ImGui.SameLine();
            var at = ImGui.GetCursorScreenPos();
            bool picked = ImGui.InvisibleButton($"###tag_{i}", new Vector2(size));
            bool hovered = ImGui.IsItemHovered();
            var center = at + new Vector2(size * 0.5f);
            var dl = ImGui.GetWindowDrawList();
            if(i == 0)
                dl.AddCircle(center, size * 0.32f, ImGui.GetColorU32(ImGuiCol.TextDisabled), 20, 1.5f);
            else
                dl.AddCircleFilled(center, size * 0.36f, ImGui.GetColorU32(TagColors[i - 1]), 20);
            if(hovered || (i > 0 && entity.ColorTag == i))
                dl.AddCircle(center, size * 0.47f, ImGui.GetColorU32(ImGuiCol.Text), 24, 1.5f);
            if(hovered)
                ImGui.SetTooltip(i == 0 ? "No color" : "Mark it with this color");
            if(!picked)
                continue;
            if(entityManager.SelectedEntities.Contains(entity.Id))
                foreach(var id in entityManager.SelectedEntities)
                    if(entityManager.TryGetEntity(id, out var other) && CanTag(other))
                        other.ColorTag = i;
            entity.ColorTag = i;
            ImGui.CloseCurrentPopup();
        }
        ImGui.Separator();
    }

    // BillyDrop, PixieDot and the environment have their own place at the top. In a folder they'd be gone together with it.
    private static bool CanDrag(Entity entity) => entity is global::Brio.Core.TransformableEntity or global::Brio.Entities.Camera.CameraEntity;

    private void MoveDraggedSelectionTo(Entity draggedEntity, Entity newParent)
    {
        var isMultiDrag = entityManager.SelectedEntities.Contains(draggedEntity.Id) && entityManager.SelectedEntities.Count > 1;

        if(isMultiDrag)
        {
            var selected = new List<Entity>();
            foreach(var id in entityManager.SelectedEntities)
                if(entityManager.TryGetEntity(id, out var selectedEntity))
                    selected.Add(selectedEntity);

            entityManager.MoveEntities(selected, newParent);
        }
        else
        {
            entityManager.MoveEntity(draggedEntity, newParent);
        }
    }

    // The guide's Show me buttons.
    private static bool IsSpotlit(Entity entity, bool selected) => entity switch
    {
        global::Brio.Entities.World.BillydropEntity => Spotlight.Is("drop"),
        global::Brio.Entities.World.ParticlesEntity => Spotlight.Is("particles"),
        EntityManagerContainer => Spotlight.Is("lights") || Spotlight.Is("bloom") || Spotlight.Is("filter"),
        global::Brio.Entities.Camera.CameraEntity => selected && Spotlight.Is("camera"),
        global::Brio.Entities.Actor.ActorEntity => selected && Spotlight.Is("pose"),
        _ => false,
    };

    // The rounded bar behind a row: soft when you point at it, tinted with a small marker when it's selected.
    private static void DrawRowBackground(Vector2 start, bool selected, bool hovered, bool dots = false)
    {
        if(!selected && !hovered && !dots)
            return;

        float scale = ImGuiHelpers.GlobalScale;
        var end = start + new Vector2(ImGui.GetWindowContentRegionMax().X - ImGui.GetWindowContentRegionMin().X, 24 * scale);
        var drawList = ImGui.GetWindowDrawList();
        float rounding = ImGui.GetStyle().FrameRounding;

        if(!selected)
        {
            if(hovered)
                drawList.AddRectFilled(start, end, ImGui.GetColorU32(ImGuiCol.FrameBg), rounding);
            if(dots)
                ImBrio.PolkaDots(drawList, start, end, rounding);
            return;
        }

        uint accent = ThemeManager.CurrentTheme.Accent.AccentColor;
        drawList.AddRectFilled(start, end, (accent & 0x00FFFFFF) | (hovered ? 0x70000000u : 0x58000000u), rounding);
        if(dots)
            ImBrio.PolkaDots(drawList, start, end, rounding);
        drawList.AddRectFilled(start + (new Vector2(3, 6) * scale), new Vector2(start.X + (6 * scale), end.Y - (6 * scale)), ImGui.GetColorU32(ImGuiCol.CheckMark), 2 * scale);
    }

    private static void DrawNode(Entity entity, bool highlighted = false)
    {
        var nodeStartPos = ImGui.GetCursorPos();

        ImGui.SameLine();
        ImGui.Text(" ");

        ImGui.SameLine();

        using(ImRaii.PushColor(ImGuiCol.Text, ImGui.GetStyle().Colors[(int)(highlighted ? ImGuiCol.CheckMark : ImGuiCol.TextDisabled)]))
            ImBrio.Icon(entity.Icon);

        if(entity.ColorTag > 0 && entity.ColorTag <= TagColors.Length)
        {
            var iconMin = ImGui.GetItemRectMin();
            var iconMax = ImGui.GetItemRectMax();
            float unit = ImGuiHelpers.GlobalScale;
            ImGui.GetWindowDrawList().AddCircleFilled(new Vector2(iconMin.X - (6f * unit), (iconMin.Y + iconMax.Y) * 0.5f), 3.6f * unit, ImGui.GetColorU32(TagColors[entity.ColorTag - 1]), 16);
        }

        ImGui.SameLine();

        float contextButtonsWidth = ButtonsOf(entity) >= 1
            ? 33f * ImGuiHelpers.GlobalScale * ButtonsOf(entity)
            : 0f;

        ImBrio.DrawTruncateTextToWidth(entity.FriendlyName, ImGui.GetContentRegionAvail().X - contextButtonsWidth);

        if(ImGui.IsItemHovered())
            ImGui.SetTooltip(entity.FriendlyName);

        ImGui.SetCursorPos(nodeStartPos);
    }

    // ---------- Fly to ----------
    private static bool CanFly(Entity entity) => global::Brio.Game.Camera.CameraView.CanFlyTo(entity);
    private static int ButtonsOf(Entity entity) => entity.ContextButtonCount + (CanFly(entity) ? 1 : 0);

    private static void DrawFlyButton(Entity entity)
    {
        if(!CanFly(entity) || global::Brio.Game.Camera.VirtualCameraManager.Instance is not { } cameras)
            return;
        ImGui.SameLine();
        using(ImRaii.PushColor(ImGuiCol.Text, ThemeManager.CurrentTheme.Text.TextDisabled))
            if(ImBrio.FontIconButtonRight($"###{entity.Id}_fly", FontAwesomeIcon.PaperPlane, ButtonsOf(entity),
                entity is global::Brio.Entities.Camera.CameraEntity ? "Fly to where this camera is" : $"Fly to {entity.FriendlyName}", bordered: false))
                cameras.FlyTo(entity);
    }

    private EntityId? _rangeStart; // the last one you clicked without Shift

    private bool SelectRange(Entity entity)
    {
        static bool CanSelect(Entity e) => e.Flags.HasFlag(EntityFlags.AllowMultiSelect) && !e.Flags.HasFlag(EntityFlags.DisableSelection) && !e.Flags.HasFlag(EntityFlags.IsFolder);

        var start = _rangeStart ?? entityManager.SelectedEntityById;
        if(start is null || !CanSelect(entity))
            return false;
        int from = _visibleItems.FindIndex(x => x.entity.Id.Equals(start.Value));
        int to = _visibleItems.FindIndex(x => ReferenceEquals(x.entity, entity));
        if(from < 0 || to < 0 || !CanSelect(_visibleItems[from].entity))
            return false;

        entityManager.ClearSelectedEntities();
        int step = to < from ? -1 : 1;
        for(int i = from; i != to + step; i += step)
            if(!_visibleItems[i].disabled && CanSelect(_visibleItems[i].entity))
                entityManager.AddSelectedEntity(_visibleItems[i].entity.Id);
        _rangeStart = start;
        return true;
    }

    private void Select(Entity entity)
    {
        _rangeStart = entity.Id;
        if(entity.Flags.HasFlag(EntityFlags.DisableSelection))
        {
            entity.OnSelected();
            return;
        }

        _lastSelectedId = entity.Id;
        entityManager.SetSelectedEntity(entity);
    }
}

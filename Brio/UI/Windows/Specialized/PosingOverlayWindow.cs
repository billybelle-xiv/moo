using Brio.Capabilities.Posing;
using Brio.Config;
using Brio.Core;
using Brio.Entities;
using Brio.Entities.Actor;
using Brio.Entities.Core;
using Brio.Entities.World;
using Brio.Entities.WorldObjects;
using Brio.Game.Camera;
using Brio.Game.GPose;
using Brio.Game.Posing;
using Brio.Game.World;
using Brio.Game.World.Interop;
using Brio.Input;
using Brio.Services;
using Brio.Services.MediatorMessages;
using Brio.UI;
using Brio.UI.Controls.Editors;
using Dalamud.Bindings.ImGui;
using Dalamud.Bindings.ImGuizmo;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Plugin.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Brio.UI.Windows.Specialized;

public unsafe class PosingOverlayWindow : MediatorWindow
{
    private const int GizmoId = 142857;
    private const string BoneSelectPopupName = "brio_bone_select_popup";

    private readonly EntityManager _entityManager;
    private readonly CameraService _cameraService;
    private readonly ConfigurationService _configurationService;
    private readonly PosingService _posingService;
    private readonly GPoseService _gPoseService;
    private readonly LightingService _lightingService;
    private readonly IGameGui _gameGui;
    private readonly VirtualCameraManager _virtualCameraManager;

    private readonly PosingTransformEditor _posingTransformEditor = new();

    private readonly List<OverlayItem> _selectingFrom = [with(256)];
    private List<OverlayItem> _clickables = [with(256)];

    private readonly List<int> _clickedIndices = [with(10)];
    private readonly List<int> _hoveredIndices = [with(10)];

    private Transform? _trackingTransform;

    public PosingOverlayWindow(EntityManager entityManager, IGameGui gameGui, Mediator mediator, CameraService cameraService, LightingService lightingService, ConfigurationService configService, PosingService posingService, GPoseService gPoseService, VirtualCameraManager virtualCameraManager)
        : base(mediator, "##brio_posing_overlay_window", ImGuiWindowFlags.AlwaysAutoResize, true)
    {
        Namespace = "brio_posing_overlay_namespace";

        IsOpen = configService.Configuration.Posing.OverlayDefaultsOn;

        _entityManager = entityManager;
        _cameraService = cameraService;
        _configurationService = configService;
        _posingService = posingService;
        _gPoseService = gPoseService;
        _lightingService = lightingService;
        _gameGui = gameGui;
        _virtualCameraManager = virtualCameraManager;

        mediator.Subscribe<GposeStateChangedMessage>(this, (state) => OnGPoseStateChanged(state.NewState));
    }

    public override void PreDraw()
    {
        base.PreDraw();
        ImGuiHelpers.SetNextWindowPosRelativeMainViewport(new Vector2(0, 0), ImGuiCond.Always);
        SizeCondition = ImGuiCond.Always;

        var io = ImGui.GetIO();
        Size = io.DisplaySize * ImGui.GetFontSize();

        Flags = ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoInputs | ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoCollapse;

        ImGuizmo.SetID(GizmoId);

        if(_trackingTransform.HasValue)
        {
            Flags &= ~ImGuiWindowFlags.NoInputs;
        }
    }
    public override void PostDraw()
    {
        ImGuizmo.SetID(0);
        base.PostDraw();
    }

    public override void Draw()
    {
        if(_gPoseService.IsGPosing is false)
            return;

        var overlayConfig = _configurationService.Configuration.Posing;

        // Vertical Previewer compatibility: while Portrait Mode is on, remap the
        // mouse into the game's sideways screen space and move what we draw back
        // into the shader's upright preview.
        bool useVerticalPreview = overlayConfig.VerticalPreviewCompat && _virtualCameraManager.CurrentCamera?.IsPortraitMode == true;
        if(useVerticalPreview)
            VerticalPreviewMapping.Begin(overlayConfig);

        try
        {
            DrawOverlay(overlayConfig);
        }
        finally
        {
            if(useVerticalPreview)
                VerticalPreviewMapping.End(overlayConfig);
        }
    }

    private void DrawOverlay(PosingConfiguration overlayConfig)
    {
        var uiState = new OverlayUIState(overlayConfig, _trackingTransform.HasValue, _entityManager.SelectedEntitiesCount > 1);

        _clickables.Clear();

        GetAllOverlayItems(overlayConfig);
        HandleInput(uiState, overlayConfig);
        HandleGrab(uiState);
        DrawPopup();
        DrawSkeletonDotsAndLines(uiState, overlayConfig);

        var actorEntity = _entityManager.SelectedEntity is ActorEntity actor ? actor : null;
        DrawGizmo(uiState, actorEntity);

        var lightEntity = _entityManager.SelectedEntity is LightEntity light ? light : null;
        if(lightEntity != null && lightEntity.GameLight.IsAdvancedGismoVisible)
            DrawLightOverlays(lightEntity);

        if(_entityManager.SelectedEntity is not ITransformable)
            _lastSelected = null;
    }

    // Overlay items
    //

    private void GetAllOverlayItems(PosingConfiguration config)
    {
        var camera = _cameraService.GetCurrentCamera();
        if(camera == null)
            return;

        var cameraViewMatrix = camera->GetViewMatrix();
        var viewportPos = ImGui.GetMainViewport().Pos;

        Action<OverlayItem, bool>? clickEntity = null; // one for all of them
        foreach(var transformableEntity in _entityManager.TransformableEntities)
        {
            // Other plugins' actors that Clear scene hid: no circle to click.
            if(transformableEntity is ActorEntity hiddenActor && global::Brio.Game.Actor.OverworldHideService.IsClearedActor(hiddenActor.GameObject))
                continue;

            var pos = transformableEntity.Transform.Position;
            var render = camera->WorldToScreen(pos, out var screen);
            // Nothing to click there. (An actor's bones can still be in the picture.)
            if(transformableEntity is not ActorEntity && (!render || Vector3.Transform(pos, cameraViewMatrix).Z >= 0))
                continue;

            var overlayItem = new OverlayItem()
            {
                Kind = OverlayItem.OverlayItemKind.Transformable,
                DisplayName = transformableEntity.FriendlyName,
                ScreenPosition = viewportPos + screen,
                Size = config.BoneCircleSize,
                CurrentlySelected = _entityManager.SelectedEntities.Contains(transformableEntity.Id),
                NormalColor = transformableEntity switch
                {
                    ActorEntity => config.ModelTransformCircleStandOutColor,
                    LightEntity => config.LightCircleNormalColor,
                    WorldObjectEntity => config.WorldObjectOverlayColor,
                    _ => config.ModelTransformCircleStandOutColor
                },
                HoveredColor = config.BoneCircleHoveredColor,
                SelectedColor = config.BoneCircleSelectedColor,
                Entity = transformableEntity,
                Transformable = transformableEntity,
            };

            if(transformableEntity is ActorEntity actorEntity)
            {
                if((actorEntity.IsOverlayVisible || _entityManager.SelectedEntities.Contains(actorEntity.Id)) && actorEntity.TryGetCapability<PosingCapability>(out var posing))
                {
                    BonePoseInfoId? selectedBoneId = null;
                    if(posing.Selected.Value is BonePoseInfoId boneId)
                        selectedBoneId = boneId;

                    // One for the whole actor, not a new one for every bone, every frame.
                    Action<OverlayItem, bool> selectBone = (oi, isMulti) =>
                    {
                        if(!isMulti)
                            ClearAllPosingSelections(oi.Entity);

                        _entityManager.SetSelectedEntity(oi.Entity?.Id);

                        posing.SetBoneSelection((BonePoseInfoId)oi.BoneOrModelItem!.Value, isMulti);

                        _lastSelected = oi;
                    };

                    foreach(var (skeleton, poseSlot) in posing.SkeletonPosing.Skeletons)
                    {
                        if(!skeleton.IsValid) continue;

                        var charaBase = skeleton.CharacterBase;
                        if(charaBase == null) continue;

                        var modelMatrix = new Transform()
                        {
                            Position = (Vector3)charaBase->CharacterBase.DrawObject.Object.Position,
                            Rotation = (Quaternion)charaBase->CharacterBase.DrawObject.Object.Rotation,
                            Scale = (Vector3)charaBase->CharacterBase.DrawObject.Object.Scale * charaBase->ScaleFactor
                        }.ToMatrix();

                        bool anySelected = selectedBoneId != null || posing.SelectedBones.Count > 0;
                        foreach(var bone in skeleton.Bones)
                        {
                            // Most bones are filtered out: skip those before any of the math.
                            if(!anySelected && !actorEntity.OverlayFilter.IsBoneValid(bone, poseSlot))
                                continue;

                            var boneWorldPosition = Vector3.Transform(bone.LastTransform.Position, modelMatrix);

                            if(Vector3.Transform(boneWorldPosition, cameraViewMatrix).Z >= 0)
                                continue;

                            if(config.UseOverlayOffset && config.BoneOverlayOffsets.Count > 0
                                && config.BoneOverlayOffsets.TryGetValue(bone.Name, out var boneLocalOffset)
                                && boneLocalOffset != Vector3.Zero)
                                boneWorldPosition += Vector3.TransformNormal(
                                    Vector3.Transform(boneLocalOffset, bone.LastTransform.Rotation), modelMatrix);

                            var bonePoseId = posing.SkeletonPosing.GetBonePose(bone, poseSlot).Id;
                            bool isSelected = selectedBoneId != null && selectedBoneId.Value.Equals(bonePoseId);
                            bool isMultiSel = posing.IsBoneSelected(bonePoseId);

                            if(!actorEntity.OverlayFilter.IsBoneValid(bone, poseSlot) && !isSelected && !isMultiSel)
                                continue;

                            uint? overrideLineColor = null;
                            if(config.UsePerCategoryLineColors)
                            {
                                var categoryId = actorEntity.OverlayFilter.GetFilterCategoryId(bone, poseSlot);
                                if(config.BoneCategoryLineColors.TryGetValue(categoryId, out var catColor))
                                    overrideLineColor = catColor;
                            }

                            if(!camera->WorldToScreen(boneWorldPosition, out var boneScreen))
                                continue;

                            int addedIdx = _clickables.Count;

                            _clickables.Add(new OverlayItem
                            {
                                Kind = OverlayItem.OverlayItemKind.Bone,
                                DisplayName = bone.FriendlyName,
                                ScreenPosition = viewportPos + boneScreen,
                                Size = config.BoneCircleSize,
                                BoneOrModelItem = bonePoseId,
                                CurrentlySelected = isSelected || isMultiSel,
                                OverrideLineColor = overrideLineColor,
                                Entity = actorEntity,
                                NormalColor = config.BoneCircleNormalColor,
                                HoveredColor = config.BoneCircleHoveredColor,
                                SelectedColor = config.BoneCircleSelectedColor,
                                OnClick = selectBone,
                            });

                            if(bone.Parent == null) continue;
                            if(!actorEntity.OverlayFilter.IsBoneValid(bone.Parent, poseSlot)) continue;

                            var parentWorldPos = Vector3.Transform(bone.Parent.LastTransform.Position, modelMatrix);

                            if(config.UseOverlayOffset && config.BoneOverlayOffsets.Count > 0
                                && config.BoneOverlayOffsets.TryGetValue(bone.Parent.Name, out var parentLocalOffset)
                                && parentLocalOffset != Vector3.Zero)
                                parentWorldPos += Vector3.TransformNormal(
                                    Vector3.Transform(parentLocalOffset, bone.Parent.LastTransform.Rotation), modelMatrix);

                            if(camera->WorldToScreen(parentWorldPos, out var parentScreen))
                                CollectionsMarshal.AsSpan(_clickables)[addedIdx].ParentScreenPosition = viewportPos + parentScreen;
                        }
                    }
                }
            }

            if(Vector3.Transform(pos, cameraViewMatrix).Z >= 0) continue;
            if(!render) continue;

            overlayItem.OnClick = clickEntity ??= (oi, isMulti) =>
            {
                if(oi.Entity is not null)
                {
                    if(isMulti)
                    {
                        if(_entityManager.SelectedEntities.Contains(oi.Entity.Id))
                            _entityManager.RemoveSelectedEntity(oi.Entity.Id);
                        else
                            _entityManager.AddSelectedEntity(oi.Entity.Id);
                    }
                    else
                    {
                        ClearAllPosingSelections();

                        if(oi.Kind is OverlayItem.OverlayItemKind.Light)
                        {
                            _lightingService.SelectedLightEntity = oi.Entity as LightEntity;
                        }

                        _entityManager.SetSelectedEntity(oi.Entity.Id);
                    }

                    _lastSelected = oi;
                }
            };

            _clickables.Add(overlayItem);
        }

        void ClearAllPosingSelections(Entity? exclusion = null)
        {
            _lastSelected = null;

            foreach(var entityId in _entityManager.SelectedEntities)
            {
                if(exclusion is not null && entityId == exclusion.Id)
                    continue;

                if(_entityManager.TryGetEntity(entityId, out var entity)
                    && entity is ActorEntity actor
                    && actor.TryGetCapability<PosingCapability>(out var cap))
                {
                    cap.SelectedBones.Clear();
                    cap.Selected = PosingSelectionType.None;
                }
            }
        }
    }

    private void HandleInput(OverlayUIState uiState, PosingConfiguration config)
    {
        if(!uiState.SkeletonInputEnabled)
            return;

        _clickedIndices.Clear();
        _hoveredIndices.Clear();

        bool isMultiSelectModifier = ImGui.GetIO().KeyShift;
        var span = CollectionsMarshal.AsSpan(_clickables);

        for(int i = 0; i < span.Length; i++)
        {
            ref var clickable = ref span[i];

            if(clickable.Kind == OverlayItem.OverlayItemKind.Bone && uiState.MultiEntitySelected)
                continue;

            // Grab tool on: bones can't be clicked (they cover the whole body, so clicking the
            // body would pick a bone instead of grabbing the actor).
            if(clickable.Kind == OverlayItem.OverlayItemKind.Bone && _posingService.GrabMode)
                continue;

            var start = clickable.ScreenPosition - new Vector2(clickable.Size);
            var end = clickable.ScreenPosition + new Vector2(clickable.Size);

            if(!ImGui.IsMouseHoveringRect(start, end))
                continue;

            _hoveredIndices.Add(i);
            clickable.CurrentlyHovered = true;
            uiState.AnyClickableHovered = true;

            ImGui.SetNextFrameWantCaptureMouse(true);

            if(ImGui.IsMouseClicked(ImGuiMouseButton.Left))
            {
                _clickedIndices.Add(i);
                clickable.WasClicked = true;
                uiState.AnyClickableClicked = true;
            }
        }

        if(_clickedIndices.Count != 0)
        {
            ref readonly var firstClicked = ref span[_clickedIndices[0]];

            firstClicked.OnClick?.Invoke(firstClicked, isMultiSelectModifier);

            if(_clickedIndices.Count > 1)
            {
                _selectingFrom.Clear();
                foreach(var idx in _clickedIndices)
                    _selectingFrom.Add(span[idx]);
                ImGui.OpenPopup(BoneSelectPopupName);
            }
        }

        if(_hoveredIndices.Count != 0)
        {
            ImGui.SetNextWindowPos(VerticalPreviewMapping.RealMousePos + new Vector2(15, 10), ImGuiCond.Always);
            if(ImGui.Begin("gizmo_bone_select_preview", ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoInputs | ImGuiWindowFlags.NoMove))
            {
                foreach(var idx in _hoveredIndices)
                {
                    ref readonly var hover = ref span[idx];
                    ImGui.BeginDisabled();
                    ImGui.Selectable($"{hover.DisplayName}###selectable_{hover.GetHashCode()}", hover.CurrentlySelected);
                    ImGui.EndDisabled();
                }
            }
            ImGui.End();

            var wheel = _grabbing ? 0 : ImGui.GetIO().MouseWheel;
            if(wheel != 0)
            {
                ref readonly var first = ref span[_hoveredIndices[0]];

                if(_hoveredIndices.Count == 1)
                {

                }
                else
                {
                    _selectingFrom.Clear();
                    foreach(var idx in _hoveredIndices)
                        _selectingFrom.Add(span[idx]);
                    ImGui.OpenPopup(BoneSelectPopupName);
                }

                first.OnClick?.Invoke(first, isMultiSelectModifier);
            }
        }

        if(_entityManager.SelectedEntitiesCount == 0)
        {
            _lastSelected = null;
        }
    }

    private void DrawPopup()
    {
        // The popup is a normal window, so it needs the real cursor.
        using var realMouse = VerticalPreviewMapping.UseRealMouse();
        if(VerticalPreviewMapping.IsActive)
            ImGui.SetNextWindowPos(VerticalPreviewMapping.RealMousePos, ImGuiCond.Appearing);

        using var popup = ImRaii.Popup(BoneSelectPopupName);
        if(!popup.Success)
            return;

        int selectedIndex = -1;
        bool isMultiSelectModifier = ImGui.GetIO().KeyCtrl || ImGui.GetIO().KeyShift;

        for(int i = 0; i < _selectingFrom.Count; i++)
        {
            var click = _selectingFrom[i];

            if(click.CurrentlySelected)
                selectedIndex = i;

            if(ImGui.Selectable($"{click.DisplayName}###clickable_{click.GetHashCode()}", click.CurrentlySelected))
            {
                click.OnClick?.Invoke(click, isMultiSelectModifier);
                _selectingFrom.Clear();
                ImGui.CloseCurrentPopup();
            }
        }

        var wheel = ImGui.GetIO().MouseWheel;
        if(wheel != 0 && _selectingFrom.Count > 0)
        {
            if(wheel < 0)
            {
                selectedIndex++;
                if(selectedIndex >= _selectingFrom.Count)
                    selectedIndex = 0;
            }
            else
            {
                selectedIndex--;
                if(selectedIndex < 0)
                    selectedIndex = _selectingFrom.Count - 1;
            }

            if(selectedIndex >= 0 && selectedIndex < _selectingFrom.Count)
            {
                var selected = _selectingFrom[selectedIndex];
                selected.OnClick?.Invoke(selected, isMultiSelectModifier);
            }
        }
    }

    private void DrawSkeletonDotsAndLines(OverlayUIState uiState, PosingConfiguration config)
    {
        bool drawLines = uiState.DrawSkeletonLines;
        bool drawDots = uiState.DrawSkeletonDots;

        if(!drawLines && !drawDots)
            return;

        var drawList = ImGui.GetWindowDrawList();
        bool linesEnabled = uiState.SkeletonLinesEnabled;
        bool dotsEnabled = uiState.SkeletonDotsEnabled;
        bool lineToCircle = config.SkeletonLineToCircle;
        float lineThickness = config.SkeletonLineThickness;

        var span = CollectionsMarshal.AsSpan(_clickables);

        for(int i = 0; i < span.Length; i++)
        {
            ref readonly var clickable = ref span[i];

            if(clickable.Kind == OverlayItem.OverlayItemKind.Transformable && _configurationService.Configuration.Posing.ModelTransformStandout)
            {
                bool filled = clickable.CurrentlySelected || clickable.CurrentlyHovered;

                if(filled)
                    drawList.AddCircleFilled(clickable.ScreenPosition, clickable.Size + 3, clickable.NormalColor);
                else
                    drawList.AddCircle(clickable.ScreenPosition, clickable.Size, clickable.NormalColor, 10, 3);

                continue;
            }

            bool boneDisabled = !dotsEnabled || uiState.MultiEntitySelected;

            var lineColor = linesEnabled && !uiState.MultiEntitySelected
              ? (clickable.OverrideLineColor ?? config.SkeletonLineActiveColor)
              : config.SkeletonLineInactiveColor;

            if(drawLines && clickable.ParentScreenPosition.HasValue)
            {
                if(lineToCircle)
                {
                    float d = clickable.Size * 2f;
                    if(Vector2.DistanceSquared(clickable.ParentScreenPosition.Value, clickable.ScreenPosition) >= d * d)
                    {
                        drawList.AddLine(
                            PointAlongLine(clickable.ParentScreenPosition.Value, clickable.ScreenPosition, clickable.Size - 1),
                            PointAlongLine(clickable.ScreenPosition, clickable.ParentScreenPosition.Value, clickable.Size - 1),
                            lineColor, lineThickness
                        );
                    }
                }
                else
                {
                    drawList.AddLine(clickable.ParentScreenPosition.Value, clickable.ScreenPosition, lineColor, lineThickness);
                }
            }

            if(!drawDots)
                continue;

            uint color;
            if(boneDisabled)
                color = config.BoneCircleInactiveColor;
            else if(clickable.CurrentlySelected)
                color = config.BoneCircleSelectedColor;
            else if(clickable.CurrentlyHovered)
                color = config.BoneCircleHoveredColor;
            else if(clickable.OverrideLineColor is not null)
                color = lineColor;
            else
                color = config.BoneCircleNormalColor;

            bool isFilled = clickable.CurrentlySelected || clickable.CurrentlyHovered;
            if(isFilled)
                drawList.AddCircleFilled(clickable.ScreenPosition, clickable.Size, color);
            else
                drawList.AddCircle(clickable.ScreenPosition, clickable.Size, color);
        }

        static Vector2 PointAlongLine(Vector2 start, Vector2 end, float distance)
            => start + (Vector2.Normalize(end - start) * distance);
    }

    // Gizmo 
    //

    OverlayItem? _lastSelected = null;
    private void DrawGizmo(OverlayUIState uiState, ActorEntity? actorEntity)
    {
        if(!uiState.DrawGizmo)
            return;

        var camera = _cameraService.GetCurrentCamera();
        if(camera == null)
            return;

        ReconcileSelectedGizmoItem();

        if(_lastSelected == null)
            return;

        // Grab tool on: actors, props and lights are moved by dragging them instead (bones keep the gizmo).
        if(_posingService.GrabMode && _lastSelected.Kind is not OverlayItem.OverlayItemKind.Bone)
            return;


        PosingCapability? posing = null;
        if(_lastSelected.Kind is OverlayItem.OverlayItemKind.Bone
                            or OverlayItem.OverlayItemKind.ModelTransform)
        {
            if(!_entityManager.TryGetCapabilityFromSelectedEntity<PosingCapability>(out posing))
                return;
        }

        var allTransformables = _entityManager.GetAllSelectedTransformables();
        bool isMultiEntity = allTransformables.Count > 1;

        Vector3 centroid = isMultiEntity
            ? TransformHelper.GetCentroidForGivenTransforms(allTransformables.Select(x => x.target.Transform))
            : Vector3.Zero;

        Matrix4x4 projectionMatrix = camera->GetProjectionMatrix();
        Matrix4x4 worldViewMatrix = camera->GetViewMatrix();
        worldViewMatrix.M44 = 1;

        Transform currentTransform = Transform.Identity;
        Matrix4x4 modelMatrix = worldViewMatrix;

        Game.Posing.Skeletons.Bone? selectedBone = null;

        bool shouldDraw = _lastSelected.Kind switch
        {
            OverlayItem.OverlayItemKind.Bone when posing != null && actorEntity != null
                => BuildBoneGizmo(actorEntity, posing, _lastSelected, isMultiEntity, ref worldViewMatrix, ref currentTransform, ref modelMatrix, out selectedBone),

            OverlayItem.OverlayItemKind.Actor
            or OverlayItem.OverlayItemKind.Light
            or OverlayItem.OverlayItemKind.ModelTransform
            or OverlayItem.OverlayItemKind.Transformable
                => BuildEntityGizmo(_lastSelected, isMultiEntity, centroid, ref currentTransform),

            _ => false
        };

        if(!shouldDraw)
            return;

        var primaryTransform = _trackingTransform ?? currentTransform;
        var originalTransform = primaryTransform;

        Vector3 gizmoLocalOffset = Vector3.Zero;
        if(selectedBone != null)
        {
            var offsets = _configurationService.Configuration.Posing.BoneOverlayOffsets;
            if(_configurationService.Configuration.Posing.UseOverlayOffset
                && offsets.Count > 0
                && offsets.TryGetValue(selectedBone.Name, out var boneOffset)
                && boneOffset != Vector3.Zero)
            {
                gizmoLocalOffset = Vector3.Transform(boneOffset, primaryTransform.Rotation);
            }
        }

        var displayTransform = primaryTransform;
        if(gizmoLocalOffset != Vector3.Zero)
            displayTransform.Position += gizmoLocalOffset;

        var lastMatrix = displayTransform.ToMatrix();

        Vector3 gizmoWorldCenter = selectedBone != null
            ? Vector3.Transform(displayTransform.Position, modelMatrix)
            : isMultiEntity
                ? centroid
                : primaryTransform.Position;

        ImGuizmo.BeginFrame();
        var io = ImGui.GetIO();
        // (from the game window's own corner: it isn't the corner of the screen when the game runs in a window)
        var viewport = ImGui.GetMainViewport().Pos;
        ImGuizmo.SetRect(viewport.X, viewport.Y, io.DisplaySize.X, io.DisplaySize.Y);
        ImGuizmo.SetOrthographic(false);
        ImGuizmo.AllowAxisFlip(_configurationService.Configuration.Posing.AllowGizmoAxisFlip);
        ImGuizmo.SetDrawlist();
        ImGuizmo.Enable(uiState.GizmoEnabled);

        Transform? newTransform = null;

        if(ImGuizmoExtensions.MouseWheelManipulate(ref lastMatrix) && !uiState.PopupOpen)
        {
            TryGetNewTransform(ref lastMatrix);
        }

        if(ImGuizmo.Manipulate(ref worldViewMatrix, ref projectionMatrix, _posingService.Operation.AsGizmoOperation(), _posingService.CoordinateMode.AsGizmoMode(), ref lastMatrix))
        {
            TryGetNewTransform(ref lastMatrix);
        }

        if(_trackingTransform.HasValue && (!ImGuizmo.IsUsing() || !ImGui.IsMouseDown(ImGuiMouseButton.Left)))
        {
            TransformHelper.SnapshotAll(_entityManager.GetAllSelectedTransformables().Select(x => x.target));
            _trackingTransform = null;
        }

        ImGuizmo.Enable(true);

        if(newTransform == null)
            return;

        var delta = newTransform.Value.CalculateDiff(originalTransform);

        if(isMultiEntity && _lastSelected.Kind is not OverlayItem.OverlayItemKind.Bone)
        {
            TransformHelper.ApplyDeltaToMultiple(allTransformables, delta, centroid, true);

            if(delta.Position != Vector3.Zero || delta.Rotation != Quaternion.Identity)
            {
                centroid = TransformHelper.GetCentroidForGivenTransforms(allTransformables.Select(x => x.target.Transform));
            }
        }
        else if(_lastSelected.Kind == OverlayItem.OverlayItemKind.Bone && posing != null)
        {
            if(posing.IsMultiSelecting)
            {
                foreach(var boneId in posing.SelectedBones)
                {
                    var targetBone = posing.SkeletonPosing.GetBone(boneId);
                    if(targetBone != null && !targetBone.Freeze)
                    {
                        var boneTransform = targetBone.LastTransform;
                        posing.SkeletonPosing.GetBonePose(boneId).Apply(boneTransform + delta, boneTransform);
                    }
                }
            }
            else if(_lastSelected.BoneOrModelItem?.Value is BonePoseInfoId bonePoseId)
            {
                posing.SkeletonPosing.GetBonePose(bonePoseId).Apply(newTransform.Value, originalTransform);
            }
        }
        else
        {
            foreach(var (_, target, _) in _entityManager.GetAllSelectedTransformables())
                TransformHelper.ApplyDelta(target, delta);
        }

        bool TryGetNewTransform(ref Matrix4x4 matrix)
        {
            bool canEdit = _lastSelected.Kind is OverlayItem.OverlayItemKind.Bone
                ? posing != null && !posing.ModelPosing.IsTransformFrozen && !(selectedBone != null && selectedBone.Freeze)
                : isMultiEntity
                    ? allTransformables.Any(x => !x.target.IsTransformFrozen)
                    : _lastSelected.Transformable is { IsTransformFrozen: false };

            if(!canEdit)
                return false;

            var transform = matrix.ToTransform();
            if(gizmoLocalOffset != Vector3.Zero)
                transform.Position -= gizmoLocalOffset;

            newTransform = transform;
            _trackingTransform = newTransform;

            return true;
        }
    }

    // ---------- BillyBrio Grab tool ----------

    private bool _grabbing;
    private bool _grabVertical;
    private ITransformable? _grabPrimary;
    private readonly List<(ITransformable Target, Transform Start)> _grabTargets = [];

    private void HandleGrab(OverlayUIState uiState)
    {
        try { HandleGrabInner(uiState); }
        finally { global::Brio.Game.Camera.VirtualCameraManager.HoldFreeCamMovement = _grabbing; }
    }

    private void HandleGrabInner(OverlayUIState uiState)
    {
        if(!_posingService.GrabMode)
        {
            if(_grabbing)
                EndGrab(cancel: false);
            return;
        }

        if(!_grabbing)
        {
            if(!ImGui.IsMouseClicked(ImGuiMouseButton.Left))
            {
                // Clicks on the world only come here when the mouse is asked for, so that's done while someone's body is under it.
                if(_hoveredIndices.Count == 0 && !uiState.AnyWindowHovered && !uiState.PopupOpen
                    && !global::Brio.Game.Input.WorldMouse.Looking && !global::Brio.Game.Input.WorldMouse.LeftDown
                    && (SelectedUnderMouse(out _) is not null || ActorUnderMouse() is not null))
                    ImGui.SetNextFrameWantCaptureMouse(true);
                return;
            }

            // Start: an actor / prop / light circle clicked this frame...
            ITransformable? grabbed = null;
            string grabbedName = "";
            if(_clickedIndices.Count == 1 && _clickedIndices[0] < _clickables.Count)
            {
                var clicked = _clickables[_clickedIndices[0]];
                if(clicked.Kind == OverlayItem.OverlayItemKind.Transformable && clicked.Transformable is { IsTransformFrozen: false })
                {
                    grabbed = clicked.Transformable;
                    grabbedName = clicked.DisplayName;
                }
            }
            // ...or anywhere on a selected actor's body (the circle at their feet is easy to miss).
            if(grabbed == null && _clickedIndices.Count == 0 && !uiState.AnyWindowHovered && !uiState.PopupOpen)
            {
                grabbed = SelectedUnderMouse(out grabbedName);
                // Not selected yet: any actor whose body is under the mouse (selecting it).
                if(grabbed == null)
                {
                    var hit = ActorUnderMouse();
                    if(hit is not null)
                    {
                        hit.OnClick?.Invoke(hit, false);
                        grabbed = hit.Transformable;
                        grabbedName = hit.DisplayName;
                    }
                }
            }
            if(grabbed == null)
                return;

            _grabTargets.Clear();
            foreach(var (_, target, _) in _entityManager.GetAllSelectedTransformables())
                if(!target.IsTransformFrozen)
                    _grabTargets.Add((target, target.Transform));
            if(!_grabTargets.Any(t => ReferenceEquals(t.Target, grabbed)))
                _grabTargets.Add((grabbed, grabbed.Transform));

            _grabPrimary = grabbed;
            _grabVertical = ImGui.GetIO().KeyShift;
            if(!TryAnchorGrab())
            {
                Brio.Log.Info("[Grab] Couldn't start: the grabbed thing isn't on screen.");
                _grabTargets.Clear();
                _grabPrimary = null;
                return;
            }
            Brio.Log.Debug($"[Grab] Started on {grabbedName} ({_grabTargets.Count} selected).");
            _grabbing = true;
        }

        ImGui.SetNextFrameWantCaptureMouse(true); // keep the game camera still while dragging

        if(ImGui.IsKeyPressed(ImGuiKey.Escape) || ImGui.IsMouseClicked(ImGuiMouseButton.Right))
        {
            EndGrab(cancel: true);
            return;
        }
        if(!ImGui.IsMouseDown(ImGuiMouseButton.Left) || _grabPrimary is null)
        {
            EndGrab(cancel: false);
            return;
        }

        // Switching between sliding and up/down mid-drag: re-anchor so nothing jumps.
        bool vertical = ImGui.GetIO().KeyShift;
        if(vertical != _grabVertical)
        {
            _grabVertical = vertical;
            TryAnchorGrab();
        }

        var current = _grabPrimary.Transform.Position;
        if(TryGrabPoint(current, out var wanted))
        {
            if(_grabVertical)
                wanted = new Vector3(current.X, wanted.Y, current.Z);
            else
            {
                wanted.Y = current.Y;
                // Stick to floor: follow steps, slopes and table tops under it.
                if(_posingService.GrabSnapToGround && GroundSnap.FloorBelow(wanted, lookFromAbove: 1.2f, maxDrop: 30f) is float floor)
                    wanted.Y = floor;
            }

            var delta = wanted - current;
            if(delta.LengthSquared() > 1e-10f)
            {
                foreach(var (target, _) in _grabTargets)
                {
                    var t = target.Transform;
                    t.Position += delta;
                    target.Transform = t;
                }
            }
        }

        // Tap Alt while dragging props: drop a copy right here and keep going (stamp a row of candles...).
        if(ImGui.IsKeyPressed(ImGuiKey.LeftAlt, false) || ImGui.IsKeyPressed(ImGuiKey.RightAlt, false))
        {
            if(Brio.TryGetService<global::Brio.Game.WorldObjects.WorldObjectService>(out var worldObjects))
            {
                int copies = 0;
                foreach(var (target, _) in _grabTargets)
                {
                    if(target is global::Brio.Entities.WorldObjects.WorldObjectEntity prop)
                    {
                        worldObjects.Clone(prop.GameBgObject); // the copy stays here; you keep dragging the original
                        copies++;
                    }
                }
                if(copies > 0)
                    Brio.Log.Debug($"[Grab] Dropped {copies} copy/copies.");
            }
        }

        // Mouse wheel turns everything being dragged around the grabbed one.
        float wheel = ImGui.GetIO().MouseWheel;
        if(wheel != 0)
        {
            float step = ImGui.GetIO().KeyCtrl ? 2.5f : 15f;
            var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, wheel * step * MathF.PI / 180f);
            var pivot = _grabPrimary.Transform.Position;
            foreach(var (target, _) in _grabTargets)
                target.Transform = TransformHelper.RotateAroundPivot(target.Transform, pivot, turn);
        }

        // A small hint by the mouse.
        ImGui.SetNextWindowPos(VerticalPreviewMapping.RealMousePos + new Vector2(18, 14), ImGuiCond.Always);
        if(ImGui.Begin("billybrio_grab_hint", ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoInputs | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoFocusOnAppearing))
        {
            ImGui.TextUnformatted(_grabVertical ? "Up / down" : "Sliding");
            ImGui.TextDisabled("Shift: up/down  Wheel: turn  Right-click: cancel");
            if(_grabTargets.Any(t => t.Target is global::Brio.Entities.WorldObjects.WorldObjectEntity))
                ImGui.TextDisabled("Alt: drop a copy here");
        }
        ImGui.End();
    }

    private Vector2 _grabScreenOffset;

    /// <summary>A selected thing whose on-screen body (feet to about head height) is under the mouse.</summary>
    private ITransformable? SelectedUnderMouse(out string name)
    {
        name = "";
        var camera = _cameraService.GetCurrentCamera();
        if(camera == null)
            return null;
        var mouse = MouseOnScreen();
        foreach(var (_, target, _) in _entityManager.GetAllSelectedTransformables())
        {
            if(target.IsTransformFrozen)
                continue;
            var pos = target.Transform.Position;
            float height = target is ActorEntity ? 1.7f : 0.3f;
            if(!camera->WorldToScreen(pos, out var feet) || !camera->WorldToScreen(pos + new Vector3(0, height, 0), out var head))
                continue;
            float pad = 45f * ImGuiHelpers.GlobalScale;
            var min = Vector2.Min(feet, head) - new Vector2(pad);
            var max = Vector2.Max(feet, head) + new Vector2(pad);
            if(mouse.X >= min.X && mouse.X <= max.X && mouse.Y >= min.Y && mouse.Y <= max.Y)
            {
                name = (target as Entity)?.FriendlyName ?? "selection";
                return target;
            }
        }
        return null;
    }

    /// <summary>The closest unfrozen actor (from the overlay's actor circles) whose body is under the mouse.</summary>
    private OverlayItem? ActorUnderMouse()
    {
        var camera = _cameraService.GetCurrentCamera();
        if(camera == null)
            return null;
        var mouse = MouseOnScreen();
        OverlayItem? best = null;
        float bestDist = float.MaxValue;
        foreach(var item in _clickables)
        {
            if(item.Kind != OverlayItem.OverlayItemKind.Transformable || item.Transformable is not ActorEntity actor || actor.IsTransformFrozen)
                continue;
            var pos = actor.Transform.Position;
            if(!camera->WorldToScreen(pos, out var feet) || !camera->WorldToScreen(pos + new Vector3(0, 1.7f, 0), out var head))
                continue;
            float pad = 30f * ImGuiHelpers.GlobalScale;
            var min = Vector2.Min(feet, head) - new Vector2(pad);
            var max = Vector2.Max(feet, head) + new Vector2(pad);
            if(mouse.X < min.X || mouse.X > max.X || mouse.Y < min.Y || mouse.Y > max.Y)
                continue;
            // Several overlapping: the one nearest the camera wins.
            float dist = Vector3.Distance(pos, camera->Position);
            if(dist < bestDist)
            {
                bestDist = dist;
                best = item;
            }
        }
        return best;
    }

    /// <summary>The mouse, in the same screen space as the overlay's circles.</summary>
    private static Vector2 MouseOnScreen() => ImGui.GetMousePos() - ImGui.GetMainViewport().Pos;

    /// <summary>Remember where on the thing the mouse grabbed it, so it doesn't jump.</summary>
    private bool TryAnchorGrab()
    {
        if(_grabPrimary is null)
            return false;
        var camera = _cameraService.GetCurrentCamera();
        if(camera == null || !camera->WorldToScreen(_grabPrimary.Transform.Position, out var screen))
            return false;
        _grabScreenOffset = MouseOnScreen() - screen;
        return true;
    }

    /// <summary>
    /// Where the grabbed thing should go so it sits under the mouse: on the flat ground through
    /// it, or (holding Shift) straight up/down. Uses the same screen math as the overlay's
    /// circles, a few small steps at a time.
    /// </summary>
    private bool TryGrabPoint(Vector3 current, out Vector3 result)
    {
        result = current;
        var camera = _cameraService.GetCurrentCamera();
        if(camera == null)
            return false;

        var target = MouseOnScreen() - _grabScreenOffset;
        const float h = 0.05f;
        var p = current;
        for(int iter = 0; iter < 8; iter++)
        {
            if(!camera->WorldToScreen(p, out var s))
            {
                if(iter == 0)
                    return false;
                break; // went off screen: keep the last good spot
            }
            var err = target - s;
            if(err.LengthSquared() < 0.25f)
                break;

            if(_grabVertical)
            {
                if(!camera->WorldToScreen(p + new Vector3(0, h, 0), out var sy))
                    break;
                float perMeter = (sy.Y - s.Y) / h;
                if(MathF.Abs(perMeter) < 1e-3f)
                    break;
                p.Y += Math.Clamp(err.Y / perMeter, -5f, 5f);
            }
            else
            {
                if(!camera->WorldToScreen(p + new Vector3(h, 0, 0), out var sx) || !camera->WorldToScreen(p + new Vector3(0, 0, h), out var sz))
                    break;
                var a = (sx - s) / h; // screen movement per meter along X
                var b = (sz - s) / h; // ... along Z
                float det = a.X * b.Y - a.Y * b.X;
                if(MathF.Abs(det) < 1e-4f)
                    break; // looking straight along the ground: can't tell
                float dx = (err.X * b.Y - err.Y * b.X) / det;
                float dz = (a.X * err.Y - a.Y * err.X) / det;
                var step = new Vector2(dx, dz);
                if(step.Length() > 10f)
                    step = Vector2.Normalize(step) * 10f;
                p.X += step.X;
                p.Z += step.Y;
            }
        }
        result = p;
        return true;
    }

    private void EndGrab(bool cancel)
    {
        if(cancel)
        {
            foreach(var (target, start) in _grabTargets)
                target.Transform = start;
        }
        else if(_grabTargets.Count > 0)
        {
            TransformHelper.SnapshotAll(_grabTargets.Select(t => t.Target)); // for undo
        }
        _grabTargets.Clear();
        _grabPrimary = null;
        _grabbing = false;
    }

    private void ReconcileSelectedGizmoItem()
    {
        var entity = _entityManager.SelectedEntity;
        if(entity is null)
            return;

        if(entity is ActorEntity actor && actor.TryGetCapability<PosingCapability>(out var posing))
        {
            switch(posing.Selected.Value)
            {
                case BonePoseInfoId boneId:
                    if(_lastSelected == null || _lastSelected.Kind != OverlayItem.OverlayItemKind.Bone || _lastSelected.Entity?.Id != actor.Id || _lastSelected.BoneOrModelItem?.Value is not BonePoseInfoId lastBoneId || !lastBoneId.Equals(boneId))
                    {
                        _lastSelected = new OverlayItem
                        {
                            Kind = OverlayItem.OverlayItemKind.Bone,
                            DisplayName = actor.FriendlyName,
                            BoneOrModelItem = posing.Selected,
                            Entity = actor,
                            Transformable = actor,
                        };
                    }
                    break;

                case ModelTransformSelection:
                    if(_lastSelected == null || _lastSelected.Kind != OverlayItem.OverlayItemKind.ModelTransform || _lastSelected.Entity?.Id != actor.Id)
                    {
                        _lastSelected = new OverlayItem
                        {
                            Kind = OverlayItem.OverlayItemKind.ModelTransform,
                            DisplayName = actor.FriendlyName,
                            Entity = actor,
                            Transformable = actor,
                        };
                    }
                    break;

                default:
                    if(_lastSelected == null || _lastSelected.Entity?.Id != actor.Id || _lastSelected.Kind == OverlayItem.OverlayItemKind.Bone)
                    {
                        _lastSelected = new OverlayItem
                        {
                            Kind = OverlayItem.OverlayItemKind.Transformable,
                            DisplayName = actor.FriendlyName,
                            Entity = actor,
                            Transformable = actor,
                        };
                    }
                    break;
            }

            return;
        }

        if(entity is ITransformable transformable && (_lastSelected == null || _lastSelected.Entity?.Id != entity.Id))
        {
            _lastSelected = new OverlayItem
            {
                Kind = OverlayItem.OverlayItemKind.Transformable,
                DisplayName = entity.FriendlyName,
                Entity = entity,
                Transformable = transformable,
            };
        }
    }

    private bool BuildBoneGizmo(ActorEntity actorEntity, PosingCapability posing, OverlayItem item, bool isMultiEntity, ref Matrix4x4 worldViewMatrix, ref Transform currentTransform, ref Matrix4x4 modelMatrix, out Game.Posing.Skeletons.Bone? selectedBone)
    {
        selectedBone = null;

        if(item.BoneOrModelItem?.Value is not BonePoseInfoId boneSelect)
            return false;

        var bone = posing.SkeletonPosing.GetBone(boneSelect);
        if(bone is null)
            return false;

        if(!actorEntity.OverlayFilter.IsBoneValid(bone, boneSelect.Slot) && !_posingService.GizmoStaysWhenAllBonesAreDisabled)
            return false;

        var charaBase = bone.Skeleton.CharacterBase;
        if(charaBase == null)
            return false;

        selectedBone = bone;
        currentTransform = bone.LastTransform;
        modelMatrix = new Transform()
        {
            Position = (Vector3)charaBase->CharacterBase.DrawObject.Object.Position,
            Rotation = (Quaternion)charaBase->CharacterBase.DrawObject.Object.Rotation,
            Scale = Vector3.Clamp((Vector3)charaBase->CharacterBase.DrawObject.Object.Scale * charaBase->ScaleFactor,
                new Vector3(0.01f), new Vector3(100f)) // as big as they really are, or the gizmo isn't at the bone (tiny minions, huge bosses)
        }.ToMatrix();

        worldViewMatrix = Matrix4x4.Multiply(modelMatrix, worldViewMatrix);

        return true;
    }
    private bool BuildEntityGizmo(OverlayItem item, bool isMultiEntity, Vector3 multiCentroid, ref Transform currentTransform)
    {
        if(isMultiEntity)
        {
            currentTransform = new Transform { Position = multiCentroid, Rotation = Quaternion.Identity, Scale = Vector3.One };

            return true;
        }

        currentTransform = item.Transformable?.Transform ?? new Transform();

        return true;
    }

    // Other
    //

    // Closed while you were dragging something: let go of it, or free cameras stay stuck.
    public override void OnClose()
    {
        if(_grabbing)
        {
            if(_gPoseService.IsGPosing)
                EndGrab(cancel: false);
            _grabTargets.Clear();
            _grabPrimary = null;
            _grabbing = false;
            global::Brio.Game.Camera.VirtualCameraManager.HoldFreeCamMovement = false;
        }
        base.OnClose();
    }

    private void OnGPoseStateChanged(bool newState)
    {
        if(newState)
        {
            IsOpen = _configurationService.Configuration.Posing.OverlayDefaultsOn;
        }
        else
        {
            IsOpen = false;
            _trackingTransform = null;
        }
    }

    public override void Dispose()
    {
        base.Dispose();

        GC.SuppressFinalize(this);
    }

    //
    // Very kindly inspired and borrowed from Stagehand by universalconquistador (https://github.com/universalconquistador/Stagehand) 

    private const float HitTestRadius = 0.25f;

    private void DrawLightOverlays(LightEntity light)
    {
        var drawList = ImGui.GetWindowDrawList();

        var gameLight = light.GameLight;
        if(gameLight is null || !gameLight.IsValid)
            return;

        var renderLight = gameLight.GameLight->RenderLight;
        if(renderLight == null)
            return;

        bool isSelected = _entityManager.SelectedEntities.Contains(light.Id);
        float thickness = isSelected ? 2.0f : 1.0f;

        var lightColor = renderLight->Color;
        var color = new Vector4(lightColor.X, lightColor.Y, lightColor.Z, isSelected ? 1.0f : 0.6f);

        var position = (Vector3)gameLight.Position;
        var transform = Matrix4x4.CreateFromQuaternion((Quaternion)gameLight.Rotation) *
                        Matrix4x4.CreateTranslation(position);

        Vector3 localX = Vector3.TransformNormal(Vector3.UnitX, transform);
        Vector3 localY = Vector3.TransformNormal(Vector3.UnitY, transform);
        Vector3 localZ = Vector3.TransformNormal(Vector3.UnitZ, transform);

        float range = renderLight->Range;
        float spotAngle = renderLight->SpotLightAngleDegrees;
        float falloffAngle = renderLight->AngularFalloffDegrees;
        var flatSkew = renderLight->FlatLightSkewAngleDegrees;

        switch(renderLight->EmissionType)
        {
            case LightType.WorldLight:
                {
                    var localHalfX = localX * HitTestRadius;
                    var localHalfY = localY * HitTestRadius;
                    var localHalfZ = localZ * HitTestRadius;

                    Span<Vector3> points =
                    [
                        new(0.3f, 0.5f, 0.0f),
                        new(0.6f, -0.2f, 0.0f),
                        new(-0.4f, 0.1f, 0.0f),
                    ];

                    for(int i = 0; i < points.Length; i++)
                    {
                        var point = points[i];
                        DrawLine(drawList,
                            position + point.X * localHalfX + point.Y * localHalfY - localHalfZ,
                            position + point.X * localHalfX + point.Y * localHalfY + localHalfZ,
                            thickness, color);
                    }
                    break;
                }
            case LightType.PointLight:
                {
                    float radius = HitTestRadius * 0.55f;
                    DrawCircle(drawList, position, localX, localY, radius, thickness, color);
                    DrawCircle(drawList, position, localY, localZ, radius, thickness, color);
                    DrawCircle(drawList, position, localZ, localX, radius, thickness, color);

                    if(isSelected)
                    {
                        DrawCircle(drawList, position, localX, localY, range, 2.0f, color);
                        DrawCircle(drawList, position, localY, localZ, range, 2.0f, color);
                        DrawCircle(drawList, position, localZ, localX, range, 2.0f, color);
                    }
                    break;
                }
            case LightType.SpotLight:
                {
                    if(isSelected)
                    {
                        DrawCone(drawList, transform, 0.5f * float.DegreesToRadians(spotAngle), range, 2.0f, color);
                        DrawCone(drawList, transform, 0.5f * float.DegreesToRadians(spotAngle + falloffAngle),
                                 range, 1.0f, color with { W = color.W * 0.4f });
                    }
                    else
                    {
                        DrawCone(drawList, transform, 0.5f * float.DegreesToRadians(spotAngle),
                                 HitTestRadius * 0.85f, 1.0f, color);
                    }
                    break;
                }
            case LightType.FlatLight:
                {
                    var localHalfX = localX * 0.5f;
                    var localHalfY = localY * 0.5f;

                    DrawQuad(drawList, position, localHalfX, localHalfY, thickness, color);
                    DrawLine(drawList, position, position + Vector3.Normalize(localZ) * HitTestRadius, thickness, color);

                    if(isSelected)
                    {
                        var skewVector = Vector3.Normalize(localX) * range * MathF.Tan(float.DegreesToRadians(flatSkew.Y)) -
                                         Vector3.Normalize(localY) * range * MathF.Tan(float.DegreesToRadians(flatSkew.X));
                        Vector3 farSide = position + localZ * range + skewVector;

                        DrawQuad(drawList, farSide, localHalfX, localHalfY, 2.0f, color);

                        DrawLine(drawList, position + localHalfX + localHalfY, farSide + localHalfX + localHalfY, 2.0f, color);
                        DrawLine(drawList, position + localHalfX - localHalfY, farSide + localHalfX - localHalfY, 2.0f, color);
                        DrawLine(drawList, position - localHalfX - localHalfY, farSide - localHalfX - localHalfY, 2.0f, color);
                        DrawLine(drawList, position - localHalfX + localHalfY, farSide - localHalfX + localHalfY, 2.0f, color);
                    }
                    break;
                }
        }
    }

    private void DrawQuad(ImDrawListPtr drawList, Vector3 center, Vector3 localHalfX, Vector3 localHalfY, float thickness, Vector4 color)
    {
        DrawLine(drawList, center + localHalfX + localHalfY, center + localHalfX - localHalfY, thickness, color);
        DrawLine(drawList, center + localHalfX - localHalfY, center - localHalfX - localHalfY, thickness, color);
        DrawLine(drawList, center - localHalfX - localHalfY, center - localHalfX + localHalfY, thickness, color);
        DrawLine(drawList, center - localHalfX + localHalfY, center + localHalfX + localHalfY, thickness, color);
    }
    private void DrawCircle(ImDrawListPtr drawList, Vector3 centerPoint, Vector3 axisOne, Vector3 axisTwo, float radius, float thickness, Vector4 color)
    {
        const int segmentCount = 64;
        for(int i = 0; i <= segmentCount; i++)
        {
            float angleRads = (float)i / segmentCount * MathF.Tau;
            var point = centerPoint + (MathF.Cos(angleRads) * axisOne + MathF.Sin(angleRads) * axisTwo) * radius;
            if(_gameGui.WorldToScreen(point, out var screenPos, out _))
                drawList.PathLineTo(screenPos);
        }
        drawList.PathStroke(ImGui.GetColorU32(color), thickness);
        drawList.PathClear();
    }
    private void DrawLine(ImDrawListPtr drawList, Vector3 startPoint, Vector3 endPoint, float thickness, Vector4 color)
    {
        if(_gameGui.WorldToScreen(startPoint, out var startScreenPos, out _) &&
           _gameGui.WorldToScreen(endPoint, out var endScreenPos, out _))
            drawList.AddLine(startScreenPos, endScreenPos, ImGui.GetColorU32(color), thickness);
    }
    private void DrawCone(ImDrawListPtr drawList, Matrix4x4 transform, float angleRadians, float height, float thickness, Vector4 color)
    {
        const int slices = 4;
        const int spokes = 4;
        Vector3 localX = transform.X.AsVector3();
        Vector3 localY = transform.Y.AsVector3();
        var localOrigin = transform.Translation;
        var localHeightDirection = transform.Z.AsVector3() * height;
        float tanAngle = MathF.Tan(angleRadians);

        static float SliceRatio(int slice, int count) => MathF.Pow(200.0f, (float)(slice + 1) / count - 1.0f);

        for(int slice = 0; slice < slices; slice++)
        {
            float ratio = SliceRatio(slice, slices);
            DrawCircle(drawList, localOrigin + localHeightDirection * ratio, localX, localY, height * ratio * tanAngle, thickness, color);
        }

        for(int spoke = 0; spoke < spokes; spoke++)
        {
            float angleRads = (float)spoke / spokes * MathF.Tau;
            Vector3 lastEnd = localOrigin;
            for(int slice = 0; slice < slices; slice++)
            {
                float ratio = SliceRatio(slice, slices);
                var sliceCenter = localOrigin + localHeightDirection * ratio;
                var endPoint = sliceCenter + (MathF.Cos(angleRads) * localX + MathF.Sin(angleRads) * localY) * height * ratio * tanAngle;
                DrawLine(drawList, lastEnd, endPoint, thickness, color);
                lastEnd = endPoint;
            }
        }
    }

    // UI State
    //

    private class OverlayUIState(PosingConfiguration configuration, bool isTrackingGizmo = false, bool multiEntitySelected = false)
    {
        public bool MultiEntitySelected = multiEntitySelected;
        public bool PopupOpen = ImGui.IsPopupOpen(BoneSelectPopupName);
        public bool UsingGizmo = ImGuizmo.IsUsing() && isTrackingGizmo;
        public bool HoveringGizmo = ImGuizmo.IsOver();
        public bool AnyActive = ImGui.IsAnyItemActive();
        public bool AnyWindowHovered = ImGui.IsWindowHovered(ImGuiHoveredFlags.AnyWindow);
        public bool UserDisablingSkeleton = InputManagerService.ActionKeysPressed(InputAction.Posing_DisableSkeleton);
        public bool UserDisablingGizmo = InputManagerService.ActionKeysPressed(InputAction.Posing_DisableGizmo);
        public bool UserHidingOverlay = InputManagerService.ActionKeysPressed(InputAction.Posing_HideOverlay);


        public bool AnythingBusy => PopupOpen || UsingGizmo || AnyActive || AnyWindowHovered;

        public bool AnyClickableHovered = false;
        public bool AnyClickableClicked = false;

        public bool DrawSkeletonLines => !UserHidingOverlay && configuration.ShowSkeletonLines && (!UsingGizmo || !configuration.HideSkeletonWhenGizmoActive);
        public bool DrawSkeletonDots => !UserHidingOverlay && (!UsingGizmo || !configuration.HideSkeletonWhenGizmoActive);
        public bool SkeletonLinesEnabled => !PopupOpen && !UsingGizmo && !UserDisablingSkeleton;
        public bool SkeletonDotsEnabled => !PopupOpen && !UsingGizmo && !UserDisablingSkeleton;
        public bool SkeletonInputEnabled => !AnythingBusy && DrawSkeletonDots && SkeletonDotsEnabled;

        public bool DrawGizmo => !UserHidingOverlay && !(configuration.HideGizmoWhenAdvancedPosingOpen && UIManager.IsPosingGraphicalWindowOpen);
        public bool GizmoEnabled => !PopupOpen && !AnyClickableClicked && !AnyClickableHovered && !UserDisablingGizmo;
    }

    public class OverlayItem
    {
        public enum OverlayItemKind
        {
            Actor, Light, Bone, ModelTransform, Transformable,

            IsEntity = Actor | Light | Transformable | ModelTransform,
        }

        public OverlayItemKind Kind;
        public string DisplayName = string.Empty;

        public Vector2 ScreenPosition;
        public Vector2? ParentScreenPosition;

        public float Size;
        public bool CurrentlySelected;
        public bool CurrentlyHovered;
        public bool WasClicked;

        public uint NormalColor;
        public uint HoveredColor;
        public uint SelectedColor;
        public uint? OverrideLineColor;

        public ITransformable? Transformable;

        public PosingSelectionType? BoneOrModelItem;
        public Entity? Entity;
        public Action<OverlayItem, bool>? OnClick;
    }
}

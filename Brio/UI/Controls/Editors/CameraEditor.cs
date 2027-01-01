using System.Collections.Generic;
using System.Linq;
using System;
using Brio.Capabilities.Camera;
using Brio.Config;
using Brio.Core;
using Brio.Entities.Actor;
using Brio.Entities.World;
using Brio.Entities.WorldObjects;
using Brio.Files;
using Brio.Game.Actor.Extensions;
using Brio.Game.Cutscene;
using Brio.Game.WorldObjects;
using Brio.Input;
using Brio.Services;
using Brio.UI.Controls.Stateless;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using System.IO;
using System.Numerics;

namespace Brio.UI.Controls.Editors;

public static class CameraEditor
{
    // "Face this camera": like the game's Face Camera button. Click and the ticked
    // actors turn their head and eyes to where this camera is right now.
    // Right-click (or the little arrow) to pick which actors.
    private static void DrawFaceCameraButton(global::Brio.Game.Camera.VirtualCamera camera)
    {
        var service = global::Brio.Game.Actor.FaceCameraService.Instance;
        if(service is null)
            return;

        if(ImBrio.FontIconButton("faceCamera", FontAwesomeIcon.Eye, "Face this camera\n(right-click to choose who)"))
            service.FaceCamera(camera);

        if(ImGui.IsItemClicked(ImGuiMouseButton.Right))
            ImGui.OpenPopup("face_camera_popup");

        ImGui.SameLine(0, 2);

        if(ImBrio.FontIconButton("faceCameraWho", FontAwesomeIcon.CaretDown, "Choose who faces the camera"))
            ImGui.OpenPopup("face_camera_popup");

        using var popup = ImRaii.Popup("face_camera_popup");
        if(!popup.Success)
            return;

        ImGui.TextDisabled("Who faces the camera?");
        ImGui.Separator();

        bool any = false;
        foreach(var (actor, _) in service.GetActors())
        {
            any = true;
            bool included = service.IsIncluded(actor);
            if(ImBrio.Checkbox($"{actor.FriendlyName}###face_{actor.GameObject.GameObjectId}", ref included))
                service.SetIncluded(actor, included);
        }

        if(!any)
            ImGui.TextDisabled("No characters yet.");

        ImGui.Separator();

        if(ImGui.SmallButton("All"))
            service.SetAllIncluded(true);
        ImGui.SameLine();
        if(ImGui.SmallButton("None"))
            service.SetAllIncluded(false);

        ImGui.Spacing();
        ImGui.TextDisabled("What turns to the camera?");
        ImGui.Separator();

        DrawPartCheckbox(service, "Eyes", global::Brio.Game.Posing.FaceCameraParts.Eyes);
        ImGui.SameLine();
        DrawPartCheckbox(service, "Head", global::Brio.Game.Posing.FaceCameraParts.Head);
        DrawPartCheckbox(service, "Chest", global::Brio.Game.Posing.FaceCameraParts.Chest);
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("Turns the upper body (spine), chest included");
        ImGui.SameLine();
        DrawPartCheckbox(service, "Waist", global::Brio.Game.Posing.FaceCameraParts.Waist);
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("Turns the hips/waist for more range");

        ImGui.Spacing();
        float strength = service.Strength * 100f;
        ImGui.SetNextItemWidth(160 * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale);
        if(ImBrio.FillSlider("Strength###face_strength", ref strength, 10f, 100f, "%.0f%%"))
            service.Strength = strength / 100f;
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("How far they turn toward the camera. Lower looks more natural.");

        bool follow = service.Follow;
        if(ImBrio.Checkbox("Keep following###face_follow", ref follow))
            service.Follow = follow;
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("On: like the game's Face Camera, they smoothly keep looking at the camera (or the actor)\nas it moves. Off: they turn once, then hold still, so you can tweak the head and eyes freely.");

        ImGui.Separator();
        ImGui.Spacing();

        if(ImGui.Button("Face this camera"))
        {
            service.FaceCamera(camera);
            ImGui.CloseCurrentPopup();
        }
        ImGui.SameLine();
        if(ImGui.Button("Stop facing"))
        {
            service.StopFacing();
            ImGui.CloseCurrentPopup();
        }

        // Look at another actor instead (couples, groups talking to each other).
        ImGui.Spacing();
        ImGui.TextDisabled("Or look at an actor:");
        ImGui.Separator();
        bool anyTarget = false;
        foreach(var (actor, _) in service.GetActors())
        {
            anyTarget = true;
            if(ImGui.Button($"{actor.FriendlyName}###look_at_{actor.GameObject.GameObjectId}"))
            {
                service.FaceActor(actor);
                ImGui.CloseCurrentPopup();
            }
            if(ImGui.IsItemHovered())
                ImGui.SetTooltip($"The ticked actors turn to look at {actor.FriendlyName}'s face\n(using the same parts and strength as above).");
        }
        if(!anyTarget)
            ImGui.TextDisabled("No characters yet.");

        // Two actors looking at each other (couples, conversations).
        var actors = service.GetActors().Select(x => x.Actor).ToList();
        if(actors.Count >= 2)
        {
            ImGui.Spacing();
            ImGui.TextDisabled("Or two look at each other:");
            ImGui.Separator();
            s_pairA = Math.Clamp(s_pairA, 0, actors.Count - 1);
            s_pairB = Math.Clamp(s_pairB, 0, actors.Count - 1);
            if(s_pairA == s_pairB)
                s_pairB = (s_pairA + 1) % actors.Count;
            float w = (ImGui.GetContentRegionAvail().X - ImGui.CalcTextSize(" and ").X - 8f) / 2f;
            ImGui.SetNextItemWidth(Math.Max(80f, w));
            DrawActorCombo("###pair_a", actors, ref s_pairA);
            ImGui.SameLine();
            ImGui.TextUnformatted("and");
            ImGui.SameLine();
            ImGui.SetNextItemWidth(Math.Max(80f, w));
            DrawActorCombo("###pair_b", actors, ref s_pairB);
            using(ImRaii.Disabled(s_pairA == s_pairB))
            {
                if(ImGui.Button("Look at each other###pair_go", new Vector2(-1, 0)))
                {
                    service.LookAtEachOther(actors[s_pairA], actors[s_pairB]);
                    ImGui.CloseCurrentPopup();
                }
            }
            if(ImGui.IsItemHovered())
                ImGui.SetTooltip("Both turn to look at each other's faces, smoothly\n(using the same parts and strength as above).");
        }
    }

    private static int s_pairA, s_pairB = 1;

    private static void DrawActorCombo(string id, List<global::Brio.Entities.Actor.ActorEntity> actors, ref int index)
    {
        using var combo = ImRaii.Combo(id, actors[index].FriendlyName);
        if(!combo.Success)
            return;
        for(int i = 0; i < actors.Count; i++)
            if(ImGui.Selectable($"{actors[i].FriendlyName}###{id}_{i}", i == index))
                index = i;
    }

    private static void DrawPartCheckbox(global::Brio.Game.Actor.FaceCameraService service, string label, global::Brio.Game.Posing.FaceCameraParts part)
    {
        bool on = service.IsPartIncluded(part);
        if(ImBrio.Checkbox($"{label}###face_part_{label}", ref on))
            service.SetPartIncluded(part, on);
    }

    // Switch this camera between a Brio (orbit) camera and a free camera.
    /// <summary>BillyBrio: the camera lock (click cycles Unlocked / Soft / Hard, right-click picks one).</summary>
    private static void DrawLockButton(BrioCameraCapability capability)
    {
        var cam = capability.CameraEntity;
        var lockIcon = cam.IsLocked ? FontAwesomeIcon.Lock : FontAwesomeIcon.Unlock;
        using(ImRaii.PushColor(ImGuiCol.Text, new Vector4(1f, 0.55f, 0.55f, 1f), cam.HardLocked))
        {
            if(ImBrio.ToggelFontIconButton("camera_editor_lock", lockIcon, new Vector2(25, 0), cam.IsLocked, tooltip: cam.LockTooltip + "\nRight-click to pick a lock."))
                cam.CycleLock();
        }
        using(var popup = ImRaii.ContextPopupItem("camera_editor_lock_popup"))
        {
            if(popup.Success)
            {
                if(ImGui.MenuItem("Unlocked###camera_editor_unlock", "", !cam.IsLocked))
                {
                    cam.IsLocked = false; cam.HardLocked = false;
                }
                if(ImGui.MenuItem("Soft lock (can't move)###camera_editor_softlock", "", cam.IsLocked && !cam.HardLocked))
                {
                    cam.IsLocked = true; cam.HardLocked = false;
                }
                if(ImGui.MenuItem("Hard lock (no changes at all)###camera_editor_hardlock", "", cam.HardLocked))
                {
                    cam.IsLocked = true; cam.HardLocked = true;
                }
            }
        }
        ImBrio.VerticalSeparator(24);
    }

    private static void DrawCameraModeSwitch(BrioCameraCapability capability)
    {
        var manager = global::Brio.Game.Camera.VirtualCameraManager.Instance;
        var entity = capability.CameraEntity;
        if(manager is null || entity.VirtualCamera.IsCutsceneCamera)
            return;

        bool isFree = entity.VirtualCamera.IsFreeCamera;
        if(ImBrio.FontIconButton("cameraModeSwitch", isFree ? FontAwesomeIcon.CameraRetro : FontAwesomeIcon.Video,
            isFree ? "Switch to a Brio Camera (orbits around a point)" : "Switch to a Free Camera (fly anywhere)"))
        {
            manager.SetFreeCamera(entity, !isFree);
        }
        ImGui.SameLine();
        if(ImBrio.FontIconButton("cameraClipMove", FontAwesomeIcon.Film, "Camera moves and clips\nPush in, slide, circle around your character, or glide through views you saved."))
            global::Brio.UI.UIManager.Instance.ToggleClipWindow();
    }

    // "Preview camera": the camera a project's preview picture is taken through.
    private static void DrawPreviewCameraToggle(global::Brio.Game.Camera.VirtualCamera camera)
    {
        var manager = global::Brio.Game.Camera.VirtualCameraManager.Instance;
        if(manager is null)
            return;

        bool isPreviewCamera = manager.IsPreviewCamera(camera);
        if(ImBrio.ToggelFontIconButton("previewCamera", FontAwesomeIcon.Image, new Vector2(0, 0), isPreviewCamera,
            tooltip: isPreviewCamera
                ? "Project preview pictures are taken through this camera (click to go back to the camera you're looking through)"
                : "Use this camera for the project's preview picture"))
        {
            manager.TogglePreviewCamera(camera);
        }
    }

    public unsafe static void DrawFreeCam(string id, BrioCameraCapability capability)
    {
        var camera = capability.VirtualCamera;
        bool anyActiveThisFrame = false;

        using(ImRaii.PushId(id))
        {
            if(capability.CameraEntity.HardLocked)
                ImGui.TextColored(new Vector4(1f, 0.55f, 0.55f, 1f), "Hard locked: unlock this camera to change it.");
            DrawLockButton(capability); // outside the greyed-out part, so you can always unlock
            ImGui.SameLine();
            using(ImRaii.Disabled(!capability.IsAllowed || capability.CameraEntity.HardLocked))
            {
                var width = -ImGui.CalcTextSize("XxxxxX").X;

                if(ImBrio.ToggelFontIconButton("portraitMode", FontAwesomeIcon.Mobile, new Vector2(0, 0), camera.IsPortraitMode, tooltip: "Portrait Mode"))
                {
                    camera.TogglePortraitMode();
                    capability.Snapshot();
                }

                ImGui.SameLine();
                DrawFaceCameraButton(camera);
                ImGui.SameLine();
                DrawPreviewCameraToggle(camera);
                ImGui.SameLine();
                DrawCameraModeSwitch(capability);

                ImBrio.VerticalSeparator(24);

                if(ImBrio.ToggelFontIconButton("save", FontAwesomeIcon.BookBookmark, new Vector2(25, 0), false, tooltip: "Camera Presets"))
                {
                    ImGui.OpenPopup($"DrawPresetPopup");
                }

                FileUIHelpers.DrawPresetPopup(PresetType.Camera, capability.Entity);

                ImBrio.VerticalSeparator(24);

                if(ImBrio.FontIconButton("undo", FontAwesomeIcon.Reply, "Undo", capability.CanUndo) || InputManagerService.ActionKeysPressedOnce(InputAction.Posing_Undo, capability.CanUndo, "camera"))
                {
                    capability.Undo();
                }

                ImGui.SameLine();

                if(ImBrio.FontIconButton("redo", FontAwesomeIcon.Share, "Redo", capability.CanRedo) || InputManagerService.ActionKeysPressedOnce(InputAction.Posing_Redo, capability.CanRedo, "camera"))
                {
                    capability.Redo();
                }

                ImGui.SameLine();

                ImBrio.CompareEye("compare", capability.CanCompare, capability.IsShowingBefore, capability.ToggleBefore, capability.CompareFromHere);

                ImBrio.VerticalSeparator(24);

                if(ImBrio.ToggelFontIconButton("EnableMovement", FontAwesomeIcon.Walking, new Vector2(25, 0), camera.FreeCamValues.IsMovementEnabled, tooltip: camera.FreeCamValues.IsMovementEnabled ?
                    "Disable Free-Cam Movement" : "Enable Free-Cam Movement"))
                {
                    camera.FreeCamValues.IsMovementEnabled = !camera.FreeCamValues.IsMovementEnabled;
                }

                ImGui.SameLine();

                using(ImRaii.Disabled(camera.FreeCamValues.IsMovementEnabled == false))
                {
                    if(ImBrio.ToggelFontIconButton("LateralMovement", FontAwesomeIcon.SolarPanel, new Vector2(25, 0), camera.FreeCamValues.Move2D, tooltip: "Lateral Movement"))
                    {
                        camera.FreeCamValues.Move2D = !camera.FreeCamValues.Move2D;
                        capability.Snapshot();
                    }
                }

                //

                using(ImRaii.Disabled(camera.Position == camera.SpawnPosition))
                    if(ImBrio.SeparatorTextButton("Transform", FontAwesomeIcon.Undo, "Reset Transform"))
                    {
                        camera.Position = camera.SpawnPosition;
                        capability.Snapshot();
                    }

                ImBrio.VerticalPadding(2);

                Vector3 pos = camera.Position;
                (var panyActive1, var pdidChange1) = ImBrio.DragFloat3($"###_transformPosition_2", ref pos, 0.001f, FontAwesomeIcon.ArrowsUpDownLeftRight, "Position Offset", enableExpanded: false);
                if(pdidChange1)
                    camera.Position = pos;
                anyActiveThisFrame |= panyActive1;

                //

                ImBrio.Icon(FontAwesomeIcon.ArrowsSpin);
                ImGui.SameLine();
                ImGui.SetNextItemWidth(width);

                var rotation = camera.Rotation;
                (var panyActive2, var pdidChange2) = ImBrio.DragFloat2V3("###Pan", ref rotation, -360, 360, false, 0.001f, Vector2.Zero, "Pan");
                if(pdidChange2)
                    camera.Rotation = rotation;
                anyActiveThisFrame |= panyActive2;

                //

                DrawCameraActorSelect(capability);

                //

                var usual = capability._configurationService.Configuration.Interface;
                using(ImRaii.Disabled(!camera.IsOverridden && camera.FreeCamValues.MovementSpeed == usual.DefaultFreeCameraMovementSpeed && camera.FreeCamValues.MouseSensitivity == usual.DefaultFreeCameraMouseSensitivity))
                    if(ImBrio.SeparatorTextButton("Properties", FontAwesomeIcon.Undo, "Reset to Default"))
                    {
                        camera.FoV = 0f;
                        camera.PivotRotation = camera.LevelPivot;
                        camera.FreeCamValues.MovementSpeed = capability._configurationService.Configuration.Interface.DefaultFreeCameraMovementSpeed;
                        camera.FreeCamValues.MouseSensitivity = capability._configurationService.Configuration.Interface.DefaultFreeCameraMouseSensitivity;
                        capability.Snapshot();
                    }

                //

                ImBrio.Icon(FontAwesomeIcon.Panorama);
                ImGui.SameLine();
                ImBrio.AttachToolTip("FOV");

                float fov = camera.FoV;
                ImBrio.CenterNextElementWithPadding(5);
                (var fovDidChange, var fovAnyActive) = ImBrio.SliderAngle("###fov", ref fov, -44, 120, "%.2f", ImGuiSliderFlags.AlwaysClamp, toolTip: "FOV");
                if(fovDidChange)
                    camera.FoV = fov;
                anyActiveThisFrame |= fovAnyActive;

                ImGui.SameLine();

                if(ImBrio.FontIconButtonRight("resetFoV", FontAwesomeIcon.Undo, 1f, "Reset", fov != 0))
                {
                    camera.FoV = 0f;
                    capability.Snapshot();
                }

                //

                ImBrio.Icon(FontAwesomeIcon.CameraRotate);
                ImGui.SameLine();
                ImBrio.AttachToolTip("Pivot");

                ImBrio.CenterNextElementWithPadding(5);

                float pivoRotation = camera.PivotRotation;
                (var pivotDidChange, var pivotAnyActive) = ImBrio.SliderAngle("###rotation", ref pivoRotation, -180, 180, "%.2f", ImGuiSliderFlags.AlwaysClamp, toolTip: "Pivot");
                if(pivotDidChange)
                    camera.PivotRotation = pivoRotation;
                anyActiveThisFrame |= pivotAnyActive;

                ImGui.SameLine();

                if(ImBrio.FontIconButtonRight("resetRotation", FontAwesomeIcon.Undo, 1f, "Reset", pivoRotation != camera.LevelPivot))
                {
                    camera.PivotRotation = camera.LevelPivot;
                    capability.Snapshot();
                }

                //

                ImBrio.Icon(FontAwesomeIcon.Walking);
                ImGui.SameLine();
                ImBrio.AttachToolTip("Movement Speed");

                ImBrio.CenterNextElementWithPadding(5);

                float moveSpeed = camera.FreeCamValues.MovementSpeed;
                (var moveSpeedDidChange, var moveSpeedAnyActive) = ImBrio.SliderFloat("##MovementSpeed", ref moveSpeed, 0.005f, 0.3f, "%.4f", ImGuiSliderFlags.AlwaysClamp, step: 0.001f, toolTip: "Movement Speed");
                if(moveSpeedDidChange)
                    camera.FreeCamValues.MovementSpeed = moveSpeed;
                anyActiveThisFrame |= moveSpeedAnyActive;

                ImGui.SameLine();

                if(ImBrio.FontIconButtonRight("resetMovementSpeed", FontAwesomeIcon.Undo, 1f, "Reset Movement Speed", moveSpeed != capability._configurationService.Configuration.Interface.DefaultFreeCameraMovementSpeed))
                {
                    camera.FreeCamValues.MovementSpeed = capability._configurationService.Configuration.Interface.DefaultFreeCameraMovementSpeed;
                    capability.Snapshot();
                }

                //

                ImBrio.Icon(FontAwesomeIcon.Mouse);
                ImGui.SameLine();
                ImBrio.AttachToolTip("Mouse Sensitivity");

                ImBrio.CenterNextElementWithPadding(5);

                float mouseSpeed = camera.FreeCamValues.MouseSensitivity;
                (var mouseSpeedDidChange, var mouseSpeedAnyActive) = ImBrio.SliderFloat("##MouseSensitivity", ref mouseSpeed, 0.001f, 0.2f, "%.4f", ImGuiSliderFlags.AlwaysClamp, step: 0.001f, toolTip: "Mouse Sensitivity");
                if(mouseSpeedDidChange)
                    camera.FreeCamValues.MouseSensitivity = mouseSpeed;
                anyActiveThisFrame |= mouseSpeedAnyActive;

                ImGui.SameLine();

                if(ImBrio.FontIconButtonRight("resetMouseSensitivity", FontAwesomeIcon.Undo, 1f, "Reset Mouse Sensitivity", mouseSpeed != capability._configurationService.Configuration.Interface.DefaultFreeCameraMouseSensitivity))
                {
                    camera.FreeCamValues.MouseSensitivity = capability._configurationService.Configuration.Interface.DefaultFreeCameraMouseSensitivity;
                    capability.Snapshot();
                }

                ImBrio.SeparatorText("Advanced");

                var delimit = camera.FreeCamValues.DelimitAngle;
                if(ImBrio.Checkbox("Delimit Camera Angle", ref delimit))
                {
                    camera.FreeCamValues.DelimitAngle = delimit;
                    capability.Snapshot();
                }
            }
        }

        capability.TrackEdit(anyActiveThisFrame);
    }

    public unsafe static void DrawBrioCam(string id, BrioCameraCapability capability)
    {
        var camera = capability.VirtualCamera;
        bool anyActiveThisFrame = false;

        using(ImRaii.PushId(id))
        {
            if(capability.CameraEntity.HardLocked)
                ImGui.TextColored(new Vector4(1f, 0.55f, 0.55f, 1f), "Hard locked: unlock this camera to change it.");
            DrawLockButton(capability); // outside the greyed-out part, so you can always unlock
            ImGui.SameLine();
            using(ImRaii.Disabled(!capability.IsAllowed || capability.CameraEntity.HardLocked))
            {
                if(camera is not null)
                {
                    var width = -ImGui.CalcTextSize("XxxxxX").X;

                    if(ImBrio.ToggelFontIconButton("portraitMode", FontAwesomeIcon.Mobile, new Vector2(0, 0), camera.IsPortraitMode, tooltip: "Portrait Mode"))
                    {
                        camera.TogglePortraitMode();
                        capability.Snapshot();
                    }

                    ImGui.SameLine();
                    DrawFaceCameraButton(camera);
                    ImGui.SameLine();
                    DrawPreviewCameraToggle(camera);
                    ImGui.SameLine();
                    DrawCameraModeSwitch(capability);

                    ImBrio.VerticalSeparator(24);

                    if(ImBrio.ToggelFontIconButton("save", FontAwesomeIcon.BookBookmark, new Vector2(25, 0), false, tooltip: "Camera Presets"))
                    {
                        ImGui.OpenPopup("DrawPresetPopup");
                    }

                    FileUIHelpers.DrawPresetPopup(PresetType.Camera, capability.Entity);

                    ImBrio.VerticalSeparator(24);

                    if(ImBrio.FontIconButton("undo", FontAwesomeIcon.Reply, "Undo", capability.CanUndo) || InputManagerService.ActionKeysPressedOnce(InputAction.Posing_Undo, capability.CanUndo, "camera"))
                    {
                        capability.Undo();
                    }

                    ImGui.SameLine();

                    if(ImBrio.FontIconButton("redo", FontAwesomeIcon.Share, "Redo", capability.CanRedo) || InputManagerService.ActionKeysPressedOnce(InputAction.Posing_Redo, capability.CanRedo, "camera"))
                    {
                        capability.Redo();
                    }

                    ImGui.SameLine();

                    ImBrio.CompareEye("compare", capability.CanCompare, capability.IsShowingBefore, capability.ToggleBefore, capability.CompareFromHere);

                    //

                    using(ImRaii.Disabled(camera.PositionOffset == Vector3.Zero))
                        if(ImBrio.SeparatorTextButton("Transform", FontAwesomeIcon.Undo, "Reset Transform"))
                        {
                            camera.PositionOffset = Vector3.Zero;
                            capability.Snapshot();
                        }

                    ImBrio.VerticalPadding(2);

                    using(ImRaii.Disabled(true))
                    {
                        var position = camera.RealPosition;
                        (var panyActive, var pdidChange) = ImBrio.DragFloat3($"###_transformPosition_1", ref position, 0.01f, FontAwesomeIcon.ArrowsToCircle, "Absolute Position", enableExpanded: false);
                    }

                    ImBrio.VerticalPadding(2);

                    {
                        Vector3 pos = camera.PositionOffset;
                        (var panyActive, var pdidChange) = ImBrio.DragFloat3($"###_transformPosition_2", ref pos, 0.001f, FontAwesomeIcon.ArrowsUpDownLeftRight, "Position Offset", enableExpanded: false);

                        if(pdidChange)
                        {
                            camera.PositionOffset = pos;
                        }
                        anyActiveThisFrame |= panyActive;
                    }

                    //

                    DrawCameraActorSelect(capability);

                    //

                    using(ImRaii.Disabled(!camera.IsOverridden))
                        if(ImBrio.SeparatorTextButton("Properties", FontAwesomeIcon.Undo, "Reset to Default"))
                        {
                            camera.Zoom = 2.5f;
                            camera.FoV = 0f;
                            camera.PivotRotation = camera.LevelPivot;
                            capability.Snapshot();
                        }

                    //

                    ImBrio.Icon(FontAwesomeIcon.ArrowsUpDownLeftRight);
                    ImGui.SameLine();
                    ImBrio.AttachToolTip("Zoom");

                    float zoom = camera.Zoom;
                    ImBrio.CenterNextElementWithPadding(5);
                    (var zoomDidChange, var zoomAnyActive) = ImBrio.SliderFloat("###zoom", ref zoom, camera.BrioCamera->Camera.MaxDistance, camera.BrioCamera->Camera.MinDistance, "%.2f", ImGuiSliderFlags.AlwaysClamp, toolTip: "Zoom");
                    if(zoomDidChange)
                        camera.Zoom = zoom;
                    anyActiveThisFrame |= zoomAnyActive;

                    ImGui.SameLine();

                    if(ImBrio.FontIconButtonRight("resetZoom", FontAwesomeIcon.Undo, 1f, "Reset", zoom != 2.5))
                    {
                        camera.Zoom = 2.5f;
                        capability.Snapshot();
                    }

                    //

                    ImBrio.Icon(FontAwesomeIcon.Panorama);
                    ImGui.SameLine();
                    ImBrio.AttachToolTip("FOV");

                    float fov = camera.FoV;
                    ImBrio.CenterNextElementWithPadding(5);
                    (var fovDidChange, var fovAnyActive) = ImBrio.SliderAngle("###fov", ref fov, -44, 120, "%.2f", ImGuiSliderFlags.AlwaysClamp, toolTip: "FOV");
                    if(fovDidChange)
                        camera.FoV = fov;
                    anyActiveThisFrame |= fovAnyActive;

                    ImGui.SameLine();

                    if(ImBrio.FontIconButtonRight("resetFoV", FontAwesomeIcon.Undo, 1f, "Reset", fov != 0))
                    {
                        camera.FoV = 0f;
                        capability.Snapshot();
                    }

                    //

                    ImBrio.Icon(FontAwesomeIcon.CameraRotate);
                    ImGui.SameLine();
                    ImBrio.AttachToolTip("Pivot");

                    ImBrio.CenterNextElementWithPadding(5);

                    float pivotRotation = camera.PivotRotation;
                    (var pivotDidChange, var pivotAnyActive) = ImBrio.SliderAngle("###rotation", ref pivotRotation, -180, 180, "%.2f", toolTip: "Pivot");
                    if(pivotDidChange)
                        camera.PivotRotation = pivotRotation;
                    anyActiveThisFrame |= pivotAnyActive;

                    ImGui.SameLine();

                    if(ImBrio.FontIconButtonRight("resetRotation", FontAwesomeIcon.Undo, 1f, "Reset", pivotRotation != camera.LevelPivot))
                    {
                        camera.PivotRotation = camera.LevelPivot;
                        capability.Snapshot();
                    }

                    ///

                    ImBrio.VerticalPadding(2);
                    ImGui.Separator();
                    ImBrio.VerticalPadding(2);

                    ImBrio.Icon(FontAwesomeIcon.UsersViewfinder);
                    ImGui.SameLine();
                    ImBrio.AttachToolTip("Pan");

                    Vector2 pan = camera.Pan;
                    ImBrio.CenterNextElementWithPadding(5);
                    if(ImGui.DragFloat2("###pan", ref pan, 0.001f))
                        camera.Pan = pan;
                    anyActiveThisFrame |= ImGui.IsItemActive();
                    ImBrio.AttachToolTip("Pan");

                    //

                    ImBrio.Icon(FontAwesomeIcon.ArrowsSpin);
                    ImGui.SameLine();
                    ImBrio.AttachToolTip("Angle");

                    Vector2 angle = camera.Angle;
                    ImBrio.CenterNextElementWithPadding(5);
                    if(ImGui.DragFloat2("###angle", ref angle, 0.001f))
                        camera.Angle = angle;
                    anyActiveThisFrame |= ImGui.IsItemActive();
                    ImBrio.AttachToolTip("Angle");

                    //

                    ImBrio.SeparatorText("Advanced");

                    var disable = camera.DisableCollision;
                    if(ImBrio.Checkbox("Disable Collision", ref disable))
                    {
                        camera.DisableCollision = disable;
                        capability.Snapshot();
                    }

                    ImGui.SameLine();

                    var delimit = camera.DelimitCamera;
                    if(ImBrio.Checkbox("Delimit Camera", ref delimit))
                    {
                        camera.DelimitCamera = delimit;
                        capability.Snapshot();
                    }
                }
            }
        }

        capability.TrackEdit(anyActiveThisFrame);
    }


    public static unsafe void DrawCameraActorSelect(BrioCameraCapability capability)
    {
        var camera = capability.VirtualCamera;

        using(ImRaii.Disabled(!camera.IsSelectingActor && camera.SelectedActorName == "Select an actor to track"))
            if(ImBrio.SeparatorTextButton("Target Entity", FontAwesomeIcon.Undo, "Target Entity"))
            {
                camera.TargetOffset = new Vector3(0);
                camera.SelectedActorName = "Select an actor to track";
                capability.Snapshot();
            }

        using(ImRaii.Disabled(capability._entityManager.SelectedEntity is not ActorEntity))
            if(ImBrio.FontIconButton("recenter_on_selected", FontAwesomeIcon.Bullseye, "Recenter on Selected Actor"))
            {
                var entity = capability._entityManager.SelectedEntity;
                if(entity is ActorEntity actor && actor.GameObject.GetDrawObject<DrawObject>() != null)
                {
                    capability.VirtualCamera.SelectedActorName = $"Selected: [ {actor.FriendlyName} ]";
                    camera.TargetOffset = (actor.GameObject.GetDrawObject<DrawObject>()->Object.Position - ((GameObject*)actor.GameObject.Address)->Position);
                    capability.Snapshot();
                }
            }

        ImGui.SameLine();

        float btnWidth = ImGui.GetFrameHeight();

        ImGui.SetNextItemWidth(-float.Epsilon);
        if(ImGui.BeginCombo($"###CameraContainerActorsWidget_{capability.Entity.Id}_list", capability.VirtualCamera.SelectedActorName))
        {
            foreach(var value in capability._entityManager.TryGetAllTransformableActors())
            {
                if(ImGui.Selectable($"[ {value.FriendlyName} ]###camera_target_{value.Id}"))
                    FocusCameraOn(capability, value);
            }
            ImGui.EndCombo();
        }
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("Pick an actor (or prop, or light) to point this camera straight at it.\nHandy if you lose someone after moving the camera around.");

        // BillyBrio: frame everyone at once.
        if(ImBrio.FontIconButton("frame_everyone", FontAwesomeIcon.Users, "Frame everyone: moves the camera so all your actors fit in the shot\n(from the side it's already looking from)."))
            FrameEveryone(capability);
        ImGui.SameLine();
        ImGui.TextDisabled("Frame everyone");

        if(LensEditor.Draw(capability, capability.VirtualCamera))
            DrawBlurFocus(capability);
    }

    /// <summary>The game's depth-of-field blur focuses on the GPose target, so pick it here.</summary>
    private static unsafe void DrawBlurFocus(BrioCameraCapability capability)
    {
        if(!global::Brio.Brio.TryGetService<global::Brio.Game.Core.TargetService>(out var targets))
            return;

        ImGui.Spacing();
        var current = targets.GPoseTarget;
        string shown = "Nobody";
        var actors = capability._entityManager.TryGetAllActors().Where(a => !global::Brio.Game.Actor.OverworldHideService.IsClearedActor(a.GameObject)).ToList();
        foreach(var a in actors)
            if(current is not null && a.GameObject.Address == current.Address)
                shown = a.FriendlyName;

        ImBrio.Icon(FontAwesomeIcon.Crosshairs);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(-ImGui.CalcTextSize("XXXXXXXXXX").X);
        using(var combo = ImRaii.Combo("###billybrio_blur_focus", shown))
        {
            if(combo.Success)
            {
                foreach(var a in actors)
                {
                    if(ImGui.Selectable($"{a.FriendlyName}###blur_focus_{a.Id}", current is not null && a.GameObject.Address == current.Address))
                    {
                        targets.GPoseTarget = a.GameObject;
                        Brio.Log.Info($"[Camera] Blur focus (GPose target) is now {(global::Brio.Services.ProblemReport.Who(a.FriendlyName))}.");
                    }
                }
            }
        }
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("Who the game's depth of field keeps sharp: the game focuses its blur on the GPose target.\nTurn the blur on in the game's GPose settings (Enable depth of field), then pick who stays in focus here.");
        ImGui.SameLine();
        ImGui.TextUnformatted("Blur focus");

        var config = capability._configurationService.Configuration.Posing;
        bool follow = config.GPoseTargetChangesWithBrio;
        if(ImBrio.Checkbox("Focus on whoever I select###blur_follow", ref follow))
        {
            config.GPoseTargetChangesWithBrio = follow;
            capability._configurationService.ApplyChange();
        }
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("Selecting an actor in BillyBrio also makes them the GPose target,\nso the blur focus follows whoever you're working on.");
    }

    /// <summary>
    /// Moves the camera (keeping the direction it looks from) so every actor fits in the shot:
    /// a box around everyone's feet and heads, and the distance at which it fits the view.
    /// </summary>
    private static unsafe void FrameEveryone(BrioCameraCapability capability)
    {
        var manager = global::Brio.Game.Camera.VirtualCameraManager.Instance;
        if(manager is null)
            return;

        var points = new List<Vector3>();
        int count = 0;
        foreach(var actor in capability._entityManager.TryGetAllActors())
        {
            if(global::Brio.Game.Actor.OverworldHideService.IsClearedActor(actor.GameObject))
                continue;
            var draw = actor.GameObject.GetDrawObject<DrawObject>();
            if(draw == null || !draw->IsVisible)
                continue;
            Vector3 feet = draw->Object.Position;
            points.Add(feet);
            points.Add(feet + new Vector3(0, 1.8f, 0));
            count++;
        }
        if(count == 0)
            return;

        var min = points[0];
        var max = points[0];
        foreach(var p in points)
        {
            min = Vector3.Min(min, p);
            max = Vector3.Max(max, p);
        }
        var center = (min + max) / 2f;
        float radius = 0f;
        foreach(var p in points)
            radius = MathF.Max(radius, Vector3.Distance(center, p));
        radius += 0.35f; // a little room around everyone

        // How wide the view is: from the camera's projection (the narrower of up/down and sideways).
        float tanHalf = MathF.Tan(MathF.PI / 8f);
        var cameras = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CameraManager.Instance();
        if(cameras != null && cameras->CurrentCamera != null && cameras->CurrentCamera->RenderCamera != null)
        {
            var proj = cameras->CurrentCamera->RenderCamera->ProjectionMatrix;
            float sx = MathF.Abs(proj.M11), sy = MathF.Abs(proj.M22);
            float biggest = MathF.Max(sx, sy);
            if(biggest > 0.01f)
                tanHalf = 1f / biggest;
        }
        float distance = Math.Clamp(radius / MathF.Max(0.05f, tanHalf) * 1.05f, 1.2f, 40f);

        manager.FocusOn(capability.CameraEntity, center, count == 1 ? "everyone (1 actor)" : $"everyone ({count} actors)", distance);
        capability.Snapshot();
    }

    /// <summary>Points the camera straight at an actor, prop or light (centered, a few metres away).</summary>
    private static unsafe void FocusCameraOn(BrioCameraCapability capability, TransformableEntity entity)
    {
        var manager = global::Brio.Game.Camera.VirtualCameraManager.Instance;
        if(manager is null)
            return;

        var point = GetEntityWorldPosition(entity);
        if(entity is ActorEntity)
            point += new Vector3(0, 1.1f, 0); // look at the chest, not the feet

        manager.FocusOn(capability.CameraEntity, point, entity.FriendlyName);
        capability.Snapshot();
    }

    /// <summary>Where an entity actually is in the world (Brio moves things by their model).</summary>
    private static unsafe Vector3 GetEntityWorldPosition(TransformableEntity entity)
    {
        if(entity is ActorEntity actorEntity)
        {
            var draw = actorEntity.GameObject.GetDrawObject<DrawObject>();
            return draw != null ? draw->Object.Position : actorEntity.GameObject.Position;
        }

        if(entity is WorldObjectEntity worldObjectEntity && worldObjectEntity.GameBgObject.ObjectType == WorldObjectType.BgObject)
        {
            var bgo = (BgObject*)worldObjectEntity.GameBgObject.Address;
            if(bgo != null)
                return bgo->DrawObject.Object.Position;
        }

        if(entity is LightEntity lightEntity && lightEntity.GameLight != null)
            return lightEntity.GameLight.GameLight->DrawObject.Object.Position;

        return entity.Transform.Position;
    }

    // TODO FIX (ken) this does not yet work
    private static unsafe Vector3 GetEntityDrawOffset(TransformableEntity entity)
    {
        if(entity is ActorEntity actorEntity)
            return actorEntity.GameObject.GetDrawObject<DrawObject>()->Object.Position - ((GameObject*)actorEntity.GameObject.Address)->Position;

        if(entity is WorldObjectEntity worldObjectEntity && worldObjectEntity.GameBgObject.ObjectType == WorldObjectType.BgObject)
        {
            var bgo = (BgObject*)worldObjectEntity.GameBgObject.Address;

            if(bgo != null)
                return bgo->DrawObject.Object.Position - bgo->Position;
        }

        if(entity is LightEntity lightEntity)
        {
            if(lightEntity.GameLight != null)
                return lightEntity.GameLight.GameLight->DrawObject.Object.Position - lightEntity.GameLight.GameLight->Transform.Position;
        }

        return entity.Transform.Position;
    }

    //
    private static float MaxItemWidth => ImGui.GetContentRegionAvail().X - ImGui.CalcTextSize("XXXXXXXXXXXXXXXXXX").X;
    private static float LabelStart => MaxItemWidth + ImGui.GetCursorPosX() + (ImGui.GetStyle().FramePadding.X * 2f);

    public unsafe static void DrawBrioCutscene(string id, BrioCameraCapability _cameraCapability, CutsceneManager _cutsceneManager, ConfigurationService _configService)
    {
        ImGui.Text("Camera Path ");

        var pathText = _cutsceneManager.LoadedPath;
        ImGui.InputText("##cameraPath", ref pathText, 260, ImGuiInputTextFlags.ReadOnly);

        ImGui.SameLine();

        if(ImGui.Button("Browse"))
        {
            UIManager.Instance.FileDialogManager.OpenFileDialog("Browse for XAT Camera File", "XAT Camera File {.xcp}",
                (success, path) =>
                {
                    // Closing the dialog keeps the one you had.
                    if(success && path.Count > 0 && _cutsceneManager.TryLoadPath(path[0]))
                    {
                        if(Path.GetDirectoryName(path[0]) is { } folderPath)
                        {
                            _configService.Configuration.LastXATPath = folderPath;
                            _configService.Save();
                        }
                    }
                }, 1, _configService.Configuration.LastXATPath, false);
        }

        ImGui.Separator();

        using(ImRaii.Disabled(string.IsNullOrEmpty(_cutsceneManager.LoadedPath)))
        {
            ImBrio.Checkbox("Enable FOV", ref _cutsceneManager.CameraSettings.EnableFOV);

            ImGui.Separator();

            ImGui.Text("Disabling FOV will make for a less accurate Camera, but might");
            ImGui.Text("provide for an easer way to support more character sizes without");
            ImGui.Text("changing the Camera's Scale & Offset!");

            ImGui.Separator();

            ImGui.InputFloat3("Camera Scale", ref _cutsceneManager.CameraSettings.Scale);
            ImGui.InputFloat3("Camera Offset", ref _cutsceneManager.CameraSettings.Offset);

            ImGui.Separator();

            ImBrio.Checkbox("Loop", ref _cutsceneManager.CameraSettings.Loop);

            ImBrio.Checkbox("Hide Brio On Play  (Press 'Shift + B' to Stop Cutscene)", ref _cutsceneManager.CloseWindowsOnPlay);

            ImBrio.Checkbox("###delay_Start", ref _cutsceneManager.DelayStart);
            if(ImGui.IsItemHovered())
                ImGui.SetTooltip("Start Delay");

            ImGui.SameLine();
            ImGui.SetNextItemWidth(MaxItemWidth);

            using(ImRaii.Disabled(_cutsceneManager.DelayStart == false))
            {
                ImGui.InputInt($"###delay_Start_Chek", ref _cutsceneManager.DelayTime, 0, 0);
            }

            ImGui.SameLine();
            ImGui.SetCursorPosX(LabelStart);
            ImGui.Text("Start Delay");

            ImGui.Separator();

            ImBrio.Checkbox("Start All Actors Animations On Play", ref _cutsceneManager.StartAllActorAnimationsOnPlay);

            using(ImRaii.Disabled(_cutsceneManager.StartAllActorAnimationsOnPlay == false))
            {
                ImBrio.Checkbox("###animation_delay_Start", ref _cutsceneManager.DelayAnimationStart);
                if(ImGui.IsItemHovered())
                    ImGui.SetTooltip("Animation Start Delay");

                ImGui.SameLine();
                ImGui.SetNextItemWidth(MaxItemWidth);

                using(ImRaii.Disabled(_cutsceneManager.DelayAnimationStart == false))
                {
                    ImGui.InputInt($"###animation_delay_Start_Chek", ref _cutsceneManager.DelayAnimationTime, 0, 0);
                }

                ImGui.SameLine();
                ImGui.SetCursorPosX(LabelStart);
                ImGui.Text("Animation Delay");
            }

            ImGui.Separator();

            ImGui.Text("The time-scale for the delay functions are in Milliseconds!");
            ImGui.Text("1000 Milliseconds = 1 Second");

            ImGui.Separator();

            var isrunning = _cutsceneManager.IsRunning;
            using(ImRaii.Disabled(isrunning))
            {
                if(ImGui.Button("Play"))
                {
                    _cutsceneManager.StartPlayback();
                }
            }

            ImGui.SameLine();

            using(ImRaii.Disabled(!isrunning))
            {
                if(ImGui.Button("Stop"))
                {
                    _cutsceneManager.StopPlayback();
                }
            }
        }
    }
}

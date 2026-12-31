using System;
using System.Linq;
using Brio.Config;
using Brio.Capabilities.Actor;
using Brio.Capabilities.Posing;
using Brio.Game.Posing;
using System.Collections.Generic;
using Brio.Game.Actor;
using Brio.UI.Controls.Selectors;
using Brio.UI.Controls.Stateless;
using Brio.UI.Widgets.Core;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using System.Numerics;
using static Brio.Game.Actor.ActionTimelineService;

namespace Brio.UI.Widgets.Actor;

public class ActorDynamicPoseWidget(ActorDynamicPoseCapability capability) : Widget<ActorDynamicPoseCapability>(capability)
{
    public override string HeaderName => "Face Control";

    public override WidgetFlags Flags => WidgetFlags.DrawBody;

    private static readonly ActionTimelineSelector _expressionSelector = new("expression_selector") { ExpressionsOnly = true };

    bool eyes = false;
    bool body = false;
    bool head = false;

    bool eyesLock = false;
    bool bodyLock = false;
    bool headLock = false;

    int selected = -1;
    Vector3 cameraVector3;
    int seenExternalChange;
    public override void DrawBody()
    {
        // The camera's "Face this camera" button changed things; show it here.
        if(seenExternalChange != Capability.ExternalChangeVersion)
        {
            seenExternalChange = Capability.ExternalChangeVersion;
            Reset();

            if(Capability.IsEnabled)
            {
                selected = 1; // Position
                var parts = Capability.LastFaceCameraParts;
                eyes = eyesLock = parts.HasFlag(LookAtTargetType.Eyes);
                head = headLock = parts.HasFlag(LookAtTargetType.Head);
                body = bodyLock = parts.HasFlag(LookAtTargetType.Body);
            }
            else
            {
                selected = -1;
            }
        }

        _expressionSelector.DrawAsWindow();

        HandleExpressionSelectorChanges();

        if(Capability.Camera is not null)
            cameraVector3 = Capability.FaceTargetPosition ?? Capability.Camera.RealPosition;

        if(Capability.GameObject.ObjectKind != ObjectKind.Pc)
        {
            ImGui.TextWrapped("Please select a valid actor to use Dynamic Face Control.");
            return;
        }

        if(ImBrio.Button("   Set Expression", FontAwesomeIcon.Grin, new Vector2(ImBrio.GetRemainingWidth() - (28 * ImGuiHelpers.GlobalScale), 24 * ImGuiHelpers.GlobalScale), centerTest: true))
        {
            _expressionSelector.Select(null, false);
            ImGui.OpenPopup("dfc_expression_popup");
        }

        ImGui.SameLine();

        bool hasExpression = Capability.Actor.TryGetCapability<ActionTimelineCapability>(out var actionTimeline)
            && actionTimeline.HasSlotSpeedOverride(ActionTimelineSlots.Facial);

        if(ImBrio.FontIconButtonRight("reset_expression", FontAwesomeIcon.Undo, 1, "Reset Expression", hasExpression))
        {
            if(actionTimeline is not null)
            {
                actionTimeline.ResetSlotSpeedOverride(ActionTimelineSlots.Facial);
                actionTimeline.SlotedBlendAnimation = 604; // this is the emote for "Straight face"
                actionTimeline.BlendTimeline((ushort)actionTimeline.SlotedBlendAnimation);

                actionTimeline.ResetSlotSpeedOverride(ActionTimelineSlots.Facial);
                actionTimeline.SlotedBlendAnimation = 0;
                actionTimeline.BlendTimeline(3);
            }
        }

        using(var popup = ImRaii.Popup("dfc_expression_popup"))
        {
            if(popup.Success)
            {
                _expressionSelector.Draw();
            }
        }

        if(ImBrio.SeparatorTextButton("Dynamic Face Control", FontAwesomeIcon.PowerOff, tooltip: Capability.IsEnabled ? "Disable Face Control" : "Enable Face Control", toggled: Capability.IsEnabled))
        {
            Capability.IsEnabled = !Capability.IsEnabled;

            if(Capability.IsEnabled)
            {
                Capability.StartLookAt();
                Reset();
                Capability.SetTargetLock(false, LookAtTargetType.All, cameraVector3);
            }
            else
            {
                Capability.StopLookAt();
                selected = -1;
            }
        }

        using(ImRaii.Group())
        using(ImRaii.Disabled(!Capability.IsEnabled))
        {
            ImBrio.VerticalPadding(5);

            if(ImBrio.ButtonSelectorStrip("DynamicFaceControlSelector", new Vector2(ImBrio.GetRemainingWidth(), ImBrio.GetLineHeight()), ref selected, ["Camera", "Position", "Actor"]))
            {
                Reset();
                Capability.SetTargetType(LookAtTargetType.None); // like the buttons show: nothing is turned on yet
                eyesVector3 = bodyVector3 = headVector3 = cameraVector3; // start where they'd look now, not in a corner of the map

                Capability.SetTargetLock(false, LookAtTargetType.All, cameraVector3);

                switch(selected)
                {
                    case 0:
                        Capability.SetMode(LookAtTargetMode.Camera);
                        break;
                    case 1:
                        Capability.SetMode(LookAtTargetMode.Position);
                        break;
                    case 2:
                        Capability.SetMode(LookAtTargetMode.Target);
                        break;
                }
            }


            switch(selected)
            {
                case 0:
                    ImBrio.VerticalPadding(5);
                    DrawCamera();
                    ImBrio.VerticalPadding(5);
                    break;
                case 1:
                    ImBrio.VerticalPadding(5);
                    DrawPosition();
                    ImBrio.VerticalPadding(5);
                    break;
                case 2:
                    ImBrio.VerticalPadding(5);
                    DrawActor();
                    ImBrio.VerticalPadding(5);
                    break;
                default:
                    ImBrio.VerticalPadding(5);
                    break;
            }
        }
        if(!Capability.IsEnabled)
            ImBrio.AttachToolTip("Enable Face Control to use this feature.");

        DrawExpressionSliders();
    }

    // ---------- Expression sliders (ported from Ktisis) ----------

    private static bool _linkLeftRight = true;
    private static string _saveFaceName = string.Empty;
    private static string _savedFilter = string.Empty;
    private static bool _savedInUseOnly;
    private static string? _variantSource;
    private static int _variantPart, _variantSide;

    private void DrawExpressionSliders()
    {
        ImBrio.VerticalPadding(5);
        ImBrio.SeparatorText("Expression Sliders");
        ImGui.TextDisabled("Click a heading to fold it away.");

        if(!Capability.Actor.TryGetCapability<SkeletonPosingCapability>(out var posing))
            return;

        var skeleton = posing.CharacterSkeleton;
        var expressions = ExpressionSliders.GetExpressionsFor(skeleton, out _);

        if(expressions is null)
        {
            ImGui.TextDisabled("No expression sliders for this character.");
            return;
        }

        if(!ExpressionSliders.HasDawntrailFace(skeleton))
        {
            ImGui.TextWrapped("Expression sliders only work with the newer (Dawntrail) faces.");
            return;
        }

        // Emote expression mixer: scale the expression the game is playing, per face part.
        const string mixTip = "Turns parts of the current emote or expression up or down.\n100% = as the game plays it, 0% = that part goes back to a neutral face,\nabove 100% exaggerates it. E.g. Big Grin with Mouth at 0% keeps the happy eyes\nbut not the grin. The sliders below then add on top.";
        if(FaceSection("mix", "Emote expression", mixTip))
        {
            using(ImRaii.Disabled(!ExpressionSliders.HasAnyMix(posing)))
            {
                ImGui.TextDisabled("100% = as the game plays it");
                ImGui.SameLine();
                if(ImBrio.FontIconButtonRight("expr_mix_reset", FontAwesomeIcon.Undo, 1, "Put every part back to 100%"))
                    ExpressionSliders.ResetMix(posing);
            }
            foreach(var part in ExpressionSliders.MixParts)
            {
                float mixValue = ExpressionSliders.GetMix(posing, part) * 100f;
                ImGui.SetNextItemWidth(ImBrio.GetRemainingWidth());
                if(ImBrio.FillSlider($"###expr_mix_{part}", ref mixValue, 0f, 150f, $"{part} %.0f%%"))
                    ExpressionSliders.SetMix(posing, part, mixValue / 100f);
                if(ImGui.IsItemClicked(ImGuiMouseButton.Right))
                    ExpressionSliders.SetMix(posing, part, 1f);
                if(ImGui.IsItemHovered())
                    ImGui.SetTooltip("Right-click to put back to 100%. Ctrl+click to type a number.");
            }

            // Only these bones: limit the mixer to the face bones picked in Brio.
            var onlyBones = ExpressionSliders.GetMixBones(posing);
            if(ImGui.Button(onlyBones is null ? "Only selected bones###expr_mix_pick" : "Use new selection###expr_mix_pick"))
            {
                var picked = new List<string>();
                if(Capability.Actor.TryGetCapability<PosingCapability>(out var posingCap))
                {
                    foreach(var b in posingCap.SelectedBones)
                        picked.Add(b.BoneName);
                    if(posingCap.IsSelectedBone() is { } single)
                        picked.Add(single.BoneName);
                }
                ExpressionSliders.SetMixBones(posing, picked);
            }
            if(ImGui.IsItemHovered())
                ImGui.SetTooltip("Select some face bones in Brio (Ctrl+click for several), then click this.\nThe Emote expression sliders above will then only change those bones.\nE.g. Big Grin, pick the left lip bones, Mouth 0% = a smirk.");
            ImGui.SameLine();
            if(onlyBones is null)
            {
                ImGui.TextDisabled("Affects: whole face");
            }
            else
            {
                ImGui.TextUnformatted($"Affects: {onlyBones.Count} bone{(onlyBones.Count == 1 ? "" : "s")}");
                if(ImGui.IsItemHovered())
                    ImGui.SetTooltip(string.Join("\n", onlyBones));
                ImGui.SameLine();
                if(ImBrio.FontIconButton("expr_mix_allbones", FontAwesomeIcon.Times, "Back to the whole face"))
                    ExpressionSliders.SetMixBones(posing, null);
            }
        }

        // Saved face sliders: made from a character's own expression.
        const string savedTip = "Turn any expression into your own slider: 0% = neutral face, 100% = that expression.\nPlay an emote or expression (and tweak face bones if you like), type a name, click Save.\nSaved sliders work with any emote and show up for every character of the same race and gender.";
        if(FaceSection("saved", "Saved face sliders", savedTip))
        {

            // The expression library: the game's own expressions, saved as sliders in one go.
            if(ExpressionLibraryBuilder.Running)
            {
                ImGui.TextUnformatted($"Building the library: {ExpressionLibraryBuilder.Done} of {ExpressionLibraryBuilder.Total} ({ExpressionLibraryBuilder.Current})...");
                ImGui.SameLine();
                if(ImGui.SmallButton("Stop###expr_lib_stop"))
                    ExpressionLibraryBuilder.Cancel();
            }
            else
            {
                int libCount = ExpressionSliders.LibraryCount(skeleton);
                const string libTip = "Saves the game's own faces as face sliders you can mix (e.g. 60% smug + 30% sleepy).\nIt works on a temporary copy of this actor (your actor, pose and face aren't touched),\nlooks at each face while it plays and keeps its strongest moment. Neutral faces and duplicates are skipped.\n100% = exactly the game's face. Libraries are per race and gender: build one for each you pose.";
                ImGui.TextUnformatted(libCount > 0 ? $"Expression library: {libCount} faces" : "Expression library:");
                if(ImGui.IsItemHovered()) ImGui.SetTooltip(libTip);
                ImGui.SameLine();
                if(ImGui.SmallButton("Expressions###expr_lib_build"))
                    ExpressionLibraryBuilder.Start(Capability.Actor, withEmotes: false);
                if(ImGui.IsItemHovered())
                    ImGui.SetTooltip("Build from the game's Expressions (smile, pout, surprised...): about 2 minutes.\n\n" + libTip);
                ImGui.SameLine();
                if(ImGui.SmallButton("Expressions + emotes###expr_lib_build_all"))
                    ExpressionLibraryBuilder.Start(Capability.Actor, withEmotes: true);
                if(ImGui.IsItemHovered())
                    ImGui.SetTooltip("Also the faces in body emotes (/cackle, /slump, /laugh, /panic...): takes a while (several hundred emotes).\n\n" + libTip);
                if(libCount > 0)
                {
                    ImGui.SameLine();
                    if(ImBrio.FontIconButton("expr_lib_delete", FontAwesomeIcon.Trash, $"Hold Ctrl and click to remove the {libCount} library faces (your own saved faces stay)") && ImGui.GetIO().KeyCtrl)
                        ExpressionSliders.DeleteLibrary(skeleton, posing);
                }
            }

            var savedFaces = ExpressionSliders.GetSavedFor(skeleton);
            if(savedFaces.Count > 0)
            {
                ImGui.SetNextItemWidth(ImBrio.GetRemainingWidth() - 110 * ImGuiHelpers.GlobalScale);
                ImGui.InputTextWithHint("###expr_saved_filter", "Search saved faces (e.g. smug)...", ref _savedFilter, 40);
                if(ImGui.IsItemHovered())
                    ImGui.SetTooltip("Shows only the face sliders whose name contains this.");
                ImGui.SameLine();
                ImBrio.Checkbox("In use###expr_saved_inuse", ref _savedInUseOnly);
                if(ImGui.IsItemHovered())
                    ImGui.SetTooltip("Only show faces that are above 0%");
            }

            string? deleteId = null;
            string? variantOf = null;
            float listHeight = Math.Min(savedFaces.Count, 10) * ImGui.GetFrameHeightWithSpacing() + 4;
            using(var savedList = ImRaii.Child("###expr_saved_list", new Vector2(0, listHeight), false))
            {
                if(savedList.Success)
                {
                    foreach(var saved in savedFaces)
                    {
                        var displayName = saved.Id[ExpressionSliders.SavedPrefix.Length..];
                        float w = ExpressionSliders.GetWeight(posing, saved.Id);
                        if(_savedFilter.Length > 0 && !displayName.Contains(_savedFilter, StringComparison.OrdinalIgnoreCase))
                            continue;
                        if(_savedInUseOnly && w <= 0f)
                            continue;

                        float pct = w * 100f;
                        float buttons = 2 * (ImGui.GetFrameHeight() + ImGui.GetStyle().ItemSpacing.X);
                        ImGui.SetNextItemWidth(ImBrio.GetRemainingWidth() - buttons);
                        if(ImBrio.FillSlider($"###expr_saved_{saved.Id}", ref pct, 0f, 100f, $"{displayName.Replace("%", "%%")} %.0f%%"))
                            ExpressionSliders.SetWeight(posing, saved.Id, pct / 100f);
                        if(ImGui.IsItemClicked(ImGuiMouseButton.Right))
                            ExpressionSliders.SetWeight(posing, saved.Id, 0f);
                        ImGui.SameLine();
                        if(ImBrio.FontIconButton($"expr_saved_var_{saved.Id}", FontAwesomeIcon.CodeBranch, "Make a version of this face: only one part (brows, eyes, cheeks, mouth, jaw) and/or one side"))
                            variantOf = saved.Id;
                        ImGui.SameLine();
                        if(ImBrio.FontIconButton($"expr_saved_del_{saved.Id}", FontAwesomeIcon.Trash, "Hold Ctrl and click to delete this saved slider") && ImGui.GetIO().KeyCtrl)
                            deleteId = saved.Id;
                    }
                }
            }
            if(deleteId is not null)
                ExpressionSliders.DeleteSaved(skeleton, posing, deleteId);

            // Part / side versions of a face.
            if(variantOf is not null)
            {
                _variantSource = variantOf;
                _variantPart = 0;
                _variantSide = 0;
                ImGui.OpenPopup("expr_variant_popup");
            }
            using(var popup = ImRaii.Popup("expr_variant_popup"))
            {
                if(popup.Success && _variantSource is not null)
                {
                    ImGui.TextUnformatted($"New version of: {_variantSource[ExpressionSliders.SavedPrefix.Length..]}");
                    ImGui.Separator();
                    for(int i = 0; i < ExpressionSliders.VariantParts.Length; i++)
                    {
                        if(ImGui.RadioButton($"{ExpressionSliders.VariantParts[i]}###expr_var_part{i}", _variantPart == i))
                            _variantPart = i;
                        if(i % 3 != 2 && i < ExpressionSliders.VariantParts.Length - 1) ImGui.SameLine();
                    }
                    ImGui.Separator();
                    for(int i = 0; i < ExpressionSliders.VariantSides.Length; i++)
                    {
                        if(ImGui.RadioButton($"{ExpressionSliders.VariantSides[i]}###expr_var_side{i}", _variantSide == i))
                            _variantSide = i;
                        if(i < ExpressionSliders.VariantSides.Length - 1) ImGui.SameLine();
                    }
                    ImGui.TextDisabled("(Left and right are the character's own left and right.)");
                    using(ImRaii.Disabled(_variantPart == 0 && _variantSide == 0))
                    {
                        if(ImGui.Button("Create###expr_var_create"))
                        {
                            var made = ExpressionSliders.CreateVariant(skeleton, _variantSource, _variantPart, _variantSide);
                            if(made is null)
                                Brio.PopToast("That part of the face doesn't move in this expression.", "BillyBrio");
                            ImGui.CloseCurrentPopup();
                        }
                    }
                }
            }

            ImBrio.VerticalPadding(2);
            ImGui.TextDisabled("Save this actor's current face as a new slider:");
            ImGui.SetNextItemWidth(ImBrio.GetRemainingWidth() - 120 * ImGuiHelpers.GlobalScale);
            ImGui.InputTextWithHint("###expr_saved_name", "Name for the new slider", ref _saveFaceName, 40);
            ImGui.SameLine();
            bool canSave = !string.IsNullOrWhiteSpace(_saveFaceName);
            using(ImRaii.Disabled(!canSave))
            {
                if(ImGui.Button("Save face###expr_saved_save", new Vector2(ImBrio.GetRemainingWidth(), 0)))
                {
                    ExpressionSliders.RequestCapture(posing, _saveFaceName);
                    _saveFaceName = string.Empty;
                }
            }
            if(ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(canSave && ExpressionSliders.SavedNameTaken(skeleton, _saveFaceName)
                    ? "A slider with this name already exists: saving replaces it."
                    : "Saves this character's current face as a new slider: the emote plus any face bones you posed.\n(The mixer and the add-on sliders aren't included.)");
        }

        const string addonTip = "Extra face shapes on top of everything above (blink, brow up, smile...).";
        if(FaceSection("addon", "Add-on sliders", addonTip))
        {
            ImBrio.Checkbox("Link L/R###expr_link", ref _linkLeftRight);
            if(ImGui.IsItemHovered())
                ImGui.SetTooltip("Move left and right sides together");

            ImGui.SameLine();

            using(ImRaii.Disabled(!ExpressionSliders.HasAny(posing)))
            {
                if(ImBrio.FontIconButtonRight("expr_reset", FontAwesomeIcon.Undo, 1, "Reset all expression sliders"))
                    ExpressionSliders.Reset(posing);
            }

            var ids = new HashSet<string>();
            foreach(var e in expressions)
                ids.Add(e.Id);

            // BillyBrio: one fold-out per face part
            foreach(var group in AddonGroups)
            {
                var inGroup = expressions.Where(x => AddonGroupOf(x.Id) == group).ToList();
                if(inGroup.Count == 0)
                    continue;

                if(!FaceSection("addon_" + group, group, null, sub: true))
                    continue;

                using var indent = ImRaii.PushIndent();
                var drawn = new HashSet<string>();
                foreach(var expression in inGroup)
                {
                    if(drawn.Contains(expression.Id))
                        continue;
                    drawn.Add(expression.Id);

                    if(expression.Pair is not null && ids.Contains(expression.Pair))
                    {
                        drawn.Add(expression.Pair);

                        bool thisIsLeft = expression.Id.EndsWith('L');
                        var leftId = thisIsLeft ? expression.Id : expression.Pair;
                        var rightId = thisIsLeft ? expression.Pair : expression.Id;

                        ImGui.Text(NiceName(leftId[..^1]));

                        float half = (ImBrio.GetRemainingWidth() - ImGui.GetStyle().ItemSpacing.X) / 2f;

                        float left = ExpressionSliders.GetWeight(posing, leftId);
                        ImGui.SetNextItemWidth(half);
                        if(ImBrio.FillSlider($"###expr_{leftId}", ref left, 0f, 1f, "%.2f L"))
                        {
                            ExpressionSliders.SetWeight(posing, leftId, left);
                            if(_linkLeftRight)
                                ExpressionSliders.SetWeight(posing, rightId, left);
                        }

                        ImGui.SameLine();

                        float right = ExpressionSliders.GetWeight(posing, rightId);
                        ImGui.SetNextItemWidth(half);
                        if(ImBrio.FillSlider($"###expr_{rightId}", ref right, 0f, 1f, "%.2f R"))
                        {
                            ExpressionSliders.SetWeight(posing, rightId, right);
                            if(_linkLeftRight)
                                ExpressionSliders.SetWeight(posing, leftId, right);
                        }
                    }
                    else
                    {
                        ImGui.Text(NiceName(expression.Id));

                        float weight = ExpressionSliders.GetWeight(posing, expression.Id);
                        ImGui.SetNextItemWidth(ImBrio.GetRemainingWidth());
                        if(ImBrio.FillSlider($"###expr_{expression.Id}", ref weight, 0f, 1f, "%.2f"))
                            ExpressionSliders.SetWeight(posing, expression.Id, weight);
                    }
                }
            }
        }
    }

    // ---------- BillyBrio: fold-out sections (remembered between sessions) ----------

    private static readonly string[] AddonGroups = ["Brows", "Eyes", "Cheeks", "Mouth", "Jaw", "Other"];

    private static string AddonGroupOf(string id)
    {
        if(id.StartsWith("Brow", StringComparison.Ordinal)) return "Brows";
        if(id.StartsWith("Blink", StringComparison.Ordinal) || id.StartsWith("Eye", StringComparison.Ordinal)) return "Eyes";
        if(id.StartsWith("Cheek", StringComparison.Ordinal)) return "Cheeks";
        if(id.StartsWith("Jaw", StringComparison.Ordinal)) return "Jaw";
        if(id.Contains("Lip") || id.StartsWith("Smile", StringComparison.Ordinal) || id.StartsWith("Grin", StringComparison.Ordinal) || id.StartsWith("Frown", StringComparison.Ordinal) || id.StartsWith("Mouth", StringComparison.Ordinal)) return "Mouth";
        return "Other";
    }

    private static bool FaceSection(string key, string label, string? tooltip, bool sub = false)
    {
        var config = ConfigurationService.Instance.Configuration.Interface;
        bool wasOpen = !config.ClosedFaceSections.Contains(key);
        ImGui.SetNextItemOpen(wasOpen, ImGuiCond.Always);
        bool open = sub
            ? ImGui.TreeNodeEx($"{label}###face_sec_{key}", ImGuiTreeNodeFlags.NoTreePushOnOpen | ImGuiTreeNodeFlags.SpanAvailWidth)
            : ImGui.CollapsingHeader($"{label}###face_sec_{key}");
        if(tooltip is not null && ImGui.IsItemHovered())
            ImGui.SetTooltip(tooltip);
        if(open != wasOpen)
        {
            if(open) config.ClosedFaceSections.Remove(key);
            else config.ClosedFaceSections.Add(key);
            ConfigurationService.Instance.Save();
        }
        return open;
    }


    // "UpperLipOpen" -> "Upper Lip Open"
    private static string NiceName(string id)
    {
        if(id == "JawOpen")
            return "Mouth Open"; // display name only; the saved id stays JawOpen so old scenes still load
        if(id == "LowerLipOpen")
            return "Lower Lip Bite"; // Ktisis' LowerLipOpen curls the lip in; same saved id
        var sb = new System.Text.StringBuilder();
        for(int i = 0; i < id.Length; i++)
        {
            if(i > 0 && char.IsUpper(id[i]) && !char.IsUpper(id[i - 1]))
                sb.Append(' ');
            sb.Append(id[i]);
        }
        return sb.ToString();
    }

    private void HandleExpressionSelectorChanges()
    {
        if(!Capability.Actor.TryGetCapability<ActionTimelineCapability>(out var actionTimeline))
            return;

        if(_expressionSelector.SoftSelectionChanged && _expressionSelector.SoftSelected != null)
        {
            actionTimeline.SlotedBlendAnimation = _expressionSelector.SoftSelected.TimelineId;

            if(actionTimeline.HasSlotSpeedOverride(ActionTimelineSlots.Facial))
            {
                actionTimeline.SlotedBlendAnimation = _expressionSelector.SoftSelected.TimelineId;
                actionTimeline.BlendTimeline((ushort)actionTimeline.SlotedBlendAnimation);
                actionTimeline.SetSlotSpeedOverride(ActionTimelineSlots.Facial, 0.0f);
            }
        }

        if(_expressionSelector.SelectionChanged && _expressionSelector.Selected != null)
        {
            actionTimeline.SlotedBlendAnimation = _expressionSelector.Selected.TimelineId;
            actionTimeline.BlendTimeline((ushort)actionTimeline.SlotedBlendAnimation);
            actionTimeline.SetSlotSpeedOverride(ActionTimelineSlots.Facial, 0.0f);
        }
    }

    public void Reset()
    {
        eyes = false;
        body = false;
        head = false;

        eyesLock = false;
        bodyLock = false;
        headLock = false;
    }

    public void DrawActor()
    {
        ImBrio.CenterNextElementWithPadding(75);
        if(ImGui.BeginCombo($"###actorsWidget_{Capability.Entity.Id}_list", Capability.SelectedActorName))
        {
            foreach(var value in Capability.EntityManager.TryGetAllActors())
            {
                if(value == Capability.Actor || value.GameObject.ObjectKind != ObjectKind.Pc)
                    continue;

                if(ImGui.Selectable($"[ {value.FriendlyName} ]###look_target_{value.Id}"))
                {
                    Capability.SetMode(LookAtTargetMode.Target); // (Reset switches it off)
                    Capability.SetTargetType(LookAtTargetType.All);

                    Capability.SetActorTarget(true, LookAtTargetType.All, value.GameObject.GameObjectId);

                    Capability.SelectedActorName = value.FriendlyName;
                    Capability.IsSelectingActor = true;
                }
            }
            ImGui.EndCombo();
        }

        ImGui.SameLine();

        if(ImBrio.FontIconButtonRight("reset_selected", FontAwesomeIcon.Undo, 1f, "Reset Selected Actor", Capability.IsSelectingActor))
        {
            Capability.SetMode(LookAtTargetMode.None);

            Capability.SetTargetType(LookAtTargetType.None);

            Capability.SetActorTarget(false, LookAtTargetType.All, 0);

            Capability.IsSelectingActor = false;
            Capability.SelectedActorName = "Select an actor to track";
        }
    }

    public void DrawCamera()
    {
        (bool changed, bool active) df3h;
        using(ImRaii.Disabled(true))
            df3h = ImBrio.DragFloat3Implementation($"###dynamicFaceControlSelector_drag3", ref cameraVector3, 1);

        var size = ImBrio.GetRemainingWidth() / 3;
        (bool eyetoggle, bool eyelock) = ImBrio.ToggleLock("Eyes", size, ref eyes, ref eyesLock, disableOnLock: true);
        ImGui.SameLine();
        (bool bodytoggle, bool bodylock) = ImBrio.ToggleLock("Body", size, ref body, ref bodyLock, disableOnLock: true);
        ImGui.SameLine();
        (bool headtoggle, bool headlock) = ImBrio.ToggleLock("Head", size, ref head, ref headLock, disableOnLock: true);

        if(eyetoggle || bodytoggle || headtoggle)
        {
            LookAtTargetType lookAtTarget = default;
            if(body)
                lookAtTarget |= LookAtTargetType.Body;
            if(head)
                lookAtTarget |= LookAtTargetType.Head;
            if(eyes)
                lookAtTarget |= LookAtTargetType.Eyes;

            Capability.SetTargetType(lookAtTarget);
        }

        if(eyelock || bodylock || headlock)
        {
            if(eyelock)
                if(eyesLock)
                    Capability.SetTargetLock(true, LookAtTargetType.Eyes, cameraVector3);
                else
                    Capability.SetTargetLock(false, LookAtTargetType.Eyes, Capability.GetData()?.EyesTarget ?? cameraVector3);

            if(bodylock)
                if(bodyLock)
                    Capability.SetTargetLock(true, LookAtTargetType.Body, cameraVector3);
                else
                    Capability.SetTargetLock(false, LookAtTargetType.Body, Capability.GetData()?.BodyTarget ?? cameraVector3);

            if(headlock)
                if(headLock)
                    Capability.SetTargetLock(true, LookAtTargetType.Head, cameraVector3);
                else
                    Capability.SetTargetLock(false, LookAtTargetType.Head, Capability.GetData()?.HeadTarget ?? cameraVector3);
        }
    }

    Vector3 eyesVector3;
    Vector3 bodyVector3;
    Vector3 headVector3;
    public void DrawPosition()
    {
        (bool changed, bool active) eyesVectorDrag;
        (bool changed, bool active) bodyVectorDrag;
        (bool changed, bool active) headVectorDrag;

        bool eyetoggle = false;
        bool bodytoggle = false;
        bool headtoggle = false;

        if(ImBrio.ToggelButton($"Eyes###toggleButton_Eyes", new Vector2(53, 25), eyes))
        {
            eyetoggle = true;
            eyes = !eyes;
        }

        ImGui.SameLine();

        using(ImRaii.Disabled(!eyes))
        {
            if(ImBrio.FontIconButton("###dynamicFaceControlSelector_Eyes_button", FontAwesomeIcon.LocationCrosshairs, "Set to camera value"))
            {
                eyesVector3 = cameraVector3;
                Capability.SetTargetLock(true, LookAtTargetType.Eyes, eyesVector3);
                eyesLock = true;
            }
            ImGui.SameLine();
            eyesVectorDrag = ImBrio.DragFloat3Implementation($"###dynamicFaceControlSelector_Eyes_drag3", ref eyesVector3, 1);
        }

        if(ImBrio.ToggelButton($"Body###toggleButton_Body", new Vector2(53, 25), body))
        {
            bodytoggle = true;
            body = !body;
        }

        ImGui.SameLine();

        using(ImRaii.Disabled(!body))
        {
            if(ImBrio.FontIconButton("###dynamicFaceControlSelector_Body_button", FontAwesomeIcon.LocationCrosshairs, "Set to camera value"))
            {
                bodyVector3 = cameraVector3;
                Capability.SetTargetLock(true, LookAtTargetType.Body, bodyVector3);
                bodyLock = true;
            }
            ImGui.SameLine();
            bodyVectorDrag = ImBrio.DragFloat3Implementation($"###dynamicFaceControlSelector_Body_drag3", ref bodyVector3, 1);
        }

        if(ImBrio.ToggelButton($"Head###toggleButton_Head", new Vector2(53, 25), head))
        {
            headtoggle = true;
            head = !head;
        }
        ImGui.SameLine();

        using(ImRaii.Disabled(!head))
        {
            if(ImBrio.FontIconButton("###dynamicFaceControlSelector_Head_button", FontAwesomeIcon.LocationCrosshairs, "Set to camera value"))
            {
                headVector3 = cameraVector3;
                Capability.SetTargetLock(true, LookAtTargetType.Head, headVector3);
                headLock = true;
            }
            ImGui.SameLine();
            headVectorDrag = ImBrio.DragFloat3Implementation($"###dynamicFaceControlSelector_Head_drag3", ref headVector3, 1);
        }

        if(headVectorDrag.changed || headVectorDrag.active)
        {
            Capability.SetTargetLock(true, LookAtTargetType.Head, headVector3);
            headLock = true;
        }

        if(bodyVectorDrag.changed || bodyVectorDrag.active)
        {
            Capability.SetTargetLock(true, LookAtTargetType.Body, bodyVector3);
            bodyLock = true;
        }

        if(eyesVectorDrag.changed || eyesVectorDrag.active)
        {
            Capability.SetTargetLock(true, LookAtTargetType.Eyes, eyesVector3);
            eyesLock = true;
        }

        if(eyetoggle || bodytoggle || headtoggle)
        {
            LookAtTargetType lookAtTarget = default;
            if(body)
                lookAtTarget |= LookAtTargetType.Body;
            if(head)
                lookAtTarget |= LookAtTargetType.Head;
            if(eyes)
                lookAtTarget |= LookAtTargetType.Eyes;

            Capability.SetTargetType(lookAtTarget);
        }

        var data = Capability.GetData();
        if(data is not null)
        {
            headVector3 = data.HeadTarget;
            bodyVector3 = data.BodyTarget;
            eyesVector3 = data.EyesTarget;
        }
    }

    public override void ToggleAdvancedWindow()
    {

    }
}

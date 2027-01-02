using Brio.Capabilities.Actor;
using Brio.Config;
using Brio.Entities;
using Brio.Files;
using Brio.Game.Actor;
using Brio.Game.Actor.Extensions;
using Brio.Game.Cutscene;
using Brio.Game.GPose;
using Brio.Game.Posing;
using Brio.Resources;
using Brio.UI.Controls.Selectors;
using Brio.UI.Controls.Stateless;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using static Brio.Game.Actor.ActionTimelineService;
using PoseType = FFXIVClientStructs.FFXIV.Client.Game.Control.EmoteController.PoseType;

namespace Brio.UI.Controls.Editors;

public class ActionTimelineEditor(CutsceneManager cutsceneManager, GPoseService gPoseService, EntityManager entityManager, PhysicsService physicsService, ConfigurationService configService)
{
    private readonly CutsceneManager _cutsceneManager = cutsceneManager;
    private readonly GPoseService _gPoseService = gPoseService;
    private readonly PhysicsService _physicsService = physicsService;
    private readonly ConfigurationService _configService = configService;
    private readonly EntityManager _entityManager = entityManager;

    private static float MaxItemWidth => ImGui.GetContentRegionAvail().X - ImGui.CalcTextSize("XXXXXXXXXXXXXXXXXX").X;
    private static float LabelStart => MaxItemWidth + ImGui.GetCursorPosX() + (ImGui.GetStyle().FramePadding.X * 2f);

    private static readonly ActionTimelineSelector _globalTimelineSelector = new("global_timeline_selector");

    private static bool _startAnimationOnSelect = true;
    private static bool _isBaseMode = false;

    private ActionTimelineCapability _capability = null!;
    private bool _delimitSpeed = false;

    private void HandleSelectorChanges()
    {
        if(_globalTimelineSelector.SoftSelectionChanged && _globalTimelineSelector.SoftSelected != null)
        {
            if(_isBaseMode)
            {
                _capability.SlotedBaseAnimation = _globalTimelineSelector.SoftSelected.TimelineId;
            }
            else
            {
                _capability.SlotedBlendAnimation = _globalTimelineSelector.SoftSelected.TimelineId;
            }
        }

        if(_globalTimelineSelector.SelectionChanged && _globalTimelineSelector.Selected != null)
        {
            if(_isBaseMode)
            {
                _capability.SlotedBaseAnimation = _globalTimelineSelector.Selected.TimelineId;
                if(_startAnimationOnSelect)
                    ApplyBaseOverride(_capability, true);
            }
            else
            {
                _capability.SlotedBlendAnimation = _globalTimelineSelector.Selected.TimelineId;
                ApplyBlend(_capability);
            }

            // Close popup if not pinned
            if(!_globalTimelineSelector.IsPinned)
                ImGui.CloseCurrentPopup();
        }
    }

    public void Draw(bool drawAdvanced, ActionTimelineCapability capability)
    {
        _capability = capability;

        _globalTimelineSelector.DrawAsWindow();

        HandleSelectorChanges();

        DrawHeder();

        ImBrio.SeparatorText("Current Animation");

        DrawIdlePoses(); // most used: first
        DrawEmotePicker();
        DrawMovingFace();
        DrawBaseOverride();
        DrawBlend();
        DrawOverallSpeed(drawAdvanced);
        DrawAlive();
        DrawOtherFace();

        if(!drawAdvanced)
        {
            ImBrio.SeparatorText("Animation Scrubber");

            DrawFirstScrub();
        }
        else
        {
            ImBrio.VerticalPadding(2);
            DrawLips();

            ImBrio.VerticalPadding(4);

            if(ImGui.CollapsingHeader("Scrub"))
            {
                ImBrio.VerticalPadding(2);
                DrawScrub();
                ImBrio.VerticalPadding(2);
            }

            if(ImGui.CollapsingHeader("Slots"))
            {
                ImBrio.VerticalPadding(2);
                DrawSlots();
                ImBrio.VerticalPadding(2);
            }

            if(ImGui.CollapsingHeader("Cutscene Control"))
            {
                ImBrio.VerticalPadding(2);
                DrawCutscene();
                ImBrio.VerticalPadding(2);
            }
        }
    }

    private void DrawHeder()
    {
        if(ImBrio.ToggelButton("Freeze Physics", new Vector2(110, 25), _physicsService.IsFreezeEnabled, hoverText: _physicsService.IsFreezeEnabled ? "Un-Freeze Physics" : "Freeze Physics"))
        {
            _physicsService.FreezeToggle();
        }

        ImGui.SameLine();
        ImBrio.HorizontalPadding(2);

        ImBrio.RightAlign(100 * ImGuiHelpers.GlobalScale, 1);

        if(ImGui.Button("Actors  ▼", new Vector2(70, 25) * ImGuiHelpers.GlobalScale))
        {
            ImGui.OpenPopup("animation_control");
        }

        ImGui.SameLine();
        ImBrio.HorizontalPadding(2);

        _capability.Entity.TryGetCapability<global::Brio.Capabilities.Posing.SkeletonPosingCapability>(out var posing);
        if(ImBrio.FontIconButtonRight("reset", FontAwesomeIcon.Undo, 1, "Reset Animation", _capability.HasOverride || (posing is not null && FaceReplay.IsHeld(posing))))
        {
            _capability.Reset();
            if(posing is not null)
                FaceReplay.Release(posing);
            if(_cutsceneManager is not null) // (the small section in the main window has no cutscene part)
            {
                _cutsceneManager.ClearPath();
            }
        }

        using var popup = ImRaii.Popup("animation_control");
        if(popup.Success)
        {
            ImBrio.VerticalPadding(1);

            if(ImBrio.Button("Freeze All Actors", FontAwesomeIcon.Snowflake, new Vector2(180 * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale, 0)))
            {
                foreach(var actor in _entityManager.TryGetAllActors())
                {
                    if(actor.TryGetCapability<ActionTimelineCapability>(out ActionTimelineCapability? atCap))
                    {
                        if(atCap is null)
                            return;

                        if(atCap.SpeedMultiplier != 0f)
                        {
                            atCap.SetOverallSpeedOverride(0f);
                        }
                    }
                }
            }

            ImBrio.VerticalPadding(1);

            if(ImBrio.Button("  Un-Freeze All Actors", FontAwesomeIcon.Fire, new Vector2(180 * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale, 0)))
            {
                foreach(var actor in _entityManager.TryGetAllActors())
                {
                    if(actor.TryGetCapability<ActionTimelineCapability>(out ActionTimelineCapability? atCap))
                    {
                        if(atCap is null)
                            return;

                        if(atCap.HasSpeedMultiplierOverride)
                        {
                            atCap.ResetOverallSpeedOverride();
                        }
                    }
                }
            }

            ImBrio.VerticalPadding(1);

            if(ImBrio.Button("  Play all Animations", FontAwesomeIcon.PlayCircle, new Vector2(180 * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale, 0)))
            {
                foreach(var actor in _entityManager.TryGetAllActors())
                {
                    if(actor.TryGetCapability<ActionTimelineCapability>(out ActionTimelineCapability? atCap))
                    {
                        if(atCap is null)
                            return;

                        ApplyBaseOverride(atCap, true);
                    }
                }
            }

            ImBrio.VerticalPadding(1);

            if(ImBrio.Button("  Stop all Animations", FontAwesomeIcon.StopCircle, new Vector2(180 * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale, 0)))
            {
                foreach(var actor in _entityManager.TryGetAllActors())
                {
                    if(actor.TryGetCapability<ActionTimelineCapability>(out ActionTimelineCapability? atCap))
                    {
                        if(atCap is null)
                            return;

                        atCap.Stop();
                    }
                }
            }
        }
    }

    private void DrawBaseOverride()
    {
        const string baseLabel = "Base";
        ImGui.SetNextItemWidth(MaxItemWidth - ImGui.CalcTextSize("XXXX").X);
        ImGui.InputInt($"###base_animation", ref _capability.SlotedBaseAnimation, 0, 0);
        if(ImBrio.IsItemConfirmed())
        {
            ApplyBaseOverride(_capability, true);
        }

        ImGui.SameLine();
        ImBrio.Checkbox("###base_interrupt", ref _capability.DoBaseInterrupt);
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("Interrupt");

        ImGui.SameLine();
        ImGui.SetCursorPosX(LabelStart);
        ImGui.Text(baseLabel);

        ImGui.SameLine();

        if(ImBrio.FontIconButtonRight("base_play", FontAwesomeIcon.PlayCircle, 3, "Play", _capability.SlotedBaseAnimation != 0))
            ApplyBaseOverride(_capability);

        ImGui.SameLine();

        if(ImBrio.FontIconButtonRight("base_reset", FontAwesomeIcon.StopCircle, 2, "Stop", _capability.HasBaseOverride))
        {
            _capability.ResetBaseOverride();
            _capability.ResetOverallSpeedOverride();
        }

        ImGui.SameLine();

        if(ImBrio.FontIconButtonRight("base_search", FontAwesomeIcon.Search, 1, "Search"))
        {
            _isBaseMode = true;
            _globalTimelineSelector.Select(null, false);
            _globalTimelineSelector.AllowBlending = false;
            ImGui.OpenPopup("base_search_popup");
        }

        using(var popup = ImRaii.Popup("base_search_popup"))
        {
            if(popup.Success)
            {
                ImBrio.Checkbox("Start Animation On Select", ref _startAnimationOnSelect);
                if(ImGui.IsItemHovered())
                    ImGui.SetTooltip("Start Animation On Select");

                _globalTimelineSelector.Draw();
            }
        }
    }

    // ---------- BillyBrio: Emote picker ----------

    private sealed record EmoteChoice(string Name, ushort Timeline, uint Icon, string Category);
    // ActionTimeline pairs: the fall followed by its held pose. These are animations only.
    private static readonly EmoteChoice[] DeathAnimations =
    [
        new("Death - Collapse", 66, 0, "Death"),
        new("Death - Ground pose", 67, 0, "Death"),
        new("Death - Battle fall", 72, 0, "Death"),
        new("Death - Battle pose", 73, 0, "Death"),
        new("Death - Surface fall", 4964, 0, "Death"),
        new("Death - Surface pose", 4965, 0, "Death"),
        new("Death - Underwater fall", 4966, 0, "Death"),
        new("Death - Underwater pose", 4967, 0, "Death"),
    ];

    private static List<EmoteChoice>? s_emotes;
    private static string s_emoteSearch = string.Empty;

    private static List<EmoteChoice> Emotes()
    {
        if(s_emotes != null)
            return s_emotes;

        var list = new List<EmoteChoice>(DeathAnimations);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var choice in DeathAnimations)
            seen.Add(choice.Name);
        try
        {
            foreach(var emote in GameDataProvider.Instance.GetExcelSheet<Lumina.Excel.Sheets.Emote>())
            {
                // Body emotes (General and Special). Facial expressions live in the Expression library.
                if(emote.EmoteCategory.RowId is not (1 or 2))
                    continue;
                var name = emote.Name.ToString();
                if(string.IsNullOrWhiteSpace(name) || !seen.Add(name))
                    continue;
                uint timeline = emote.ActionTimeline[0].RowId != 0 ? emote.ActionTimeline[0].RowId : emote.ActionTimeline[1].RowId;
                if(timeline == 0 || timeline > ushort.MaxValue)
                    continue;
                list.Add(new EmoteChoice(name, (ushort)timeline, emote.Icon, emote.EmoteCategory.RowId == 2 ? "Special" : "General"));
            }
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "[BillyBrio] Couldn't read the emote list.");
        }
        list.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        s_emotes = list;
        return list;
    }

    private void DrawEmotePicker()
    {
        var ui = _configService.Configuration.Interface;
        var playing = _capability.HasBaseOverride ? Emotes().Find(e => e.Timeline == _capability.SlotedBaseAnimation) : null;

        ImGui.SetNextItemWidth(MaxItemWidth);
        if(ImGui.Button($"{(playing != null ? playing.Name : "Pick an emote")}  \u25BC###emote_picker_button", new Vector2(MaxItemWidth, 0)))
        {
            s_emoteSearch = string.Empty;
            ImGui.OpenPopup("emote_picker_popup");
        }
        ImGui.SameLine();
        ImGui.SetCursorPosX(LabelStart);
        ImGui.Text("Emote");

        using var popup = ImRaii.Popup("emote_picker_popup");
        if(!popup.Success)
            return;

        if(ImGui.IsWindowAppearing())
            ImGui.SetKeyboardFocusHere();
        ImGui.SetNextItemWidth(280 * ImGuiHelpers.GlobalScale);
        ImGui.InputTextWithHint("###emote_search", "Search emotes (e.g. dance, death, sit)...", ref s_emoteSearch, 64);

        bool allSelected = ui.EmoteOnAllSelected;
        if(ImBrio.Checkbox("Play on every selected actor###emote_all_selected", ref allSelected))
        {
            ui.EmoteOnAllSelected = allSelected;
            _configService.ApplyChange();
        }
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("On: the emote plays on all the actors you have selected (Ctrl+click them in the list to select several).\nOff: only on this actor.");

        float icon = ImGui.GetTextLineHeight() * 1.6f;
        using(var child = ImRaii.Child("###emote_list", new Vector2(280 * ImGuiHelpers.GlobalScale, 320 * ImGuiHelpers.GlobalScale), true))
        {
            if(child.Success)
            {
                var all = Emotes();
                bool searching = s_emoteSearch.Length > 0;

                if(!searching)
                {
                    var favorites = all.FindAll(e => ui.FavoriteEmotes.Contains(e.Name));
                    if(favorites.Count > 0)
                    {
                        ImGui.TextDisabled("Favorites");
                        foreach(var e in favorites)
                            DrawEmoteRow(e, playing, icon, "fav");
                        ImGui.Separator();
                    }

                    var recents = new List<EmoteChoice>();
                    foreach(var name in ui.RecentEmotes)
                    {
                        var e = all.Find(x => x.Name == name);
                        if(e != null && !ui.FavoriteEmotes.Contains(e.Name))
                            recents.Add(e);
                    }
                    if(recents.Count > 0)
                    {
                        ImGui.TextDisabled("Recent");
                        foreach(var e in recents)
                            DrawEmoteRow(e, playing, icon, "recent");
                        ImGui.Separator();
                    }
                    ImGui.TextDisabled("All emotes");
                }

                foreach(var e in all)
                {
                    if(searching && !e.Name.Contains(s_emoteSearch, StringComparison.OrdinalIgnoreCase)
                        && !(e.Category == "Death" && "dead KO knockout".Contains(s_emoteSearch, StringComparison.OrdinalIgnoreCase)))
                        continue;
                    DrawEmoteRow(e, playing, icon, "all");
                }
            }
        }
        ImGui.TextDisabled("Star an emote to keep it at the top. Stop: the Stop button next to Base.");
    }

    // ---------- BillyBrio: /cpose idle stances ----------

    private static int s_poseKind;
    private static readonly (string Name, PoseType? Type)[] PoseKinds =
    [
        ("Standing", PoseType.Idle),
        ("Weapon drawn", PoseType.WeaponDrawn),
        ("Sitting (chair)", PoseType.Sit),
        ("Sitting (ground)", PoseType.GroundSit),
        ("Sleeping", PoseType.Doze),
        ("Death", null),
    ];

    private unsafe void DrawIdlePoses()
    {
        var chara = _capability.Character.Native();
        if(chara == null)
            return;

        float scale = ImGuiHelpers.GlobalScale;
        // Where this row's label goes, measured from the start of the row (LabelStart
        // depends on where the cursor is, so it can't be used part-way along the row).
        float rowStartX = ImGui.GetCursorPosX();
        float labelX = MaxItemWidth + rowStartX + ImGui.GetStyle().FramePadding.X * 2f;
        float avail = Math.Max(0f, labelX - rowStartX - 6f * scale);

        var kind = PoseKinds[s_poseKind].Type;
        int count = kind.HasValue ? ActionTimelineCapability.StanceAnimations(kind.Value).Length : DeathAnimations.Length;
        if(count == 0)
            return;

        float spacing = 3f * scale;
        float minButton = ImGui.CalcTextSize("12").X + ImGui.GetStyle().FramePadding.X * 2f;
        // Never smaller than the smallest: Clamp throws then, and everything below this row was gone.
        float niceButton = MathF.Max(minButton, ImGui.GetTextLineHeight() * 1.5f);
        float comboWidth = Math.Clamp(avail * 0.4f, 70f * scale, 112f * scale);

        // Everything on one line if the buttons fit beside the dropdown; otherwise the
        // numbers get their own line underneath (never running into the label).
        bool oneLine = comboWidth + 4f * scale + count * minButton + spacing * (count - 1) <= avail;

        ImGui.SetNextItemWidth(comboWidth);
        using(var combo = ImRaii.Combo("###idle_pose_kind", PoseKinds[s_poseKind].Name))
        {
            if(combo.Success)
            {
                for(int i = 0; i < PoseKinds.Length; i++)
                    if(ImGui.Selectable(PoseKinds[i].Name, i == s_poseKind))
                    {
                        s_poseKind = i;
                        SetIdlePose(PoseKinds[i].Type, 0);
                        return; // Recalculate the button count for the new group next frame.
                    }
            }
        }
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("Which kind of idle stance (like /cpose). They switch right away, wherever they are.\nPicking one also frees them when Slappy & Grabby is still carrying them.");

        float buttonsStartX, buttonsRoom;
        if(oneLine)
        {
            ImGui.SameLine(0, 4f * scale);
            buttonsStartX = ImGui.GetCursorPosX();
            buttonsRoom = labelX - buttonsStartX - 6f * scale;
        }
        else
        {
            ImGui.SameLine();
            ImGui.SetCursorPosX(labelX);
            ImGui.Text("Idle");
            buttonsStartX = rowStartX;
            buttonsRoom = Math.Max(minButton, ImGui.GetContentRegionAvail().X);
        }

        float buttonWidth = Math.Clamp((buttonsRoom - spacing * (count - 1)) / count, minButton, niceButton);

        int current = kind.HasValue ? _capability.CurrentStance(kind.Value) : -1;
        if(!kind.HasValue && _capability.HasBaseOverride)
        {
            for(int i = 0; i < DeathAnimations.Length; i++)
                if(DeathAnimations[i].Timeline == chara->Timeline.BaseOverride)
                    current = i;
        }
        float x = buttonsStartX;
        for(int i = 0; i < count; i++)
        {
            if(i > 0)
            {
                // Wrap if a button wouldn't fit (very narrow windows).
                if(x + spacing + buttonWidth > buttonsStartX + buttonsRoom + 0.5f)
                {
                    x = buttonsStartX;
                    ImGui.SetCursorPosX(x);
                }
                else
                {
                    ImGui.SameLine(0, spacing);
                    x += spacing;
                }
            }
            else
            {
                ImGui.SetCursorPosX(buttonsStartX);
            }

            bool active = current == i;
            using(ImRaii.PushColor(ImGuiCol.Button, ImGui.GetStyle().Colors[(int)ImGuiCol.ButtonActive], active))
            {
                if(ImGui.Button($"{i + 1}###idle_pose_{i}", new Vector2(buttonWidth, 0)))
                    SetIdlePose(kind, (byte)i);
            }
            if(ImGui.IsItemHovered())
                ImGui.SetTooltip(kind.HasValue ? $"{PoseKinds[s_poseKind].Name} stance {i + 1}" : DeathAnimations[i].Name);
            x += buttonWidth;
        }

        if(oneLine)
        {
            ImGui.SameLine();
            ImGui.SetCursorPosX(labelX);
            ImGui.Text("Idle");
        }
    }

    private void SetIdlePose(PoseType? kind, byte index)
    {
        try
        {
            if(kind.HasValue)
                _capability.SetStance(kind.Value, index);
            else
                PlayEmote(DeathAnimations[index]);
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "[BillyBrio] Couldn't change the idle stance.");
        }
    }

    private void DrawEmoteRow(EmoteChoice e, EmoteChoice? playing, float icon, string section)
    {
        var ui = _configService.Configuration.Interface;
        using var id = ImRaii.PushId($"{section}_{e.Name}") /* two emotes can share one animation */;

        // Star: add/remove from favorites.
        bool fav = ui.FavoriteEmotes.Contains(e.Name);
        using(ImRaii.PushColor(ImGuiCol.Text, fav ? new Vector4(1f, 0.82f, 0.25f, 1f) : ImGui.GetStyle().Colors[(int)ImGuiCol.TextDisabled]))
        using(ImRaii.PushFont(Dalamud.Interface.UiBuilder.IconFont))
        {
            if(ImGui.Selectable($"{FontAwesomeIcon.Star.ToIconString()}###star", false, ImGuiSelectableFlags.None, new Vector2(ImGui.GetTextLineHeight() * 1.2f, icon)))
            {
                if(fav) ui.FavoriteEmotes.Remove(e.Name);
                else ui.FavoriteEmotes.Add(e.Name);
                _configService.ApplyChange();
            }
        }
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip(fav ? "Remove from favorites" : "Add to favorites");
        ImGui.SameLine();

        // BillyBrio: a few emotes point at an icon the game doesn't have; show a blank one instead of
        // breaking the whole actor section.
        if(e.Icon != 0 && UIManager.Instance.TextureProvider.TryGetFromGameIcon(e.Icon, out var iconTex))
            ImGui.Image(iconTex.GetWrapOrEmpty().Handle, new Vector2(icon));
        else
            ImGui.Dummy(new Vector2(icon));
        ImGui.SameLine();
        var y = ImGui.GetCursorPosY();
        ImGui.SetCursorPosY(y + (icon - ImGui.GetTextLineHeight()) * 0.5f);
        if(ImGui.Selectable($"{e.Name}###emote", playing == e))
            PlayEmote(e);
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip(e.Category == "Death" ? $"{e.Name} (timeline {e.Timeline})\nAnimation only. Stop with the Base stop button."
                : $"/{e.Name.ToLowerInvariant()}  ({e.Category})\nClick to play it.");
    }

    private void PlayEmote(EmoteChoice e)
    {
        var ui = _configService.Configuration.Interface;

        var targets = new List<ActionTimelineCapability> { _capability };
        if(ui.EmoteOnAllSelected)
        {
            foreach(var id in _entityManager.SelectedEntities)
            {
                if(_entityManager.TryGetEntity(id, out var entity)
                    && entity.TryGetCapability<ActionTimelineCapability>(out var other)
                    && !targets.Contains(other))
                    targets.Add(other);
            }
        }

        foreach(var cap in targets)
        {
            if(e.Category == "Death")
                LetGo.Free(cap.Character);
            cap.SlotedBaseAnimation = e.Timeline;
            if(cap.SpeedMultiplier == 0f || cap.IsPaused)
                cap.ResetOverallSpeedOverride();
            cap.ApplyBaseOverride(e.Timeline, true);
        }

        // Most recent first, 8 at most.
        ui.RecentEmotes.Remove(e.Name);
        ui.RecentEmotes.Insert(0, e.Name);
        if(ui.RecentEmotes.Count > 8)
            ui.RecentEmotes.RemoveRange(8, ui.RecentEmotes.Count - 8);
        _configService.ApplyChange();
    }

    // ---------- BillyBrio: moving faces ----------

    private static string s_faceSearch = string.Empty;

    private void DrawMovingFace()
    {
        if(!_capability.Entity.TryGetCapability<global::Brio.Capabilities.Posing.SkeletonPosingCapability>(out var posing))
            return;
        var face = MovingFace.Get(posing);

        if(ImGui.Button($"{face?.Look.Name ?? "Pick a moving face"}  \u25BC###moving_face_button", new Vector2(MaxItemWidth, 0)))
        {
            s_faceSearch = string.Empty;
            ImGui.OpenPopup("moving_face_popup");
        }
        ImBrio.AttachToolTip("Faces that keep moving by themselves, also when the body is frozen. They take the place of the emote's own expression.\nWhat you posed on the face goes on top, so reset the face first if it looks odd.\nNeeds a newer (Dawntrail) face.");
        ImGui.SameLine();
        ImGui.SetCursorPosX(LabelStart);
        ImGui.Text("Face");
        DrawMovingFacePopup(face);

        if(face is null)
            return;

        if(ImBrio.FontIconButton("moving_face_play", face.Playing ? FontAwesomeIcon.Pause : FontAwesomeIcon.Play, face.Playing ? "Pause the face" : "Play the face"))
            face.Playing = !face.Playing;
        ImGui.SameLine();
        if(ImBrio.FontIconButton("moving_face_off", FontAwesomeIcon.Times, "Take the face off"))
        {
            MovingFace.Forget(posing);
            return;
        }
        ImGui.SameLine();
        float at = face.Position;
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
        if(ImBrio.FillSlider($"###moving_face_at_{_capability.Entity.Id}", ref at, 0f, face.Look.Length, "%.2f s", ImGuiSliderFlags.AlwaysClamp))
            face.Position = Math.Clamp(at, 0f, face.Look.Length);
        if(ImGui.IsItemActive()) // like the scrubber for the animation
            face.Playing = false;
        ImBrio.AttachToolTip("Drag to any moment of the face. It pauses there.");

        float strength = face.Strength;
        ImGui.SetNextItemWidth(MaxItemWidth);
        if(ImBrio.FillSlider("###moving_face_strength", ref strength, 0f, MovingFace.MostStrength, "%.2f", ImGuiSliderFlags.AlwaysClamp))
            face.Strength = strength;
        ImBrio.AttachToolTip("1 = as it was made. Above 1 exaggerates it.");
        ImGui.SameLine();
        ImGui.SetCursorPosX(LabelStart);
        ImGui.Text("Strength");

        float speed = face.Speed;
        ImGui.SetNextItemWidth(MaxItemWidth);
        if(ImBrio.FillSlider("###moving_face_speed", ref speed, 0f, MovingFace.MostSpeed, "%.2f", ImGuiSliderFlags.AlwaysClamp))
            face.Speed = speed;
        ImGui.SameLine();
        ImGui.SetCursorPosX(LabelStart);
        ImGui.Text("Face speed");
    }

    private void DrawMovingFacePopup(MovingFace.State? face)
    {
        using var popup = ImRaii.Popup("moving_face_popup");
        if(!popup.Success)
            return;

        var ui = _configService.Configuration.Interface;
        if(ImGui.IsWindowAppearing())
            ImGui.SetKeyboardFocusHere();
        ImGui.SetNextItemWidth(280 * ImGuiHelpers.GlobalScale);
        ImGui.InputTextWithHint("###moving_face_search", "Search faces (e.g. smile, sad, wink)...", ref s_faceSearch, 64);

        bool all = ui.EmoteOnAllSelected;
        if(ImBrio.Checkbox("Play on every selected actor###moving_face_all", ref all))
        {
            ui.EmoteOnAllSelected = all;
            _configService.ApplyChange();
        }

        using var child = ImRaii.Child("###moving_face_list", new Vector2(280 * ImGuiHelpers.GlobalScale, 320 * ImGuiHelpers.GlobalScale), true);
        if(!child.Success)
            return;
        if(ImGui.Selectable("None", face is null, ImGuiSelectableFlags.DontClosePopups))
            WearFace(0);
        foreach(var look in MovingFace.Looks)
        {
            if(s_faceSearch.Length > 0 && !look.Name.Contains(s_faceSearch, StringComparison.OrdinalIgnoreCase))
                continue;
            if(ImGui.Selectable($"{look.Name}###moving_face_{look.Id}", face?.Look.Id == look.Id, ImGuiSelectableFlags.DontClosePopups))
                WearFace(look.Id);
        }
    }

    private void WearFace(int id)
    {
        var targets = new List<ActionTimelineCapability> { _capability };
        if(_configService.Configuration.Interface.EmoteOnAllSelected)
            foreach(var selected in _entityManager.SelectedEntities)
                if(_entityManager.TryGetEntity(selected, out var entity) && entity.TryGetCapability<ActionTimelineCapability>(out var other) && !targets.Contains(other))
                    targets.Add(other);
        foreach(var target in targets)
        {
            if(!target.Entity.TryGetCapability<global::Brio.Capabilities.Posing.SkeletonPosingCapability>(out var posing))
                continue;
            if(id == 0)
                MovingFace.Forget(posing);
            else
                MovingFace.Wear(posing, id);
        }
    }

    private void DrawBlend()
    {
        const string blendLabel = "Blend";

        ImGui.SetNextItemWidth(MaxItemWidth);
        ImGui.InputInt($"###blend_animation", ref _capability.SlotedBlendAnimation, 0, 0);
        if(ImBrio.IsItemConfirmed())
        {
            ApplyBlend(_capability);
        }

        ImGui.SameLine();

        ImGui.SetCursorPosX(LabelStart);
        ImGui.Text(blendLabel);

        ImGui.SameLine();

        if(ImBrio.FontIconButtonRight("blend_play", FontAwesomeIcon.PlayCircle, 2, "Play", _capability.SlotedBlendAnimation != 0))
            ApplyBlend(_capability);

        ImGui.SameLine();

        if(ImBrio.FontIconButtonRight("blend_search", FontAwesomeIcon.Search, 1, "Search"))
        {
            _isBaseMode = false;
            _globalTimelineSelector.Select(null, false);
            _globalTimelineSelector.AllowBlending = true;
            ImGui.OpenPopup("blend_search_popup");
        }

        using(var popup = ImRaii.Popup("blend_search_popup"))
        {
            if(popup.Success)
            {
                _globalTimelineSelector.Draw();
            }
        }
    }

    private void DrawLips()
    {
        var lipsOverride = _capability.LipsOverride;

        string preview = "None";
        if(lipsOverride != 0)
            preview = GameDataProvider.Instance.ActionTimelines.TryGetRow(lipsOverride, out var lips) ? lips.Key.ToString() : $"{lipsOverride}"; // (one the list doesn't know stopped the whole window)

        ImGui.SetNextItemWidth(MaxItemWidth);
        using(var combo = ImRaii.Combo("###lips", preview))
        {
            if(combo.Success)
            {
                if(ImGui.Selectable($"None", lipsOverride == 0))
                {
                    _capability.LipsOverride = 0;
                }

                for(uint i = 0x272; i <= 0x272 + 8; ++i)
                {
                    var entry = GameDataProvider.Instance.ActionTimelines[i];
                    bool selected = lipsOverride == i;
                    if(ImGui.Selectable($"{entry.Key} ({i})", selected))
                    {
                        _capability.LipsOverride = (ushort)i;
                    }
                }
            }
        }
        ImGui.SameLine();
        ImGui.SetCursorPosX(LabelStart);
        ImGui.Text("Lips");
    }

    private unsafe void DrawScrub()
    {
        float width = -ImGui.CalcTextSize("XXXX").X;

        var native = _capability.Character.Native();
        var drawObj = native == null ? null : native->GameObject.DrawObject; // (they can be gone already)
        if(drawObj == null)
            return;

        if(drawObj->Object.GetObjectType() != ObjectType.CharacterBase)
            return;

        var charaBase = (CharacterBase*)drawObj;

        if(charaBase->Skeleton == null)
            return;

        var skeleton = charaBase->Skeleton;

        for(int p = 0; p < skeleton->PartialSkeletonCount; ++p)
        {
            var partial = &skeleton->PartialSkeletons[p];
            var animatedSkele = partial->GetHavokAnimatedSkeleton(0);
            if(animatedSkele == null)
                continue;

            for(int c = 0; c < animatedSkele->AnimationControls.Length; ++c)
            {
                var control = animatedSkele->AnimationControls[c].Value;
                if(control == null)
                    continue;

                var binding = control->hkaAnimationControl.Binding;
                if(binding.ptr == null)
                    continue;

                var anim = binding.ptr->Animation.ptr;
                if(anim == null)
                    continue;

                var duration = anim->Duration;
                var time = control->hkaAnimationControl.LocalTime;
                ImGui.SetNextItemWidth(width);
                if(ImBrio.FillSlider($"###scrub_{p}_{c}", ref time, 0f, Math.Max(duration, 0.001f), "%.2f", ImGuiSliderFlags.AlwaysClamp))
                {
                    _capability.ScrubTo((nint)control, time, sameAnimationToo: false);
                }
                if(ImGui.IsItemActive() && _capability.SpeedMultiplier != 0f)
                {
                    _capability.SetOverallSpeedOverride(0f);
                }
                ImGui.SameLine();
                ImGui.Text($"{p}.{c}");
            }
        }
    }

    private unsafe void DrawFirstScrub()
    {
        var native = _capability.Character.Native();
        var drawObj = native == null ? null : native->GameObject.DrawObject; // (they can be gone already)
        if(drawObj == null)
            return;

        if(drawObj->Object.GetObjectType() != ObjectType.CharacterBase)
            return;

        var charaBase = (CharacterBase*)drawObj;

        if(charaBase->Skeleton == null)
            return;

        var skeleton = charaBase->Skeleton;

        if(!(skeleton->PartialSkeletonCount > 0))
            return;

        var partial = &skeleton->PartialSkeletons[0];
        var animatedSkele = partial->GetHavokAnimatedSkeleton(0);
        if(animatedSkele == null)
            return;

        if(!(animatedSkele->AnimationControls.Length > 0))
            return;

        var control = animatedSkele->AnimationControls[0].Value;
        if(control == null)
            return;

        var binding = control->hkaAnimationControl.Binding;
        if(binding.ptr == null)
            return;

        var anim = binding.ptr->Animation.ptr;
        if(anim == null)
            return;

        var duration = anim->Duration;
        var time = control->hkaAnimationControl.LocalTime;

        ImBrio.CenterNextElementWithPadding(10);
        if(duration <= 0.001f)
            duration = 0.001f; // a zero-length animation made the scrubber impossible to move
        if(ImBrio.FillSlider($"###scrub_001_{_capability.Entity.Id}", ref time, 0f, duration, "%.2f", ImGuiSliderFlags.AlwaysClamp))
            _capability.ScrubTo((nint)control, time);
        // Holding the scrubber pauses the animation, even before the value changes (otherwise
        // it kept playing underneath and the bar kept sliding).
        if(ImGui.IsItemActive() && _capability.SpeedMultiplier != 0f)
            _capability.SetOverallSpeedOverride(0f);
    }

    private void DrawSlots()
    {
        var slots = Enum.GetValues<ActionTimelineSlots>();

        foreach(var slot in slots)
        {
            using(ImRaii.PushId((int)slot))
            {
                DrawSlot(slot);
                ImBrio.VerticalPadding(2);
                ImGui.Separator();
            }
        }
    }

    private void DrawSlot(ActionTimelineSlots slot)
    {
        var actionInfo = _capability.GetSlotAction(slot).Match(
                   action => $"{action.RowId} ({action.Key})",
                   none => "None"
               );

        var slotDescription = $"{slot} ({(int)slot}): {actionInfo}";

        using(ImRaii.PushId($"slot_{slot}"))
        {
            ImGui.Text(slotDescription);

            ImBrio.VerticalPadding(2);

            float existingSpeed = _capability.GetSlotSpeed(slot);
            float newSpeed = existingSpeed;
            const string speedLabel = "Slot Speed";
            ImGui.SetNextItemWidth(ImGui.CalcTextSize($"XXXXXXXXXXXXXXXXXi").X);
            if(ImBrio.FillSlider($"{speedLabel}", ref newSpeed, 0f, 5f))
                _capability.SetSlotSpeedOverride(slot, newSpeed);

            ImGui.SameLine();
            ImBrio.HorizontalPadding(4);

            if(ImBrio.FontIconButtonRight("reset", FontAwesomeIcon.Undo, 1, "Reset Speed", _capability.HasSlotSpeedOverride(slot)))
                _capability.ResetSlotSpeedOverride(slot);

            ImGui.SameLine();

            var speed = _capability.GetSlotSpeed(slot);
            if(ImBrio.FontIconButtonRight("speed_pause", FontAwesomeIcon.PauseCircle, 2, "Pause", speed != 0f))
                _capability.SetSlotSpeedOverride(slot, 0.0f);
        }
    }

    private void DrawAlive()
    {
        if(!_capability.Entity.TryGetCapability<global::Brio.Capabilities.Posing.SkeletonPosingCapability>(out var posing))
            return;
        var alive = Alive.Get(posing);
        float breath = alive?.Breath ?? 0f;
        bool blink = alive?.Blink ?? false;

        ImGui.SetNextItemWidth(MaxItemWidth);
        if(ImBrio.FillSlider("###alive_breath", ref breath, 0f, 2f, breath <= 0f ? "Off" : "%.2f"))
            Alive.Set(posing, breath, blink);
        ImBrio.AttachToolTip("Soft breathing on top of the pose, also when it's frozen. 1 = normal, 2 = out of breath.\nIt holds still for screenshots, and in a looping clip the breaths come out even.\nIt's never saved into your pose.");
        ImGui.SameLine();
        ImGui.SetCursorPosX(LabelStart);
        ImGui.Text("Breathe");

        if(ImBrio.Checkbox("Blink now and then###alive_blink", ref blink))
            Alive.Set(posing, breath, blink);
        ImBrio.AttachToolTip("Needs a newer (Dawntrail) face. Leave it off if the pose has its eyes closed already.\nEyes are always open in a screenshot.");
    }

    // Only there while Slappy & Grabby has a face on this one, or one of those is paused.
    private void DrawOtherFace()
    {
        if(!_capability.Entity.TryGetCapability<global::Brio.Capabilities.Posing.SkeletonPosingCapability>(out var posing) || FaceReplay.Get(posing) is not { } face)
            return;

        ImBrio.SeparatorText("Slappy & Grabby Face");

        bool held = face.Held;
        if(ImBrio.FontIconButton("other_face_pause", held ? FontAwesomeIcon.Play : FontAwesomeIcon.Pause, held ? "Let the face play again" : "Pause the face"))
        {
            if(held)
                FaceReplay.Release(posing);
            else
                FaceReplay.Hold(posing);
        }

        ImGui.SameLine();
        float length = MathF.Max(face.Length, 0.001f);
        float at = Math.Clamp(face.Position, 0f, length);
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
        bool moved = ImBrio.FillSlider($"###other_face_{_capability.Entity.Id}", ref at, 0f, length, held ? "%.2f s" : "Playing", ImGuiSliderFlags.AlwaysClamp);
        // Holding the bar pauses it too, like the scrubber for the animation.
        if(moved || (ImGui.IsItemActive() && !held))
            FaceReplay.HoldAt(posing, at);
        ImBrio.AttachToolTip($"Drag to go back through the last {FaceReplay.Seconds:0} seconds of this face. It pauses there.\nA paused face stays on this character, also when you target someone else, and you can pose on top of it.\nIt isn't saved with your pose or scene.");
    }

    private void DrawOverallSpeed(bool drawAdvanced)
    {
        float existingSpeed = _capability.SpeedMultiplier;
        float newSpeed = existingSpeed;

        const string speedLabel = "Speed";
        ImGui.SetNextItemWidth(drawAdvanced ? MaxItemWidth - ImGui.CalcTextSize("XXXX").X : MaxItemWidth);
        if(ImBrio.FillSlider($"###speed_slider", ref newSpeed, _delimitSpeed ? -5f : 0f, _delimitSpeed ? 10f : 5f))
            _capability.SetOverallSpeedOverride(newSpeed);

        if(drawAdvanced)
        {
            ImGui.SameLine();
            if(ImBrio.Checkbox("###delimit_speed", ref _delimitSpeed))
                if(_delimitSpeed == false)
                {
                    _capability.ResetOverallSpeedOverride();
                }
            if(ImGui.IsItemHovered())
                ImGui.SetTooltip("Delimit Speed");
        }

        ImGui.SameLine();
        ImGui.SetCursorPosX(LabelStart);
        ImGui.Text(speedLabel);

        ImGui.SameLine();

        if(ImBrio.FontIconButtonRight("speed_reset", FontAwesomeIcon.Undo, 1, "Reset Speed", _capability.HasSpeedMultiplierOverride))
            _capability.ResetOverallSpeedOverride();

        ImGui.SameLine();

        if(ImBrio.FontIconButtonRight("speed_pause", FontAwesomeIcon.PauseCircle, 2, "Pause\nTheir mount, minion and wings stop too.", _capability.SpeedMultiplier != 0f))
        {
            _capability.SetOverallSpeedOverride(0f);
        }
    }

    private void DrawCutscene()
    {
        ImGui.Text("Camera Path");

        ImGui.SameLine();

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
        ImBrio.VerticalPadding(2);

        using(ImRaii.Disabled(string.IsNullOrEmpty(_cutsceneManager.LoadedPath)))
        {
            ImBrio.Checkbox("Enable FOV", ref _cutsceneManager.CameraSettings.EnableFOV);

            ImGui.Separator();
            ImBrio.VerticalPadding(2);

            ImGui.TextWrapped("Disabling FOV will make for a less accurate Camera, but might provide for an easer way to support more character sizes without changing the Camera's Scale & Offset!");

            ImGui.Separator();
            ImBrio.VerticalPadding(2);

            ImGui.InputFloat3("Camera Scale", ref _cutsceneManager.CameraSettings.Scale);
            ImGui.InputFloat3("Camera Offset", ref _cutsceneManager.CameraSettings.Offset);

            ImGui.Separator();
            ImBrio.VerticalPadding(2);

            ImBrio.Checkbox("Loop", ref _cutsceneManager.CameraSettings.Loop);

            ImBrio.Checkbox("Hide Brio On Play  (Press 'Shift + B' to Stop Cutscene)", ref _cutsceneManager.CloseWindowsOnPlay);

            ImGui.Separator();
            ImBrio.VerticalPadding(2);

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
            ImBrio.VerticalPadding(2);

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
            ImBrio.VerticalPadding(2);

            ImGui.TextWrapped("The time-scale for the delay functions are in Milliseconds!");
            ImGui.TextWrapped("1000 Milliseconds = 1 Second");

            ImGui.Separator();
            ImBrio.VerticalPadding(2);

            var isrunning = _cutsceneManager.IsRunning;
            using(ImRaii.Disabled(isrunning))
            {
                if(ImBrio.Button("Play", FontAwesomeIcon.Play, new Vector2(-1, 30 * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale), centerTest: true))
                {
                    _cutsceneManager.StartPlayback();
                }
            }

            ImBrio.VerticalPadding(2);

            using(ImRaii.Disabled(!isrunning))
            {
                if(ImBrio.Button("Stop", FontAwesomeIcon.Stop, new Vector2(-1, 30 * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale), centerTest: true))
                {
                    _cutsceneManager.StopPlayback();
                }
            }
        }
    }

    //

    public static void ApplyBaseOverride(ActionTimelineCapability cap, bool resetSpeed = false)
    {
        if(cap.SlotedBaseAnimation is <= 0 or > ushort.MaxValue || cap.IsPaused)
            return;

        if(resetSpeed || cap.SpeedMultiplier == 0)
            cap.ResetOverallSpeedOverride();

        cap.ApplyBaseOverride((ushort)cap.SlotedBaseAnimation, cap.DoBaseInterrupt);
    }
    public static void ApplyBlend(ActionTimelineCapability cap)
    {
        if(cap.SlotedBlendAnimation is <= 0 or > ushort.MaxValue || cap.IsPaused)
            return;

        cap.BlendTimeline((ushort)cap.SlotedBlendAnimation);
    }
}

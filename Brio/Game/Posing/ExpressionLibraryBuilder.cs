using Brio.Capabilities.Actor;
using Brio.Capabilities.Posing;
using Brio.Entities;
using Brio.Entities.Actor;
using Brio.Entities.Core;
using Brio.Game.Actor;
using Brio.Resources;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using static Brio.Game.Actor.ActionTimelineService;

namespace Brio.Game.Posing;

/// <summary>
/// BillyBrio: "Build expression library". On a temporary copy of the selected actor (so your
/// own actor, its pose and face are never touched), it plays the game's facial expressions
/// (and optionally the faces in body emotes like /cackle), looks at the face several times
/// while each plays, and saves the strongest look as a face slider, measured from the game's
/// straight face. Neutral looks and duplicates are skipped.
/// </summary>
public static class ExpressionLibraryBuilder
{
    private const ushort StraightFace = 604; // the "Straight face" expression
    private static readonly double[] LookAtSeconds = [0.5, 0.9, 1.3, 1.8]; // when to look at the face while it plays

    public static bool Running { get; private set; }
    public static int Done { get; private set; }
    public static int Total { get; private set; }
    public static string Current { get; private set; } = string.Empty;

    private record struct Item(string Name, ushort Timeline, bool Body);

    private static List<Item> s_list = [];
    private static ICharacter? s_copy;
    private static SkeletonPosingCapability? s_posing;
    private static ActionTimelineCapability? s_timeline;
    private static int s_index, s_step, s_frames, s_look, s_saved, s_skipped;
    private static readonly Stopwatch s_timer = new();

    private static List<Item> GameFaces(bool withEmotes)
    {
        var result = new List<Item>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sheet = GameDataProvider.Instance.GetExcelSheet<Emote>();

        // The Expressions emotes: face-only animations.
        foreach(var emote in sheet)
        {
            if(emote.EmoteCategory.RowId != 3)
                continue;
            var timeline = emote.ActionTimeline[4].RowId;
            var name = emote.Name.ToString().Trim();
            if(timeline == 0 || timeline == StraightFace || string.IsNullOrEmpty(name) || !seen.Add(name))
                continue;
            result.Add(new Item(name, (ushort)timeline, false));
        }

        // Body emotes (/cackle, /slump, /laugh...): their faces, from the main animation.
        if(withEmotes)
        {
            foreach(var emote in sheet)
            {
                if(emote.EmoteCategory.RowId is not (1 or 2) || emote.DrawsWeapon)
                    continue;
                var timeline = emote.ActionTimeline[0].RowId != 0 ? emote.ActionTimeline[0].RowId : emote.ActionTimeline[1].RowId;
                var name = emote.Name.ToString().Trim();
                if(timeline == 0 || string.IsNullOrEmpty(name) || !seen.Add(name))
                    continue;
                result.Add(new Item(name, (ushort)timeline, true));
            }
        }

        result.Sort((a, b) => a.Body != b.Body ? a.Body.CompareTo(b.Body) : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        return result;
    }

    public static void Start(ActorEntity actor, bool withEmotes)
    {
        if(Running)
            return;
        if(global::Brio.Game.World.WorldStop.IsOn)
        {
            Brio.PopToast("Let time go on first: the faces can't move while it's stopped.", "BillyBrio");
            return;
        }
        if(actor.GameObject is not ICharacter source || !Brio.TryGetService<ActorSpawnService>(out var spawner))
            return;

        s_list = GameFaces(withEmotes);
        if(s_list.Count == 0)
        {
            Brio.PopToast("Couldn't find the game's expressions.", "BillyBrio");
            return;
        }

        // A temporary copy to do it on: your actor is never touched.
        if(!spawner.CloneCharacter(source, out var copy, SpawnFlags.CopyPosition, disableSpawnCompanion: true))
        {
            Brio.PopToast("Couldn't make a temporary copy of the actor to build the library on (out of GPose actor slots?).", "BillyBrio");
            return;
        }

        s_copy = copy;
        s_posing = null;
        s_timeline = null;
        s_index = 0;
        s_step = -1;
        s_saved = 0;
        s_skipped = 0;
        Done = 0;
        Total = s_list.Count;
        Current = "Getting ready";
        Running = true;
        s_timer.Restart();
        Brio.Framework.Update += Tick;
        Brio.Log.Info($"[Expressions] Building the expression library on a temporary copy: {Total} faces to try.");
    }

    public static void Cancel()
    {
        if(Running)
            Finish($"Stopped: {s_saved} faces saved so far.");
    }

    private static void PlayFace(Item item)
    {
        s_timeline!.ResetOverallSpeedOverride();
        if(item.Body)
        {
            s_timeline.ApplyBaseOverride(item.Timeline, true);
        }
        else
        {
            s_timeline.SetSlotSpeedOverride(ActionTimelineSlots.Facial, 1f);
            s_timeline.SlotedBlendAnimation = item.Timeline;
            s_timeline.BlendTimeline(item.Timeline);
        }
        s_timer.Restart();
        s_look = 0;
    }

    private static void Tick(IFramework framework)
    {
        try
        {
            bool inGPose = Brio.TryGetService<global::Brio.Game.GPose.GPoseService>(out var gpose) && gpose.IsGPosing;
            if(!inGPose || s_copy is null || !s_copy.IsValid())
            {
                Finish($"Stopped (GPose or the copy went away): {s_saved} faces saved.");
                return;
            }

            // Wait for the copy to be drawn and posable.
            if(s_step == -1)
            {
                if(s_posing is null && Brio.TryGetService<EntityManager>(out var entities)
                    && entities.TryGetEntity<ActorEntity>(new EntityId(s_copy), out var copyEntity))
                {
                    copyEntity.TryGetCapability<SkeletonPosingCapability>(out var posing);
                    copyEntity.TryGetCapability<ActionTimelineCapability>(out var timeline);
                    s_posing = posing;
                    s_timeline = timeline;
                }
                if(s_posing?.CharacterSkeleton is null || s_timeline is null)
                {
                    if(s_timer.Elapsed.TotalSeconds > 15)
                        Finish("Stopped: the temporary copy didn't load.");
                    return;
                }
                if(s_timer.Elapsed.TotalSeconds < 1.5)
                    return; // let it finish drawing
                s_step = 0;
            }

            switch(s_step)
            {
                // The straight face first: every face is measured from it.
                case 0:
                    PlayFace(new Item("Straight face", StraightFace, false));
                    s_step = 1;
                    break;
                case 1:
                    if(s_timer.Elapsed.TotalSeconds < 1.0) return;
                    s_timeline!.SetOverallSpeedOverride(0f);
                    s_frames = 0;
                    s_step = 2;
                    break;
                case 2:
                    if(++s_frames < 3) return;
                    ExpressionSliders.RequestBaseline(s_posing!);
                    s_step = 3;
                    break;
                case 3:
                    if(ExpressionSliders.IsCapturePending(s_posing!)) return;
                    s_step = 10;
                    break;

                // Each face: play it and look at it a few times while it plays; keep the strongest.
                case 10:
                    if(s_index >= s_list.Count)
                    {
                        Finish($"Expression library ready: {s_saved} faces saved ({s_skipped} skipped as neutral or duplicates). Find them under Saved face sliders.");
                        return;
                    }
                    Current = s_list[s_index].Name;
                    PlayFace(s_list[s_index]);
                    s_step = 11;
                    break;
                case 11:
                    if(s_timer.Elapsed.TotalSeconds < LookAtSeconds[s_look]) return;
                    ExpressionSliders.RequestLibraryCapture(s_posing!, s_list[s_index].Name);
                    s_step = 12;
                    break;
                case 12:
                    if(ExpressionSliders.IsCapturePending(s_posing!)) return;
                    s_look++;
                    if(s_look < LookAtSeconds.Length)
                    {
                        s_step = 11;
                        return;
                    }
                    var result = ExpressionSliders.CommitLibraryFace();
                    if(result == "saved") s_saved++;
                    else
                    {
                        s_skipped++;
                        Brio.Log.Debug($"[Expressions] {s_list[s_index].Name}: {result}, skipped.");
                    }
                    s_index++;
                    Done = s_index;
                    s_step = 10;
                    break;
            }
        }
        catch(Exception ex)
        {
            Brio.Log.Error(ex, "[Expressions] Building the expression library failed.");
            Finish($"Stopped after an error: {s_saved} faces saved.");
        }
    }

    private static void Finish(string message)
    {
        Brio.Framework.Update -= Tick;
        Running = false;
        Current = string.Empty;
        ExpressionSliders.ClearBaseline();
        ExpressionSliders.DropLibraryFace(); // a face it was still looking at isn't finished

        // Remove the temporary copy.
        try
        {
            if(s_copy is not null && s_copy.IsValid() && Brio.TryGetService<ActorSpawnService>(out var spawner))
                spawner.DestroyObject(s_copy);
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "[Expressions] Couldn't remove the temporary copy.");
        }

        s_copy = null;
        s_posing = null;
        s_timeline = null;
        Brio.Log.Info($"[Expressions] {message}");
        Brio.PopToast(message, "BillyBrio");
    }
}

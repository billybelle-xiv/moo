using Brio.Capabilities.Actor;
using Brio.Capabilities.Posing;
using Brio.Entities.Actor;
using Brio.Resources;
using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using static Brio.Game.Actor.ActionTimelineService;

namespace Brio.Game.Posing;

/// <summary>
/// BillyBrio: "Build expression library". Plays each of the game's own facial expressions
/// (the Expressions emotes) on an actor, freezes it and saves it as a face slider, measured
/// from the game's straight face. About a second per expression.
/// </summary>
public static class ExpressionLibraryBuilder
{
    private const ushort StraightFace = 604; // the "Straight face" expression
    private const double HoldSeconds = 1.0;  // let each expression reach its full shape

    public static bool Running { get; private set; }
    public static int Done { get; private set; }
    public static int Total { get; private set; }
    public static string Current { get; private set; } = string.Empty;

    private static List<(string Name, ushort Timeline)> s_list = [];
    private static SkeletonPosingCapability? s_posing;
    private static ActionTimelineCapability? s_timeline;
    private static int s_index, s_step, s_frames, s_saved;
    private static readonly Stopwatch s_timer = new();

    /// <summary>The game's facial expressions (emotes in the Expressions category), one per name.</summary>
    public static List<(string Name, ushort Timeline)> GameExpressions()
    {
        var result = new List<(string, ushort)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var emote in GameDataProvider.Instance.GetExcelSheet<Emote>())
        {
            if(emote.EmoteCategory.RowId != 3)
                continue;
            var timeline = emote.ActionTimeline[4].RowId;
            var name = emote.Name.ToString().Trim();
            if(timeline == 0 || timeline == StraightFace || string.IsNullOrEmpty(name) || !seen.Add(name))
                continue;
            result.Add((name, (ushort)timeline));
        }
        result.Sort((a, b) => string.Compare(a.Item1, b.Item1, StringComparison.OrdinalIgnoreCase));
        return result;
    }

    public static void Start(ActorEntity actor)
    {
        if(Running)
            return;
        if(!actor.TryGetCapability<SkeletonPosingCapability>(out var posing) || !actor.TryGetCapability<ActionTimelineCapability>(out var timeline))
            return;

        s_list = GameExpressions();
        if(s_list.Count == 0)
        {
            Brio.PopToast("Couldn't find the game's expressions.", "BillyBrio");
            return;
        }

        s_posing = posing;
        s_timeline = timeline;
        s_index = 0;
        s_step = 0;
        s_saved = 0;
        Done = 0;
        Total = s_list.Count;
        Current = "Straight face";
        Running = true;
        Brio.Framework.Update += Tick;
        Brio.Log.Info($"[Expressions] Building the expression library: {Total} expressions.");
    }

    public static void Cancel()
    {
        if(Running)
            Finish($"Stopped: {s_saved} faces saved so far.");
    }

    private static void Play(ushort timelineId)
    {
        s_timeline!.SetSlotSpeedOverride(ActionTimelineSlots.Facial, 1f);
        s_timeline.SlotedBlendAnimation = timelineId;
        s_timeline.BlendTimeline(timelineId);
        s_timer.Restart();
    }

    private static void Tick(IFramework framework)
    {
        try
        {
            bool inGPose = Brio.TryGetService<global::Brio.Game.GPose.GPoseService>(out var gpose) && gpose.IsGPosing;
            if(!inGPose || s_posing is null || s_timeline is null || s_posing.CharacterSkeleton is null)
            {
                Finish($"Stopped (the actor or GPose went away): {s_saved} faces saved.");
                return;
            }

            switch(s_step)
            {
                // The straight face first: every face is measured from it.
                case 0:
                    Play(StraightFace);
                    s_step = 1;
                    break;
                case 1:
                    if(s_timer.Elapsed.TotalSeconds < HoldSeconds) return;
                    s_timeline.SetSlotSpeedOverride(ActionTimelineSlots.Facial, 0f);
                    s_frames = 0;
                    s_step = 2;
                    break;
                case 2:
                    if(++s_frames < 3) return;
                    ExpressionSliders.RequestBaseline(s_posing);
                    s_step = 3;
                    break;
                case 3:
                    if(ExpressionSliders.IsCapturePending(s_posing)) return;
                    s_step = 10;
                    break;

                // Then each expression: play it, hold it, freeze it, save it.
                case 10:
                    if(s_index >= s_list.Count)
                    {
                        Finish($"Expression library ready: {s_saved} faces saved (Saved face sliders in Face Control).");
                        return;
                    }
                    Current = s_list[s_index].Name;
                    Play(s_list[s_index].Timeline);
                    s_step = 11;
                    break;
                case 11:
                    if(s_timer.Elapsed.TotalSeconds < HoldSeconds) return;
                    s_timeline.SetSlotSpeedOverride(ActionTimelineSlots.Facial, 0f);
                    s_frames = 0;
                    s_step = 12;
                    break;
                case 12:
                    if(++s_frames < 3) return;
                    ExpressionSliders.RequestLibraryCapture(s_posing, s_list[s_index].Name);
                    s_step = 13;
                    break;
                case 13:
                    if(ExpressionSliders.IsCapturePending(s_posing)) return;
                    s_saved++;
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

        // Back to the face it had (same as Face Control's Reset Expression).
        try
        {
            if(s_timeline is not null)
            {
                s_timeline.ResetSlotSpeedOverride(ActionTimelineSlots.Facial);
                s_timeline.SlotedBlendAnimation = StraightFace;
                s_timeline.BlendTimeline(StraightFace);
                s_timeline.ResetSlotSpeedOverride(ActionTimelineSlots.Facial);
                s_timeline.SlotedBlendAnimation = 0;
                s_timeline.BlendTimeline(3);
            }
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "[Expressions] Couldn't reset the expression after building the library.");
        }

        s_posing = null;
        s_timeline = null;
        Brio.Log.Info($"[Expressions] {message}");
        Brio.PopToast(message, "BillyBrio");
    }
}

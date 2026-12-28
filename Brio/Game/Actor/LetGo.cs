using Brio.Game.Actor.Extensions;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using System;
using System.Linq;

namespace Brio.Game.Actor;

/// <summary>
/// BillyBrio: Slappy &amp; Grabby keeps carrying and holding people in GPose. It looks for your GPose copy by its name every frame
/// and puts it where it wants, so the copy floats along with whoever carries it. (What you pose goes on top: see SkeletonService.Together.)
/// A space at the end of the copy's name is enough for it to look past that copy. The real you stays carried, for after GPose.
/// </summary>
public static unsafe class LetGo
{
    private static long s_lastCheck = long.MinValue;
    private static bool s_running;

    /// <summary>Is Slappy &amp; Grabby running? (checked every couple of seconds)</summary>
    public static bool IsRunning
    {
        get
        {
            long now = Environment.TickCount64;
            if(s_lastCheck == long.MinValue || now - s_lastCheck > 2000)
            {
                s_lastCheck = now;
                try
                {
                    s_running = Brio.TryGetService<IDalamudPluginInterface>(out var plugins)
                        && plugins.InstalledPlugins.Any(p => p.InternalName == "GrabbySlappy" && p.IsLoaded);
                }
                catch(Exception)
                {
                    s_running = false;
                }
            }
            return s_running;
        }
    }

    // Only someone who really is being carried right now: the rest of what it does keeps working on everyone else.
    private static bool IsHeld(IGameObject who)
        => IsRunning && who.IsGPose() && who.Address != 0 && Posing.SkeletonService.IsCarried((nint)who.Native()->DrawObject)
            && who.Name.TextValue is { Length: > 0 } name && !name.EndsWith(' ') && !name.StartsWith("Brio ", StringComparison.Ordinal);

    /// <summary>Frees a GPose copy and stands it up in its idle stance. False when there was nothing to do.</summary>
    public static bool Free(IGameObject who)
    {
        if(!IsHeld(who))
            return false;

        // The name is bytes, and one letter can be more than one of them.
        var name = who.Native()->Name;
        int end = name.IndexOf((byte)0);
        if(end <= 0 || end + 1 >= name.Length)
            return false;
        name[end] = (byte)' ';
        name[end + 1] = 0;
        Brio.Log.Info("[BillyBrio] Slappy & Grabby lets go of a GPose copy.");
        return true;
    }

    public static void StandUp(ICharacter who)
    {
        var chara = (Character*)who.Address;
        // Mounted, riding pillion or playing an instrument: those need their special state.
        if(chara == null || chara->Mode is CharacterModes.Mounted or CharacterModes.RidingPillion or CharacterModes.Performance)
            return;
        chara->SetMode(CharacterModes.Normal, 0);
        chara->Timeline.BaseOverride = 0;
        chara->Timeline.TimelineSequencer.PlayTimeline(3); // the idle stance
    }
}

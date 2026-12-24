using System;

namespace Brio.Game.World.Clips;

/// <summary>
/// The one clock everything that moves in a clip follows: particles, lights and the camera.
/// While a clip is recorded it's stepped exactly one frame at a time, however fast the game runs.
/// With <see cref="Loops"/> on, everything is back where it began at the end, so the clip repeats without a jump.
/// </summary>
public static class ClipClock
{
    public static bool Active { get; private set; }
    /// <summary>A clip is being recorded (not just previewed).</summary>
    public static bool Recording { get; set; }
    /// <summary>Quickly trying the whole camera move before recording, to see how much is in view.</summary>
    public static bool Rehearsing { get; set; }
    public static float Time { get; set; }        // seconds into the clip
    public static float Length { get; private set; } = 4f;
    public static bool Loops { get; private set; }
    public static int Run { get; private set; }   // goes up for every new clip or preview

    public static void Begin(float length, bool loops)
    {
        Length = MathF.Max(0.1f, length);
        Loops = loops;
        Time = 0f;
        Run++;
        Active = true;
    }

    public static void End() => Active = Recording = Rehearsing = false;

    /// <summary>A round that takes about this long, adjusted so a whole number of them fits in the loop.</summary>
    public static float FitPeriod(float seconds)
    {
        seconds = MathF.Max(0.05f, seconds);
        return Active && Loops ? Length / MathF.Max(1f, MathF.Round(Length / seconds)) : seconds;
    }

    /// <summary>
    /// For things without a natural loop: over the last part of the clip they change over to the ones from
    /// before the beginning, so the end meets the start. 0 = not yet, 1 = completely.
    /// </summary>
    public static float ChangeOver
    {
        get
        {
            if(!Active || !Loops)
                return 0f;
            float from = Length * 0.45f;
            return Math.Clamp((Time - from) / (Length - from), 0f, 1f);
        }
    }
}

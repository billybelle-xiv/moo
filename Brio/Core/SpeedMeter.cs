using System;
using System.Diagnostics;

namespace Brio.Core;

/// <summary>
/// How long BillyBrio's own work takes each frame, for the readout in Settings > Advanced.
/// Smoothed, so the numbers can be read.
/// </summary>
public static class SpeedMeter
{
    public enum Part { Windows, Posing, Upkeep, Hiding }

    public static readonly string[] Names = ["Windows and bone overlay", "Posing", "Background upkeep", "Hiding people and things"];

    private static readonly double[] s_ms = new double[4];
    private static readonly long[] s_ticks = new long[4];

    public static double Ms(Part part) => s_ms[(int)part];

    public static double TotalMs => s_ms[0] + s_ms[1] + s_ms[2] + s_ms[3];

    public static Scope Measure(Part part) => new(part);

    /// <summary>Once a frame: folds this frame into the averages.</summary>
    public static void EndFrame()
    {
        for(int i = 0; i < s_ticks.Length; i++)
        {
            double ms = s_ticks[i] * 1000.0 / Stopwatch.Frequency;
            s_ticks[i] = 0;
            s_ms[i] = (s_ms[i] * 0.97) + (ms * 0.03);
        }
    }

    public readonly ref struct Scope(Part part) : IDisposable
    {
        private readonly long _start = Stopwatch.GetTimestamp();
        public void Dispose() => s_ticks[(int)part] += Stopwatch.GetTimestamp() - _start;
    }
}

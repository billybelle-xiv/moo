using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Brio.Game.World.Clips;

/// <summary>A quiet camera click, made here so there's no sound file to ship.</summary>
public static unsafe class ShutterSound
{
    [DllImport("winmm.dll", EntryPoint = "PlaySoundW", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PlaySound(nint sound, nint module, uint flags);

    private static nint s_wave; // stays put: Windows reads it while it plays

    public static void Play()
    {
        try
        {
            if(!(Config.ConfigurationService.Instance?.Configuration.Interface.ShutterSound ?? false))
                return;
            if(s_wave == 0)
            {
                var data = Make();
                s_wave = (nint)NativeMemory.Alloc((nuint)data.Length);
                Marshal.Copy(data, 0, s_wave, data.Length);
            }
            PlaySound(s_wave, 0, 0x1 | 0x2 | 0x4); // on its own, no beep when it can't, from memory
        }
        catch(Exception ex)
        {
            Brio.Log.Debug(ex, "[BillyBrio] No shutter sound.");
        }
    }

    /// <summary>Stops it and frees it (the plugin is closing).</summary>
    public static void Stop()
    {
        if(s_wave == 0)
            return;
        PlaySound(0, 0, 0);
        NativeMemory.Free((void*)s_wave);
        s_wave = 0;
    }

    // Two soft clicks, 70 ms apart.
    internal static byte[] Make()
    {
        const int rate = 44100, count = rate / 5;
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream);
        w.Write("RIFF"u8); w.Write(36 + (count * 2)); w.Write("WAVEfmt "u8);
        w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
        w.Write("data"u8); w.Write(count * 2);
        var random = new Random(7);
        double soft = 0;
        for(int i = 0; i < count; i++)
        {
            double t = i / (double)rate, sum = 0;
            foreach(var (at, loud, tone) in new[] { (0.004, 1.0, 1900.0), (0.074, 0.7, 1300.0) })
            {
                double into = t - at;
                if(into < 0)
                    continue;
                double rise = Math.Min(1, into / 0.0008);
                sum += loud * rise * ((Math.Exp(-into * 260) * ((random.NextDouble() * 2) - 1) * 0.8) + (Math.Exp(-into * 190) * Math.Sin(into * tone * Math.Tau) * 0.35));
            }
            soft += (sum - soft) * 0.45;
            w.Write((short)(Math.Clamp(soft * 0.28, -1, 1) * 32767));
        }
        return stream.ToArray();
    }
}

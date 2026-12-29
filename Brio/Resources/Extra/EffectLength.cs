using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using Dalamud.Plugin.Services;
using Lumina.Data;

namespace Brio.Resources.Extra;

/// <summary>BillyBrio: how long an effect goes on, for its scrubber. In steps of a 60th of a second, like the game counts them.</summary>
public static class EffectLength
{
    public const int Longest = 30 * 60, Endless = 10 * 60;

    private static readonly ConcurrentDictionary<string, (int Frames, bool Loops)> s_known = new(StringComparer.OrdinalIgnoreCase);

    public static int Of(string path) => Timing(path).Frames;

    internal static (int Frames, bool Loops) Timing(string path) => s_known.GetOrAdd(path, static p =>
    {
        try
        {
            return Brio.TryGetService<IDataManager>(out var data) && data.FileExists(p) && data.GetFile<FileResource>(p) is { } file ? Analyze(file.Data) : (Endless, false);
        }
        catch(Exception)
        {
            return (Endless, false);
        }
    });

    /// <summary>The end of the last thing on its timelines, and a second more for what's still falling.</summary>
    public static int Read(ReadOnlySpan<byte> file) => Analyze(file).Frames;

    internal static (int Frames, bool Loops) Analyze(ReadOnlySpan<byte> file)
    {
        if(!Next(ref file, out var tag, out var inside) || tag != Tag("AVFX"))
            return (Endless, false);
        int last = 0;
        bool endless = false;
        while(Next(ref inside, out tag, out var line))
        {
            if(tag != Tag("TmLn"))
                continue;
            while(Next(ref line, out tag, out var item))
            {
                if(tag != Tag("Item"))
                    continue;
                while(Next(ref item, out tag, out var value))
                {
                    if(tag != Tag("EdTm") || value.Length < 4)
                        continue;
                    int end = BinaryPrimitives.ReadInt32LittleEndian(value);
                    if(end is < 0 or > Longest)
                        endless = true;
                    else
                        last = Math.Max(last, end);
                }
            }
        }
        bool loops = !endless && last != 0;
        if(!loops)
            last = Math.Max(last, Endless - 60);
        return (Math.Min(last + 60, Longest), loops);
    }

    private static uint Tag(string s) => ((uint)s[0] << 24) | ((uint)s[1] << 16) | ((uint)s[2] << 8) | s[3];

    private static bool Next(ref ReadOnlySpan<byte> rest, out uint tag, out ReadOnlySpan<byte> inside)
    {
        tag = 0;
        inside = default;
        if(rest.Length < 8)
            return false;
        tag = BinaryPrimitives.ReadUInt32LittleEndian(rest);
        uint length = BinaryPrimitives.ReadUInt32LittleEndian(rest[4..]);
        if(length > rest.Length - 8)
            return false;
        inside = rest.Slice(8, (int)length);
        rest = rest[Math.Min(rest.Length, 8 + (int)((length + 3) & ~3u))..];
        return true;
    }
}

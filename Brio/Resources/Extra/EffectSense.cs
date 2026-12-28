using Dalamud.Plugin.Services;
using Lumina.Data;
using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;

namespace Brio.Resources.Extra;

/// <summary>
/// BillyBrio: what an effect's file says about playing it by itself: does it start by itself or does the game have to say "now", is there
/// anything to see in it at all, and does it show up at its own spot or somewhere far off (a waterfall made for one place on the map).
/// </summary>
public static class EffectSense
{
    public const int NoTrigger = -1;

    /// <param name="Shows">False: only a sound, a shaking camera or a light somewhere else.</param>
    /// <param name="Trigger">Which of its starts to use. <see cref="NoTrigger"/> = it goes by itself.</param>
    /// <param name="Away">How far from its own spot everything in it is. Zero when some of it is right there.</param>
    public readonly record struct Sense(bool Shows, int Trigger, Vector3 Away);

    private static readonly Sense s_usual = new(true, NoTrigger, Vector3.Zero);

    private readonly record struct Part(uint Tag, int At, int Length);

    private static readonly ConcurrentDictionary<string, Sense> s_known = new(StringComparer.OrdinalIgnoreCase);

    public static Sense Of(string path) => s_known.GetOrAdd(path, static p =>
    {
        try
        {
            return Brio.TryGetService<IDataManager>(out var data) && data.FileExists(p) && data.GetFile<FileResource>(p) is { } file ? Read(file.Data) : s_usual;
        }
        catch(Exception)
        {
            return s_usual;
        }
    });

    public static Sense Read(ReadOnlySpan<byte> file)
    {
        try
        {
            return Look(file);
        }
        catch(Exception ex) when(ex is ArgumentOutOfRangeException or IndexOutOfRangeException)
        {
            return s_usual; // not like the others: just play it
        }
    }

    /// <summary>
    /// Changes the file as the game reads it, so the effect plays wherever you put it. The parts that want to hang on a caster or a target
    /// are let go, all of them.
    /// </summary>
    public static int Free(Span<byte> file)
    {
        int let = 0;
        foreach(var top in Inside(file, Whole(file)))
            if(top.Tag == Tag("TmLn"))
                foreach(var line in Inside(file, top))
                    if(line.Tag == Tag("Item")) // (each of these has all the ones before it in it as well)
                        foreach(var value in Inside(file, line))
                            if(value.Tag == Tag("BdNo") && value.Length >= 4)
                            {
                                BinaryPrimitives.WriteInt32LittleEndian(file[value.At..], -1);
                                let++;
                            }
        return let;
    }

    // ---------- Reading ----------

    private static Sense Look(ReadOnlySpan<byte> file)
    {
        List<Part> lines = [], emitters = [], particles = [], models = [];
        Part? starts = null;
        foreach(var part in Inside(file, Whole(file)))
        {
            if(part.Tag == Tag("TmLn")) lines.Add(part);
            else if(part.Tag == Tag("Emit")) emitters.Add(part);
            else if(part.Tag == Tag("Ptcl")) particles.Add(part);
            else if(part.Tag == Tag("Modl")) models.Add(part);
            else if(part.Tag == Tag("Schd")) starts ??= part;
        }
        if(starts is not { } schedule || lines.Count == 0)
            return s_usual;

        // Every one of these has the ones before it in it too: only its own last lines are new.
        int own = 0;
        List<Part> all = [], triggers = [];
        foreach(var part in Inside(file, schedule))
        {
            if(part.Tag == Tag("ItCn")) own = Number(file, part);
            else if(part.Tag == Tag("Item")) all.Add(part);
            else if(part.Tag == Tag("Trgr")) triggers.Add(part);
        }
        var played = new HashSet<int>();
        for(int i = 0; i < Math.Min(own, all.Count); i++)
            AddLine(file, all[i], played);
        var seen = Emitters(file, played, lines, emitters, particles);
        int trigger = NoTrigger;
        if(seen.Count == 0)
            for(int i = 0; i < triggers.Count && seen.Count == 0; i++)
            {
                var one = new HashSet<int>();
                AddLine(file, triggers[i], one);
                seen = Emitters(file, one, lines, emitters, particles);
                if(seen.Count > 0)
                    trigger = i;
            }
        if(seen.Count == 0)
            return new(false, NoTrigger, Vector3.Zero);

        // Where is it all?
        Vector3 low = new(float.MaxValue), high = new(float.MinValue);
        foreach(var (emitter, made) in seen)
        {
            Range(file, emitter, "Pos", 0f, out var from, out var to);
            foreach(int one in made)
            {
                var particle = particles[one];
                Range(file, particle, "Pos", 0f, out var a, out var b);
                if(Find(file, particle, "PrVT") is { } kind && Number(file, kind) == 5 && Find(file, particle, "Data") is { } data
                    && Find(file, data, "MdNo") is { } which && Number(file, which) is >= 0 and var number && number < models.Count && Corners(file, models[number], out var ma, out var mb))
                {
                    Range(file, particle, "Scl", 1f, out _, out var size);
                    size = Vector3.Clamp(Vector3.Abs(size), new(0.01f), new(1000f));
                    (a, b) = (a + (ma * size), b + (mb * size));
                }
                low = Vector3.Min(low, from + a);
                high = Vector3.Max(high, to + b);
            }
        }
        if(low.X > high.X || !float.IsFinite((high - low).Length()))
            return new(true, trigger, Vector3.Zero);

        var away = (low + high) * 0.5f;
        var gap = Vector3.Max(Vector3.Max(low, -high), Vector3.Zero).Length(); // from its own spot to the nearest bit of it
        if(gap < 6f)
            return new(true, trigger, Vector3.Zero);
        // Its middle over the spot, its bottom on it.
        away.Y = low.Y is > -2f and < 6f ? 0f : low.Y;
        return new(true, trigger, away);
    }

    private static void AddLine(ReadOnlySpan<byte> file, Part item, HashSet<int> into)
    {
        bool on = false;
        int line = -1;
        foreach(var value in Inside(file, item))
        {
            if(value.Tag == Tag("bEna")) on = file[value.At] != 0;
            else if(value.Tag == Tag("TlNo")) line = Number(file, value);
        }
        if(on && line >= 0)
            into.Add(line);
    }

    /// <summary>The emitters these timelines switch on, with the particles each of them makes (and the emitters those make).</summary>
    private static List<(Part Emitter, HashSet<int> Particles)> Emitters(ReadOnlySpan<byte> file, HashSet<int> played, List<Part> lines, List<Part> emitters, List<Part> particles)
    {
        var found = new List<(Part, HashSet<int>)>();
        var known = new HashSet<int>();
        foreach(int number in played)
        {
            if(number >= lines.Count)
                continue;
            Part? last = null;
            foreach(var part in Inside(file, lines[number]))
                if(part.Tag == Tag("Item"))
                    last = part;
            if(last is not { } items)
                continue;
            bool on = false;
            foreach(var value in Inside(file, items))
            {
                if(value.Tag == Tag("bEna")) on = file[value.At] != 0;
                else if(value.Tag == Tag("EmNo") && on && Number(file, value) is >= 0 and var emitter && emitter < emitters.Count && known.Add(emitter))
                {
                    var made = new HashSet<int>();
                    Makes(file, emitter, emitters, made, 0);
                    made.RemoveWhere(p => p >= particles.Count);
                    if(made.Count > 0)
                        found.Add((emitters[emitter], made));
                }
            }
        }
        return found;
    }

    private static void Makes(ReadOnlySpan<byte> file, int emitter, List<Part> emitters, HashSet<int> made, int depth)
    {
        if(depth > 4 || emitter < 0 || emitter >= emitters.Count)
            return;
        int count = 0;
        Part? list = null;
        foreach(var part in Inside(file, emitters[emitter]))
        {
            if(part.Tag == Tag("PrCn")) count = Number(file, part);
            else if(part.Tag == Tag("ItPr") || part.Tag == Tag("ItEm")) list = part; // (the last one has them all: first particles, then emitters)
        }
        if(list is not { } all)
            return;
        bool on = false;
        int at = 0;
        foreach(var value in Inside(file, all))
        {
            if(value.Tag == Tag("bEnb")) on = file[value.At] != 0;
            else if(value.Tag == Tag("TgtB"))
            {
                int target = Number(file, value);
                if(on && target >= 0)
                {
                    if(at < count) made.Add(target);
                    else Makes(file, target, emitters, made, depth + 1);
                }
                at++;
            }
        }
    }

    // From the smallest to the biggest it gets, over the whole time.
    private static void Range(ReadOnlySpan<byte> file, Part of, string what, float usual, out Vector3 low, out Vector3 high)
    {
        low = high = new Vector3(usual);
        if(Find(file, of, what) is not { } curve)
            return;
        for(int axis = 0; axis < 3; axis++)
        {
            if(Find(file, curve, Axis(axis)) is not { } line || Find(file, line, Tag("Keys")) is not { } keys || keys.Length < 16)
                continue;
            float a = float.MaxValue, b = float.MinValue;
            for(int k = 0; k + 16 <= keys.Length; k += 16)
            {
                float v = BinaryPrimitives.ReadSingleLittleEndian(file[(keys.At + k + 12)..]);
                (a, b) = (MathF.Min(a, v), MathF.Max(b, v));
            }
            (low[axis], high[axis]) = (a, b);
        }
    }

    private static bool Corners(ReadOnlySpan<byte> file, Part model, out Vector3 low, out Vector3 high)
    {
        low = new(float.MaxValue);
        high = new(float.MinValue);
        if(Find(file, model, "VDrw") is not { } points)
            return false;
        for(int v = 0; v + 36 <= points.Length; v += 36)
        {
            var at = file[(points.At + v)..];
            var p = new Vector3((float)BinaryPrimitives.ReadHalfLittleEndian(at), (float)BinaryPrimitives.ReadHalfLittleEndian(at[2..]), (float)BinaryPrimitives.ReadHalfLittleEndian(at[4..]));
            low = Vector3.Min(low, p);
            high = Vector3.Max(high, p);
        }
        return low.X <= high.X && float.IsFinite((high - low).Length());
    }

    // ---------- The file ----------

    private static uint Tag(string s)
    {
        uint tag = 0; // (written backwards, short ones end with nothing)
        foreach(char c in s)
            tag = (tag << 8) | c;
        return tag;
    }

    private static uint Axis(int number) => (uint)('X' + number);

    private static int Number(ReadOnlySpan<byte> file, Part part) => part.Length >= 4 ? BinaryPrimitives.ReadInt32LittleEndian(file[part.At..]) : part.Length > 0 ? file[part.At] : 0;

    private static Part? Find(ReadOnlySpan<byte> file, Part of, string what) => Find(file, of, Tag(what));

    private static Part? Find(ReadOnlySpan<byte> file, Part of, uint tag)
    {
        foreach(var part in Inside(file, of))
            if(part.Tag == tag)
                return part;
        return null;
    }

    private static Part Whole(ReadOnlySpan<byte> file)
    {
        var all = Inside(file, new Part(0, 0, file.Length));
        return all.Count > 0 && all[0].Tag == Tag("AVFX") ? all[0] : default;
    }

    private static List<Part> Inside(ReadOnlySpan<byte> file, Part of)
    {
        var parts = new List<Part>();
        for(int at = of.At, end = of.At + of.Length; at + 8 <= end;)
        {
            uint tag = BinaryPrimitives.ReadUInt32LittleEndian(file[at..]), length = BinaryPrimitives.ReadUInt32LittleEndian(file[(at + 4)..]);
            if(length > (uint)(end - at - 8))
                break;
            parts.Add(new Part(tag, at + 8, (int)length));
            at += 8 + (int)((length + 3) & ~3u);
        }
        return parts;
    }
}

#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Brio.Game.World.Clips;

/// <summary>What a clip is written with: one picture (RGBA, top row first) after the other.</summary>
public interface IClipWriter : IDisposable
{
    void Add(byte[] rgba, int width, int height);
    /// <summary>Finishes the file(s) and returns what to show in the folder.</summary>
    string Finish();
}

/// <summary>
/// Writes a looping GIF. One set of 255 colors is picked for the whole clip and shaded with a fixed pattern,
/// so still parts don't shimmer; only what changed is stored for each picture, which keeps the file small.
/// </summary>
public sealed class GifWriter(string path, int fps) : IClipWriter
{
    private const int Transparent = 255;
    // The pictures wait in a temporary file: a long clip would take several GB of memory.
    private FileStream? _store;
    private byte[] _rgb = [];
    private int _count, _w, _h;

    public void Add(byte[] rgba, int width, int height)
    {
        if(_store is null)
        {
            (_w, _h) = (width, height);
            _rgb = new byte[width * height * 3];
            _store = new FileStream(Path.Combine(Path.GetTempPath(), $"billybrio_gif_{Guid.NewGuid():N}.tmp"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 20, FileOptions.DeleteOnClose);
        }
        else if(width != _w || height != _h)
            throw new InvalidOperationException("the pictures aren't all the same size");
        var rgb = _rgb;
        for(int i = 0, o = 0; o < rgb.Length; i += 4, o += 3)
        {
            rgb[o] = rgba[i];
            rgb[o + 1] = rgba[i + 1];
            rgb[o + 2] = rgba[i + 2];
        }
        _store.Write(rgb);
        _count++;
    }

    // Always the same array: use it before asking for the next one.
    private byte[] Picture(int number)
    {
        _store!.Position = (long)number * _rgb.Length;
        _store.ReadExactly(_rgb);
        return _rgb;
    }

    public string Finish()
    {
        if(_count == 0)
            throw new InvalidOperationException("there's nothing in it");
        var palette = PickColors();
        var nearest = NearestTable(palette);

        using var file = new BufferedStream(File.Create(path), 1 << 20);
        file.Write("GIF89a"u8);
        Short(file, _w);
        Short(file, _h);
        file.WriteByte(0xF7); // 256 colors for the whole file
        file.WriteByte(0);
        file.WriteByte(0);
        file.Write(palette);
        file.Write([0x21, 0xFF, 0x0B]);
        file.Write("NETSCAPE2.0"u8);
        file.Write([3, 1, 0, 0, 0]); // repeat forever

        byte[]? shown = null;
        int written = 0; // hundredths of a second so far
        for(int n = 0; n < _count; n++)
        {
            var now = Shade(Picture(n), nearest);
            int until = (int)MathF.Round((n + 1) * 100f / fps);
            WritePicture(file, now, shown, Math.Max(2, until - written));
            written = until;
            shown = now;
        }
        file.WriteByte(0x3B);
        return path;
    }

    // Median cut over a sample of the clip.
    private byte[] PickColors()
    {
        var counts = new long[32768];
        int step = Math.Max(1, _count / 12);
        for(int f = 0; f < _count; f += step)
        {
            var rgb = Picture(f);
            for(int i = 0; i < rgb.Length; i += 3)
                counts[((rgb[i] >> 3) << 10) | ((rgb[i + 1] >> 3) << 5) | (rgb[i + 2] >> 3)]++;
        }

        static int Channel(int color, int axis) => (color >> (10 - (axis * 5))) & 31;
        var boxes = new List<int[]> { Enumerable.Range(0, 32768).Where(c => counts[c] > 0).ToArray() };
        // How much splitting a box would help: its spread times how much of the picture it covers.
        (float Gain, int Axis) Measure(int[] box)
        {
            if(box.Length < 2)
                return (0f, 0);
            float best = 0;
            int axis = 0;
            double total = box.Sum(c => Math.Pow(counts[c], 0.6)); // small bright details count too
            for(int a = 0; a < 3; a++)
            {
                double mean = box.Sum(c => Math.Pow(counts[c], 0.6) * Channel(c, a)) / total;
                double spread = box.Sum(c => Math.Pow(counts[c], 0.6) * Math.Pow(Channel(c, a) - mean, 2)) * (a == 1 ? 1.5 : a == 0 ? 1.2 : 1.1);
                if(spread > best)
                    (best, axis) = ((float)spread, a);
            }
            return (best, axis);
        }
        var gains = new List<(float Gain, int Axis)> { Measure(boxes[0]) };
        while(boxes.Count < 255)
        {
            int pick = 0;
            for(int i = 1; i < boxes.Count; i++)
                if(gains[i].Gain > gains[pick].Gain)
                    pick = i;
            if(gains[pick].Gain <= 0)
                break;
            int axis = gains[pick].Axis;
            var box = boxes[pick];
            Array.Sort(box, (x, y) => Channel(x, axis).CompareTo(Channel(y, axis)));
            double average = box.Sum(c => Math.Pow(counts[c], 0.6) * Channel(c, axis)) / box.Sum(c => Math.Pow(counts[c], 0.6));
            int cut = 0;
            while(cut < box.Length - 1 && Channel(box[cut], axis) <= average)
                cut++;
            cut = Math.Clamp(cut, 1, box.Length - 1);
            boxes[pick] = box[..cut];
            boxes.Add(box[cut..]);
            gains[pick] = Measure(boxes[pick]);
            gains.Add(Measure(boxes[^1]));
        }

        var palette = new byte[768];
        for(int i = 0; i < boxes.Count; i++)
        {
            double total = Math.Max(1, boxes[i].Sum(c => (double)counts[c]));
            for(int a = 0; a < 3; a++)
                palette[(i * 3) + a] = (byte)Math.Clamp(Math.Round(boxes[i].Sum(c => (double)counts[c] * Channel(c, a)) / total * 255.0 / 31.0), 0, 255);
        }
        for(int i = boxes.Count; i < 255; i++) // unused spots repeat the first color
            palette.AsSpan(0, 3).CopyTo(palette.AsSpan(i * 3));
        return palette;
    }

    private static byte[] NearestTable(byte[] palette)
    {
        var table = new byte[64 * 64 * 64];
        Parallel.For(0, 64, r =>
        {
            for(int g = 0; g < 64; g++)
                for(int b = 0; b < 64; b++)
                {
                    int best = int.MaxValue, pick = 0;
                    int pr = (r * 255) / 63, pg = (g * 255) / 63, pb = (b * 255) / 63;
                    for(int i = 0; i < 255; i++)
                    {
                        int dr = palette[i * 3] - pr, dg = palette[(i * 3) + 1] - pg, db = palette[(i * 3) + 2] - pb;
                        int far = (dr * dr * 3) + (dg * dg * 4) + (db * db * 3);
                        if(far < best)
                            (best, pick) = (far, i);
                    }
                    table[(r << 12) | (g << 6) | b] = (byte)pick;
                }
        });
        return table;
    }

    private static readonly int[] s_pattern =
    [
        0, 32, 8, 40, 2, 34, 10, 42, 48, 16, 56, 24, 50, 18, 58, 26, 12, 44, 4, 36, 14, 46, 6, 38, 60, 28, 52, 20, 62, 30, 54, 22,
        3, 35, 11, 43, 1, 33, 9, 41, 51, 19, 59, 27, 49, 17, 57, 25, 15, 47, 7, 39, 13, 45, 5, 37, 63, 31, 55, 23, 61, 29, 53, 21,
    ];

    private byte[] Shade(byte[] rgb, byte[] nearest)
    {
        var picked = new byte[_w * _h];
        Parallel.For(0, _h, y =>
        {
            for(int x = 0; x < _w; x++)
            {
                int i = (y * _w) + x;
                int nudge = ((s_pattern[((y & 7) * 8) + (x & 7)] * 14) / 64) - 7;
                int r = Math.Clamp(rgb[i * 3] + nudge, 0, 255), g = Math.Clamp(rgb[(i * 3) + 1] + nudge, 0, 255), b = Math.Clamp(rgb[(i * 3) + 2] + nudge, 0, 255);
                picked[i] = nearest[((r * 63 / 255) << 12) | ((g * 63 / 255) << 6) | (b * 63 / 255)];
            }
        });
        return picked;
    }

    private void WritePicture(Stream file, byte[] now, byte[]? shown, int hundredths)
    {
        int x0 = 0, y0 = 0, x1 = _w, y1 = _h;
        if(shown is not null)
        {
            // Only the part that changed.
            x0 = _w; y0 = _h; x1 = 0; y1 = 0;
            for(int y = 0; y < _h; y++)
                for(int x = 0; x < _w; x++)
                    if(now[(y * _w) + x] != shown[(y * _w) + x])
                    {
                        x0 = Math.Min(x0, x); x1 = Math.Max(x1, x + 1);
                        y0 = Math.Min(y0, y); y1 = y + 1;
                    }
            if(x1 <= x0)
                (x0, y0, x1, y1) = (0, 0, 1, 1); // nothing did: one spot, just to pass the time
        }
        file.Write([0x21, 0xF9, 4, (byte)((1 << 2) | (shown is null ? 0 : 1))]);
        Short(file, hundredths);
        file.WriteByte(Transparent);
        file.WriteByte(0);
        file.WriteByte(0x2C);
        Short(file, x0); Short(file, y0); Short(file, x1 - x0); Short(file, y1 - y0);
        file.WriteByte(0);

        var part = new byte[(x1 - x0) * (y1 - y0)];
        for(int y = y0, o = 0; y < y1; y++)
            for(int x = x0; x < x1; x++, o++)
            {
                byte value = now[(y * _w) + x];
                part[o] = shown is not null && shown[(y * _w) + x] == value ? (byte)Transparent : value;
            }
        Pack(file, part);
    }

    // GIF's own packing (LZW, codes of 9 to 12 bits).
    private static void Pack(Stream file, byte[] data)
    {
        file.WriteByte(8);
        const int clear = 256, end = 257;
        var known = new Dictionary<int, int>(4096);
        var block = new byte[255];
        int inBlock = 0, bits = 0, bitCount = 0, size = 9, next = 258;

        void Put(int code)
        {
            bits |= code << bitCount;
            bitCount += size;
            while(bitCount >= 8)
            {
                block[inBlock++] = (byte)bits;
                bits >>= 8;
                bitCount -= 8;
                if(inBlock == 255)
                    Flush();
            }
        }
        void Flush()
        {
            if(inBlock == 0)
                return;
            file.WriteByte((byte)inBlock);
            file.Write(block, 0, inBlock);
            inBlock = 0;
        }

        Put(clear);
        int current = data[0];
        for(int i = 1; i < data.Length; i++)
        {
            int key = (current << 8) | data[i];
            if(known.TryGetValue(key, out int longer))
            {
                current = longer;
                continue;
            }
            Put(current);
            current = data[i];
            if(next == 4096)
            {
                Put(clear);
                known.Clear();
                next = 258;
                size = 9;
                continue;
            }
            if(next == 1 << size)
                size++;
            known[key] = next++;
        }
        Put(current);
        Put(end);
        if(bitCount > 0)
        {
            block[inBlock++] = (byte)bits;
        }
        Flush();
        file.WriteByte(0);
    }

    private static void Short(Stream file, int value)
    {
        file.WriteByte((byte)value);
        file.WriteByte((byte)(value >> 8));
    }

    public void Dispose() => _store?.Dispose(); // deletes the temporary file too
}

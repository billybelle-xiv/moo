using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace Brio.Game.World;

/// <summary>
/// Writes a plain 8-bit PNG, with transparency when there is any. The picture is cut into strips that are packed at the same
/// time: a PNG is one long packed stream, but it may be put together from pieces that were packed on their own.
/// </summary>
public static class PngWriter
{
    private const int StripBytes = 1 << 20; // about this much picture per strip
    private static readonly uint[][] s_crc = MakeCrcTables();

    public static void Write(string path, int width, int height, byte[] rgba, bool keepAlpha = false)
    {
        // Under another name until it's whole: a full disk doesn't leave half a picture behind.
        var part = path + ".part";
        try
        {
            using(var file = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
                Write(file, width, height, rgba, keepAlpha);
            File.Move(part, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(part); } catch { }
            throw;
        }
    }

    internal static void Write(Stream file, int width, int height, byte[] rgba, bool keepAlpha)
    {
        bool solid = !keepAlpha && IsSolid(rgba.AsSpan(0, width * height * 4));
        int size = solid ? 3 : 4, stride = width * size; // nothing see-through: no need to store that for every pixel

        file.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var header = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), (uint)height);
        header[8] = 8;                        // bits per channel
        header[9] = (byte)(solid ? 2 : 6);    // RGB or RGBA
        WriteChunk(file, "IHDR"u8, header);

        int rows = Math.Clamp(StripBytes / (stride + 1), 1, height), count = (height + rows - 1) / rows;
        var packed = new byte[count][];
        var sums = new (uint Sum, long Length)[count];
        Parallel.For(0, count, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount / 2) }, n =>
        {
            int from = n * rows, to = Math.Min(height, from + rows);
            var raw = new byte[(to - from) * (stride + 1)];
            byte[] above = new byte[stride], line = new byte[stride], best = new byte[stride], test = new byte[stride];
            if(from > 0)
                CopyRow(rgba, from - 1, width, size, above);
            for(int y = from; y < to; y++)
            {
                CopyRow(rgba, y, width, size, line);
                int at = (y - from) * (stride + 1);
                raw[at] = Filter(line, above, size, ref best, ref test);
                best.CopyTo(raw, at + 1);
                (above, line) = (line, above);
            }
            sums[n] = (Adler(raw), raw.Length);
            using var into = new MemoryStream(raw.Length / 2);
            if(n == 0)
                into.Write([0x78, 0x01]);
            using(var deflate = new DeflateStream(into, CompressionLevel.Fastest, leaveOpen: true))
            {
                deflate.Write(raw);
                deflate.Flush(); // ends on a whole byte, and says there's more to come
                packed[n] = into.ToArray();
            }
        });

        uint whole = 1;
        foreach(var (sum, length) in sums)
            whole = Join(whole, sum, length);
        foreach(var piece in packed)
            WriteChunk(file, "IDAT"u8, piece);
        Span<byte> end = stackalloc byte[6];
        end[0] = 0x03; // an empty last piece
        end[1] = 0x00;
        BinaryPrimitives.WriteUInt32BigEndian(end[2..], whole);
        WriteChunk(file, "IDAT"u8, end);
        WriteChunk(file, "IEND"u8, []);
    }

    private static bool IsSolid(ReadOnlySpan<byte> rgba)
    {
        foreach(uint pixel in MemoryMarshal.Cast<byte, uint>(rgba))
            if(pixel < 0xFF000000u)
                return false;
        return true;
    }

    private static void CopyRow(byte[] rgba, int y, int width, int size, byte[] into)
    {
        var from = rgba.AsSpan(y * width * 4, width * 4);
        if(size == 4)
        {
            from.CopyTo(into);
            return;
        }
        for(int x = 0, i = 0, o = 0; x < width; x++, i += 4, o += 3)
        {
            into[o] = from[i];
            into[o + 1] = from[i + 1];
            into[o + 2] = from[i + 2];
        }
    }

    // Neighbors look alike, so what's different from them packs much better than the colors themselves. Per row: the kind that leaves the least.
    private static byte Filter(byte[] line, byte[] above, int size, ref byte[] best, ref byte[] test)
    {
        byte kind = 1;
        Sub(line, size, best);
        long least = Left(best);
        Up(line, above, test);
        if(Left(test) is var up && up < least)
            (kind, least, best, test) = (2, up, test, best);
        Paeth(line, above, size, test);
        if(Left(test) is var paeth && paeth < least)
            (kind, best, test) = (4, test, best);
        return kind;
    }

    private static void Sub(ReadOnlySpan<byte> line, int size, Span<byte> into)
    {
        line[..size].CopyTo(into);
        Minus(line[size..], line[..^size], into[size..]);
    }

    private static void Up(ReadOnlySpan<byte> line, ReadOnlySpan<byte> above, Span<byte> into) => Minus(line, above, into);

    private static void Minus(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, Span<byte> into)
    {
        int i = 0, n = Vector<byte>.Count;
        for(; i <= a.Length - n; i += n)
            (new Vector<byte>(a[i..]) - new Vector<byte>(b[i..])).CopyTo(into[i..]);
        for(; i < a.Length; i++)
            into[i] = (byte)(a[i] - b[i]);
    }

    private static void Paeth(ReadOnlySpan<byte> line, ReadOnlySpan<byte> above, int size, Span<byte> into)
    {
        for(int i = 0; i < size; i++)
            into[i] = (byte)(line[i] - above[i]);
        int from = size, n = Vector<byte>.Count;
        for(; from <= line.Length - n; from += n)
        {
            Vector<byte> now = new(line[from..]), left = new(line[(from - size)..]), up = new(above[from..]), corner = new(above[(from - size)..]);
            Vector.Widen(left, out var a0, out var a1);
            Vector.Widen(up, out var b0, out var b1);
            Vector.Widen(corner, out var c0, out var c1);
            (now - Vector.Narrow(Pick(a0, b0, c0), Pick(a1, b1, c1))).CopyTo(into[from..]);
        }
        for(int i = from; i < line.Length; i++)
        {
            int a = line[i - size], b = above[i], c = above[i - size];
            int pa = Math.Abs(b - c), pb = Math.Abs(a - c), pc = Math.Abs(a + b - c - c);
            into[i] = (byte)(line[i] - (pa <= pb && pa <= pc ? a : pb <= pc ? b : c));
        }
    }

    // Of the three neighbors: the one closest to what they add up to.
    private static Vector<ushort> Pick(Vector<ushort> a, Vector<ushort> b, Vector<ushort> c)
    {
        Vector<short> toB = Vector.AsVectorInt16(b) - Vector.AsVectorInt16(c), toA = Vector.AsVectorInt16(a) - Vector.AsVectorInt16(c);
        Vector<short> pa = Vector.Abs(toB), pb = Vector.Abs(toA), pc = Vector.Abs(toA + toB);
        var useA = Vector.LessThanOrEqual(pa, pb) & Vector.LessThanOrEqual(pa, pc);
        return Vector.ConditionalSelect(Vector.AsVectorUInt16(useA), a, Vector.ConditionalSelect(Vector.AsVectorUInt16(Vector.LessThanOrEqual(pb, pc)), b, c));
    }

    // How much is left, counting 255 as -1.
    private static long Left(ReadOnlySpan<byte> data)
    {
        long sum = 0;
        int i = 0, n = Vector<sbyte>.Count;
        for(; i <= data.Length - n;)
        {
            var part = Vector<ushort>.Zero;
            for(int k = 0; k < 128 && i <= data.Length - n; k++, i += n) // (no more, or it runs over)
            {
                var bytes = new Vector<byte>(data[i..]);
                Vector.Widen(Vector.Min(bytes, Vector<byte>.Zero - bytes), out var low, out var high);
                part += low + high;
            }
            Vector.Widen(part, out var a, out var b);
            sum += Vector.Sum(a) + Vector.Sum(b);
        }
        for(; i < data.Length; i++)
            sum += Math.Min(data[i], (byte)-data[i]);
        return sum;
    }

    // ---------- The checks a PNG has in it ----------

    private const uint Prime = 65521;

    private static uint Adler(ReadOnlySpan<byte> data)
    {
        uint a = 1, b = 0;
        while(data.Length > 0)
        {
            var part = data[..Math.Min(5552, data.Length)]; // the most before it runs over
            foreach(var x in part)
            {
                a += x;
                b += a;
            }
            a %= Prime;
            b %= Prime;
            data = data[part.Length..];
        }
        return (b << 16) | a;
    }

    /// <summary>The check over two pieces, from the ones of each.</summary>
    private static uint Join(uint first, uint second, long length)
    {
        ulong a1 = first & 0xFFFF, b1 = first >> 16, a2 = second & 0xFFFF, b2 = second >> 16, rest = (ulong)(length % Prime);
        ulong a = (a1 + a2 + Prime - 1) % Prime;
        ulong b = (b1 + b2 + (rest * (a1 + Prime - 1))) % Prime;
        return (uint)((b << 16) | a);
    }

    private static void WriteChunk(Stream s, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(number, (uint)data.Length);
        s.Write(number);
        s.Write(type);
        s.Write(data);
        BinaryPrimitives.WriteUInt32BigEndian(number, ~Crc(Crc(0xFFFFFFFF, type), data));
        s.Write(number);
    }

    // Eight bytes at a time.
    private static uint Crc(uint crc, ReadOnlySpan<byte> data)
    {
        var t = s_crc;
        while(data.Length >= 8)
        {
            uint one = BinaryPrimitives.ReadUInt32LittleEndian(data) ^ crc, two = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
            crc = t[7][one & 0xFF] ^ t[6][(one >> 8) & 0xFF] ^ t[5][(one >> 16) & 0xFF] ^ t[4][one >> 24]
                ^ t[3][two & 0xFF] ^ t[2][(two >> 8) & 0xFF] ^ t[1][(two >> 16) & 0xFF] ^ t[0][two >> 24];
            data = data[8..];
        }
        foreach(var b in data)
            crc = t[0][(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }

    private static uint[][] MakeCrcTables()
    {
        var tables = new uint[8][];
        for(int k = 0; k < 8; k++)
        {
            tables[k] = new uint[256];
            for(uint n = 0; n < 256; n++)
            {
                uint c = k == 0 ? n : tables[k - 1][n];
                if(k > 0)
                {
                    tables[k][n] = tables[0][c & 0xFF] ^ (c >> 8);
                    continue;
                }
                for(int bit = 0; bit < 8; bit++)
                    c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                tables[0][n] = c;
            }
        }
        return tables;
    }
}

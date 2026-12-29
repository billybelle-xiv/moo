using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace Brio.Game.World.Clips;

/// <summary>
/// Writes a see-through video: a QuickTime .mov with the lossless "Animation" codec, which editors like
/// Photoshop, After Effects, Premiere and DaVinci know. Rows are packed (runs of the same pixel, and
/// empty stretches skipped), so a few particles on nothing stay small.
/// </summary>
public sealed class MovWriter : IClipWriter
{
    private readonly string _path;
    private readonly int _fps;
    private readonly FileStream _file;
    private readonly List<uint> _sizes = [];
    private readonly List<long> _places = [];
    private int _w, _h;

    public MovWriter(string path, int fps)
    {
        _path = path;
        _fps = fps;
        _file = File.Create(path);
        Atom(_file, "ftyp", [.. "qt  "u8, 0, 0, 2, 0, .. "qt  "u8]);
        // The pictures: an atom with a long size, filled in at the end.
        Big(_file, 1);
        _file.Write("mdat"u8);
        _file.Write(new byte[8]);
    }

    private const int DataStart = 20; // after ftyp

    public void Add(byte[] rgba, int width, int height)
    {
        if(_sizes.Count == 0)
            (_w, _h) = (width, height);
        else if(width != _w || height != _h)
            throw new InvalidOperationException("the pictures aren't all the same size");

        var rows = new byte[height][];
        Parallel.For(0, height, y => rows[y] = Row(rgba, y * width * 4, width));
        int size = 6;
        foreach(var row in rows)
            size += row.Length;
        _places.Add(_file.Position);
        _sizes.Add((uint)size);
        Big(_file, (uint)size);
        _file.Write([0, 0]); // the whole picture
        foreach(var row in rows)
            _file.Write(row);
    }

    // One row: skip byte, then (count, pixels) or (-count, one pixel) until -1. Pixels are alpha, r, g, b.
    private static byte[] Row(byte[] rgba, int start, int width)
    {
        var o = new List<byte>(256) { 1 }; // 1 = skip nothing
        uint At(int x)
        {
            int i = start + (x * 4);
            return rgba[i + 3] == 0 ? 0u : ((uint)rgba[i + 3] << 24) | ((uint)rgba[i] << 16) | ((uint)rgba[i + 1] << 8) | rgba[i + 2];
        }
        void Put(uint p)
        {
            o.Add((byte)(p >> 24));
            o.Add((byte)(p >> 16));
            o.Add((byte)(p >> 8));
            o.Add((byte)p);
        }
        int at = 0;
        while(at < width)
        {
            uint p = At(at);
            int run = 1;
            while(at + run < width && run < 127 && At(at + run) == p)
                run++;
            if(run >= 2)
            {
                o.Add((byte)-run);
                Put(p);
                at += run;
                continue;
            }
            int from = at++;
            while(at < width && at - from < 127 && !(at + 1 < width && At(at) == At(at + 1)))
                at++;
            o.Add((byte)(at - from));
            for(int x = from; x < at; x++)
                Put(At(x));
        }
        o.Add(0xFF);
        return [.. o];
    }

    public string Finish()
    {
        if(_sizes.Count == 0)
            throw new InvalidOperationException("there's nothing in it");
        long end = _file.Position;
        _file.Position = DataStart + 8;
        Big(_file, (uint)((end - DataStart) >> 32));
        Big(_file, (uint)(end - DataStart));
        _file.Position = end;

        uint frames = (uint)_sizes.Count, scale = (uint)_fps;
        byte[] matrix = Bytes(b => { foreach(uint v in new uint[] { 0x10000, 0, 0, 0, 0x10000, 0, 0, 0, 0x40000000 }) Big(b, v); });

        var mvhd = Full("mvhd", b =>
        {
            Big(b, 0); Big(b, 0); Big(b, scale); Big(b, frames);
            Big(b, 0x10000); b.Write([1, 0]); b.Write(new byte[10]);
            b.Write(matrix); b.Write(new byte[24]); Big(b, 2);
        });
        var tkhd = Full("tkhd", b =>
        {
            Big(b, 0); Big(b, 0); Big(b, 1); Big(b, 0); Big(b, frames);
            b.Write(new byte[16]); b.Write(matrix); Big(b, (uint)_w << 16); Big(b, (uint)_h << 16);
        }, 0xF);
        var mdhd = Full("mdhd", b => { Big(b, 0); Big(b, 0); Big(b, scale); Big(b, frames); Big(b, 0); });
        var media = Full("hdlr", b => { b.Write("mhlrvide"u8); b.Write(new byte[12]); b.WriteByte(0); });
        var data = Full("hdlr", b => { b.Write("dhlrurl "u8); b.Write(new byte[12]); b.WriteByte(0); });
        var vmhd = Full("vmhd", b => { Short(b, 0x100); b.Write(new byte[6]); }, 1); // straight alpha
        var dinf = Box("dinf", Full("dref", b => { Big(b, 1); b.Write(Full("url ", _ => { }, 1)); }));
        var stsd = Full("stsd", b =>
        {
            Big(b, 1);
            b.Write(Box("rle ", Bytes(e =>
            {
                e.Write(new byte[6]); Short(e, 1);
                Short(e, 0); Short(e, 0); e.Write(new byte[4]); Big(e, 0); Big(e, 1023);
                Short(e, _w); Short(e, _h); Big(e, 72 << 16); Big(e, 72 << 16); Big(e, 0); Short(e, 1);
                var name = new byte[32];
                name[0] = 9;
                Encoding.ASCII.GetBytes("Animation").CopyTo(name, 1);
                e.Write(name); Short(e, 32); Short(e, 0xFFFF);
            })));
        });
        var stts = Full("stts", b => { Big(b, 1); Big(b, frames); Big(b, 1); });
        var stsc = Full("stsc", b => { Big(b, 1); Big(b, 1); Big(b, 1); Big(b, 1); });
        var stsz = Full("stsz", b => { Big(b, 0); Big(b, frames); foreach(uint s in _sizes) Big(b, s); });
        var co64 = Full("co64", b => { Big(b, frames); foreach(long p in _places) { Big(b, (uint)(p >> 32)); Big(b, (uint)p); } });

        _file.Write(Box("moov", mvhd, Box("trak", tkhd, Box("mdia", mdhd, media,
            Box("minf", vmhd, data, dinf, Box("stbl", stsd, stts, stsc, stsz, co64))))));
        _file.Dispose();
        return _path;
    }

    private static byte[] Bytes(Action<Stream> fill)
    {
        using var m = new MemoryStream();
        fill(m);
        return m.ToArray();
    }

    private static byte[] Box(string name, params byte[][] parts) => Bytes(b =>
    {
        int size = 8;
        foreach(var p in parts)
            size += p.Length;
        Big(b, (uint)size);
        b.Write(Encoding.ASCII.GetBytes(name));
        foreach(var p in parts)
            b.Write(p);
    });

    private static byte[] Full(string name, Action<Stream> fill, uint flags = 0) => Box(name, Bytes(b => { Big(b, flags); fill(b); }));
    private static void Atom(Stream s, string name, byte[] data) => s.Write(Box(name, data));
    private static void Big(Stream s, uint v) => s.Write([(byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v]);
    private static void Short(Stream s, int v) => s.Write([(byte)(v >> 8), (byte)v]);

    public void Dispose() => _file.Dispose();
}

/// <summary>A folder of numbered transparent PNGs: opens everywhere, one layer per frame.</summary>
public sealed class PngFolderWriter(string folder, string name) : IClipWriter
{
    private int _count;
    private string _first = string.Empty;

    public void Add(byte[] rgba, int width, int height)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, $"{name}_{++_count:0000}.png");
        PngWriter.Write(path, width, height, rgba, keepAlpha: true); // (every frame the same kind: video editors want that)
        if(_count == 1)
            _first = path;
    }

    public string Finish() => _count > 0 ? _first : throw new InvalidOperationException("there's nothing in it");
    public void Dispose() { }
}

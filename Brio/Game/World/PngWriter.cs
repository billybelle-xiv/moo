using System;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace Brio.Game.World;

/// <summary>Writes a plain 8-bit RGBA PNG (with transparency).</summary>
public static class PngWriter
{
    private static readonly uint[] CrcTable = MakeCrcTable();

    public static void Write(string path, int width, int height, byte[] rgba)
    {
        using var file = File.Create(path);

        file.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        var header = new byte[13];
        WriteBigEndian(header, 0, (uint)width);
        WriteBigEndian(header, 4, (uint)height);
        header[8] = 8;  // bits per channel
        header[9] = 6;  // RGBA
        WriteChunk(file, "IHDR", header);

        using(var raw = new MemoryStream())
        {
            using(var z = new ZLibStream(raw, CompressionLevel.Fastest, leaveOpen: true))
            {
                int stride = width * 4;
                for(int y = 0; y < height; y++)
                {
                    z.WriteByte(0); // no filter
                    z.Write(rgba, y * stride, stride);
                }
            }
            WriteChunk(file, "IDAT", raw.ToArray());
        }

        WriteChunk(file, "IEND", []);
    }

    private static void WriteChunk(Stream s, string type, byte[] data)
    {
        var len = new byte[4];
        WriteBigEndian(len, 0, (uint)data.Length);
        s.Write(len);
        var typeBytes = Encoding.ASCII.GetBytes(type);
        s.Write(typeBytes);
        s.Write(data);

        uint crc = 0xFFFFFFFF;
        crc = Update(crc, typeBytes);
        crc = Update(crc, data);
        var crcBytes = new byte[4];
        WriteBigEndian(crcBytes, 0, crc ^ 0xFFFFFFFF);
        s.Write(crcBytes);
    }

    private static uint Update(uint crc, byte[] data)
    {
        foreach(var b in data)
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }

    private static uint[] MakeCrcTable()
    {
        var table = new uint[256];
        for(uint n = 0; n < 256; n++)
        {
            uint c = n;
            for(int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }

    private static void WriteBigEndian(byte[] buffer, int offset, uint value)
    {
        buffer[offset] = (byte)(value >> 24);
        buffer[offset + 1] = (byte)(value >> 16);
        buffer[offset + 2] = (byte)(value >> 8);
        buffer[offset + 3] = (byte)value;
    }
}

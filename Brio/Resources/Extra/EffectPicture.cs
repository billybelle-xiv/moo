using Dalamud.Plugin.Services;
using Lumina.Data;
using Lumina.Data.Files;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Numerics;
using System.Text;

namespace Brio.Resources.Extra;

/// <summary>
/// BillyBrio: a picture of an effect. Playing it takes the whole game, so this shows what it's made of: its textures, in its own colors, glowing on dark.
/// </summary>
public static class EffectPicture
{
    private const int Size = ModelPicture.Size;

    public static byte[]? Draw(IDataManager data, string path)
    {
        if(!data.FileExists(path) || data.GetFile<FileResource>(path) is not { } file)
            return null;
        var bytes = file.Data;

        var textures = new List<ModelPicture.Paint>();
        foreach(var name in Names(bytes, ".atex"))
        {
            if(textures.Count == 4)
                break;
            // Those bend what's behind them, or say which way a surface faces: nothing to look at.
            if(name.Contains("_n.", StringComparison.Ordinal) || name.Contains("nml", StringComparison.OrdinalIgnoreCase) || name.Contains("norm", StringComparison.OrdinalIgnoreCase) || name.Contains("dist", StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                if(data.FileExists(name) && data.GetFile<TexFile>(name) is { } tex && Small(tex) is { } paint && HasShape(paint))
                    textures.Add(paint);
            }
            catch(Exception) { } // the others will do
        }
        if(textures.Count == 0)
            return null;
        return Compose(textures, Colors(bytes));
    }

    /// <summary>Every path in there that ends like this, each one once.</summary>
    public static List<string> Names(ReadOnlySpan<byte> bytes, string ending)
    {
        var found = new List<string>();
        var end = Encoding.ASCII.GetBytes(ending);
        int at = 0;
        while(bytes[at..].IndexOf(end) is >= 0 and var next)
        {
            int stop = at + next + end.Length, start = at + next;
            while(start > at && bytes[start - 1] is >= 0x21 and < 0x7F)
                start--;
            var name = Encoding.ASCII.GetString(bytes[start..stop]);
            if(name.Length > ending.Length + 4 && name.Contains('/') && !found.Contains(name))
                found.Add(name);
            at = stop;
        }
        return found;
    }

    private static ModelPicture.Paint? Small(TexFile tex)
    {
        int mip = 0, most = Math.Max(1, tex.TextureBuffer.MipmapAllocations.Length);
        while(mip + 1 < most && Math.Max(tex.TextureBuffer.WidthOfMipmap(mip), tex.TextureBuffer.HeightOfMipmap(mip)) > 128)
            mip++;
        var small = tex.TextureBuffer.Filter(mip, 0, TexFile.TextureFormat.B8G8R8A8);
        return small.Width < 8 || small.Height < 8 || small.RawData.Length < small.Width * small.Height * 4 ? null
            : ModelReader.Smaller(small.Width, small.Height, small.RawData);
    }

    private static float Glow(ModelPicture.Paint p, int spot) => MathF.Max(p.Bgra[spot], MathF.Max(p.Bgra[spot + 1], p.Bgra[spot + 2])) / 255f * (p.Bgra[spot + 3] / 255f);

    // All one color or nearly empty: nothing to recognize.
    private static bool HasShape(ModelPicture.Paint p)
    {
        float low = 1f, high = 0f;
        for(int i = 0; i + 3 < p.Bgra.Length; i += 4)
        {
            float v = Glow(p, i);
            (low, high) = (MathF.Min(low, v), MathF.Max(high, v));
        }
        return high - low > 0.15f;
    }

    /// <summary>The colors its sparks and flames get, the strongest first. "RGB" lists with keys: when, how, red, green, blue.</summary>
    internal static List<Vector3> Colors(ReadOnlySpan<byte> bytes)
    {
        var all = new Dictionary<int, (Vector3 Color, int Count)>();
        for(int at = 0; at + 8 < bytes.Length;)
        {
            int next = bytes[at..].IndexOf("BGR\0"u8); // (names are written backwards)
            if(next < 0)
                break;
            at += next + 4;
            if(at + 4 > bytes.Length)
                break;
            int size = BinaryPrimitives.ReadInt32LittleEndian(bytes[at..]);
            if(size is <= 0 or > 1 << 16 || at + 4 + size > bytes.Length)
                continue;
            var inside = bytes.Slice(at + 4, size);
            int keys = inside.IndexOf("syeK"u8);
            if(keys < 0 || keys + 8 > inside.Length)
                continue;
            int length = Math.Min(BinaryPrimitives.ReadInt32LittleEndian(inside[(keys + 4)..]), inside.Length - keys - 8);
            for(int k = keys + 8; k + 16 <= keys + 8 + length; k += 16)
            {
                var c = new Vector3(BinaryPrimitives.ReadSingleLittleEndian(inside[(k + 4)..]), BinaryPrimitives.ReadSingleLittleEndian(inside[(k + 8)..]), BinaryPrimitives.ReadSingleLittleEndian(inside[(k + 12)..]));
                float most = MathF.Max(c.X, MathF.Max(c.Y, c.Z)), least = MathF.Min(c.X, MathF.Min(c.Y, c.Z));
                if(!float.IsFinite(most) || most is < 0.05f or > 100f || least < 0f)
                    continue;
                c /= MathF.Max(1f, most);
                int bucket = ((int)(c.X * 4.99f) * 25) + ((int)(c.Y * 4.99f) * 5) + (int)(c.Z * 4.99f);
                var had = all.GetValueOrDefault(bucket);
                all[bucket] = ((had.Color * had.Count + c) / (had.Count + 1), had.Count + 1);
            }
        }
        // Real colors say more than white.
        static float Strength(Vector3 c) => (MathF.Max(c.X, MathF.Max(c.Y, c.Z)) - MathF.Min(c.X, MathF.Min(c.Y, c.Z))) + 0.15f;
        var list = new List<Vector3>();
        foreach(var (color, _) in System.Linq.Enumerable.OrderByDescending(all.Values, v => v.Count * Strength(v.Color)))
            list.Add(color);
        return list;
    }

    // The first one big, the others smaller around it, all adding up like light does.
    private static readonly (float X, float Y, float Size)[] s_spots = [(0.5f, 0.5f, 0.94f), (0.27f, 0.72f, 0.5f), (0.74f, 0.28f, 0.46f), (0.75f, 0.74f, 0.4f)];

    private static byte[] Compose(List<ModelPicture.Paint> textures, List<Vector3> colors)
    {
        var sum = new Vector3[Size * Size];
        for(int t = 0; t < textures.Count; t++)
        {
            var paint = textures[t];
            var (cx, cy, part) = s_spots[t];
            var tint = colors.Count == 0 ? Vector3.One : colors[t % colors.Count];
            float strength = t == 0 ? 1f : 0.6f, scale = part * Size / Math.Max(paint.Width, paint.Height);
            int left = (int)((cx * Size) - (paint.Width * scale / 2f)), top = (int)((cy * Size) - (paint.Height * scale / 2f));
            int width = (int)(paint.Width * scale), height = (int)(paint.Height * scale);
            for(int y = Math.Max(0, -top); y < height && top + y < Size; y++)
            {
                for(int x = Math.Max(0, -left); x < width && left + x < Size; x++)
                {
                    int spot = ((Math.Min(paint.Height - 1, (int)(y / scale)) * paint.Width) + Math.Min(paint.Width - 1, (int)(x / scale))) * 4;
                    var c = new Vector3(paint.Bgra[spot + 2], paint.Bgra[spot + 1], paint.Bgra[spot]) / 255f * (paint.Bgra[spot + 3] / 255f);
                    // Fades out to the sides, so there are no hard corners.
                    float dx = ((x + 0.5f) / width * 2f) - 1f, dy = ((y + 0.5f) / height * 2f) - 1f;
                    float edge = Math.Clamp((1.15f - MathF.Sqrt((dx * dx) + (dy * dy))) * 3f, 0f, 1f);
                    sum[((top + y) * Size) + left + x] += c * tint * (strength * edge * 1.3f);
                }
            }
        }

        // Some would be one white blob: turned down until you can see a shape.
        float bright = 0f;
        foreach(var c in sum)
            bright += MathF.Min(2f, MathF.Max(c.X, MathF.Max(c.Y, c.Z)));
        bright /= sum.Length;
        float less = bright > 0.38f ? 0.38f / bright : 1f;

        var rgba = new byte[Size * Size * 4];
        for(int i = 0; i < sum.Length; i++)
        {
            var c = new Vector3(0.07f, 0.07f, 0.11f) + (sum[i] * less);
            float over = MathF.Max(0f, MathF.Max(c.X, MathF.Max(c.Y, c.Z)) - 1f);
            c = Vector3.Min(c + new Vector3(over * 0.35f), Vector3.One) * 255f; // the brightest spots go to white
            (rgba[i * 4], rgba[(i * 4) + 1], rgba[(i * 4) + 2], rgba[(i * 4) + 3]) = ((byte)c.X, (byte)c.Y, (byte)c.Z, 255);
        }
        return rgba;
    }
}

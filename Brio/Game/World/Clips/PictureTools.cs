using System;
using System.Threading.Tasks;

namespace Brio.Game.World.Clips;

/// <summary>Small helpers for finished pictures (RGBA, 8 bits).</summary>
public static class PictureTools
{
    /// <summary>The size a picture gets when its short side may be at most this long. Always even, as video needs.</summary>
    public static (int W, int H) Fit(int w, int h, int shortSide, int longest = 3840)
    {
        double k = shortSide > 0 ? Math.Min(1.0, shortSide / (double)Math.Min(w, h)) : 1.0;
        k = Math.Min(k, longest / (double)Math.Max(w, h));
        return (Math.Max(2, (int)Math.Round(w * k / 2) * 2), Math.Max(2, (int)Math.Round(h * k / 2) * 2));
    }

    /// <summary>Makes a picture smaller, every new pixel the average of the ones it covers.</summary>
    public static byte[] Shrink(byte[] src, int w, int h, int nw, int nh)
    {
        if(nw == w && nh == h)
            return src;
        var wide = new float[nw * h * 4];
        double sx = w / (double)nw, sy = h / (double)nh;
        Parallel.For(0, h, y =>
        {
            for(int x = 0; x < nw; x++)
            {
                double from = x * sx, to = (x + 1) * sx;
                float r = 0, g = 0, b = 0, a = 0;
                for(int i = (int)from; i < Math.Min(w, Math.Ceiling(to)); i++)
                {
                    float part = (float)(Math.Min(i + 1, to) - Math.Max(i, from));
                    int s = ((y * w) + i) * 4;
                    float alpha = src[s + 3] * part;
                    r += src[s] * alpha; g += src[s + 1] * alpha; b += src[s + 2] * alpha; a += alpha;
                }
                int o = ((y * nw) + x) * 4;
                wide[o] = r; wide[o + 1] = g; wide[o + 2] = b; wide[o + 3] = a;
            }
        });
        var result = new byte[nw * nh * 4];
        float all = (float)(sx * sy);
        Parallel.For(0, nh, y =>
        {
            double from = y * sy, to = (y + 1) * sy;
            for(int x = 0; x < nw; x++)
            {
                float r = 0, g = 0, b = 0, a = 0;
                for(int i = (int)from; i < Math.Min(h, Math.Ceiling(to)); i++)
                {
                    float part = (float)(Math.Min(i + 1, to) - Math.Max(i, from));
                    int s = ((i * nw) + x) * 4;
                    r += wide[s] * part; g += wide[s + 1] * part; b += wide[s + 2] * part; a += wide[s + 3] * part;
                }
                if(a <= 0.001f)
                    continue;
                int o = ((y * nw) + x) * 4;
                result[o] = (byte)Math.Clamp((r / a) + 0.5f, 0f, 255f);
                result[o + 1] = (byte)Math.Clamp((g / a) + 0.5f, 0f, 255f);
                result[o + 2] = (byte)Math.Clamp((b / a) + 0.5f, 0f, 255f);
                result[o + 3] = (byte)Math.Clamp((a / all) + 0.5f, 0f, 255f);
            }
        });
        return result;
    }
}

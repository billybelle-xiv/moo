using System;
using System.Numerics;
using System.Threading.Tasks;

namespace Brio.Game.World;

/// <summary>
/// BillyBrio: a "filter on the lens" for the whole picture in GPose: warming/cooling, tint,
/// exposure, contrast, saturation, split toning, film looks, glow (pro-mist) and vignette.
/// Shown live (CameraFilterRenderer) and put into normal screenshots (GradeImage, the same math).
/// Transparent screenshots are left as they are.
/// </summary>
public static class CameraFilter
{
    public static bool Enabled;
    public static float Exposure;        // stops, -2..2
    public static float Temperature;     // -1 cool .. +1 warm (like an 80A/81A filter)
    public static float Tint;            // -1 green .. +1 magenta
    public static float Contrast = 1f;   // 0.5..1.5
    public static float Saturation = 1f; // 0..2
    public static Vector3 ShadowColor = new(0.18f, 0.42f, 0.52f);
    public static Vector3 HighlightColor = new(1f, 0.78f, 0.58f);
    public static float SplitAmount;     // 0..1
    public static float SplitBalance;    // -1 more shadows .. +1 more highlights
    public static int Look;              // see LookNames
    public static float LookAmount = 1f;
    public static float Glow;            // 0..1
    public static float GlowThreshold = 0.7f;
    public static float Vignette;        // 0..1

    public static readonly string[] LookNames = ["None", "Bleach bypass", "Cross-process", "Faded film", "Sepia", "Duotone", "Black & white", "Vintage warm", "Moody teal"];
    public static readonly string[] LookTips =
    [
        "No look, just the settings below.",
        "Silvery, contrasty and less colorful: gritty war-movie look.",
        "Punchy, shifted colors with yellow highlights, like film developed in the wrong chemicals.",
        "Lifted blacks and soft, faded colors, like an old print.",
        "Warm brown monochrome, like an old photo.",
        "Two colors only: the shadow color in the dark parts, the highlight color in the bright parts.",
        "Classic black and white.",
        "Warm, slightly faded, rich reds: a 70s film stock.",
        "Teal shadows, warm skin: the modern cinema look.",
    ];

    public static bool IsActive => Enabled && !IsNeutral && !Comparing;

    // ---------- Before / after ----------
    private static long s_compareUntil;
    /// <summary>The eye next to the before / after button: stays until you click it again.</summary>
    public static bool CompareOn;

    /// <summary>True while you hold the before / after button: the filter and BillyBloom step aside.</summary>
    public static bool Comparing => CompareOn || System.Environment.TickCount64 < s_compareUntil;

    /// <summary>Called every frame the button is held.</summary>
    public static void Compare() => s_compareUntil = System.Environment.TickCount64 + 150;

    private static bool IsNeutral =>
        Exposure == 0 && Temperature == 0 && Tint == 0 && Contrast == 1 && Saturation == 1 &&
        SplitAmount == 0 && (Look == 0 || LookAmount == 0) && Glow == 0 && Vignette == 0;

    public static void Reset()
    {
        Exposure = 0; Temperature = 0; Tint = 0; Contrast = 1; Saturation = 1;
        SplitAmount = 0; SplitBalance = 0; Look = 0; LookAmount = 1; Glow = 0; GlowThreshold = 0.7f; Vignette = 0;
    }

    /// <summary>The numbers the shader gets (keep in step with CameraFilterRenderer's shader).</summary>
    public struct Values
    {
        public Vector4 A;      // exposure multiplier, contrast, saturation, temperature
        public Vector4 B;      // tint, split amount, split balance, look
        public Vector4 Shadow; // rgb, look amount
        public Vector4 High;   // rgb, glow
        public Vector4 C;      // glow threshold, vignette, width, height
    }

    public static Values Snapshot(float width, float height) => new()
    {
        A = new Vector4(MathF.Pow(2f, Math.Clamp(Exposure, -4f, 4f)), Contrast, Saturation, Temperature),
        B = new Vector4(Tint, SplitAmount, SplitBalance, Look),
        Shadow = new Vector4(ShadowColor, LookAmount),
        High = new Vector4(HighlightColor, Glow),
        C = new Vector4(Math.Clamp(GlowThreshold, 0f, 0.99f), Vignette, width, height),
    };

    // ---------- The grade (same as the shader) ----------

    private static float Lum(Vector3 c) => (c.X * 0.2126f) + (c.Y * 0.7152f) + (c.Z * 0.0722f);
    private static float Sat01(float x) => Math.Clamp(x, 0f, 1f);
    private static Vector3 Sat01(Vector3 c) => Vector3.Clamp(c, Vector3.Zero, Vector3.One);
    private static float SmoothStep(float a, float b, float x)
    {
        float t = Sat01((x - a) / (b - a));
        return t * t * (3f - (2f * t));
    }
    private static float OverlayCh(float a, float b) => a < 0.5f ? 2f * a * b : 1f - (2f * (1f - a) * (1f - b));
    private static Vector3 Overlay(Vector3 a, Vector3 b) => new(OverlayCh(a.X, b.X), OverlayCh(a.Y, b.Y), OverlayCh(a.Z, b.Z));

    public static Vector3 Grade(Vector3 c, Vector2 uv, in Values v)
    {
        c *= v.A.X;
        float t = v.A.W;
        c *= new Vector3(1f + (0.12f * t), 1f + (0.02f * t), 1f - (0.18f * t));
        float m = v.B.X;
        c *= new Vector3(1f + (0.06f * m), 1f - (0.10f * m), 1f + (0.06f * m));
        c = Sat01(c);

        int look = (int)(v.B.W + 0.5f);
        if(look > 0 && v.Shadow.W > 0)
        {
            float l = Lum(c);
            Vector3 lk = c;
            switch(look)
            {
                case 1: lk = Vector3.Lerp(Overlay(c, new Vector3(l)), new Vector3(l), 0.35f); break;
                case 2:
                    lk = new Vector3(SmoothStep(0.05f, 0.95f, c.X) * 1.05f, (SmoothStep(0f, 1f, c.Y) * 0.98f) + 0.02f, (c.Z * 0.75f) + 0.12f);
                    break;
                case 3:
                    lk = (c * 0.85f) + new Vector3(0.07f);
                    lk = Vector3.Lerp(new Vector3(Lum(lk)), lk, 0.8f) + new Vector3(0.02f, 0.01f, -0.01f);
                    break;
                case 4: lk = (new Vector3(l) * new Vector3(1.07f, 0.86f, 0.62f)) + new Vector3(0.02f, 0f, 0f); break;
                case 5: lk = Vector3.Lerp(new Vector3(v.Shadow.X, v.Shadow.Y, v.Shadow.Z), new Vector3(v.High.X, v.High.Y, v.High.Z), SmoothStep(0f, 1f, l)); break;
                case 6: lk = new Vector3(Sat01(((l - 0.5f) * 1.15f) + 0.5f)); break;
                case 7:
                    lk = new Vector3(MathF.Pow(c.X, 0.95f) * 1.06f, c.Y, MathF.Pow(c.Z, 1.1f) * 0.88f);
                    lk = (lk * 0.94f) + new Vector3(0.04f);
                    break;
                case 8:
                    lk = c + (new Vector3(-0.05f, 0.02f, 0.06f) * (1f - l)) + (new Vector3(0.05f, 0.01f, -0.04f) * l);
                    break;
            }
            c = Vector3.Lerp(c, Sat01(lk), Sat01(v.Shadow.W));
        }

        if(v.B.Y > 0)
        {
            float l = Lum(c);
            float w = SmoothStep(0f, 1f, Sat01(l + (v.B.Z * 0.5f)));
            var tone = Vector3.Lerp(new Vector3(v.Shadow.X, v.Shadow.Y, v.Shadow.Z), new Vector3(v.High.X, v.High.Y, v.High.Z), w);
            c = Vector3.Lerp(c, Overlay(c, tone), Sat01(v.B.Y));
        }

        c = ((c - new Vector3(0.5f)) * v.A.Y) + new Vector3(0.5f);
        c = Vector3.Lerp(new Vector3(Lum(c)), c, v.A.Z);

        if(v.C.Y > 0)
        {
            var d = (uv - new Vector2(0.5f)) * new Vector2(v.C.Z / MathF.Max(v.C.W, 1f), 1f);
            c *= 1f - (v.C.Y * SmoothStep(0.35f, 0.95f, d.Length()));
        }
        return Sat01(c);
    }

    // The glow's sample spots (same as the shader): two rings around the pixel.
    public static readonly Vector2[] GlowTaps = MakeTaps();
    private static Vector2[] MakeTaps()
    {
        var taps = new Vector2[12];
        for(int i = 0; i < 6; i++)
        {
            float a = i * MathF.PI / 3f;
            float b = a + (MathF.PI / 6f);
            taps[i] = new Vector2(MathF.Cos(a), MathF.Sin(a)) * 0.012f;
            taps[i + 6] = new Vector2(MathF.Cos(b), MathF.Sin(b)) * 0.03f;
        }
        return taps;
    }

    /// <summary>Puts the filter on a finished screenshot (RGBA, 8 bit), the same way it's drawn on screen.</summary>
    public static void GradeImage(byte[] rgba, int w, int h, Values v)
    {
        var src = (byte[])rgba.Clone();
        float glow = v.High.W;
        float thr = v.C.X;
        float aspect = h / (float)Math.Max(w, 1);
        // Every pixel looks at the same spots around it, so where those are (and how much of which pixel) is only worked out once.
        var taps = new (int X, int Y, Vector4 Share)[GlowTaps.Length];
        int reach = 0;
        for(int n = 0; n < taps.Length; n++)
        {
            float dx = GlowTaps[n].X * aspect * w, dy = GlowTaps[n].Y * h, fx = MathF.Floor(dx), fy = MathF.Floor(dy), tx = dx - fx, ty = dy - fy;
            taps[n] = ((int)fx, (int)fy, new Vector4((1f - tx) * (1f - ty), tx * (1f - ty), (1f - tx) * ty, tx * ty));
            reach = Math.Max(reach, (int)MathF.Max(MathF.Abs(dx), MathF.Abs(dy)) + 2);
        }
        // The dark edges are a very slow change: rounded to whole steps, they'd show as rings on a plain background.
        bool soften = v.C.Y > 0;
        Parallel.For(0, h, y =>
        {
            bool inside = y >= reach && y < h - reach;
            for(int x = 0; x < w; x++)
            {
                int i = ((y * w) + x) * 4;
                var c = new Vector3(src[i], src[i + 1], src[i + 2]) / 255f;
                var uv = new Vector2((x + 0.5f) / w, (y + 0.5f) / h);
                if(glow > 0)
                {
                    var sum = Vector3.Zero;
                    bool near = !inside || x < reach || x >= w - reach;
                    for(int n = 0; n < taps.Length; n++)
                    {
                        var (ox, oy, share) = taps[n];
                        Vector3 s;
                        if(near)
                            s = Sample(src, w, h, uv + new Vector2(GlowTaps[n].X * aspect, GlowTaps[n].Y));
                        else
                        {
                            int at = (((y + oy) * w) + x + ox) * 4;
                            s = ((Rgb(src, at) * share.X) + (Rgb(src, at + 4) * share.Y) + (Rgb(src, at + (w * 4)) * share.Z) + (Rgb(src, at + (w * 4) + 4) * share.W)) / 255f;
                        }
                        float b = MathF.Max(0f, Lum(s) - thr) / (1f - thr);
                        sum += s * b;
                    }
                    var g = Sat01(sum / GlowTaps.Length * glow * 1.5f);
                    c = Vector3.One - ((Vector3.One - c) * (Vector3.One - g));
                }
                c = Grade(c, uv, v) * 255f;
                float round = 0.5f;
                if(soften)
                {
                    // An even scatter: rounds up here and down there, never more than one step.
                    float noise = (0.06711056f * x) + (0.00583715f * y);
                    noise = 52.9829189f * (noise - MathF.Floor(noise));
                    round = Math.Min(noise - MathF.Floor(noise), 0.999f);
                }
                rgba[i] = (byte)(c.X + round);
                rgba[i + 1] = (byte)(c.Y + round);
                rgba[i + 2] = (byte)(c.Z + round);
            }
        });
    }

    private static Vector3 Rgb(byte[] src, int at) => new(src[at], src[at + 1], src[at + 2]);

    private static Vector3 Sample(byte[] src, int w, int h, Vector2 uv)
    {
        float fx = Math.Clamp((uv.X * w) - 0.5f, 0f, w - 1);
        float fy = Math.Clamp((uv.Y * h) - 0.5f, 0f, h - 1);
        int x0 = (int)fx, y0 = (int)fy;
        int x1 = Math.Min(x0 + 1, w - 1), y1 = Math.Min(y0 + 1, h - 1);
        float tx = fx - x0, ty = fy - y0;
        Vector3 P(int x, int y) { int i = ((y * w) + x) * 4; return new Vector3(src[i], src[i + 1], src[i + 2]) / 255f; }
        return Vector3.Lerp(Vector3.Lerp(P(x0, y0), P(x1, y0), tx), Vector3.Lerp(P(x0, y1), P(x1, y1), tx), ty);
    }
}

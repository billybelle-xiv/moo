using System;
using System.Collections.Generic;
using System.Numerics;

namespace Brio.Resources.Extra;

/// <summary>
/// BillyBrio: draws a small picture of a model on the processor. Nothing has to be spawned, and the game's own picture isn't touched.
/// Seen a bit from the side and from above, as large as fits.
/// </summary>
public static class ModelPicture
{
    public const int Size = 128;
    private const int Fine = Size * 2; // drawn at double size, for smooth edges

    /// <summary>A texture, blue first (the way the game's come out).</summary>
    public sealed class Paint(int width, int height, byte[] bgra)
    {
        public readonly int Width = width, Height = height;
        public readonly byte[] Bgra = bgra;

        // Some keep something else than "see-through" in there: then it doesn't count.
        public readonly bool HasHoles = CountsAsHoles(bgra);

        private static bool CountsAsHoles(byte[] bgra)
        {
            int solid = 0, all = bgra.Length / 4;
            for(int i = 3; i < bgra.Length; i += 4)
                if(bgra[i] >= 128)
                    solid++;
            return solid < all && solid > all / 20;
        }
    }

    public sealed record Part(Vector3[] Points, Vector2[] Uvs, int[] Triangles, Paint? Paint);

    /// <param name="Color">The average color of what you can see, without the light.</param>
    public sealed record Result(byte[] Rgba, Vector3 Min, Vector3 Max, Vector3 Color);

    private static readonly Matrix4x4 s_view = Matrix4x4.CreateRotationY(-0.6f) * Matrix4x4.CreateRotationX(0.38f);
    private static readonly Vector3 s_light = Vector3.Normalize(new Vector3(-0.45f, 0.75f, 0.6f));

    public static Result? Draw(IReadOnlyList<Part> parts)
    {
        // Where everything lands.
        Vector3 min = new(float.MaxValue), max = new(float.MinValue);
        Vector2 low = new(float.MaxValue), high = new(float.MinValue);
        var turned = new Vector3[parts.Count][];
        for(int p = 0; p < parts.Count; p++)
        {
            var part = parts[p];
            var at = turned[p] = new Vector3[part.Points.Length];
            for(int i = 0; i < at.Length; i++)
                at[i] = Vector3.Transform(part.Points[i], s_view);
            foreach(int i in part.Triangles) // (only points that are used)
            {
                if(!float.IsFinite(part.Points[i].LengthSquared()))
                    continue;
                min = Vector3.Min(min, part.Points[i]);
                max = Vector3.Max(max, part.Points[i]);
                var flat = new Vector2(at[i].X, at[i].Y);
                low = Vector2.Min(low, flat);
                high = Vector2.Max(high, flat);
            }
        }
        if(!(high.X >= low.X) || (max - min).LengthSquared() < 1e-10f)
            return null;

        float room = Fine * 0.92f;
        float scale = room / MathF.Max(MathF.Max(high.X - low.X, high.Y - low.Y), 1e-5f);
        var middle = (low + high) / 2f;

        var depth = new float[Fine * Fine];
        Array.Fill(depth, float.NegativeInfinity);
        var color = new Vector3[Fine * Fine];
        var lights = new float[Fine * Fine];
        var sum = Vector3.Zero;

        for(int p = 0; p < parts.Count; p++)
        {
            var part = parts[p];
            var at = turned[p];
            for(int t = 0; t + 2 < part.Triangles.Length; t += 3)
            {
                int ia = part.Triangles[t], ib = part.Triangles[t + 1], ic = part.Triangles[t + 2];
                Triangle(at[ia], at[ib], at[ic], part.Uvs[ia], part.Uvs[ib], part.Uvs[ic], part.Paint);
            }
        }

        void Triangle(Vector3 a, Vector3 b, Vector3 c, Vector2 ua, Vector2 ub, Vector2 uc, Paint? paint)
        {
            var normal = Vector3.Cross(b - a, c - a);
            float length = normal.Length();
            if(!(length > 1e-12f) || !float.IsFinite(length))
                return;
            normal /= length;
            if(normal.Z < 0f)
                normal = -normal; // both sides show
            float light = 0.5f + (0.62f * MathF.Max(0f, Vector3.Dot(normal, s_light)));

            float ax = ((a.X - middle.X) * scale) + (Fine / 2f), ay = (Fine / 2f) - ((a.Y - middle.Y) * scale);
            float bx = ((b.X - middle.X) * scale) + (Fine / 2f), by = (Fine / 2f) - ((b.Y - middle.Y) * scale);
            float cx = ((c.X - middle.X) * scale) + (Fine / 2f), cy = (Fine / 2f) - ((c.Y - middle.Y) * scale);
            float area = ((bx - ax) * (cy - ay)) - ((by - ay) * (cx - ax));
            if(MathF.Abs(area) < 1e-6f)
                return;

            int x0 = Math.Max(0, (int)MathF.Floor(MathF.Min(ax, MathF.Min(bx, cx)))), x1 = Math.Min(Fine - 1, (int)MathF.Ceiling(MathF.Max(ax, MathF.Max(bx, cx))));
            int y0 = Math.Max(0, (int)MathF.Floor(MathF.Min(ay, MathF.Min(by, cy)))), y1 = Math.Min(Fine - 1, (int)MathF.Ceiling(MathF.Max(ay, MathF.Max(by, cy))));
            for(int y = y0; y <= y1; y++)
            {
                for(int x = x0; x <= x1; x++)
                {
                    float px = x + 0.5f, py = y + 0.5f;
                    float wb = (((px - ax) * (cy - ay)) - ((py - ay) * (cx - ax))) / area;
                    float wc = (((bx - ax) * (py - ay)) - ((by - ay) * (px - ax))) / area;
                    float wa = 1f - wb - wc;
                    if(wa < 0f || wb < 0f || wc < 0f)
                        continue;
                    float z = (a.Z * wa) + (b.Z * wb) + (c.Z * wc);
                    int spot = (y * Fine) + x;
                    if(z <= depth[spot])
                        continue;

                    var own = new Vector3(0.72f);
                    if(paint is not null)
                    {
                        var uv = (ua * wa) + (ub * wb) + (uc * wc);
                        if(!float.IsFinite(uv.X) || !float.IsFinite(uv.Y))
                            uv = default;
                        int tx = Math.Min(paint.Width - 1, (int)((uv.X - MathF.Floor(uv.X)) * paint.Width));
                        int ty = Math.Min(paint.Height - 1, (int)((uv.Y - MathF.Floor(uv.Y)) * paint.Height));
                        int s = ((ty * paint.Width) + tx) * 4;
                        if(paint.HasHoles && paint.Bgra[s + 3] < 96)
                            continue;
                        own = new Vector3(paint.Bgra[s + 2], paint.Bgra[s + 1], paint.Bgra[s]) / 255f;
                    }
                    depth[spot] = z;
                    color[spot] = own;
                    lights[spot] = light;
                }
            }
        }

        int seen = 0;
        for(int i = 0; i < color.Length; i++)
        {
            if(float.IsNegativeInfinity(depth[i]))
                continue;
            sum += color[i];
            seen++;
        }
        if(seen < 12)
            return null; // nothing to see

        var rgba = new byte[Size * Size * 4];
        for(int y = 0; y < Size; y++)
        {
            for(int x = 0; x < Size; x++)
            {
                var back = Vector3.Lerp(new Vector3(0.93f, 0.94f, 0.97f), new Vector3(0.74f, 0.77f, 0.84f), y / (float)Size);
                var c = Vector3.Zero;
                for(int k = 0; k < 4; k++)
                {
                    int spot = (((y * 2) + (k >> 1)) * Fine) + (x * 2) + (k & 1);
                    c += float.IsNegativeInfinity(depth[spot]) ? back : Vector3.Min(color[spot] * lights[spot] * 1.15f, Vector3.One);
                }
                c *= 255f / 4f;
                int o = ((y * Size) + x) * 4;
                rgba[o] = (byte)c.X; rgba[o + 1] = (byte)c.Y; rgba[o + 2] = (byte)c.Z; rgba[o + 3] = 255;
            }
        }
        return new Result(rgba, min, max, sum / seen);
    }

    // ---------- Names ----------

    public static string ColorName(Vector3 c)
    {
        float high = MathF.Max(c.X, MathF.Max(c.Y, c.Z)), low = MathF.Min(c.X, MathF.Min(c.Y, c.Z)), span = high - low;
        float strength = high <= 0f ? 0f : span / high;
        if(high < 0.13f)
            return "black";
        if(strength < 0.16f)
            return high > 0.72f ? "white" : high < 0.3f ? "dark gray" : "gray";
        float hue = high == c.X ? ((c.Y - c.Z) / span) % 6f : high == c.Y ? ((c.Z - c.X) / span) + 2f : ((c.X - c.Y) / span) + 4f;
        hue = ((hue * 60f) + 360f) % 360f;
        return hue switch
        {
            < 15f or >= 345f => high > 0.75f && strength < 0.45f ? "pink" : strength < 0.4f ? "brown" : "red",
            < 45f => high > 0.7f && strength < 0.35f ? "beige" : high > 0.7f && strength > 0.6f ? "orange" : "brown",
            < 70f => high > 0.6f ? strength > 0.5f ? "golden" : "beige" : "olive",
            < 165f => "green",
            < 200f => "teal",
            < 255f => "blue",
            < 295f => "purple",
            _ => "pink"
        };
    }

    public static string SizeName(Vector3 size) => MathF.Max(size.X, MathF.Max(size.Y, size.Z)) switch
    {
        < 0.3f => "tiny",
        < 1f => "small",
        < 5f => "",
        < 14f => "big",
        _ => "huge"
    };
}

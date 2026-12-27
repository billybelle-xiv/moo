using MessagePack;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Brio.Game.World;

/// <summary>BillyBrio: window shadows, spider webs and strings.</summary>
[MessagePackObject(keyAsPropertyName: true)]
public class DecorSettings
{
    public static readonly string[] Patterns = ["Blinds", "Window", "Leaves", "Palm leaves", "Lace", "Garden lattice", "Hearts", "Stars"];

    public bool Window { get; set; }
    public int Pattern { get; set; }
    public float From { get; set; } = 40f;       // which side the light comes from (degrees)
    public float Height { get; set; } = 30f;     // how high it stands (degrees)
    public float Turn { get; set; }
    public float Size { get; set; } = 1f;
    public float Softness { get; set; } = 0.015f;
    public float Strength { get; set; } = 0.65f;
    public float Glow { get; set; } = 0.25f;
    public float Sway { get; set; } = 0.6f;
    public float MoveX { get; set; }
    public float MoveY { get; set; }
    public Vector3 Anchor { get; set; } // what the pattern turns and grows around
    public Vector3 Tint { get; set; } = new(0.03f, 0.04f, 0.09f);
    public Vector3 Warm { get; set; } = new(1f, 0.86f, 0.62f);
    public bool OnCharacters { get; set; } = true;
    public bool OnScene { get; set; } = true;

    public List<DecorThread> Webs { get; set; } = [];
    public Vector3 SavedAround { get; set; } // where you stood: a scene opened somewhere else brings them along

    [IgnoreMember] public int Version { get; set; }

    public DecorSettings Clone()
    {
        var copy = (DecorSettings)MemberwiseClone();
        copy.Webs = [.. Webs.Select(w => w.Clone())];
        return copy;
    }

    public void MoveBy(Vector3 by)
    {
        foreach(var web in Webs)
            web.Points = web.Points.ConvertAll(p => p + by);
        Anchor += by;
        Version++;
    }
}

/// <summary>One web, or one string.</summary>
[MessagePackObject(keyAsPropertyName: true)]
public class DecorThread
{
    public enum Shapes { Round, Corner, String }

    [StructLayout(LayoutKind.Sequential)]
    public struct Line
    {
        public Vector4 From, To, Color;
    }

    public Shapes Shape { get; set; }
    public List<Vector3> Points { get; set; } = [];
    public int Seed { get; set; } = 1;
    public int Spokes { get; set; } = 18;
    public int Rings { get; set; } = 15;
    public float Torn { get; set; } = 0.12f;
    public float Dew { get; set; } = 0.15f;
    public float Slack { get; set; } = 0.35f;
    public float Thickness { get; set; } = 0.0012f;
    public Vector4 Color { get; set; } = new(0.93f, 0.95f, 1f, 0.8f);
    [IgnoreMember] public int Stroke { get; set; } = -1;

    public DecorThread Clone()
    {
        var copy = (DecorThread)MemberwiseClone();
        copy.Points = [.. Points];
        return copy;
    }

    private static float Some(int seed, int a, int b)
    {
        unchecked
        {
            uint h = (uint)seed * 374761393u + (uint)a * 668265263u + (uint)b * 2246822519u;
            h = (h ^ (h >> 13)) * 1274126177u;
            h = (h ^ (h >> 16)) * 2246822519u;
            return ((h ^ (h >> 15)) & 0xffffff) / 16777216f;
        }
    }

    public void Build(List<Line> lines)
    {
        if(Shape == Shapes.String)
        {
            for(int i = 1; i < Points.Count; i++)
                lines.Add(new Line { From = new Vector4(Points[i - 1], Thickness), To = new Vector4(Points[i], 2f), Color = Color });
            return;
        }
        if(Points.Count < 3)
            return;

        bool corner = Shape == Shapes.Corner;
        // The outside: threads from spot to spot, pulled in by the web. A corner web is open on the two sides that touch the walls.
        var hub = Vector3.Zero;
        foreach(var p in Points)
            hub += p / Points.Count;
        float reach = Points.Average(p => Vector3.Distance(p, hub));
        if(corner)
            hub = Points[0];
        else
            hub += ((Points[1] - Points[0]) * (Some(Seed, 1, 1) - 0.5f) * 0.12f) + ((Points[2] - Points[0]) * (Some(Seed, 1, 2) - 0.5f) * 0.12f);

        var frame = corner ? Points.GetRange(1, Points.Count - 1) : Points;
        int sides = corner ? frame.Count - 1 : frame.Count;
        float whole = 0f;
        for(int i = 0; i < sides; i++)
            whole += Vector3.Distance(frame[i], frame[(i + 1) % frame.Count]);
        if(whole < 0.001f)
            return;
        Vector3 Edge(int side, float t)
        {
            var p = Vector3.Lerp(frame[side], frame[(side + 1) % frame.Count], t);
            return Vector3.Lerp(p, hub, 4f * t * (1f - t) * (corner ? 0.18f : 0.16f));
        }
        Vector3 Around(float at)
        {
            at = Math.Clamp(at, 0f, 1f) * whole;
            for(int i = 0; i < sides; i++)
            {
                float length = Vector3.Distance(frame[i], frame[(i + 1) % frame.Count]);
                if(at <= length || i == sides - 1)
                    return Edge(i, length < 1e-5f ? 0f : Math.Clamp(at / length, 0f, 1f));
                at -= length;
            }
            return frame[0];
        }

        void Draw(Vector3 a, Vector3 b, float thick = 1f, float bright = 1f)
            => lines.Add(new Line { From = new Vector4(a, Thickness * thick), To = new Vector4(b, 0f), Color = Color with { W = Color.W * bright } });
        void Drop(Vector3 at, float size)
            => lines.Add(new Line { From = new Vector4(at, size), To = new Vector4(at + new Vector3(0f, -size * 0.15f, 0f), 1f), Color = Vector4.One });
        // A thread that hangs through a little.
        void Hang(Vector3 a, Vector3 b, Vector3 toward, float pull, int a1, int a2, float bright = 1f)
        {
            const int parts = 4;
            var last = a;
            float down = Vector3.Distance(a, b) * 0.05f * Slack;
            for(int i = 1; i <= parts; i++)
            {
                float t = i / (float)parts, bend = 4f * t * (1f - t);
                var p = Vector3.Lerp(Vector3.Lerp(a, b, t), toward, bend * pull) - new Vector3(0f, bend * down, 0f);
                Draw(last, p, 1f, bright);
                if(Some(Seed, a1 + (i * 977), a2) < Dew * 0.55f)
                    Drop(Vector3.Lerp(last, p, Some(Seed, a1, a2 + (i * 31))), 0.0022f + (0.0042f * MathF.Pow(Some(Seed, a1 + i, a2 + 7), 2f)));
                last = p;
            }
        }

        for(int i = 0; i < sides; i++)
            for(int k = 0; k < 10; k++)
                Draw(Edge(i, k / 10f), Edge(i, (k + 1) / 10f), 1.5f);
        if(corner)
        {
            Draw(hub, frame[0], 1.5f);
            Draw(hub, frame[^1], 1.5f);
        }

        int spokes = Math.Clamp(Spokes, 4, 40), rings = Math.Clamp(Rings, 2, 40);
        var ends = new Vector3[spokes];
        for(int s = 0; s < spokes; s++)
        {
            float at = corner ? (s + (s == 0 || s == spokes - 1 ? 0f : (Some(Seed, s, 5) - 0.5f) * 0.45f)) / (spokes - 1f) : (s + ((Some(Seed, s, 5) - 0.5f) * 0.5f)) / spokes;
            ends[s] = Around(corner ? at : at - MathF.Floor(at));
            Hang(hub, ends[s], hub, 0f, s, 11, 0.95f);
        }

        // Round and round, from the middle out. Each ring starts where the last one ended.
        Vector3 On(int spoke, float far)
        {
            var end = ends[spoke];
            float bend = 4f * far * (1f - far);
            return Vector3.Lerp(hub, end, far) - new Vector3(0f, bend * Vector3.Distance(hub, end) * 0.05f * Slack, 0f);
        }
        int across = corner ? spokes - 1 : spokes;
        float FarOf(int ring, int spoke)
        {
            float turn = corner ? 0f : spoke / (float)spokes;
            float far = (ring + 1f + turn + ((Some(Seed, (ring * 131) + (spoke % spokes), 23) - 0.5f) * 0.28f)) / (rings + 1.4f);
            return corner ? 0.05f + (far * 0.93f) : 0.03f + (0.94f * MathF.Pow(far, 0.92f));
        }
        for(int r = 0; r < rings; r++)
            for(int s = 0; s < across; s++)
            {
                if(!corner && r == rings - 1 && s > spokes * 0.6f)
                    break; // the spiral ends somewhere
                var a = On(s, FarOf(r, s));
                // The next spoke; past the last one it's the first again, one ring further.
                var b = s + 1 < spokes ? On(s + 1, FarOf(r, s + 1)) : On(0, FarOf(r + 1, 0));
                // Holes come in patches, not one thread at a time.
                float hole = (Some(Seed, 7000 + (r / 3), s / 2) * 0.65f) + (Some(Seed, r, 9000 + s) * 0.35f);
                if(hole < Torn * 0.95f)
                {
                    if(Some(Seed, r, 400 + s) < 0.35f) // a loose end
                        Draw(a, Vector3.Lerp(a, b, 0.12f) - new Vector3(0f, reach * 0.05f * (0.4f + Some(Seed, s, 500 + r)), 0f), 1f, 0.8f);
                    continue;
                }
                Hang(a, b, hub, 0.035f, (r * 211) + s, 41, 0.8f);
            }
    }
}

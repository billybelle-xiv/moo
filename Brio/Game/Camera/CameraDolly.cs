using Brio.Game.World.Clips;
using MessagePack;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace Brio.Game.Camera;

/// <summary>One saved view: where the camera is, which way it looks and how zoomed in it is.</summary>
[Serializable]
[MessagePackObject(keyAsPropertyName: true)]
public class DollyPoint
{
    public Vector3 Position { get; set; }
    public Quaternion Turn { get; set; } = Quaternion.Identity; // rows of its matrix are right, up and back
    public float Fov { get; set; } = 0.78f;
    public float Roll { get; set; }
    public float? Zoom { get; set; } // the game's own zoom setting, to go back to this view
}

/// <summary>A camera's own move for clips. Saved with the camera in scenes.</summary>
[Serializable]
[MessagePackObject(keyAsPropertyName: true)]
public class DollySettings
{
    public int Move { get; set; }
    public float Amount { get; set; } = 0.35f;     // -1 .. 1
    public bool ThereAndBack { get; set; } = true;
    public bool KeepLooking { get; set; } = true;  // your character keeps their place in the picture
    public bool Round { get; set; }                // my points: from the last one back to the first
    public List<DollyPoint> Points { get; set; } = [];

    public DollySettings Clone()
    {
        var copy = (DollySettings)MemberwiseClone();
        copy.Points = Points.ConvertAll(p => new DollyPoint { Position = p.Position, Turn = p.Turn, Fov = p.Fov, Roll = p.Roll, Zoom = p.Zoom });
        return copy;
    }
}

/// <summary>A view while it's being worked out.</summary>
public readonly record struct DollyView(Vector3 Position, Quaternion Turn, float Fov);

/// <summary>Where the camera is at any moment of a move. Only math: nothing here touches the game.</summary>
public static class CameraDolly
{
    public const int PushIn = 1, Slide = 2, Rise = 3, Arc = 4, FullCircle = 5, DollyZoom = 6, Handheld = 7, MyPoints = 8;

    public static readonly (string Name, string Tip)[] Moves =
    [
        ("No camera move", "The camera stays where it is."),
        ("Push in / pull back", "Glides toward your character, or away from them with a negative amount."),
        ("Slide", "Glides sideways, like a camera on rails. Things close to the camera slide past the background."),
        ("Rise", "Goes up, or down with a negative amount, like a camera on a crane."),
        ("Arc around", "Swings partway around your character."),
        ("Full circle", "Once all the way around your character. Always loops."),
        ("Dolly zoom", "Moves in while zooming out: your character stays the same size and the background stretches."),
        ("Handheld", "The tiny, slow movements of someone holding the camera. Always loops."),
        ("My own points", "Goes smoothly through views you saved yourself."),
    ];

    public static bool Loops(DollySettings d) => d.Move switch
    {
        0 or FullCircle or Handheld => true,
        MyPoints => d.ThereAndBack || (d.Round && d.Points.Count > 2) || d.Points.Count < 2,
        _ => d.ThereAndBack,
    };

    public static bool Active(DollySettings? d) => d is not null && d.Move != 0 && (d.Move != MyPoints || d.Points.Count >= 2);

    /// <param name="p">0 = the start of the clip, 1 = the end.</param>
    public static DollyView At(DollySettings d, DollyView start, Vector3 target, float p, float length)
    {
        p = Math.Clamp(p, 0f, 1f);
        // 0 at the start, 1 at the far end: there and back again, or once with a soft start and stop.
        float k = d.ThereAndBack ? 0.5f - (0.5f * MathF.Cos(p * MathF.Tau)) : p * p * (3f - (2f * p));
        float amount = Math.Clamp(d.Amount, -1f, 1f);
        var to = target - start.Position;
        float far = MathF.Max(0.2f, to.Length());
        var level = new Vector3(to.X, 0, to.Z);
        level = level.LengthSquared() > 1e-6f ? Vector3.Normalize(level) : Vector3.UnitZ;
        var side = Vector3.Cross(level, Vector3.UnitY);

        switch(d.Move)
        {
            case PushIn:
            {
                float nearer = amount > 0 ? 1f - (amount * 0.75f * k) : 1f - (amount * 1.5f * k);
                return start with { Position = target - (to * nearer) };
            }
            case Slide:
                return Look(d, start, start.Position + (side * (amount * k * far * 0.8f)), target);
            case Rise:
                return Look(d, start, start.Position + (Vector3.UnitY * (amount * k * far * 0.7f)), target);
            case Arc:
            case FullCircle:
            {
                float angle = d.Move == Arc ? amount * k * MathF.PI : (amount < 0 ? -1f : 1f) * p * MathF.Tau;
                var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, angle);
                return start with { Position = target - Vector3.Transform(to, turn), Turn = Quaternion.Normalize(turn * start.Turn) };
            }
            case DollyZoom:
            {
                float nearer = amount > 0 ? 1f - (amount * 0.65f * k) : 1f - (amount * 1.8f * k);
                float fov = 2f * MathF.Atan(MathF.Tan(start.Fov * 0.5f) / nearer);
                return start with { Position = target - (to * nearer), Fov = Math.Clamp(fov, 0.02f, 2.6f) };
            }
            case Handheld:
            {
                float strong = MathF.Abs(amount);
                // Slow waves that each fit a whole number of times.
                float Wave(float perSecond, float shift) => MathF.Sin((MathF.Max(1f, MathF.Round(length * perSecond)) * p * MathF.Tau) + shift) - MathF.Sin(shift);
                var right = Vector3.Transform(Vector3.UnitX, start.Turn);
                var up = Vector3.Transform(Vector3.UnitY, start.Turn);
                float reach = far * 0.018f * strong;
                var moved = start.Position
                    + (right * (reach * (Wave(0.21f, 0.3f) + (0.45f * Wave(0.53f, 2.1f)))))
                    + (up * (reach * ((0.7f * Wave(0.29f, 1.7f)) + (0.4f * Wave(0.71f, 0.6f)))));
                float tilt = 0.011f * strong * MathF.Min(1f, start.Fov);
                var turn = Quaternion.CreateFromAxisAngle(up, tilt * (Wave(0.25f, 1.1f) + (0.5f * Wave(0.62f, 0.2f))))
                    * Quaternion.CreateFromAxisAngle(right, tilt * ((0.8f * Wave(0.33f, 2.6f)) + (0.4f * Wave(0.8f, 1.4f))));
                return start with { Position = moved, Turn = Quaternion.Normalize(turn * start.Turn) };
            }
            case MyPoints when d.Points.Count >= 2:
                return Through(d, p, k);
            default:
                return start;
        }
    }

    // Turned (never tilted) so the target stays at the same spot in the picture.
    private static DollyView Look(DollySettings d, DollyView start, Vector3 position, Vector3 target)
    {
        if(!d.KeepLooking)
            return start with { Position = position };
        var before = target - start.Position;
        var after = target - position;
        if(after.LengthSquared() < 1e-6f || before.LengthSquared() < 1e-6f)
            return start with { Position = position };
        float yaw = MathF.Atan2(after.X, after.Z) - MathF.Atan2(before.X, before.Z);
        static float Pitch(Vector3 v) => MathF.Atan2(v.Y, MathF.Sqrt((v.X * v.X) + (v.Z * v.Z)));
        float pitch = Pitch(after) - Pitch(before);
        var around = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw);
        // Up and down around the camera's own level line, so it never tilts.
        var ahead = Vector3.Transform(-Vector3.UnitZ, around * start.Turn);
        var level = Vector3.Cross(ahead, Vector3.UnitY);
        level = level.LengthSquared() > 1e-6f ? Vector3.Normalize(level) : Vector3.UnitX;
        var turn = Quaternion.CreateFromAxisAngle(level, pitch) * around;
        return start with { Position = position, Turn = Quaternion.Normalize(turn * start.Turn) };
    }

    // One smooth line through all the saved views.
    private static DollyView Through(DollySettings d, float p, float k)
    {
        var points = d.Points;
        int n = points.Count;
        bool round = d.Round && n > 2;
        float at = round ? p * n : k * (n - 1);
        int i = Math.Clamp((int)MathF.Floor(at), 0, round ? n - 1 : n - 2);
        float f = Math.Clamp(at - i, 0f, 1f);
        DollyPoint P(int index) => points[round ? ((index % n) + n) % n : Math.Clamp(index, 0, n - 1)];

        var a = P(i - 1); var b = P(i); var c = P(i + 1); var e = P(i + 2);
        static Vector4 V(Quaternion q) => new(q.X, q.Y, q.Z, q.W);
        var qb = V(b.Turn);
        static Vector4 Near(Vector4 q, Vector4 to) => Vector4.Dot(q, to) < 0 ? -q : q;
        var qc = Near(V(c.Turn), qb);
        var turned = Curve4(Near(V(a.Turn), qb), qb, qc, Near(V(e.Turn), qc), f);
        return new DollyView(
            Vector3.Create(Curve(a.Position.X, b.Position.X, c.Position.X, e.Position.X, f),
                Curve(a.Position.Y, b.Position.Y, c.Position.Y, e.Position.Y, f),
                Curve(a.Position.Z, b.Position.Z, c.Position.Z, e.Position.Z, f)),
            Quaternion.Normalize(new Quaternion(turned.X, turned.Y, turned.Z, turned.W)),
            Math.Clamp(Curve(a.Fov, b.Fov, c.Fov, e.Fov, f), 0.02f, 2.6f));
    }

    private static float Curve(float a, float b, float c, float d, float t)
        => 0.5f * ((2f * b) + ((c - a) * t) + (((2f * a) - (5f * b) + (4f * c) - d) * t * t) + (((3f * b) - a - (3f * c) + d) * t * t * t));

    private static Vector4 Curve4(Vector4 a, Vector4 b, Vector4 c, Vector4 d, float t)
        => new(Curve(a.X, b.X, c.X, d.X, t), Curve(a.Y, b.Y, c.Y, d.Y, t), Curve(a.Z, b.Z, c.Z, d.Z, t), Curve(a.W, b.W, c.W, d.W, t));

    // ---------- To and from the game's view matrix ----------

    /// <summary>The game's matrix has right, up and back as columns.</summary>
    public static bool TryRead(Matrix4x4 view, float fov, out DollyView result)
    {
        result = default;
        var world = new Matrix4x4(
            view.M11, view.M21, view.M31, 0,
            view.M12, view.M22, view.M32, 0,
            view.M13, view.M23, view.M33, 0,
            0, 0, 0, 1);
        float size = world.GetDeterminant();
        if(!float.IsFinite(size) || MathF.Abs(size - 1f) > 0.05f)
            return false;
        var moved = new Vector3(view.M41, view.M42, view.M43);
        result = new DollyView(-Vector3.TransformNormal(moved, world), Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(world)), fov);
        return true;
    }

    public static Matrix4x4 ToMatrix(DollyView v)
    {
        var turned = Matrix4x4.Transpose(Matrix4x4.CreateFromQuaternion(v.Turn));
        turned.Translation = -Vector3.TransformNormal(v.Position, turned);
        return turned;
    }
}

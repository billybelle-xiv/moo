using Brio.Capabilities.Posing;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace Brio.Game.World;

public partial class FlatBackgroundSettings
{
    // BillyBrio studio (solid color mode)

    // Soft shadows under your characters and what you spawned.
    public bool ShadowEnabled { get; set; } = false;
    public float ShadowStrength { get; set; } = 0.75f;
    public Vector3 ShadowColor { get; set; } = Vector3.Zero;
    public float ShadowSide { get; set; } = 0.8f;         // how much comes from one light (falls to one side), the rest is from everywhere
    public float ShadowAngle { get; set; } = 35f;         // where that light is: 0 = behind the camera (when it was switched on), 90 = to the right
    public float ShadowHeight { get; set; } = 50f;        // 90 = right above them
    public float ShadowTurn { get; set; } = 0f;
    public bool ShadowPlaced { get; set; } = false;
    public float ShadowReach { get; set; } = 0.5f;        // 0 = only right where they touch the floor, 1 = wide and soft

    // A paper roll or a white room behind them. It stands in the world.
    public bool StudioEnabled { get; set; } = false;
    public float StudioStrength { get; set; } = 0.8f;
    public int StudioShape { get; set; } = 0;             // 0 = paper roll, 1 = room
    public float StudioWidth { get; set; } = 3.2f;
    public float StudioHeight { get; set; } = 3f;
    public float StudioFront { get; set; } = 2f;          // how far the paper comes to the front
    public float StudioAround { get; set; } = 0.45f;      // how bright it is around the paper
    public bool StudioStand { get; set; } = true;
    public float StudioTwist { get; set; } = 0f;          // degrees
    public bool StudioPlaced { get; set; } = false;
    public Vector3 StudioSpot { get; set; } = Vector3.Zero;
    public float StudioTurn { get; set; } = 0f;
    public float StudioSpread { get; set; } = 0f;
    public float StudioFloor { get; set; } = 0.3f;        // -1 = a darker floor, 1 = a lighter one
    public float StudioDistance { get; set; } = 2f;       // metres behind your characters
    public float StudioCurve { get; set; } = 1f;          // how round it is, in metres

    // A light on the backdrop.
    public bool GlowEnabled { get; set; } = false;
    public Vector3 GlowColor { get; set; } = new(1f, 0.93f, 0.82f);
    public float GlowStrength { get; set; } = 0.6f;
    public float GlowSize { get; set; } = 0.5f;           // 1 = as tall as the screen
    public float GlowX { get; set; } = 0f;                // from your characters (or the middle of the screen), in screen heights
    public float GlowY { get; set; } = 0f;
    public bool GlowFollow { get; set; } = true;

    // Your own picture as the backdrop.
    public bool PictureEnabled { get; set; } = false;
    public string PicturePath { get; set; } = "";
    public float PictureZoom { get; set; } = 1f;
    public float PictureX { get; set; } = 0f;             // only from before 1.1.86: turned into the two below
    public float PictureY { get; set; } = 0f;
    public float PictureMoveX { get; set; } = 0f;         // where its middle is, from the middle of the screen, in screen heights
    public float PictureMoveY { get; set; } = 0f;
    public float PictureYaw { get; set; } = 0f;           // how it's turned, in degrees
    public float PicturePitch { get; set; } = 0f;
    public float PictureRoll { get; set; } = 0f;
    public bool PictureInWorld { get; set; } = false;     // it stands behind your characters, and the camera goes around it
    public bool PicturePlaced { get; set; } = false;
    public Vector3 PictureSpot { get; set; } = Vector3.Zero;
    public float PictureFacing { get; set; } = 0f;
    public float PictureTall { get; set; } = 4f;          // metres, when it stands there
    public float PictureBlur { get; set; } = 0f;
    public float PictureDepth { get; set; } = 0f;         // more blur the further away it is in the picture
    public float PictureHorizon { get; set; } = 0.5f;     // where the ground in it ends: 0 = the top, 1 = the bottom
    public float PictureSharp { get; set; } = 1f;         // up to where it's sharp
    public float PictureGlow { get; set; } = 0.4f;        // how much bright spots glow when it's blurry
    public float PictureLit { get; set; } = 0f;           // how much your BillyBrio lights shine on it
    public float PictureBrightness { get; set; } = 1f;
    public bool PictureFlip { get; set; } = false;
}

public partial class FlatBackgroundService
{
    /// <summary>The color the game itself paints behind everyone. With a picture that's its average, so fine hair blends into something close.</summary>
    public Vector3 BackColor => FlatBackgroundRenderer.PictureColor is { } average && Settings.PictureEnabled && Settings.ExactColor
        ? Vector3.Clamp(average * Math.Clamp(Settings.PictureBrightness, 0f, 2f), Vector3.Zero, Vector3.One) : Settings.Color;

    // Round parts of a body, for its shadow: how far around the bones it goes on someone of a usual height.
    private static readonly (string From, string To, float At, float Radius)[] s_body = [.. Body()];

    private static IEnumerable<(string, string, float, float)> Body()
    {
        yield return ("j_kosi", "j_kosi", 0f, 0.13f);
        yield return ("j_sebo_b", "j_sebo_b", 0f, 0.13f);
        yield return ("j_sebo_c", "j_sebo_c", 0f, 0.13f);
        yield return ("j_kao", "j_kao", 0f, 0.11f);
        foreach(var side in new[] { "l", "r" })
        {
            yield return ($"j_asi_a_{side}", $"j_asi_a_{side}", 0f, 0.09f);
            yield return ($"j_asi_a_{side}", $"j_asi_b_{side}", 0.5f, 0.075f);
            yield return ($"j_asi_b_{side}", $"j_asi_b_{side}", 0f, 0.06f);
            yield return ($"j_asi_b_{side}", $"j_asi_d_{side}", 0.5f, 0.05f);
            yield return ($"j_asi_d_{side}", $"j_asi_d_{side}", 0f, 0.045f);
            yield return ($"j_asi_d_{side}", $"j_asi_e_{side}", 0.5f, 0.045f);
            yield return ($"j_asi_e_{side}", $"j_asi_e_{side}", 0f, 0.04f);
            yield return ($"j_ude_a_{side}", $"j_ude_b_{side}", 0.5f, 0.045f);
            yield return ($"j_ude_b_{side}", $"j_ude_b_{side}", 0f, 0.04f);
            yield return ($"j_te_{side}", $"j_te_{side}", 0f, 0.045f);
        }
    }

    private readonly Dictionary<string, Vector3?> _where = [];

    /// <summary>What casts a soft shadow: your characters as balls (xyz, radius), everything else as boxes.</summary>
    public unsafe void ShadowShapes(List<Vector4> balls, int mostBalls, List<(Vector3 Min, Vector3 Max)> boxes)
    {
        balls.Clear();
        boxes.Clear();
        var where = _where;
        foreach(var actor in _entityManager.TryGetAllActors())
        {
            if(!actor.TryGetCapability<SkeletonPosingCapability>(out var posing) || posing.CharacterSkeleton is not { IsValid: true } skeleton || skeleton.CharacterBase == null)
                continue;
            var draw = &skeleton.CharacterBase->CharacterBase.DrawObject;
            if(!draw->IsVisible)
                continue;
            var model = global::Brio.Core.NumericsExtensions.ToMatrix(new global::Brio.Core.Transform
            {
                Position = (Vector3)draw->Object.Position,
                Rotation = (Quaternion)draw->Object.Rotation,
                Scale = (Vector3)draw->Object.Scale * skeleton.CharacterBase->ScaleFactor,
            });
            where.Clear();
            Vector3? Where(string bone)
            {
                if(where.TryGetValue(bone, out var known))
                    return known;
                Vector3? at = skeleton.GetFirstVisibleBone(bone) is { } found ? Vector3.Transform(found.LastTransform.Position, model) : null;
                return where[bone] = at is { } p && float.IsFinite(p.X + p.Y + p.Z) ? at : null;
            }

            // A person. (From the hips to the head is about 0.6 metres on most.)
            if(Where("j_kosi") is { } hips && Where("j_kao") is { } head && Where("j_asi_d_l") is not null && balls.Count + s_body.Length <= mostBalls)
            {
                float size = Math.Clamp(MathF.Max(Vector3.Distance(hips, head), 0.35f) / 0.6f, 0.4f, 6f);
                foreach(var (from, to, at, radius) in s_body)
                    if(Where(from) is { } a && Where(to) is { } b)
                        balls.Add(new Vector4(Vector3.Lerp(a, b, at), radius * size));
                continue;
            }

            // Something else (a monster, a mount).
            Vector3 min = new(float.MaxValue), max = new(float.MinValue);
            foreach(var bone in skeleton.Bones)
            {
                var p = Vector3.Transform(bone.LastTransform.Position, model);
                if(!float.IsFinite(p.X + p.Y + p.Z))
                    continue;
                min = Vector3.Min(min, p);
                max = Vector3.Max(max, p);
            }
            if(min.X <= max.X)
                boxes.Add((min, max));
        }
        foreach(var box in SolidBoxes)
            if(MathF.Max(box.Size.X, box.Size.Z) < 12f)
                boxes.Add((box.Min, box.Max));
    }
}

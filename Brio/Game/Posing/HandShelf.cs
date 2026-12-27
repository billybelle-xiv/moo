using Brio.Capabilities.Posing;
using Brio.Core;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace Brio.Game.Posing;

/// <summary>BillyBrio: ready-made hands. Angles are measured from a flat hand, so a shape looks the same whatever the fingers did before.</summary>
public static class HandShelf
{
    /// <summary>Thumb, index, middle, ring, little. Each: how far the first part bends, the rest, how far it leans to the side, and how it rolls (degrees).</summary>
    public sealed record Shape(string Name, Vector4[] Fingers);

    public static readonly Shape[] Shapes =
    [
        new("Relaxed", [new(10f, 15f, -8f, 0f), new(18f, 25f, 2f, 0f), new(24f, 30f, 0f, 0f), new(28f, 32f, -2f, 0f), new(32f, 34f, -5f, 0f)]),
        new("Open", [new(-12f, 0f, 0f, 0f), new(-3f, 3f, 9f, 0f), new(-3f, 3f, 1f, 0f), new(-3f, 3f, -7f, 0f), new(-3f, 3f, -16f, 0f)]),
        new("Straight", [new(12f, 10f, -18f, 0f), new(0f, 2f, 0f, 0f), new(0f, 2f, 0f, 0f), new(0f, 2f, 0f, 0f), new(0f, 2f, 0f, 0f)]),
        new("Fist", [new(52f, 50f, -4f, 0f), new(80f, 98f, 0f, 0f), new(85f, 98f, 0f, 0f), new(86f, 98f, 0f, 0f), new(86f, 96f, 0f, 0f)]),
        new("Loose fist", [new(38f, 40f, 4f, 0f), new(52f, 75f, 0f, 0f), new(60f, 80f, 0f, 0f), new(66f, 82f, 0f, 0f), new(70f, 82f, 0f, 0f)]),
        new("Peace", [new(62f, 48f, 4f, 0f), new(2f, 4f, 11f, 0f), new(2f, 4f, -8f, 0f), new(84f, 98f, 0f, 0f), new(86f, 96f, 0f, 0f)]),
        new("Pointing", [new(56f, 50f, 2f, 0f), new(2f, 5f, 0f, 0f), new(84f, 98f, 0f, 0f), new(86f, 98f, 0f, 0f), new(86f, 96f, 0f, 0f)]),
        new("Thumbs up", [new(-20f, -12f, -14f, 0f), new(82f, 98f, 0f, 0f), new(85f, 98f, 0f, 0f), new(86f, 98f, 0f, 0f), new(86f, 96f, 0f, 0f)]),
        new("OK", [new(32f, 28f, 18f, 0f), new(52f, 48f, 0f, 0f), new(14f, 14f, 0f, 0f), new(6f, 10f, -5f, 0f), new(0f, 8f, -12f, 0f)]),
        new("Rock", [new(60f, 50f, 4f, 0f), new(0f, 4f, 5f, 0f), new(84f, 98f, 0f, 0f), new(86f, 98f, 0f, 0f), new(0f, 4f, -10f, 0f)]),
        new("I love you", [new(-16f, -6f, 0f, 0f), new(0f, 4f, 5f, 0f), new(84f, 98f, 0f, 0f), new(86f, 98f, 0f, 0f), new(0f, 4f, -10f, 0f)]),
        new("Call me", [new(-22f, -10f, -8f, 0f), new(80f, 98f, 0f, 0f), new(85f, 98f, 0f, 0f), new(84f, 98f, 0f, 0f), new(0f, 4f, -16f, 0f)]),
        new("Finger heart", [new(44f, 6f, 14f, 0f), new(62f, 30f, 0f, 0f), new(84f, 98f, 0f, 0f), new(86f, 98f, 0f, 0f), new(86f, 96f, 0f, 0f)]),
        new("Paw", [new(30f, 35f, 0f, 0f), new(28f, 88f, 0f, 0f), new(28f, 90f, 0f, 0f), new(28f, 90f, 0f, 0f), new(28f, 88f, 0f, 0f)]),
        new("Claw", [new(8f, 45f, 14f, 0f), new(4f, 62f, 10f, 0f), new(4f, 62f, 1f, 0f), new(4f, 62f, -7f, 0f), new(4f, 62f, -15f, 0f)]),
        new("Tea cup", [new(34f, 30f, 18f, 0f), new(48f, 56f, 0f, 0f), new(54f, 62f, 0f, 0f), new(60f, 70f, 0f, 0f), new(8f, 18f, -10f, 0f)]),
        new("Round grip", [new(20f, 35f, 30f, 0f), new(40f, 48f, 3f, 0f), new(42f, 50f, 0f, 0f), new(44f, 52f, -3f, 0f), new(46f, 52f, -6f, 0f)]),
        new("Thin grip", [new(46f, 46f, 10f, 0f), new(64f, 84f, 0f, 0f), new(68f, 88f, 0f, 0f), new(72f, 90f, 0f, 0f), new(74f, 90f, 0f, 0f)]),
        new("Pinch", [new(34f, 16f, 16f, 0f), new(56f, 34f, 0f, 0f), new(62f, 40f, 0f, 0f), new(66f, 66f, 0f, 0f), new(66f, 72f, 0f, 0f)]),
        new("Phone", [new(-2f, 14f, 20f, 0f), new(30f, 34f, 2f, 0f), new(32f, 36f, 0f, 0f), new(34f, 38f, -2f, 0f), new(38f, 42f, -6f, 0f)]),
    ];

    private static readonly string[] s_fingers = ["oya", "hito", "naka", "kusu", "ko"];
    // Where each finger begins and how long its parts are (a right hand, metres): for the pictures.
    private static readonly Vector3[] s_roots = [new(0.016f, -0.0312f, 0.0192f), new(0.0937f, -0.03f, -0.0011f), new(0.0938f, -0.007f, -0.0032f), new(0.0936f, 0.0161f, -0.0021f), new(0.0912f, 0.0384f, 0.0024f)];
    private static readonly float[][] s_lengths = [[0.075f, 0.032f], [0.048f, 0.024f, 0.024f], [0.051f, 0.0255f, 0.025f], [0.049f, 0.0245f, 0.024f], [0.037f, 0.0185f, 0.02f]];

    private static Quaternion Flat(int finger, bool right) => Quaternion.Normalize(finger == 0
        ? (right ? new Quaternion(-0.9319f, 0.2575f, -0.2474f, 0.0632f) : new Quaternion(0.9319f, -0.2575f, -0.2474f, 0.0632f))
        : new Quaternion(right ? -0.70711f : 0.70711f, 0f, 0f, 0.70711f));

    private static Quaternion Turn(Vector3 axis, float degrees) => Quaternion.CreateFromAxisAngle(axis, degrees * MathF.PI / 180f);

    /// <summary>How a part of a finger sits on the one before it.</summary>
    private static Quaternion Part(int finger, int part, Vector4 f, bool right)
    {
        float side = right ? 1f : -1f;
        return part switch
        {
            0 => Quaternion.Normalize(Flat(finger, right) * Turn(Vector3.UnitX, side * f.W) * Turn(Vector3.UnitY, side * f.Z) * Turn(Vector3.UnitZ, -f.X)),
            1 => Turn(Vector3.UnitZ, -f.Y),
            _ => Turn(Vector3.UnitZ, -f.Y * 0.65f),
        };
    }

    private static Vector4[] Mix(Shape shape, float amount, float spread, float uneven, int seed)
    {
        var random = new Random(seed);
        var relaxed = Shapes[0].Fingers;
        var result = new Vector4[5];
        for(int i = 0; i < 5; i++)
        {
            var f = Vector4.Lerp(relaxed[i], shape.Fingers[i], amount);
            float some = ((random.NextSingle() * 2f) - 1f) * uneven, more = ((random.NextSingle() * 2f) - 1f) * uneven;
            f.X = Math.Clamp(f.X + (some * 12f), -25f, 95f);
            f.Y = Math.Clamp(f.Y + (more * 12f), -12f, 110f);
            if(i > 0)
                f.Z += spread * (i switch { 1 => 9f, 2 => 1f, 3 => -7f, _ => -15f });
            result[i] = f;
        }
        return result;
    }

    /// <summary>Puts a hand into this shape. Hand back what it returned last time while a slider moves; null reads the hand as it is.</summary>
    public static Dictionary<string, Quaternion> Apply(PosingCapability pose, bool right, Shape shape, float amount, float spread, float uneven, int seed, Dictionary<string, Quaternion>? had)
    {
        var now = new Dictionary<string, Quaternion>();
        string end = right ? "_r" : "_l";
        var skeleton = pose.SkeletonPosing;
        if(skeleton.GetBone("j_te" + end, PoseInfoSlot.Character) is not { } hand || !(hand.LastTransform.Rotation.LengthSquared() > 0.5f))
            return now;
        var palm = Quaternion.Normalize(hand.LastTransform.Rotation);
        var back = Quaternion.Conjugate(palm);
        var fingers = Mix(shape, amount, spread, uneven, seed);
        for(int i = 0; i < 5; i++)
        {
            string name = s_fingers[i];
            Quaternion parent = palm, carried = Quaternion.Identity;
            for(int part = 0; part < (i == 0 ? 2 : 3); part++)
            {
                string bone = part switch { 0 => $"j_{name}_a{end}", 1 => $"j_{name}_b{end}", _ => $"iv_{name}_c{end}" };
                if(skeleton.GetBone(bone, PoseInfoSlot.Character) is not { } target)
                    break; // the last joints only exist on some bodies
                if(!(target.LastTransform.Rotation.LengthSquared() > 0.5f))
                    break;
                var was = had is not null && had.TryGetValue(bone, out var known) ? palm * known : Quaternion.Normalize(target.LastTransform.Rotation);
                var here = Quaternion.Normalize(carried * was); // the part before it already took it along
                var want = target.Freeze ? here : Quaternion.Normalize(parent * Part(i, part, fingers[i], right));
                var change = Quaternion.Normalize(Quaternion.Conjugate(here) * want);
                if(MathF.Abs(change.W) < 0.9999999f)
                    skeleton.GetBonePose(target).Apply(new Transform { Position = Vector3.Zero, Rotation = change, Scale = Vector3.Zero }, mirrorMode: PoseMirrorMode.None);
                carried = Quaternion.Normalize(want * Quaternion.Conjugate(was));
                parent = want;
                now[bone] = Quaternion.Normalize(back * want);
            }
        }
        return now;
    }

    /// <summary>The joints of a right hand in this shape, for a picture: across, up, and toward you.</summary>
    public static List<Vector3[]> Joints(Shape shape)
    {
        var all = new List<Vector3[]>();
        for(int i = 0; i < 5; i++)
        {
            var at = s_roots[i];
            var turn = Quaternion.Identity;
            var line = new List<Vector3> { at };
            for(int part = 0; part < s_lengths[i].Length; part++)
            {
                turn = Quaternion.Normalize(turn * Part(i, part, shape.Fingers[i], true));
                at += Vector3.Transform(new Vector3(s_lengths[i][part], 0f, 0f), turn);
                line.Add(at);
            }
            all.Add([.. line.ConvertAll(p => new Vector3(-p.Y, p.X, p.Z))]);
        }
        return all;
    }
}

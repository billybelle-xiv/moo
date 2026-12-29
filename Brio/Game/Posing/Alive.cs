using Brio.Capabilities.Posing;
using Brio.Game.Posing.Skeletons;
using Brio.Game.World;
using Brio.Game.World.Clips;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Math.Quaternion;
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using static FFXIVClientStructs.Havok.Animation.Rig.hkaPose;

namespace Brio.Game.Posing;

/// <summary>
/// Soft breathing and blinking on a frozen pose. It goes on top of the pose every frame and is never saved into it.
/// In a clip that loops, a whole number of breaths and blinks fits, so the end meets the start.
/// </summary>
public static unsafe class Alive
{
    public sealed class State
    {
        public float Breath;      // 0 = off, 1 = normal, 2 = out of breath
        public bool Blink;
        internal bool Broken;
        internal readonly int Seed = Random.Shared.Next(1000);
        internal double HeldAt = double.NaN;
    }

    private const float BreathSeconds = 4.2f;
    private const float BlinkSeconds = 4f;      // about one blink in this long, never exactly on the beat
    private const float BlinkTakes = 0.24f;
    private const float ChestTurn = 1.3f;       // degrees at the top of a normal breath

    private static readonly ConcurrentDictionary<SkeletonPosingCapability, State> _states = new();
    private static readonly Stopwatch _clock = Stopwatch.StartNew();

    public static State? Get(SkeletonPosingCapability posing) => _states.TryGetValue(posing, out var s) ? s : null;

    public static void Set(SkeletonPosingCapability posing, float breath, bool blink)
    {
        breath = float.IsFinite(breath) ? Math.Clamp(breath, 0f, 2f) : 0f;
        if(breath <= 0f && !blink)
        {
            _states.TryRemove(posing, out _);
            return;
        }
        var s = _states.GetOrAdd(posing, _ => new State());
        s.Breath = breath;
        s.Blink = blink;
        s.Broken = false;
    }

    public static void Forget(SkeletonPosingCapability posing) => _states.TryRemove(posing, out _);

    public static bool HasWork(SkeletonPosingCapability posing) => !_states.IsEmpty && _states.ContainsKey(posing);

    // Everything holds still while time is stopped (in clips too) and for a screenshot.
    private static bool Still => WorldStop.IsOn || WorldStop.HeldForShot || (FlatBackgroundRenderer.IsCapturing && !ClipClock.Recording);

    private static double TimeFor(State s)
    {
        double now = ClipClock.Active ? ClipClock.Time : _clock.Elapsed.TotalSeconds;
        if(!Still)
        {
            s.HeldAt = double.NaN;
            return now;
        }
        if(double.IsNaN(s.HeldAt))
            s.HeldAt = now;
        return s.HeldAt;
    }

    /// <summary>How closed the eyes are right now (0 to 1). Always open in a screenshot.</summary>
    public static float Blinking(SkeletonPosingCapability posing)
    {
        if(_states.IsEmpty || !_states.TryGetValue(posing, out var s) || !s.Blink || Still)
            return 0f;
        return BlinkAt(TimeFor(s), ClipClock.FitPeriod(BlinkSeconds), s.Seed);
    }

    internal static float BlinkAt(double time, float period, int seed)
    {
        double round = Math.Floor(time / period);
        float into = (float)(time - (round * period));
        int turn = (int)(round % 100000);
        float room = MathF.Max(0f, period - (BlinkTakes * 2.6f));
        float at = room * (0.08f + (0.84f * Chance(turn, seed)));
        float closed = Lid(into - at);
        if(Chance(turn, seed + 77) > 0.82f) // now and then twice in a row
            closed = MathF.Max(closed, Lid(into - at - (BlinkTakes * 1.4f)));
        return closed;
    }

    // Shut quickly, open again a little slower.
    private static float Lid(float t)
    {
        const float shut = 0.07f, held = 0.11f;
        if(t <= 0f || t >= BlinkTakes)
            return 0f;
        return t < shut ? Smooth(t / shut) : t < held ? 1f : 1f - Smooth((t - held) / (BlinkTakes - held));
    }

    internal static float BreathAt(double time, float period, int seed)
    {
        double turn = (time / period) + (seed / 1000.0); // everyone breathes at their own moment
        float t = (float)(turn - Math.Floor(turn));
        return t < 0.42f ? Smooth(t / 0.42f) : 1f - Smooth((t - 0.42f) / 0.58f);
    }

    private static float Smooth(float t) => t * t * (3f - (2f * t));

    private static float Chance(int turn, int seed)
    {
        uint h = (uint)((turn * 73856093) ^ (seed * 19349663)) + 0x9E3779B9u;
        h = (h ^ (h >> 16)) * 0x45D9F3Bu;
        h = (h ^ (h >> 16)) * 0x45D9F3Bu;
        return ((h ^ (h >> 16)) & 0xFFFF) / 65535f;
    }

    /// <summary>Breathing: the chest lifts a little; the head and the arms keep pointing the way you posed them.</summary>
    public static void ApplyBreath(Skeleton skeleton, SkeletonPosingCapability posing)
    {
        if(_states.IsEmpty || !_states.TryGetValue(posing, out var s) || s.Breath <= 0f || s.Broken || !ReferenceEquals(skeleton, posing.CharacterSkeleton))
            return;
        try
        {
            var body = skeleton.Partials.Count > 0 ? skeleton.Partials[0] : null;
            var chest = body?.GetBone("j_sebo_c");
            if(body is null || chest is null)
                return;
            var pose = body.GetBestPose();
            if(pose == null || pose->Skeleton == null)
                return;

            float breath = BreathAt(TimeFor(s), ClipClock.FitPeriod(BreathSeconds), s.Seed) * s.Breath;
            if(breath <= 0.0001f)
                return;

            // What shouldn't turn along, as it is now.
            var names = Keep;
            var kept = stackalloc Quaternion[names.Length];
            var index = stackalloc int[names.Length];
            Vector3 neck = default;
            for(int i = 0; i < names.Length; i++)
            {
                index[i] = body.GetBone(names[i].Name)?.Index ?? -1;
                if(index[i] < 0)
                    continue;
                var m = pose->AccessBoneModelSpace(index[i], PropagateOrNot.DontPropagate);
                kept[i] = Rotation(m);
                if(i == 0)
                    neck = Position(m);
            }

            var c = pose->AccessBoneModelSpace(chest.Index, PropagateOrNot.Propagate);
            var now = Rotation(c);
            // Which way the chest itself faces now, however the body is posed (lying down too).
            var turned = Quaternion.Normalize(now * Quaternion.Conjugate(FaceCameraAim.RestModelRotation(pose->Skeleton, chest.Index)));
            var side = Vector3.Transform(Vector3.UnitX, turned);
            var next = Quaternion.Normalize(Quaternion.CreateFromAxisAngle(side, -ChestTurn * breath * (MathF.PI / 180f)) * now);
            c->Rotation = *(hkQuaternionf*)&next;
            if(index[0] >= 0)
            {
                var lift = (neck - Position(c)) * (0.014f * breath);
                c->Translation.X += lift.X;
                c->Translation.Y += lift.Y;
                c->Translation.Z += lift.Z;
            }

            for(int i = 0; i < names.Length; i++)
            {
                if(index[i] < 0)
                    continue;
                var m = pose->AccessBoneModelSpace(index[i], PropagateOrNot.Propagate);
                var back = Quaternion.Normalize(Quaternion.Slerp(Rotation(m), kept[i], names[i].Share));
                m->Rotation = *(hkQuaternionf*)&back;
            }
        }
        catch(Exception ex)
        {
            s.Broken = true; // not again every frame
            Brio.Log.Warning(ex, "[Alive] Couldn't make this character breathe.");
        }
    }

    // (the neck first: it tells how big this character is)
    private static readonly (string Name, float Share)[] Keep = [("j_kubi", 0.85f), ("j_ude_a_l", 1f), ("j_ude_a_r", 1f)];

    private static Quaternion Rotation(FFXIVClientStructs.Havok.Common.Base.Math.QsTransform.hkQsTransformf* m) => new(m->Rotation.X, m->Rotation.Y, m->Rotation.Z, m->Rotation.W);
    private static Vector3 Position(FFXIVClientStructs.Havok.Common.Base.Math.QsTransform.hkQsTransformf* m) => new(m->Translation.X, m->Translation.Y, m->Translation.Z);
}

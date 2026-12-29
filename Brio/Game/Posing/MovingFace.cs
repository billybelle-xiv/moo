using Brio.Capabilities.Posing;
using Brio.Game.Posing.Skeletons;
using Brio.Game.World;
using Brio.Game.World.Clips;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Math.QsTransform;
using FFXIVClientStructs.Havok.Common.Base.Math.Quaternion;
using FFXIVClientStructs.Havok.Common.Base.Math.Vector;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using static FFXIVClientStructs.Havok.Animation.Rig.hkaPose;

namespace Brio.Game.Posing;

// The faces and the way they move come from Slappy & Grabby by CandyApple (https://github.com/CandyAppleUwU/SlappyGrabby, GPL-3.0):
//   source/IdleExpressions.cs (the list, the movement), source/ExpressionPreviews.cs, source/ExpressionStyles.cs, source/Faces.cs (blending),
//   source/FaceDynamics.cs (the tongue) and source/TongueRig.cs (fitting it to other faces).
// Changed for BillyBrio: where a face is depends only on the time, so it can be paused, scrubbed and looped, and it goes under your own edits.

/// <summary>
/// BillyBrio: faces that keep moving by themselves, with a timeline. They take the place of the face the game plays; what you posed on the
/// face goes on top of them, and they're never saved into the pose.
/// </summary>
public static unsafe partial class MovingFace
{
    internal enum Move
    {
        Quiet, Scan, Startle, SideEye, Delight, Question, Focus, Squeeze, Shy, Ponder, Pout, Downcast, Scoff, Nervous,
        Sleepy, Shut, WinkLeft, WinkRight, Grin, Laugh, Chew, Talk, DoubleTake
    }

    private enum Lip { Closed, Teeth, Parted }
    internal enum Region { Eyes, Brows, Cheeks, Mouth, Tongue }

    /// <summary>One of the faces to pick from.</summary>
    public sealed class Look
    {
        public int Id { get; internal init; }
        public string Name { get; internal init; } = string.Empty;
        internal Move Move { get; init; }
        internal float Seconds { get; init; }        // once through; it looks the other way the second time
        internal Delta[] Calm { get; init; } = [];
        internal Delta[] Full { get; init; } = [];
        internal Region[] Regions { get; init; } = [];
        public float Length => Seconds * 2f;
    }

    /// <summary>The face someone is wearing.</summary>
    public sealed class State
    {
        public Look Look { get; internal set; } = null!;
        public float Strength { get; set; } = 1f;    // above 1 exaggerates it
        public float Speed { get; set; } = 1f;
        public bool Playing { get; set; } = true;
        public float Position { get; set; }          // seconds
        internal double Last = double.NaN;
        internal int Run = -1;
        internal float ClipFrom;
        internal bool Broken;
        internal Qs[] Base = [];                     // the face before your own edits
        internal bool HasBase;
    }

    public const float MostStrength = 2f, MostSpeed = 3f;

    private static readonly ConcurrentDictionary<SkeletonPosingCapability, State> _states = new();
    private static readonly Stopwatch _clock = Stopwatch.StartNew();
    private static readonly Lazy<Look[]> _looks = new(() => [.. Build().OrderBy(l => l.Name, StringComparer.OrdinalIgnoreCase)]);

    public static IReadOnlyList<Look> Looks => _looks.Value;

    public static State? Get(SkeletonPosingCapability posing) => _states.TryGetValue(posing, out var s) ? s : null;

    /// <summary>Puts a face on, from its beginning. The strength and speed stay how they were.</summary>
    public static State? Wear(SkeletonPosingCapability posing, int id)
    {
        if(Array.Find(_looks.Value, l => l.Id == id) is not { } look)
            return null;
        FaceReplay.Release(posing); // one of the two
        var old = Get(posing);
        var s = new State { Look = look, Strength = old?.Strength ?? 1f, Speed = old?.Speed ?? 1f };
        _states[posing] = s;
        return s;
    }

    /// <summary>For scenes.</summary>
    public static void Restore(SkeletonPosingCapability posing, int id, float strength, float speed, float position, bool playing)
    {
        Forget(posing);
        if(id <= 0 || Wear(posing, id) is not { } s)
            return;
        s.Strength = float.IsFinite(strength) ? Math.Clamp(strength, 0f, MostStrength) : 1f;
        s.Speed = float.IsFinite(speed) ? Math.Clamp(speed, 0f, MostSpeed) : 1f;
        s.Position = float.IsFinite(position) ? Math.Clamp(position, 0f, s.Look.Length) : 0f;
        s.Playing = playing;
    }

    public static void Forget(SkeletonPosingCapability posing) => _states.TryRemove(posing, out _);

    public static bool HasWork(SkeletonPosingCapability posing) => !_states.IsEmpty && _states.ContainsKey(posing);

    // ---------- time ----------

    private static void Advance(State s)
    {
        float length = s.Look.Length;
        if(ClipClock.Active)
        {
            if(s.Run != ClipClock.Run)
                (s.Run, s.ClipFrom) = (ClipClock.Run, s.Position);
            if(s.Playing && s.Speed > 0f) // in a loop a whole number of rounds fits
                s.Position = Wrap(s.ClipFrom + (ClipClock.Time / ClipClock.FitPeriod(length / s.Speed) * length), length);
            s.Last = double.NaN;
            return;
        }
        if(s.Run != -1) // the clip is over: back to where it was
            (s.Run, s.Position) = (-1, s.ClipFrom);

        double now = _clock.Elapsed.TotalSeconds;
        if(s.Playing && !double.IsNaN(s.Last) && !WorldStop.IsOn && !WorldStop.HeldForShot && !FlatBackgroundRenderer.IsCapturing)
            s.Position = Wrap(s.Position + ((float)Math.Clamp(now - s.Last, 0, 0.25) * s.Speed), length);
        s.Last = now;
    }

    private static float Wrap(float at, float length)
    {
        at %= length;
        return at < 0f ? at + length : at;
    }

    // ---------- every frame ----------

    /// <summary>Right before your own edits go on: remembers the face without them, so they can go on top of this one.</summary>
    internal static void Before(Skeleton skeleton, SkeletonPosingCapability posing)
    {
        if(_states.IsEmpty || !_states.TryGetValue(posing, out var s) || !ReferenceEquals(skeleton, posing.CharacterSkeleton))
            return;
        s.HasBase = false;
        if(FaceOf(skeleton) is not { } partial)
            return;
        var pose = partial.GetBestPose();
        int count = pose->Skeleton->Bones.Length;
        if(s.Base.Length != count)
            s.Base = new Qs[count];
        for(int i = 0; i < count; i++)
        {
            int p = pose->Skeleton->ParentIndices[i];
            var here = Read(pose->AccessBoneModelSpace(i, PropagateOrNot.DontPropagate));
            s.Base[i] = p >= 0 ? Relative(Read(pose->AccessBoneModelSpace(p, PropagateOrNot.DontPropagate)), here) : here;
        }
        s.HasBase = true;
    }

    /// <summary>After the pose, once the face hangs on the head again.</summary>
    internal static void Apply(Skeleton skeleton, SkeletonPosingCapability posing)
    {
        if(_states.IsEmpty || !_states.TryGetValue(posing, out var s) || s.Broken || !ReferenceEquals(skeleton, posing.CharacterSkeleton))
            return;
        bool edited = s.HasBase;
        s.HasBase = false;
        if(FaceReplay.IsHeld(posing))
            return;
        try
        {
            Advance(s);
            if(s.Strength <= 0.001f || FaceOf(skeleton) is not { } partial)
                return;
            var pose = partial.GetBestPose();
            var sk = pose->Skeleton;
            int count = sk->Bones.Length;
            if(edited && s.Base.Length != count)
                edited = false;

            var model = new Qs[count];
            var rest = new Qs[count];
            var parents = new int[count];
            for(int i = 0; i < count; i++)
            {
                model[i] = Read(pose->AccessBoneModelSpace(i, PropagateOrNot.DontPropagate));
                rest[i] = Read(sk->ReferencePose[i]);
                parents[i] = sk->ParentIndices[i];
            }
            var bones = partial.BoneArray;
            Put(model, rest, parents, name => partial.GetBone(name)?.Index ?? -1, i => i < bones.Length ? bones[i]?.Name : null,
                edited ? s.Base : null, s.Look, s.Position, s.Strength);
            for(int i = 0; i < count; i++)
            {
                if(parents[i] < 0)
                    continue;
                var t = pose->AccessBoneModelSpace(i, PropagateOrNot.DontPropagate);
                var m = model[i];
                t->Translation = new hkVector4f { X = m.T.X, Y = m.T.Y, Z = m.T.Z, W = 0 };
                t->Rotation = new hkQuaternionf { X = m.R.X, Y = m.R.Y, Z = m.R.Z, W = m.R.W };
                t->Scale = new hkVector4f { X = m.S.X, Y = m.S.Y, Z = m.S.Z, W = 0 };
            }
        }
        catch(Exception ex)
        {
            s.Broken = true;
            Brio.Log.Warning(ex, "[BillyBrio] Couldn't put a moving face on; it's off for this character.");
        }
    }

    private static PartialSkeleton? FaceOf(Skeleton skeleton)
    {
        foreach(var partial in skeleton.Partials)
        {
            if(partial.GetBone("j_f_face") is null)
                continue;
            var pose = partial.GetBestPose();
            if(pose != null && pose->Skeleton != null && pose->ModelPose.Length == pose->Skeleton->Bones.Length
                && pose->Skeleton->ReferencePose.Length >= pose->Skeleton->Bones.Length && pose->Skeleton->ParentIndices.Length >= pose->Skeleton->Bones.Length)
                return partial;
        }
        return null;
    }

    /// <summary>Does this character have the newer kind of face these need?</summary>
    public static bool Fits(SkeletonPosingCapability posing) => posing.CharacterSkeleton is { } skeleton && FaceOf(skeleton) is not null;

    // ---------- the face at one moment ----------

    // The head, and what the game turns to look at things.
    private static bool Stays(string? name)
        => name is null or "j_kao" or "j_f_face" or "j_f_eye_l" or "j_f_eye_r" or "j_f_irisprm_l" or "j_f_irisprm_r" or "j_f_noanim_ago"
            or "j_f_noanim_eyesize_l" or "j_f_noanim_eyesize_r" or "j_face" or "n_faceattach" or "n_faceroot" || !(name.StartsWith("j_f_", StringComparison.Ordinal) || name == "j_ago");

    internal static void Put(Qs[] model, Qs[] rest, int[] parents, Func<string, int> find, Func<int, string?> nameOf, Qs[]? before, Look look, float position, float strength)
    {
        int count = model.Length;
        var local = new Qs[count];
        var game = new Qs[count];
        var sizes = new Vector3[count];
        for(int i = 0; i < count; i++)
        {
            int p = parents[i];
            var now = p >= 0 && p < i ? Relative(model[p], model[i]) : model[i];
            game[i] = now; // with your edits in it
            local[i] = before is null ? now : before[i];
            sizes[i] = local[i].S;
            if(p >= 0 && p < i && !Stays(nameOf(i)))
                local[i] = new Qs(rest[i].T, rest[i].R, sizes[i]); // the game's own expression off
        }

        var at = At(look, position);
        float amount = Math.Clamp(strength, 0f, 1f);
        float push = MathF.Max(1f, strength);

        void Blend(Delta[] deltas, float weight, bool plain = false)
        {
            weight = Math.Clamp(weight, 0f, 1f);
            if(weight <= 0.001f)
                return;
            float by = plain ? 1f : push;
            foreach(var d in deltas)
            {
                int i = find(d.Bone);
                if((uint)i >= (uint)count)
                    continue;
                float w = d.Bone.StartsWith("j_f_bero", StringComparison.Ordinal) ? weight * at.TongueReach : weight;
                if(w <= 0.001f)
                    continue;
                var turn = by == 1f ? d.Turn : Quaternion.Slerp(Quaternion.Identity, d.Turn, by);
                var size = Vector3.Max(Vector3.One + ((d.Size - Vector3.One) * by), new Vector3(0.1f)); // never past nothing: that turns it inside out
                local[i] = new Qs(Vector3.Lerp(local[i].T, rest[i].T + (d.Move * by), w),
                    Quaternion.Slerp(local[i].R, Quaternion.Normalize(rest[i].R * turn), w),
                    Vector3.Lerp(local[i].S, sizes[i] * size, w));
            }
        }

        var face = new Delta[look.Calm.Length];
        for(int i = 0; i < face.Length; i++)
        {
            float w = look.Regions[i] switch { Region.Eyes => at.Eyes, Region.Brows => at.Brows, Region.Cheeks => at.Cheeks, _ => at.Mouth };
            if(look.Id == 217 && look.Regions[i] == Region.Cheeks && look.Calm[i].Bone.EndsWith("_r", StringComparison.Ordinal))
                w = 1f - at.Cheeks; // from one cheek to the other
            face[i] = Between(look.Calm[i], look.Full[i], w);
        }
        Blend(face, amount);

        void Shift(string bone, Vector3 by)
        {
            int i = find(bone);
            if((uint)i < (uint)count)
                local[i] = local[i] with { T = local[i].T + by };
        }
        if(look.Move is Move.Chew or Move.Talk)
        {
            float slide = at.ChewSide * amount, round = at.Round * amount;
            foreach(var d in look.Calm)
            {
                var bone = d.Bone;
                float outward = bone.EndsWith("_l", StringComparison.Ordinal) ? -1f : 1f;
                if(bone == "j_ago")
                    Shift(bone, new Vector3(0, 0, -0.0024f * slide));
                else if(bone.Contains("hoho", StringComparison.Ordinal) && outward * slide > 0f)
                    Shift(bone, new Vector3(0.001f, 0.0006f, 0.003f * outward) * MathF.Abs(slide));
                else if(bone.Contains("lip", StringComparison.Ordinal) && !bone.Contains("_02", StringComparison.Ordinal))
                    Shift(bone, new Vector3(0.003f * round, 0, (-0.0012f * slide) - (outward * (bone.Contains("slip", StringComparison.Ordinal) ? 0.0045f : 0.0015f) * round)));
            }
        }

        // Both eyes glance the same way, on top of where they look already.
        foreach(var name in s_eyes)
        {
            int i = find(name);
            if((uint)i >= (uint)count)
                continue;
            var straight = Straight(rest, parents, i);
            var glance = Quaternion.CreateFromYawPitchRoll(at.LookSide * amount, -at.LookUp * amount, 0);
            local[i] = local[i] with { R = Quaternion.Normalize(local[i].R * Quaternion.Inverse(straight) * glance * straight) };
        }

        if(at.Opening > 0f)
        {
            float opening = at.Opening * Math.Clamp(amount * 1.65f, 0f, 1f);
            int jaw = find("j_ago");
            if((uint)jaw < (uint)count) // the tongue's own mouth opens at the other jaw bone
                local[jaw] = local[jaw] with { T = Vector3.Lerp(local[jaw].T, rest[jaw].T, opening), R = Quaternion.Slerp(local[jaw].R, rest[jaw].R, opening) };
            Blend(Extra.TongueMouth, opening * 0.86f, true);
            Blend(Extra.Tongue, amount, true);
        }
        if(at.TongueReach > 0f)
        {
            foreach(var (bone, deep) in s_tongue)
            {
                int i = find(bone);
                if((uint)i < (uint)count)
                    local[i] = local[i] with { R = Quaternion.Normalize(local[i].R * Quaternion.CreateFromYawPitchRoll(at.TongueSide * deep * amount, 0, at.TongueCurl * deep * amount)) };
            }
            FitTongue(local, rest, parents, find, amount * at.TongueReach);
        }

        Blend(Poses.Blink, amount * at.Close, true);
        if(at.Wink > 0f)
            Blend(look.Move == Move.WinkLeft ? Extra.LidsLeft : Extra.LidsRight, amount * at.Wink, true);
        Blend(Poses.Blink, amount * at.Blink, true);

        // Your own edits on top, in the same way they were on the game's face.
        if(before is not null)
        {
            for(int i = 0; i < count; i++)
            {
                if(parents[i] < 0 || parents[i] >= i)
                    continue;
                var was = before[i];
                local[i] = new Qs(local[i].T + (game[i].T - was.T), Quaternion.Normalize(local[i].R * Quaternion.Conjugate(was.R) * game[i].R),
                    local[i].S * Divide(game[i].S, was.S));
            }
        }

        int head = find("j_kao");
        float pop = at.Pop * amount * MathF.Min(1.45f, 1f + ((push - 1f) * 0.2f));
        for(int i = 0; i < count; i++) // parents come before children
        {
            int p = parents[i];
            if(p < 0 || p >= i)
                continue;
            if(pop > 0.001f && head >= 0 && head < i && nameOf(i) is "j_f_eye_l" or "j_f_eye_r")
            {
                var forward = model[head].R * Quaternion.Inverse(Straight(rest, parents, head));
                var here = Quaternion.Inverse(model[p].R) * forward;
                local[i] = local[i] with { T = local[i].T + (Vector3.Transform(Vector3.UnitZ, here) * (0.023f * pop)), S = local[i].S * (1f + (0.48f * pop)) };
            }
            model[i] = Mul(model[p], local[i]);
        }
    }

    private static readonly string[] s_eyes = ["j_f_eye_l", "j_f_eye_r"];
    private static readonly (string Bone, float Deep)[] s_tongue = [("j_f_bero_01", 0.2f), ("j_f_bero_02", 0.4f), ("j_f_bero_03", 0.65f)];

    // Which way a bone points on a straight, unmoved head.
    private static Quaternion Straight(Qs[] rest, int[] parents, int bone)
    {
        var turn = Quaternion.Identity;
        for(int i = bone, guard = 0; i >= 0 && guard < 64; i = parents[i], guard++)
            turn = rest[i].R * turn;
        return Quaternion.Normalize(turn);
    }

    // The tongue was made on one face. On others it's moved along with where their lower lip is.
    private static readonly Vector3 TongueRoot = new(-0.00209719f, -0.03286743f, -0.00029183f);
    private static readonly Quaternion TongueTurn = new(0, 0, 0.15643448f, 0.9876883f);
    private static readonly Quaternion LipTurn = new(0, 0, -0.25881904f, 0.96592581f);

    private static void FitTongue(Qs[] local, Qs[] rest, int[] parents, Func<string, int> find, float reach)
    {
        int jaw = find("j_f_ago"), root = find("j_f_bero_01"), mid = find("j_f_bero_02"), end = find("j_f_bero_03");
        int l1 = find("j_f_dlip_01_l"), l2 = find("j_f_dlip_02_l"), r1 = find("j_f_dlip_01_r"), r2 = find("j_f_dlip_02_r");
        if(reach <= 0.001f || Math.Min(Math.Min(Math.Min(jaw, root), Math.Min(mid, end)), Math.Min(Math.Min(l1, l2), Math.Min(r1, r2))) < 0
            || parents[root] != jaw || parents[mid] != root || parents[end] != mid || parents[l1] != jaw || parents[r1] != jaw || parents[l2] != l1 || parents[r2] != r1)
            return;
        var midAt = rest[mid].T;
        var endAt = rest[end].T;
        if(!(midAt.X > 0.008f && endAt.X > 0.008f && midAt.Length() < 0.04f && endAt.Length() < 0.04f))
            return;
        float scale = (midAt.Length() + endAt.Length()) / 0.030f;
        float fit = Math.Clamp(reach * 2f, 0f, 1f);
        fit *= fit * (3f - (2f * fit));

        Vector3 LipOffset(int a, int b, float side)
        {
            var actual = local[a].T + Vector3.Transform(local[b].T * local[a].S, local[a].R);
            var from = new Vector3(0.04412192f, -0.04004943f, side) + (local[a].T - rest[a].T);
            var edge = new Vector3(0, 0.008f, 0) + (local[b].T - rest[b].T);
            return actual - (scale * (from + Vector3.Transform(edge, LipTurn * Quaternion.Inverse(rest[a].R) * local[a].R)));
        }
        var offset = (LipOffset(l1, l2, -0.0053051f) + LipOffset(r1, r2, 0.0053051f)) * 0.5f;
        var target = offset + (scale * (TongueRoot + (local[root].T - rest[root].T)));
        if(!float.IsFinite(target.LengthSquared()))
            return;
        local[root] = local[root] with { T = Vector3.Lerp(local[root].T, target, fit) };
        local[mid] = local[mid] with { T = local[mid].T + ((local[mid].T - midAt) * ((scale - 1f) * fit)) };
        local[end] = local[end] with { T = local[end].T + ((local[end].T - endAt) * ((scale - 1f) * fit)) };
        void Align(int i, Quaternion to)
            => local[i] = local[i] with { R = Quaternion.Normalize(Quaternion.Slerp(local[i].R, to * Quaternion.Inverse(rest[i].R) * local[i].R, fit)) };
        Align(root, TongueTurn);
        Align(mid, Quaternion.Conjugate(TongueTurn));
        Align(end, new Quaternion(0, 0, -0.08715576f, 0.99619472f));
    }

    // ---------- how it moves ----------

    private struct Moment
    {
        public float Eyes, Brows, Cheeks, Mouth;     // from the calm face (0) to the full one (1)
        public float LookSide, LookUp;               // radians
        public float Close, Wink, Blink;
        public float ChewSide, Round, Pop;
        public float Opening, TongueReach, TongueCurl, TongueSide;
    }

    private static float Ease(float x)
    {
        x = Math.Clamp(x, 0f, 1f);
        return x * x * (3f - (2f * x));
    }

    private static float Pulse(float t, float at, float rise, float hold, float fall) => Ease((t - at) / rise) * (1f - Ease((t - at - rise - hold) / fall));

    // Up and down this fast, but a whole number of times in the loop, so the end meets the start.
    private static float Wave(float position, float length, float perSecond, float shift = 0f)
        => MathF.Sin((MathF.Tau * MathF.Max(1f, MathF.Round(length * perSecond / MathF.Tau)) * position / length) + shift);

    private static Moment At(Look look, float position)
    {
        var m = new Moment();
        float length = look.Length;
        position = Wrap(position, length);
        bool second_ = position >= look.Seconds;
        float t = (position / look.Seconds) - (second_ ? 1f : 0f);
        float side = second_ ? -1f : 1f;

        bool slow = look.Move is Move.Downcast or Move.Sleepy or Move.Shut or Move.Quiet;
        bool sharp = look.Move is Move.Startle or Move.Squeeze or Move.Nervous;
        float Accent(float phase) => slow ? Pulse(phase, 0.08f, 0.29f, 0.14f, 0.38f)
            : sharp ? Pulse(phase, 0.16f, 0.055f, 0.13f, 0.24f) + (0.43f * Pulse(phase, 0.61f, 0.055f, 0.045f, 0.18f))
            : Pulse(phase, 0.14f, 0.14f, 0.18f, 0.29f);
        // Two short laughs and a smaller one after.
        float Laugh(float phase) => Pulse(phase, 0.14f, 0.055f, 0.035f, 0.09f) + (0.82f * Pulse(phase, 0.315f, 0.045f, 0.03f, 0.09f)) + (0.5f * Pulse(phase, 0.49f, 0.045f, 0.015f, 0.11f));

        float accent = look.Move == Move.Laugh ? Laugh(t) : Accent(t);
        float glance = Pulse(t, 0.09f, 0.028f, 0.23f, 0.058f);
        float second = Pulse(t, 0.53f, 0.036f, 0.115f, 0.075f);
        float breath = 0.5f + (0.5f * Wave(position, length, 1.43f));
        float yaw = side * ((0.046f * glance) - (0.025f * second));
        float up = (0.023f * accent) - (0.018f * second);
        switch(look.Move)
        {
            case Move.Scan: yaw *= 2.7f; up += 0.055f * second; break;
            case Move.Startle: yaw *= 0.5f; up = (0.11f * glance) + (0.05f * accent); break;
            case Move.SideEye: yaw = side * 0.17f * Pulse(t, 0.12f, 0.04f, 0.34f, 0.06f); up = 0.032f * second; break;
            case Move.Delight: up += 0.038f * glance; m.Close = Pulse(t, 0.27f, 0.09f, 0.06f, 0.18f) * (look.Id == 104 ? 0.88f : 0.32f); break;
            case Move.Grin: up += 0.03f * glance; m.Close = 0.16f * Pulse(t, 0.27f, 0.09f, 0.08f, 0.17f); break;
            case Move.Laugh: up += 0.04f * accent; m.Close = 0.54f * accent; break;
            case Move.DoubleTake: yaw = up = 0f; break;
            case Move.Question: yaw *= 1.9f; up = (0.083f * glance) - (0.042f * second); break;
            case Move.Focus: yaw *= 0.54f; up = -0.047f - (0.021f * glance); break;
            case Move.Squeeze: m.Close = Pulse(t, 0.16f, 0.04f, 0.09f, 0.14f) * (look.Id == 113 ? 1f : 0.63f); up = -0.055f * accent; break;
            case Move.Shy: yaw *= 1.75f; up = (-0.12f * accent) + (0.032f * second); break;
            case Move.Ponder: yaw = side * 0.105f * Pulse(t, 0.08f, 0.05f, 0.36f, 0.085f); up = 0.15f * Pulse(t, 0.105f, 0.07f, 0.36f, 0.085f); break;
            case Move.Pout: m.Close = accent * 0.64f; yaw *= 0.3f; break;
            case Move.Downcast: up = -0.071f - (0.08f * accent) + (0.052f * second); m.Close = 0.21f * accent; break;
            case Move.Scoff: up = 0.145f * Pulse(t, 0.18f, 0.065f, 0.055f, 0.105f); yaw *= 2f; break;
            case Move.Nervous: yaw = side * ((0.119f * glance) - (0.10f * second) + (0.063f * Pulse(t, 0.76f, 0.03f, 0.043f, 0.036f))); up = -0.048f * second; break;
            case Move.Sleepy: up = -0.09f * accent; m.Close = Pulse(t, 0.32f, 0.13f, look.Id == 8 ? 0.26f : 0.07f, 0.16f); break;
            case Move.Shut: yaw = up = 0f; m.Close = 1f; break;
            case Move.WinkLeft or Move.WinkRight: m.Wink = Pulse(t, 0.225f, 0.023f, 0.062f, 0.041f); yaw = (look.Move == Move.WinkLeft ? 1f : -1f) * 0.045f * glance; break;
        }
        switch(look.Id)
        {
            case 210: up = 0.045f + (0.055f * accent); break;
            case 215: up = 0.055f + (0.075f * glance); break;
            case 222: yaw = up = 0f; m.Close = Pulse(t, 0.44f, 0.035f, 0.012f, 0.08f); break; // one slow, heavy blink
        }
        (m.LookSide, m.LookUp) = (yaw, up);
        m.Eyes = (0.85f * accent) + (0.15f * breath);
        m.Brows = (0.84f * Accent(t + 0.022f)) + (0.16f * second);
        m.Cheeks = (0.82f * Accent(t - 0.016f)) + (0.18f * breath);
        m.Mouth = Accent(t - 0.036f);
        if(look.Move == Move.Laugh)
        {
            m.Cheeks = Laugh(t - 0.008f);
            m.Mouth = Laugh(t - 0.015f);
        }
        else if(look.Move == Move.Chew)
        {
            // Two rounds of bites and a pause to swallow, then the other cheek.
            float biting = Pulse(t, 0.01f, 0.045f, 0.36f, 0.075f) + Pulse(t, 0.54f, 0.045f, 0.23f, 0.08f);
            float cycle = MathF.Tau * ((8f * t) + (0.055f * MathF.Sin(t * MathF.Tau * 3f)));
            m.Mouth = biting * (0.5f - (0.5f * MathF.Cos(cycle)));
            m.ChewSide = side * biting * (0.54f + (0.46f * MathF.Sin(cycle)));
            m.Cheeks = 0.18f + (0.72f * biting) - (0.43f * m.Mouth);
            m.Close = 0.27f * Pulse(t, 0.86f, 0.05f, 0.015f, 0.065f);
        }
        else if(look.Move == Move.Talk)
        {
            float Syllable(float at, float width, float height) => height * Pulse(t, at, width * 0.38f, width * 0.17f, width * 0.45f);
            m.Mouth = Syllable(0.02f, 0.069f, 0.62f) + Syllable(0.083f, 0.052f, 0.38f) + Syllable(0.145f, 0.097f, 0.98f) + Syllable(0.237f, 0.071f, 0.48f)
                + Syllable(0.31f, 0.08f, 0.71f) + Syllable(0.49f, 0.062f, 0.48f) + Syllable(0.56f, 0.103f, 0.83f) + Syllable(0.65f, 0.06f, 0.32f) + Syllable(0.713f, 0.11f, 0.68f);
            m.Round = Pulse(t, 0.126f, 0.043f, 0.025f, 0.061f) + (0.82f * Pulse(t, 0.53f, 0.056f, 0.032f, 0.05f));
            m.Brows = (0.84f * Pulse(t, 0.07f, 0.06f, 0.06f, 0.14f)) + (0.62f * Pulse(t, 0.48f, 0.05f, 0.12f, 0.17f));
        }
        else if(look.Move == Move.DoubleTake)
        {
            float surprise = Pulse(t, 0.115f, 0.043f, 0.22f, 0.17f);
            m.Pop = (0.77f * surprise) + (0.23f * Pulse(t, 0.134f, 0.032f, 0.009f, 0.054f)) + (0.12f * Pulse(t, 0.23f, 0.028f, 0.01f, 0.067f)) + (0.19f * Pulse(t, 0.505f, 0.034f, 0f, 0.068f));
            m.Eyes = m.Brows = surprise;
            m.Mouth = Pulse(t, 0.147f, 0.079f, 0.22f, 0.21f);
            m.Close = (0.52f * Pulse(t, 0.04f, 0.04f, 0f, 0.04f)) + (0.85f * Pulse(t, 0.605f, 0.024f, 0.014f, 0.039f));
        }
        switch(look.Id)
        {
            case 222: m.Eyes = m.Brows = m.Cheeks = m.Mouth = 1f; break;
            case 217: m.Cheeks = 0.5f + (0.5f * MathF.Sin(t * MathF.Tau)); break;
            case 216: m.Mouth = 0.5f + (0.5f * MathF.Sin(t * 4f * MathF.Tau)); break;
        }

        // The mouth opens before the tongue comes out, and closes after it.
        float out_ = look.Id is 220 or 18 ? 1f : 0f;
        if(look.Id == 219)
        {
            float since = (t - 0.32f) * look.Seconds, held = (0.49f - 0.32f) * look.Seconds;
            out_ = since <= 0f ? 0f : since < held ? MathF.Min(1f, 3f * since) : MathF.Max(0f, MathF.Min(1f, 3f * held) - (4f * (since - held)));
        }
        if(out_ > 0f)
        {
            float lag = 0.27f * breath, mix = Ease((out_ - 0.4f) / 0.6f), flex = mix * (0.6f + (0.4f * lag)) * 0.65f;
            m.Opening = Ease(out_ / 0.6f);
            m.TongueReach = mix * (0.84f + (0.16f * lag));
            m.TongueCurl = flex * 0.14f * Wave(position, length, 1.7f, -0.6f);
            m.TongueSide = flex * 0.094f * Wave(position, length, 3.4f);
        }

        // Quick blinks, at moments where nothing else happens with the lids.
        if(look.Move != Move.Shut && look.Id != 222)
        {
            float late = 0.9f * look.Seconds, early = look.Move == Move.DoubleTake ? 1.9f * look.Seconds : 1.47f * look.Seconds;
            m.Blink = MathF.Max(Lid(position - late), Lid(position - early));
        }
        return m;
    }

    private static float Lid(float b) => b is < 0f or >= 0.2f ? 0f : b < 0.08f ? b / 0.08f : 1f - ((b - 0.08f) / 0.12f);

    // ---------- making the list ----------

    private static class Extra
    {
        public static readonly Delta[] Tongue = Array.FindAll(Poses.TongueOut, d => RegionOf(d.Bone) == Region.Tongue);
        public static readonly Delta[] TongueMouth = Mix(
            (Array.FindAll(Poses.TongueOut, d => PartOf(d.Bone) == "jaw"), 1f),
            (Array.FindAll(Poses.TongueOut, d => PartOf(d.Bone) == "upperlip"), 0.3f),
            (Array.FindAll(Poses.TongueOut, d => PartOf(d.Bone) == "lowerlip"), 0.8f));
        public static readonly Delta[] LidsLeft = Array.FindAll(Poses.Blink, d => d.Bone.EndsWith("_l", StringComparison.Ordinal));
        public static readonly Delta[] LidsRight = Array.FindAll(Poses.Blink, d => d.Bone.EndsWith("_r", StringComparison.Ordinal));
    }

    private static string PartOf(string bone)
    {
        bool Has(string s) => bone.Contains(s, StringComparison.Ordinal);
        return bone.StartsWith("j_f_bero", StringComparison.Ordinal) ? "tongue" : bone is "j_f_ago" or "j_ago" or "j_f_dago" ? "jaw"
            : bone.StartsWith("j_f_eye", StringComparison.Ordinal) ? "eyes" : Has("mab") ? "lids"
            : Has("ulip") || Has("uslip") || Has("umlip") ? "upperlip" : Has("dlip") || Has("dslip") || Has("dmlip") ? "lowerlip"
            : Has("mayu") || Has("miken") ? "brows" : "cheeks";
    }

    private static Region RegionOf(string bone) => PartOf(bone) switch
    {
        "eyes" or "lids" => Region.Eyes,
        "brows" => Region.Brows,
        "jaw" or "upperlip" or "lowerlip" => Region.Mouth,
        "tongue" => Region.Tongue,
        _ => Region.Cheeks,
    };

    private static Delta Rest(string bone) => new(bone, Vector3.Zero, Quaternion.Identity, Vector3.One);

    private static Delta Between(in Delta a, in Delta b, float t)
        => new(a.Bone, Vector3.Lerp(a.Move, b.Move, t), Quaternion.Normalize(Quaternion.Slerp(a.Turn, b.Turn, t)), Vector3.Lerp(a.Size, b.Size, t));

    private static Delta[] Mix(params (Delta[] Pose, float Weight)[] mix)
    {
        var order = new List<string>();
        var sum = new Dictionary<string, Delta>(StringComparer.Ordinal);
        foreach(var (pose, w) in mix)
        {
            if(w == 0f)
                continue;
            foreach(var d in pose)
            {
                if(!sum.TryGetValue(d.Bone, out var was))
                {
                    order.Add(d.Bone);
                    was = Rest(d.Bone);
                }
                sum[d.Bone] = new Delta(d.Bone, was.Move + (d.Move * w), Quaternion.Normalize(Quaternion.Slerp(Quaternion.Identity, d.Turn, w) * was.Turn), was.Size + ((d.Size - Vector3.One) * w));
            }
        }
        return [.. order.Select(b => sum[b])];
    }

    // Closed lips: the upper and lower one go together, the corners further than the middle.
    private static Delta[] Corners(float left, float right, float purse = 0f)
    {
        var result = new List<Delta>();
        foreach(var side in new[] { "l", "r" })
        {
            float curve = side == "l" ? left : right, inward = side == "l" ? 1f : -1f;
            void Pair(string part, float height, float push, float pinch)
            {
                var move = 0.001f * new Vector3(push * purse, height * curve, inward * pinch * purse);
                foreach(var lip in new[] { "u", "d" })
                    result.Add(Rest($"j_f_{lip}{part}_{side}") with { Move = move });
            }
            Pair("lip_01", 0.7f, 3.2f, 0.4f);
            Pair("mlip_01", 2.4f, 2.1f, 1.8f);
            Pair("slip", 5f, 0.65f, 3.1f);
        }
        return [.. result];
    }

    private static List<Look> Build()
    {
        var looks = new List<Look>();
        Delta[] Part(Delta[] pose, Region region) => Array.FindAll(pose, d => RegionOf(d.Bone) == region && !d.Bone.StartsWith("j_f_eyepuru", StringComparison.Ordinal));
        Delta[] Split(Delta[] left, Delta[] right) => [
            .. Array.FindAll(left, d => !d.Bone.EndsWith("_r", StringComparison.Ordinal)),
            .. Array.FindAll(right, d => d.Bone.EndsWith("_r", StringComparison.Ordinal))];
        Delta[] Lips(float lift, float purse = 0f) => Corners(lift, lift, purse);
        Delta[] Open(float wide, float smile = 0f) => Mix((Part(Poses.Gasp, Region.Mouth), wide), (Lips(smile), 1f));

        // Every face has a calm end and a full end, and moves between the two.
        void Bake(int id, string name, Move move, float seconds, Delta[] pose, Lip mouth = Lip.Closed, float rest = 0.8f)
        {
            pose = [.. pose];
            var regions = Array.ConvertAll(pose, d => RegionOf(d.Bone));
            var calm = new Delta[pose.Length];
            for(int i = 0; i < calm.Length; i++)
            {
                float weight = regions[i] switch
                {
                    Region.Eyes => move switch { Move.Sleepy or Move.Squeeze => 0.36f, Move.Grin => 0.87f, _ => 0.68f },
                    Region.Brows => move is Move.Question or Move.Scoff ? 0.36f : 0.65f,
                    Region.Cheeks => move == Move.Grin ? 0.78f : 0.56f,
                    _ => rest,
                };
                var none = Rest(pose[i].Bone);
                calm[i] = Between(none, pose[i], weight);
                if(move == Move.Grin)
                    pose[i] = Between(none, pose[i], regions[i] switch
                    {
                        Region.Cheeks => 1.12f,
                        Region.Mouth => pose[i].Bone.Contains("slip", StringComparison.Ordinal) ? 1.08f : 1.035f,
                        _ => 1f,
                    });
            }
            looks.Add(new Look { Id = id, Name = name, Move = move, Seconds = seconds, Calm = calm, Full = pose, Regions = regions });
        }

        void Add(int id, string name, Move move, float seconds, Delta[]? capture, Delta[] eyes, float lids, Delta[] brows, float brow,
            Delta[] cheeks, float cheek, Delta[] lips, float rest = 0.7f, Lip mouth = Lip.Closed)
        {
            var upper = Mix((Part(eyes, Region.Eyes), lids), (Part(brows, Region.Brows), brow), (Part(cheeks, Region.Cheeks), cheek));
            if(capture != null)
            {
                float eyeMix = move is Move.WinkLeft or Move.WinkRight ? 0f : 0.26f; // the wink itself is timed
                upper = Mix((Part(upper, Region.Eyes), 1f - eyeMix), (Part(capture, Region.Eyes), eyeMix),
                    (Part(upper, Region.Brows), 0.62f), (Part(capture, Region.Brows), 0.38f),
                    (Part(upper, Region.Cheeks), 0.55f), (Part(capture, Region.Cheeks), 0.45f));
                var measured = Part(capture, Region.Mouth);
                if(mouth == Lip.Teeth)
                    lips = measured;
                else if(mouth == Lip.Parted)
                    lips = Mix((lips, 0.65f), (measured, 0.35f));
                else
                {
                    for(int i = 0; i < lips.Length; i++) // the curve and the width, never the gap
                    {
                        var d = lips[i];
                        var u = Array.Find(measured, x => x.Bone == d.Bone.Replace("j_f_d", "j_f_u", StringComparison.Ordinal));
                        var l = Array.Find(measured, x => x.Bone == d.Bone.Replace("j_f_u", "j_f_d", StringComparison.Ordinal));
                        if(u.Bone != null && l.Bone != null)
                            lips[i] = d with { Move = Vector3.Lerp(d.Move, (u.Move + l.Move) * 0.5f, move == Move.Pout ? 0.55f : 0.3f) };
                    }
                }
            }
            Bake(id, name, move, seconds, [.. upper, .. lips], mouth, rest);
        }

        var raised = Split(Poses.Gasp, Poses.Focus);
        var skeptical = Split(Poses.Focus, Poses.Gasp);
        var squint = Split(Poses.Focus, Poses.Relaxed);
        var worried = Mix((Poses.Smirk0, 0.68f), (Poses.Strain, 0.42f));

        Add(101, "Alert", Move.Scan, 4.1f, Poses.Alert,
            Poses.Gasp, 0.94f, Poses.Gasp, 0.76f, Poses.Calm, 0.28f, Lips(-0.06f));
        Add(102, "Amazed", Move.Startle, 5.7f, Poses.Amazed,
            Poses.Gasp, 1.2f, Poses.Gasp, 1.15f, Poses.Gasp, 0.85f, Open(0.64f), 0.38f, Lip.Parted);
        Bake(129, "Angry", Move.Focus, 4.8f, Poses.Angry, Lip.Parted, 0.51f);
        Add(103, "Annoyed", Move.SideEye, 5.5f, Poses.Annoyed,
            Poses.Focus, 0.72f, Poses.Focus, 1.12f, Poses.Wince, 0.48f, Corners(-0.55f, -0.21f));
        var sorry = Poses.Apologetic;
        Add(130, "Apologetic", Move.Downcast, 6.4f, sorry,
            Poses.Relaxed, 0.48f, sorry, 1f, sorry, 1f, Lips(-0.23f, 0.32f));
        Add(104, "Beam", Move.Delight, 5.9f, Poses.Beam,
            Poses.SoftSmile, 1.28f, Poses.Smile0, 0.88f, Poses.Smile0, 1.15f, Lips(1.05f), 0.8f);
        Bake(105, "Big Grin", Move.Grin, 4.6f, Poses.BigGrin, Lip.Teeth, 0.95f);
        Add(106, "Concentrate", Move.Focus, 6.2f, Poses.Concentrate,
            Poses.Focus, 0.5f, Poses.Focus, 0.85f, Poses.Calm, 0.28f, Lips(-0.09f, 0.12f));
        Add(107, "Confused", Move.Question, 4.8f, Poses.Confused,
            squint, 0.64f, skeptical, 1.16f, Poses.Smirk0, 0.48f, Corners(-0.45f, 0.07f, 0.11f));
        Add(108, "Content", Move.Quiet, 7.6f, Poses.Content,
            Poses.SoftSmile, 0.94f, Poses.Relaxed, 0.72f, Poses.Smile0, 0.55f, Lips(0.5f), 0.75f);
        Add(109, "Endure", Move.Squeeze, 5.8f, Poses.Endure,
            Poses.Focus, 0.95f, Poses.Strain, 1.1f, Poses.Wince, 0.87f, [], 0.72f, Lip.Teeth);
        Add(110, "Fake Smile", Move.Nervous, 6.3f, Poses.FakeSmile,
            Poses.Gasp, 0.7f, raised, 0.66f, Poses.Calm, 0.18f, [], 0.66f, Lip.Teeth);
        Add(111, "Furrow", Move.Focus, 4.9f, Poses.Furrow,
            Poses.Wince, 0.68f, Poses.Focus, 1.3f, Poses.Strain, 0.68f, Lips(-0.52f));
        Add(112, "Grin", Move.Delight, 5.2f, Poses.Grin,
            Poses.Smirk0, 0.91f, Poses.Smile0, 0.78f, Poses.Smile0, 0.86f, Lips(1.16f), 0.72f);
        Bake(131, "Laugh", Move.Laugh, 5.1f, Poses.Laugh, Lip.Parted, 0.33f);
        Add(113, "Ouch", Move.Squeeze, 4.3f, Poses.Ouch,
            Poses.Wince, 1.22f, Poses.Wince, 1.12f, Poses.Wince, 1f, Open(0.41f, -0.29f), 0.08f, Lip.Parted);
        Add(114, "Ponder", Move.Ponder, 7.1f, Poses.Ponder,
            Poses.Relaxed, 0.74f, raised, 0.82f, Poses.Smirk0, 0.26f, Corners(0.04f, -0.19f, 0.29f));
        Add(115, "Pucker Up", Move.Pout, 5.5f, Poses.PuckerUp,
            Poses.Lidded, 0.68f, Poses.Calm, 0.94f, Poses.Relaxed, 0.36f, Lips(0.05f, 1f), 0.58f);
        Add(116, "Reflect", Move.Downcast, 8.6f, Poses.Reflect,
            Poses.Lidded, 0.68f, Poses.Relaxed, 0.77f, Poses.Relaxed, 0.58f, Lips(-0.08f));
        Add(117, "Sad", Move.Downcast, 6.8f, Poses.Sad,
            Poses.Worried0, 1.15f, worried, 1.07f, Poses.Worried0, 0.95f, Lips(-0.78f, 0.14f), 0.82f);
        Add(118, "Scared", Move.Nervous, 3.9f, Poses.Scared,
            Poses.Gasp, 1.33f, worried, 1.15f, Poses.Gasp, 0.83f, Open(0.46f, -0.33f), 0.44f, Lip.Parted);
        Add(119, "Scoff", Move.Scoff, 6.1f, Poses.Scoff,
            squint, 0.8f, raised, 0.96f, Poses.Smirk0, 0.68f, Corners(0.67f, -0.23f), 0.21f);
        Add(120, "Shut Eyes", Move.Shut, 7.3f, Poses.ShutEyes,
            Poses.Relaxed, 0.4f, Poses.Calm, 0.53f, Poses.Relaxed, 0.72f, Lips(0.12f));
        Add(121, "Simper", Move.Shy, 5.8f, Poses.Simper,
            Poses.SoftSmile, 0.88f, worried, 0.54f, Poses.Smile0, 0.72f, Corners(0.56f, 0.4f, 0.18f), 0.42f);
        Add(122, "Smile", Move.Quiet, 5.6f, Poses.Smile,
            Poses.Smile0, 0.73f, Poses.Smile0, 0.64f, Poses.Smile0, 0.72f, Lips(0.78f));
        Add(4, "Smirk", Move.SideEye, 6.8f, Poses.Smirk,
            Poses.Smirk0, 0.93f, skeptical, 0.8f, Poses.Smirk0, 0.8f, Corners(0.12f, 0.87f), 0.54f);
        Add(123, "Sneer", Move.Scoff, 4.9f, Poses.Sneer,
            Split(Poses.Wince, Poses.Focus), 0.76f, Poses.Focus, 1.02f,
            Split(Poses.Wince, Poses.Smirk0), 1.08f, Corners(-0.51f, 0.75f, 0.09f));
        Add(124, "Straight Face", Move.Quiet, 8.2f, null,
            Poses.Relaxed, 0.21f, Poses.Calm, 0.19f, Poses.Relaxed, 0.1f, []);
        Bake(132, "Stunned", Move.Focus, 6.7f, Poses.Stunned, Lip.Parted, 0.89f);
        Bake(133, "Surprised", Move.Startle, 4.1f, Poses.Surprised, Lip.Parted, 0.56f);
        Add(125, "Taunt", Move.Question, 4.4f, Poses.Taunt,
            squint, 0.67f, raised, 1.1f, Poses.Smile0, 0.85f, [], 0.76f, Lip.Teeth);
        Add(126, "Wink (Left)", Move.WinkLeft, 5.1f, Poses.WinkLeft,
            Poses.Smile0, 0.64f, raised, 0.76f, Poses.Smile0, 0.9f, Corners(0.96f, 0.49f));
        Add(127, "Wink (Right)", Move.WinkRight, 5.1f, Poses.WinkRight,
            Poses.Smile0, 0.64f, skeptical, 0.76f, Poses.Smile0, 0.9f, Corners(0.49f, 0.96f));
        Add(128, "Worried", Move.Nervous, 5.2f, Poses.Worried,
            Poses.Worried0, 0.9f, worried, 1f, Poses.Worried0, 0.53f, Lips(-0.42f, 0.21f));

        Add(1, "Warm Smile", Move.Delight, 6.8f, null,
            Poses.SoftSmile, 0.78f, Poses.Calm, 0.82f, Poses.Smile0, 0.8f, Lips(0.9f), 0.58f);
        Add(2, "Excited", Move.Scan, 3.7f, null,
            Poses.Smile0, 0.96f, Poses.Gasp, 0.88f, Poses.Smile0, 0.78f, Open(0.23f, 0.9f), 0.25f, Lip.Parted);
        Add(12, "Eepy", Move.Sleepy, 7.2f, null,
            Poses.Lidded, 0.86f, Poses.Relaxed, 0.85f, Poses.Relaxed, 0.75f, Lips(0.04f));
        Add(8, "Super eepy", Move.Sleepy, 5.8f, null,
            Poses.Lidded, 1f, Poses.Worried0, 0.65f, Poses.Relaxed, 0.95f, Lips(-0.1f));
        // From Slappy ExpressionPreviews (reactive styles that were not in IdleExpressions).
        Add(9, "Needy", Move.Squeeze, 5.4f, null,
            Poses.Focus, 0.55f, Poses.Strain, 0.95f, Poses.Strain, 0.85f, Lips(-0.12f, 0.2f));
        Add(14, "Eyes rolling back", Move.Sleepy, 6.2f, null,
            Mix((Poses.Gasp, 0.85f), (Poses.EyeRoll, 1f)), 1f,
            Poses.Wince, 0.9f, Poses.Wince, 0.75f, Open(0.45f, -0.15f), 0.35f, Lip.Parted);
        // Full ahegao from Slappy ExpressionPreviews id 18 (eyes up, jaw open, tongue out).
        Bake(18, "Ahegao", Move.Scan, 5.8f, Poses.Ahegao, Lip.Parted, 0.55f);
        // These take each part of the face from a different one.
        Delta[] Detail(string part, float forward, float lift, float spread = 0f) =>
        [
            Rest($"j_f_{part}_l") with { Move = new Vector3(forward, lift, -spread) },
            Rest($"j_f_{part}_r") with { Move = new Vector3(forward, lift, spread) },
        ];
        var puff = Mix((Detail("dhoho", 0.004f, 0.001f, 0.005f), 1f), (Detail("hoho", 0.003f, 0f, 0.003f), 1f));
        void Mood(int id, string name, Move move, float seconds, Delta[] eyes, Delta[] brows, Delta[] cheeks, Delta[] mouth, Lip lip = Lip.Closed, float rest = 0.68f)
            => Bake(id, name, move, seconds, [.. Part(eyes, Region.Eyes), .. Part(brows, Region.Brows), .. Part(cheeks, Region.Cheeks), .. Part(mouth, Region.Mouth)], lip, rest);

        Mood(200, "Eyebrow Raise", Move.Question, 4.7f, Poses.Calm,
            Split(Poses.Surprised, Poses.Concentrate), Poses.Smirk0, Corners(0.32f, -0.06f));
        Mood(201, "Judging", Move.SideEye, 5.3f, Poses.Annoyed, skeptical, Poses.Relaxed, Corners(-0.31f,-0.08f));
        Mood(202, "Unimpressed", Move.Quiet, 6.7f, Poses.Lidded, Poses.Annoyed, Poses.Calm, Lips(-0.13f));
        Mood(203, "Suspicious", Move.Scan, 4.4f, Poses.Furrow, Poses.Concentrate, Poses.Wince, Lips(-0.2f,0.17f));
        Mood(204, "Mischievous", Move.SideEye, 4.5f, Poses.Smirk0, raised, Poses.Smile0, Corners(0.92f,0.19f));
        Mood(205, "Cocky", Move.Grin, 5.1f, Poses.Focus, skeptical, Poses.Smirk0, Poses.Taunt, Lip.Teeth);
        Mood(206, "Flustered", Move.Nervous, 3.9f, Poses.Confused, worried, Poses.Smile0, Corners(0.59f,0.26f,0.12f), rest:0.31f);
        Mood(207, "Embarrassed", Move.Shy, 5.7f, Poses.SoftSmile, Poses.Apologetic, Poses.Smile0, Lips(0.38f,0.25f));
        Mood(208, "Crazy", Move.Startle, 3.2f, Poses.Scared, raised, Poses.Laugh, Poses.BigGrin, Lip.Teeth,0.94f);
        Mood(209, "Bored", Move.Sleepy, 7.8f, Poses.Lidded, Poses.Calm, Poses.Relaxed, Corners(-0.1f,-0.23f));
        Mood(210, "Puppy Eyes", Move.Shy, 5.6f, Poses.Amazed, Poses.Worried, Poses.Worried0, Lips(-0.54f,0.6f));
        Mood(211, "Sulking", Move.Pout, 5f, Poses.Annoyed, Poses.Furrow, puff, Lips(-0.69f,0.68f));
        Mood(212, "Holding Back Laughter", Move.Laugh, 5.3f, Poses.SoftSmile, raised, Poses.Laugh, Lips(0.94f,0.31f),rest:0.35f);
        Mood(213, "Disgusted", Move.Scoff, 4.9f, Poses.Sneer, Poses.Furrow, Poses.Sneer, Poses.Sneer, Lip.Teeth);
        Mood(214, "Disappointed", Move.Downcast, 6.1f, Poses.Relaxed, Poses.Sad, Poses.Worried0, Lips(-0.67f));
        Mood(215, "Lost in Thought", Move.Ponder, 8.6f, Poses.Reflect, Poses.Ponder, Poses.Relaxed, Lips(0.06f,0.15f));
        Mood(216, "Whistling", Move.Scan, 5.1f, Poses.Calm, Poses.Gasp, puff,
            Mix((Poses.PuckerUp,0.83f),(Open(0.14f),1f)), Lip.Parted,0.82f);
        Mood(217, "Cheek Puff", Move.Quiet, 4.4f, Poses.Focus, Poses.Gasp, puff, Lips(0.02f,0.85f));
        Mood(218, "Lip Bite", Move.Shy, 5.2f, Poses.Smirk0, worried, Poses.Smirk0,
            Mix((Poses.BigGrin,0.43f),(Detail("dlip_01",-0.003f,0.002f),1f)), Lip.Teeth,0.6f);
        Mood(219, "Teasing", Move.Question, 4.8f, Poses.SoftSmile, skeptical, Poses.Smile0, Corners(0.18f,0.89f));
        Mood(220, "Tongue Out", Move.Scan, 5.6f, Poses.Calm, Poses.Gasp, Poses.Smile0, Open(0.64f,0.52f), Lip.Parted);
        Mood(221, "Smitten", Move.Quiet, 6.1f, Poses.SoftSmile, worried, Poses.Smile0, Lips(0.73f,0.13f));
        // (nothing left: the lids half down, the brows and cheeks let go, the corners sunk - and held so, below)
        Mood(222, "Dead Inside", Move.Quiet, 10f, Mix((Poses.Blink, 0.32f), (Poses.Relaxed, 1f)),
            Mix((Poses.Sad, 0.55f)), Detail("hoho", -0.0004f, -0.0012f), Lips(-0.34f));
        Mood(223, "Chewing", Move.Chew, 4.8f, Poses.Calm, Poses.Relaxed, puff,
            Mix((Open(0.15f),1f), (Lips(0.08f,0.36f),1f)), Lip.Parted, 0);
        Mood(224, "Talking", Move.Talk, 4.2f, Poses.Calm, raised, Poses.Smile0,
            Open(0.54f,0.22f), Lip.Parted, 0);
        Mood(225, "Eye Pop", Move.DoubleTake, 4.3f, Poses.Surprised, raised,
            Poses.Amazed, Open(0.88f), Lip.Parted, 0.04f);
        return looks;
    }

    // ---------- the sums ----------

    internal readonly record struct Qs(Vector3 T, Quaternion R, Vector3 S);

    private static Qs Read(hkQsTransformf* t) => Read(in *t);

    private static Qs Read(in hkQsTransformf t)
        => new(new Vector3(t.Translation.X, t.Translation.Y, t.Translation.Z), new Quaternion(t.Rotation.X, t.Rotation.Y, t.Rotation.Z, t.Rotation.W), new Vector3(t.Scale.X, t.Scale.Y, t.Scale.Z));

    internal static Qs Mul(Qs parent, Qs local)
        => new(parent.T + Vector3.Transform(local.T * parent.S, parent.R), Quaternion.Normalize(parent.R * local.R), parent.S * local.S);

    internal static Qs Relative(Qs parent, Qs model)
    {
        var back = Quaternion.Conjugate(parent.R);
        return new(Divide(Vector3.Transform(model.T - parent.T, back), parent.S), Quaternion.Normalize(back * model.R), Divide(model.S, parent.S));
    }

    private static Vector3 Divide(Vector3 a, Vector3 b) => new(b.X == 0f ? a.X : a.X / b.X, b.Y == 0f ? a.Y : a.Y / b.Y, b.Z == 0f ? a.Z : a.Z / b.Z);
}

using Brio.Capabilities.Posing;
using Brio.Game.Posing.Skeletons;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Math.QsTransform;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;

namespace Brio.Game.Posing;

/// <summary>
/// BillyBrio: pause and scrub the faces Slappy &amp; Grabby puts on people. Those aren't animations of the game, so there is nothing to stop
/// or wind back. Instead the last few seconds of the face are remembered while it plays, and any moment of that can be held.
/// A held face stays on that character, whatever the other plugin does next. It goes under your own edits and is never saved into the pose.
/// </summary>
public static unsafe class FaceReplay
{
    public const float Seconds = 10f;            // how far you can go back
    internal const double Every = 1.0 / 30;      // a picture of the face this often; in between is worked out
    private const float Off = 0.6f, Changed = 0.3f; // degrees
    private const int Enough = 4;                // this many bones, so it isn't a stray one
    private const double Gone = 2;               // seconds without a face before it's forgotten

    internal struct Joint
    {
        public Vector3 At;       // seen from the bone it hangs on
        public Quaternion Turn;
        public Vector3 Size;
    }

    internal sealed class Frame(double time, Joint[] joints)
    {
        public double Time = time;
        public readonly Joint[] Joints = joints;
    }

    public sealed class Track
    {
        internal readonly List<Frame> Frames = [];
        internal int Count = -1;                 // bones in this face
        internal bool[] Mine = [], Watched = [];
        internal Quaternion[] Seen = [];         // what the other plugin did to each bone, last time that changed
        internal bool Moving;                    // it changes by itself: a face, not someone's body shape (Customize+)
        internal double LastOn = double.NegativeInfinity;
        internal double At;                      // the moment being held

        /// <summary>Is a moment of it being held?</summary>
        public bool Held { get; internal set; }
        public float Length => Frames.Count > 1 ? (float)(Frames[^1].Time - Frames[0].Time) : 0f;
        /// <summary>Where in the remembered part we are. While it plays that's always the end.</summary>
        public float Position => Held && Frames.Count > 0 ? (float)(At - Frames[0].Time) : Length;
    }

    private static readonly ConcurrentDictionary<SkeletonPosingCapability, Track> _tracks = new();
    private static readonly Stopwatch _clock = Stopwatch.StartNew();

    /// <summary>The face another plugin plays on this one, if there is one to show.</summary>
    public static Track? Get(SkeletonPosingCapability posing)
        => _tracks.TryGetValue(posing, out var t) && t.Frames.Count > 0 && (t.Held || t.Moving) ? t : null;

    public static bool IsHeld(SkeletonPosingCapability posing) => !_tracks.IsEmpty && _tracks.TryGetValue(posing, out var t) && t.Held;

    /// <summary>Hold the face the way it is now.</summary>
    public static void Hold(SkeletonPosingCapability posing)
    {
        if(Get(posing) is { Held: false } t)
            HoldAt(posing, t.Length);
    }

    /// <summary>Hold it at this moment (seconds from the start of what's remembered).</summary>
    public static void HoldAt(SkeletonPosingCapability posing, float position)
    {
        if(Get(posing) is not { } t || !float.IsFinite(position))
            return;
        t.At = t.Frames[0].Time + Math.Clamp(position, 0f, t.Length);
        t.Held = true;
    }

    /// <summary>Let it play again.</summary>
    public static void Release(SkeletonPosingCapability posing)
    {
        if(!_tracks.TryGetValue(posing, out var t) || !t.Held)
            return;
        t.Held = false;
        t.Frames.Clear(); // what comes next doesn't join up with what was there
        t.LastOn = _clock.Elapsed.TotalSeconds;
    }

    public static void Forget(SkeletonPosingCapability posing) => _tracks.TryRemove(posing, out _);

    internal static void Clear()
    {
        if(!_tracks.IsEmpty)
            _tracks.Clear();
    }

    // ---------- every frame, right after the other plugin ----------

    /// <summary>Looks at what the other plugin made of the face. "before" is the pose it got, or null when that's what we saw last.</summary>
    internal static void Watch(Skeleton skeleton, SkeletonPosingCapability posing, hkQsTransformf[]? before)
    {
        if(skeleton.Partials.Count < 2)
            return;
        var partial = skeleton.Partials[1];
        var pose = partial.GetBestPose();
        if(!Usable(pose, out int count) || partial.BoneArray.Length < count || (before is not null && before.Length != count))
            return;

        _tracks.TryGetValue(posing, out var t);
        if(t is not null && t.Count != count) // another face
        {
            _tracks.TryRemove(posing, out _);
            t = null;
        }
        if(t is { Held: true })
            return;
        if(t is null)
        {
            t = new Track { Count = count, Mine = new bool[count], Watched = new bool[count], Seen = new Quaternion[count] };
            for(int i = 0; i < count; i++)
            {
                var name = partial.BoneArray[i]?.Name;
                t.Mine[i] = IsFace(name);
                t.Watched[i] = t.Mine[i] && !IsEye(name);
                t.Seen[i] = Quaternion.Identity;
            }
            _tracks[posing] = t;
        }

        double now = _clock.Elapsed.TotalSeconds;
        var parents = pose->Skeleton->ParentIndices.Data;
        int off = 0, changed = 0;
        for(int i = 0; i < count; i++)
        {
            int p = parents[i];
            if(!t.Watched[i] || p < 0 || p >= count)
                continue;
            var bones = partial.BoneArray;
            if(before is null && (bones[i] is null || bones[p] is null))
                continue;
            Quaternion was = before is null
                ? Between(bones[p]!.LastTransform.Rotation, bones[i]!.LastTransform.Rotation)
                : Between(Turn(before[p]), Turn(before[i]));
            var did = Between(was, Between(Turn(pose->ModelPose.Data[p]), Turn(pose->ModelPose.Data[i])));
            if(Degrees(did, Quaternion.Identity) > Off)
                off++;
            if(Degrees(did, t.Seen[i]) > Changed)
                changed++;
        }
        bool on = off >= Enough;
        if(changed >= Enough)
        {
            // The first look only says what it is. From the second on it's really moving.
            if(on && now - t.LastOn < Gone)
                t.Moving = true;
            for(int i = 0; i < count; i++)
            {
                int p = parents[i];
                var bones = partial.BoneArray;
                if(!t.Watched[i] || p < 0 || p >= count || (before is null && (bones[i] is null || bones[p] is null)))
                    continue;
                Quaternion was = before is null
                    ? Between(bones[p]!.LastTransform.Rotation, bones[i]!.LastTransform.Rotation)
                    : Between(Turn(before[p]), Turn(before[i]));
                t.Seen[i] = Between(was, Between(Turn(pose->ModelPose.Data[p]), Turn(pose->ModelPose.Data[i])));
            }
        }
        if(on)
            t.LastOn = now;
        else if(now - t.LastOn > Gone)
        {
            t.Moving = false;
            t.Frames.Clear();
            return;
        }
        if(!t.Moving || (t.Frames.Count > 0 && now - t.Frames[^1].Time < Every))
            return;

        // The oldest one is used again, so this doesn't leave rubbish behind all the time.
        Joint[]? joints = null;
        while(t.Frames.Count > 1 && now - t.Frames[0].Time > Seconds)
        {
            joints = t.Frames[0].Joints;
            t.Frames.RemoveAt(0);
        }
        joints ??= new Joint[count];
        Read(new ReadOnlySpan<hkQsTransformf>(pose->ModelPose.Data, count), new ReadOnlySpan<short>(parents, count), joints);
        t.Frames.Add(new Frame(now, joints));
    }

    /// <summary>Puts the held moment on. The list with places on the character has to be the one that counts (see PutOnTop).</summary>
    internal static void Apply(Skeleton skeleton, SkeletonPosingCapability posing)
    {
        if(!_tracks.TryGetValue(posing, out var t) || !t.Held || t.Frames.Count == 0 || skeleton.Partials.Count < 2)
            return;
        var pose = skeleton.Partials[1].GetBestPose();
        if(!Usable(pose, out int count) || count != t.Count)
            return;
        Write(new Span<hkQsTransformf>(pose->ModelPose.Data, count), new ReadOnlySpan<short>(pose->Skeleton->ParentIndices.Data, count), t.Mine, t.Frames, t.At);
    }

    private static bool Usable(hkaPose* pose, out int count)
    {
        count = 0;
        if(pose == null || pose->Skeleton == null || pose->ModelPose.Data == null || pose->Skeleton->ParentIndices.Data == null)
            return false;
        count = pose->ModelPose.Length;
        return count > 0 && pose->Skeleton->ParentIndices.Length >= count;
    }

    // ---------- the sums ----------

    internal static bool IsFace(string? name)
        => name is not null && (name.StartsWith("j_f_", StringComparison.Ordinal) || name is "j_ago" || name.StartsWith("j_bero", StringComparison.Ordinal));

    // Eyes follow the camera and other people by themselves: that's no face.
    internal static bool IsEye(string? name)
        => name is not null && (name.StartsWith("j_f_eye", StringComparison.Ordinal) || name.Contains("iris", StringComparison.Ordinal) || name.Contains("noanim", StringComparison.Ordinal));

    internal static void Read(ReadOnlySpan<hkQsTransformf> model, ReadOnlySpan<short> parents, Joint[] into)
    {
        for(int i = 0; i < model.Length; i++)
        {
            int p = parents[i];
            into[i] = p >= 0 && p < model.Length ? From(model[p], model[i]) : new Joint { At = Place(model[i]), Turn = Turn(model[i]), Size = Size(model[i]) };
        }
    }

    internal static void Write(Span<hkQsTransformf> model, ReadOnlySpan<short> parents, bool[] mine, List<Frame> frames, double at)
    {
        // The two pictures around this moment.
        int next = 0;
        while(next < frames.Count - 1 && frames[next].Time < at)
            next++;
        var b = frames[next];
        var a = frames[Math.Max(0, next - 1)];
        double gap = b.Time - a.Time;
        float mix = gap > 1e-6 ? (float)Math.Clamp((at - a.Time) / gap, 0, 1) : 1f;

        // What isn't part of the face keeps its place on the bone it hangs on.
        Span<Joint> now = model.Length <= 256 ? stackalloc Joint[model.Length] : new Joint[model.Length];
        for(int i = 0; i < model.Length; i++)
        {
            int p = parents[i];
            if(p >= 0 && p < i)
                now[i] = mine[i] ? Mix(a.Joints[i], b.Joints[i], mix) : From(model[p], model[i]);
        }
        for(int i = 0; i < model.Length; i++)
        {
            int p = parents[i];
            if(p < 0 || p >= i) // parents come first in the list
                continue;
            var turn = Turn(model[p]);
            Put(ref model[i], Place(model[p]) + Vector3.Transform(now[i].At, turn), Quaternion.Normalize(turn * now[i].Turn), now[i].Size);
        }
    }

    private static Joint From(in hkQsTransformf parent, in hkQsTransformf bone)
    {
        var back = Quaternion.Conjugate(Turn(parent));
        return new Joint { At = Vector3.Transform(Place(bone) - Place(parent), back), Turn = Quaternion.Normalize(back * Turn(bone)), Size = Size(bone) };
    }

    private static Joint Mix(in Joint a, in Joint b, float t)
        => new() { At = Vector3.Lerp(a.At, b.At, t), Turn = Quaternion.Slerp(a.Turn, b.Turn, t), Size = Vector3.Lerp(a.Size, b.Size, t) };

    private static Vector3 Place(in hkQsTransformf q) => new(q.Translation.X, q.Translation.Y, q.Translation.Z);
    private static Vector3 Size(in hkQsTransformf q) => new(q.Scale.X, q.Scale.Y, q.Scale.Z);
    private static Quaternion Turn(in hkQsTransformf q) => Quaternion.Normalize(new Quaternion(q.Rotation.X, q.Rotation.Y, q.Rotation.Z, q.Rotation.W));

    private static void Put(ref hkQsTransformf q, Vector3 at, Quaternion turn, Vector3 size)
    {
        (q.Translation.X, q.Translation.Y, q.Translation.Z) = (at.X, at.Y, at.Z);
        (q.Rotation.X, q.Rotation.Y, q.Rotation.Z, q.Rotation.W) = (turn.X, turn.Y, turn.Z, turn.W);
        (q.Scale.X, q.Scale.Y, q.Scale.Z) = (size.X, size.Y, size.Z);
    }

    private static Quaternion Between(Quaternion from, Quaternion to) => Quaternion.Normalize(Quaternion.Conjugate(from) * to);

    // Acos is no good for tiny angles: this one is.
    internal static float Degrees(Quaternion a, Quaternion b)
    {
        var d = Between(a, b);
        return 2f * MathF.Atan2(new Vector3(d.X, d.Y, d.Z).Length(), MathF.Abs(d.W)) * (180f / MathF.PI);
    }
}

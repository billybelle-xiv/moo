using Brio.Core;
using Brio.Game.Posing.Skeletons;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Math.Quaternion;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using static FFXIVClientStructs.Havok.Animation.Rig.hkaPose;

namespace Brio.Game.Posing;

[Flags]
public enum FaceCameraParts
{
    None = 0,
    Eyes = 1,
    Head = 2,
    Chest = 4,
    Waist = 8,

    Default = Eyes | Head,
}

/// <summary>
/// "Face this camera" / "Look at an actor": Brio turns the bones itself, right after it applies
/// the pose (so posed and physics bones follow, like rotating them with the gizmo).
///
/// Made to feel like the game's own look-at:
///  - it eases in (eyes first and quick, then the head, then the body) instead of snapping;
///  - it can keep following the camera / the other actor smoothly as they move;
///  - heads turn left/right and up/down without tilting sideways, with smaller up/down limits;
///  - stopping eases back to the pose instead of snapping.
/// </summary>
public static unsafe class FaceCameraAim
{
    private sealed class AimState
    {
        public Vector3 WorldTarget;
        public Func<Vector3?>? Target;   // following: where to look this frame (null result = keep the last spot)
        public Func<FaceCameraParts, Vector3?>? PartTarget; // Dynamic Face Control: eyes, head and body each have their own spot
        public FaceCameraParts Parts;
        public float Strength = 0.7f;
        public bool Follow;
        public bool FadingOut;
        public bool Settled;             // not following: stop re-aiming once it has eased in (the head can then be tweaked)
        public readonly Stopwatch Since = Stopwatch.StartNew();
        public long LastTicks = Stopwatch.GetTimestamp();
        public float Dt = 1f / 60f;
        public readonly Dictionary<(int Partial, string Joint), Quaternion> Smoothed = [];
    }

    // (bone, share of the remaining turn, max left/right degrees, max up/down degrees, how fast it catches up)
    private readonly record struct Joint(string Name, float Weight, float MaxYaw, float MaxPitch, float Speed);

    // (name, share of the remaining turn, max left/right °, max up/down °, smoothing speed)
    private static readonly Joint[] WaistBones = [new("j_kosi", 0.45f, 42f, 9f, 4f)];

    private static readonly Joint[] ChestBones =
    [
        new("j_sebo_a", 0.22f, 14f, 7f, 5f),
        new("j_sebo_b", 0.28f, 16f, 8f, 5f),
        new("j_sebo_c", 0.34f, 20f, 10f, 5.5f),
    ];

    private static readonly Joint[] HeadBones =
    [
        new("j_kubi", 0.40f, 30f, 15f, 7f),
        new("j_kao", 0.70f, 50f, 25f, 8f),
    ];

    private static readonly Joint[] EyeBones =
    [
        new("j_f_eye_l", 1.00f, 28f, 18f, 18f),
        new("j_f_eye_r", 1.00f, 28f, 18f, 18f),
    ];

    private const float SettleSeconds = 1.2f;   // not following: re-aim for this long, then hold still
    private const float FadeOutSeconds = 0.9f;

    private static readonly ConcurrentDictionary<Skeleton, AimState> _aims = new();

    /// <summary>
    /// Start looking at <paramref name="worldTarget"/>. With <paramref name="follow"/> and a
    /// <paramref name="target"/>, keep following where it says each frame.
    /// </summary>
    public static void Set(Skeleton skeleton, Vector3 worldTarget, FaceCameraParts parts, float strength = 0.7f, bool follow = false, Func<Vector3?>? target = null)
    {
        if(parts == FaceCameraParts.None)
        {
            Clear(skeleton);
            return;
        }

        var state = new AimState
        {
            WorldTarget = worldTarget,
            Parts = parts,
            Strength = Math.Clamp(strength, 0f, 1f),
            Follow = follow && target is not null,
            Target = target,
        };
        // Already looking somewhere: carry on from where the bones are now (no jump back first).
        if(_aims.TryGetValue(skeleton, out var old))
        {
            foreach(var kv in old.Smoothed)
                state.Smoothed[kv.Key] = kv.Value;
        }
        _aims[skeleton] = state;
    }

    /// <summary>Dynamic Face Control: each part keeps looking where <paramref name="target"/> says (null = that part eases back).</summary>
    public static void SetOwn(Skeleton skeleton, FaceCameraParts parts, Func<FaceCameraParts, Vector3?> target)
    {
        if(_aims.TryGetValue(skeleton, out var aim) && !aim.FadingOut && aim.PartTarget is not null)
        {
            aim.Parts = parts;
            aim.PartTarget = target;
            return;
        }
        var state = new AimState { Parts = parts, Strength = 1f, Follow = true, PartTarget = target };
        if(aim is not null)
        {
            foreach(var kv in aim.Smoothed)
                state.Smoothed[kv.Key] = kv.Value;
        }
        _aims[skeleton] = state;
    }

    /// <summary>The same person with a new model: carry on.</summary>
    public static void MoveTo(Skeleton from, Skeleton to)
    {
        if(_aims.TryRemove(from, out var aim))
            _aims[to] = aim;
    }

    /// <summary>They're gone.</summary>
    public static void Forget(Skeleton skeleton) => _aims.TryRemove(skeleton, out _);

    /// <summary>Stop looking: eases back to the pose.</summary>
    public static void Clear(Skeleton skeleton)
    {
        if(_aims.TryGetValue(skeleton, out var aim) && !aim.FadingOut)
        {
            aim.FadingOut = true;
            aim.Settled = false;
            aim.Since.Restart();
        }
    }

    /// <summary>
    /// Turn following on or off for everyone already looking, right away (no need to press
    /// Face camera again). Off: they finish easing to where they're looking now, then hold.
    /// </summary>
    public static void SetFollow(bool follow)
    {
        foreach(var aim in _aims.Values)
        {
            if(aim.FadingOut || aim.PartTarget is not null)
                continue;
            bool want = follow && aim.Target is not null;
            if(aim.Follow == want)
                continue;
            aim.Follow = want;
            aim.Settled = false;
            aim.Since.Restart();
        }
    }

    /// <summary>Change which parts turn for everyone already looking (unticked parts ease back).</summary>
    public static void SetParts(FaceCameraParts parts)
    {
        foreach(var aim in _aims.Values)
        {
            if(aim.FadingOut || aim.PartTarget is not null || aim.Parts == parts)
                continue;
            aim.Parts = parts;
            aim.Settled = false;
            aim.Since.Restart();
        }
    }

    /// <summary>Change how far they turn for everyone already looking.</summary>
    public static void SetStrength(float strength)
    {
        foreach(var aim in _aims.Values)
        {
            if(aim.FadingOut || aim.PartTarget is not null || aim.Strength == strength)
                continue;
            aim.Strength = Math.Clamp(strength, 0f, 1f);
            aim.Settled = false;
            aim.Since.Restart();
        }
    }

    public static void ClearAll() => _aims.Clear();

    public static bool IsAiming(Skeleton skeleton) => _aims.TryGetValue(skeleton, out var aim) && !aim.FadingOut;

    /// <summary>Waist, chest and head (the body skeleton). Run before face partials are reparented.</summary>
    /// <summary>Is there anything to do for this skeleton (facing the camera, or easing back from it)?</summary>
    public static bool HasWork(Skeleton skeleton) => _aims.ContainsKey(skeleton);

    public static void ApplyBody(Skeleton skeleton)
    {
        if(_aims.IsEmpty || !_aims.TryGetValue(skeleton, out var aim))
            return;

        try
        {
            // Frame time (this runs first each frame).
            long now = Stopwatch.GetTimestamp();
            aim.Dt = Math.Clamp((now - aim.LastTicks) / (float)Stopwatch.Frequency, 0f, 0.1f);
            aim.LastTicks = now;

            if(aim.FadingOut && aim.Since.Elapsed.TotalSeconds > FadeOutSeconds)
            {
                _aims.TryRemove(skeleton, out _);
                return;
            }
            if(!aim.Follow && !aim.FadingOut && !aim.Settled && aim.Since.Elapsed.TotalSeconds > SettleSeconds)
                aim.Settled = true;

            if(aim.Follow && !aim.FadingOut && aim.Target is not null)
            {
                try
                {
                    if(aim.Target() is Vector3 t)
                        aim.WorldTarget = t;
                }
                catch
                {
                    // the camera / actor went away: keep looking at the last spot
                }
            }

            var body = skeleton.Partials.Count > 0 ? skeleton.Partials[0] : null;
            if(body is null)
                return;
            var pose = body.GetBestPose();
            if(pose == null)
                return;

            // All chains run: parts you unticked ease back instead of snapping.
            AimPart(WaistBones, FaceCameraParts.Waist);
            AimPart(ChestBones, FaceCameraParts.Chest);
            AimPart(HeadBones, FaceCameraParts.Head);

            void AimPart(Joint[] bones, FaceCameraParts part)
            {
                bool wanted = TargetFor(skeleton, aim, part, out var target);
                AimChain(body, pose, bones, target, null, aim, 0, wanted);
            }
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "[Face] Couldn't turn the body toward the target; stopping for this character.");
            _aims.TryRemove(skeleton, out _);
        }
    }

    /// <summary>Eyes (the face skeleton). Run after face partials are reparented to the head.</summary>
    public static void ApplyEyes(Skeleton skeleton)
    {
        if(_aims.IsEmpty || !_aims.TryGetValue(skeleton, out var aim))
            return;

        try
        {
            bool wantEyes = TargetFor(skeleton, aim, FaceCameraParts.Eyes, out var target);

            // The head's rest rotation in the body skeleton, to line up the face skeleton's rest pose.
            Quaternion? bodyHeadRest = null;
            if(skeleton.Partials.Count > 0)
            {
                var body = skeleton.Partials[0];
                var bodyPose = body.GetBestPose();
                var bodyHead = body.GetBone("j_kao");
                if(bodyPose != null && bodyHead is not null)
                    bodyHeadRest = RestModelRotation(bodyPose->Skeleton, bodyHead.Index);
            }

            for(int i = 1; i < skeleton.Partials.Count; i++)
            {
                var partial = skeleton.Partials[i];
                if(partial.GetBone("j_f_eye_l") is null && partial.GetBone("j_f_eye_r") is null)
                    continue;

                var pose = partial.GetBestPose();
                if(pose == null)
                    continue;

                // Face skeleton rest → body rest, through the head both skeletons share.
                Quaternion? restFix = null;
                var faceHead = partial.GetBone("j_kao");
                if(bodyHeadRest is Quaternion bhr && faceHead is not null)
                    restFix = bhr * Quaternion.Conjugate(RestModelRotation(pose->Skeleton, faceHead.Index));

                AimChain(partial, pose, EyeBones, target, restFix, aim, i, wantEyes);
            }
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "[Face] Couldn't turn the eyes toward the target; stopping for this character.");
            _aims.TryRemove(skeleton, out _);
        }
    }

    /// <summary>Where this part should look. False when it shouldn't: then it eases back.</summary>
    private static bool TargetFor(Skeleton skeleton, AimState aim, FaceCameraParts part, out Vector3 target)
    {
        target = default;
        if(!aim.Parts.HasFlag(part))
            return false;
        var world = aim.WorldTarget;
        if(aim.PartTarget is not null && !aim.FadingOut)
        {
            if(aim.PartTarget(part) is not { } own || !float.IsFinite(own.X + own.Y + own.Z))
                return false;
            world = own;
        }
        return TryGetTargetInModelSpace(skeleton, world, out target);
    }

    private static bool TryGetTargetInModelSpace(Skeleton skeleton, Vector3 worldTarget, out Vector3 target)
    {
        target = default;

        var charaBase = skeleton.CharacterBase;
        if(charaBase == null)
            return false;

        var model = new Transform
        {
            Position = (Vector3)charaBase->CharacterBase.DrawObject.Object.Position,
            Rotation = (Quaternion)charaBase->CharacterBase.DrawObject.Object.Rotation,
            Scale = (Vector3)charaBase->CharacterBase.DrawObject.Object.Scale * charaBase->ScaleFactor,
        }.ToMatrix();

        if(!Matrix4x4.Invert(model, out var worldToModel))
            return false;

        target = Vector3.Transform(worldTarget, worldToModel);
        return true;
    }

    /// <summary>
    /// Each bone in turn: work out its turn toward the target (from where its parents are now),
    /// ease its current turn toward that, and apply it. Turns are kept relative to the bone, so
    /// they ride along with the animation and later posing.
    /// </summary>
    private static void AimChain(PartialSkeleton partial, hkaPose* pose, Joint[] chain, Vector3 target, Quaternion? restFix,
        AimState aim, int partialIndex, bool partWanted)
    {
        float strength = aim.Strength;
        foreach(var joint in chain)
        {
            var bone = partial.GetBone(joint.Name);
            if(bone is null)
                continue;

            var key = (partialIndex, joint.Name);
            aim.Smoothed.TryGetValue(key, out var smoothed);
            if(smoothed == default)
                smoothed = Quaternion.Identity;
            if((!partWanted || aim.FadingOut) && smoothed.IsIdentity)
                continue; // nothing to ease back

            // Reading through Propagate keeps parents we already turned in sync.
            var modelSpace = pose->AccessBoneModelSpace(bone.Index, PropagateOrNot.Propagate);
            Transform current = modelSpace;

            Quaternion desired;
            if(aim.FadingOut || !partWanted)
            {
                desired = Quaternion.Identity;
            }
            else if(aim.Settled)
            {
                desired = smoothed; // eased in already: hold it (and leave the head free to tweak)
            }
            else
            {
                var rest = RestModelRotation(pose->Skeleton, bone.Index);
                if(restFix is Quaternion fix)
                    rest = fix * rest;

                var toTarget = target - current.Position;
                if(toTarget.LengthSquared() < 1e-6f)
                {
                    desired = smoothed;
                }
                else
                {
                    var turn = NaturalTurn(current.Rotation, rest, Vector3.Normalize(toTarget),
                        joint.Weight * strength,
                        joint.MaxYaw * strength * MathF.PI / 180f,
                        joint.MaxPitch * strength * MathF.PI / 180f);
                    desired = Quaternion.Normalize(Quaternion.Conjugate(current.Rotation) * turn * current.Rotation);
                }
            }

            // Ease toward it: quick for the eyes, slower for the head and body.
            float alpha = 1f - MathF.Exp(-joint.Speed * aim.Dt);
            smoothed = Quaternion.Normalize(Quaternion.Slerp(smoothed, desired, alpha));
            aim.Smoothed[key] = smoothed;

            if(smoothed.IsIdentity)
                continue;
            var rotated = Quaternion.Normalize(current.Rotation * smoothed);
            modelSpace->Rotation = *(hkQuaternionf*)(&rotated);
        }
    }

    /// <summary>
    /// The turn (in model space) that points this bone toward <paramref name="toTarget"/>, the way
    /// people turn: left/right around the bone's own up, then up/down around its own side, with
    /// no sideways tilt. Each part is a share of the remaining angle, within its limits.
    /// </summary>
    private static Quaternion NaturalTurn(Quaternion current, Quaternion rest, Vector3 toTarget, float weight, float maxYaw, float maxPitch)
    {
        // Rest → now: the bone's own frame (its forward was the character's forward, +Z, at rest).
        var frame = Quaternion.Normalize(current * Quaternion.Conjugate(rest));
        var local = Vector3.Transform(toTarget, Quaternion.Conjugate(frame));

        float yaw = MathF.Atan2(local.X, local.Z);
        float pitch = MathF.Atan2(local.Y, MathF.Sqrt(local.X * local.X + local.Z * local.Z));

        // Target behind: turn to that side as far as allowed instead of spinning around.
        yaw = Math.Clamp(yaw * weight, -maxYaw, maxYaw);
        pitch = Math.Clamp(pitch * weight, -maxPitch, maxPitch);
        if(MathF.Abs(yaw) < 1e-5f && MathF.Abs(pitch) < 1e-5f)
            return Quaternion.Identity;

        var swing = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw) * Quaternion.CreateFromAxisAngle(Vector3.UnitX, -pitch);
        return Quaternion.Normalize(frame * swing * Quaternion.Conjugate(frame));
    }

    /// <summary>A bone's rotation in its skeleton's rest (reference) pose, in model space.</summary>
    internal static Quaternion RestModelRotation(hkaSkeleton* skeleton, int boneIndex)
    {
        var q = Quaternion.Identity;
        int idx = boneIndex;
        int guard = 0;
        while(idx >= 0 && guard++ < 256)
        {
            var r = skeleton->ReferencePose[idx].Rotation;
            q = new Quaternion(r.X, r.Y, r.Z, r.W) * q;
            idx = skeleton->ParentIndices[idx];
        }
        return Quaternion.Normalize(q);
    }
}

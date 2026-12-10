using Brio.Core;
using Brio.Game.Posing.Skeletons;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Math.Quaternion;
using System;
using System.Collections.Concurrent;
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
/// "Face this camera": Brio turns the bones itself, right after it applies the pose.
/// The game's own look-at runs earlier, so posed or physics bones (eyes in the face
/// skeleton, breasts) didn't follow it. Turning bones here makes everything attached
/// to them follow, the same as rotating them with the gizmo.
/// </summary>
public static unsafe class FaceCameraAim
{
    private struct AimState
    {
        public Vector3 WorldTarget;
        public FaceCameraParts Parts;
    }

    // (bone name, share of the remaining turn this bone takes, max degrees for this bone)
    private static readonly (string Name, float Weight, float MaxDegrees)[] WaistBones =
    [
        ("j_kosi", 0.35f, 25f),
    ];

    private static readonly (string Name, float Weight, float MaxDegrees)[] ChestBones =
    [
        ("j_sebo_a", 0.25f, 15f),
        ("j_sebo_b", 0.30f, 15f),
        ("j_sebo_c", 0.35f, 15f),
    ];

    private static readonly (string Name, float Weight, float MaxDegrees)[] HeadBones =
    [
        ("j_kubi", 0.40f, 30f),
        ("j_kao", 1.00f, 55f),
    ];

    private static readonly (string Name, float Weight, float MaxDegrees)[] EyeBones =
    [
        ("j_f_eye_l", 1.00f, 30f),
        ("j_f_eye_r", 1.00f, 30f),
    ];

    private static readonly ConcurrentDictionary<Skeleton, AimState> _aims = new();

    public static void Set(Skeleton skeleton, Vector3 worldTarget, FaceCameraParts parts)
    {
        if(parts == FaceCameraParts.None)
            _aims.TryRemove(skeleton, out _);
        else
            _aims[skeleton] = new AimState { WorldTarget = worldTarget, Parts = parts };
    }

    public static void Clear(Skeleton skeleton) => _aims.TryRemove(skeleton, out _);

    public static void ClearAll() => _aims.Clear();

    public static bool IsAiming(Skeleton skeleton) => _aims.ContainsKey(skeleton);

    /// <summary>Waist, chest and head (the body skeleton). Run before face partials are reparented.</summary>
    public static void ApplyBody(Skeleton skeleton)
    {
        if(_aims.IsEmpty || !_aims.TryGetValue(skeleton, out var aim))
            return;

        try
        {
            if(!TryGetTargetInModelSpace(skeleton, aim.WorldTarget, out var target))
                return;

            var body = skeleton.Partials.Count > 0 ? skeleton.Partials[0] : null;
            if(body is null)
                return;

            var pose = body.GetBestPose();
            if(pose == null)
                return;

            if(aim.Parts.HasFlag(FaceCameraParts.Waist))
                AimChain(body, pose, WaistBones, target, null);
            if(aim.Parts.HasFlag(FaceCameraParts.Chest))
                AimChain(body, pose, ChestBones, target, null);
            if(aim.Parts.HasFlag(FaceCameraParts.Head))
                AimChain(body, pose, HeadBones, target, null);
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "[Face] Couldn't turn the body toward the camera; stopping for this character.");
            Clear(skeleton);
        }
    }

    /// <summary>Eyes (the face skeleton). Run after face partials are reparented to the head.</summary>
    public static void ApplyEyes(Skeleton skeleton)
    {
        if(_aims.IsEmpty || !_aims.TryGetValue(skeleton, out var aim) || !aim.Parts.HasFlag(FaceCameraParts.Eyes))
            return;

        try
        {
            if(!TryGetTargetInModelSpace(skeleton, aim.WorldTarget, out var target))
                return;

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

                AimChain(partial, pose, EyeBones, target, restFix);
            }
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "[Face] Couldn't turn the eyes toward the camera; stopping for this character.");
            Clear(skeleton);
        }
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

    private static void AimChain(PartialSkeleton partial, hkaPose* pose, (string Name, float Weight, float MaxDegrees)[] chain, Vector3 target, Quaternion? restFix)
    {
        foreach(var (name, weight, maxDegrees) in chain)
        {
            var bone = partial.GetBone(name);
            if(bone is null)
                continue;

            var rest = RestModelRotation(pose->Skeleton, bone.Index);
            if(restFix is Quaternion fix)
                rest = fix * rest;

            // Reading through Propagate keeps parents we already turned in sync.
            var modelSpace = pose->AccessBoneModelSpace(bone.Index, PropagateOrNot.Propagate);
            Transform current = modelSpace;

            // Which way this bone faces now: its rest pose faces +Z (character forward).
            var facing = Vector3.Normalize(Vector3.Transform(Vector3.UnitZ, Quaternion.Normalize(current.Rotation * Quaternion.Conjugate(rest))));
            var toTarget = target - current.Position;
            if(toTarget.LengthSquared() < 1e-6f)
                continue;
            toTarget = Vector3.Normalize(toTarget);

            var turn = FromTo(facing, toTarget, weight, maxDegrees * MathF.PI / 180f);
            if(turn == Quaternion.Identity)
                continue;

            var rotated = Quaternion.Normalize(turn * current.Rotation);
            modelSpace->Rotation = *(hkQuaternionf*)(&rotated);
        }
    }

    private static Quaternion FromTo(Vector3 from, Vector3 to, float weight, float maxRadians)
    {
        var dot = Math.Clamp(Vector3.Dot(from, to), -1f, 1f);
        var angle = MathF.Acos(dot);
        if(angle < 1e-4f)
            return Quaternion.Identity;

        var axis = Vector3.Cross(from, to);
        if(axis.LengthSquared() < 1e-8f)
            return Quaternion.Identity; // straight behind: don't spin around

        angle = MathF.Min(angle * weight, maxRadians);
        return Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis), angle);
    }

    /// <summary>A bone's rotation in its skeleton's rest (reference) pose, in model space.</summary>
    private static Quaternion RestModelRotation(hkaSkeleton* skeleton, int boneIndex)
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

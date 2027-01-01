using Brio.Capabilities.Posing;
using Brio.Core;
using Brio.Game.Actor;
using Brio.Game.Posing.Skeletons;
using Dalamud.Game;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Math.QsTransform;
using System;
using System.Collections.Generic;
using System.Numerics;
using static FFXIVClientStructs.Havok.Animation.Rig.hkaPose;

namespace Brio.Game.Posing;

/// <summary>
/// BillyBrio: works together with Slappy &amp; Grabby. It moves people's bones after we did (and Customize+ after that), so what you posed was
/// gone again before it was drawn. Both do that inside one small function of the game. So for people it's moving right now, their pose is
/// handed over without your edits, and those go on top right after that function: whatever it does, a bone you move is moved.
/// </summary>
public unsafe partial class SkeletonService
{
    // Slappy & Grabby and Customize+ sit inside the function this one calls first.
    private const string AfterOthersSignature = "48 89 5C 24 ?? 48 89 6C 24 ?? 48 89 74 24 ?? 57 48 83 EC ?? 48 8B 05 ?? ?? ?? ?? 48 33 C4 48 89 44 24 ?? 48 8B D9 48 8D 0D ?? ?? ?? ?? E8 ?? ?? ?? ?? 48 8B D0 48 8B CB E8 ?? ?? ?? ?? 48 81 C3";

    private delegate nint AfterOthersDelegate(nint a1);
    private Hook<AfterOthersDelegate>? _afterOthersHook;

    private const long KeepGoing = 2000; // ms: it doesn't switch back and forth when the other one stops for a moment
    private const float Turned = 0.99996f; // about one degree
    private const float Carried = 0.15f; // hips this far from where they belong (m): someone is holding them

    private sealed class Together
    {
        public long MovedAt = long.MinValue / 2;
        public bool Told;
        public bool Before;                    // is this frame's pose from before your edits in here?
        public readonly List<Saved> Parts = [];
    }

    private sealed class Saved
    {
        public hkQsTransformf[] Local = [], Model = [];
        public uint[] Flags = [];
        public byte LocalInSync;
        public hkaPose* Pose;
    }

    private readonly Dictionary<Skeleton, Together> _together = [];
    private static readonly Dictionary<nint, long> s_carried = [];

    /// <summary>Is another plugin holding this character somewhere else right now?</summary>
    public static bool IsCarried(nint charaBase)
        => charaBase != 0 && s_carried.TryGetValue(charaBase, out var at) && Environment.TickCount64 - at < 1000;

    private void HookAfterOthers(ISigScanner scanner, IGameInteropProvider hooking)
    {
        try
        {
            _afterOthersHook = hooking.HookFromAddress<AfterOthersDelegate>(scanner.ScanText(AfterOthersSignature), AfterOthersDetour);
            _afterOthersHook.Enable();
        }
        catch(Exception ex) // after a game update, for one: everything else keeps working
        {
            _afterOthersHook = null;
            Brio.Log.Warning(ex, "[BillyBrio] Can't put poses on top of Slappy & Grabby's in this version of the game.");
        }
    }

    private nint AfterOthersDetour(nint a1)
    {
        var result = _afterOthersHook!.Original(a1);
        try
        {
            AfterOthers();
        }
        catch(Exception ex)
        {
            LogProblem(ex, "putting poses on top of another plugin's");
        }
        try
        {
            HoldPoses();
        }
        catch(Exception ex)
        {
            LogProblem(ex, "holding poses for a screenshot");
        }
        return result;
    }

    /// <summary>Is someone else moving this one, so your edits have to wait until after that?</summary>
    private bool GoesLast(Skeleton skeleton)
        => _afterOthersHook is not null && LetGo.IsRunning && _together.TryGetValue(skeleton, out var t) && Environment.TickCount64 - t.MovedAt < KeepGoing;

    /// <summary>Is a face of the other plugin paused on this one? Then that has to go on last too, also when nobody moves them any more.</summary>
    private bool HoldsFace(Skeleton skeleton, SkeletonPosingCapability posing)
        => _afterOthersHook is not null && FaceReplay.IsHeld(posing) && ReferenceEquals(posing.CharacterSkeleton, skeleton);

    private static bool HasEdits(SkeletonPosingCapability posing)
        => posing.HasTransitiveActions || posing.PoseInfo.HasAnyStacks;

    private static bool HasExtras(Skeleton skeleton, SkeletonPosingCapability posing)
        => FaceCameraAim.HasWork(skeleton) || ExpressionSliders.HasWork(posing) || Alive.HasWork(posing) || MovingFace.HasWork(posing);

    private void SaveBefore(Skeleton skeleton)
    {
        if(!_together.TryGetValue(skeleton, out var t))
            _together[skeleton] = t = new Together();
        for(int i = 0; i < skeleton.Partials.Count; i++)
        {
            if(t.Parts.Count <= i)
                t.Parts.Add(new Saved());
            var saved = t.Parts[i];
            var pose = saved.Pose = skeleton.Partials[i].GetBestPose();
            if(pose == null)
                continue;
            int count = pose->ModelPose.Length;
            if(count <= 0 || pose->LocalPose.Length != count || pose->BoneFlags.Length < count || pose->ModelPose.Data == null || pose->LocalPose.Data == null || pose->BoneFlags.Data == null)
            {
                saved.Pose = null;
                continue;
            }
            pose->SyncModelSpace(); // so there's something to compare with later
            if(saved.Model.Length != count)
                (saved.Local, saved.Model, saved.Flags) = (new hkQsTransformf[count], new hkQsTransformf[count], new uint[count]);
            new ReadOnlySpan<hkQsTransformf>(pose->LocalPose.Data, count).CopyTo(saved.Local);
            new ReadOnlySpan<hkQsTransformf>(pose->ModelPose.Data, count).CopyTo(saved.Model);
            new ReadOnlySpan<uint>(pose->BoneFlags.Data, count).CopyTo(saved.Flags);
            saved.LocalInSync = pose->LocalInSync;
        }
        t.Before = true;
    }

    // The others get the pose the way the game made it.
    private void PutBefore()
    {
        foreach(var skeleton in _skeletonsToUpdate)
        {
            if(!_together.TryGetValue(skeleton, out var t) || !t.Before)
                continue;
            for(int i = 0; i < t.Parts.Count && i < skeleton.Partials.Count; i++)
            {
                var saved = t.Parts[i];
                var pose = saved.Pose;
                int count = saved.Model.Length;
                if(pose == null || pose != skeleton.Partials[i].GetBestPose() || pose->ModelPose.Length != count)
                    continue;
                saved.Local.CopyTo(new Span<hkQsTransformf>(pose->LocalPose.Data, count));
                saved.Model.CopyTo(new Span<hkQsTransformf>(pose->ModelPose.Data, count));
                saved.Flags.CopyTo(new Span<uint>(pose->BoneFlags.Data, count));
                pose->ModelInSync = 1;
                pose->LocalInSync = saved.LocalInSync;
            }
        }
    }

    private void AfterOthers()
    {
        if(!_gPoseService.IsGPosing)
        {
            if(_together.Count > 0)
            {
                _together.Clear();
                s_carried.Clear();
            }
            FaceReplay.Clear();
            return;
        }
        if(!LetGo.IsRunning && _together.Count == 0)
            return;

        using var speed = SpeedMeter.Measure(SpeedMeter.Part.Posing);

        long now = Environment.TickCount64;
        foreach(var skeleton in _skeletonsToUpdate)
        {
            if(!skeleton.IsValid || skeleton.CharacterBase is null || !_skeletonToPosingCapability.TryGetValue(skeleton, out var posing) || !ReferenceEquals(posing.CharacterSkeleton, skeleton))
                continue;
            _together.TryGetValue(skeleton, out var t);
            try
            {
                if(LetGo.IsRunning && MovedByOthers(skeleton, t, out bool carried))
                {
                    if(t is null)
                        _together[skeleton] = t = new Together();
                    t.MovedAt = now;
                    if(carried)
                        s_carried[(nint)skeleton.CharacterBase] = now;
                }
                if(LetGo.IsRunning)
                    WatchFace(skeleton, posing, t);
                if(t is not { Before: true })
                    continue;
                t.Before = false;
                bool first = !t.Told;
                t.Told = true;
                if(first) // should the game ever stop right here, the log says so
                    Brio.Log.Info($"[Together] Putting a pose on top of another plugin's ({skeleton.Partials.Count} parts)...");
                PutOnTop(skeleton, posing);
                if(first)
                    Brio.Log.Info("[Together] ...done.");
            }
            catch(Exception ex)
            {
                if(t is not null)
                    t.Before = false;
                LogProblem(ex, "putting a pose on top of another plugin's");
            }
        }
    }

    // What it made of the face, before your own edits go on top.
    private static void WatchFace(Skeleton skeleton, SkeletonPosingCapability posing, Together? t)
    {
        if(skeleton.Partials.Count < 2)
            return;
        if(t is not { Before: true })
        {
            FaceReplay.Watch(skeleton, posing, null);
            return;
        }
        if(t.Parts.Count > 1 && t.Parts[1] is { } saved && saved.Pose != null && saved.Pose == skeleton.Partials[1].GetBestPose())
            FaceReplay.Watch(skeleton, posing, saved.Model);
    }

    private static bool MovedByOthers(Skeleton skeleton, Together? t, out bool carried)
    {
        carried = false;
        bool moved = false;
        for(int p = 0; p < Math.Min(2, skeleton.Partials.Count); p++) // body and face: hair moves by itself
        {
            var partial = skeleton.Partials[p];
            var pose = partial.GetBestPose();
            if(pose == null || pose->Skeleton == null)
                continue;
            var saved = t is { Before: true } && p < t.Parts.Count && t.Parts[p].Pose == pose ? t.Parts[p] : null;
            if(t is { Before: true } && saved is null)
                continue;
            var bones = partial.BoneArray;
            int count = Math.Min(bones.Length, pose->ModelPose.Length);
            for(int i = 0; i < count; i++)
            {
                var bone = bones[i];
                if(bone is null || (moved && !(p == 0 && bone.Name is "n_hara" or "j_kosi")))
                    continue;
                Transform is_ = pose->AccessBoneModelSpace(i, PropagateOrNot.DontPropagate);
                Transform was = saved is null ? bone.LastTransform : Of(ref saved.Model[i]);
                float same = MathF.Abs(Quaternion.Dot(Quaternion.Normalize(is_.Rotation), Quaternion.Normalize(was.Rotation)));
                moved |= same < Turned;
                if(p == 0 && bone.Name is "n_hara" or "j_kosi" && Vector3.Distance(is_.Position, was.Position) > Carried)
                    moved = carried = true;
            }
        }
        return moved;
    }

    private static Transform Of(ref hkQsTransformf q)
    {
        fixed(hkQsTransformf* p = &q)
            return p;
    }

    private void PutOnTop(Skeleton skeleton, SkeletonPosingCapability posing)
    {
        // The others write some bones straight into the list. From here on that list is what counts, or children
        // would jump back to where they were before.
        foreach(var partial in skeleton.Partials)
        {
            var pose = partial.GetBestPose();
            if(pose == null || pose->BoneFlags.Data == null)
                continue;
            pose->SyncModelSpace();
            for(int i = 0; i < pose->BoneFlags.Length; i++)
                pose->BoneFlags.Data[i] = 1; // its own place has to be worked out again
            pose->LocalInSync = 0;
        }

        FaceReplay.Apply(skeleton, posing); // a paused face: under your edits

        if(posing.PoseInfo.HasAnyStacks)
        {
            MovingFace.Before(skeleton, posing);
            var slot = posing.GetSlot(skeleton);
            foreach(var partial in skeleton.Partials)
            {
                var pose = partial.GetBestPose();
                if(pose == null)
                    continue;
                var bones = partial.BoneArray;
                int count = Math.Min(pose->Skeleton->Bones.Length, bones.Length);
                for(int i = 0; i < count; i++)
                    if(bones[i] is { } bone)
                        foreach(var info in posing.GetBonePose(bone, slot).Stacks)
                            ApplySnapshot(pose, bone, info);
            }
        }
        skeleton.UpdateCachedTransforms(CacheTypes.LastTransform, bodyOnly: true);
        ReparentPartials(skeleton);
        if(HasExtras(skeleton, posing))
            ApplyExtras(skeleton, posing);
        skeleton.UpdateCachedTransforms(CacheTypes.LastTransform);
    }
}

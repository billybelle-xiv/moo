using Brio.Core;
using Brio.Game.Posing.Skeletons;
using Brio.Game.World;
using FFXIVClientStructs.Havok.Common.Base.Math.QsTransform;
using System;
using System.Collections.Generic;

namespace Brio.Game.Posing;

/// <summary>
/// BillyBrio: one screenshot is many pictures, and they all have to show the same body. Customize+ puts its changes on again in every
/// frame, on top of what the game made of the pose. While the game's clock stands still for the shot that doesn't always work out, and
/// your character flickered between with and without. So the finished pose of the moment you pressed the button is kept and put back
/// in every frame, after everyone had their turn.
/// </summary>
public unsafe partial class SkeletonService
{
    private sealed class ShotPose
    {
        public readonly List<Saved> Parts = [];
        public readonly List<byte> InSync = [];
        public FFXIVClientStructs.FFXIV.Common.Math.Vector3 Scale;
        public nint Model;
        public long Seen;
    }

    private readonly Dictionary<Skeleton, ShotPose> _shotPoses = [];
    private readonly List<Skeleton> _shotGone = [];
    private long _shotRound;

    /// <summary>A screenshot is being taken: everyone stays exactly as they are.</summary>
    public static bool HoldForShot { get; set; }

    private void HoldPoses()
    {
        if(!_gPoseService.IsGPosing)
        {
            _shotPoses.Clear();
            HoldForShot = false;
            return;
        }
        if(HoldForShot && !FlatBackgroundRenderer.IsCapturing && !FlatBackgroundRenderer.IsSaving)
            HoldForShot = false; // whatever happened to it: nobody stays stuck

        _shotRound++;
        foreach(var skeleton in _skeletonsToUpdate)
        {
            if(!skeleton.IsValid || skeleton.CharacterBase is null)
                continue;
            if(!_shotPoses.TryGetValue(skeleton, out var kept))
                _shotPoses[skeleton] = kept = new ShotPose();
            bool back = HoldForShot && kept.Model == (nint)skeleton.CharacterBase && kept.Seen > 0;
            kept.Seen = _shotRound;
            var body = &skeleton.CharacterBase->CharacterBase.DrawObject.Object;
            if(back)
            {
                if(!body->Scale.Equals(kept.Scale))
                    body->Scale = kept.Scale;
            }
            else
                (kept.Model, kept.Scale) = ((nint)skeleton.CharacterBase, body->Scale);
            for(int i = 0; i < skeleton.Partials.Count; i++)
            {
                if(kept.Parts.Count <= i)
                {
                    kept.Parts.Add(new Saved());
                    kept.InSync.Add(0);
                }
                HoldPart(skeleton.Partials[i], kept, i, back);
            }
        }

        // Whoever left. (Every now and then is enough.)
        if((_shotRound & 127) != 0)
            return;
        _shotGone.Clear();
        foreach(var (skeleton, kept) in _shotPoses)
            if(_shotRound - kept.Seen > 120)
                _shotGone.Add(skeleton);
        foreach(var skeleton in _shotGone)
            _shotPoses.Remove(skeleton);
    }

    private static void HoldPart(PartialSkeleton partial, ShotPose kept, int i, bool back)
    {
        var saved = kept.Parts[i];
        var pose = partial.GetBestPose();
        int count = pose == null ? 0 : pose->ModelPose.Length;
        if(count <= 0 || pose->LocalPose.Length != count || pose->BoneFlags.Length < count || pose->ModelPose.Data == null || pose->LocalPose.Data == null || pose->BoneFlags.Data == null)
        {
            saved.Pose = null;
            return;
        }
        var local = new Span<hkQsTransformf>(pose->LocalPose.Data, count);
        var model = new Span<hkQsTransformf>(pose->ModelPose.Data, count);
        var flags = new Span<uint>(pose->BoneFlags.Data, count);
        if(back && saved.Pose == pose && saved.Model.Length == count)
        {
            saved.Local.CopyTo(local);
            saved.Model.CopyTo(model);
            saved.Flags.CopyTo(flags);
            pose->LocalInSync = saved.LocalInSync;
            pose->ModelInSync = kept.InSync[i];
            return;
        }
        if(saved.Model.Length != count)
            (saved.Local, saved.Model, saved.Flags) = (new hkQsTransformf[count], new hkQsTransformf[count], new uint[count]);
        local.CopyTo(saved.Local);
        model.CopyTo(saved.Model);
        flags.CopyTo(saved.Flags);
        saved.LocalInSync = pose->LocalInSync;
        kept.InSync[i] = pose->ModelInSync;
        saved.Pose = pose;
    }
}

using Brio.Core;
using Brio.Resources;
using System;
using System.Collections.Generic;
using System.Linq;
using static FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase;

namespace Brio.Game.Posing.Skeletons;

public class Bone(int index, Skeleton skeleton, PartialSkeleton partial)
{
    public int Index = index;
    public string Name = null!;

    public Skeleton Skeleton = skeleton;

    public PartialSkeleton Partial = partial;
    public int PartialId => Partial.Id;

    private string? _friendlyName;
    public string FriendlyName => _friendlyName ??= Localize.Get($"bones.{Name}", Name);

    public string FriendlyDescriptor
    {
        get
        {
            var end = $"{Name} ({PartialId}.{Index})";
            var friendly = Localize.GetNullable($"bones.{Name}");
            if(friendly != null)
                return $"{friendly} - {end}";
            return end;
        }
    }

    public Bone? Parent;

    public bool IsPartialRoot;
    public bool IsSkeletonRoot;

    public float BoneAdjustmentOffset = 0.01f;
    public bool IsBoneAdjustmentSet = false;
    public bool Freeze = false;

    public List<Bone> Children = [];
    public List<Skeleton> Attachments = [];

    // This bone's edits, remembered so they don't have to be looked up by name for every bone, every frame.
    internal PoseInfo? PoseInfoOwner;
    internal PoseInfoSlot PoseInfoSlot;
    internal BonePoseInfo? CachedPoseInfo;

    // The same for the overlay's filter.
    internal BoneFilter? FilteredBy;
    internal int FilterVersion;
    internal PoseInfoSlot FilterSlot;
    internal bool FilterAllows;

    public Transform LastTransform = Transform.Identity;
    public Transform LastRawTransform = Transform.Identity;

    public unsafe bool IsHidden
    {
        // Note: These should not be manipulate by users, but they are still needed when importing poses etc
        get
        {
            // If we're a partial root, or the root bone and we're not attached to anything, we should not be displayed
            if(IsPartialRoot && !(IsSkeletonRoot && Skeleton.AttachedTo != null))
                return true;

            // The jaw on partial 0 in humans is a special case, we don't want to display it
            // (The name first: asking the game what kind of model it is takes much longer.)
            if(PartialId == 0 && Name == "j_ago" && Skeleton.CharacterBase != null
                && Skeleton.CharacterBase->CharacterBase.GetModelType() == ModelType.Human)
                return true;

            return false;
        }
    }

    public unsafe bool EligibleForIK => Parent != null && !Parent.IsHidden;

    private bool? isFaceBone;
    public bool IsFaceBone
    {
        get
        {
            if(isFaceBone.HasValue) return isFaceBone.Value;
            isFaceBone = Name == "j_kao" || GetBonesToDepth(int.MaxValue, false).Any(b => b.Name == "j_kao");
            return isFaceBone.Value;
        }
    }

    public Bone? GetFirstVisibleParent()
    {
        if(Parent == null)
            return null;

        if(Parent.IsHidden)
            return Parent.GetFirstVisibleParent();

        return Parent;
    }

    public List<Bone> GetBonesToDepth(int depth, bool stopAtHidden, int? lastPartial = null, List<Bone>? bones = null)
    {
        bones ??= [];
        lastPartial ??= PartialId;

        bones.Add(this);

        if(depth == 0 || Parent == null)
            return bones;

        if(stopAtHidden && Parent.IsHidden)
            return bones;

        if(Parent.PartialId != lastPartial)
            return bones;

        return Parent.GetBonesToDepth(depth - 1, stopAtHidden, lastPartial, bones);
    }
}

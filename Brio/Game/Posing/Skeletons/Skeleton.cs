using Brio.Core;
using Brio.Game.Actor.Interop;
using FFXIVClientStructs.Havok.Animation.Rig;
using System;
using System.Collections.Generic;
using static FFXIVClientStructs.Havok.Animation.Rig.hkaPose;
using GameSkeleton = FFXIVClientStructs.FFXIV.Client.Graphics.Render.Skeleton;

namespace Brio.Game.Posing.Skeletons;

public class Skeleton : IDisposable
{
    public List<PartialSkeleton> Partials { get; } = [];

    public PartialSkeleton RootPartial { get; init; } = null!;

    public Bone RootBone { get; init; } = null!;

    public bool IsValid { get; set; } = false;

    public unsafe BrioCharacterBase* CharacterBase => (BrioCharacterBase*)GameSkeleton->Owner;

    public unsafe GameSkeleton* GameSkeleton { get; init; }

    public List<Bone> Bones { get; set; } = [];

    public List<Skeleton> Attachments
    {
        get
        {
            var result = new List<Skeleton>();
            foreach(var bone in Bones)
                result.AddRange(bone.Attachments);

            return result;
        }
    }

    public Bone? AttachedTo { get; set; } = null;


    private const int MaxPoses = 4;

    public unsafe Skeleton(GameSkeleton* gameSkeleton)
    {
        GameSkeleton = gameSkeleton;

        var known = new HashSet<Bone>();
        var partialCount = gameSkeleton->PartialSkeletonCount;
        for(int partialIdx = 0; partialIdx < partialCount; partialIdx++)
        {
            var partial = &gameSkeleton->PartialSkeletons[partialIdx];
            var newPartial = new PartialSkeleton(this, partialIdx);
            Partials.Add(newPartial);

            for(int poseIdx = 0; poseIdx < MaxPoses; poseIdx++)
            {
                var pose = partial->GetHavokPose(poseIdx);
                if(pose != null)
                {
                    newPartial.Poses.Add((nint)pose);
                    var boneCount = pose->Skeleton->Bones.Length;
                    for(int boneIdx = 0; boneIdx < boneCount; boneIdx++)
                    {

                        var rawBone = pose->Skeleton->Bones[boneIdx];
                        var boneName = rawBone.Name.String!;
                        var parentIndex = pose->Skeleton->ParentIndices[boneIdx];

                        var bone = newPartial.GetOrCreateBone(boneIdx);
                        bone.Name = boneName;

                        if(known.Add(bone))
                            Bones.Add(bone);

                        if(parentIndex < 0)
                        {
                            if(partialIdx == 0)
                            {
                                RootPartial = newPartial;
                                RootBone = bone;
                                bone.IsSkeletonRoot = true;
                            }

                            bone.IsPartialRoot = true;
                            newPartial.RootBones.Add(bone);
                        }
                        else
                        {
                            var parentBone = newPartial.GetOrCreateBone(parentIndex);
                            bone.Parent = parentBone;
                            if(parentBone.Children.Contains(bone) == false)
                                parentBone.Children.Add(bone);
                        }
                    }
                }

            }

            if(partialIdx != 0)
            {
                if(newPartial.RootBones.Count == 1)
                {
                    // Single-root partials are mapped by connected bone indices
                    var parentBone = Partials[0].GetOrCreateBone(partial->ConnectedParentBoneIndex);
                    var bone = newPartial.GetOrCreateBone(partial->ConnectedBoneIndex);

                    bone.Parent = parentBone;
                    if(!parentBone.Children.Contains(bone))
                        parentBone.Children.Add(bone);
                }
                else
                {
                    // Multi-root partials are mapped through their names
                    foreach(Bone bone in newPartial.RootBones)
                    {
                        var parentBone = Partials[0].GetBone(bone.Name);
                        if(parentBone != null)
                        {
                            bone.Parent = parentBone;
                            if(!parentBone.Children.Contains(bone))
                                parentBone.Children.Add(bone);
                        }
                    }
                }
            }
        }

        // chashe bone arrays for faster access later
        foreach(var partial in Partials)
        {
            partial.SealToBoneArray();
        }

        IsValid = true;
    }

    public unsafe static Skeleton? Create(GameSkeleton* gameSkeleton)
    {
        if(gameSkeleton == null)
            return null;

        return new Skeleton(gameSkeleton);
    }

    public unsafe static Skeleton? Create(BrioCharacterBase* charaBase)
    {
        if(charaBase == null)
            return null;

        if(charaBase->CharacterBase.Skeleton == null)
            return null;

        return new Skeleton(charaBase->CharacterBase.Skeleton);
    }

    /// <param name="bodyOnly">Just the first part: all that the other parts (face, hair...) hang on.</param>
    public unsafe void UpdateCachedTransforms(CacheTypes cacheTypes = CacheTypes.All, bool bodyOnly = false)
    {
        if(cacheTypes == CacheTypes.None || !IsValid) // (taken away by the game: that memory isn't ours to read)
            return;

        bool raw = (cacheTypes & CacheTypes.LastRawTransform) != 0, last = (cacheTypes & CacheTypes.LastTransform) != 0;
        int parts = bodyOnly ? Math.Min(1, Partials.Count) : Partials.Count;
        for(int i = 0; i < parts; i++)
        {
            var partial = Partials[i];

            var boneArray = partial.BoneArray;
            if(boneArray.Length == 0)
                continue;

            hkaPose* pose = (hkaPose*)partial.Poses[0];
            if(pose == null || pose->Skeleton == null || pose->Skeleton->Bones.Data == null)
                continue;

            // When the game says everything is worked out already, it can be read straight from its list.
            var ready = pose->ModelInSync != 0 && pose->ModelPose.Data != null && pose->ModelPose.Length >= boneArray.Length ? pose->ModelPose.Data : null;

            for(int boneIdx = 0; boneIdx < boneArray.Length; boneIdx++)
            {
                var bone = boneArray[boneIdx];
                if(bone == null) continue;

                Transform pos = ready != null ? ready + boneIdx : pose->AccessBoneModelSpace(boneIdx, PropagateOrNot.DontPropagate);

                if(raw)
                    bone.LastRawTransform = pos;

                if(last)
                    bone.LastTransform = pos;
            }
        }
    }

    // Only these have something on them: no need to go past every bone every frame.
    private readonly List<Bone> _withAttachments = [];

    public void Attach(Skeleton other, Bone to)
    {
        other.AttachedTo = to;
        to.Attachments.Add(other);
        _withAttachments.Add(to);
    }

    public void ClearAttachments()
    {
        AttachedTo = null;
        foreach(var bone in _withAttachments)
            bone.Attachments.Clear();
        _withAttachments.Clear();
    }

    public Bone? GetFirstVisibleBone(string name)
    {
        foreach(var partial in Partials)
        {
            var bone = partial.GetBone(name);
            if(bone != null && !bone.IsHidden)
                return bone;
        }
        return null;
    }

    public void Dispose()
    {
        IsValid = false;
    }
}

[Flags]
public enum CacheTypes
{
    None = 0,
    LastTransform = 1 << 0,
    LastRawTransform = 1 << 1,
    All = LastTransform | LastRawTransform,
}

public enum SkeletonType
{
    Character,
    MainHandWeapon,
    OffHandWeapon,
    Prop,
    Ornament
}

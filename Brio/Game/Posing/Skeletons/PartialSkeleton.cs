using FFXIVClientStructs.Havok.Animation.Rig;
using System.Collections.Generic;
using System.Linq;

namespace Brio.Game.Posing.Skeletons;



public unsafe class PartialSkeleton(Skeleton skeleton, int id)
{
    public int Id { get; } = id;

    public Skeleton Skeleton { get; } = skeleton;

    public List<nint> Poses { get; set; } = [];

    private readonly Dictionary<int, Bone> _bones = [];

    public List<Bone> RootBones { get; set; } = [];

    public Dictionary<int, Bone> Bones => _bones;

    public Bone?[] BoneArray { get; private set; } = [];

    /// <summary>The bones that hang this part onto the rest of the body.</summary>
    public Bone[] ConnectedRoots { get; private set; } = [];

    public Bone GetOrCreateBone(int index)
    {
        if(_bones.TryGetValue(index, out var bone))
            return bone;

        return _bones[index] = new Bone(index, Skeleton, this);
    }

    public Bone? GetBone(int index)
    {
        if(_bones.TryGetValue(index, out var bone))
            return bone;

        return null;
    }

    // Looked up by name all the time: comparing the name of every bone each time was slow.
    private Dictionary<string, Bone>? _byName;

    public Bone? GetBone(string name)
    {
        if(_byName is not null)
            return _byName.GetValueOrDefault(name);

        foreach(var bone in _bones.Values)
        {
            if(bone.Name == name)
                return bone;
        }

        return null;
    }

    public hkaPose* GetBestPose()
    {
        return Poses.Count > 0 ? (hkaPose*)Poses[0] : null;
    }

    internal void SealToBoneArray()
    {
        var byName = new Dictionary<string, Bone>(_bones.Count, System.StringComparer.Ordinal);
        foreach(var bone in _bones.Values)
            if(bone.Name is not null)
                byName.TryAdd(bone.Name, bone); // two with the same name: the first one, like before
        _byName = byName;

        if(Poses.Count == 0)
            return;

        var pose = (hkaPose*)Poses[0];
        if(pose == null || pose->Skeleton == null)
            return;

        var count = pose->Skeleton->Bones.Length;
        if(count == 0)
            return;

        var arr = new Bone?[count];
        foreach(var (idx, bone) in _bones)
        {
            if((uint)idx < (uint)count)
            {
                arr[idx] = bone;
            }
        }

        BoneArray = arr;
        ConnectedRoots = [.. arr.Where(b => b is not null && b.IsPartialRoot && !b.IsSkeletonRoot).Select(b => b!)];
    }
}


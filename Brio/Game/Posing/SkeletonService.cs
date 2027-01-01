using Brio.Capabilities.Posing;
using Brio.Core;
using Brio.Entities;
using Brio.Game.Actor.Extensions;
using Brio.Game.Actor.Interop;
using Brio.Game.Core;
using Brio.Game.GPose;
using Brio.Game.Posing.Skeletons;
using Dalamud.Game;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Math.Quaternion;
using FFXIVClientStructs.Havok.Common.Base.Math.Vector;
using System;
using System.Collections.Generic;
using System.Linq;
using static FFXIVClientStructs.Havok.Animation.Rig.hkaPose;
using GameSkeleton = FFXIVClientStructs.FFXIV.Client.Graphics.Render.Skeleton;

namespace Brio.Game.Posing;

public unsafe partial class SkeletonService : IDisposable
{
    public delegate void SkeletonUpdateEvent();
    public event SkeletonUpdateEvent? SkeletonUpdateStart;
    public event SkeletonUpdateEvent? SkeletonUpdateEnd;

    private delegate nint UpdateBonePhysicsDelegate(nint a1);
    private readonly Hook<UpdateBonePhysicsDelegate> _updateBonePhysicsHook = null!;

    private delegate void FinalizeSkeletonsDelegate(nint a1);
    private readonly Hook<FinalizeSkeletonsDelegate> _finalizeSkeletonsHook = null!;

    private readonly EntityManager _entityManager;
    private readonly ObjectMonitorService _monitorService;
    private readonly GPoseService _gPoseService;
    private readonly IKService _ikService;
    private readonly IFramework _framework;

    private readonly List<Skeleton> _skeletons = [];
    private readonly Dictionary<Skeleton, SkeletonPosingCapability> _skeletonToPosingCapability = [];

    private readonly List<Skeleton> _skeletonsToUpdate = [];

    private const int PoseCount = 4;


    public SkeletonService(EntityManager entityManager, ObjectMonitorService monitorService, GPoseService gPoseService, IKService ikService, IObjectTable gameObjects, IFramework framework, ISigScanner scanner, IGameInteropProvider hooking)
    {
        _entityManager = entityManager;
        _monitorService = monitorService;
        _gPoseService = gPoseService;
        _ikService = ikService;
        _framework = framework;

        var updateBonePhysicsAddress = "48 89 5C 24 ?? 48 89 6C 24 ?? 48 89 74 24 ?? 57 41 54 41 56 48 83 EC ?? 48 8B 59 ?? 45 33 E4";
        _updateBonePhysicsHook = hooking.HookFromAddress<UpdateBonePhysicsDelegate>(scanner.ScanText(updateBonePhysicsAddress), UpdateBonePhysicsDetour);
        _updateBonePhysicsHook.Enable();

        var finalizeSkeletonsHook = "40 53 57 41 54 41 55 48 83 EC ?? ?? 48 ?? ?? ?? ?? ?? ?? ?? 4C"; // JMP in Framework.TaskRenderGraphicsRender
        _finalizeSkeletonsHook = hooking.HookFromAddress<FinalizeSkeletonsDelegate>(scanner.ScanText(finalizeSkeletonsHook), FinalizeSkeletonsHook);
        _finalizeSkeletonsHook.Enable();
        HookAfterOthers(scanner, hooking);

        _monitorService.CharacterBaseMaterialsUpdated += OnCharacterBaseMaterialsUpdate;
        _monitorService.CharacterBaseDestroyed += OnCharacterBaseCleanup;

        RefreshSkeletonCache();
    }

    public unsafe void RegisterForFrameUpdate(Skeleton? skeleton, SkeletonPosingCapability posingCapability)
    {
        if(skeleton != null)
            _skeletonToPosingCapability[skeleton] = posingCapability;
    }

    public Skeleton? GetSkeleton(BrioCharacterBase* charaBase)
    {
        if(charaBase == null)
            return null;
        foreach(var skeleton in _skeletons)
            if(skeleton.CharacterBase == charaBase)
                return skeleton;
        return null;
    }

    public Skeleton? GetSkeleton(GameSkeleton* skeleton)
    {
        if(skeleton == null)
            return null;
        foreach(var known in _skeletons)
            if(known.GameSkeleton == skeleton)
                return known;
        return null;
    }

    private void ApplyBrioTransforms(Skeleton skeleton, SkeletonPosingCapability posingCapability)
    {
        var slot = posingCapability.GetSlot(skeleton);
        for(int partialIdx = 0; partialIdx < skeleton.Partials.Count; ++partialIdx)
        {
            var partial = skeleton.Partials[partialIdx];
            var pose = partial.GetBestPose();
            if(pose != null)
            {
                var bones = partial.BoneArray;
                var boneLength = Math.Min(pose->Skeleton->Bones.Length, bones.Length);
                for(int boneIdx = 0; boneIdx < boneLength; ++boneIdx)
                {
                    var bone = bones[boneIdx];

                    if(bone == null)
                        continue;

                    var bonePoseInfo = posingCapability.GetBonePose(bone, slot);

                    // Apply existing stacks
                    var snapshotCount = bonePoseInfo.Stacks.Count;
                    foreach(var info in bonePoseInfo.Stacks)
                    {
                        ApplySnapshot(pose, bone, info);
                    }

                    var modelSpace = pose->AccessBoneModelSpace(boneIdx, PropagateOrNot.DontPropagate);
                    bone.LastTransform = modelSpace;
                    bone.LastRawTransform = modelSpace;

                    // Transitive actions
                    posingCapability.ExecuteTransitiveActions(bone, bonePoseInfo);


                    // Apply new stacks
                    for(int i = snapshotCount; i < bonePoseInfo.Stacks.Count; i++)
                    {
                        var info = bonePoseInfo.Stacks[i];
                        ApplySnapshot(pose, bone, info);
                    }
                }
            }
        }
    }

    private void ReparentPartials(Skeleton skeleton)
    {
        for(int partialIdx = 0; partialIdx < skeleton.Partials.Count; ++partialIdx)
        {
            var partial = skeleton.Partials[partialIdx];
            var pose = partial.GetBestPose();

            if(pose == null)
                continue;

            foreach(var bone in partial.ConnectedRoots)
            {
                var modelSpace = pose->AccessBoneModelSpace(bone.Index, PropagateOrNot.Propagate);
                if(bone.Parent is not null)
                {
                    var parent = bone.Parent.LastTransform;
                    modelSpace->Translation = *(hkVector4f*)(&parent.Position);
                    modelSpace->Rotation = *(hkQuaternionf*)(&parent.Rotation);
                    modelSpace->Scale = *(hkVector4f*)(&parent.Scale);
                }
            }
        }
    }

    private unsafe void ReparentAttachments(Skeleton skeleton)
    {
        var attach = &skeleton.CharacterBase->Attach;

        // Let the game update the attachment positions
        attach->Task.Execute(null);

        // Now we can reparent them
        if(attach->AttachmentCount > 0)
        {
            var attachedPtr = attach->Parent;

            if(attachedPtr != null)
            {
                var attachedBone = attach->Attachments[0].BoneIdx;

                GameSkeleton* attachedSkeleton = attach->Type switch
                {
                    AttachType.CharacterBase => ((BrioCharacterBase*)attachedPtr)->CharacterBase.Skeleton,
                    AttachType.Skeleton => (GameSkeleton*)attachedPtr,
                    _ => null
                };

                if(attachedSkeleton != null)
                {
                    var parentSkeleton = GetSkeleton(attachedSkeleton);
                    if(parentSkeleton != null && parentSkeleton.Partials.Count > 0)
                    {
                        var parentPartial = parentSkeleton.Partials[0];
                        var parentBone = parentPartial.GetBone(attachedBone);
                        if(parentBone != null)
                        {
                            parentSkeleton.Attach(skeleton, parentBone);
                        }
                    }
                }
            }
        }
    }

    /// <summary>
    /// BillyBrio: runs every GPose frame AFTER the game has updated its characters (and right
    /// before drawing). Things the game switches back on during its update (like weapons of
    /// hidden people) can be switched off again here so it sticks for this frame.
    /// </summary>
    public static event Action? LateFrame;

    private void BeginSkeletonUpdate()
    {
        // This is a very hot path, be careful how much you do here.
        // All the main skeleton stuff like positions, IK and physics is done at this point.

        if(!_gPoseService.IsGPosing)
            return;

        using var speed = SpeedMeter.Measure(SpeedMeter.Part.Posing);

        foreach(Action one in Delegate.EnumerateInvocationList(LateFrame))
            try { one(); }
            catch(Exception ex) { HookGuard.Caught(ex, "the last step before drawing"); }

        _skeletonsToUpdate.Clear();

        BeginPosingInterval();

        foreach(var skeleton in _skeletons)
        {
            if(skeleton.IsValid is false)
                continue;

            if(skeleton.CharacterBase is null)
                continue;

            if(_skeletonToPosingCapability.ContainsKey(skeleton) is false)
                continue;

            _skeletonsToUpdate.Add(skeleton);

        }

        foreach(var skeleton in _skeletonsToUpdate)
        {
            skeleton.ClearAttachments();
        }

        foreach(var skeleton in _skeletonsToUpdate)
        {
            // One character that can't be posed this frame shouldn't stop everyone after them.
            try
            {
                UpdateSkeleton(skeleton, _skeletonToPosingCapability[skeleton]);
            }
            catch(Exception ex)
            {
                LogProblem(ex, "posing a character");
            }
        }

        foreach(var skeleton in _skeletonsToUpdate)
        {
            try
            {
                ReparentAttachments(skeleton);
            }
            catch(Exception ex)
            {
                LogProblem(ex, "attaching a weapon or prop");
            }
        }

        PutBefore();
    }

    private long _lastProblem = -10000;

    private void LogProblem(Exception ex, string what)
    {
        if(Environment.TickCount64 - _lastProblem < 10000)
            return; // it would be every frame
        _lastProblem = Environment.TickCount64;
        Brio.Log.Error(ex, $"Something went wrong while {what}.");
    }

    private void UpdateSkeleton(Skeleton skeleton, SkeletonPosingCapability posing)
    {
        // Someone else moves them after us: this time only for the menus, it goes on for real later (see AfterOthers).
        // Only for bones you moved yourself: facing the camera, the sliders and breathing go on right here, like they always did.
        bool last = (GoesLast(skeleton) && HasEdits(posing)) || HoldsFace(skeleton, posing);
        if(last)
            SaveBefore(skeleton);

        // Nobody's bones were touched? Then there's nothing to put on them: reading where they are is enough.
        if(posing.HasTransitiveActions || posing.PoseInfo.HasAnyStacks)
        {
            MovingFace.Before(skeleton, posing);
            ApplyBrioTransforms(skeleton, posing);
        }
        skeleton.UpdateCachedTransforms(bodyOnly: true); // the face, hair and so on hang on these
        ReparentPartials(skeleton);

        // Most characters use neither Face camera nor the expression sliders: one read of the pose is all they need.
        if(last || !HasExtras(skeleton, posing))
        {
            skeleton.UpdateCachedTransforms();
            return;
        }

        // BillyBrio: "raw" = the pose with only your bone edits. Saving the pose and the
        // clean-up after every gizmo edit read it back in as edits, so the expression sliders,
        // the mixer and Face camera must not be in it (they'd get added again on top, more
        // every time you touch a bone).
        skeleton.UpdateCachedTransforms(CacheTypes.LastRawTransform);
        ApplyExtras(skeleton, posing);
        skeleton.UpdateCachedTransforms(CacheTypes.LastTransform);
    }

    private void ApplyExtras(Skeleton skeleton, SkeletonPosingCapability posing)
    {
        FaceCameraAim.ApplyBody(skeleton);   // "Face this camera": waist, chest, head
        Alive.ApplyBreath(skeleton, posing);
        skeleton.UpdateCachedTransforms(CacheTypes.LastTransform, bodyOnly: true);
        ReparentPartials(skeleton);          // the face follows the turned head
        MovingFace.Apply(skeleton, posing);
        ExpressionSliders.Apply(skeleton, posing); // Ktisis-style expression sliders
        FaceCameraAim.ApplyEyes(skeleton);   // "Face this camera": eyes (face skeleton)
    }

    private void FinalizeSkeletonUpdate()
    {
        if(!_gPoseService.IsGPosing)
            return;

        using var speed = SpeedMeter.Measure(SpeedMeter.Part.Posing);

        foreach(var skeleton in _skeletonsToUpdate)
        {
            // We take one final view now the engine is done touching skeletons.
            // Notably, the tail size and breast size are updated during the render rather than the physics update (or before).
            // It's too late to manipulate what ends up in the game scene at this point.
            skeleton.UpdateCachedTransforms(CacheTypes.LastTransform);
        }

        EndPosingInverval();
    }

    private void ApplySnapshot(hkaPose* pose, Bone bone, BonePoseTransformInfo info)
    {
        Transform temp = default;

        var boneId = bone.Index;

        var prop = info.PropagateComponents.HasFlag(TransformComponents.Position);
        var modelSpace = pose->AccessBoneModelSpace(boneId, prop ? PropagateOrNot.Propagate : PropagateOrNot.DontPropagate);

        // Position
        temp = modelSpace;
        temp.Position += info.Transform.Position;
        if(info.IKInfo.Enabled)
        {
            _ikService.SolveIK(pose, info.IKInfo, bone, temp.Position);

            if(!info.IKInfo.EnforceConstraints)
            {
                modelSpace = pose->AccessBoneModelSpace(boneId, prop ? PropagateOrNot.Propagate : PropagateOrNot.DontPropagate);
                modelSpace->Translation = *(hkVector4f*)(&temp.Position);
            }
        }
        else
        {
            modelSpace->Translation = *(hkVector4f*)(&temp.Position);
        }

        // Rotation
        prop = info.PropagateComponents.HasFlag(TransformComponents.Rotation);
        modelSpace = pose->AccessBoneModelSpace(boneId, prop ? PropagateOrNot.Propagate : PropagateOrNot.DontPropagate);
        temp = modelSpace;
        temp.Rotation *= info.Transform.Rotation;
        modelSpace->Rotation = *(hkQuaternionf*)(&temp.Rotation);

        // Scale
        prop = info.PropagateComponents.HasFlag(TransformComponents.Scale);
        modelSpace = pose->AccessBoneModelSpace(boneId, prop ? PropagateOrNot.Propagate : PropagateOrNot.DontPropagate);
        temp = modelSpace;
        temp.Scale += info.Transform.Scale;
        modelSpace->Scale = *(hkVector4f*)(&temp.Scale);
    }

    public void RefreshSkeletonCache()
    {
        Brio.Log.Debug("Refreshing skeleton cache...");
        _skeletonToPosingCapability.Clear();
        _skeletons.Clear();
        foreach(var actor in _monitorService.ObjectTable)
        {
            if(actor is ICharacter chara)
            {
                var bases = chara.GetCharacterBases();
                foreach(var charaBase in bases)
                {
                    CacheSkeleton(charaBase.CharacterBase);
                    Brio.Log.Debug($"Skeleton cached {(global::Brio.Services.ProblemReport.Who(actor.Name.ToString()))}");
                }
            }
        }
        Brio.Log.Debug("Skeleton cache refreshed.");
    }

    private void ClearSkeleton(Skeleton skeleton)
    {
        _skeletons.Remove(skeleton);
        _skeletonToPosingCapability.Remove(skeleton);
        _together.Remove(skeleton);
        skeleton.Dispose();
    }

    private void ClearSkeleton(BrioCharacterBase* charaBase)
    {

        var temp = _skeletons.FirstOrDefault(x => x!.CharacterBase == charaBase, null);
        if(temp != null)
            ClearSkeleton(temp);
    }

    private void ClearSkeleton(GameSkeleton* skeleton)
    {

        var temp = _skeletons.FirstOrDefault(x => x!.GameSkeleton == skeleton, null);
        if(temp != null)
            ClearSkeleton(temp);
    }

    private void CacheSkeleton(GameSkeleton* skeleton)
    {
        ClearSkeleton(skeleton);
        var skele = Skeleton.Create(skeleton);
        if(skele != null)
        {
            _skeletons.Add(skele);
        }
    }

    private void CacheSkeleton(BrioCharacterBase* charaBase)
    {
        ClearSkeleton(charaBase);
        CacheSkeleton(charaBase->CharacterBase.Skeleton);
    }

    // One character that trips here doesn't keep everyone after them from being posed.
    private static void Each(SkeletonUpdateEvent? all, string doing)
    {
        if(all is null)
            return;
        foreach(SkeletonUpdateEvent one in Delegate.EnumerateInvocationList(all))
            try { one(); }
            catch(Exception ex) { HookGuard.Caught(ex, doing); }
    }

    private void BeginPosingInterval()
    {
        Each(SkeletonUpdateStart, "getting a character ready for posing");
    }

    private void EndPosingInverval()
    {
        _skeletonToPosingCapability.Clear();
        Each(SkeletonUpdateEnd, "finishing a pose");
    }

    private void OnCharacterBaseMaterialsUpdate(BrioCharacterBase* charaBase)
    {
        try
        {
            CacheSkeleton(charaBase);
        }
        catch(Exception e)
        {
            Brio.Log.Error(e, "Error during skeleton caching");
        }
    }

    private void OnCharacterBaseCleanup(BrioCharacterBase* charaBase)
    {
        try
        {
            ClearSkeleton(charaBase);
        }
        catch(Exception e)
        {
            Brio.Log.Error(e, "Error during skeleton cleanup");
        }
    }

    private nint UpdateBonePhysicsDetour(nint a1)
    {
        var result = _updateBonePhysicsHook.Original(a1);
        try
        {
            BeginSkeletonUpdate();
        }
        catch(Exception e)
        {
            Brio.Log.Error(e, "Error during skeleton update");
        }
        return result;
    }

    private void FinalizeSkeletonsHook(nint a1)
    {
        _finalizeSkeletonsHook.Original(a1);
        try
        {
            FinalizeSkeletonUpdate();
        }
        catch(Exception e)
        {
            Brio.Log.Error(e, "Error during skeleton finalization");
        }
    }

    public void Dispose()
    {
        _updateBonePhysicsHook.Dispose();
        _finalizeSkeletonsHook.Dispose();
        _afterOthersHook?.Dispose();
        _monitorService.CharacterBaseMaterialsUpdated -= OnCharacterBaseMaterialsUpdate;
        _monitorService.CharacterBaseDestroyed -= OnCharacterBaseCleanup;
    }
}

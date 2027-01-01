using Brio.Capabilities.Actor;
using Brio.Config;
using Brio.Core;
using Brio.Entities;
using Brio.Entities.Actor;
using Brio.Files;
using Brio.Game.Input;
using Brio.Game.Posing;
using Brio.Game.Posing.Skeletons;
using Brio.Resources;
using Brio.Services;
using Brio.UI.Widgets.Posing;
using Brio.UI.Windows.Specialized;
using Dalamud.Plugin.Services;
using OneOf;
using OneOf.Types;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Brio.Capabilities.Posing;

public class PosingCapability : ActorCharacterCapability, IHistoryCompatible
{
    public PosingSelectionType Selected { get; set; } = new None();
    public PosingSelectionType Hover { get; set; } = new None();
    public PosingSelectionType LastHover { get; set; } = new None();

    public List<BonePoseInfoId> SelectedBones { get; set; } = [];
    public bool IsMultiSelecting => SelectedBones.Count > 1;

    public SkeletonPosingCapability SkeletonPosing => Entity.GetCapability<SkeletonPosingCapability>();
    public ModelPosingCapability ModelPosing => Entity.GetCapability<ModelPosingCapability>();

    public PosingService PosingService => _posingService;
    public ConfigurationService ConfigurationService => _configurationService;

    public bool HasOverride(Predicate<BonePoseInfoId>? predicate = null)
    {
        if(Entity.TryGetCapability<SkeletonPosingCapability>(out var skeletonPosing))
            if(skeletonPosing.PoseInfo.IsOverridden(predicate))
                return true;

        if(Entity.TryGetCapability<ModelPosingCapability>(out var modelPosing))
            if(modelPosing.HasOverride)
                return true;

        return false;
    }

    public bool CanResetBone(Bone? bone) => IsMultiSelecting ? SelectedBones.Exists(b => SkeletonPosing.GetBonePose(b).HasStacks)
        : bone is not null ? SkeletonPosing.GetBonePose(bone).HasStacks : ModelPosing.HasOverride;

    public bool CanUndo => _entityManager.CanUndoSelected;
    public bool CanRedo => _entityManager.CanRedoSelected;
    public bool HasIKApplied => SkeletonPosing.PoseInfo.HasIKStacks;

    public bool OverlayOpen
    {
        get => _overlayWindow.IsOpen;
        set
        {
            _overlayWindow.IsOpen = value;
            if(value == false)
                _gameInputService.AllowEscape = true;
        }
    }

    public bool TransformWindowOpen
    {
        get => _overlayTransformWindow.IsOpen;
        set => _overlayTransformWindow.IsOpen = value;
    }

    private readonly PosingOverlayWindow _overlayWindow;
    private readonly PosingService _posingService;
    private readonly ConfigurationService _configurationService;
    private readonly PosingTransformWindow _overlayTransformWindow;
    private readonly IFramework _framework;
    private readonly GameInputService _gameInputService;
    private readonly HistoryService _historyService;
    private readonly EntityManager _entityManager;

    public PosingCapability(
        ActorEntity parent,
        PosingOverlayWindow window,
        HistoryService historyService,
        PosingService posingService,
        EntityManager entityManager,
        ConfigurationService configurationService,
        PosingTransformWindow overlayTransformWindow,
        IFramework framework,
        GameInputService gameInputService)
        : base(parent)
    {
        Widget = new PosingWidget(this);

        _overlayWindow = window;
        _posingService = posingService;
        _configurationService = configurationService;
        _overlayTransformWindow = overlayTransformWindow;
        _entityManager = entityManager;
        _framework = framework;
        _historyService = historyService;
        _gameInputService = gameInputService;
    }

    public override void OnEntitySelected()
    {
        if(_configurationService.Configuration.Posing.AutoSelectTransformOnEntitySelect)
        {
            Selected = PosingSelectionType.ModelTransform;
        }
    }

    public void LoadResourcesPose(string resourcesPath, bool freezeOnLoad = false, bool asBody = false)
    {
        var option = _posingService.SceneImporterOptions;
        TransformComponents? tfc = null;
        if(asBody)
        {
            option = _posingService.BodyOptions;
            tfc = TransformComponents.Rotation;
        }

        ImportPose(JsonSerializer.Deserialize<PoseFile>(ResourceProvider.Instance.GetRawResourceString(resourcesPath)), option, freezeOnLoad: freezeOnLoad, asBody: asBody, transformComponents: tfc);
    }

    public bool ImportPose(string path, PoseImporterOptions? options = null, bool asIPCpose = false)
    {
        try
        {
            if(path.EndsWith(".cmp", StringComparison.OrdinalIgnoreCase))
            {
                ImportPose(ResourceProvider.Instance.GetFileDocument<CMToolPoseFile>(path), options, asIPCpose: asIPCpose);
                return true;
            }

            ImportPose(ResourceProvider.Instance.GetFileDocument<PoseFile>(path), options, asIPCpose: asIPCpose);
            return true;
        }
        catch
        {
            Brio.NotifyError("Invalid pose file.");
            return false;
        }
    }

    public void ImportPose(OneOf<PoseFile, CMToolPoseFile, PoseData> rawPoseFile, PoseImporterOptions? options = null, bool asExpression = false, bool asScene = false, bool asIPCpose = false, bool asBody = false,
        bool freezeOnLoad = false, TransformComponents? transformComponents = null, bool? applyModelTransformOverride = null, bool forceAbsolutePosition = false)
    {
        if(Actor.TryGetCapability<ActionTimelineCapability>(out var actionTimeline))
        {
            Brio.Log.Verbose($"Importing Pose... {asExpression} {asScene} {asIPCpose} {asBody} {freezeOnLoad}");

            actionTimeline.StopSpeedAndResetTimeline(() =>
            {
                ImportPose_Internal(rawPoseFile, options, reset: false, reconcile: false, asExpression: asExpression, asScene: asScene,
                    asIPCpose: asIPCpose, asBody: asBody, asProp: false, transformComponents: transformComponents, applyModelTransformOverride: applyModelTransformOverride,
                    forceAbsolutePosition: forceAbsolutePosition);

            }, !(ConfigurationService.Instance.Configuration.Posing.FreezeActorOnPoseImport || freezeOnLoad));
        }
        else
        {
            Brio.Log.Warning($"Actor did not have ActionTimelineCapability while Importing a Pose... {asExpression} {asScene} {asIPCpose} {asBody} {freezeOnLoad}");
        }
    }

    // TODO change this boolean hell into flags after Scenes are added
    PoseData? tempPose;
    internal void ImportPose_Internal(OneOf<PoseFile, CMToolPoseFile, PoseData> rawPoseFile, PoseImporterOptions? options = null, bool generateSnapshot = true, bool reset = true, bool reconcile = true,
        bool asExpression = false, bool expressionPhase2 = false, bool asScene = false, bool asIPCpose = false, bool asBody = false, bool asProp = false,
        TransformComponents? transformComponents = null, bool? applyModelTransformOverride = null, bool forceAbsolutePosition = false)
    {
        var poseFile = rawPoseFile.Match(
                poseFile => poseFile,
                cmToolPoseFile => cmToolPoseFile.Upgrade(),
                poseData => poseData
            );

        // Some tools write nothing instead of an empty list.
        poseFile.Bones ??= [];
        poseFile.MainHand ??= [];
        poseFile.OffHand ??= [];
        poseFile.Prop ??= [];
        poseFile.Ornament ??= [];
        if(!HasPoseBones(poseFile))
        {
            Brio.NotifyError("Invalid pose file.");
            Brio.Log.Info($"Invalid pose file. {reconcile} {reset} {generateSnapshot} {asExpression} {expressionPhase2} {asScene} {asIPCpose} {asBody}");
            return;
        }

        poseFile.SanitizeBoneNames();

        bool applyModelTransform = false;
        if(asExpression)
        {
            Brio.Log.Debug("Loading as Expression");

            options = _posingService.ExpressionOptions;
            tempPose = GeneratePoseData();
        }
        else if(asBody)
        {
            options = _posingService.BodyOptions;
        }
        else if(asScene)
        {
            options = _posingService.SceneImporterOptions;

            applyModelTransform |= ConfigurationService.Instance.Configuration.Import.ApplyModelTransform;
        }
        else if(asIPCpose)
        {
            options = _posingService.DefaultIPCImporterOptions;
        }
        else
        {
            options ??= _posingService.DefaultImporterOptions;
        }

        if(asScene == false)
        {
            applyModelTransform |= options.ApplyModelTransform;

            if(transformComponents.HasValue)
            {
                // (a copy: these options are shared, and the next import would get this choice too)
                options = new PoseImporterOptions(options.BoneFilter, transformComponents.Value, options.ApplyModelTransform);
            }

            if(applyModelTransformOverride.HasValue)
            {
                applyModelTransform = applyModelTransformOverride.Value;
            }
        }

        if(applyModelTransform && reset)
            ModelPosing.ResetTransform();

        SkeletonPosing.ImportSkeletonPose(poseFile, options, expressionPhase2);

        if(asExpression == false)
            ModelPosing.ImportModelPose(poseFile, options, asScene, applyModelTransform,
                forceAbsolutePosition: forceAbsolutePosition && HasAbsolutePlacement(poseFile));

        if(expressionPhase2)
        {
            var bone = SkeletonPosing.GetBone("j_kao", PoseInfoSlot.Character);
            if(bone != null)
            {
                var poseInfo = SkeletonPosing.PoseInfo.GetPoseInfo(bone);
                if(poseInfo.HasStacks)
                    poseInfo.RemoveLastStack();
            }
        }

        if(generateSnapshot)
            _framework.RunOnTick(() =>
            {
                if(Entity.IsAttached) // (or they were removed in the meantime)
                    Snapshot(reset, reconcile, asExpression: asExpression);
            }, delayTicks: 4);
    }

    internal static bool HasPoseBones(PoseData file)
        => file.Bones.Count > 0 || file.MainHand.Count > 0 || file.OffHand.Count > 0
            || file.Prop.Count > 0 || file.Ornament.Count > 0;

    // Legacy files without placement have the zero-scale identity difference.
    internal static bool HasAbsolutePlacement(PoseData file)
        => file.ModelAbsoluteValues.Position != Vector3.Zero || file.ModelAbsoluteValues.Scale != Vector3.Zero;

    public PoseFile ExportPoseAsFileData()
    {
        var poseData = GeneratePoseData();

        var poseFile = new PoseFile
        {
            Bones = poseData.Bones,
            MainHand = poseData.MainHand,
            OffHand = poseData.OffHand,
            Prop = poseData.Prop,
            Ornament = poseData.Ornament,
            ModelDifference = poseData.ModelDifference,
            ModelAbsoluteValues = poseData.ModelAbsoluteValues,
            Rotation = poseData.Rotation,
            Scale = poseData.Scale,
            Position = poseData.Position
        };

        return poseFile;
    }
    public void SavePoseToPath(string path, PoseMetaData? poseMetaData = null)
    {
        var poseFile = ExportPoseAsFileData();

        if(poseMetaData != null)
        {
            poseFile.ModelId = poseMetaData.ModelId;
            poseFile.RaceSexId = poseMetaData.RaceSexId;
            poseFile.FaceID = poseMetaData.FaceID;
        }

        ResourceProvider.Instance.SaveFileDocument(path, poseFile);
    }

    public object CaptureInitialState() => new PoseStack(new PoseInfo(), ModelPosing.OriginalTransform);

    public void ApplyState(object state)
    {
        var poseStack = (PoseStack)state;
        SkeletonPosing.PoseInfo = poseStack.Info.Clone();
        // Back where they were at the very start: then they haven't been moved, and there's nothing left to reset.
        if(poseStack.ModelTransform.IsApproximatelySame(ModelPosing.OriginalTransform))
            ModelPosing.ResetTransform();
        else
            ModelPosing.Transform = poseStack.ModelTransform;
    }

    void IHistoryCompatible.Snapshot() => Snapshot();

    /// <summary>Remembers how it is right now, so Ctrl+Z goes back to what was before it.</summary>
    public void RememberForUndo()
        => _historyService.Snapshot(Entity.Id, this, new PoseStack(SkeletonPosing.PoseInfo.Clone(), ModelPosing.Transform));

    public void Snapshot(bool reset = true, bool reconcile = true, bool asExpression = false)
    {
        // (Before the undo check: with undo off, an expression still needs its second half.)
        if(asExpression == true)
        {
            ImportPose_Internal(tempPose!, new PoseImporterOptions(new BoneFilter(_posingService), TransformComponents.All, false),
            generateSnapshot: true, expressionPhase2: true);

            return;
        }

        _historyService.Snapshot(Entity.Id, this, new PoseStack(SkeletonPosing.PoseInfo.Clone(), ModelPosing.Transform));

        if(_configurationService.Configuration.Posing.UndoStackSize <= 0)
            return;

        if(SkeletonPosing.PoseInfo.HasIKStacks is false)
            ReconcileHead();

        if(reconcile)
            Reconcile(reset);
    }

    private void ReconcileHead()
    {
        // Holy hell, This took me so long to fix and it stil breaks IK
        var bone = SkeletonPosing.GetBone("j_kao", PoseInfoSlot.Character);
        if(bone != null)
        {
            var face = SkeletonPosing.PoseInfo.GetPoseInfo(bone);

            // Check if j_kao or any of its parent bones are overridden
            bool hasOverriddenParent = false;
            var currentBone = bone.Parent;
            while(currentBone != null)
            {
                var parentPoseInfo = SkeletonPosing.PoseInfo.GetPoseInfo(currentBone);
                if(parentPoseInfo.HasStacks)
                {
                    hasOverriddenParent = true;
                    break;
                }
                currentBone = currentBone.Parent;
            }

            if(face.HasStacks || hasOverriddenParent)
            {
                // Reconcile ONLY j_kao and its descendants to fix gizmo without affecting limbs
                ReconcileChildren(bone, false);
                return;
            }
        }
    }

    public void Redo() => _entityManager.RedoSelected();

    public void Undo() => _entityManager.UndoSelected();

    /// <summary>BillyBrio: resets only the bones; the character stays where you put them.</summary>
    public void ResetPoseOnly(bool generateSnapshot = true, bool reset = true, bool clearHistStack = true)
    {
        SkeletonPosing.ResetPose();

        if(clearHistStack)
            _historyService.ClearRedo(Entity.Id);

        if(generateSnapshot)
            Snapshot(reset);
        else
            RememberForUndo(); // a reset can be undone too
    }

    /// <summary>BillyBrio: resets only the position, rotation and scale; the pose stays.</summary>
    public void ResetPositionOnly(bool generateSnapshot = true, bool reset = true, bool clearHistStack = true)
    {
        ModelPosing.ResetTransform();

        if(clearHistStack)
            _historyService.ClearRedo(Entity.Id);

        if(generateSnapshot)
            Snapshot(reset);
        else
            RememberForUndo(); // a reset can be undone too
    }

    public void Reset(bool generateSnapshot = true, bool reset = true, bool clearHistStack = true)
    {
        SkeletonPosing.ResetPose();
        ModelPosing.ResetTransform();

        if(clearHistStack)
            _historyService.ClearRedo(Entity.Id);

        if(generateSnapshot)
            Snapshot(reset);
    }

    public void ReconcileChildren(Bone bone, bool clearFaceStacks)
    {
        // We create a partial pose so we can properly reconcile,
        // This was designed to work with j_kao and descendant, but it might work with other bones too
        var partialPoseFile = new PoseFile();

        ExportFaceBone(bone);
        if(clearFaceStacks)
            ClearFaceStacks(bone);

        var options = new PoseImporterOptions(new BoneFilter(_posingService), TransformComponents.All, true);
        SkeletonPosing.ImportSkeletonPose(partialPoseFile, options, false);

        void ExportFaceBone(Bone bone)
        {
            partialPoseFile.Bones[bone.Name] = bone.LastRawTransform;
            foreach(var child in bone.Children)
            {
                ExportFaceBone(child);
            }
        }

        void ClearFaceStacks(Bone bone)
        {
            var poseInfo = SkeletonPosing.PoseInfo.GetPoseInfo(bone);
            poseInfo.ClearStacks();
            foreach(var child in bone.Children)
            {
                ClearFaceStacks(child);
            }
        }
    }

    public void ClearStacks(Predicate<BonePoseInfoId>? predicate = null)
    {
        SkeletonPosing.PoseInfo.Clear(predicate);

        var facebone = SkeletonPosing.GetBone("j_kao", PoseInfoSlot.Character);
        if(facebone != null)
        {
            _framework.RunOnTick(() =>
            {
                if(Entity.IsAttached && facebone.Skeleton.IsValid)
                    ReconcileChildren(facebone, true);
            }, delayTicks: 2);
        }
    }

    private void Reconcile(bool reset = true, bool generateSnapshot = true)
    {
        _framework.RunOnTick(() =>
        {
            if(!Entity.IsAttached)
                return;
            var all = new PoseImporterOptions(new BoneFilter(_posingService), TransformComponents.All, true);
            var poseFile = GeneratePoseData();
            // Not a step to undo: the pose looks the same after this. (The empty one in between used to be remembered, and Redo went there.)
            if(reset)
            {
                Reset(generateSnapshot: false, reset: false, clearHistStack: false);
            }
            ImportPose_Internal(poseFile, options: all, generateSnapshot: false);
            if(reset && generateSnapshot)
                Reconcile(reset: false); // once more, now that everything it hangs on is in its place
        }, delayTicks: 2);
    }

    public PoseData GeneratePoseData()
    {
        var poseFile = new PoseData();
        SkeletonPosing.ExportSkeletonPose(poseFile);
        ModelPosing.ExportModelPose(poseFile);
        return poseFile;
    }

    public BonePoseInfoId? IsSelectedBone()
    {
        Bone? realBone = null;
        return Selected.Match<BonePoseInfoId?>(
            bone =>
            {
                realBone = SkeletonPosing.GetBone(bone);
                if(realBone != null && realBone.Skeleton.IsValid)
                    return bone;
                return null;
            },
            _ => null,
            _ => null
        );
    }

    public static void FlipBone(Bone bone, BonePoseInfo poseInfo)
    {
        var newBoneTransform = bone.LastTransform;

        // Convert to Euler (like the Gizmo)
        var boneRotationEuler = bone.LastTransform.Rotation.ToEuler();
        boneRotationEuler.X = 180 - boneRotationEuler.X;
        boneRotationEuler.Y = -boneRotationEuler.Y;
        var newBoneRotation = boneRotationEuler.ToQuaternion();

        newBoneTransform.Rotation = newBoneRotation;

        poseInfo.Apply(newBoneTransform, bone.LastRawTransform, TransformComponents.All, TransformComponents.All, poseInfo.DefaultIK, poseInfo.MirrorMode, true);
    }

    // you can blame the chons for me getting off my ass and making this work
    // ---------- Make it natural ----------

    // How much each bone may turn, in degrees at full strength. No arms, legs or back: hands and feet that touch something stay there.
    private static readonly (string Bone, float Most)[] s_loose =
    [
        ("j_kubi", 2.5f), ("j_kao", 4f),
        .. from finger in (string[])["hito", "naka", "kusu", "ko", "oya"]
           from part in (string[])["a", "b"]
           from side in (string[])["l", "r"]
           select ($"j_{finger}_{part}_{side}", finger == "oya" ? 4f : part == "a" ? 7f : 9f),
    ];
    private static readonly (string Bone, float Most)[] s_shoulders = [("j_sako_l", 4f), ("j_sako_r", 4f)];

    /// <summary>
    /// Tiny turns, different for every bone, so a pose looks less stiff. "had" is what the last call returned:
    /// that's taken out again first, so a slider can go up and down without piling up.
    /// </summary>
    public Dictionary<string, Quaternion> Loosen(float strength, int seed, bool shoulders, Dictionary<string, Quaternion>? had)
    {
        var random = new Random(seed);
        var now = new Dictionary<string, Quaternion>();
        float Some() => (random.NextSingle() + random.NextSingle() - 1f) * strength * (MathF.PI / 180f); // mostly small
        foreach(var (name, most) in s_loose.Concat(s_shoulders))
        {
            var turn = Quaternion.CreateFromYawPitchRoll(Some() * most * 0.35f, Some() * most * 0.5f, Some() * most);
            if(SkeletonPosing.GetBone(name, PoseInfoSlot.Character) is not { Freeze: false } bone || (!shoulders && name.StartsWith("j_sako", StringComparison.Ordinal)))
                turn = Quaternion.Identity;
            else
                now[name] = turn;
            var before = had?.GetValueOrDefault(name, Quaternion.Identity) ?? Quaternion.Identity;
            var change = Quaternion.Normalize(Quaternion.Conjugate(before) * turn);
            if(MathF.Abs(change.W) > 0.9999999f || SkeletonPosing.GetBone(name, PoseInfoSlot.Character) is not { } target)
                continue;
            SkeletonPosing.GetBonePose(target).Apply(new Transform { Position = Vector3.Zero, Rotation = change, Scale = Vector3.Zero }, mirrorMode: PoseMirrorMode.None);
        }
        return now;
    }

    public void MirrorPose()
    {
        // Mirrors the entire pose, Left/right bone pairs (_l/_r) are swapped with mirrored transforms.
        // Center bones are mirrored in place. Weapons are swapped between hands.
        // Should work with all bones. Has some drifting if you use it like 70 times, but, who is going to do that?!?!?!


        var skeleton = SkeletonPosing.CharacterSkeleton;
        if(skeleton == null || skeleton.Bones.Count == 0)
            return;

        var currentPose = GeneratePoseData();
        var mirroredPose = new PoseFile();

        var processedBones = new HashSet<string>(); // We need to track processed bones to avoid double-processing left/right pairs in some instances 

        foreach(var (boneName, transform) in currentPose.Bones)
        {
            if(processedBones.Contains(boneName))
                continue;

            var bone = skeleton.GetFirstVisibleBone(boneName);

            if(bone == null) continue;

            if(bone.Name.Contains("iv_shiri") || bone.Name.Contains("iv_kougan") || bone.Name.Contains("j_ex"))
            {
                continue;
            }

            if(bone.IsPartialRoot && !bone.IsSkeletonRoot)
            {
                mirroredPose.Bones[boneName] = transform;
                continue;
            }

            // Check for left or right bone pair
            string? oppositeBoneName = null;
            if(boneName.EndsWith("_l", StringComparison.Ordinal))
            {
                oppositeBoneName = boneName[..^1] + "r";
                if(skeleton.GetFirstVisibleBone(oppositeBoneName) == null)
                    oppositeBoneName = null;
            }
            else if(boneName.EndsWith("_r", StringComparison.Ordinal))
            {
                oppositeBoneName = boneName[..^1] + "l";
                if(skeleton.GetFirstVisibleBone(oppositeBoneName) == null)
                    oppositeBoneName = null;
            }

            if(oppositeBoneName != null && currentPose.Bones.TryGetValue(oppositeBoneName, out var oppositeTransform))
            {
                // Swap left to right pair with mirrored transforms
                mirroredPose.Bones[boneName] = MirrorBoneTransform(oppositeTransform);
                mirroredPose.Bones[oppositeBoneName] = MirrorBoneTransform(transform);

                processedBones.Add(boneName);
                processedBones.Add(oppositeBoneName);
            }
            else
            {
                // Center bone to mirror in place
                mirroredPose.Bones[boneName] = MirrorBoneTransform(transform);
                processedBones.Add(boneName);
            }
        }

        // Swap and mirror weapon bones between main hand and off hand, maybe we should something with props/ornament too, but I would have to do more clever things
        foreach(var (boneName, boneTransform) in currentPose.MainHand)
        {
            mirroredPose.OffHand[boneName] = MirrorBoneTransform(boneTransform);
        }
        foreach(var (boneName, boneTransform) in currentPose.OffHand)
        {
            mirroredPose.MainHand[boneName] = MirrorBoneTransform(boneTransform);
        }

        //This doesn't really work right, I need to do the same thing as the normal skeleton mirroring above to make this work properly, I can do that later
        //foreach(var (boneName, boneTransform) in currentPose.Ornament)
        //{
        //    mirroredPose.MainHand[boneName] = MirrorBoneTransform(boneTransform);
        //}

        // This one will need something clever
        //foreach(var (boneName, boneTransform) in currentPose.Prop)
        //{
        //    mirroredPose.MainHand[boneName] = MirrorBoneTransform(boneTransform);
        //}


        mirroredPose.ModelDifference = MirrorModelTransform(currentPose.ModelDifference);
        mirroredPose.ModelAbsoluteValues = MirrorModelTransform(currentPose.ModelAbsoluteValues);

        var options = new PoseImporterOptions(new BoneFilter(_posingService), TransformComponents.All, true);
        ImportPose_Internal(mirroredPose, options: options, generateSnapshot: true, reset: true, reconcile: true);
    }

    /// <summary>
    /// BillyBrio: copies one side of the body onto the other, mirrored (arm, hand, fingers, leg,
    /// eye, ear...). The middle of the body and the other side's source stay as they are.
    /// </summary>
    public void CopySide(bool leftToRight)
    {
        var skeleton = SkeletonPosing.CharacterSkeleton;
        if(skeleton == null || skeleton.Bones.Count == 0)
            return;

        var currentPose = GeneratePoseData();
        var newPose = new PoseFile();
        foreach(var (boneName, transform) in currentPose.Bones)
            newPose.Bones[boneName] = transform;

        string from = leftToRight ? "_l" : "_r";
        string to = leftToRight ? "_r" : "_l";
        int copied = 0;
        foreach(var (boneName, transform) in currentPose.Bones)
        {
            if(!boneName.EndsWith(from, StringComparison.Ordinal))
                continue;
            if(boneName.Contains("iv_shiri") || boneName.Contains("iv_kougan") || boneName.Contains("j_ex"))
                continue;
            var target = boneName[..^2] + to;
            if(!currentPose.Bones.ContainsKey(target) || skeleton.GetFirstVisibleBone(target) == null)
                continue;
            newPose.Bones[target] = MirrorBoneTransform(transform);
            copied++;
        }
        if(copied == 0)
            return;

        newPose.MainHand = currentPose.MainHand;
        newPose.OffHand = currentPose.OffHand;
        newPose.ModelDifference = currentPose.ModelDifference;
        newPose.ModelAbsoluteValues = currentPose.ModelAbsoluteValues;

        var options = new PoseImporterOptions(new BoneFilter(_posingService), TransformComponents.All, true);
        ImportPose_Internal(newPose, options: options, generateSnapshot: true, reset: true, reconcile: true);
        Brio.Log.Info($"[Pose] Copied the {(leftToRight ? "left" : "right")} side onto the {(leftToRight ? "right" : "left")} ({copied} bones).");
    }

    private static Transform MirrorBoneTransform(Transform transform)
    {
        // This creates generation loss over multiple uses, as floating point precision errors accumulate.
        var euler = transform.Rotation.ToEuler();
        euler.Y = 180 - euler.Y;
        euler.X = -euler.X;
        var mirroredRotation = euler.ToQuaternion();

        var mirroredPosition = new Vector3(-transform.Position.X, transform.Position.Y, transform.Position.Z);

        return new Transform
        {
            Position = mirroredPosition,
            Rotation = mirroredRotation,
            Scale = transform.Scale
        };
    }

    private static Transform MirrorModelTransform(Transform transform)
    {
        // Mirrors a model transform across the YZ plane.
        // Uses simple rotation mirroring (only negates Y rotation).

        var mirroredPosition = new Vector3(-transform.Position.X, transform.Position.Y, transform.Position.Z);

        var euler = transform.Rotation.ToEuler();
        euler.X = -euler.X;
        var mirroredRotation = euler.ToQuaternion();

        return new Transform
        {
            Position = mirroredPosition,
            Rotation = mirroredRotation,
            Scale = transform.Scale
        };
    }

    public void FlipBone()
    {
        BonePoseInfoId? selectedIsBone = IsSelectedBone();
        // Bone Flip
        if(selectedIsBone.HasValue)
        {
            // Get current bone rotation data
            var bone = SkeletonPosing.GetBone(selectedIsBone.Value);
            if(bone != null)
            {
                var poseInfo = SkeletonPosing.PoseInfo.GetPoseInfo(bone);
                FlipBone(bone, poseInfo);

                // record change for undo
                Snapshot(reset: false);
            }
        }
    }

    // Every bone you have selected, not only the last one you clicked.
    public void ResetSelectedBone()
    {
        if(IsMultiSelecting)
            ResetBones([.. SelectedBones]);
        else if(IsSelectedBone() is { } selected)
            ResetBones([selected]);
        else if(ModelPosing.HasOverride)
            ResetTransform();
    }

    public void ResetBones(IReadOnlyList<BonePoseInfoId> ids)
    {
        bool any = false;
        var onBody = new List<Bone>();
        foreach(var id in ids)
        {
            // (by its id, so a weapon's or prop's bone is found too: those have a list of their own)
            if(SkeletonPosing.GetBone(id) is not { } bone || SkeletonPosing.GetBonePose(id) is not { HasStacks: true } poseInfo)
                continue;
            poseInfo.ClearStacks();
            any = true;
            if(id.Slot == PoseInfoSlot.Character)
                onBody.Add(bone);
        }
        if(!any)
            return;

        if(onBody.Count == 0)
        {
            Snapshot(reset: false, reconcile: false);
            return;
        }
        if(SkeletonPosing.GetBone("j_kao", PoseInfoSlot.Character) is null)
        {
            Snapshot(reset: false);
            return;
        }
        _framework.RunOnTick(() =>
        {
            foreach(var bone in onBody)
                if(bone.Skeleton.IsValid)
                    ReconcileChildren(bone, true);
            // So Ctrl+Z can bring them back.
            _framework.RunOnTick(() =>
            {
                if(Entity.IsAttached)
                    Snapshot(reset: false, reconcile: false);
            }, delayTicks: 2);
        }, delayTicks: 2);
    }

    public void ResetTransform()
    {
        ModelPosing.ResetTransform();
        Snapshot(reset: false);
    }

    public void ClearSelection()
    {
        Selected = PosingSelectionType.None;
        SelectedBones.Clear();
    }

    public void ToggleBoneSelection(BonePoseInfoId boneId)
    {
        var existingBone = SelectedBones.FirstOrDefault(b => b.Equals(boneId));
        if(!existingBone.Equals(default))
        {
            SelectedBones.Remove(existingBone);
            if(SelectedBones.Count == 0)
            {
                Selected = PosingSelectionType.None;
            }
            else if(Selected.Value is BonePoseInfoId selectedBone && selectedBone.Equals(boneId))
            {
                Selected = SelectedBones[0];
            }
        }
        else
        {
            SelectedBones.Add(boneId);
            Selected = boneId;
        }
    }

    public void SetBoneSelection(BonePoseInfoId boneId, bool multiSelect)
    {
        if(multiSelect)
        {
            ToggleBoneSelection(boneId);
        }
        else
        {
            SelectedBones.Clear();
            SelectedBones.Add(boneId);
            Selected = boneId;
        }
    }

    public bool IsBoneSelected(BonePoseInfoId boneId)
    {
        return SelectedBones.Count > 0 && SelectedBones.Contains(boneId);
    }

    public record struct PoseStack(PoseInfo Info, Transform ModelTransform);
}

public enum ExpressionPhase
{
    None, One, Two, Three
}

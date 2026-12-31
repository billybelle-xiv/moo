using Brio.Capabilities.Actor;
using Brio.Core;
using Brio.Capabilities.Posing;
using Brio.Game.Posing;
using Brio.Entities;
using Brio.Entities.Actor;
using Brio.Game.Camera;
using Brio.Game.GPose;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Plugin.Services;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading.Tasks;

namespace Brio.Game.Actor;

/// <summary>
/// The camera's "Face this camera" button: like the game's own Face Camera,
/// the chosen actors turn their head and eyes to where the camera is when you click.
/// </summary>
public class FaceCameraService : IDisposable
{
    private readonly EntityManager _entityManager;
    private readonly VirtualCameraManager _cameraManager;
    private readonly GPoseService _gPoseService;
    private readonly IFramework _framework;

    // Actors unticked in the checklist (everyone else faces the camera).
    private readonly HashSet<ulong> _excluded = [];
    private bool _busy;

    /// <summary>
    /// Keep following the camera (or the other actor) smoothly as it moves, like the game's own
    /// Face Camera. Off: aim once and hold (then the head can be tweaked freely).
    /// </summary>
    public bool Follow
    {
        get => _follow;
        set
        {
            if(_follow == value)
                return;
            _follow = value;
            global::Brio.Game.Posing.FaceCameraAim.SetFollow(value);
        }
    }
    private bool _follow = true;

    /// <summary>Which body parts turn to the camera (eyes and head by default).</summary>
    public FaceCameraParts Parts
    {
        get => _parts;
        set
        {
            if(_parts == value)
                return;
            _parts = value;
            if(value != FaceCameraParts.None)
                FaceCameraAim.SetParts(value);
        }
    }
    private FaceCameraParts _parts = FaceCameraParts.Default;

    /// <summary>How far they turn toward the camera (0..1). Lower = subtler, more natural.</summary>
    public float Strength
    {
        get => _strength;
        set
        {
            if(_strength == value)
                return;
            _strength = value;
            FaceCameraAim.SetStrength(value);
        }
    }
    private float _strength = 0.7f;

    public bool IsPartIncluded(FaceCameraParts part) => Parts.HasFlag(part);

    public void SetPartIncluded(FaceCameraParts part, bool included)
        => Parts = included ? Parts | part : Parts & ~part;

    public static FaceCameraService? Instance { get; private set; }

    public FaceCameraService(EntityManager entityManager, VirtualCameraManager cameraManager, GPoseService gPoseService, IFramework framework)
    {
        Instance = this;
        _entityManager = entityManager;
        _cameraManager = cameraManager;
        _gPoseService = gPoseService;
        _framework = framework;

        _gPoseService.OnGPoseStateChange += OnGPoseStateChange;
    }

    /// <summary>Actors that can use Face Control (player-type characters).</summary>
    public IEnumerable<(ActorEntity Actor, ActorDynamicPoseCapability Face)> GetActors(bool hiddenToo = false)
    {
        foreach(var actor in _entityManager.TryGetAllActors(clearedToo: hiddenToo))
        {
            if(actor.GameObject.ObjectKind != ObjectKind.Pc || (!hiddenToo && IsAway(actor.GameObject)))
                continue;

            if(actor.TryGetCapability<ActorDynamicPoseCapability>(out var face))
                yield return (actor, face);
        }
    }

    // Hidden, or not there to be drawn: the game has nothing to turn on them.
    private static unsafe bool IsAway(Dalamud.Game.ClientState.Objects.Types.IGameObject who)
        => who.Address == 0
            || ((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)who.Address)->DrawObject == null
            || (Brio.TryGetService<OverworldHideService>(out var hidden) && (hidden.IsHiddenIndex(who.ObjectIndex) || hidden.IsCleared(who)));

    public bool IsIncluded(ActorEntity actor) => !_excluded.Contains(actor.GameObject.GameObjectId);

    public void SetIncluded(ActorEntity actor, bool included)
    {
        if(included)
            _excluded.Remove(actor.GameObject.GameObjectId);
        else
            _excluded.Add(actor.GameObject.GameObjectId);
    }

    /// <summary>They're gone. The next one in their spot gets the same id, and starts fresh.</summary>
    public void Forget(ulong id)
    {
        _excluded.Remove(id);
        _neutralized.Remove(id);
    }

    public void SetAllIncluded(bool included)
    {
        foreach(var (actor, _) in GetActors())
            SetIncluded(actor, included);
    }

    /// <summary>Ticked actors look at where <paramref name="camera"/> is right now.</summary>
    public void FaceCamera(VirtualCamera camera)
    {
        if(_busy || !_gPoseService.IsGPosing || Parts == FaceCameraParts.None)
            return;

        if(_cameraManager.TryGetCameraPosition(camera) is Vector3 position)
        {
            FaceAt(position, provider: () => _cameraManager.TryGetCameraPosition(camera));
            return;
        }

        // A normal (orbit) camera you're not looking through has no position of
        // its own, so look through it for a moment to find out where it is.
        _busy = true;
        _ = _framework.RunOnTick(() => FaceInactiveCameraAsync(camera));
    }

    private async Task FaceInactiveCameraAsync(VirtualCamera camera)
    {
        var original = _cameraManager.CurrentCamera;
        try
        {
            _cameraManager.SelectCamera(camera);
            await _framework.DelayTicks(2);

            var position = camera.RealPosition;

            if(original is not null && original != camera)
                _cameraManager.SelectCamera(original);

            FaceAt(position);
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "[Face] Couldn't find where that camera is.");

            if(original is not null && _cameraManager.CurrentCamera != original)
                _cameraManager.SelectCamera(original);
        }
        finally
        {
            _busy = false;
        }
    }

    /// <summary>
    /// Ticked actors look at another actor's head (couple and group shots).
    /// The one being looked at is left as is.
    /// </summary>
    public unsafe void FaceActor(ActorEntity target)
    {
        if(_busy || !_gPoseService.IsGPosing || Parts == FaceCameraParts.None)
            return;
        if(HeadOf(target) is not Vector3 at)
            return;

        // Follows them if they move (their head bobbing in an animation, or you dragging them).
        FaceAt(at, except: target, provider: () => HeadOf(target));
    }

    /// <summary>Roughly where an actor's eyes are: the head bone, a little up.</summary>
    internal static unsafe Vector3? HeadOf(ActorEntity actor)
    {
        if(!actor.TryGetCapability<SkeletonPosingCapability>(out var posing) || posing.CharacterSkeleton is not { IsValid: true } skeleton)
            return null;
        var charaBase = skeleton.CharacterBase;
        if(charaBase == null)
            return null;

        var model = new global::Brio.Core.Transform
        {
            Position = (Vector3)charaBase->CharacterBase.DrawObject.Object.Position,
            Rotation = (Quaternion)charaBase->CharacterBase.DrawObject.Object.Rotation,
            Scale = (Vector3)charaBase->CharacterBase.DrawObject.Object.Scale * charaBase->ScaleFactor,
        }.ToMatrix();

        var head = skeleton.GetFirstVisibleBone("j_kao");
        return head is null
            ? (Vector3)charaBase->CharacterBase.DrawObject.Object.Position + new Vector3(0, 1.6f, 0)
            : Vector3.Transform(head.LastTransform.Position, model) + new Vector3(0, 0.06f, 0);
    }

    private void FaceAt(Vector3 position, ActorEntity? except = null, Func<Vector3?>? provider = null)
    {
        int count = 0;
        foreach(var (actor, face) in GetActors())
        {
            if(!IsIncluded(actor) || actor == except)
                continue;

            if(AimOne(actor, face, position, provider))
                count++;
        }

        Brio.Log.Info($"[Face] {count} actor(s) now face the camera at {position} ({Parts}).");
    }

    /// <summary>
    /// BillyBrio: two actors turn to look at each other's faces (and keep following each
    /// other if Keep following is on). Uses the same parts and strength as Face camera.
    /// </summary>
    public void LookAtEachOther(ActorEntity a, ActorEntity b)
    {
        if(_busy || !_gPoseService.IsGPosing || Parts == FaceCameraParts.None || a == b)
            return;
        ActorDynamicPoseCapability? faceA = null, faceB = null;
        foreach(var (actor, face) in GetActors())
        {
            if(actor == a) faceA = face;
            if(actor == b) faceB = face;
        }
        if(faceA is null || faceB is null || HeadOf(a) is not Vector3 headA || HeadOf(b) is not Vector3 headB)
            return;
        AimOne(a, faceA, headB, () => HeadOf(b));
        AimOne(b, faceB, headA, () => HeadOf(a));
        Brio.Log.Info($"[Face] {(global::Brio.Services.ProblemReport.Who(a.FriendlyName))} and {(global::Brio.Services.ProblemReport.Who(b.FriendlyName))} now look at each other ({Parts}).");
    }

    private bool AimOne(ActorEntity actor, ActorDynamicPoseCapability face, Vector3 position, Func<Vector3?>? provider)
    {
        {
            if(!actor.TryGetCapability<SkeletonPosingCapability>(out var posing) || posing.CharacterSkeleton is not { IsValid: true })
                return false;

            // The game's own look-at keeps turning heads toward the GAME camera, which with a
            // free cam is parked somewhere else (often up and away): that left heads tilted.
            // Keep Brio's look-at in charge, pointed straight ahead, so the game adds no turn
            // of its own; our smooth aim does all of it.
            if(StraightAheadOf(actor) is Vector3 ahead)
            {
                face.FaceCameraAt(ahead, global::Brio.Game.Actor.LookAtTargetType.All);
                if(face.GetData() is { } held)
                    held.StraightAhead = true; // follows the model when it's turned or tilted
                _neutralized.Add(actor.GameObject.GameObjectId);
            }
            else
            {
                face.StopFacingCamera();
            }

            FaceCameraAim.Set(posing.CharacterSkeleton, position, Parts, Strength, follow: Follow && provider is not null, target: provider);
            return true;
        }
    }

    /// <summary>Ticked actors stop facing the camera (Dynamic Face Control off).</summary>
    public void StopFacing()
    {
        var released = new List<(ulong Id, ActorDynamicPoseCapability Face)>();
        foreach(var (actor, face) in GetActors(hiddenToo: true))
        {
            if(IsIncluded(actor) && actor.TryGetCapability<SkeletonPosingCapability>(out var posing) && posing.CharacterSkeleton is not null)
                FaceCameraAim.Clear(posing.CharacterSkeleton);
            if(IsIncluded(actor) && _neutralized.Remove(actor.GameObject.GameObjectId))
                released.Add((actor.GameObject.GameObjectId, face));
        }

        // Once the head has eased back, hand the look-at back to how it was.
        if(released.Count > 0)
        {
            _ = _framework.RunOnTick(() =>
            {
                foreach(var (id, face) in released)
                {
                    if(_neutralized.Contains(id))
                        continue; // facing something again in the meantime
                    try { face.StopFacingCamera(); }
                    catch { }
                }
            }, TimeSpan.FromSeconds(1));
        }
    }

    // Actors whose game look-at we pointed straight ahead (to release when they stop facing).
    private readonly HashSet<ulong> _neutralized = [];

    /// <summary>A spot far straight in front of an actor's face: the game's look-at aimed there adds no turn.</summary>
    private static unsafe Vector3? StraightAheadOf(ActorEntity actor)
    {
        if(HeadOf(actor) is not Vector3 head)
            return null;
        if(!actor.TryGetCapability<SkeletonPosingCapability>(out var posing) || posing.CharacterSkeleton is not { IsValid: true } skeleton || skeleton.CharacterBase == null)
            return null;
        var rotation = (Quaternion)skeleton.CharacterBase->CharacterBase.DrawObject.Object.Rotation;
        var forward = Vector3.Transform(Vector3.UnitZ, rotation);
        forward.Y = 0;
        if(forward.LengthSquared() < 1e-6f)
            return null;
        return head + Vector3.Normalize(forward) * 20f;
    }

    private void OnGPoseStateChange(bool newState)
    {
        if(!newState)
        {
            _excluded.Clear();
            _neutralized.Clear();
            FaceCameraAim.ClearAll();
        }
    }

    public void Dispose()
    {
        _gPoseService.OnGPoseStateChange -= OnGPoseStateChange;
        if(Instance == this)
            Instance = null;
    }
}

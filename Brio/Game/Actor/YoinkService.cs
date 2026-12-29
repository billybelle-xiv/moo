using Brio.Capabilities.Actor;
using Brio.Capabilities.Posing;
using Brio.Config;
using Brio.Entities;
using Brio.Entities.Actor;
using Brio.Entities.Core;
using Brio.Game.Core;
using Brio.Game.GPose;
using Brio.Services;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.System.Memory;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using SnapshotData = Brio.MCDF.API.Data.CharacterData;
using CopyFlags = FFXIVClientStructs.FFXIV.Client.Game.Character.CharacterSetupContainer.CopyFlags;
using CharacterModes = FFXIVClientStructs.FFXIV.Client.Game.Character.CharacterModes;
using HkaControl = FFXIVClientStructs.Havok.Animation.Playback.Control.Default.hkaDefaultAnimationControl;
using NativeCharacter = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;
using NativeGameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
using ObjectType = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType;
using ObjectKind = Dalamud.Game.ClientState.Objects.Enums.ObjectKind;

namespace Brio.Game.Actor;

/// <summary>
/// BillyBrio: "Yoink". Takes someone out of the scene exactly as they are when you click: same
/// spot, same way they're facing, same moment of whatever they're doing.
/// (Nearby Player is the other way: a fresh copy, standing in front of the camera.)
///
/// The game makes the GPose version itself, with the same event it uses for you and your party.
/// How to ask it for one was worked out by Ktisis (GPL-3.0, Ktisis/Scene/Modules/Actors/ActorSpawner.cs).
/// What's BillyBrio's own: remembering the moment of the click, holding it, and hiding the original.
/// </summary>
public unsafe class YoinkService : IDisposable
{
    public static YoinkService? Instance { get; private set; }

    /// <summary>The most people one "everyone nearby" takes.</summary>
    public const int MostAtOnce = 30;

    private readonly IObjectTable _objectTable;
    private readonly IFramework _framework;
    private readonly GPoseService _gPoseService;
    private readonly EntityManager _entityManager;
    private readonly ActorSpawnService _spawnService;
    private readonly ObjectMonitorService _monitorService;
    private readonly OverworldHideService _hideService;
    private readonly ConfigurationService _config;

    // ---------- The game's own "add this character to GPose" event ----------

    [StructLayout(LayoutKind.Explicit, Size = 0x130)]
    private struct GPoseActorEvent
    {
        [FieldOffset(0x00)] public nint* VirtualTable;
        [FieldOffset(0x20)] public ulong EntityId;
        [FieldOffset(0xD0)] public NativeCharacter* Character;
    }

    private const int TableSize = 9;
    private const int FinalizeSlot = 2;

    private readonly delegate* unmanaged<GPoseActorEvent*, NativeCharacter*, FFXIVClientStructs.FFXIV.Common.Math.Vector3*, uint, int, int, uint, byte, nint> _makeEvent;
    private readonly nint* _gameTable;
    private nint* _ourTable;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void FinalizeDelegate(GPoseActorEvent* self, nint a2, nint a3);
    private static FinalizeDelegate? s_finalizeOriginal;
    private static readonly FinalizeDelegate s_finalizeOurs = OnFinalize;

    private static void OnFinalize(GPoseActorEvent* self, nint a2, nint a3)
    {
        // Without this the game mixes the new actor up with the real person.
        if(self->Character != null)
            self->EntityId = 0xE0000000;
        s_finalizeOriginal!(self, a2, a3);
    }

    /// <summary>False when a game update moved things around: both native copy requests are off then.</summary>
    public bool Available => _ourTable != null;

    public YoinkService(ISigScanner scanner, IObjectTable objectTable, IFramework framework, GPoseService gPoseService, EntityManager entityManager,
        ActorSpawnService spawnService, ObjectMonitorService monitorService, OverworldHideService hideService, ConfigurationService config)
    {
        _objectTable = objectTable;
        _framework = framework;
        _gPoseService = gPoseService;
        _entityManager = entityManager;
        _spawnService = spawnService;
        _monitorService = monitorService;
        _hideService = hideService;
        _config = config;

        try
        {
            _gameTable = (nint*)scanner.GetStaticAddressFromSig("48 8D 05 ?? ?? ?? ?? ?? ?? ?? 33 C0 0F 11 42 ?? 0F 11 42 ?? 0F 11 42 ?? 0F 11 42 ?? 0F 11 82 ?? ?? ?? ?? 4C 89 82");
            _makeEvent = (delegate* unmanaged<GPoseActorEvent*, NativeCharacter*, FFXIVClientStructs.FFXIV.Common.Math.Vector3*, uint, int, int, uint, byte, nint>)
                scanner.ScanText("80 61 0C FC 48 8D 05 ?? ?? ?? ?? 4C 8B C9");

            var table = (nint*)Marshal.AllocHGlobal(sizeof(nint) * TableSize);
            for(int i = 0; i < TableSize; i++)
                table[i] = _gameTable[i];
            s_finalizeOriginal = Marshal.GetDelegateForFunctionPointer<FinalizeDelegate>(_gameTable[FinalizeSlot]);
            table[FinalizeSlot] = Marshal.GetFunctionPointerForDelegate(s_finalizeOurs);
            _ourTable = table;
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "[Yoink] The game changed, so Yoink and Nearby Player are unavailable until BillyBrio is updated.");
        }

        _framework.Update += OnUpdate;
        _gPoseService.OnGPoseStateChange += OnGPoseStateChange;
        _monitorService.CharacterDestroyed += OnCharacterDestroyed;
        Instance = this;
    }

    // ---------- Asking for people ----------

    private enum Step { Show, Ask, Arrive, Draw, Settle }

    private sealed class Job
    {
        public required int SourceIndex;
        public required ulong SourceId;
        public required string SourceName;
        public string Name => SourceName.Length > 0 ? SourceName : "Someone";
        public required bool KeepMcdf;
        public readonly TaskCompletionSource<SnapshotData?> Dressed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public (Vector3 Position, float Facing)? Spawn;
        public bool Nearby => Spawn.HasValue;
        public Moment? Moment;
        public Step Step = Step.Show;
        public readonly Stopwatch Clock = Stopwatch.StartNew();
        public int ExpectedIndex = -1;
        public nint[] Before = [];        // who was in each GPose slot when we asked
        public int CopyIndex = -1;
        public nint CopyAddress;
        public int Frames;
        public bool Started;
        public bool MyTurn;
        public double LoadSeconds;

        public void Go(Step next) { Step = next; Clock.Restart(); Frames = 0; }
    }

    // Asked for one after another (each one needs its own free slot), but they load side by side:
    // someone with a lot of mods can take a minute, and nobody should have to wait for that.
    private const int LoadingAtOnce = 3;
    private const double LoadingSlot = 1.5; // after this long, the next person can start too
    private readonly List<Job> _jobs = [];
    private int _arrived, _missed;

    /// <summary>Still asking for people? (Whoever is here but loading doesn't count.)</summary>
    public bool Busy => _jobs.Exists(job => !job.Nearby && job.Step is Step.Show or Step.Ask or Step.Arrive);

    /// <summary>How many requests Stop can still cancel.</summary>
    public int Waiting
    {
        get
        {
            int count = 0;
            foreach(var job in _jobs)
                if(!job.Nearby && job.Step == Step.Show)
                    count++;
            return count;
        }
    }

    /// <summary>Changed your mind: whoever hasn't been asked for yet stays where they are.</summary>
    public void Stop()
    {
        var cancelled = _jobs.FindAll(job => !job.Nearby && job.Step == Step.Show);
        int left = cancelled.Count;
        foreach(var job in cancelled)
        {
            _jobs.Remove(job);
            job.Dressed.TrySetResult(null);
            ReleaseSource(job);
        }
        if(left > 0)
            Brio.NotifyInfo($"Stopped. {left} {(left == 1 ? "person" : "people")} stayed where they are.");
    }

    /// <summary>Someone who can be yoinked: a player or NPC standing around in the world (not you).</summary>
    public bool CanYoink(IGameObject? obj)
    {
        if(obj is not ICharacter || obj.Address == 0 || obj.ObjectIndex > ActorTableHelpers.OverworldEnd)
            return false;
        if(obj.ObjectKind is not (ObjectKind.Pc or ObjectKind.BattleNpc or ObjectKind.EventNpc))
            return false;
        if(_objectTable.LocalPlayer is { } me && (me.Address == obj.Address || me.GameObjectId == obj.GameObjectId))
            return false;
        return ((NativeGameObject*)obj.Address)->IsCharacter();
    }

    /// <summary>Already in the scene (or on their way)?</summary>
    public bool IsYoinked(IGameObject obj)
    {
        foreach(var copy in _copies)
            if(!copy.Nearby && copy.SourceId == obj.GameObjectId)
                return true;
        foreach(var job in _jobs)
            if(!job.Nearby && job.SourceId == obj.GameObjectId)
                return true;
        return false;
    }

    /// <summary>Both native copy modes share appearance state with the source.</summary>
    public bool IsCopy(IGameObject obj)
    {
        foreach(var copy in _copies)
            if(copy.Address == obj.Address && obj.Address != 0)
                return true;
        foreach(var job in _jobs)
            if(job.CopyAddress != 0 && job.CopyAddress == obj.Address)
                return true;
        return false;
    }

    // Use the same GPose event and identity as Yoink so the game and appearance
    // plugins resolve the player's live look. Only the destination is captured.
    public bool SpawnNearby(IPlayerCharacter player)
    {
        if(!Available || !_gPoseService.IsGPosing || !CanYoink(player) || _objectTable.LocalPlayer is not { } local)
            return false;

        var position = local.Position;
        var facing = local.Rotation;
        if(_config.Configuration.Interface.SpawnInFrontOfCamera &&
            !ActorSpawnService.TryInFrontOfCamera(local.Position, out position, out facing))
        {
            Brio.NotifyError("The GPose camera isn't ready. Try again in a moment.");
            return false;
        }

        _jobs.Add(new Job
        {
            SourceIndex = player.ObjectIndex,
            SourceId = player.GameObjectId,
            SourceName = player.Name.TextValue,
            KeepMcdf = true,
            Spawn = (position, facing)
        });
        return true;
    }

    public void Yoink(IGameObject person) => Yoink([person]);

    public void Yoink(IReadOnlyList<IGameObject> people)
    {
        if(!Available || !_gPoseService.IsGPosing)
            return;
        if(!_jobs.Exists(job => !job.Nearby))
            _arrived = _missed = 0;

        foreach(var person in people)
        {
            if(!CanYoink(person) || IsYoinked(person))
                continue;
            _jobs.Add(new Job
            {
                SourceIndex = person.ObjectIndex,
                SourceId = person.GameObjectId,
                SourceName = person.Name.TextValue,
                KeepMcdf = person is IPlayerCharacter, // every player: scene snapshot for reload after they leave
                // Right now, for everyone, even the ones who have to wait their turn.
                Moment = Moment.Read((NativeCharacter*)person.Address),
            });
            // Hidden people get shown while we take them.
            if(_hideService.IsHiddenIndex(person.ObjectIndex))
                _hideService.Exempt(person, 30);
        }
    }

    private void OnUpdate(IFramework framework)
    {
        ForgetGoneCopies();
        if(_jobs.Count == 0)
            return;
        if(!_gPoseService.IsGPosing)
        {
            ClearJobs();
            return;
        }

        Job? next = null;
        int loading = 0;
        foreach(var job in _jobs.ToArray())
        {
            if(job.Step is Step.Draw or Step.Settle)
            {
                if(job.Step == Step.Draw && job.Clock.Elapsed.TotalSeconds < LoadingSlot)
                    loading++;
                TryAdvance(job);
            }
            else
            {
                next ??= job;
            }
        }
        if(next is not null && (next.Step == Step.Arrive || loading < LoadingAtOnce))
            TryAdvance(next);
    }

    private void TryAdvance(Job job)
    {
        try
        {
            Advance(job);
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, $"[Yoink] Couldn't yoink {ProblemReport.Who(job.Name)}.");
            Finish(job, false, $"Couldn't spawn {job.Name}. Try again.");
        }
    }

    private void Advance(Job job)
    {
        switch(job.Step)
        {
            case Step.Show:
            {
                if(FindSource(job) is not { } source)
                {
                    Finish(job, false, $"{job.Name} left before the copy could spawn.");
                    return;
                }
                if(!job.MyTurn)
                {
                    job.MyTurn = true;
                    job.Clock.Restart(); // (it ran while they stood in line)
                }
                // With many people in line, the time they'd be shown could be over before it was their turn.
                if(_hideService.IsHiddenIndex(job.SourceIndex))
                    _hideService.Exempt(source, 10);
                var native = (NativeGameObject*)source.Address;
                bool shown = native->DrawObject != null && native->DrawObject->IsVisible;
                if(!shown && job.Clock.Elapsed.TotalSeconds < 3)
                    return;
                if(!job.Nearby) job.Moment ??= Moment.Read((NativeCharacter*)source.Address);
                job.Go(Step.Ask);
                Ask(job, source);
                return;
            }

            case Step.Arrive:
            {
                if(FindArrival(job) is { } copy)
                {
                    job.CopyIndex = copy.ObjectIndex;
                    job.CopyAddress = copy.Address;
                    // The predicted slot can go to another plugin before the event runs.
                    _spawnService.RememberIndex(job.CopyIndex);
                    if(_entityManager.TryGetEntity(new EntityId(copy), out var entity) && entity is ActorEntity actor)
                        actor.SetSpawnFlags(SpawnFlags.CopyPosition);
                    ((NativeGameObject*)copy.Address)->TargetableStatus |= ObjectTargetableFlags.IsTargetable;
                    if(job.Spawn is { } spawn)
                        Place(copy, spawn.Position, spawn.Facing);
                    if(job.KeepMcdf)
                    {
                        var id = job.SourceId;
                        _reading.AddOrUpdate(id, 1, (_, count) => count + 1);
                        var saving = global::Brio.MCDF.Game.Services.CopySnapshots.Start(
                            FindSource(job) as IPlayerCharacter, copy, job.Name, job.Dressed.Task);
                        _ = saving.ContinueWith(done =>
                        {
                            if(_reading.AddOrUpdate(id, 0, (_, count) => count - 1) == 0)
                                _reading.TryRemove(new(id, 0));
                        }, TaskScheduler.Default);
                    }
                    job.Go(Step.Draw);
                }
                else if(job.Clock.Elapsed.TotalSeconds > 10)
                {
                    Finish(job, false, global::Brio.Game.World.WorldStop.IsOn
                        ? $"{job.Name} can't come over while time is stopped. Let it go on for a second, then try again."
                        : $"{job.Name} didn't come over. Try again.");
                }
                return;
            }

            case Step.Draw:
            {
                if(FindCopy(job) is not { } copy)
                {
                    Finish(job, false, null); // deleted already
                    return;
                }
                var draw = ((NativeGameObject*)copy.Address)->DrawObject;
                bool ready = draw != null && draw->IsVisible && Capability<ActionTimelineCapability>(copy) is not null;
                if(ready && job.Spawn is { } spawn)
                {
                    // The event can reset rotation while the model loads.
                    Place(copy, spawn.Position, spawn.Facing);
                    LetGo.StandUp(copy);
                    Arrived(job, copy);
                }
                else if(ready)
                {
                    job.LoadSeconds = job.Clock.Elapsed.TotalSeconds;
                    job.Go(Step.Settle);
                }
                else if(job.Clock.Elapsed.TotalSeconds > 60)
                {
                    Brio.Log.Info($"[Yoink] {ProblemReport.Who(job.Name)} is still loading after a minute (model: {draw != null}, visible: {draw != null && draw->IsVisible}).");
                    Arrived(job, copy); // they're there, just slow to load: leave them be
                }
                return;
            }

            case Step.Settle:
            {
                if(FindCopy(job) is not { } copy)
                {
                    Finish(job, false, null);
                    return;
                }
                // Let their animation start and blend in before it's held.
                if(++job.Frames < 8 || job.Clock.Elapsed.TotalSeconds < 0.5)
                    return;
                // Walking or a one-time emote doesn't come along by itself. (Checked only now: right after they
                // show up nothing plays yet.) Never for people who are sitting, dancing or riding: that comes with
                // them, and starting it by hand would take them out of their seat.
                if(!job.Started && job.Moment is { BaseAnimation: > 0 } moment
                    && ((NativeCharacter*)copy.Address)->Mode is CharacterModes.None or CharacterModes.Normal
                    && ((NativeCharacter*)copy.Address)->Timeline.TimelineSequencer.TimelineIds[0] != moment.BaseAnimation
                    && Capability<ActionTimelineCapability>(copy) is { } timeline)
                {
                    timeline.ApplyBaseOverride(moment.BaseAnimation, true);
                    job.Started = true;
                    job.Go(Step.Settle);
                    return;
                }
                Settle(job, copy);
                Arrived(job, copy);
                return;
            }
        }
    }

    private static void Place(ICharacter copy, Vector3 position, float facing)
    {
        var actor = (NativeGameObject*)copy.Address;
        actor->DefaultPosition = position;
        actor->DefaultRotation = facing;
        actor->SetPosition(position.X, position.Y, position.Z);
        actor->SetRotation(facing);
    }

    // Keep Yoink's identity and appearance flags. A fresh actor starts idle,
    // without the source's mount, attachments, target or position.
    internal static uint EventFlags(bool nearby)
    {
        const CopyFlags skip = CopyFlags.ClassJob | CopyFlags.LastAnimation;
        const CopyFlags activity = CopyFlags.Mode | CopyFlags.Position | CopyFlags.Mount
            | CopyFlags.Companion | CopyFlags.Ornament | CopyFlags.Target;
        return ~(uint)(nearby ? skip | activity : skip);
    }

    private void Ask(Job job, ICharacter source)
    {
        var manager = ClientObjectManager.Instance();
        int free = manager == null ? -1 : (int)manager->CalculateNextAvailableIndex(false);
        if(free < 0)
        {
            foreach(var pending in _jobs.FindAll(other => other != job && !other.Nearby && other.Step == Step.Show))
                Finish(pending, false, null);
            Finish(job, false, "GPose is full. Remove someone first.");
            return;
        }

        job.ExpectedIndex = free + 200; // that list starts at 200 in the object table
        job.Before = new nint[ActorTableHelpers.GPoseEnd + 1];
        for(int i = ActorTableHelpers.GPoseStart; i <= ActorTableHelpers.GPoseEnd; i++)
            job.Before[i] = _objectTable.GetObjectAddress(i);

        var framework = EventFramework.Instance();
        if(framework == null)
            throw new InvalidOperationException("The game's event framework isn't there.");

        var native = (NativeCharacter*)source.Address;
        // The game frees this when it's done with it.
        var ev = (GPoseActorEvent*)IMemorySpace.GetDefaultSpace()->Malloc((ulong)sizeof(GPoseActorEvent), 8);
        if(ev == null)
            throw new InsufficientMemoryException();
        NativeMemory.Clear(ev, (nuint)sizeof(GPoseActorEvent));
        FFXIVClientStructs.FFXIV.Common.Math.Vector3 destination = job.Spawn.GetValueOrDefault().Position;
        _makeEvent(ev, native, job.Nearby ? &destination : &native->GameObject.Position, 0x40, 30, 0, EventFlags(job.Nearby), 1);
        ev->VirtualTable = _ourTable;
        framework->EventSceneModule.TaskManager.AddGroupPoseTask((EventSceneTaskInterface*)ev);

        Brio.Log.Info($"[Yoink] Asked the game for {ProblemReport.Who(job.Name)}, expecting them at {job.ExpectedIndex}.");
        job.Go(Step.Arrive);
    }

    private ICharacter? FindSource(Job job)
        => _objectTable[job.SourceIndex] is ICharacter c && c.GameObjectId == job.SourceId && c.Address != 0 ? c : null;

    private ICharacter? FindCopy(Job job)
        => _objectTable.GetObjectAddress(job.CopyIndex) == job.CopyAddress && _objectTable[job.CopyIndex] is ICharacter c ? c : null;

    private ICharacter? FindArrival(Job job)
    {
        if(IsNew(job.ExpectedIndex) is { } expected && expected.Name.TextValue == job.SourceName)
            return expected;
        // Not where we thought? Someone new in GPose with their name.
        for(int i = ActorTableHelpers.GPoseStart; i <= ActorTableHelpers.GPoseEnd; i++)
            if(IsNew(i) is { } other && other.ObjectKind is ObjectKind.Pc or ObjectKind.BattleNpc or ObjectKind.EventNpc && other.Name.TextValue == job.SourceName)
                return other;
        return null;

        ICharacter? IsNew(int index)
        {
            if(index < ActorTableHelpers.GPoseStart || index > ActorTableHelpers.GPoseEnd)
                return null;
            var address = _objectTable.GetObjectAddress(index);
            return address != 0 && address != job.Before[index] ? _objectTable[index] as ICharacter : null;
        }
    }

    private T? Capability<T>(IGameObject actor) where T : Capabilities.Core.Capability
        => _entityManager.TryGetEntity(new EntityId(actor), out var entity) && entity is ActorEntity && entity.TryGetCapability<T>(out var capability) ? capability : null;

    /// <summary>Puts them exactly where they were, at the exact moment, and holds it.</summary>
    private void Settle(Job job, ICharacter copy)
    {
        if(job.Moment is not { } moment)
            return;
        var native = (NativeCharacter*)copy.Address;

        // They may have walked on (or be floating, or on heels) since you clicked.
        if(moment.Place is { } place && native->GameObject.DrawObject != null && Capability<ModelPosingCapability>(copy) is { } model)
        {
            var now = model.Transform;
            bool moved = Vector3.Distance(now.Position, place.Position) > 0.01f
                || MathF.Abs(Quaternion.Dot(Quaternion.Normalize(now.Rotation), Quaternion.Normalize(place.Rotation))) < 0.9999f;
            if(moved)
            {
                now.Position = place.Position;
                now.Rotation = place.Rotation;
                model.Transform = now;
            }
        }

        int matched = moment.Apply(native);
        if(_config.Configuration.Interface.YoinkFreezes && Capability<ActionTimelineCapability>(copy) is { } timeline)
            timeline.SetOverallSpeedOverride(0f);
        Brio.Log.Info($"[Yoink] {ProblemReport.Who(job.Name)} is here ({matched} of {moment.Parts.Count} animation parts at the same moment, loaded in {job.LoadSeconds:0.0} s).");
    }

    private void Arrived(Job job, ICharacter copy)
    {
        _copies.Add(new Copy(job.SourceId, job.CopyIndex, job.CopyAddress, job.Nearby));
        Finish(job, true, null);
        if(job.Nearby) _spawnService.NotifySpawned(copy);
    }

    private void ReleaseSource(Job job)
    {
        if(!_jobs.Exists(other => other != job && other.SourceId == job.SourceId))
            _hideService.EndExempt(job.SourceId);
    }

    private void Finish(Job job, bool arrived, string? problem)
    {
        job.Dressed.TrySetResult(null);
        if(!_jobs.Remove(job)) return;
        ReleaseSource(job);
        if(problem is not null)
            Brio.PopToast(problem, "BillyBrio", Dalamud.Interface.ImGuiNotification.NotificationType.Warning);
        if(job.Nearby) return;
        if(arrived)
            _arrived++;
        else
            _missed++;
        if(_arrived + _missed > 1 && !_jobs.Exists(other => !other.Nearby))
            Brio.NotifyInfo(_missed == 0 ? $"Yoinked {_arrived} people." : $"Yoinked {_arrived} people. {_missed} didn't make it.");
    }

    // ---------- The moment ----------

    /// <summary>Where someone was and how far into each animation, when you clicked.</summary>
    private sealed class Moment
    {
        public readonly record struct Part(int Skeleton, int Control, float Duration, float Time);

        public readonly List<Part> Parts = [];
        public ushort BaseAnimation;
        public (Vector3 Position, Quaternion Rotation)? Place;

        /// <summary>Null when they aren't drawn right now (hidden): then there's nothing to read yet.</summary>
        public static Moment? Read(NativeCharacter* person)
        {
            var draw = person->GameObject.DrawObject;
            if(draw == null || draw->Object.GetObjectType() != ObjectType.CharacterBase)
                return null;
            var moment = new Moment
            {
                BaseAnimation = person->Timeline.TimelineSequencer.TimelineIds[0],
                Place = ((Vector3)draw->Object.Position, (Quaternion)draw->Object.Rotation),
            };
            Walk((CharacterBase*)draw, (skeleton, index, control, duration) =>
                moment.Parts.Add(new Part(skeleton, index, duration, ((HkaControl*)control)->hkaAnimationControl.LocalTime)));
            return moment;
        }

        /// <summary>Moves the same animations on the copy to the same time.</summary>
        public int Apply(NativeCharacter* copy)
        {
            var draw = copy->GameObject.DrawObject;
            if(draw == null || draw->Object.GetObjectType() != ObjectType.CharacterBase)
                return 0;
            int matched = 0;
            var remaining = Parts.FindAll(part => float.IsFinite(part.Time));
            var targets = new List<(int Skeleton, int Index, nint Control, float Duration)>();
            Walk((CharacterBase*)draw, (skeleton, index, control, duration) =>
                targets.Add((skeleton, index, control, duration)));
            // Reserve exact slots before matching any displaced tracks by duration.
            for(int pass = 0; pass < 2; pass++)
            {
                for(int i = targets.Count - 1; i >= 0; i--)
                {
                    var target = targets[i];
                    int slot = remaining.FindIndex(part => part.Skeleton == target.Skeleton
                        && (pass != 0 || part.Control == target.Index)
                        && MathF.Abs(part.Duration - target.Duration) <= 0.001f);
                    if(slot < 0) continue;
                    float time = remaining[slot].Time;
                    remaining.RemoveAt(slot);
                    targets.RemoveAt(i);
                    // The game treats the very last instant as finished.
                    ((HkaControl*)target.Control)->hkaAnimationControl.LocalTime =
                        Math.Clamp(time, 0f, MathF.BitDecrement(target.Duration));
                    matched++;
                }
            }
            return matched;
        }

        private delegate void Visit(int skeleton, int index, nint control, float duration);

        private static void Walk(CharacterBase* model, Visit visit)
        {
            var skeleton = model->Skeleton;
            if(skeleton == null || skeleton->PartialSkeletons == null)
                return;
            for(int p = 0; p < skeleton->PartialSkeletonCount; p++)
            {
                var animated = skeleton->PartialSkeletons[p].GetHavokAnimatedSkeleton(0);
                if(animated == null)
                    continue;
                for(int c = 0; c < animated->AnimationControls.Length; c++)
                {
                    var control = animated->AnimationControls[c].Value;
                    if(control == null)
                        continue;
                    var binding = control->hkaAnimationControl.Binding.ptr;
                    if(binding == null || binding->Animation.ptr == null || !float.IsFinite(binding->Animation.ptr->Duration) || binding->Animation.ptr->Duration <= 0f)
                        continue;
                    visit(p, c, (nint)control, binding->Animation.ptr->Duration);
                }
            }
        }
    }

    // ---------- Who's been yoinked (the original is hidden while their yoinked self is here) ----------

    private readonly record struct Copy(ulong SourceId, int Index, nint Address, bool Nearby);
    private readonly List<Copy> _copies = [];

    /// <summary>Should the real person be hidden, because their yoinked self is standing there?</summary>
    public bool HidesOriginal(ulong id)
    {
        if(_copies.Count == 0 || !_config.Configuration.Interface.YoinkHidesOriginal)
            return false;
        foreach(var copy in _copies)
            if(!copy.Nearby && copy.SourceId == id)
                return true;
        return false;
    }

    /// <summary>Same for what belongs to them: mount, minion, wings or parasol. Those come along too.</summary>
    public bool HidesOriginal(IGameObject obj)
        => HidesAnyone && (HidesOriginal(obj.GameObjectId) || ((byte)obj.ObjectKind is 8 or 9 or 15 or 17 && HidesOriginal((ulong)obj.OwnerId)));

    // Their look is being read for an MCDF: hidden, but their model has to stay loaded.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, int> _reading = new();
    public bool NeedsModel(ulong id) => _reading.ContainsKey(id);

    public bool HidesAnyone => _config.Configuration.Interface.YoinkHidesOriginal && _copies.Exists(copy => !copy.Nearby);

    private void ForgetGoneCopies()
    {
        for(int i = _copies.Count - 1; i >= 0; i--)
            if(_objectTable.GetObjectAddress(_copies[i].Index) != _copies[i].Address)
                _copies.RemoveAt(i);
    }

    private void OnCharacterDestroyed(NativeCharacter* chara)
    {
        // (Memory gets reused: the same address can be someone else a moment later.)
        for(int i = _copies.Count - 1; i >= 0; i--)
            if(_copies[i].Address == (nint)chara)
                _copies.RemoveAt(i);
        foreach(var job in _jobs)
            if(job.CopyAddress == (nint)chara)
                job.CopyAddress = -1;
    }

    private void ClearJobs()
    {
        foreach(var job in _jobs)
        {
            _hideService.EndExempt(job.SourceId);
            job.Dressed.TrySetResult(null);
        }
        _jobs.Clear();
    }

    private void OnGPoseStateChange(bool newState)
    {
        ClearJobs();
        _copies.Clear();
    }

    public void Dispose()
    {
        _framework.Update -= OnUpdate;
        _gPoseService.OnGPoseStateChange -= OnGPoseStateChange;
        _monitorService.CharacterDestroyed -= OnCharacterDestroyed;
        ClearJobs();
        _copies.Clear();
        if(Instance == this)
            Instance = null;

        if(_ourTable == null)
            return;
        try
        {
            // Anyone the game is still working on gets its own table back before ours goes away.
            var framework = EventFramework.Instance();
            if(framework != null)
                foreach(var task in framework->EventSceneModule.TaskManager.GroupPoseTasks)
                    if(task.Value != null && *(nint**)task.Value == _ourTable)
                        *(nint**)task.Value = _gameTable;
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "[Yoink] Couldn't tidy up.");
        }
        Marshal.FreeHGlobal((nint)_ourTable);
        _ourTable = null;
    }
}

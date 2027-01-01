using Brio.Config;
using Brio.Entities;
using Brio.Entities.Actor;
using Brio.Game.Actor;
using Brio.Game.Actor.Extensions;
using Brio.Game.Posing;
using Brio.Game.Types;
using Brio.UI.Widgets.Actor;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using static Brio.Game.Actor.ActionTimelineService;
using PoseType = FFXIVClientStructs.FFXIV.Client.Game.Control.EmoteController.PoseType;

namespace Brio.Capabilities.Actor;

public class ActionTimelineCapability : ActorCharacterCapability
{
    private readonly IFramework _framework;

    public unsafe float SpeedMultiplier => SpeedMultiplierOverride ?? Character.Native()->Timeline.OverallSpeed;
    public bool HasSpeedMultiplierOverride => SpeedMultiplierOverride.HasValue;
    public float? SpeedMultiplierOverride { get; private set; }
    public bool IsPaused { get; private set; } = false;

    public bool HasOverride => SlotedBlendAnimation != 0 || SlotedBaseAnimation != 0 || HasBaseOverride || HasSpeedMultiplierOverride || DoBaseInterrupt is false || LipsOverride > 0 || _actionTimelineSlotSpeedOverrides.Count > 0;

    public bool DoBaseInterrupt = true;
    public int SlotedBaseAnimation = 0;
    public int SlotedBlendAnimation = 0;

    public unsafe ushort LipsOverride
    {
        get => Character.Native()->Timeline.LipsOverride;
        set => Character.Native()->Timeline.SetLipsOverrideTimeline(value);
    }

    private readonly Dictionary<ActionTimelineSlots, float> _actionTimelineSlotSpeedOverrides = [];
    private OriginalBaseAnimation? _originalBaseAnimation = null;
    private bool _slotsDirty = false;

    public ActionTimelineCapability(IFramework framework, ActorEntity parent, EntityManager entityManager, PhysicsService physicsService, ConfigurationService configService) : base(parent)
    {
        _framework = framework;

        Widget = new ActionTimelineWidget(this, entityManager, physicsService, configService);
    }

    public void SetOverallSpeedOverride(float speed)
    {
        SetOwnSpeed(speed);
        if(speed == 0f)
            PauseRide();
        else
            ReleaseRide();
    }

    private unsafe void SetOwnSpeed(float speed)
    {
        SpeedMultiplierOverride = speed;
        Character.Native()->Timeline.OverallSpeed = speed;

        // BillyBrio: speed 0 = paused. Hold every animation exactly where it is, every frame
        // (the game doesn't always respect speed 0 on its own: it kept playing, or snapped
        // the scrubber back at the end of the animation).
        if(speed == 0f)
            HoldAnimations();
        else
            ReleaseAnimations();
    }

    public void ResetOverallSpeedOverride()
    {
        SpeedMultiplierOverride = null;
        ReleaseAnimations();
        ReleaseRide();
    }

    // ---------- BillyBrio: the mount (or minion) pauses with its owner ----------

    // What we paused along with this actor, and the speed it had. Unpause it by yourself and it's left alone.
    private readonly Dictionary<Entities.Core.Entity, float?> _pausedRide = [];

    private void PauseRide()
    {
        foreach(var child in Entity.Children)
        {
            if(_pausedRide.ContainsKey(child) || child is not ActorEntity || !child.TryGetCapability<ActionTimelineCapability>(out var ride))
                continue;
            _pausedRide[child] = ride.SpeedMultiplierOverride;
            if(ride.SpeedMultiplierOverride != 0f)
                ride.SetOverallSpeedOverride(0f);
        }
    }

    private void ReleaseRide()
    {
        if(_pausedRide.Count == 0)
            return;
        var paused = new List<KeyValuePair<Entities.Core.Entity, float?>>(_pausedRide);
        _pausedRide.Clear();
        foreach(var (child, before) in paused)
        {
            if(before == 0f || !child.IsAttached || !child.TryGetCapability<ActionTimelineCapability>(out var ride) || ride.SpeedMultiplierOverride != 0f)
                continue;
            if(before.HasValue)
                ride.SetOverallSpeedOverride(before.Value);
            else
                ride.ResetOverallSpeedOverride();
        }
    }

    // ---------- BillyBrio: real pause ----------

    // Animation control -> (time to hold it at, its speed before the pause, what it plays).
    private readonly Dictionary<nint, (float Time, float Speed, nint Animation)> _held = [];
    private bool _holding;
    private bool _holdHooked;

    public bool IsHoldingAnimations => _holding;

    private readonly List<nint> _controls = [];

    private static unsafe nint AnimationOf(FFXIVClientStructs.Havok.Animation.Playback.Control.Default.hkaDefaultAnimationControl* control)
        => control->hkaAnimationControl.Binding.ptr != null ? (nint)control->hkaAnimationControl.Binding.ptr->Animation.ptr : 0;

    private unsafe List<nint> GetAnimationControls()
    {
        var list = _controls;
        list.Clear();
        AddAnimationControls(list, Character.Native()->GameObject.DrawObject);
        // Wings, parasols and other fashion accessories aren't in the list on their own.
        var ornament = Character.Native()->OrnamentData.OrnamentObject;
        if(ornament != null)
            AddAnimationControls(list, ornament->Character.GameObject.DrawObject);
        return list;
    }

    private static unsafe void AddAnimationControls(List<nint> list, DrawObject* drawObj)
    {
        if(drawObj == null || drawObj->Object.GetObjectType() != ObjectType.CharacterBase)
            return;
        var charaBase = (CharacterBase*)drawObj;
        if(charaBase->Skeleton == null)
            return;
        var skeleton = charaBase->Skeleton;
        for(int p = 0; p < skeleton->PartialSkeletonCount; ++p)
        {
            var animatedSkele = skeleton->PartialSkeletons[p].GetHavokAnimatedSkeleton(0);
            if(animatedSkele == null)
                continue;
            for(int c = 0; c < animatedSkele->AnimationControls.Length; ++c)
            {
                var control = animatedSkele->AnimationControls[c].Value;
                if(control != null && control->hkaAnimationControl.Binding.ptr != null)
                    list.Add((nint)control);
            }
        }
    }

    /// <summary>
    /// A time the game will still show: at the very last instant (or past it) it treats the
    /// animation as finished and lets go of it for a frame (T-pose flashing). Stay one frame before.
    /// </summary>
    private static unsafe float SafeTime(FFXIVClientStructs.Havok.Animation.Playback.Control.Default.hkaDefaultAnimationControl* control, float time)
    {
        var binding = control->hkaAnimationControl.Binding.ptr;
        if(binding == null || binding->Animation.ptr == null)
            return time;
        float duration = binding->Animation.ptr->Duration;
        if(duration <= 0f)
            return 0f;
        return Math.Clamp(time, 0f, Math.Max(0f, duration - 1f / 30f));
    }

    private unsafe void HoldAnimations()
    {
        // Paused already (Pause all, for one): it stands still now, so the speed to go back to is the one from before.
        var before = new Dictionary<nint, (float Time, float Speed, nint Animation)>(_held);
        _held.Clear();
        foreach(var ptr in GetAnimationControls())
        {
            var control = (FFXIVClientStructs.Havok.Animation.Playback.Control.Default.hkaDefaultAnimationControl*)ptr;
            var animation = AnimationOf(control);
            float speed = control->PlaybackSpeed;
            if(speed == 0f && before.TryGetValue(ptr, out var was) && was.Animation == animation)
                speed = was.Speed;
            _held[ptr] = (SafeTime(control, control->hkaAnimationControl.LocalTime), speed, animation);
        }
        _holding = true;
        if(!_holdHooked)
        {
            _framework.Update += OnHoldUpdate;
            _holdHooked = true;
        }
    }

    private unsafe void ReleaseAnimations()
    {
        if(!_holding && _held.Count == 0)
            return;
        try
        {
            // Give the animations their speed back.
            foreach(var ptr in GetAnimationControls())
            {
                if(_held.TryGetValue(ptr, out var held))
                {
                    var control = (FFXIVClientStructs.Havok.Animation.Playback.Control.Default.hkaDefaultAnimationControl*)ptr;
                    if(control->PlaybackSpeed == 0f && held.Speed != 0f)
                        control->PlaybackSpeed = held.Speed;
                }
            }
        }
        catch(Exception ex)
        {
            Brio.Log.Debug(ex, "[BillyBrio] Couldn't give an animation its speed back.");
        }
        _held.Clear();
        _holding = false;
        if(_holdHooked)
        {
            _framework.Update -= OnHoldUpdate;
            _holdHooked = false;
        }
    }

    /// <summary>
    /// Move the animation to a time while paused (the scrubber). Every part playing the same
    /// animation (body and face) moves with it, and it stays there.
    /// </summary>
    public unsafe void ScrubTo(nint controlPtr, float time, bool sameAnimationToo = true)
    {
        if(!_holding || SpeedMultiplierOverride != 0f)
            SetOverallSpeedOverride(0f);

        var target = (FFXIVClientStructs.Havok.Animation.Playback.Control.Default.hkaDefaultAnimationControl*)controlPtr;
        var anim = target->hkaAnimationControl.Binding.ptr != null ? (nint)target->hkaAnimationControl.Binding.ptr->Animation.ptr : 0;
        foreach(var ptr in GetAnimationControls())
        {
            var control = (FFXIVClientStructs.Havok.Animation.Playback.Control.Default.hkaDefaultAnimationControl*)ptr;
            bool same = ptr == controlPtr;
            if(!same && sameAnimationToo && anim != 0 && control->hkaAnimationControl.Binding.ptr != null)
                same = (nint)control->hkaAnimationControl.Binding.ptr->Animation.ptr == anim;
            if(!same)
                continue;
            float safe = SafeTime(control, time);
            control->hkaAnimationControl.LocalTime = safe;
            float speed = _held.TryGetValue(ptr, out var h) ? h.Speed : control->PlaybackSpeed;
            _held[ptr] = (safe, speed, AnimationOf(control));
        }
    }

    private unsafe void OnHoldUpdate(IFramework framework)
    {
        if(!_holding)
            return;
        try
        {
            if(SpeedMultiplierOverride != 0f)
            {
                ReleaseAnimations();
                return;
            }
            PauseRide(); // a mount that shows up later stops too
            foreach(var ptr in GetAnimationControls())
            {
                var control = (FFXIVClientStructs.Havok.Animation.Playback.Control.Default.hkaDefaultAnimationControl*)ptr;
                if(!_held.TryGetValue(ptr, out var held) || held.Animation != AnimationOf(control))
                {
                    // A part that started playing while paused: freeze it where it is too.
                    held = (SafeTime(control, control->hkaAnimationControl.LocalTime), control->PlaybackSpeed, AnimationOf(control));
                    _held[ptr] = held;
                }
                control->PlaybackSpeed = 0f;
                control->hkaAnimationControl.LocalTime = held.Time;
            }
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "[BillyBrio] Couldn't hold the paused animation; letting it go.");
            _held.Clear();
            _holding = false;
            _framework.Update -= OnHoldUpdate;
            _holdHooked = false;
        }
    }

    public unsafe ActionTimelineUnion GetSlotAction(ActionTimelineSlots slot)
    {
        var timeline = Character.Native()->Timeline.TimelineSequencer.TimelineIds[(int)slot];
        return new ActionTimelineId(timeline);
    }

    public unsafe float GetSlotSpeed(ActionTimelineSlots slot)
    {
        if(_actionTimelineSlotSpeedOverrides.TryGetValue(slot, out float speed))
            return speed;

        return Character.Native()->Timeline.TimelineSequencer.TimelineSpeeds[(int)slot];
    }

    public unsafe void SetSlotSpeedOverride(ActionTimelineSlots slot, float speed)
    {
        _actionTimelineSlotSpeedOverrides[slot] = speed;
        Character.Native()->Timeline.TimelineSequencer.SetSlotSpeed((uint)slot, speed);
        _slotsDirty = true;
    }

    public bool HasSlotSpeedOverride(ActionTimelineSlots slot)
    {
        return _actionTimelineSlotSpeedOverrides.ContainsKey(slot);
    }

    public void ResetSlotSpeedOverride(ActionTimelineSlots slot)
    {
        _actionTimelineSlotSpeedOverrides.Remove(slot);
        _slotsDirty = true;
    }

    public bool CheckAndResetDirtySlots() => _slotsDirty && !(_slotsDirty = false);

    public unsafe void ApplyBaseOverride(ushort actionTimeline, bool interrupt)
    {
        if(_originalBaseAnimation == null)
            _originalBaseAnimation = new(Character.Native()->Mode, Character.Native()->ModeParam, Character.Native()->Timeline.BaseOverride);

        var chara = Character.Native();
        if(Array.IndexOf(s_weapon, actionTimeline) < 0)
            WeaponBack(); // out of the weapon stance, into an emote

        chara->SetMode(CharacterModes.AnimLock, 0);
        chara->Timeline.BaseOverride = actionTimeline;

        if(interrupt)
            BlendTimeline(actionTimeline);
    }

    // Two poses loaded right after each other: the second one would find the character stopped by the
    // first, take that for the normal speed, and leave them frozen.
    private int _resetting;
    private float _speedBefore;

    public async void StopSpeedAndResetTimeline(Action? postStopAction = null, bool resetSpeedAfterAction = false)
    {
        Brio.Log.Verbose($"StopSpeedAndResetTimeline {postStopAction is not null} {resetSpeedAfterAction}");

        if(Gone)
            return;
        if(_resetting++ == 0)
            _speedBefore = SpeedMultiplier;
        var oldSpeed = _speedBefore;

        try
        {
            await StopAndReset(postStopAction, oldSpeed);
        }
        catch(Exception ex)
        {
            // Nobody waits for this one: an error in here would close the whole game.
            Brio.Log.Error(ex, "Couldn't finish resetting the animation.");
        }

        try
        {
            try
            {
                if(resetSpeedAfterAction)
                    await _framework.RunOnTick(() => { }, delayTicks: 2);
            }
            finally
            {
                _resetting--; // or the next pose would count this one forever, and never let them move again
            }
            if(resetSpeedAfterAction && _resetting == 0) // the last one starts them up again
                await _framework.RunOnFrameworkThread(() =>
                {
                    if(!Gone)
                        SetOverallSpeedOverride(oldSpeed);
                });
        }
        catch(Exception ex)
        {
            Brio.Log.Error(ex, "Couldn't set the speed back.");
        }
    }

    private async System.Threading.Tasks.Task StopAndReset(Action? postStopAction, float oldSpeed)
    {
        SetOwnSpeed(0);
        ReleaseAnimations(); // this one restarts the animation itself; don't hold it

        Brio.Log.Verbose($"SetOverallSpeedOverride {oldSpeed} {SpeedMultiplier}");

        await _framework.RunOnTick(() =>
        {
            if(Gone)
                return;
            unsafe
            {
                var drawObj = Character.Native()->GameObject.DrawObject;
                if(drawObj == null)
                    return;

                if(drawObj->Object.GetObjectType() != ObjectType.CharacterBase)
                    return;

                var charaBase = (CharacterBase*)drawObj;
                if(charaBase->Skeleton == null)
                    return;

                var skeleton = charaBase->Skeleton;
                for(int p = 0; p < skeleton->PartialSkeletonCount; ++p)
                {
                    var partial = &skeleton->PartialSkeletons[p];

                    var animatedSkele = partial->GetHavokAnimatedSkeleton(0);
                    if(animatedSkele == null)
                        continue;

                    for(int c = 0; c < animatedSkele->AnimationControls.Length; ++c)
                    {
                        var control = animatedSkele->AnimationControls[c].Value;
                        if(control == null)
                            continue;

                        var binding = control->hkaAnimationControl.Binding;
                        if(binding.ptr == null)
                            continue;

                        var anim = binding.ptr->Animation.ptr;
                        if(anim == null)
                            continue;

                        if(control->PlaybackSpeed == 0)
                        {
                            control->hkaAnimationControl.LocalTime = 0;
                        }
                    }
                }
            }
        }, delayTicks: 4);

        await _framework.RunOnFrameworkThread(() =>
        {
            if(!Gone)
                postStopAction?.Invoke();
        });
    }

    // Loading a pose takes a few frames. Destroy them meanwhile, and their place in memory belongs to nobody, or to someone else.
    private bool _disposed;
    private bool Gone => _disposed || !Character.IsValid();

    public unsafe void ResetBaseOverride()
    {
        if(_originalBaseAnimation == null)
            return;

        var chara = Character.Native();

        chara->Timeline.BaseOverride = _originalBaseAnimation.Value.OriginalTimeline;
        chara->Mode = _originalBaseAnimation.Value.OriginalMode;
        chara->ModeParam = _originalBaseAnimation.Value.OriginalInput;
        WeaponBack();

        _originalBaseAnimation = null;

        BlendTimeline(3);
    }

    public bool HasBaseOverride => _originalBaseAnimation != null;

    // ---------- BillyBrio: idle stances ----------

    // The game only changes a stance you're already in, so each of these is played by itself: that works anywhere.
    private static readonly ushort[] s_weapon = [34, 3128], s_chair = [643, 3132, 3134, 8002, 8004], s_ground = [654, 3136, 3138, 3771], s_sleep = [585, 3142, 3140];

    private bool? _weaponBefore; // was their weapon out before the weapon stance?
    private int _stanceAsked;

    /// <summary>The animations of a stance. None for standing: the game does that one itself.</summary>
    public static ReadOnlySpan<ushort> StanceAnimations(PoseType kind) => kind switch
    {
        PoseType.WeaponDrawn => s_weapon,
        PoseType.Sit => s_chair,
        PoseType.GroundSit => s_ground,
        PoseType.Doze => s_sleep,
        _ => default
    };

    /// <summary>Which stance they're in now, or -1.</summary>
    public unsafe int CurrentStance(PoseType kind)
    {
        var chara = Character.Native();
        if(kind == PoseType.Idle)
            return !HasBaseOverride && chara->EmoteController.CurrentPoseType == kind ? chara->EmoteController.CPoseState : -1;
        return HasBaseOverride ? StanceAnimations(kind).IndexOf(chara->Timeline.BaseOverride) : -1;
    }

    public unsafe void SetStance(PoseType kind, int index)
    {
        int asked = ++_stanceAsked;
        bool freed = LetGo.Free(Character);
        if(SpeedMultiplier == 0f || IsPaused)
            ResetOverallSpeedOverride();

        var animations = StanceAnimations(kind);
        if(index < animations.Length)
        {
            if(kind == PoseType.WeaponDrawn)
            {
                _weaponBefore ??= Character.Native()->Timeline.IsWeaponDrawn;
                Character.Native()->Timeline.IsWeaponDrawn = true;
            }
            SlotedBaseAnimation = animations[index];
            ApplyBaseOverride(animations[index], true);
            return;
        }
        if(kind != PoseType.Idle)
            return;

        bool changed = freed || HasBaseOverride;
        SlotedBaseAnimation = 0;
        ResetBaseOverride();
        var chara = Character.Native();
        // Still sitting, lying or in an emote from before GPose.
        if(freed || chara->Mode is CharacterModes.EmoteLoop or CharacterModes.InPositionLoop or CharacterModes.AnimLock)
        {
            LetGo.StandUp(Character);
            changed = true;
        }
        if(!changed)
        {
            chara->EmoteController.SetPose((int)kind, (byte)index);
            return;
        }
        // They have to be standing first.
        _ = _framework.RunOnTick(() =>
        {
            try
            {
                if(asked == _stanceAsked && Entity.IsAttached && Character.Address != 0 && !HasBaseOverride)
                    Character.Native()->EmoteController.SetPose((int)kind, (byte)index);
            }
            catch(Exception ex)
            {
                Brio.Log.Warning(ex, "[BillyBrio] Couldn't change the idle stance.");
            }
        }, delayTicks: 3);
    }

    private unsafe void WeaponBack()
    {
        if(_weaponBefore is not { } before)
            return;
        _weaponBefore = null;
        Character.Native()->Timeline.IsWeaponDrawn = before;
    }

    public unsafe void BlendTimeline(ushort actionTimeline)
    {
        Character.Native()->Timeline.TimelineSequencer.PlayTimeline(actionTimeline);
    }

    public void Stop()
    {
        if(HasBaseOverride)
        {
            ResetBaseOverride();
            ResetOverallSpeedOverride();
        }
    }

    public void Reset()
    {
        DoBaseInterrupt = true;

        SlotedBaseAnimation = 0;
        SlotedBlendAnimation = 0;
        LipsOverride = 0;
        if(_actionTimelineSlotSpeedOverrides.Count > 0)
        {
            _actionTimelineSlotSpeedOverrides.Clear();
            _slotsDirty = true;
        }

        IsPaused = false;

        ResetBaseOverride();
        ResetOverallSpeedOverride();
    }

    public override void Dispose()
    {
        _disposed = true;
        ReleaseAnimations();
        _pausedRide.Clear();
        SpeedMultiplierOverride = null;
        _actionTimelineSlotSpeedOverrides.Clear();
        ResetBaseOverride();

        base.Dispose();
    }

    public static ActionTimelineCapability? CreateIfEligible(IServiceProvider provider, ActorEntity entity)
    {
        if(entity.GameObject is ICharacter)
            return ActivatorUtilities.CreateInstance<ActionTimelineCapability>(provider, entity);

        return null;
    }

    public record struct OriginalBaseAnimation(CharacterModes OriginalMode, byte OriginalInput, ushort OriginalTimeline);
}

using Brio.Core;
using Brio.Game.Core;
using Brio.Game.VFX.Intertop;
using Brio.Resources;
using Brio.Resources.Extra;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using System;
using System.Numerics;

namespace Brio.Game.WorldObjects.Objects;

public unsafe class StaticVfxObject : WorldObject
{
    private readonly VFXService _vFXService;

    public VfxObject* VFX;
    public DateTime Expires;

    public bool IsLooping = false;
    public bool WantsReload = false;
    public bool ShouldResume = true;
    public bool ShouldStartWithoutSpeed = false;

    public bool Moved = false;

    public bool NeedsRefresh => IsValid && DateTime.Now >= Expires;
    // At 0 it would start over every single frame.
    public int VfxRefreshIntervalSeconds { get; set => field = Math.Clamp(value, 1, 3600); } = 15;

    public override WorldObjectType ObjectType => WorldObjectType.StaticVfx;
    public override string FriendlyName { get; protected set; } = "VFX";

    public override string FriendlyPath
    {
        get
        {
            if(string.IsNullOrEmpty(field))
            {
                var info = GameDataProvider.Instance.PathDatabase.GetPathDataByPath(Path);
                if(info != null)
                    FriendlyName = info.Name;
                return field = System.IO.Path.GetFileNameWithoutExtension(Path);
            }
            else
                return field;
        }
        set;
    }

    public override nint Address => (nint)VFX;

    public VfxResourceInstance* VfxResource => (VfxResourceInstance*)VFX->VfxResourceInstance;

    // (an effect that's still loading has none yet)
    public bool HasResource => IsValid && VfxResource != null;

    public Vector3 Intensity => HasResource ? VfxResource->Intensity : Vector3.Zero;
    // (Not the running effect's own number: the game puts that on 0 when it's over, and then it looked like you had paused it.)
    public float Speed => !IsValid || _paused || HeldAt is not null ? 0f : ((VFXObject*)VFX)->Speed is > 0f and var speed ? speed : 1f;
    private bool _paused;

    public override bool IsVisible
    {
        get => IsValid && ((VFXObject*)VFX)->Alpha > 0f;
        set
        {
            if(!IsValid)
                return;
            if(value)
            {
                // Something else may have switched it off or blacked it out: Show always brings it back.
                VFX->IsVisible = true;
                var color = VFX->Color;
                if(color.X == 0f && color.Y == 0f && color.Z == 0f)
                {
                    color.X = 1f; color.Y = 1f; color.Z = 1f; color.W = 1f;
                    VFX->Color = color;
                }
            }
            ((VFXObject*)VFX)->Alpha = value ? 1f : 0f;
        }
    }

    public StaticVfxObject(string path, VFXService vFXService, Transform transform)
    {
        Path = path;
        _vFXService = vFXService;

        Transform = transform;
        OriginalTransform = Transform;

        Create();
    }

    private void Create()
    {
        // Before it's made: the game may read the file right away.
        _vFXService.AddHandledVFX(Path);
        VFX = VfxObject.Create(Path, string.Empty);
        if(!IsValid)
        {
            _vFXService.RemoveHandledVFX(Path);
            return;
        }

        VFX->SomeFlags &= 0xF7;
        VFX->Update(0f);

        SetTransform(Transform);

        if(IsValid)
        {
            Resume();
            Expires = DateTime.Now + TimeSpan.FromSeconds(VfxRefreshIntervalSeconds);

            IsVisible = true;
        }
    }

    public override void Recreate(string path)
    {
        Destroy();
        Path = path;
        PathMeta = null;
        HeldAt = null;
        _paused = false;
        FriendlyPath = string.Empty;
        VFX = null;
        Create();
        LoopLikeItsFile();
    }

    /// <summary>One that ends starts again when it's over. Something like a fire goes on by itself.</summary>
    public void LoopLikeItsFile()
    {
        int length = Length;
        VfxRefreshIntervalSeconds = Math.Clamp((length + 59) / 60, 2, 31);
        Expires = DateTime.Now.AddSeconds(VfxRefreshIntervalSeconds);
        IsLooping = length != EffectLength.Endless;
    }

    public void Reload()
    {
        _vFXService.AddHandledVFX(Path);
        VFX = VfxObject.Create(Path, string.Empty);
        if(!IsValid)
        {
            _vFXService.RemoveHandledVFX(Path);
            return;
        }

        SetTransform(Transform);
        IsDirty = false;

        VFX->SomeFlags &= 0xF7;
        VFX->Update(0f);

        if(IsValid)
        {
            Resume();
            Expires = DateTime.Now + TimeSpan.FromSeconds(VfxRefreshIntervalSeconds);

            IsVisible = true;
        }
    }

    public void CheckRefresh()
    {
        if(!NeedsRefresh || !IsLooping)
            return;

        if(IsValid)
            Destroy();

        Reload();
    }


    public void Resume()
    {
        if(!IsValid) return;

        if(HeldAt is { } moment)
        {
            Hold(moment);
            return;
        }
        // Paused: starting it again would make it play, for one when you only wanted to move it. It stays at its moment.
        if(_paused && Played >= 1f && !ShouldStartWithoutSpeed)
        {
            Hold(Math.Min((int)Played, EffectLength.Longest));
            return;
        }
        Played = 0f;
        ((VFXObject*)VFX)->StartAt = 0f;
        Start();
    }

    private nint _startedWithTrigger;

    private void Start()
    {
        int trigger = Sense.Trigger;
        _startedWithTrigger = (nint)(HasResource ? VfxResource : null);
        _vFXService.PlayStaticVFX(VFX, trigger);
    }

    /// <summary>What its file says about it.</summary>
    public EffectSense.Sense Sense => EffectSense.Of(Path);

    /// <summary>The game had it open already for someone near you, so it may still hang on a caster and not show.</summary>
    public bool StillBound => HasResource && !_vFXService.IsFree(Path);

    private const int MostWhileMoving = 300; // the game works through every one of these steps again, each time it moves

    /// <summary>It has to start again to show up in its new place. It goes on from where it was, or one that keeps moving would never get past its first moment.</summary>
    private void GoOnMoved()
    {
        if(HeldAt is not null || ShouldStartWithoutSpeed || !HasResource || Speed == 0f || Played < 1f || Played >= Length)
        {
            Resume();
            return;
        }
        FreeRandom();
        _keptRandom = (nint)VfxResource;
        _vFXService.KeepRandom(VfxResource, Seed);
        ((VFXObject*)VFX)->StartAt = Math.Min((int)Played, MostWhileMoving);
        Start();
    }

    // ---------- BillyBrio: the scrubber ----------
    // Steps are a 60th of a second. The game can start an effect with a number of steps already done, so any moment is: start it there, with no speed.

    /// <summary>The moment it's held at, or null when it just plays.</summary>
    public int? HeldAt { get; private set; }
    /// <summary>How far it is while it plays.</summary>
    public float Played { get; private set; }
    public int Length => EffectLength.Of(Path);
    /// <summary>Where the sparks land. The same number is always the same picture.</summary>
    public uint Seed { get; set; } = 88675123;

    private nint _keptRandom;

    public void HoldAt(int moment)
    {
        moment = Math.Clamp(moment, 1, EffectLength.Longest);
        if(HeldAt == moment)
            return;
        Hold(moment);
    }

    public void NewSparks()
    {
        Seed = (uint)Random.Shared.Next(1, int.MaxValue);
        Hold(HeldAt ?? Math.Max(1, (int)Played));
    }

    private void Hold(int moment)
    {
        HeldAt = moment;
        _paused = false; // (held says it all)
        Played = moment;
        if(!IsValid)
            return;
        var effect = (VFXObject*)VFX;
        effect->Speed = 0f;
        effect->StartAt = moment;
        if(HasResource)
        {
            FreeRandom();
            _keptRandom = (nint)VfxResource;
            _vFXService.KeepRandom(VfxResource, Seed);
        }
        Start();
    }

    /// <summary>It goes on from the moment it's held at.</summary>
    public void LetPlay(float speed = 1f)
    {
        if(HeldAt is null)
            return;
        HeldAt = null;
        FreeRandom();
        if(!IsValid)
            return;
        var effect = (VFXObject*)VFX;
        effect->Speed = speed;
        effect->StartAt = 0f;
        if(HasResource)
            _vFXService.SetVFXSpeed(VfxResource, speed);
        Expires = DateTime.Now.AddSeconds(VfxRefreshIntervalSeconds);
    }

    private void FreeRandom()
    {
        if(_keptRandom != 0)
            _vFXService.FreeRandom(_keptRandom);
        _keptRandom = 0;
    }

    /// <summary>Every frame.</summary>
    public void Tick(float seconds)
    {
        if(!HasResource)
            return;
        // It only just loaded, and the game started it without the trigger it needs.
        if(_startedWithTrigger != (nint)VfxResource && Sense.Trigger >= 0 && HeldAt is null)
            Start();
        if(HeldAt is { } moment)
        {
            if(_keptRandom != (nint)VfxResource)
                Hold(moment); // it only just loaded
        }
        else
            Played += seconds * 60f * Speed;
    }

    public void Pause()
    {
        if(!HasResource) return;

        _vFXService.PauseVFX(VfxResource);
    }

    public bool IsActive()
    {
        if(!IsValid) return false;

        return _vFXService.IsActiveStatic(VFX);
    }

    public void SetSpeed(float speed)
    {
        if(HeldAt is not null)
        {
            if(speed > 0f)
                LetPlay(speed);
            return;
        }
        _paused = speed <= 0f;
        // The game takes it from here each time it starts over, or slow motion would be gone after one round.
        if(IsValid && speed > 0f)
            ((VFXObject*)VFX)->Speed = speed;
        if(!HasResource) return;

        _vFXService.SetVFXSpeed(VfxResource, speed);
    }

    public void SetIntensity(Vector3 intensity)
    {
        if(!HasResource) return;

        VfxResource->Intensity = intensity;

        VFX->NotifyTransformChanged();
        VFX->UpdateCulling();
    }

    public override Transform GetTransform()
    {
        if(!IsValid) return Transform.Identity;
        return new Transform { Position = (Vector3)VFX->Position + Away(VFX->Rotation, VFX->Scale), Rotation = VFX->Rotation, Scale = VFX->Scale };
    }
    // Some were made for one place on the map: everything in them is far away from their own spot. Then that spot goes the other way,
    // so you see them right where you put them.
    private Vector3 Away(Quaternion rotation, Vector3 scale)
        => Sense.Away is var away && away == Vector3.Zero ? Vector3.Zero : Vector3.Transform(away * scale, rotation);

    public override void SetTransform(Transform transform)
    {
        Transform = transform;

        if(!IsValid) return;
        transform.Position -= Away(transform.Rotation, transform.Scale);
        // A clip or a hand says every frame where it is, also while it stays where it was: no reason to start it again.
        bool same = Vector3.DistanceSquared(VFX->Position, transform.Position) < 1e-10f
            && Vector3.DistanceSquared(VFX->Scale, transform.Scale) < 1e-10f
            && Math.Min(((Quaternion)VFX->Rotation - transform.Rotation).LengthSquared(), ((Quaternion)VFX->Rotation + transform.Rotation).LengthSquared()) < 1e-11f;
        if(same)
            return;
        VFX->Position = transform.Position;
        VFX->Rotation = transform.Rotation;
        VFX->Scale = transform.Scale;

        VFX->NotifyTransformChanged();
        VFX->UpdateCulling();

        if(ShouldResume)
            GoOnMoved();

        Moved = true;
    }

    public override void Destroy()
    {
        FreeRandom();
        if(!IsValid) return; // it never loaded (a wrong path)

        VFX->CleanupRender();
        VFX->Dtor(1);

        // techically this is wrong as if you have more then one of the same VFX it still be loaded in engine.
        // But it's ok, we don't need to worry about this, just have the user rspawn the VFX if anything goes wrong
        _vFXService.RemoveHandledVFX(Path);
    }

    public override void Dispose()
    {
        if(IsValid)
            Destroy();

        VFX = null;

        GC.SuppressFinalize(this);
    }
}

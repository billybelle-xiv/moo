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
    public float Speed => HasResource ? VfxResource->Speed : 0f;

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
        FriendlyPath = string.Empty;
        VFX = null;
        Create();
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
        if(HasResource && Speed == 0f && Played >= 1f && !ShouldStartWithoutSpeed)
        {
            Hold(Math.Min((int)Played, EffectLength.Longest));
            return;
        }
        Played = 0f;
        _vFXService.PlayStaticVFX(VFX);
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
        _vFXService.PlayStaticVFX(VFX);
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
        return new Transform { Position = VFX->Position, Rotation = VFX->Rotation, Scale = VFX->Scale };
    }
    public override void SetTransform(Transform transform)
    {
        Transform = transform;

        if(!IsValid) return;
        VFX->Position = transform.Position;
        VFX->Rotation = transform.Rotation;
        VFX->Scale = transform.Scale;

        VFX->NotifyTransformChanged();
        VFX->UpdateCulling();

        if(ShouldResume)
            Resume();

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

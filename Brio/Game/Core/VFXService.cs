using Brio.Game.Actor.Extensions;
using Brio.Game.GPose;
using Brio.Game.VFX.Intertop;
using Brio.Services;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using NativeGameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace Brio.Game.Core;

public unsafe class VFXService : MediatorSubscriberBase
{
    public readonly IFramework _framework;
    public readonly GPoseService _gPoseService;

    private delegate* unmanaged<string, NativeGameObject*, NativeGameObject*, float, byte, ushort, byte, VfxData*> _createActorVfx;

    private delegate* unmanaged<VfxResourceInstance*, void> _vfxPause;
    private delegate* unmanaged<VfxResourceInstance*, byte> _vfxIsActive;
    private delegate* unmanaged<VfxResourceInstance*, float, void> _vfxSetSpeed;

    private delegate* unmanaged<IntPtr, float, uint, VfxObject*> _vxfPlayStatic;
    private delegate* unmanaged<VfxData*, void> _vxfPauseActor;
    private delegate* unmanaged<VfxData*, void> _vxfResumeActor;

    private delegate* unmanaged<VfxObject*, bool> _vfxIsActiveStatic;

    public delegate nint VfxResourceLoadDelegate(void* job, nint unk1, byte* filePath, byte* avfxData, uint dataSize, ResourceHandle* resourceHandle, uint unk2);
    public Hook<VfxResourceLoadDelegate> _vfxResourceLoadDetour;

    private readonly Lock _handledVfxLock = new();
    private readonly Dictionary<ulong, int> HandledVFX = []; // how many of each you have

    public VFXService(ISigScanner scanner, GPoseService gPoseService, IGameInteropProvider hooking, IFramework framework, Mediator mediator) : base(mediator)
    {
        _framework = framework;
        _gPoseService = gPoseService;

        // TODO(KEN) make sure the sigs here are properly wild carded, as some of them aren't atm

        var vfxCreateAddress = scanner.ScanText("E8 ?? ?? ?? ?? 48 8B D8 48 85 C0 74 ?? 0F B6 57 ?? 48 8B C8 C0 EA");
        _createActorVfx = (delegate* unmanaged<string, NativeGameObject*, NativeGameObject*, float, byte, ushort, byte, VfxData*>)vfxCreateAddress;

        var vfxRunAddress = scanner.ScanText("E8 ?? ?? ?? ?? B0 02 EB 02");
        _vxfPlayStatic = (delegate* unmanaged<IntPtr, float, uint, VfxObject*>)vfxRunAddress;

        // E8 ?? ?? ?? ?? 48 8B CB E8 ?? ?? ?? ?? 0F 2E C7 7A ?? 74 ?? 0F 28 CF 48 8B CB E8 - (void) (VfxResourceInstance*) | VfxResourceInstance::Pause
        var vfxResourceInstanceStopAddr = scanner.ScanText("E8 ?? ?? ?? ?? 48 8B CB E8 ?? ?? ?? ?? 0F 2E C7 7A ?? 74 ?? 0F 28 CF 48 8B CB E8");
        _vfxPause = (delegate* unmanaged<VfxResourceInstance*, void>)vfxResourceInstanceStopAddr;

        // 48 89 5C 24 10 48 89 74 24 18 57 48 83 EC 20 48 8B 59 60 - (byte [bool]) (VfxResourceInstance*) | VfxResourceInstance::IsActive
        var vfxResourceInstanceIsActiveAddr = scanner.ScanText("48 89 5C 24 10 48 89 74 24 18 57 48 83 EC 20 48 8B 59 60");
        _vfxIsActive = (delegate* unmanaged<VfxResourceInstance*, byte>)vfxResourceInstanceIsActiveAddr;

        // Static vfx is Active
        var _vfxIsActiveStaticaddr = scanner.ScanText("E8 ?? ?? ?? ?? 84 C0 75 ?? 48 8B 4B 28 48 8B 01 FF 50 68 48 8B C8 0F 57 C9 E8");
        _vfxIsActiveStatic = (delegate* unmanaged<VfxObject*, bool>)_vfxIsActiveStaticaddr;

        var _vxfPauseStaticaddr = scanner.ScanText("48 83 EC 38 48 8B 81 C8 01 00 00 4C 8D 41 70 48 8B 0D ?? ?? ?? ?? 41 B1 01 C7 44 24 20 04 00 00 00");
        _vxfPauseActor = (delegate* unmanaged<VfxData*, void>)_vxfPauseStaticaddr;

        var _vxfResumeStaticaddr = scanner.ScanText("48 83 B9 C8 01 00 00 00 74 ?? 48 83 C1 70");
        _vxfResumeActor = (delegate* unmanaged<VfxData*, void>)_vxfResumeStaticaddr;

        // SPEED!!!
        var _vfxSetSpeedaddr = scanner.ScanText("48 89 5C 24 08 57 48 83 EC 30 48 8B 59 60");
        _vfxSetSpeed = (delegate* unmanaged<VfxResourceInstance*, float, void>)_vfxSetSpeedaddr;

        var passVFXAddr = scanner.ScanText("E8 ?? ?? ?? ?? 48 8B 5C 24 ?? 48 85 C0 48 8B 6C 24");
        _vfxResourceLoadDetour = hooking.HookFromAddress<VfxResourceLoadDelegate>(passVFXAddr, VfxResourceLoadDetour);
        _vfxResourceLoadDetour.Enable();

        // BillyBrio: effects of people who aren't in your scene don't even start.
        _actorEffectHook = hooking.HookFromAddress<ActorEffectDelegate>(vfxCreateAddress, ActorEffectDetour);
        _actorEffectHook.Enable();
        _worldEffectHook = hooking.HookFromAddress<VfxObject.Delegates.Create>((nint)VfxObject.Addresses.Create.Value, WorldEffectDetour);
        _worldEffectHook.Enable();

        // BillyBrio: for the scrubber. Without these it still works, but sparks land somewhere else each time.
        if(scanner.TryScanText("40 53 48 81 EC ?? ?? ?? ?? 48 8B 05 ?? ?? ?? ?? 48 33 C4 48 89 84 24 ?? ?? ?? ?? F6 81 C4 00 00 00 01", out var startAddr)
            && scanner.TryScanText("E8 ?? ?? ?? ?? 83 3D ?? ?? ?? ?? 0F F3 0F 10 35 ?? ?? ?? ?? 77", out var engineAddr))
        {
            _vfxEngine = (delegate* unmanaged<nint>)engineAddr;
            _vfxStartHook = hooking.HookFromAddress<VfxStartDelegate>(startAddr, VfxStartDetour);
            _vfxStartHook.Enable();
        }
        else
            Brio.Log.Warning("[Effects] The scrubber can't keep the sparks in place with this version of the game.");
    }

    // BillyBrio: spells, teleports and emote effects of other people. They aren't among the things in the world that can be hidden
    // afterwards, and some go on by themselves for a while. So theirs get a file that doesn't exist, and the game draws nothing.
    private delegate VfxData* ActorEffectDelegate(byte* path, NativeGameObject* caster, NativeGameObject* target, float a4, byte a5, ushort a6, byte a7);
    private readonly Hook<ActorEffectDelegate> _actorEffectHook;
    private readonly Hook<VfxObject.Delegates.Create> _worldEffectHook;
    private static ReadOnlySpan<byte> NoEffect => "vfx/path/nothing.avfx\0"u8;
    private int _keptAway;

    private VfxData* ActorEffectDetour(byte* path, NativeGameObject* caster, NativeGameObject* target, float a4, byte a5, ushort a6, byte a7)
    {
        bool away = false;
        try
        {
            away = _gPoseService.IsGPosing && global::Brio.Game.Actor.OverworldHideService.Instance?.KeepsEffectsAway(caster != null ? caster : target) == true;
            if(away && ++_keptAway % 50 == 1)
                Brio.Log.Debug($"[Effects] Kept {_keptAway} effects of people outside your scene away.");
        }
        catch(Exception ex)
        {
            Brio.Log.Debug(ex, "[Effects] Couldn't tell whose effect this is.");
        }
        if(!away)
            return _actorEffectHook.Original(path, caster, target, a4, a5, a6, a7);
        fixed(byte* nothing = NoEffect)
            return _actorEffectHook.Original(nothing, caster, target, a4, a5, a6, a7);
    }

    private VfxObject* WorldEffectDetour(InteropGenerator.Runtime.CStringPointer path, InteropGenerator.Runtime.CStringPointer pool)
    {
        var made = _worldEffectHook.Original(path, pool);
        if(_gPoseService.IsGPosing)
            global::Brio.Game.Actor.OverworldHideService.Instance?.EffectStarted();
        return made;
    }

    // BillyBrio: every effect in the game takes its random numbers from the same place, one after another. A scrubbed one starts over
    // for each moment you look at, so it gets the same numbers every time. Everyone else goes on where they were.
    private delegate nint VfxStartDelegate(VfxResourceInstance* instance);
    private readonly Hook<VfxStartDelegate>? _vfxStartHook;
    private readonly delegate* unmanaged<nint> _vfxEngine;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<nint, uint> _sameEveryTime = [];
    private const int RandomPlace = 0x2D68;

    public void KeepRandom(VfxResourceInstance* instance, uint seed) => _sameEveryTime[(nint)instance] = seed;
    public void FreeRandom(nint instance) => _sameEveryTime.TryRemove(instance, out _);

    private nint VfxStartDetour(VfxResourceInstance* instance)
    {
        if(_sameEveryTime.IsEmpty || !_sameEveryTime.TryGetValue((nint)instance, out var seed) || _vfxEngine() is not (not 0 and var engine))
            return _vfxStartHook!.Original(instance);

        var random = (uint*)(engine + RandomPlace);
        var (a, b, c, d) = (random[0], random[1], random[2], random[3]);
        (random[0], random[1], random[2], random[3]) = (123456789, 362436069, 521288629, seed | 1);
        try
        {
            return _vfxStartHook!.Original(instance);
        }
        finally
        {
            (random[0], random[1], random[2], random[3]) = (a, b, c, d); // everyone else's sparks, whatever happens
        }
    }

    //

    private nint VfxResourceLoadDetour(void* aJob, nint unk1, byte* filePath, byte* avfxData, uint dataSize, ResourceHandle* resourceHandle, uint unk2)
    {
        ReadAgain(filePath);

        if(_gPoseService.IsGPosing == false) // TODO we should really disabled this Detour once we are out of Gpose, not just this 
        {
            return _vfxResourceLoadDetour.Original(aJob, unk1, filePath, avfxData, dataSize, resourceHandle, unk2)!;
        }

        var temp = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(filePath);
        var path = Encoding.UTF8.GetString(temp);

        if(IsHandledVFX(path))
        {
            Brio.Log.Verbose($"HandledVFX contains :: {path}");
            try
            {
                global::Brio.Resources.Extra.EffectSense.Free(new Span<byte>(avfxData, (int)dataSize));
                lock(_handledVfxLock)
                    _freed.Add(ObjectPath.HashPath(path));
            }
            catch(Exception ex)
            {
                Brio.Log.Error(ex, $"avfx unbind failed for {path}");
            }
        }
        else
            Brio.Log.Verbose($"HandledVFX does NOT contain :: {path}");

        return _vfxResourceLoadDetour.Original(aJob, unk1, filePath, avfxData, dataSize, resourceHandle, unk2)!;
    }

    //

    // BillyBrio: Brio let go of the first part only when a timeline has more of them. The others kept hanging on a caster that isn't there,
    // so they were nowhere to be seen. EffectSense.Free does them all.
    private readonly HashSet<ulong> _freed = [];

    // The game reads this one's file again, so what was let go of in the last copy doesn't count any more.
    private void ReadAgain(byte* filePath)
    {
        lock(_handledVfxLock)
        {
            if(_freed.Count == 0 || filePath == null)
                return;
            _freed.Remove(ObjectPath.HashPath(Encoding.UTF8.GetString(MemoryMarshal.CreateReadOnlySpanFromNullTerminated(filePath))));
        }
    }

    /// <summary>False when the game had this one open already (someone near you is using it): it still wants to hang on a caster.</summary>
    public bool IsFree(string path)
    {
        lock(_handledVfxLock)
            return _freed.Contains(ObjectPath.HashPath(path));
    }

    public void AddHandledVFX(string path)
    {
        var hash = ObjectPath.HashPath(path);
        lock(_handledVfxLock)
        {
            HandledVFX[hash] = HandledVFX.GetValueOrDefault(hash) + 1;
        }
    }

    public void RemoveHandledVFX(string path)
    {
        var hash = ObjectPath.HashPath(path);
        lock(_handledVfxLock)
        {
            // Another copy of the same effect may still be out.
            if(HandledVFX.TryGetValue(hash, out var left) && left > 1)
                HandledVFX[hash] = left - 1;
            else
                HandledVFX.Remove(hash); // (still free: the game may keep the file for the next one. ReadAgain forgets it when it doesn't)
        }
    }

    public bool IsHandledVFX(string path)
    {
        var hash = ObjectPath.HashPath(path);
        lock(_handledVfxLock)
        {
            return HandledVFX.ContainsKey(hash);
        }
    }
    //

    public VfxData* CreateActorVFX(string vfxName, IGameObject actor, IGameObject? target = null)
    {
        if(string.IsNullOrEmpty(vfxName))
            return null;

        target ??= actor;

        return CreateActorVFX(vfxName, actor.Native(), target.Native());
    }
    public VfxData* CreateActorVFX(string vfxName, NativeGameObject* actor, NativeGameObject* target = null)
    {
        if(string.IsNullOrEmpty(vfxName))
            return null;

        if(target == null)
            target = actor;

        return _createActorVfx(vfxName, actor, target, -1, 0, 0, 0);
    }

    public void SetVFXSpeed(VfxResourceInstance* vfxResourceInstance, float speed)
    {
        if(vfxResourceInstance is not null)
        {
            _vfxSetSpeed(vfxResourceInstance, speed);
        }
    }
    public void PauseVFX(VfxResourceInstance* vfxResourceInstance)
    {
        if(vfxResourceInstance is not null)
        {
            _vfxPause(vfxResourceInstance);
        }
    }

    /// <param name="trigger">Some don't start by themselves: this says which of their starts to use.</param>
    public void PlayStaticVFX(VfxObject* vfxInstance, int trigger = -1)
    {
        if(vfxInstance is not null)
        {
            _vxfPlayStatic((IntPtr)vfxInstance, 0f, unchecked((uint)trigger));
        }
    }
    public bool IsActiveStatic(VfxObject* vfxInstance)
    {
        if(vfxInstance is not null)
        {
            return _vfxIsActiveStatic(vfxInstance);
        }

        return false;
    }

    public void DestroyVFX(VfxData* vfxInstance)
    {
        if(vfxInstance is not null)
        {
            vfxInstance->Vtable->Dtor(vfxInstance, 1);
        }
    }

    public override unsafe void Dispose()
    {
        _vfxResourceLoadDetour?.Dispose();
        _vfxStartHook?.Dispose();
        _actorEffectHook?.Dispose();
        _worldEffectHook?.Dispose();
        base.Dispose();
    }
}


//
// Code found in this file is from and is inspired by,
// Anamnesis (https://github.com/imchillin/Anamnesis)
// And SimpleTweaks (https://github.com/Caraxi/SimpleTweaksPlugin/tree/main) 
//

//
// Thank you Winter!
//

using Brio.Game.GPose;
using Brio.Services;
using Brio.Services.MediatorMessages;
using Dalamud.Memory;
using Dalamud.Plugin.Services;
using System;

namespace Brio.Game.Posing;

public partial class PhysicsService : MediatorSubscriberBase
{
    private readonly GPoseService _gPoseService;
    private readonly IFramework _framework;

    public bool IsFreezeEnabled { get; private set; } = false;

    private readonly nint _freezePhysicsAddress;
    private byte[] _originalPhysicsBytes1 = [];
    private byte[] _originalPhysicsBytes2 = [];

    public PhysicsService(ISigScanner scanner, IFramework framework, Mediator mediator, GPoseService gPoseService, IGameInteropProvider hooking) : base(mediator)
    {
        _gPoseService = gPoseService;
        _framework = framework;

        mediator.Subscribe<PriorityFrameworkUpdateMessage>(this, msg => OnFrameworkUpdate(msg.Framework));

        // This signature is from Anamnesis (https://github.com/imchillin/Anamnesis)
        // Found in AddressService.cs on line 159 - SkeletonFreezePhysics (1/2/3)
        var freezePhysicsAddress = "0F 11 48 10 41 0F 10 44 24 ?? 0F 11 40 20 48 8B 46 28";
        if(!scanner.TryScanText(freezePhysicsAddress, out this._freezePhysicsAddress))
            this._freezePhysicsAddress = 0;

        // BillyBrio: not found after a game update? Then only freezing is off. (Reading there anyway crashed the game.)
        if(_freezePhysicsAddress == 0)
        {
            Brio.Log.Warning("Couldn't find the game's physics, so freezing hair and cloth is off until an update.");
            return;
        }

        _originalPhysicsBytes1 = MemoryHelper.ReadRaw(_freezePhysicsAddress, 4);
        _originalPhysicsBytes2 = MemoryHelper.ReadRaw(_freezePhysicsAddress - 0x9, 3);
    }

    public bool FreezeToggle() => IsFreezeEnabled ? FreezeRevert() : FreezeEnable();

    public bool FreezeRevert()
    {
        if(!IsFreezeEnabled)
            return false;
        ReplaceRaw(_freezePhysicsAddress, _originalPhysicsBytes1);
        ReplaceRaw(_freezePhysicsAddress - 0x9, _originalPhysicsBytes2);

        return IsFreezeEnabled = false;
    }

    public bool FreezeEnable()
    {
        // Twice in a row would save the frozen code as the game's own, and hair and cloth would never move again.
        if(IsFreezeEnabled)
            return true;
        if(_freezePhysicsAddress == 0)
        {
            Brio.NotifyError("Freezing hair and cloth doesn't work on this version of the game yet.");
            return false;
        }
        _originalPhysicsBytes1 = ReplaceRaw(_freezePhysicsAddress, [0x90, 0x90, 0x90, 0x90]);
        _originalPhysicsBytes2 = ReplaceRaw(_freezePhysicsAddress - 0x9, [0x90, 0x90, 0x90]);

        return IsFreezeEnabled = true;
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        if(IsFreezeEnabled && _gPoseService.IsGPosing == false)
        {
            FreezeRevert();
        }
    }

    // From SimpleTweaks (https://github.com/Caraxi/SimpleTweaksPlugin/blob/124523ca0ddbeadec86fd7bea323b66870e1a474/Tweaks/HighResScreenshots.cs)
    private static byte[] ReplaceRaw(nint address, byte[] data)
    {
        var originalBytes = MemoryHelper.ReadRaw(address, data.Length);
        var oldProtection = MemoryHelper.ChangePermission(address, data.Length, MemoryProtection.ExecuteReadWrite);
        MemoryHelper.WriteRaw(address, data);
        MemoryHelper.ChangePermission(address, data.Length, oldProtection);
        return originalBytes;
    }

    public override void Dispose()
    {
        base.Dispose();

        if(IsFreezeEnabled)
        {
            FreezeRevert();
        }

        GC.SuppressFinalize(this);
    }
}

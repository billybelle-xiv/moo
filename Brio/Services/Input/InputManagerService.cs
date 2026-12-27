using Brio.Config;
using Brio.Game.GPose;
using Brio.Services;
using Brio.Services.MediatorMessages;
using Dalamud.Game.ClientState.Keys;
using Dalamud.Plugin.Services;
using System;
using System.Collections.Generic;

namespace Brio.Input;

public class InputManagerService : MediatorSubscriberBase
{
    private readonly IKeyState _keyState;
    private readonly ConfigurationService _configurationService;
    private readonly GPoseService _gPoseService;
    private readonly VirtualKey[] _keys;
    private readonly bool[] _wasDown;
    private readonly HashSet<VirtualKey> _keysUpLastFrame = [];
    private readonly Dictionary<VirtualKey, (bool Ctrl, bool Shift, bool Alt)> _withKey = []; // what was held while each key was down

    public static InputManagerService Instance { get; private set; } = null!;

    public InputManagerService(IKeyState keyState, Mediator mediator, ConfigurationService configurationService, GPoseService gPoseService) : base(mediator)
    {
        _keyState = keyState;
        _keys = [.. keyState.GetValidVirtualKeys()];
        _wasDown = new bool[_keys.Length];
        _configurationService = configurationService;
        _gPoseService = gPoseService;

        mediator.Subscribe<FrameworkUpdateMessage>(this, (state) => OnFrameworkUpdate());

        Instance = this;
    }

    private bool _typing;

    private static unsafe bool IsTypingInGame()
    {
        var atk = FFXIVClientStructs.FFXIV.Client.UI.RaptureAtkModule.Instance();
        return atk != null && atk->AtkModule.IsTextInputActive();
    }

    private void OnFrameworkUpdate()
    {
        _keysUpLastFrame.Clear();
        _typing = _gPoseService.IsGPosing && IsTypingInGame();
        if(_gPoseService.IsGPosing is false || _typing || _configurationService.Configuration.InputManager.Enable is false)
        {
            Array.Clear(_wasDown); // nothing carries over to when it's on again
            return;
        }

        for(int i = 0; i < _keys.Length; i++)
        {
            var isDown = _keyState[_keys[i]];

            if(_wasDown[i] && !isDown)
                _keysUpLastFrame.Add(_keys[i]);

            // Letting go of Ctrl a moment before Z is still Ctrl+Z.
            if(isDown && !_wasDown[i])
                _withKey[_keys[i]] = (false, false, false);
            if(isDown)
            {
                var held = _withKey.GetValueOrDefault(_keys[i]);
                _withKey[_keys[i]] = (held.Ctrl || _keyState[VirtualKey.CONTROL], held.Shift || _keyState[VirtualKey.SHIFT], held.Alt || _keyState[VirtualKey.MENU]);
            }

            _wasDown[i] = isDown;
        }
    }

    public bool IsKeyDown(VirtualKey key)
    {
        return _keyState[key];
    }

    public bool WasKeyReleased(VirtualKey key)
    {
        if(_keysUpLastFrame.Contains(key))
        {
            _keysUpLastFrame.Remove(key); // we do this so that we can 'eat' it for KeyBindings like "frezze actor" as it can toggle more then once a frame making it look as if it did nothing
            return true;
        }

        return false;
    }

    /// <summary>The key for an action; BillyBrio's newer actions fall back to their defaults until rebound.</summary>
    private static bool TryGetBinding(InputAction action, out KeyConfig value)
    {
        var config = Instance._configurationService.Configuration.InputManager;
        if(config.KeyBindings.TryGetValue(action, out value))
            return true;
        if(action >= InputAction.BillyBrio_GrabTool)
        {
            value = config.GetDefaultKey(action);
            return true;
        }
        return false;
    }

    private static bool ModifiersHeld(KeyConfig value, InputAction action, bool exactly)
    {
        bool ctrl = value.RequireCtrl || action is InputAction.Brio_Ctrl;
        bool shift = value.RequireShift || action is InputAction.Brio_Shift;
        bool alt = value.RequireAlt || action is InputAction.Brio_Alt;
        if(!ctrl && !shift && !alt)
            return true;

        var along = exactly ? Instance._withKey.GetValueOrDefault(value.Key) : default;
        return Held(ctrl, VirtualKey.CONTROL, along.Ctrl) && Held(shift, VirtualKey.SHIFT, along.Shift) && Held(alt, VirtualKey.MENU, along.Alt);

        bool Held(bool wanted, VirtualKey key, bool before)
            => wanted ? before || Instance.IsKeyDown(key) : !exactly || value.Key == key || !(before || Instance.IsKeyDown(key));
    }

    public static bool ActionKeysPressedLastFrame(InputAction action)
    {
        if(Instance._configurationService.Configuration.InputManager.Enable is false)
            return false;

        if(TryGetBinding(action, out KeyConfig value))
        {
            if(value.Key == VirtualKey.NO_KEY)
                return false;

            // Exactly the ones it asks for: Ctrl+Shift+Z is not Ctrl+Z.
            if(action is InputAction.Posing_Undo or InputAction.Posing_Redo && global::Brio.Game.World.TexturePaintService.HasUndoKeys)
                return false;

            if(ModifiersHeld(value, action, exactly: true) && Instance.WasKeyReleased(value.Key))
                return true;
        }
        return false;
    }

    private static readonly Dictionary<(InputAction, string), int> s_usedIn = [];

    /// <summary>
    /// One press does one thing, however many windows have a button for it. With the overlay and the posing panel both open,
    /// Ctrl+Z went back two steps and the freeze key froze and unfroze right away.
    /// </summary>
    public static bool ActionKeysPressedOnce(InputAction action, bool usable = true, string who = "")
    {
        if(!usable || !ActionKeysPressedLastFrame(action))
            return false;
        int frame = Dalamud.Bindings.ImGui.ImGui.GetFrameCount();
        if(s_usedIn.TryGetValue((action, who), out var last) && last == frame)
            return false;
        s_usedIn[(action, who)] = frame;
        return true;
    }

    public static bool ActionKeysPressed(InputAction action)
    {
        if(TryGetBinding(action, out KeyConfig value))
        {
            if(value.Key == VirtualKey.NO_KEY)
                return false;

            // Typing in the game's chat isn't pressing hotkeys.
            if(Instance._typing && value.Key is not (VirtualKey.CONTROL or VirtualKey.SHIFT or VirtualKey.MENU))
                return false;

            if(ModifiersHeld(value, action, exactly: false) && Instance.IsKeyDown(value.Key))
                return true;
        }
        return false;
    }

    public static IEnumerable<VirtualKey> GetValidKeys()
    {
        return Instance._keyState.GetValidVirtualKeys();
    }

    public override void Dispose()
    {
        base.Dispose();

        GC.SuppressFinalize(this);
    }
}

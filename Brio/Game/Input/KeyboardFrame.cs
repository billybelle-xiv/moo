using Dalamud.Game.ClientState.Keys;
using System.Runtime.InteropServices;

namespace Brio.Game.Input;

[StructLayout(LayoutKind.Sequential)]
public unsafe struct KeyboardFrame
{
    public const int KeyStateLength = 254;

    public byte Unknown1;
    public fixed uint KeyState[KeyStateLength];

    public readonly bool KeyDown(VirtualKey virtualKey)
        => IsValidKey((int)virtualKey) && KeyState[(int)virtualKey] is not 0;

    public void HandleKey(VirtualKey virtualKey)
        => HandleKey((int)virtualKey);

    internal static bool IsValidKey(int index) => index > 0 && index < KeyStateLength;

    internal void HandleKey(int index)
    {
        if(IsValidKey(index))
            KeyState[index] = 0;
    }

    public bool IsKeyDown(VirtualKey virtualKey, bool handle)
    {
        var isDown = KeyDown(virtualKey);
        if(handle)
            HandleKey(virtualKey);
        return isDown;
    }
}

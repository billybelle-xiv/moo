using Dalamud.Bindings.ImGui;
using System;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Brio.Game.Input;

/// <summary>
/// BillyBrio: the mouse buttons while you point at the world instead of a window.
/// Dalamud only passes a click on when a plugin window wants the mouse, so ImGui.IsMouseClicked and
/// friends stay quiet out there. Asking for the mouse would fix that, but then the camera can't turn.
/// This looks at the buttons themselves, and the game keeps its clicks. Only use it while drawing.
/// </summary>
public static unsafe class WorldMouse
{
    private const float StillPixels = 5f;

    private static int s_frame = -10;
    private static bool s_left, s_leftBefore, s_right, s_rightBefore, s_middle;
    private static Press s_leftPress, s_rightPress;
    private static int s_wheel;

    private struct Press
    {
        public Vector2 At;
        public Vector3 View;
        public bool Moved;
    }

    public static bool LeftDown { get { Read(); return s_left; } }
    public static bool LeftPressed { get { Read(); return s_left && !s_leftBefore; } }
    public static bool LeftReleased { get { Read(); return !s_left && s_leftBefore; } }
    /// <summary>The left button is down and it's not a click anymore: the camera is being turned.</summary>
    public static bool LeftDragging { get { Read(); return s_left && s_leftPress.Moved; } }
    /// <summary>Just let go, without moving the mouse or turning the camera.</summary>
    public static bool LeftClicked { get { Read(); return !s_left && s_leftBefore && !s_leftPress.Moved; } }
    public static bool RightClicked { get { Read(); return !s_right && s_rightBefore && !s_rightPress.Moved; } }
    /// <summary>The right or middle button is down: looking around.</summary>
    public static bool Looking { get { Read(); return s_right || s_middle; } }

    /// <summary>The wheel, taken from the game while something in the world uses it (see GameInputService).</summary>
    public static void AddWheel(int value) => s_wheel = Math.Clamp(s_wheel + Math.Sign(value), -5, 5);

    /// <summary>Steps the wheel turned since the last time this was asked.</summary>
    public static float TakeWheel()
    {
        float steps = s_wheel + ImGui.GetIO().MouseWheel;
        s_wheel = 0;
        return steps;
    }

    private static void Read()
    {
        int frame = ImGui.GetFrameCount();
        if(frame == s_frame)
            return;
        bool fresh = frame - s_frame > 1; // nobody asked last frame: a button that's already down isn't a new click
        s_frame = frame;

        bool swapped = GetSystemMetrics(23) != 0; // left-handed mouse
        bool left = Key(swapped ? 2 : 1, fresh), right = Key(swapped ? 1 : 2, fresh), middle = Key(4, fresh);
        var game = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework.Instance();
        if(game == null || game->WindowInactive)
            left = right = middle = false;

        s_leftBefore = fresh ? left : s_left;
        s_rightBefore = fresh ? right : s_right;
        (s_left, s_right, s_middle) = (left, right, middle);
        if(fresh)
            s_leftPress.Moved = s_rightPress.Moved = true;

        var mouse = ImGui.GetMousePos();
        var view = View();
        Follow(ref s_leftPress, s_left, s_leftBefore, mouse, view);
        Follow(ref s_rightPress, s_right, s_rightBefore, mouse, view);
    }

    private static void Follow(ref Press press, bool down, bool before, Vector2 mouse, Vector3 view)
    {
        if(down && !before)
            press = new Press { At = mouse, View = view };
        // (The game holds the pointer still while the camera turns, so the camera is checked as well.)
        else if((down || before) && (Vector2.Distance(mouse, press.At) > StillPixels || Vector3.Distance(view, press.View) > 0.01f))
            press.Moved = true;
    }

    // Also true when it was pressed and let go between two frames, so a quick click counts at a low frame rate.
    private static bool Key(int key, bool fresh)
    {
        int state = GetAsyncKeyState(key);
        return (state & 0x8000) != 0 || (!fresh && (state & 1) != 0);
    }

    private static Vector3 View()
    {
        var cameras = FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager.Instance();
        var camera = cameras == null ? null : cameras->GetActiveCamera();
        if(camera == null)
            return default;
        var viewport = ImGui.GetMainViewport();
        Vector3 view = camera->CameraBase.SceneCamera.ScreenPointToRay(viewport.Pos + (viewport.Size / 2)).Direction;
        return float.IsFinite(view.X + view.Y + view.Z) ? view : default;
    }

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
}

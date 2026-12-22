using Brio.Config;
using Brio.Game.Camera;
using Dalamud.Bindings.ImGui;
using System;
using System.Numerics;

namespace Brio.UI;

/// <summary>
/// Maps between the game's own screen space and what the ReShade
/// "Vertical Previewer and Composition" shader (VerticalPreviewer.fx)
/// actually shows on screen.
///
/// When Brio's Portrait Mode rolls the camera 90°, the game renders the shot
/// sideways and the shader turns it back upright (and scales it down).
/// Brio's overlay and gizmo still think in the game's sideways screen space,
/// so we:
///   1. move the mouse into game space before the overlay reads it, and
///   2. move everything the overlay drew from game space into the preview.
///
/// The math mirrors PS_VPreOut in VerticalPreviewer.fx (v0.3):
///   game = center + R(display - previewPos) / scale²
/// where R is the shader's row-vector rotation by the chosen angle.
/// </summary>
public static unsafe class VerticalPreviewMapping
{
    private struct State
    {
        public bool Active;
        public Vector2 RealMousePos;
        public ImDrawListPtr DrawList;
        public int VertexStart;
    }

    private static State _state;

    /// <summary>The mouse position as the user sees it, even while the overlay is remapped.</summary>
    public static Vector2 RealMousePos => _state.Active ? _state.RealMousePos : ImGui.GetMousePos();

    public static bool IsActive => _state.Active;

    /// <summary>True when the fix is enabled and the current camera is in Portrait Mode.</summary>
    public static bool IsPortraitPreviewOn
        => ConfigurationService.Instance.Configuration.Posing.VerticalPreviewCompat
        && VirtualCameraManager.Instance?.CurrentCamera?.IsPortraitMode == true;

    /// <summary>
    /// For small gizmos drawn inside normal windows (Transform / Advanced Posing):
    /// what you see → the camera-rolled space the gizmo math works in.
    /// Pure rotation around <paramref name="center"/>, no scaling.
    /// </summary>
    public static Vector2 RotateIntoGizmoSpace(Vector2 point, Vector2 center)
    {
        var theta = AngleRadians(ConfigurationService.Instance.Configuration.Posing.VerticalPreviewAngle);
        var c = MathF.Cos(theta);
        var s = MathF.Sin(theta);
        var d = point - center;
        return center + new Vector2(d.X * c + d.Y * s, -d.X * s + d.Y * c);
    }

    /// <summary>Inverse of <see cref="RotateIntoGizmoSpace"/>: gizmo space → what you see.</summary>
    public static Vector2 RotateOutOfGizmoSpace(Vector2 point, Vector2 center)
    {
        var theta = AngleRadians(ConfigurationService.Instance.Configuration.Posing.VerticalPreviewAngle);
        var c = MathF.Cos(theta);
        var s = MathF.Sin(theta);
        var r = point - center;
        return center + new Vector2(r.X * c - r.Y * s, r.X * s + r.Y * c);
    }

    /// <summary>Rotates vertices drawn since <paramref name="vertexStart"/> out of gizmo space.</summary>
    public static void RotateDrawnVertices(ImDrawListPtr drawList, int vertexStart, Vector2 center)
    {
        if(drawList.IsNull)
            return;

        var vertices = drawList.VtxBuffer.Data;
        var count = drawList.VtxBuffer.Size;

        for(int i = vertexStart; i < count; i++)
            vertices[i].Pos = RotateOutOfGizmoSpace(vertices[i].Pos, center);
    }

    /// <summary>The shader angle setting in radians (for turning preview pictures upright).</summary>
    public static float AngleRadiansFor(PosingConfiguration config) => AngleRadians(config.VerticalPreviewAngle);

    /// <summary>
    /// The part of the screen the shader's vertical preview covers, as 0-1 texture coordinates.
    /// </summary>
    public static (Vector2 Uv0, Vector2 Uv1) PreviewAreaUv(Vector2 screenSize, PosingConfiguration config)
    {
        Vector2[] corners = [Vector2.Zero, new(screenSize.X, 0), new(0, screenSize.Y), screenSize];
        var min = new Vector2(float.MaxValue);
        var max = new Vector2(float.MinValue);
        foreach(var corner in corners)
        {
            var d = GameToDisplay(corner, screenSize, config);
            min = Vector2.Min(min, d);
            max = Vector2.Max(max, d);
        }

        var uv0 = Vector2.Clamp(min / screenSize, Vector2.Zero, Vector2.One);
        var uv1 = Vector2.Clamp(max / screenSize, Vector2.Zero, Vector2.One);
        return (uv0, uv1);
    }

    // Angle choices match the shader's "Vertical Preview" combo:
    // 0 = -90°, 1 = 0°, 2 = 90° (shader default), 3 = 180°.
    private static float AngleRadians(int angleIndex) => angleIndex switch
    {
        0 => -MathF.PI / 2f,
        1 => 0f,
        2 => MathF.PI / 2f,
        3 => MathF.PI,
        _ => MathF.PI / 2f,
    };

    /// <summary>
    /// How big the preview is (scale squared) and where its center sits on screen. BillyBrio's own
    /// previewer can zoom in on the post frame; everything that maps through here follows it.
    /// </summary>
    public static (float K, Vector2 Center) Placement(Vector2 screenSize, PosingConfiguration config)
    {
        if(global::Brio.Game.World.AethergramFrame.ZoomPlacement(screenSize) is { } zoom)
            return zoom;
        return (ScaleSquared(config), new Vector2(config.VerticalPreviewPosX * screenSize.X, config.VerticalPreviewPosY * screenSize.Y));
    }

    private static float ScaleSquared(PosingConfiguration config)
    {
        // The shader applies its Scale slider twice (ScaleSize * Scale), so the
        // effective factor is Scale². Clamp to the shader's slider range.
        var s = Math.Clamp(config.VerticalPreviewScale, 0.5f, 1.0f);
        return s * s;
    }

    /// <summary>Screen position you see → game screen position (what Brio expects).</summary>
    public static Vector2 DisplayToGame(Vector2 display, Vector2 screenSize, PosingConfiguration config)
    {
        var theta = AngleRadians(config.VerticalPreviewAngle);
        var c = MathF.Cos(theta);
        var s = MathF.Sin(theta);
        var (k, previewCenter) = Placement(screenSize, config);
        var d = display - previewCenter;

        // Row vector times the shader's rotate matrix: (x c + y s, -x s + y c)
        var rotated = new Vector2(d.X * c + d.Y * s, -d.X * s + d.Y * c);

        return screenSize / 2f + rotated / k;
    }

    /// <summary>Game screen position → screen position you see. Inverse of <see cref="DisplayToGame"/>.</summary>
    public static Vector2 GameToDisplay(Vector2 game, Vector2 screenSize, PosingConfiguration config)
    {
        var theta = AngleRadians(config.VerticalPreviewAngle);
        var c = MathF.Cos(theta);
        var s = MathF.Sin(theta);
        var (k, previewCenter) = Placement(screenSize, config);

        var r = (game - screenSize / 2f) * k;

        // Inverse rotation (transpose)
        var d = new Vector2(r.X * c - r.Y * s, r.X * s + r.Y * c);

        return previewCenter + d;
    }

    /// <summary>
    /// Temporarily gives ImGui the real mouse position, for normal windows
    /// (like popups) drawn from inside the remapped overlay.
    /// Use with <c>using var _ = VerticalPreviewMapping.UseRealMouse();</c>
    /// </summary>
    public static RealMouseScope UseRealMouse() => new(_state.Active);

    public readonly struct RealMouseScope : IDisposable
    {
        private readonly bool _swapped;
        private readonly Vector2 _remapped;

        internal RealMouseScope(bool active)
        {
            _swapped = active;
            if(!active)
            {
                _remapped = default;
                return;
            }

            var io = ImGui.GetIO();
            _remapped = io.MousePos;
            io.MousePos = _state.RealMousePos;
        }

        public void Dispose()
        {
            if(_swapped && _state.Active)
            {
                var io = ImGui.GetIO();
                io.MousePos = _remapped;
            }
        }
    }

    /// <summary>
    /// Call at the start of the overlay's Draw(). Swaps the mouse into game space
    /// and remembers where the overlay's drawing starts.
    /// </summary>
    public static void Begin(PosingConfiguration config)
    {
        if(_state.Active)
            return;

        var io = ImGui.GetIO();
        var drawList = ImGui.GetWindowDrawList();

        _state = new State
        {
            Active = true,
            RealMousePos = io.MousePos,
            DrawList = drawList,
            VertexStart = drawList.VtxBuffer.Size,
        };

        // ImGui marks "no mouse" with a huge negative value; leave that alone.
        if(io.MousePos.X > -100000f && io.MousePos.Y > -100000f)
            io.MousePos = DisplayToGame(io.MousePos, io.DisplaySize, config);
    }

    /// <summary>
    /// Call at the end of the overlay's Draw(). Moves everything drawn since
    /// <see cref="Begin"/> into the preview and restores the real mouse.
    /// </summary>
    public static void End(PosingConfiguration config)
    {
        if(!_state.Active)
            return;

        var io = ImGui.GetIO();

        try
        {
            var drawList = _state.DrawList;
            if(!drawList.IsNull)
            {
                var screenSize = io.DisplaySize;
                var vertices = drawList.VtxBuffer.Data;
                var count = drawList.VtxBuffer.Size;

                for(int i = _state.VertexStart; i < count; i++)
                    vertices[i].Pos = GameToDisplay(vertices[i].Pos, screenSize, config);
            }
        }
        finally
        {
            io.MousePos = _state.RealMousePos;
            _state = default;
        }
    }
}

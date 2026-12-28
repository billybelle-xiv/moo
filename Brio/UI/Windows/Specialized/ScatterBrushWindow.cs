using Brio.Core;
using Brio.Entities;
using Brio.Entities.Core;
using Brio.Entities.WorldObjects;
using Brio.Game.Core;
using Brio.Game.GPose;
using Brio.Game.WorldObjects;
using Brio.Resources.Extra;
using Brio.UI.Controls.Stateless;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;

namespace Brio.UI.Windows.Specialized;

/// <summary>BillyBrio: Decorate. Flowers, candles, presents or anything else from the Catalog: painted onto the ground, strung up, or in rings and rows.</summary>
public unsafe partial class ScatterBrushWindow : Window, IDisposable
{
    private const int Most = 300;     // everything you paint is a real object, so there's an end to it
    private const int PerFrame = 2;   // they appear while you paint, without a hitch
    private const int Tries = 14;

    public static ScatterBrushWindow? Instance { get; private set; }

    /// <summary>The left button and the wheel belong to the brush right now, not to the game's camera.</summary>
    public static bool HoldsMouse
    {
        // (only while the window is really being drawn: with everything hidden, your mouse is yours again)
        get => Environment.TickCount64 < s_holdsUntil;
        private set => s_holdsUntil = value ? Environment.TickCount64 + 250 : 0;
    }
    private static long s_holdsUntil;

    private sealed class Paint
    {
        public required ObjectPathKind Kind;
        public required string Path;
        public required string Name;
        public Vector3 Scale = Vector3.One;
        public Task<(Vector3 Min, Vector3 Max)?>? Bounds;
    }

    private sealed class Piece(IWorldObject made, Vector3 spot, float room, int stroke)
    {
        public readonly IWorldObject Object = made;
        public Vector3 Spot = spot;
        public readonly float Room = room;
        public readonly int Stroke = stroke;
    }

    private readonly GPoseService _gPose;
    private readonly WorldObjectService _objects;
    private readonly WorldCatalog _catalog;
    private readonly EntityManager _entities;
    private readonly IGameGui _gui;
    private readonly Dalamud.Plugin.IDalamudPluginInterface _plugin;

    private readonly List<Paint> _paints = [];
    private readonly List<Piece> _pieces = [];
    private readonly Random _random = new();
    private FolderEntity? _folder;
    private int _stroke;
    private bool _on, _painting, _erasing;

    private float _radius = 1.2f, _room = 0.35f, _size = 1f, _sizeMix = 0.3f, _tilt = 8f, _slope = 0.7f, _sink;
    private bool _keepAway = true;

    public ScatterBrushWindow(GPoseService gPose, WorldObjectService objects, WorldCatalog catalog, EntityManager entities, IGameGui gui, Dalamud.Plugin.IDalamudPluginInterface plugin)
        : base("Decorate###billybrio_scatter_window", ImGuiWindowFlags.NoCollapse)
    {
        Instance = this;
        Namespace = "billybrio_scatter_namespace";
        _gPose = gPose;
        _objects = objects;
        _catalog = catalog;
        _entities = entities;
        _gui = gui;
        _plugin = plugin;
        Size = new Vector2(330, 520);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(280, 260), MaximumSize = new Vector2(700, 1400) };
        AllowBackgroundBlur = false;
        _gPose.OnGPoseStateChange += OnGPose;
    }

    /// <summary>Something else wants the clicks now (Yoink).</summary>
    public void StopClicking()
    {
        _on = _painting = _erasing = HoldsMouse = false;
        _from = null;
        _spots.Clear();
        _placing = "";
    }

    /// <summary>Adds something to the mix, and opens the brush.</summary>
    public void Add(ObjectPathKind kind, string path, string name, Vector3? scale = null)
    {
        IsOpen = true;
        if(kind is not (ObjectPathKind.Model or ObjectPathKind.SharedGroup) || _paints.Exists(p => p.Path == path))
            return;
        if(_paints.Count >= 8)
        {
            Brio.NotifyInfo("Eight different things is the most. Take one out first.");
            return;
        }
        _paints.Add(new Paint { Kind = kind, Path = path, Name = name, Scale = scale ?? Vector3.One, Bounds = Task.Run(() => _catalog.BoundsOf(path)) });
        if(_tab > 2) // sets, webs and window light don't use the mix: it would start hanging webs instead
        {
            StopClicking();
            _tab = 0;
        }
        _on = true;
        if(MapObjectPicker.Instance is { } picker)
            picker.Picking = false;
        global::Brio.Game.Actor.HoverNamesService.Yoinking = false;
    }

    public override void OnClose()
    {
        _on = _painting = _erasing = HoldsMouse = false;
        _live = null;
        _from = null;
        _spots.Clear();
        _placing = "";
        _folder = null; // the next time gets a folder of its own
    }

    private void OnGPose(bool inGPose)
    {
        if(inGPose)
            return;
        IsOpen = _on = _painting = _erasing = HoldsMouse = false;
        _folder = null;
        _live = null;
        _from = null;
        _spots.Clear();
        _web = null;
        _pieces.Clear();
    }

    /// <summary>Every frame, open or not: a garland you deleted from your list takes its string along.</summary>
    public override void PreOpenCheck()
    {
        if(_pieces.Count > 0)
            _pieces.RemoveAll(p => !p.Object.IsValid);
        if(Decor is not { Webs.Count: > 0 } decor)
            return;
        if(decor.Webs.RemoveAll(w => w.Stroke >= 0 && w.Stroke != _live?.Stroke && !_pieces.Exists(p => p.Stroke == w.Stroke)) > 0)
            decor.Version++;
    }

    public override void Draw()
    {
        ImBrio.BlurWindow();
        HoldsMouse = false;
        _pieces.RemoveAll(p => !p.Object.IsValid);

        if(!_gPose.IsGPosing)
        {
            ImGui.TextWrapped("The brush works in GPose.");
            return;
        }
        int tab = _tab;
        ImBrio.ButtonSelectorStrip("scatter_tabs", new Vector2(ImBrio.GetRemainingWidth(), ImBrio.GetLineHeight()), ref _tab, ["Brush", "Strands", "Rings", "My sets"]);
        int more = _tab - 4;
        if(ImBrio.ButtonSelectorStrip("scatter_tabs_more", new Vector2(ImBrio.GetRemainingWidth(), ImBrio.GetLineHeight()), ref more, ["Webs", "Window light"]))
            _tab = more + 4;
        if(tab != _tab)
        {
            (_live, _from) = (null, null);
            _on &= _tab < 3 && tab < 3;
            _spots.Clear();
        }
        if(_tab == 3)
        {
            DrawSets();
        }
        else if(_tab == 4)
        {
            DrawWebs();
        }
        else if(_tab == 5)
        {
            DrawWindowLight();
        }
        else
        {
            DrawMix();
            ImGui.Spacing();
            DrawPaintButton();
            if(_tab == 0)
                DrawSettings();
            else
                DrawArrangeSettings();
        }

        if(_on && (_tab switch { 3 => _placing.Length > 0, 4 => true, 5 => false, _ => _paints.Count > 0 }) && !global::Brio.Game.World.FlatBackgroundRenderer.IsCapturing)
        {
            try
            {
                if(_tab == 0)
                    Brush();
                else if(_tab == 3)
                    PlaceSet();
                else if(_tab == 4)
                    PlaceWeb();
                else
                    Arrange();
                KeepLive();
            }
            catch(Exception ex)
            {
                Brio.Log.Warning(ex, "[Scatter] The brush stopped working, so it was put down.");
                _on = _painting = _erasing = HoldsMouse = false;
                _live = null;
            }
        }
        else
        {
            _painting = _erasing = false;
            if(!global::Brio.Game.World.FlatBackgroundRenderer.IsCapturing)
                KeepLive();
        }
    }

    // ---------- The window ----------

    private void DrawMix()
    {
        ImBrio.SeparatorText("What to paint with");
        float tile = 52f * ImGuiHelpers.GlobalScale, gap = ImGui.GetStyle().ItemSpacing.X;
        int across = Math.Max(1, (int)((ImGui.GetContentRegionAvail().X + gap) / (tile + gap)));
        int remove = -1;
        for(int i = 0; i < _paints.Count; i++)
        {
            if(i % across != 0)
                ImGui.SameLine();
            var paint = _paints[i];
            var at = ImGui.GetCursorScreenPos();
            if(ImGui.InvisibleButton($"###scatter_paint_{i}", new Vector2(tile)))
                remove = i;
            bool hovered = ImGui.IsItemHovered();
            var draw = ImGui.GetWindowDrawList();
            draw.AddRectFilled(at, at + new Vector2(tile), ImGui.GetColorU32(ImGuiCol.FrameBg), 6f);
            if(_catalog.Picture(paint.Path, out _, out _) is { } picture)
                draw.AddImageRounded(picture.Handle, at, at + new Vector2(tile), Vector2.Zero, Vector2.One, uint.MaxValue, 6f);
            if(hovered)
            {
                draw.AddRect(at, at + new Vector2(tile), ImGui.GetColorU32(ImGuiCol.ButtonHovered), 6f, ImDrawFlags.None, 2f);
                ImGui.SetTooltip($"{paint.Name}\nClick to take it out of the mix.");
            }
        }
        if(remove >= 0)
            _paints.RemoveAt(remove);

        if(_paints.Count == 0)
            ImGui.TextWrapped("Right-click anything in the Catalog and pick Add to Decorate. Two or three things that belong together look the most natural, like two flowers and a leaf.");
        float half = (ImGui.GetContentRegionAvail().X - gap) * 0.5f;
        if(ImGui.Button("Open the Catalog###scatter_catalog", new Vector2(half, 0)))
            UIManager.Instance.ShowOtherPlaces();
        ImGui.SameLine();
        var selected = (_entities.SelectedEntity as WorldObjectEntity)?.GameBgObject;
        bool usable = selected is { IsValid: true } && (selected.Path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase) || selected.Path.EndsWith(".sgb", StringComparison.OrdinalIgnoreCase));
        using(ImRaii.Disabled(!usable))
            if(ImGui.Button("Add the selected one###scatter_selected", new Vector2(half, 0)))
                Add(selected!.Path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase) ? ObjectPathKind.Model : ObjectPathKind.SharedGroup, selected.Path, _entities.SelectedEntity!.FriendlyName, selected.Transform.Scale);
        ImBrio.AttachToolTip("Paints with the object you have selected in your list.");
    }

    private void DrawPaintButton()
    {
        float gap = ImGui.GetStyle().ItemSpacing.X, half = (ImGui.GetContentRegionAvail().X - gap) * 0.5f;
        using(ImRaii.Disabled(_paints.Count == 0))
        using(ImRaii.PushColor(ImGuiCol.Button, new Vector4(0.93f, 0.42f, 0.66f, 0.7f), _on))
            if(ImBrio.Button(_on ? "Done###scatter_on" : _tab == 0 ? "Paint###scatter_on" : "Place###scatter_on", FontAwesomeIcon.PaintBrush, new Vector2(half, 0), "While this is on, the left button decorates.\nHold the right button to look around as usual."))
            {
                _on = !_on;
                if(_on)
                {
                    // One kind of clicking at a time.
                    if(MapObjectPicker.Instance is { } picker)
                        picker.Picking = false;
                    global::Brio.Game.Actor.HoverNamesService.Yoinking = false;
                }
            }
        ImGui.SameLine();
        int last = _pieces.Count == 0 ? -1 : _pieces.Max(p => p.Stroke);
        using(ImRaii.Disabled(last < 0 || _painting || _erasing))
            if(ImBrio.Button("Undo the last###scatter_undo", FontAwesomeIcon.Reply, new Vector2(half, 0), "Takes away the last stroke, strand, ring or row."))
            {
                _live = null;
                Remove(p => p.Stroke == last);
                Unhang(last);
            }

        if(_on && _paints.Count > 0 && _tab == 0)
            ImGui.TextDisabled("Hold left and drag to paint. Shift erases.\nThe mouse wheel changes the size of the circle.");
        ImGui.ProgressBar(_pieces.Count / (float)Most, new Vector2(-1, 0), $"{_pieces.Count} of {Most}");
        ImBrio.AttachToolTip("Each one is a real object in the game. If it gets slow, paint fewer or bigger ones.");
    }

    private void DrawSettings()
    {
        ImBrio.SeparatorText("Brush");
        Slider("###scatter_radius", ref _radius, 0.2f, 8f, "Circle: %.1f m", "How big the circle is.", ImGuiSliderFlags.Logarithmic);
        Slider("###scatter_room", ref _room, 0.05f, 4f, "Room between: %.2f m", "How far apart they stay. Low for a carpet of petals, high for a few loose ones.", ImGuiSliderFlags.Logarithmic);
        ImBrio.SeparatorText("Make each one a little different");
        Slider("###scatter_size", ref _size, 0.1f, 5f, "Size: %.2fx", "1 is as big as it is in the game.", ImGuiSliderFlags.Logarithmic);
        Slider("###scatter_mix", ref _sizeMix, 0f, 0.8f, "Different sizes: %.2f", "0 makes them all the same size.");
        Slider("###scatter_tilt", ref _tilt, 0f, 45f, "Lean: %.0f degrees", "The most any of them tips over. 0 keeps candles straight.");
        Slider("###scatter_slope", ref _slope, 0f, 1f, "Follow slopes: %.2f", "1 lies flat on a hill, like petals. 0 always stands up, like a candle.");
        Slider("###scatter_sink", ref _sink, -0.3f, 0.5f, "Into the ground: %.2f m", "Hides a stem or a flat bottom. Below 0 lifts them up.");
        ImBrio.Checkbox("Leave room around characters###scatter_away", ref _keepAway);
    }

    private static void Slider(string id, ref float value, float min, float max, string format, string tip, ImGuiSliderFlags flags = ImGuiSliderFlags.None)
    {
        ImGui.SetNextItemWidth(-1);
        ImBrio.FillSlider(id, ref value, min, max, format, flags | ImGuiSliderFlags.AlwaysClamp);
        ImBrio.AttachToolTip(tip);
    }

    // ---------- In the world ----------

    private void Brush()
    {
        var io = ImGui.GetIO();
        bool looking = global::Brio.Game.Input.WorldMouse.Looking;
        bool busy = _painting || _erasing;
        if(looking || (!busy && (ImGui.IsWindowHovered(ImGuiHoveredFlags.AnyWindow) || ImGui.IsAnyItemActive())))
        {
            _painting = _erasing = false;
            return;
        }
        HoldsMouse = true;
        float wheel = global::Brio.Game.Input.WorldMouse.TakeWheel();
        if(wheel != 0f)
            _radius = Math.Clamp(_radius * MathF.Pow(1.12f, wheel), 0.2f, 8f);

        if(global::Brio.Game.Input.WorldMouse.LeftPressed)
        {
            _erasing = io.KeyShift;
            _painting = !_erasing;
            _stroke++;
            if(_painting && _pieces.Count >= Most)
                Brio.NotifyInfo($"That's {Most} already, the most the brush makes. Erase a few first (hold Shift).");
        }
        else if(!global::Brio.Game.Input.WorldMouse.LeftDown)
        {
            _painting = _erasing = false;
        }

        if(!UnderMouse(out var center, out _))
            return;
        DrawCircle(center, _erasing || io.KeyShift);
        if(_erasing)
            Remove(p => Flat(p.Spot, center) <= _radius && MathF.Abs(p.Spot.Y - center.Y) < _radius + 1f);
        else if(_painting)
            Scatter(center);
    }

    private static float Flat(Vector3 a, Vector3 b) => Vector2.Distance(new Vector2(a.X, a.Z), new Vector2(b.X, b.Z));

    private static bool UnderMouse(out Vector3 at, out Vector3 up)
    {
        at = default;
        up = Vector3.UnitY;
        var cameras = FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager.Instance();
        var camera = cameras == null ? null : cameras->GetActiveCamera();
        if(camera == null)
            return false;
        var ray = camera->CameraBase.SceneCamera.ScreenPointToRay(ImGui.GetMousePos());
        if(!BGCollisionModule.RaycastMaterialFilter(ray.Origin, ray.Direction, out var hit))
            return false;
        at = hit.Point;
        up = hit.Normal;
        if(Vector3.Dot(up, ray.Direction) > 0f)
            up = -up; // the side you're looking at
        return float.IsFinite(at.X) && Vector3.Distance(at, ray.Origin) < 200f;
    }

    private void DrawCircle(Vector3 center, bool erase)
    {
        const int steps = 36;
        var draw = ImGui.GetBackgroundDrawList();
        uint color = ImGui.GetColorU32(erase ? new Vector4(1f, 0.45f, 0.4f, 0.95f) : new Vector4(1f, 0.62f, 0.84f, 0.95f));
        Vector2? before = null;
        for(int i = 0; i <= steps; i++)
        {
            float a = i % steps * MathF.Tau / steps;
            var spot = center + new Vector3(MathF.Cos(a) * _radius, 0f, MathF.Sin(a) * _radius);
            // Lies on the ground, unless that's far off (over an edge).
            if(global::Brio.Game.Posing.GroundSnap.FloorBelow(spot, 1f, 2f) is { } floor)
                spot.Y = floor + 0.02f;
            if(!_gui.WorldToScreen(spot, out var screen))
            {
                before = null;
                continue;
            }
            if(before is { } from)
            {
                draw.AddLine(from, screen, 0x90000000, 4f * ImGuiHelpers.GlobalScale);
                draw.AddLine(from, screen, color, 2f * ImGuiHelpers.GlobalScale);
            }
            before = screen;
        }
    }

    private void Scatter(Vector3 center)
    {
        int made = 0;
        List<Vector3>? feet = null;
        for(int n = 0; n < Tries && made < PerFrame && _pieces.Count < Most; n++)
        {
            float far = MathF.Sqrt(_random.NextSingle()), angle = _random.NextSingle() * MathF.Tau;
            // Thins out toward the edge, so a stroke has no hard border.
            if(far > 0.6f && _random.NextSingle() < (far - 0.6f) / 0.4f * 0.85f)
                continue;
            var spot = center + new Vector3(MathF.Cos(angle) * far * _radius, 0f, MathF.Sin(angle) * far * _radius);

            var paint = _paints[_random.Next(_paints.Count)];
            if(paint.Bounds is { IsCompleted: false })
                continue; // still being measured
            float size = _size * MathF.Max(0.05f, 1f + (((_random.NextSingle() * 2f) - 1f) * _sizeMix));
            float room = _room * (0.8f + (_random.NextSingle() * 0.5f));
            if(_pieces.Exists(p => Flat(p.Spot, spot) < MathF.Min(room, p.Room) && MathF.Abs(p.Spot.Y - spot.Y) < 1.5f))
                continue;
            if(_keepAway)
            {
                feet ??= [.. Feet()];
                if(feet.Exists(f => Flat(f, spot) < 0.4f && MathF.Abs(f.Y - spot.Y) < 2f))
                    continue;
            }

            if(!BGCollisionModule.RaycastMaterialFilter(spot + new Vector3(0, 1.2f, 0), new Vector3(0, -1, 0), out var hit) || hit.Distance > 1.2f + MathF.Max(1f, _radius))
                continue; // over an edge
            Vector3 ground = hit.Point, up = hit.Normal;
            if(up.Y < 0f)
                up = -up;
            if(!(up.LengthSquared() > 0.5f) || !float.IsFinite(up.X))
                up = Vector3.UnitY;
            up = Vector3.Normalize(up);
            if(up.Y < 0.5f)
                continue; // a wall
            if(Place(paint, ground, up, size, room))
                made++;
        }
    }

    private bool Place(Paint paint, Vector3 ground, Vector3 up, float size, float room)
    {
        float lean = _random.NextSingle() * _tilt * MathHelpers.DegreesToRadians, way = _random.NextSingle() * MathF.Tau;
        var rotation = Quaternion.Normalize(Towards(Vector3.Normalize(Vector3.Lerp(Vector3.UnitY, up, _slope)))
            * Quaternion.CreateFromAxisAngle(new Vector3(MathF.Cos(way), 0f, MathF.Sin(way)), lean)
            * Quaternion.CreateFromAxisAngle(Vector3.UnitY, _random.NextSingle() * MathF.Tau));
        var scale = paint.Scale * size;
        var foot = paint.Bounds is { IsCompletedSuccessfully: true, Result: { } box } ? FootOf(box.Min, box.Max) : Vector3.Zero;
        var transform = new Transform
        {
            Position = ground - Vector3.Transform(foot * scale, rotation) - new Vector3(0f, _sink, 0f),
            Rotation = rotation,
            Scale = scale,
        };
        return Make(paint, transform, ground, room, _stroke) is not null;
    }

    private Piece? Make(Paint paint, Transform transform, Vector3 spot, float room, int stroke)
    {
        if(_folder is not { IsAttached: true })
            _folder = _entities.CreateEntityOnEntityContainer<FolderEntity>("Painted");
        _folder.StartCollapsed |= _folder.Children.Count == 0; // hundreds of rows would bury your list
        if(_objects.SpawnPainted(paint.Kind, paint.Path, paint.Name, transform, _folder) is not { } made)
            return null;
        var piece = new Piece(made, spot, room, stroke);
        _pieces.Add(piece);
        return piece;
    }

    /// <summary>Turns straight up into this direction, the short way.</summary>
    internal static Quaternion Towards(Vector3 up)
    {
        var axis = Vector3.Cross(Vector3.UnitY, up);
        return axis.LengthSquared() < 1e-8f ? Quaternion.Identity
            : Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis), MathF.Acos(Math.Clamp(up.Y, -1f, 1f)));
    }

    /// <summary>
    /// The spot of a model that touches the ground. Usually that's its own zero (roots go below it), but some are
    /// built around their middle, or far away from it.
    /// </summary>
    internal static Vector3 FootOf(Vector3 min, Vector3 max)
    {
        var size = max - min;
        float y = min.Y > size.Y * 0.05f || min.Y < -size.Y * 0.4f ? min.Y : 0f;
        var middle = (min + max) * 0.5f;
        return new Vector3(MathF.Abs(middle.X) > size.X * 0.5f ? middle.X : 0f, y, MathF.Abs(middle.Z) > size.Z * 0.5f ? middle.Z : 0f);
    }

    private IEnumerable<Vector3> Feet()
    {
        var feet = new List<Vector3>();
        foreach(var actor in _entities.TryGetAllActors())
        {
            if(actor.GameObject is not { } go || !go.IsValid())
                continue;
            var native = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)go.Address;
            if(native != null && native->DrawObject != null)
                feet.Add(native->DrawObject->Object.Position);
        }
        return feet;
    }

    private void Remove(Predicate<Piece> which)
    {
        foreach(var piece in _pieces.FindAll(which))
        {
            _objects.RemovePainted(piece.Object);
            _pieces.Remove(piece);
        }
        if(_pieces.Count == 0 && _folder is { IsAttached: true } folder && folder.Children.Count == 0)
        {
            _entities.DetachEntity(folder, true);
            _folder = null;
        }
    }

    public void Dispose()
    {
        HoldsMouse = false;
        _gPose.OnGPoseStateChange -= OnGPose;
        if(Instance == this)
            Instance = null;
    }
}

using Brio.Core;
using Brio.Entities.Core;
using Brio.Entities.WorldObjects;
using Brio.Game.WorldObjects;
using Brio.Game.WorldObjects.Objects;
using Brio.Services.Models;
using Brio.UI.Controls.Stateless;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using MessagePack;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;

namespace Brio.UI.Windows.Specialized;

// Strands, curtains, rings and rows out of the same mix, and sets you saved.
public unsafe partial class ScatterBrushWindow
{
    private enum Shape { Strand, Curtain, Ring, Row }
    private const int MostInOne = 150;

    /// <summary>The one you placed last. It follows the sliders until you start another.</summary>
    private sealed class Arrangement
    {
        public required Shape Shape;
        public Vector3 A, B, Front;
        public bool AOnFloor, BOnFloor;
        public int Seed, Stroke;
        public readonly List<(Piece Piece, Paint Paint)> Made = [];
        public object? Settings;
        public bool Growing = true;
    }

    private static readonly string[] s_faceNames = ["As they are", "Facing the camera", "Upside down"];
    private int _tab;
    private bool _curtain, _row, _keepGoing, _spin = true;
    private float _between = 0.18f, _sag = 0.35f, _lift = 2.2f, _columns = 0.25f, _drop = 1.2f, _ring = 1.2f;
    private int _face = 1;
    private (Vector3 At, bool Floor)? _from;
    private Arrangement? _live;

    private Shape Chosen => _tab == 1 ? (_curtain ? Shape.Curtain : Shape.Strand) : _row ? Shape.Row : Shape.Ring;

    private void DrawArrangeSettings()
    {
        if(_tab == 1)
        {
            if(ImGui.RadioButton("Strand###arr_strand", !_curtain)) _curtain = false;
            ImBrio.AttachToolTip("Hangs between two spots, like a garland or string lights.");
            ImGui.SameLine();
            if(ImGui.RadioButton("Curtain###arr_curtain", _curtain)) _curtain = true;
            ImBrio.AttachToolTip("Many strings hanging straight down from a line, like the flowers of a tiki hut.");
        }
        else
        {
            if(ImGui.RadioButton("Ring###arr_ring", !_row)) _row = false;
            ImGui.SameLine();
            if(ImGui.RadioButton("Row###arr_row", _row)) _row = true;
        }

        var shape = Chosen;
        ImGui.TextWrapped(!_on || _paints.Count == 0 ? "Add something to the mix and press Place."
            : shape == Shape.Ring ? "Click where the middle goes. Then play with the sliders."
            : _from is null ? "Click where it begins. Walls, beams and the ground all work." : "Now click where it ends.");
        if(_from is not null)
        {
            ImGui.SameLine();
            if(ImGui.SmallButton("Cancel###arr_cancel"))
                _from = null;
        }
        Slider("###arr_between", ref _between, 0.03f, 3f, "Between them: %.2f m", "The mouse wheel changes this too.", ImGuiSliderFlags.Logarithmic);
        if(shape == Shape.Ring)
            Slider("###arr_ring", ref _ring, 0.2f, 15f, "Ring: %.2f m from the middle", "How big the ring is.", ImGuiSliderFlags.Logarithmic);
        if(shape is Shape.Strand or Shape.Curtain)
        {
            Slider("###arr_sag", ref _sag, 0f, 3f, "Sag: %.2f m", "How far the middle hangs down.");
            Slider("###arr_lift", ref _lift, 0f, 8f, "Height over the ground: %.2f m", "Only for ends you clicked on the ground. Ends on a wall or beam stay right there.");
            ImBrio.Checkbox("Show the string###arr_string", ref _string);
            ImBrio.AttachToolTip("Draws the string they hang on.");
            if(_string)
            {
                ImGui.SameLine();
                ImGui.ColorEdit4("###arr_string_color", ref _stringColor, ImGuiColorEditFlags.NoInputs);
                float mm = _stringThick * 1000f;
                Slider("###arr_string_thick", ref mm, 0.5f, 30f, "String: %.1f mm", "How thick the string is.", ImGuiSliderFlags.Logarithmic);
                _stringThick = mm / 1000f;
            }
        }
        if(shape == Shape.Curtain)
        {
            Slider("###arr_columns", ref _columns, 0.05f, 2f, "Between the strings: %.2f m", "Room from one hanging string to the next.", ImGuiSliderFlags.Logarithmic);
            Slider("###arr_drop", ref _drop, 0.1f, 5f, "Length: %.2f m", "How long the strings are. Each one ends a little differently.");
        }

        ImBrio.SeparatorText("Each one");
        ImGui.SetNextItemWidth(-1);
        if(ImGui.BeginCombo("###arr_face", s_faceNames[_face]))
        {
            for(int i = 0; i < s_faceNames.Length; i++)
                if(ImGui.Selectable(s_faceNames[i], i == _face))
                    _face = i;
            ImGui.EndCombo();
        }
        ImBrio.AttachToolTip("Flowers on a strand look best facing the camera. Candles and lanterns stay as they are.");
        ImBrio.Checkbox("Turn each one differently###arr_spin", ref _spin);
        Slider("###arr_size", ref _size, 0.1f, 5f, "Size: %.2fx", "1 is as big as it is in the game.", ImGuiSliderFlags.Logarithmic);
        Slider("###arr_mix", ref _sizeMix, 0f, 0.8f, "Different sizes: %.2f", "0 makes them all the same size.");
        Slider("###arr_tilt", ref _tilt, 0f, 45f, "Lean: %.0f degrees", "The most any of them tips over.");
        if(shape != Shape.Ring)
        {
            ImBrio.Checkbox("Keep going from the last end###arr_on", ref _keepGoing);
            ImBrio.AttachToolTip("Every click adds the next piece, so you can go all around a room.");
        }
        if(_live is { Growing: false } live && live.Made.Count >= MostInOne)
            ImGui.TextDisabled($"{MostInOne} is the most for one. Put more room between them to make it longer.");
    }

    private void Arrange()
    {
        bool looking = global::Brio.Game.Input.WorldMouse.Looking;
        if(looking || ImGui.IsWindowHovered(ImGuiHoveredFlags.AnyWindow) || ImGui.IsAnyItemActive())
            return;
        HoldsMouse = true;
        float wheel = global::Brio.Game.Input.WorldMouse.TakeWheel();
        if(wheel != 0f)
            _between = Math.Clamp(_between * MathF.Pow(1.08f, wheel), 0.03f, 3f);
        if(!UnderMouse(out var at, out var up))
            return;
        bool floor = up.Y > 0.6f, hangs = _tab == 1;
        Marker(hangs && floor ? at + new Vector3(0, _lift, 0) : at, at);
        if(_from is { } from)
        {
            var draw = ImGui.GetBackgroundDrawList();
            if(_gui.WorldToScreen(hangs && from.Floor ? from.At + new Vector3(0, _lift, 0) : from.At, out var a) && _gui.WorldToScreen(hangs && floor ? at + new Vector3(0, _lift, 0) : at, out var b))
                draw.AddLine(a, b, 0xD0D69EFF, 2f * ImGuiHelpers.GlobalScale);
        }
        if(!global::Brio.Game.Input.WorldMouse.LeftPressed)
            return;

        var shape = Chosen;
        if(shape != Shape.Ring && _from is null)
        {
            _from = (at, floor);
            return;
        }
        var start = _from ?? (at, floor);
        if(shape != Shape.Ring && Vector3.Distance(start.Item1, at) < 0.05f)
            return;
        var eye = global::Brio.Game.Camera.VirtualCameraManager.Instance?.CurrentCamera?.ViewPosition ?? (at + Vector3.UnitZ);
        _live = new Arrangement
        {
            Shape = shape, A = start.Item1, AOnFloor = start.Item2, B = at, BOnFloor = floor,
            Front = FrontOf(shape, start.Item1, at, eye), Seed = _random.Next(), Stroke = ++_stroke,
        };
        _from = shape != Shape.Ring && _keepGoing ? (at, floor) : null;
    }

    private void Marker(Vector3 at, Vector3 below)
    {
        var draw = ImGui.GetBackgroundDrawList();
        if(!_gui.WorldToScreen(at, out var spot))
            return;
        if(at != below && _gui.WorldToScreen(below, out var foot))
            draw.AddLine(spot, foot, 0x80D69EFF, 1.5f * ImGuiHelpers.GlobalScale);
        draw.AddCircleFilled(spot, 6f * ImGuiHelpers.GlobalScale, 0xF0D69EFF);
        draw.AddCircle(spot, 6f * ImGuiHelpers.GlobalScale, 0xC0000000, 0, 1.5f * ImGuiHelpers.GlobalScale);
    }

    /// <summary>The level direction across the line, on the camera's side.</summary>
    internal static Vector3 FrontDirection(Vector3 a, Vector3 b, Vector3 eye)
    {
        var toEye = eye - ((a + b) * 0.5f);
        toEye.Y = 0f;
        var across = new Vector3(b.Z - a.Z, 0f, a.X - b.X);
        if(across.LengthSquared() < 1e-4f)
            across = toEye;
        if(across.LengthSquared() < 1e-6f)
            return Vector3.UnitZ;
        across = Vector3.Normalize(across);
        return Vector3.Dot(across, toEye) < 0f ? -across : across;
    }
    private static Vector3 FrontOf(Shape shape, Vector3 a, Vector3 b, Vector3 eye) => shape == Shape.Ring ? FrontDirection(a, a, eye) : FrontDirection(a, b, eye);

    /// <summary>Spots along a hanging line, evenly spaced along the line itself.</summary>
    internal static List<Vector3> Hanging(Vector3 a, Vector3 b, float sag, float between, int most)
    {
        const int fine = 96;
        Vector3 At(float t) => Vector3.Lerp(a, b, t) - new Vector3(0f, sag * 4f * t * (1f - t), 0f);
        var far = new float[fine + 1];
        for(int i = 1; i <= fine; i++)
            far[i] = far[i - 1] + Vector3.Distance(At((i - 1) / (float)fine), At(i / (float)fine));
        int count = Math.Clamp((int)MathF.Round(far[fine] / MathF.Max(0.01f, between)) + 1, 2, Math.Max(2, most));
        var spots = new List<Vector3>(count);
        for(int n = 0, i = 1; n < count; n++)
        {
            float want = count * between > far[fine] * 0.98f ? far[fine] * n / (count - 1) : between * n;
            while(i < fine && far[i] < want)
                i++;
            float step = far[i] - far[i - 1];
            spots.Add(At((i - 1 + (step > 1e-6f ? Math.Clamp((want - far[i - 1]) / step, 0f, 1f) : 0f)) / fine));
        }
        return spots;
    }

    private List<Vector3> SpotsOf(Arrangement live, int most)
    {
        var spots = new List<Vector3>();
        var a = live.A + new Vector3(0f, live.AOnFloor ? _lift : 0f, 0f);
        var b = live.B + new Vector3(0f, live.BOnFloor ? _lift : 0f, 0f);
        switch(live.Shape)
        {
            case Shape.Strand:
                return Hanging(a, b, _sag, _between, most);
            case Shape.Curtain:
                var tops = Hanging(a, b, _sag, _columns, most);
                for(int c = 0; c < tops.Count; c++)
                {
                    float length = _drop * (0.78f + (0.22f * new Random(live.Seed + (c * 31)).NextSingle()));
                    for(float down = 0f; down <= length && spots.Count < most; down += MathF.Max(0.02f, _between))
                        spots.Add(tops[c] - new Vector3(0f, down, 0f));
                }
                return spots;
            case Shape.Row:
                spots = Hanging(live.A, live.B, 0f, _between, most);
                break;
            default:
                int count = Math.Clamp((int)MathF.Round(MathF.Tau * _ring / MathF.Max(0.02f, _between)), 3, Math.Max(3, most));
                for(int i = 0; i < count; i++)
                    spots.Add(live.A + (Vector3.Transform(live.Front, Quaternion.CreateFromAxisAngle(Vector3.UnitY, i * MathF.Tau / count)) * _ring));
                break;
        }
        // These stand on the ground, step for step.
        for(int i = 0; i < spots.Count; i++)
            if(global::Brio.Game.Posing.GroundSnap.FloorBelow(spots[i], 1.2f, 3f) is { } floor)
                spots[i] = spots[i] with { Y = floor };
        return spots;
    }

    /// <summary>Every frame: the last one keeps up with the sliders. New pieces come a few at a time, so there's no hitch.</summary>
    private void KeepLive()
    {
        if(_live is not { } live)
            return;
        if(_paints.Count == 0 || live.Made.Exists(m => !m.Piece.Object.IsValid))
        {
            _live = null; // you took something out of it by hand: it's yours now
            return;
        }
        var settings = (_between, _sag, _lift, _columns, _drop, _ring, (_face, _spin, _size, _sizeMix, _tilt, string.Join("|", _paints.Select(p => p.Path)), (_string, _stringThick, _stringColor)));
        if(!live.Growing && settings.Equals(live.Settings))
            return;
        if(_paints.Exists(p => p.Bounds is { IsCompleted: false }))
            return; // still being measured
        bool changed = !settings.Equals(live.Settings);
        live.Settings = settings;
        int most = Math.Min(MostInOne, Most - _pieces.Count + live.Made.Count);
        if(most <= 0)
        {
            Brio.NotifyInfo($"That's {Most} already, the most there can be. Erase a few first.");
            Unhang(live.Stroke);
            _live = null;
            return;
        }
        if(changed)
            HangString(live, most);

        var spots = SpotsOf(live, most);
        for(int i = live.Made.Count - 1; i >= 0; i--)
        {
            if(i < spots.Count && live.Made[i].Paint == _paints[i % _paints.Count])
                continue;
            // Another mix, or fewer of them: from here on they're made again.
            for(int k = live.Made.Count - 1; k >= i; k--)
            {
                _objects.RemovePainted(live.Made[k].Piece.Object);
                _pieces.Remove(live.Made[k].Piece);
                live.Made.RemoveAt(k);
            }
        }
        for(int i = 0; changed && i < live.Made.Count; i++)
        {
            var (piece, paint) = live.Made[i];
            var transform = Pose(live, paint, spots[i], i);
            piece.Spot = spots[i];
            piece.Object.OriginalTransform = transform;
            piece.Object.SetTransform(transform);
        }
        for(int made = 0; made < 6 && live.Made.Count < spots.Count; made++)
        {
            int i = live.Made.Count;
            var paint = _paints[i % _paints.Count];
            if(Make(paint, Pose(live, paint, spots[i], i), spots[i], 0f, live.Stroke) is not { } piece)
            {
                Brio.NotifyError($"{paint.Name} couldn't be spawned.");
                _live = null;
                return;
            }
            live.Made.Add((piece, paint));
        }
        live.Growing = live.Made.Count < spots.Count;
    }

    private Transform Pose(Arrangement live, Paint paint, Vector3 spot, int index)
    {
        var random = new Random(live.Seed + (index * 7919)); // the same one looks the same while you move a slider
        float size = _size * MathF.Max(0.05f, 1f + (((random.NextSingle() * 2f) - 1f) * _sizeMix));
        float lean = random.NextSingle() * _tilt * MathHelpers.DegreesToRadians, way = random.NextSingle() * MathF.Tau, turn = random.NextSingle() * MathF.Tau;
        var front = live.Front;
        if(live.Shape == Shape.Ring) // toward the middle
        {
            front = (live.A - spot) with { Y = 0f };
            front = front.LengthSquared() < 1e-6f ? live.Front : Vector3.Normalize(front);
        }
        var standing = _face switch
        {
            1 when live.Shape is Shape.Strand or Shape.Curtain => Towards(front),
            2 => Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI),
            _ => Quaternion.Identity,
        };
        bool upright = standing == Quaternion.Identity;
        var rotation = Quaternion.Normalize(standing
            * Quaternion.CreateFromAxisAngle(new Vector3(MathF.Cos(way), 0f, MathF.Sin(way)), lean)
            * Quaternion.CreateFromAxisAngle(Vector3.UnitY, _spin ? turn : upright ? MathF.Atan2(front.X, front.Z) : 0f));
        var scale = paint.Scale * size;
        // On a string they hang by their middle, on the ground they stand on their foot.
        var hold = paint.Bounds is not { IsCompletedSuccessfully: true, Result: { } box } ? Vector3.Zero
            : live.Shape is Shape.Strand or Shape.Curtain ? (box.Min + box.Max) * 0.5f : FootOf(box.Min, box.Max);
        return new Transform { Position = spot - Vector3.Transform(hold * scale, rotation), Rotation = rotation, Scale = scale };
    }

    // ---------- Sets ----------

    private string _setName = "", _placing = "";
    private float _setTurn;
    private List<string>? _sets;
    private string SetFolder => Path.Combine(_plugin.ConfigDirectory.FullName, "Data", "Sets");

    private void DrawSets()
    {
        _sets ??= Directory.Exists(SetFolder) ? [.. Directory.GetFiles(SetFolder, "*.set").Select(f => Path.GetFileNameWithoutExtension(f)).Order(StringComparer.OrdinalIgnoreCase)] : [];
        ImGui.TextWrapped("Save a group of objects and drop it into any scene. Select them in your list first (Shift+click takes everything in between).");
        var picked = _entities.SelectedEntities.Select(id => _entities.GetEntity(id)).OfType<WorldObjectEntity>().Where(e => e.GameBgObject is { IsValid: true } and not MapObject).ToList();
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("###set_name", "Name of the set", ref _setName, 60);
        using(ImRaii.Disabled(picked.Count == 0 || string.IsNullOrWhiteSpace(_setName)))
            if(ImBrio.Button($"Save the {picked.Count} selected###set_save", FontAwesomeIcon.Save, new Vector2(-1, 0), "Saves over a set with the same name."))
                SaveSet(picked);
        var painted = _folder is { IsAttached: true } ? _folder.Children.OfType<WorldObjectEntity>().Where(e => e.GameBgObject.IsValid).ToList() : [];
        using(ImRaii.Disabled(painted.Count == 0 || string.IsNullOrWhiteSpace(_setName)))
            if(ImBrio.Button("Save everything in the Painted folder###set_painted", FontAwesomeIcon.Folder, new Vector2(-1, 0), "All you painted, strung and lined up since this window opened."))
                SaveSet(painted);

        ImBrio.SeparatorText("Your sets");
        if(_sets.Count == 0)
            ImGui.TextDisabled("None yet.");
        foreach(var name in _sets)
        {
            using var id = ImRaii.PushId(name);
            if(ImBrio.HoldButton("set_delete", "", FontAwesomeIcon.Trash, 1f, new Vector2(26 * ImGuiHelpers.GlobalScale, 0), tooltip: "[HOLD]\nDelete this set", onlyIcon: true))
            {
                try { File.Delete(Path.Combine(SetFolder, $"{name}.set")); }
                catch(Exception ex) { Brio.Log.Warning(ex, "[Decorate] Couldn't delete a set."); }
                if(_placing == name)
                    _placing = "";
                _sets = null;
                return;
            }
            ImGui.SameLine();
            if(ImGui.Selectable(name, name == _placing))
            {
                _placing = name == _placing ? "" : name;
                _on = _placing.Length > 0;
            }
        }
        if(_placing.Length == 0)
            return;
        Slider("###set_turn", ref _setTurn, -180f, 180f, "Turned: %.0f degrees", "Which way it faces. The mouse wheel turns it too.");
        ImGui.TextWrapped("Click on the ground to put it there. Every one gets a folder of its own, so taking it away again is one click.");
    }

    private void SaveSet(List<WorldObjectEntity> things)
    {
        try
        {
            var spots = things.ConvertAll(t => t.GameBgObject.Transform.Position);
            var anchor = new Vector3(spots.Average(s => s.X), spots.Min(s => s.Y), spots.Average(s => s.Z));
            Directory.CreateDirectory(SetFolder);
            var name = SafeFile.Name(_setName.Trim(), "Set");
            SafeFile.Write(Path.Combine(SetFolder, $"{name}.set"), MessagePackSerializer.Serialize(things.ConvertAll(t =>
            {
                var dto = WorldObjectDTO.ToDTO(t, anchor);
                dto.HeldBy = null; // a set stands on its own
                return dto;
            })));
            Brio.PopToast($"Saved \"{name}\" with {things.Count} objects.", "BillyBrio");
            _sets = null;
            _setName = "";
        }
        catch(Exception ex)
        {
            Brio.Log.Error(ex, "[Decorate] Couldn't save a set.");
            Brio.NotifyError($"The set was NOT saved: {ex.Message}");
        }
    }

    private void PlaceSet()
    {
        if(global::Brio.Game.Input.WorldMouse.Looking || ImGui.IsWindowHovered(ImGuiHoveredFlags.AnyWindow) || ImGui.IsAnyItemActive())
            return;
        HoldsMouse = true;
        if(global::Brio.Game.Input.WorldMouse.TakeWheel() is var wheel && wheel != 0f)
            _setTurn = MathF.IEEERemainder(_setTurn + (wheel * 15f), 360f);
        if(!UnderMouse(out var at, out _))
            return;
        var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, _setTurn * MathHelpers.DegreesToRadians);
        Marker(at + (Vector3.Transform(Vector3.UnitZ, turn) * 0.5f), at); // the little line shows its front
        if(!global::Brio.Game.Input.WorldMouse.LeftPressed)
            return;
        try
        {
            var things = MessagePackSerializer.Deserialize<List<WorldObjectDTO>>(File.ReadAllBytes(Path.Combine(SetFolder, $"{_placing}.set")));
            var folder = _entities.CreateEntityOnEntityContainer<FolderEntity>(_placing);
            folder.StartCollapsed = true;
            foreach(var thing in things)
            {
                thing.RelativePosition = Vector3.Transform(thing.RelativePosition, turn);
                var transform = thing.Transform;
                transform.Rotation = Quaternion.Normalize(turn * transform.Rotation);
                thing.Transform = transform;
                _objects.SpawnFromDTO(thing, at, folder);
            }
        }
        catch(Exception ex)
        {
            Brio.Log.Error(ex, "[Decorate] Couldn't read a set.");
            Brio.NotifyError($"\"{_placing}\" couldn't be opened.");
            _placing = "";
        }
    }
}

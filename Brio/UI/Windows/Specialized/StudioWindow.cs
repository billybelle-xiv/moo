using Brio.Capabilities.Posing;
using Brio.Core;
using Brio.Entities;
using Brio.Entities.Actor;
using Brio.Entities.WorldObjects;
using Brio.Files;
using Brio.Game.GPose;
using Brio.Game.Posing;
using Brio.Game.World;
using Brio.Game.WorldObjects;
using Brio.Game.WorldObjects.Objects;
using Brio.Resources.Extra;
using Brio.UI.Controls.Stateless;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;

namespace Brio.UI.Windows.Specialized;

/// <summary>BillyBrio: Quick studio. Hands, things to hold, poses for two, moods and sparkling eyes.</summary>
public unsafe class StudioWindow : Window, IDisposable
{
    public static StudioWindow? Instance { get; private set; }

    private readonly GPoseService _gPose;
    private readonly EntityManager _entities;
    private readonly WorldCatalog _catalog;
    private readonly Moods _moods;
    private readonly string _coupleFolder;
    private int _tab;
    private ActorEntity? _who;

    public StudioWindow(GPoseService gPose, EntityManager entities, WorldCatalog catalog, LightingService lighting, EnvironmentService environment, TimeService time, Dalamud.Plugin.IDalamudPluginInterface plugin)
        : base("Quick studio###billybrio_studio_window", ImGuiWindowFlags.NoCollapse)
    {
        Instance = this;
        Namespace = "billybrio_studio_namespace";
        _gPose = gPose;
        _entities = entities;
        _catalog = catalog;
        _moods = new Moods(lighting, environment, time, entities);
        _coupleFolder = Path.Combine(plugin.ConfigDirectory.FullName, "Data", "Couples");
        Size = new Vector2(360, 540);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(290, 260), MaximumSize = new Vector2(800, 1400) };
        AllowBackgroundBlur = false;
        _gPose.OnGPoseStateChange += OnGPose;
    }

    public void Show(int tab)
    {
        _tab = tab;
        IsOpen = true;
    }

    private void OnGPose(bool inGPose)
    {
        if(inGPose)
            return;
        IsOpen = false;
        _who = _first = _second = null;
        _lastSelected = null;
        _holding = null;
        _placed = null;
        _shape = null;
        _handNow.Clear();
        _moods.Forget();
        _note = "";
    }

    public override void Draw()
    {
        ImBrio.BlurWindow();
        if(!_gPose.IsGPosing)
        {
            ImGui.TextWrapped("This works in GPose.");
            return;
        }
        ImBrio.ButtonSelectorStrip("studio_tabs", new Vector2(ImBrio.GetRemainingWidth(), ImBrio.GetLineHeight()), ref _tab, ["Hands", "Hold", "Couples", "Moods", "Eyes"]);
        ImGui.Spacing();
        switch(_tab)
        {
            case 0: DrawHands(); break;
            case 1: DrawHold(); break;
            case 2: DrawCouples(); break;
            case 3: DrawMoods(); break;
            default: DrawEyes(); break;
        }
    }

    // ---------- Shared ----------

    private static bool Slider(string id, ref float value, float min, float max, string format, string tip, ImGuiSliderFlags flags = ImGuiSliderFlags.None)
    {
        ImGui.SetNextItemWidth(-1);
        bool changed = ImBrio.FillSlider(id, ref value, min, max, format, flags | ImGuiSliderFlags.AlwaysClamp);
        ImBrio.AttachToolTip(tip);
        return changed;
    }

    private static bool Here(ActorEntity? actor) => actor is { IsAttached: true } && actor.GameObject.Address != 0 && actor.TryGetCapability<PosingCapability>(out _);

    /// <summary>Whoever you select in your list; pick someone else here if you like.</summary>
    private ActorEntity? Who(string id)
    {
        var actors = _moods.Actors.Where(Here).ToList();
        var selected = _entities.SelectedEntity;
        if(!ReferenceEquals(selected, _lastSelected) && selected is ActorEntity actor && Here(actor))
            _who = actor;
        _lastSelected = selected;
        if(!Here(_who) || !actors.Contains(_who!))
            _who = actors.FirstOrDefault();
        Pick(id, "Character", actors, ref _who);
        return _who;
    }
    private Entities.Core.Entity? _lastSelected;

    private static void Pick(string id, string label, List<ActorEntity> actors, ref ActorEntity? who)
    {
        ImGui.SetNextItemWidth(-ImGui.CalcTextSize(label).X - ImGui.GetStyle().ItemInnerSpacing.X);
        if(ImGui.BeginCombo($"{label}###{id}", who?.FriendlyName ?? "Nobody"))
        {
            for(int i = 0; i < actors.Count; i++)
                if(ImGui.Selectable($"{actors[i].FriendlyName}###{id}_{i}", ReferenceEquals(actors[i], who)))
                    who = actors[i];
            ImGui.EndCombo();
        }
    }

    private static Vector3 Eye => global::Brio.Game.Camera.VirtualCameraManager.Instance?.CurrentCamera?.ViewPosition ?? Vector3.Zero;

    // ---------- Hands ----------

    private HandShelf.Shape? _shape;
    private float _tight = 1f, _spread, _uneven = 0.15f;
    private int _side = 1, _seed = 1;
    private readonly Dictionary<bool, (ActorEntity Who, Dictionary<string, Quaternion> Fingers, long At)> _handNow = [];
    private static readonly List<Vector3[]>[] s_pictures = [.. HandShelf.Shapes.Select(HandShelf.Joints)];

    private void DrawHands()
    {
        var who = Who("hand_who");
        ImBrio.ButtonSelectorStrip("hand_side", new Vector2(ImBrio.GetRemainingWidth(), ImBrio.GetLineHeight()), ref _side, ["Left hand", "Right hand", "Both"]);
        ImGui.Spacing();
        if(who is null)
        {
            ImGui.TextWrapped("Add a character first.");
            return;
        }

        float gap = ImGui.GetStyle().ItemSpacing.X, wide = ImGui.GetContentRegionAvail().X;
        int across = Math.Max(3, (int)((wide + gap) / ((72f * ImGuiHelpers.GlobalScale) + gap)));
        var tile = new Vector2((wide - (gap * (across - 1))) / across);
        tile.Y = tile.X + ImGui.GetTextLineHeight();
        for(int i = 0; i < HandShelf.Shapes.Length; i++)
        {
            if(i % across != 0)
                ImGui.SameLine();
            var at = ImGui.GetCursorScreenPos();
            if(ImGui.InvisibleButton($"###hand_{i}", tile))
            {
                _shape = HandShelf.Shapes[i];
                _tight = 1f;
                _seed = Random.Shared.Next();
                Shape(who, true);
            }
            DrawHand(at, tile, i, ImGui.IsItemHovered(), ReferenceEquals(_shape, HandShelf.Shapes[i]), _side == 0);
        }

        ImBrio.SeparatorText(_shape is null ? "Click a hand" : _shape.Name);
        using var off = ImRaii.Disabled(_shape is null);
        bool moved = Slider("###hand_tight", ref _tight, 0f, 1.25f, "Tightness: %.2f", "0 is a relaxed hand, 1 is the picture."), done = ImGui.IsItemDeactivatedAfterEdit();
        moved |= Slider("###hand_spread", ref _spread, -1f, 1.5f, "Fingers apart: %.2f", "Opens the fingers like a fan, or closes them.");
        done |= ImGui.IsItemDeactivatedAfterEdit();
        moved |= Slider("###hand_uneven", ref _uneven, 0f, 1f, "Uneven: %.2f", "Every finger does its own thing a little, like a real hand.");
        done |= ImGui.IsItemDeactivatedAfterEdit();
        if((moved || done) && _shape is not null)
            Shape(who, done);
        ImGui.TextDisabled("Ctrl+Z undoes. Locked bones don't move.");
    }

    private void Shape(ActorEntity who, bool finish)
    {
        if(_shape is not { } shape || !who.TryGetCapability<PosingCapability>(out var pose))
            return;
        if(_side != 0)
            One(true);
        if(_side != 1)
            One(false);
        if(finish)
            pose.Snapshot(false, false);

        void One(bool right)
        {
            // While a slider moves, what the bones report is one step behind.
            var had = _handNow.TryGetValue(right, out var last) && ReferenceEquals(last.Who, who) && Environment.TickCount64 - last.At < 200 ? last.Fingers : null;
            _handNow[right] = (who, HandShelf.Apply(pose, right, shape, _tight, _spread, _uneven, right ? _seed : _seed + 1, had), Environment.TickCount64);
        }
    }

    private static void DrawHand(Vector2 at, Vector2 tile, int index, bool hovered, bool chosen, bool left)
    {
        var draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(at, at + tile, ImGui.GetColorU32(hovered ? ImGuiCol.FrameBgHovered : ImGuiCol.FrameBg), 6f);
        if(chosen)
            draw.AddRect(at, at + tile, 0xFFD69EFF, 6f, ImDrawFlags.None, 2f);
        string name = HandShelf.Shapes[index].Name;
        float line = ImGui.GetTextLineHeight(), text = ImGui.CalcTextSize(name).X;
        draw.PushClipRect(at, at + tile, true);
        draw.AddText(at + new Vector2(MathF.Max(2f, (tile.X - text) * 0.5f), tile.Y - line - 2f), ImGui.GetColorU32(ImGuiCol.Text), name);

        float size = (tile.Y - line) / 0.235f;
        var wrist = at + new Vector2(tile.X * 0.5f, tile.Y - line - 6f);
        const float view = 0.35f; // a little from the side, so bent fingers show
        Vector3 See(Vector3 p)
        {
            float x = (p.X * MathF.Cos(view)) + (p.Z * MathF.Sin(view)), z = (p.Z * MathF.Cos(view)) - (p.X * MathF.Sin(view));
            return new Vector3(wrist.X + ((left ? -x : x) * size), wrist.Y - (p.Y * size), z);
        }
        static uint Skin(float z)
        {
            float c = Math.Clamp(0.80f + (z * 5f), 0.5f, 1f);
            return ImGui.ColorConvertFloat4ToU32(new Vector4(c, c * 0.80f, c * 0.76f, 1f));
        }
        const uint edge = 0xFF3C3C5A;
        var fingers = s_pictures[index];
        var parts = new List<(float Z, Vector3 A, Vector3 B, float Wide)>();
        for(int f = 0; f < 5; f++)
        {
            float thick = (f == 4 ? 0.0145f : 0.0175f) * size;
            if(f == 0)
            {
                Vector3 a = See(new Vector3(0.012f, 0.03f, 0f)), b = See(fingers[0][0]);
                parts.Add(((a.Z + b.Z) * 0.5f, a, b, thick));
            }
            for(int j = 1; j < fingers[f].Length; j++)
            {
                Vector3 a = See(fingers[f][j - 1]), b = See(fingers[f][j]);
                parts.Add(((a.Z + b.Z) * 0.5f, a, b, thick));
            }
        }
        Vector3[] palm = [See(new(0.026f, 0.005f, 0f)), See(fingers[1][0]), See(fingers[2][0]), See(fingers[3][0]), See(fingers[4][0]), See(new(-0.026f, 0.005f, 0f))];
        parts.Add((palm.Average(p => p.Z), default, default, 0f));
        Span<Vector2> outline = stackalloc Vector2[palm.Length];
        foreach(var (z, a, b, thick) in parts.OrderBy(p => p.Z))
        {
            if(thick == 0f)
            {
                for(int i = 0; i < palm.Length; i++)
                    outline[i] = new Vector2(palm[i].X, palm[i].Y);
                fixed(Vector2* points = outline)
                {
                    draw.AddConvexPolyFilled(points, palm.Length, Skin(z));
                    draw.AddPolyline(points, palm.Length, edge, ImDrawFlags.Closed, 1.5f);
                }
                continue;
            }
            Vector2 from = new(a.X, a.Y), to = new(b.X, b.Y);
            for(int layer = 0; layer < 2; layer++)
            {
                float w = layer == 0 ? thick + 3f : thick;
                uint color = layer == 0 ? edge : Skin(z);
                draw.AddLine(from, to, color, w);
                draw.AddCircleFilled(from, w * 0.5f, color);
                draw.AddCircleFilled(to, w * 0.5f, color);
            }
        }
        draw.PopClipRect();
    }

    // ---------- Hold ----------

    private bool _holdRight = true, _closeFingers = true;
    private float _along = 0.5f, _roll;
    private bool _flip;
    private IWorldObject? _holding;
    private Task<(Vector3 Min, Vector3 Max)?>? _measure;
    private string _measured = "";

    private void DrawHold()
    {
        var who = Who("hold_who");
        int side = _holdRight ? 1 : 0;
        if(ImBrio.ButtonSelectorStrip("hold_side", new Vector2(ImBrio.GetRemainingWidth(), ImBrio.GetLineHeight()), ref side, ["Left hand", "Right hand"]))
            _holdRight = side == 1;
        ImGui.Spacing();
        var thing = (_entities.SelectedEntity as WorldObjectEntity)?.GameBgObject;
        if(thing is not { IsValid: true } or MapObject || who is null)
        {
            ImGui.TextWrapped("Select an object or a prop in your list, then come back here. It goes into the hand and stays there, however you pose.");
            return;
        }
        if(_measured != thing.Path)
        {
            string path = _measured = thing.Path;
            _measure = path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".sgb", StringComparison.OrdinalIgnoreCase) ? Task.Run(() => _catalog.BoundsOf(path)) : null;
        }
        if(!ReferenceEquals(_holding, thing))
        {
            _holding = thing;
            (_along, _roll, _flip) = (0.5f, 0f, false);
            if(HeldObjects.Get(thing) is { } known)
            {
                _holdRight = known.Right;
                if(known.Grip is { } grip) // its own sliders: the first touch made it jump back to the middle
                    (_along, _roll, _flip) = (grip.X, grip.Y, grip.Z > 0.5f);
            }
        }
        ImGui.TextWrapped($"Selected: {_entities.SelectedEntity!.FriendlyName}");
        var hold = HeldObjects.Get(thing);
        float half = (ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ItemSpacing.X) * 0.5f;
        bool measuring = _measure is { IsCompleted: false };
        using(ImRaii.Disabled(measuring))
            if(ImBrio.Button(hold is null ? "Hold it###hold_on" : "Hold it again###hold_on", FontAwesomeIcon.HandHolding, new Vector2(half, 0), "Puts it into the palm. From there you can move and turn it as usual, and it keeps that place in the hand."))
            {
                Grab(thing, who, _closeFingers);
                Remember();
            }
        ImGui.SameLine();
        using(ImRaii.Disabled(hold is null))
            if(ImBrio.Button("Let go###hold_off", FontAwesomeIcon.HandPaper, new Vector2(half, 0), "It stays where it is, but no longer follows the hand."))
                HeldObjects.LetGo(thing);
        ImBrio.Checkbox("Close the fingers around it###hold_close", ref _closeFingers);
        ImBrio.AttachToolTip("Picks a grip that fits how thick it is.");

        using var off = ImRaii.Disabled(hold is null);
        ImBrio.SeparatorText("In the hand");
        bool done = false;
        bool changed = Slider("###hold_along", ref _along, 0f, 1f, "Where to hold: %.2f", "0 is the bottom end, 1 is the top.");
        done |= ImGui.IsItemDeactivatedAfterEdit();
        changed |= Slider("###hold_roll", ref _roll, -180f, 180f, "Turn: %.0f degrees", "Spins it around itself.");
        done |= ImGui.IsItemDeactivatedAfterEdit();
        if(ImBrio.Checkbox("Upside down###hold_flip", ref _flip))
            changed = done = true;
        if(changed && hold is not null)
        {
            _holdRight = hold.Right; // the hand it's in, also when you had the other one picked above
            Grab(thing, hold.Target ?? who, false);
        }
        if(done)
            Remember();
        ImGui.TextDisabled("Fingers not right? Try another grip under Hands.");
    }

    // One step for undo.
    private void Remember()
    {
        if(_entities.SelectedEntity is WorldObjectEntity entity && entity.TryGetCapability<global::Brio.Capabilities.WorldObjects.WorldObjectTransformCapability>(out var spot))
            spot.Snapshot();
    }

    private void Grab(IWorldObject thing, ActorEntity who, bool close)
    {
        if(!HeldObjects.TryHand(who, _holdRight, out var at, out var hand))
        {
            Brio.NotifyError("That hand couldn't be found.");
            return;
        }
        var scale = thing.Transform.Scale;
        Vector3 min = Vector3.Zero, max = Vector3.Zero;
        if(_measure is { IsCompletedSuccessfully: true, Result: { } box })
            (min, max) = (box.Min * scale, box.Max * scale);
        var size = Vector3.Abs(max - min);
        // The longest side runs across the palm, with its top on the thumb's side.
        bool lying = size.Y < MathF.Max(size.X, size.Z) * 0.6f;
        var up = !lying ? Vector3.UnitY : size.X >= size.Z ? Vector3.UnitX : Vector3.UnitZ;
        float thick = !lying ? MathF.Min(size.X, size.Z) : size.X >= size.Z ? MathF.Min(size.Y, size.Z) : MathF.Min(size.Y, size.X);
        float radius = Math.Clamp(thick * 0.5f, 0.004f, 0.12f), out1 = _holdRight ? 1f : -1f;
        var middle = (min + max) * 0.5f;
        float length = Vector3.Dot(size, up);
        var grip = middle + (up * (length * (_along - 0.5f)));
        bool upside = _flip;
        if(thing is BrioPropObject && length > 0f)
        {
            // Props (swords, fans, tools) are built around their handle: hold them there, with the long end past the thumb.
            grip = up * (length * (_along - 0.5f));
            upside ^= MathF.Abs(Vector3.Dot(min, up)) > MathF.Abs(Vector3.Dot(max, up));
        }

        var want = new Vector3(0f, upside ? 1f : -1f, 0f); // the hand's own way toward the thumb
        var turn = Quaternion.CreateFromAxisAngle(want, _roll * MathHelpers.DegreesToRadians) * Between(up, want);
        // (thicker things sit further out, against the palm and the roots of the fingers)
        var spot = new Vector3(0.082f, 0.004f, out1 * (0.016f + radius));
        var offset = spot - Vector3.Transform(grip, turn);

        var old = thing.Transform;
        old.Position = at + Vector3.Transform(offset, hand);
        old.Rotation = Quaternion.Normalize(hand * turn);
        thing.SetTransform(old);
        HeldObjects.Set(thing, new HeldObjects.Hold { Target = who, TargetName = who.FriendlyName, Right = _holdRight, Offset = offset, Turn = Quaternion.Normalize(turn), Grip = new Vector3(_along, _roll, _flip ? 1f : 0f) });

        if(!close)
            return;
        string fits = size == Vector3.Zero || radius < 0.02f ? "Thin grip" : radius < 0.055f ? "Round grip" : "Phone";
        _shape = HandShelf.Shapes.First(s => s.Name == fits);
        _tight = 1f;
        (int side, float uneven) = (_side, _uneven);
        (_side, _uneven) = (_holdRight ? 1 : 0, 0.1f);
        Shape(who, true);
        (_side, _uneven) = (side, uneven);
    }

    private static Quaternion Between(Vector3 from, Vector3 to)
    {
        var axis = Vector3.Cross(from, to);
        if(axis.LengthSquared() < 1e-8f)
            return Vector3.Dot(from, to) > 0f ? Quaternion.Identity : Quaternion.CreateFromAxisAngle(MathF.Abs(from.X) < 0.5f ? Vector3.UnitX : Vector3.UnitZ, MathF.PI);
        return Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis), MathF.Acos(Math.Clamp(Vector3.Dot(from, to), -1f, 1f)));
    }

    // ---------- Couples ----------

    /// <summary>Two poses, and where the second one stands, seen from the first. No names in here, so it's safe to share.</summary>
    public class Couple
    {
        public PoseFile First { get; set; } = new();
        public PoseFile Second { get; set; } = new();
        public Vector3 Offset { get; set; }
        public Quaternion Turn { get; set; } = Quaternion.Identity;
    }

    private ActorEntity? _first, _second;
    private string _coupleName = "", _coupleToDelete = "";
    private List<string>? _couples;
    private (ActorEntity First, ActorEntity Second, Vector3 Offset, Quaternion Turn)? _placed;
    private float _apart, _higher, _around;

    private void DrawCouples()
    {
        var actors = _moods.Actors.Where(Here).ToList();
        if(actors.Count < 2)
        {
            ImGui.TextWrapped("Saves the poses of two characters together, with how they stand to each other. You need at least two characters in your scene.");
            return;
        }
        if(!Here(_first) || !actors.Contains(_first!))
            _first = actors.FirstOrDefault(a => !ReferenceEquals(a, _second));
        if(!Here(_second) || !actors.Contains(_second!) || ReferenceEquals(_first, _second))
            _second = actors.FirstOrDefault(a => !ReferenceEquals(a, _first));
        Pick("couple_first", "Stays", actors, ref _first);
        Pick("couple_second", "Joins", actors, ref _second);
        ImBrio.AttachToolTip("This one moves over to the other.");
        if(ImGui.Button("Swap them###couple_swap"))
            (_first, _second) = (_second, _first);
        if(ReferenceEquals(_first, _second) || _first is null || _second is null)
        {
            ImGui.TextDisabled("Pick two different characters.");
            return;
        }

        ImBrio.SeparatorText("Save these two");
        float button = ImGui.CalcTextSize("Save").X + (ImGui.GetStyle().FramePadding.X * 4);
        ImGui.SetNextItemWidth(-button - ImGui.GetStyle().ItemSpacing.X);
        ImGui.InputTextWithHint("###couple_name", "Name", ref _coupleName, 60);
        ImGui.SameLine();
        using(ImRaii.Disabled(string.IsNullOrWhiteSpace(_coupleName)))
            if(ImGui.Button("Save###couple_save", new Vector2(button, 0)))
                SaveCouple(_first, _second);

        ImBrio.SeparatorText("Your couple poses");
        _couples ??= Directory.Exists(_coupleFolder) ? [.. Directory.GetFiles(_coupleFolder, "*.couple").Select(f => Path.GetFileNameWithoutExtension(f)).Order(StringComparer.OrdinalIgnoreCase)] : [];
        if(_couples.Count == 0)
            ImGui.TextWrapped("Pose two characters together, then save them here. Next time it takes one click, with any two characters.");
        string? gone = null;
        foreach(var name in _couples)
        {
            using var id = ImRaii.PushId(name);
            if(ImBrio.FontIconButton("couple_delete", FontAwesomeIcon.Trash, _coupleToDelete == name ? "Click once more to delete it" : "Delete"))
            {
                if(_coupleToDelete == name)
                    gone = name;
                _coupleToDelete = _coupleToDelete == name ? "" : name;
            }
            ImGui.SameLine();
            if(ImGui.Button($"{name}###couple_use", new Vector2(ImGui.GetContentRegionAvail().X, 0)))
                UseCouple(name, _first, _second);
        }
        if(gone is not null)
        {
            try { File.Delete(Path.Combine(_coupleFolder, $"{gone}.couple")); }
            catch(Exception ex) { Brio.Log.Warning(ex, "[Couples] Couldn't delete it."); }
            _couples = null;
        }
        if(ImGui.Button("Open the folder###couple_folder"))
        {
            Directory.CreateDirectory(_coupleFolder);
            Dalamud.Utility.Util.OpenLink(_coupleFolder);
        }
        ImBrio.AttachToolTip("Share the files with friends, or drop theirs in here.");
        ImGui.SameLine();
        if(ImGui.Button("Look again###couple_refresh"))
            _couples = null;

        if(_placed is not { } placed || !Here(placed.First) || !Here(placed.Second))
            return;
        ImBrio.SeparatorText("Fit them together");
        bool moved = Slider("###couple_apart", ref _apart, -0.5f, 0.5f, "Closer or apart: %.3f m", "For bodies of a different size."), done = ImGui.IsItemDeactivatedAfterEdit();
        moved |= Slider("###couple_higher", ref _higher, -0.5f, 0.5f, "Lower or higher: %.3f m", "For someone taller or smaller.");
        done |= ImGui.IsItemDeactivatedAfterEdit();
        moved |= Slider("###couple_around", ref _around, -45f, 45f, "Turn: %.0f degrees", "Turns the one who joined.");
        done |= ImGui.IsItemDeactivatedAfterEdit();
        if(moved)
            Join(placed);
        if(done && placed.Second.TryGetCapability<PosingCapability>(out var pose))
            pose.Snapshot(false, false);
    }

    private void SaveCouple(ActorEntity first, ActorEntity second)
    {
        try
        {
            if(!first.TryGetCapability<PosingCapability>(out var a) || !second.TryGetCapability<PosingCapability>(out var b))
                return;
            Transform here = a.ModelPosing.Transform, there = b.ModelPosing.Transform;
            var back = Quaternion.Conjugate(Quaternion.Normalize(here.Rotation));
            var couple = new Couple
            {
                First = Clean(a.ExportPoseAsFileData()),
                Second = Clean(b.ExportPoseAsFileData()),
                Offset = Vector3.Transform(there.Position - here.Position, back),
                Turn = Quaternion.Normalize(back * there.Rotation),
            };
            string name = SafeFile.Name(_coupleName.Trim(), "Couple");
            Directory.CreateDirectory(_coupleFolder);
            SafeFile.Write(Path.Combine(_coupleFolder, $"{name}.couple"), System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(couple)), keepOld: true); // (the same name again: the one before stays next to it as .bak)
            Brio.PopToast($"Saved \"{name}\".", "BillyBrio");
            _coupleName = "";
            _couples = null;
        }
        catch(Exception ex)
        {
            Brio.Log.Error(ex, "[Couples] Couldn't save it.");
            Brio.NotifyError("The couple pose couldn't be saved.");
        }

        // Where on the map it was made doesn't matter.
        static PoseFile Clean(PoseFile pose)
        {
            pose.ModelAbsoluteValues = Transform.Identity;
            pose.ModelDifference = Transform.Identity;
            return pose;
        }
    }

    private void UseCouple(string name, ActorEntity first, ActorEntity second)
    {
        try
        {
            var couple = JsonSerializer.Deserialize<Couple>(File.ReadAllText(Path.Combine(_coupleFolder, $"{name}.couple")));
            if(!first.TryGetCapability<PosingCapability>(out var a) || !second.TryGetCapability<PosingCapability>(out var b))
                return;
            if(couple.First.Bones.Count == 0 || couple.Second.Bones.Count == 0 || !float.IsFinite(couple.Offset.Length()) || couple.Offset.Length() > 100f || !(couple.Turn.LengthSquared() > 0.5f))
                throw new InvalidDataException("not a couple pose");
            (_apart, _higher, _around) = (0f, 0f, 0f);
            var placed = (first, second, couple.Offset, Quaternion.Normalize(couple.Turn));
            _placed = placed;
            a.ImportPose(couple.First, freezeOnLoad: true, applyModelTransformOverride: false);
            Join(placed); // (first, so undo takes it back together with the pose)
            b.ImportPose(couple.Second, freezeOnLoad: true, applyModelTransformOverride: false);
        }
        catch(Exception ex)
        {
            Brio.Log.Error(ex, "[Couples] Couldn't load it.");
            Brio.NotifyError($"\"{name}\" couldn't be opened.");
            _placed = null;
        }
    }

    private void Join((ActorEntity First, ActorEntity Second, Vector3 Offset, Quaternion Turn) placed)
    {
        if(!placed.First.TryGetCapability<PosingCapability>(out var a) || !placed.Second.TryGetCapability<PosingCapability>(out var b))
            return;
        Transform here = a.ModelPosing.Transform, there = b.ModelPosing.Transform;
        var flat = placed.Offset with { Y = 0f };
        var away = flat.LengthSquared() < 1e-6f ? Vector3.UnitZ : Vector3.Normalize(flat);
        there.Position = here.Position + Vector3.Transform(placed.Offset + (away * _apart) + new Vector3(0f, _higher, 0f), here.Rotation);
        there.Rotation = Quaternion.Normalize(Quaternion.CreateFromAxisAngle(Vector3.UnitY, _around * MathHelpers.DegreesToRadians) * here.Rotation * placed.Turn);
        b.ModelPosing.Transform = there;
    }

    // ---------- Moods ----------

    private bool _moodWeather = true, _moodTime = true, _moodFilter = true, _moodLights = true;
    private int _mood = -1;
    private string _note = "";

    private void DrawMoods()
    {
        var who = Who("mood_who");
        ImBrio.Checkbox("Weather###mood_weather", ref _moodWeather);
        ImGui.SameLine();
        ImBrio.Checkbox("Time###mood_time", ref _moodTime);
        ImGui.SameLine();
        ImBrio.Checkbox("Filter###mood_filter", ref _moodFilter);
        ImGui.SameLine();
        ImBrio.Checkbox("Lights###mood_lights", ref _moodLights);
        ImBrio.AttachToolTip("Untick what a mood should leave alone. Your own lights always stay.");
        ImGui.Spacing();

        float gap = ImGui.GetStyle().ItemSpacing.X, wide = ImGui.GetContentRegionAvail().X;
        int across = Math.Max(2, (int)((wide + gap) / ((125f * ImGuiHelpers.GlobalScale) + gap)));
        var tile = new Vector2((wide - (gap * (across - 1))) / across, ImGui.GetTextLineHeight() * 2.2f);
        var draw = ImGui.GetWindowDrawList();
        for(int i = 0; i < Moods.All.Length; i++)
        {
            var mood = Moods.All[i];
            if(i % across != 0)
                ImGui.SameLine();
            var at = ImGui.GetCursorScreenPos();
            if(ImGui.InvisibleButton($"###mood_{i}", tile))
            {
                _mood = i;
                _note = _moods.Use(mood, who, Eye, _moodWeather, _moodTime, _moodFilter, _moodLights);
                if(_moodFilter && mood.Window >= 0)
                    ScatterBrushWindow.Instance?.AimWindow(mood.Window == 0 ? 50f : -40f);
            }
            bool hovered = ImGui.IsItemHovered();
            var c = mood.Swatch;
            draw.AddRectFilled(at, at + tile, ImGui.ColorConvertFloat4ToU32(new Vector4(c.X, c.Y, c.Z, hovered ? 0.5f : 0.3f)), 6f);
            draw.AddRectFilled(at, at + new Vector2(5f * ImGuiHelpers.GlobalScale, tile.Y), ImGui.ColorConvertFloat4ToU32(c), 6f);
            if(i == _mood)
                draw.AddRect(at, at + tile, ImGui.ColorConvertFloat4ToU32(c), 6f, ImDrawFlags.None, 2f);
            draw.AddText(at + new Vector2(12f * ImGuiHelpers.GlobalScale, (tile.Y - ImGui.GetTextLineHeight()) * 0.5f), ImGui.GetColorU32(ImGuiCol.Text), mood.Name);
            if(hovered)
                ImGui.SetTooltip(mood.Tip);
        }
        ImGui.Spacing();
        if(_note.Length > 0)
            ImGui.TextWrapped(_note);
        float power = _moods.Power;
        if(Slider("###mood_power", ref power, 0.1f, 5f, "Mood lights: %.2fx", "Makes the lights of the mood brighter or dimmer.", ImGuiSliderFlags.Logarithmic))
            _moods.SetPower(power);
        using(ImRaii.Disabled(!_moods.CanGoBack))
            if(ImBrio.Button("Back to how it was###mood_back", FontAwesomeIcon.Reply, new Vector2(-1, 0), "Weather, time and filter from before your first mood, and the mood lights are gone."))
            {
                _moods.GoBack();
                (_mood, _note) = (-1, "");
            }
        ImGui.TextDisabled("The lights are in your list, so you can change each one.");
    }

    // ---------- Eyes ----------

    private float _eyeAround = 20f, _eyeUp = 0.18f, _eyeFar = 0.55f, _eyePower = 0.4f;
    private Vector3 _eyeColor = Vector3.One;

    private void DrawEyes()
    {
        var who = Who("eye_who");
        ImGui.TextWrapped("A tiny light close to the face that shows up as a sparkle in the eyes. It follows the head.");
        if(who is null || !LightFxService.TryBone(who, "j_kao", out var face, out var facing))
            return;
        var mine = _moods.Named(Moods.SparkName).FirstOrDefault(l => LightFxService.Instance?.TryGet(l.GameLight, out var fx) == true && (ReferenceEquals(fx.Target, who) || fx.TargetName == who.FriendlyName));
        face.Y += 0.05f; // the head turns around the neck, the eyes are a bit higher

        bool place = false;
        float third = (ImGui.GetContentRegionAvail().X - (ImGui.GetStyle().ItemSpacing.X * 2)) / 3f;
        (string Name, float Around, float Up)[] spots = [("Upper left", -28f, 0.2f), ("Front", 0f, 0.1f), ("Upper right", 28f, 0.2f)];
        for(int i = 0; i < spots.Length; i++)
        {
            if(i > 0)
                ImGui.SameLine();
            if(ImGui.Button($"{spots[i].Name}###eye_{i}", new Vector2(third, 0)))
            {
                (_eyeAround, _eyeUp) = (spots[i].Around, spots[i].Up);
                place = true;
            }
            ImBrio.AttachToolTip("Seen from your camera right now. Click again after you move it.");
        }
        if(place && mine is null)
        {
            _moods.Light(Moods.SparkName, who, 0, 5, _eyeAround, _eyeUp + 0.05f, _eyeFar, Eye, face with { Y = face.Y - 0.05f }, facing, LightColors.ToLight(_eyeColor), _eyePower, 24f, 1.6f);
            return;
        }
        if(mine is null)
        {
            ImGui.TextDisabled("Pick where the sparkle goes.");
            return;
        }

        bool changed = place;
        changed |= Slider("###eye_around", ref _eyeAround, -90f, 90f, "Left or right: %.0f degrees", "Seen from your camera.");
        changed |= Slider("###eye_up", ref _eyeUp, -0.4f, 0.6f, "Height: %.2f m", "Above the eyes looks the most natural.");
        changed |= Slider("###eye_far", ref _eyeFar, 0.2f, 1.5f, "Distance: %.2f m", "Closer makes a bigger sparkle.");
        var light = mine.GameLight;
        if(changed && LightFxService.Instance?.TryGet(light, out var follow) == true)
        {
            follow.Offset = Vector3.Transform(Moods.Beside(Eye, face, _eyeAround, _eyeUp + 0.05f, _eyeFar), Quaternion.Inverse(facing));
            follow.HasOffset = true;
        }
        float before = _eyePower;
        if(Slider("###eye_power", ref _eyePower, 0.03f, 6f, "Strength: %.2f", "Just enough for a sparkle, or the whole face gets brighter.", ImGuiSliderFlags.Logarithmic))
            Moods.Brighter(light, _eyePower / MathF.Max(0.001f, before));
        if(ImGui.ColorEdit3("Color###eye_color", ref _eyeColor, ImGuiColorEditFlags.NoInputs) && light.GameLight->RenderLight != null)
            light.GameLight->RenderLight->Color = LightColors.ToLight(_eyeColor);
        ImGui.SameLine();
        if(ImGui.Button("Take it away###eye_gone"))
            _moods.TakeAway(mine);
    }

    public void Dispose()
    {
        _gPose.OnGPoseStateChange -= OnGPose;
        Instance = null;
        GC.SuppressFinalize(this);
    }
}

using Brio.Game.World;
using Brio.Game.WorldObjects;
using Brio.UI.Controls.Stateless;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Brio.UI.Windows.Specialized;

// Spider webs, the strings of garlands, and window shadows.
public unsafe partial class ScatterBrushWindow
{
    private bool _string = true, _cornerWeb;
    private float _stringThick = 0.004f;
    private Vector4 _stringColor = new(0.33f, 0.25f, 0.16f, 1f);
    private readonly List<Vector3> _spots = [];
    private DecorThread? _web;
    private DecorThread _nextWeb = new();
    private static DecorSettings? Decor => ParticleRenderer.Instance?.Decor;

    // ---------- Strings ----------

    private static void Unhang(int stroke)
    {
        if(Decor is { } decor && decor.Webs.RemoveAll(w => w.Stroke == stroke) > 0)
            decor.Version++;
    }

    private void HangString(Arrangement live, int most)
    {
        Unhang(live.Stroke);
        if(!_string || live.Shape is not (Shape.Strand or Shape.Curtain) || Decor is not { } decor)
            return;
        var a = live.A + new Vector3(0f, live.AOnFloor ? _lift : 0f, 0f);
        var b = live.B + new Vector3(0f, live.BOnFloor ? _lift : 0f, 0f);
        void Hang(List<Vector3> points) => decor.Webs.Add(new DecorThread { Shape = DecorThread.Shapes.String, Points = points, Thickness = _stringThick, Color = _stringColor, Stroke = live.Stroke });
        Hang(Hanging(a, b, _sag, MathF.Max(0.02f, Vector3.Distance(a, b) / 50f), 90));
        if(live.Shape == Shape.Curtain)
        {
            var tops = Hanging(a, b, _sag, _columns, most);
            // As many strings as there are flowers for.
            int each = Math.Max(1, (int)(_drop * 0.89f / MathF.Max(0.02f, _between)) + 1);
            for(int c = 0; c < tops.Count && c * each < most; c++) // (near the limit the last ones would be bare)
                Hang([tops[c], tops[c] - new Vector3(0f, _drop * (0.78f + (0.22f * new Random(live.Seed + (c * 31)).NextSingle())), 0f)]);
        }
        decor.Version++;
    }

    // ---------- Webs ----------

    private void DrawWebs()
    {
        if(Decor is not { } decor)
            return;
        if(_web is not null && !decor.Webs.Contains(_web))
            _web = null;
        if(ImGui.RadioButton("In a gap###web_round", !_cornerWeb)) { _cornerWeb = false; _spots.Clear(); }
        ImBrio.AttachToolTip("A round web, held by three or more spots.");
        ImGui.SameLine();
        if(ImGui.RadioButton("In a corner###web_corner", _cornerWeb)) { _cornerWeb = true; _spots.Clear(); }
        ImBrio.AttachToolTip("Fans out from a corner, along two walls.");

        ImGui.TextWrapped(!_on ? "Press Hang a web, then click where it holds on."
            : _cornerWeb ? _spots.Count == 0 ? "Click the corner." : _spots.Count == 1 ? "Now a spot along one side." : "And one along the other side."
            : _spots.Count < 3 ? $"Click spots all the way around the gap ({_spots.Count} of at least 3)." : "Click more, or press Finish.");
        float half = (ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ItemSpacing.X) * 0.5f;
        using(ImRaii.PushColor(ImGuiCol.Button, new Vector4(0.93f, 0.42f, 0.66f, 0.7f), _on))
            if(ImBrio.Button(_on ? "Done###web_on" : "Hang a web###web_on", FontAwesomeIcon.Spider, new Vector2(half, 0), "While this is on, the left button picks the spots.\nHold the right button to look around as usual."))
            {
                _on = !_on;
                _spots.Clear();
                if(_on)
                {
                    if(MapObjectPicker.Instance is { } picker)
                        picker.Picking = false;
                    global::Brio.Game.Actor.HoverNamesService.Yoinking = false;
                }
            }
        ImGui.SameLine();
        if(_spots.Count >= 3)
        {
            if(ImBrio.Button("Finish###web_finish", FontAwesomeIcon.Check, new Vector2(half, 0), "Spins the web."))
                Spin(decor);
        }
        else
        {
            using(ImRaii.Disabled(_spots.Count == 0))
                if(ImBrio.Button("Last spot back###web_back", FontAwesomeIcon.Reply, new Vector2(half, 0), "Takes back the last spot."))
                    _spots.RemoveAt(_spots.Count - 1);
        }
        if(ParticleRenderer.Instance is { DecorStatus.Length: > 0 } renderer)
            ImGui.TextDisabled(renderer.DecorStatus);

        var look = _web ?? _nextWeb;
        bool isString = look.Shape == DecorThread.Shapes.String;
        ImBrio.SeparatorText(_web is null ? "The next one" : isString ? "This string" : "This web");
        bool changed = false;
        if(!isString)
        {
            int spokes = (int)MathF.Round(Adjust("###web_spokes", look.Spokes, 5f, 36f, "Spokes: %.0f", "Threads from the middle to the outside.", ref changed));
            int rings = (int)MathF.Round(Adjust("###web_rings", look.Rings, 3f, 36f, "Rings: %.0f", "How often it goes around.", ref changed));
            float torn = Adjust("###web_torn", look.Torn, 0f, 0.8f, "Holes: %.2f", "0 is brand new, more is an old one.", ref changed);
            float dew = Adjust("###web_dew", look.Dew, 0f, 1f, "Dew: %.2f", "Little drops of water on the threads.", ref changed);
            float slack = Adjust("###web_slack", look.Slack, 0f, 3f, "Hangs through: %.2f", "How loose the threads are.", ref changed);
            if(changed)
                (look.Spokes, look.Rings, look.Torn, look.Dew, look.Slack) = (spokes, rings, torn, dew, slack);
        }
        float thick = Adjust("###web_thick", look.Thickness * 1000f, 0.3f, 30f, "Thread: %.1f mm", "How thick the threads are.", ref changed, ImGuiSliderFlags.Logarithmic);
        var color = look.Color;
        changed |= ImGui.ColorEdit4("Color###web_color", ref color, ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.AlphaBar);
        if(!isString)
        {
            ImGui.SameLine();
            if(ImGui.Button("Spin it differently###web_seed"))
            {
                look.Seed = _random.Next(1, 100000);
                changed = true;
            }
        }
        if(changed)
        {
            (look.Thickness, look.Color) = (thick / 1000f, color);
            decor.Version++;
        }

        if(decor.Webs.Count == 0)
            return;
        ImBrio.SeparatorText("Hanging here");
        DecorThread? gone = null;
        int webs = 0, strings = 0;
        for(int i = 0; i < decor.Webs.Count; i++)
        {
            var web = decor.Webs[i];
            string name = web.Shape == DecorThread.Shapes.String ? $"String {++strings}" : web.Shape == DecorThread.Shapes.Corner ? $"Corner web {++webs}" : $"Web {++webs}";
            if(ImBrio.FontIconButton($"###web_gone_{i}", FontAwesomeIcon.Trash, "Take it down"))
                gone = web;
            ImGui.SameLine();
            if(ImGui.Selectable($"{name}###web_{i}", web == _web))
                _web = web == _web ? null : web;
        }
        if(gone is not null)
        {
            decor.Webs.Remove(gone);
            decor.Version++;
        }
        if(ImGui.Button("Take everything down###web_clear"))
        {
            decor.Webs.Clear();
            decor.Version++;
        }
    }

    private void PlaceWeb()
    {
        bool looking = global::Brio.Game.Input.WorldMouse.Looking;
        var draw = ImGui.GetBackgroundDrawList();
        for(int i = 0; i < _spots.Count; i++)
        {
            Marker(_spots[i], _spots[i]);
            if(i > 0 && _gui.WorldToScreen(_spots[_cornerWeb ? 0 : i - 1], out var a) && _gui.WorldToScreen(_spots[i], out var b))
                draw.AddLine(a, b, 0xD0D69EFF, 2f * ImGuiHelpers.GlobalScale);
        }
        if(looking || ImGui.IsWindowHovered(ImGuiHoveredFlags.AnyWindow) || ImGui.IsAnyItemActive())
            return;
        HoldsMouse = true;
        global::Brio.Game.Input.WorldMouse.TakeWheel(); // nothing to turn here: don't save it up for another tab
        if(!UnderMouse(out var at, out var up))
            return;
        at += up * 0.008f; // just off the wall
        Marker(at, at);
        if(!global::Brio.Game.Input.WorldMouse.LeftPressed || _spots.Count >= 12 || _spots.Exists(s => Vector3.Distance(s, at) < 0.03f))
            return;
        _spots.Add(at);
        if(_cornerWeb && _spots.Count == 3 && Decor is { } decor)
            Spin(decor);
    }

    private void Spin(DecorSettings decor)
    {
        // The next one looks like the last one did.
        var web = (_web is { } last && last.Shape != DecorThread.Shapes.String ? last : _nextWeb).Clone();
        web.Shape = _cornerWeb ? DecorThread.Shapes.Corner : DecorThread.Shapes.Round;
        web.Points = [.. _spots];
        web.Seed = _random.Next(1, 100000);
        web.Stroke = -1;
        decor.Webs.Add(web);
        decor.Version++;
        _nextWeb = web.Clone();
        _web = web;
        _spots.Clear();
    }

    private static float Adjust(string id, float value, float min, float max, string format, string tip, ref bool changed, ImGuiSliderFlags flags = ImGuiSliderFlags.None)
    {
        float before = value;
        Slider(id, ref value, min, max, format, tip, flags);
        changed |= value != before;
        return value;
    }

    // ---------- Window light ----------

    private void DrawWindowLight()
    {
        if(Decor is not { } s)
            return;
        bool on = s.Window;
        if(ImBrio.Checkbox("Light through a window###win_on", ref on))
        {
            s.Window = on;
            if(on && s.Anchor == Vector3.Zero)
                Aim(s, 40f);
        }
        ImGui.TextWrapped("Shadows of blinds, leaves or lace that fall over your characters and the room.");
        if(ParticleRenderer.Instance is { DecorStatus.Length: > 0 } renderer)
            ImGui.TextDisabled(renderer.DecorStatus);

        using var off = ImRaii.Disabled(!s.Window);
        ImGui.SetNextItemWidth(-1);
        if(ImGui.BeginCombo("###win_pattern", DecorSettings.Patterns[Math.Clamp(s.Pattern, 0, DecorSettings.Patterns.Length - 1)]))
        {
            for(int i = 0; i < DecorSettings.Patterns.Length; i++)
                if(ImGui.Selectable(DecorSettings.Patterns[i], i == s.Pattern))
                {
                    s.Pattern = i;
                    s.Softness = i is 2 or 3 ? 0.03f : 0.015f;
                }
            ImGui.EndCombo();
        }
        bool any = false;
        s.Strength = Adjust("###win_strength", s.Strength, 0f, 1f, "Darkness: %.2f", "How dark the shadows are.", ref any);
        s.Glow = Adjust("###win_glow", s.Glow, 0f, 2f, "Sunshine: %.2f", "Brightens where the light comes through.", ref any);
        s.Size = Adjust("###win_size", s.Size, 0.1f, 6f, "Size: %.2fx", "How big the pattern is.", ref any, ImGuiSliderFlags.Logarithmic);
        s.Softness = Adjust("###win_soft", s.Softness, 0.001f, 0.3f, "Soft edges: %.3f m", "Sharp like the noon sun, or soft like a lamp far away.", ref any, ImGuiSliderFlags.Logarithmic);
        if(s.Pattern is 2 or 3)
            s.Sway = Adjust("###win_sway", s.Sway, 0f, 4f, "Wind: %.2f", "The leaves move a little.", ref any);

        ImBrio.SeparatorText("Where it comes from");
        s.From = Adjust("###win_from", s.From, -180f, 180f, "Around: %.0f degrees", "Goes all the way around your scene.", ref any);
        s.Height = Adjust("###win_height", s.Height, -30f, 85f, "Height: %.0f degrees", "Low like the evening sun, or high like noon.", ref any);
        s.Turn = Adjust("###win_turn", s.Turn, -180f, 180f, "Tilt: %.0f degrees", "Turns the pattern itself.", ref any);
        s.MoveX = Adjust("###win_x", s.MoveX, -3f, 3f, "Sideways: %.2f m", "Moves the shadows.", ref any);
        s.MoveY = Adjust("###win_y", s.MoveY, -3f, 3f, "Up and down: %.2f m", "Moves the shadows.", ref any);
        float half = (ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ItemSpacing.X) * 0.5f;
        if(ImGui.Button("From my left###win_left", new Vector2(half, 0)))
            Aim(s, -40f);
        ImBrio.AttachToolTip("Puts it next to your camera and centers it on your character.");
        ImGui.SameLine();
        if(ImGui.Button("From my right###win_right", new Vector2(half, 0)))
            Aim(s, 40f);
        ImBrio.AttachToolTip("Puts it next to your camera and centers it on your character.");

        ImBrio.SeparatorText("Falls on");
        bool you = s.OnCharacters, room = s.OnScene;
        if(ImBrio.Checkbox("Characters###win_you", ref you)) s.OnCharacters = you;
        ImGui.SameLine();
        if(ImBrio.Checkbox("Everything else###win_room", ref room)) s.OnScene = room;
        var tint = s.Tint;
        if(ImGui.ColorEdit3("Shadow###win_tint", ref tint, ImGuiColorEditFlags.NoInputs)) s.Tint = tint;
        ImGui.SameLine();
        var warm = s.Warm;
        if(ImGui.ColorEdit3("Sunshine###win_warm", ref warm, ImGuiColorEditFlags.NoInputs)) s.Warm = warm;
    }

    internal void AimWindow(float beside)
    {
        if(Decor is { } decor)
            Aim(decor, beside);
    }

    private void Aim(DecorSettings s, float beside)
    {
        var eye = global::Brio.Game.Camera.VirtualCameraManager.Instance?.CurrentCamera?.ViewPosition ?? Vector3.Zero;
        var feet = Feet().ToList();
        if(feet.Count == 0)
        {
            s.Anchor = eye;
            return;
        }
        var near = feet.MinBy(f => Vector3.DistanceSquared(f, eye));
        s.Anchor = near + new Vector3(0f, 1.15f, 0f);
        var to = eye - near;
        float from = (MathF.Atan2(to.X, to.Z) * 180f / MathF.PI) + beside;
        s.From = from > 180f ? from - 360f : from < -180f ? from + 360f : from;
        (s.MoveX, s.MoveY) = (0f, 0f);
    }
}

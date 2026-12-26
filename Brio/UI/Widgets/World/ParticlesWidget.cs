using Brio.UI.Controls.Stateless;
using Brio.Capabilities.World;
using Brio.Config;
using Brio.Game.World;
using Brio.UI.Widgets.Core;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Brio.UI.Widgets.World;

/// <summary>PixieDot, BillyBrio's particles: pick a look, then play with the sliders.</summary>
public class ParticlesWidget(ParticlesCapability capability) : Widget<ParticlesCapability>(capability)
{
    public override string HeaderName => "PixieDot";
    public override string? HeaderSubtitle => "petals, snow, lanterns & more";
    public override WidgetFlags Flags => WidgetFlags.DefaultOpen | WidgetFlags.DrawBody;

    public const string LayersTip = "On: you get up to 3 pictures that line up exactly, ready to stack in Photoshop:\n- your shot without PixieDot\n- particles_front: only the ones in front of you\n- particles_behind: only the ones behind you\n"
        + "With a normal screenshot, both go on top (the ones behind are already cut out around you).\nWith a transparent one, put particles_behind under your character.\nGlowing looks (sparkles, sparks, lightning...) match best with the layer set to Linear Dodge (Add).\n\n"
        + "Off: PixieDot is simply part of a normal screenshot, ReShade included.\nTransparent screenshots leave it out then.";
    // On / off, pause and the moment they're at stay as they are: it's the look you compare.
    private static readonly SettingsCompare<ParticleSettings> s_compare = new(
        () => ConfigurationService.Instance?.Configuration.Interface.Particles,
        s =>
        {
            ConfigurationService.Instance.Configuration.Interface.Particles = s;
            ConfigurationService.Instance.Save();
        },
        s =>
        {
            var copy = s.Clone();
            copy.CoatNot = s.CoatNot?.ToList();
            copy.CoatAlso = s.CoatAlso?.ToList();
            return copy;
        },
        (from, to) =>
        {
            to.Enabled = from.Enabled;
            to.Frozen = from.Frozen;
            to.HeldTime = 0f; // stay at this moment
            to.HeldDrift = default;
        });
    private static string s_newName = "";
    private static bool s_changed;
    private static ParticleSettings? s_before; // how it was before you picked the current look

    public override void DrawBody()
    {
        var renderer = ParticleRenderer.Instance;
        var config = ConfigurationService.Instance;
        if(renderer is null || config is null)
            return;
        var s = renderer.Settings;
        s_changed = false;

        bool on = s.Enabled;
        if(ImBrio.Checkbox("On###pt_on", ref on))
        {
            s.Enabled = on;
            s_changed = true;
        }
        ImGui.SameLine();
        // Sized for the longer word, so nothing next to it jumps when it changes.
        float pauseWidth = ImGui.CalcTextSize("Pause").X + (44f * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale);
        using(ImRaii.PushColor(ImGuiCol.Button, UI.Theming.ThemeManager.CurrentTheme.Accent.AccentColor, s.Frozen))
            if(ImBrio.Button($"{(s.Frozen ? "Play" : "Pause")}###pt_pause", s.Frozen ? Dalamud.Interface.FontAwesomeIcon.Play : Dalamud.Interface.FontAwesomeIcon.Pause, new Vector2(pauseWidth, 0), s.Frozen ? "They're holding still, right where they are. Click to let them move again."
                     : "Holds every particle exactly where it is: falling, spinning, glowing, everything.\nThe pause button next to PixieDot in the list does the same, and you can set a hotkey for it.\nScreenshots always hold them still by themselves."))
                renderer.TogglePause();
        ImGui.SameLine();
        if(ImGui.Button("Shuffle###pt_shuffle"))
        {
            s.Seed = Random.Shared.Next(1, 60000);
            s_changed = true;
        }
        Tip("A new random arrangement. Handy when one lands in a bad spot.");
        ImGui.SameLine();
        s_compare.Draw("pt_compare");
        s = renderer.Settings;

        if(renderer.Status.Length > 0 && s.Enabled)
            ImGui.TextColored(new Vector4(1f, 0.6f, 0.6f, 1f), renderer.Status);

        (s_now, s_usual) = (s, Usual(s));
        using(ImRaii.Disabled(!s.Enabled))
            DrawScrubber(renderer, s);

        DrawLooks(renderer, config);
        s = renderer.Settings; // picking a look replaces it

        (s_now, s_usual) = (s, Usual(s));
        using(ImRaii.Disabled(!s.Enabled))
            DrawSliders(renderer, s);

        if(s_changed)
            config.ApplyChange();
    }

    // Like the animation scrubber: drag to any moment and they stay there until you press Play.
    private static void DrawScrubber(ParticleRenderer renderer, ParticleSettings s)
    {
        ImBrio.SeparatorText("PixieDot Scrubber");

        float step = 25f * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale;
        float spacing = ImGui.GetStyle().ItemSpacing.X;
        const string tip = "Holds them still and moves them a tenth of a second.\nKeep it pressed to keep going.";

        ImGui.PushButtonRepeat(true);
        if(ImBrio.FontIconButton("pt_scrub_back", Dalamud.Interface.FontAwesomeIcon.StepBackward, tip))
            renderer.ScrubBy(-0.1f);
        s_changed |= ImGui.IsItemDeactivated();
        ImGui.PopButtonRepeat();

        ImGui.SameLine();
        float time = renderer.ScrubTime;
        ImGui.SetNextItemWidth(MathF.Max(60f, ImGui.GetContentRegionAvail().X - step - spacing));
        bool moved = ImBrio.FillSlider("###pt_scrub", ref time, 0f, ParticleRenderer.ScrubLength, "%.2f s", ImGuiSliderFlags.AlwaysClamp);
        // Holding it pauses them, even before it moves (otherwise they'd run away from the handle).
        if(moved)
            renderer.ScrubTo(time);
        else if(ImGui.IsItemActive())
            renderer.ScrubBy(0f);
        s_changed |= ImGui.IsItemDeactivated();
        Tip("Drag to any moment: the snow falls or rises, petals turn, lanterns swing, fireworks go off.\nThey stay there until you press Play. Ctrl+click to type a time.\nIt covers a minute, then starts over from the left.");

        ImGui.SameLine();
        ImGui.PushButtonRepeat(true);
        if(ImBrio.FontIconButton("pt_scrub_forward", Dalamud.Interface.FontAwesomeIcon.StepForward, tip))
            renderer.ScrubBy(0.1f);
        s_changed |= ImGui.IsItemDeactivated();
        ImGui.PopButtonRepeat();

        Slider("speed", s.Speed, 0.05f, 4f, "Speed %.2fx", "Slow motion on the left, fast forward on the right. Great for videos and gifs.\nEverything follows: falling, spinning, swinging, twinkling.\nRight-click: back to normal speed (1x).", x => s.Speed = x, log: true);
        if(ImGui.IsItemClicked(ImGuiMouseButton.Right))
        {
            s.Speed = 1f;
            s_changed = true;
        }
    }

    // What each look gets in the dropdown: a picture and its color, sorted so they're easy to find.
    private static readonly (string Group, (string Look, FontAwesomeIcon Icon, Vector3 Color)[] Looks)[] s_groups =
    [
        ("Winter", [
            ("Soft snow", FontAwesomeIcon.Snowflake, new(0.62f, 0.82f, 1f)), ("Blizzard", FontAwesomeIcon.Wind, new(0.55f, 0.72f, 0.95f)),
            ("Snowflakes", FontAwesomeIcon.Icicles, new(0.45f, 0.78f, 1f)), ("Frostbite", FontAwesomeIcon.Mitten, new(0.50f, 0.86f, 0.98f)),
            ("Deep freeze", FontAwesomeIcon.TemperatureLow, new(0.35f, 0.66f, 0.98f))]),
        ("Petals, leaves and wings", [
            ("Cherry blossoms", FontAwesomeIcon.Fan, new(1f, 0.62f, 0.80f)), ("Rose petals", FontAwesomeIcon.Spa, new(0.93f, 0.22f, 0.34f)),
            ("Dandelion seeds", FontAwesomeIcon.Seedling, new(0.55f, 0.80f, 0.42f)), ("Blowing a dandelion", FontAwesomeIcon.Asterisk, new(0.86f, 0.86f, 0.80f)),
            ("Autumn leaves", FontAwesomeIcon.Leaf, new(0.95f, 0.50f, 0.18f)), ("Butterflies", FontAwesomeIcon.Bug, new(0.72f, 0.55f, 1f)),
            ("Feathers", FontAwesomeIcon.Feather, new(0.80f, 0.80f, 0.92f))]),
        ("Water and weather", [
            ("Rain", FontAwesomeIcon.CloudRain, new(0.45f, 0.65f, 0.95f)), ("Beach splash", FontAwesomeIcon.Water, new(0.25f, 0.70f, 0.92f)),
            ("Water on the lens", FontAwesomeIcon.Tint, new(0.40f, 0.72f, 1f)), ("Underwater", FontAwesomeIcon.Fish, new(0.20f, 0.68f, 0.80f)),
            ("Bubbles", FontAwesomeIcon.Soap, new(0.70f, 0.75f, 1f)), ("Floor fog", FontAwesomeIcon.Smog, new(0.66f, 0.70f, 0.78f)),
            ("Sweat", FontAwesomeIcon.Dumbbell, new(0.52f, 0.72f, 0.92f)),
            ("Steam", FontAwesomeIcon.HotTub, new(0.55f, 0.80f, 0.86f)),
            ("Smoke", FontAwesomeIcon.Smoking, new(0.60f, 0.60f, 0.66f))]),
        ("Mud", [
            ("Mud splash", FontAwesomeIcon.Motorcycle, new(0.72f, 0.48f, 0.28f)), ("Muddy", FontAwesomeIcon.ShoePrints, new(0.62f, 0.42f, 0.26f)),
            ("Mud on the lens", FontAwesomeIcon.Camera, new(0.78f, 0.58f, 0.36f))]),
        ("Battle and spooky", [
            ("Blood splatter", FontAwesomeIcon.Khanda, new(0.80f, 0.16f, 0.20f)), ("Slime", FontAwesomeIcon.Flask, new(0.42f, 0.82f, 0.28f))]),
        ("Fire and light", [
            ("Fire sparks", FontAwesomeIcon.Fire, new(1f, 0.50f, 0.15f)), ("Embers", FontAwesomeIcon.Burn, new(0.98f, 0.36f, 0.18f)),
            ("Electricity", FontAwesomeIcon.Bolt, new(0.98f, 0.80f, 0.20f)), ("Fireflies", FontAwesomeIcon.Lightbulb, new(0.66f, 0.85f, 0.25f)),
            ("Paper lanterns", FontAwesomeIcon.ToriiGate, new(0.93f, 0.25f, 0.20f)), ("Sky lanterns", FontAwesomeIcon.Moon, new(0.98f, 0.72f, 0.32f)),
            ("Dust in the light", FontAwesomeIcon.Sun, new(0.96f, 0.78f, 0.40f)), ("Bokeh lights", FontAwesomeIcon.DotCircle, new(1f, 0.70f, 0.50f))]),
        ("Magic", [
            ("Sparkles", FontAwesomeIcon.HandSparkles, new(0.98f, 0.76f, 0.30f)), ("Fairy dust", FontAwesomeIcon.Magic, new(0.95f, 0.58f, 0.92f)),
            ("Magic swirl", FontAwesomeIcon.HatWizard, new(0.60f, 0.48f, 0.98f)), ("Magic circle", FontAwesomeIcon.CircleNotch, new(0.66f, 0.55f, 1f)),
            ("Floating runes", FontAwesomeIcon.Scroll, new(0.38f, 0.80f, 0.98f)), ("Will-o'-wisps", FontAwesomeIcon.Ghost, new(0.36f, 0.88f, 0.80f))]),
        ("Party and money", [
            ("Hearts", FontAwesomeIcon.Heart, new(1f, 0.42f, 0.62f)), ("Stars", FontAwesomeIcon.Star, new(1f, 0.78f, 0.25f)),
            ("Confetti", FontAwesomeIcon.BirthdayCake, new(0.98f, 0.55f, 0.72f)), ("Fireworks", FontAwesomeIcon.Rocket, new(0.95f, 0.40f, 0.55f)),
            ("Falling money", FontAwesomeIcon.MoneyBillWave, new(0.38f, 0.72f, 0.42f)), ("Gil rain", FontAwesomeIcon.Coins, new(0.92f, 0.70f, 0.22f))]),
    ];

    private static (FontAwesomeIcon Icon, Vector3 Color) IconOf(string look)
    {
        foreach(var (_, looks) in s_groups)
            foreach(var entry in looks)
                if(entry.Look == look)
                    return (entry.Icon, entry.Color);
        return (FontAwesomeIcon.PaintBrush, new(0.80f, 0.70f, 0.90f));
    }

    // A small colored picture, then the name, over the last item (left empty for it).
    private static void DrawIconAndName(Vector2 at, FontAwesomeIcon icon, Vector3 color, string name)
    {
        var dl = ImGui.GetWindowDrawList();
        float line = ImGui.GetTextLineHeight(), box = line * 1.35f;
        // Bright colors get lost on a light window: darker there.
        var back = ImGui.GetStyle().Colors[(int)ImGuiCol.Text];
        if((back.X + back.Y + back.Z) < 1.4f)
            color *= 0.78f;
        using(ImRaii.PushFont(UiBuilder.IconFont))
        {
            var text = icon.ToIconString();
            var size = ImGui.CalcTextSize(text);
            float scale = MathF.Min(1f, box / MathF.Max(1f, size.X));
            dl.AddText(ImGui.GetFont(), ImGui.GetFontSize() * scale, new Vector2(at.X + ((box - (size.X * scale)) * 0.5f), at.Y + ((line - (size.Y * scale)) * 0.5f)),
                ImGui.GetColorU32(new Vector4(color, 1f)), text);
        }
        dl.AddText(new Vector2(at.X + box + ImGui.GetStyle().ItemInnerSpacing.X, at.Y), ImGui.GetColorU32(ImGuiCol.Text), name);
    }

    private static bool LookRow(string id, string name, FontAwesomeIcon icon, Vector3 color, bool selected)
    {
        var at = ImGui.GetCursorScreenPos();
        bool picked = ImGui.Selectable($"###{id}", selected, ImGuiSelectableFlags.None, new Vector2(0, ImGui.GetTextLineHeight()));
        if(selected && ImGui.IsWindowAppearing())
            ImGui.SetScrollHereY();
        DrawIconAndName(at + new Vector2(ImGui.GetStyle().FramePadding.X, 0), icon, color, name);
        return picked;
    }

    private static void DrawLooks(ParticleRenderer renderer, ConfigurationService config)
    {
        ImGui.Spacing();
        ImGui.TextUnformatted("Look");
        var s = renderer.Settings;
        var saved = config.Configuration.Interface.SavedParticleLooks;

        void Pick(ParticleLooks.Look look)
        {
            var (icon, color) = IconOf(look.Name);
            if(LookRow($"pt_look_{look.Name}", look.Name, icon, color, s.Look == look.Name))
            {
                s_before = s.Clone();
                renderer.Settings = ParticleLooks.Apply(look.Name, look.Settings, s);
                s_changed = true;
            }
            Tip(look.Tip + (s.Look == look.Name ? "\nClick again to put its sliders back." : ""));
        }

        var corner = ImGui.GetCursorScreenPos() + ImGui.GetStyle().FramePadding;
        bool known = ParticleLooks.All.Any(x => x.Name == s.Look);
        ImGui.SetNextItemWidth(MathF.Max(80f, ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ItemSpacing.X - (25f * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale)));
        ImGui.SetNextWindowSizeConstraints(Vector2.Zero, new Vector2(float.MaxValue, ImGui.GetTextLineHeightWithSpacing() * 20f));
        bool open = ImGui.BeginCombo("###pt_looks", "", ImGuiComboFlags.HeightLargest);
        if(open)
        {
            if(saved.Count > 0)
            {
                ImGui.TextDisabled("My looks");
                for(int i = 0; i < saved.Count; i++)
                {
                    if(LookRow($"pt_mine_{i}", saved[i].Name, FontAwesomeIcon.PaintBrush, new(0.98f, 0.55f, 0.78f), false))
                    {
                        s_before = s.Clone();
                        renderer.Settings = ParticleLooks.Apply("", saved[i].Settings, s);
                        s_changed = true;
                    }
                    Tip("Click to use it. Right-click to remove it.");
                    if(ImGui.IsItemClicked(ImGuiMouseButton.Right))
                    {
                        saved.RemoveAt(i);
                        s_changed = true;
                        break;
                    }
                }
            }
            foreach(var (group, looks) in s_groups)
            {
                ImGui.TextDisabled(group);
                foreach(var entry in looks)
                    foreach(var look in ParticleLooks.All)
                        if(look.Name == entry.Look)
                            Pick(look);
            }
            // Anything new that isn't sorted in yet.
            foreach(var look in ParticleLooks.All)
                if(!s_groups.Any(g => g.Looks.Any(x => x.Look == look.Name)))
                    Pick(look);
            ImGui.EndCombo();
        }
        else
            Tip($"{ParticleLooks.All.Count} looks to pick from, and your own.\nPick the same one again to put its sliders back.");
        var (nowIcon, nowColor) = IconOf(known ? s.Look : "");
        DrawIconAndName(corner, nowIcon, nowColor, known ? s.Look : "Your own look");

        ImGui.SameLine();
        if(ImBrio.FontIconButton("pt_look_undo", FontAwesomeIcon.Undo, "Undo the last pick\nBrings back the look you had before, with all the sliders the way you set them.\nClick again to swap back.", s_before is not null) && s_before is { } before)
        {
            var now = renderer.Settings;
            before.Enabled = now.Enabled;
            before.Frozen = now.Frozen;
            before.HeldTime = 0f; // stay at this moment
            s_before = now.Clone();
            renderer.Settings = before;
            s_changed = true;
        }

        float saveWidth = ImGui.CalcTextSize("Save look").X + (ImGui.GetStyle().FramePadding.X * 2) + ImGui.GetStyle().ItemSpacing.X;
        ImGui.SetNextItemWidth(MathF.Max(60f, ImGui.GetContentRegionAvail().X - saveWidth));
        ImGui.InputTextWithHint("###pt_name", "Name for your own look", ref s_newName, 40);
        ImGui.SameLine();
        var name = s_newName.Trim();
        using(ImRaii.Disabled(name.Length == 0))
        {
            if(ImGui.Button("Save look###pt_save"))
            {
                saved.RemoveAll(x => x.Name == name);
                saved.Add(new SavedParticleLook { Name = name, Settings = renderer.Settings.Clone() });
                s_newName = "";
                s_changed = true;
            }
        }
    }

    private static void DrawSliders(ParticleRenderer renderer, ParticleSettings s)
    {
        ImGui.Spacing();
        if(ImGui.CollapsingHeader("How they look###pt_h_look", ImGuiTreeNodeFlags.DefaultOpen))
        {
            ImGui.SetNextItemWidth(MathF.Max(60f, ImGui.GetContentRegionAvail().X - ResetWidth));
            int shape = Math.Clamp(s.Shape, 0, ParticleLooks.ShapeNames.Length - 1);
            if(ImGui.BeginCombo("###pt_shape", $"Shape: {ParticleLooks.ShapeNames[shape]}"))
            {
                for(int i = 0; i < ParticleLooks.ShapeNames.Length; i++)
                    if(ImGui.Selectable($"{ParticleLooks.ShapeNames[i]}###pt_shape_{i}", i == shape))
                    {
                        s.Shape = i;
                        s_changed = true;
                    }
                ImGui.EndCombo();
            }

            if(s_usual is { } usualShape && usualShape.Shape != s.Shape && ResetArrow("shape"))
                s.Shape = usualShape.Shape;

            if(s.Shape == 31)
                DrawCoins(renderer.Coins, s);

            var color = s.Color;
            if(ImBrio.ColorEdit3("Color###pt_c1", ref color, ImGuiColorEditFlags.NoInputs))
                s.Color = color;
            s_changed |= ImGui.IsItemDeactivatedAfterEdit();
            ResetColor(nameof(s.Color));
            ImGui.SameLine();
            color = s.Color2;
            if(ImBrio.ColorEdit3("Second color###pt_c2", ref color, ImGuiColorEditFlags.NoInputs))
                s.Color2 = color;
            s_changed |= ImGui.IsItemDeactivatedAfterEdit();
            Tip("Each one gets a random mix of the two colors.");
            ResetColor(nameof(s.Color2));

            Slider("amount", s.Amount, 5f, 12000f, s.Amount <= 0f ? "None in the air" : "About %.0f on screen", "How many you see at once. Stays about the same at any zoom.", x => s.Amount = x, log: true);
            Slider("size", s.Size, 0.2f, 120f, "Size %.2f", "Bigger or smaller, all of them.", x => s.Size = x, log: true);
            Slider("variety", s.Variety, 0f, 1f, "Size variety %.2f", "0 = all the same size, 1 = mostly small with a few big ones.", x => s.Variety = x);
            Slider("opacity", s.Opacity, 0f, 1f, "Opacity %.2f", "How solid they are.", x => s.Opacity = x);
            Slider("soft", s.Softness, 0.02f, 1f, "Softness %.2f", "Crisp edges on the left, fluffy on the right.", x => s.Softness = x);
            Slider("bright", s.Brightness, 0f, 3f, "Brightness %.2f", "Makes the colors themselves brighter.\nWith ReShade bloom on, bright ones glow more.", x => s.Brightness = x);
            if(s.Shape == 39)
            {
                Slider("shine", s.Shine, 0f, 2f, "Shine %.2f", ShineTip, x => s.Shine = x);
                Slider("runny", s.Runny ?? ParticleLooks.UsualRunny(s.OnYou), 0f, 1f, "Thick  <  %.2f  >  Runny", RunnyTip, x => s.Runny = x);
                if(s.OnYou is 0 or 1)
                    Slider("grit", s.Grit, 0f, 1f, s.Grit <= 0f ? "Dirt and grit: off" : "Dirt and grit %.2f", GritTip, x => s.Grit = x);
            }
            Slider("glow", s.Glow, 0f, 1f, "Glow %.2f", "A soft halo around each one.", x => s.Glow = x);
            Slider("twinkle", s.Twinkle, 0f, 1f, "Twinkle %.2f", "They fade in and out, each at its own time.", x => s.Twinkle = x);
            Slider("add", s.Additive, 0f, 1f, "Paint  <  %.2f  >  Light", "Left: solid, like snow or petals.\nRight: they only add light, like sparks. (Light hardly shows on a white backdrop.)", x => s.Additive = x);
            Slider("scene", s.SceneLight, 0f, 2f, "Match scene light %.2f", "Picks up the brightness and color of the picture around each one,\nso they sit in your scene. Above 1, they only show where it's lit.", x => s.SceneLight = x);
        }

        if(ImGui.CollapsingHeader("How they move###pt_h_move", ImGuiTreeNodeFlags.DefaultOpen))
        {
            Slider("fall", s.Fall, -1.5f, 2.5f, "Rise  <  %.2f  >  Fall", "Which way, and how fast. 0 = they hang in the air.", x => s.Fall = x);
            Slider("wind", s.Wind, -2f, 2f, "Left  <  Wind %.2f  >  Right", "Blows them sideways across the picture.", x => s.Wind = x);
            Slider("sway", s.Sway, 0f, 3f, "Sway %.2f", "How much they wander around on the way.", x => s.Sway = x);
            Slider("spin", s.Spin, 0f, 3f, "Spin %.2f", "How fast crystals, petals, leaves and confetti turn and tumble.", x => s.Spin = x);
            Slider("streak", s.Streak, 0f, 25f, "Streak %.2f", "Stretches them the way they're moving, like a slower shutter.\n(Not for shapes that tumble.)", x => s.Streak = x, log: true);
        }

        if(ImGui.CollapsingHeader("Where they are###pt_h_where", ImGuiTreeNodeFlags.DefaultOpen))
        {
            bool front = s.ShowFront;
            if(ImBrio.Checkbox("In front of you###pt_show_front", ref front))
            {
                s.ShowFront = front;
                s_changed = true;
            }
            Tip("Show the ones between the camera and your character.");
            ImGui.SameLine();
            bool behind = s.ShowBehind;
            if(ImBrio.Checkbox("Behind you###pt_show_behind", ref behind))
            {
                s.ShowBehind = behind;
                s_changed = true;
            }
            Tip("Show the ones behind your character.");

            ImGui.SetNextItemWidth(MathF.Max(60f, ImGui.GetContentRegionAvail().X - ResetWidth));
            string[] ways = ParticleLooks.SourceNames;
            int way = Math.Clamp(s.Source, 0, ways.Length - 1);
            if(ImGui.BeginCombo("###pt_source", $"Come from: {ways[way]}"))
            {
                for(int i = 0; i < ways.Length; i++)
                    if(ImGui.Selectable($"{ways[i]}###pt_source_{i}", i == way))
                    {
                        s.Source = i;
                        WakeUp(s);
                        s_changed = true;
                    }
                ImGui.EndCombo();
            }
            Tip("Works with every shape: try hearts or confetti bursting from a spot.");
            if(s_usual is { } usualWay && usualWay.Source != s.Source && ResetArrow("source"))
                s.Source = usualWay.Source;

            if(way == 1)
            {
                Slider("sx", s.SourceX, -1.5f, 1.5f, "Left  <  Spot %.2f  >  Right", "Where the spot is in the picture. -1 and 1 are the edges.", x => s.SourceX = x);
                Slider("sy", s.SourceY, -1.5f, 1.5f, "Down  <  Spot %.2f  >  Up", "Where the spot is in the picture. -1 is the bottom edge, 1 the top.\nA bit past the edge hides where they start.", x => s.SourceY = x);
                Slider("sz", s.SourceZ, -3f, 5f, "In front  <  Spot %.2f m  >  Behind", "How far behind your character the spot is (or in front of them).", x => s.SourceZ = x);
                bool stays = s.Rooted();
                if(ImBrio.Checkbox("Stay in one place###pt_root", ref stays))
                {
                    s.StayPut = stays;
                    s_changed = true;
                }
                Tip("On: it has its own spot in the world, like the lanterns. Move the camera and it stays right there.\nOff: it comes along with your picture.");
                if(stays)
                {
                    ImGui.SameLine();
                    if(ImGui.SmallButton("Place it here###pt_place"))
                        renderer.PlaceAgain();
                    Tip("Moved the camera somewhere else? This puts it back into the picture, where the three sliders above say.\nMoving one of them does the same.");
                }
                Slider("power", s.Power, 0f, 5f, "Burst strength %.2f", "How fast they shoot out. Rise / Fall pulls on them like gravity.", x => s.Power = x);
                Slider("waves", s.Waves, 0f, 1f, "Steady  <  %.2f  >  In waves", "Left: a constant stream. Right: separate bursts, one after the other.", x => s.Waves = x);
            }
            if(way != 0 && way != 5)
                Slider("spread", s.Spread, 0f, 3f, "Spread %.2f", way switch { 1 => "How wide they spray.", 6 => "How big the fireworks are.", _ => "How far around your character they reach." }, x => s.Spread = x);
            if(way is 3 or 4 or 5)
                Slider("power2", s.Power, 0f, 5f, way switch { 3 => "Swirl speed %.2f", 4 => "Height %.2f", _ => "Running down %.2f" },
                    way switch { 3 => "How fast the ribbons turn. Rise / Fall sets how fast they climb.", 4 => "How high it reaches off the floor.", _ => "How far some of the drops run down the lens." }, x => s.Power = x);
            if(way == 0)
                Slider("together", s.Together, 0f, 1f, s.Together <= 0f ? "Close together: off" : "Close together %.2f", "How close together they are. 0 = each on its own.\nHigher gathers them into little groups, tighter and tighter.\nWant more room between them? Lower the amount.", x => s.Together = x);
            if(way == 0)
            {
                bool stays = s.Stays();
                if(ImBrio.Checkbox("Stay in one place###pt_stay", ref stays))
                {
                    s.StayPut = stays;
                    s.StayDistance = 0f;
                    s_changed = true;
                }
                Tip("On: they hang around your character for good, like real objects, however you move the camera.\nBest for big things you'd notice, like lanterns. (Lanterns do this by themselves.)\nOff: they fill the air wherever the camera goes. Best for snow, rain and dust.");
            }
            if(way == 0 && !s.Stays())
                Slider("front", s.Front, 0f, 1f, "Behind you  <  %.2f  >  In front", "How many are between the camera and your characters.\n0 = all behind them, 1 = all in front.", x => s.Front = x);
            if(way is 0 or 6)
                Slider("depth", s.Depth, 0.5f, 40f, "Reach %.1f m behind you", "How far back they go.\nWalls and scenery hide the ones behind them.", x => s.Depth = x, log: true);
            Slider("blur", s.Blur, 0f, 2f, "Blur up close %.2f", "The ones right by the camera turn into big soft circles,\nlike they're out of focus.", x => s.Blur = x);

            bool clear = s.KeepFacesClear;
            if(ImBrio.Checkbox("Keep faces clear###pt_faces", ref clear))
            {
                s.KeepFacesClear = clear;
                s_changed = true;
            }
            Tip("Nothing drifts in front of your characters' faces, and no mud, frost, sweat or the like sticks to them.\nTurn it off for a muddy face or frozen cheeks.");
            if(s.KeepFacesClear)
                Slider("facesize", s.FaceSize, 0.3f, 3f, "Clear area %.2f", "How much room around each face.", x => s.FaceSize = x);
        }
        DrawExtras(renderer, s);
        var config = ConfigurationService.Instance;
        bool layers = config.Configuration.Interface.ParticleLayers;
        if(ImBrio.Checkbox("Screenshots: save as separate layers###pt_layers", ref layers))
        {
            config.Configuration.Interface.ParticleLayers = layers;
            s_changed = true;
        }
        Tip(LayersTip);
        ImGui.TextDisabled("Saved with your scenes.");
    }

    private const string GritTip = "Sand, little stones, patches of other soil and dry, crusty edges.\n0 = smooth, like chocolate. The same for what's flying and what's on you.";
    private const string RunnyTip = "Thick and lumpy on the left. On the right it's thin and see-through, with long drips.\nThe same for what's flying and what's on you.";
    private const string ShineTip = "How strongly mud, drops and wet cloth catch the light. 0 = matte.\nThe same for what's flying and what's on you.";

    // Three things that go with any look: snow with frost, petals with a magic circle...
    private static void DrawTargets(ParticleRenderer renderer, ParticleSettings s)
    {
        var targets = renderer.CoatTargets();
        if(targets.Count == 0)
            return;
        int on = targets.Count(t => t.On);
        if(!ImGui.TreeNode($"Who gets it: {on} of {targets.Count}###pt_oy_who"))
            return;
        bool props = false;
        foreach(var target in targets)
        {
            if(target.Prop && !props)
            {
                props = true;
                ImGui.TextDisabled("Props");
                Tip("The floor right under a prop, and things standing very close to it, can get a little too.");
            }
            bool gets = target.On;
            if(ImBrio.Checkbox($"{target.Name}###pt_who_{target.Id.Unique}", ref gets))
            {
                // A new list each time: saved looks and scenes keep theirs.
                if(target.Prop)
                    s.CoatAlso = gets ? [.. s.CoatAlso ?? [], target.Key] : [.. (s.CoatAlso ?? []).Where(k => k != target.Key)];
                else
                    s.CoatNot = gets ? [.. (s.CoatNot ?? []).Where(k => k != target.Key)] : [.. s.CoatNot ?? [], target.Key];
                s_changed = true;
            }
        }
        ImGui.TextDisabled("Up to 8 characters and 8 props at once.");
        ImGui.TreePop();
    }

    private static void DrawExtras(ParticleRenderer renderer, ParticleSettings s)
    {
        if(ImGui.CollapsingHeader(s.OnYou switch { 1 => "On your character: mud###pt_h_onyou", 2 => "On your character: frost###pt_h_onyou", 3 => "On your character: water###pt_h_onyou", 4 => "On your character: blood###pt_h_onyou", 5 => "On your character: slime###pt_h_onyou", 6 => "On your character: sweat###pt_h_onyou", _ => "On your character###pt_h_onyou" }, s.OnYou != 0 ? ImGuiTreeNodeFlags.DefaultOpen : ImGuiTreeNodeFlags.None))
        {
            ReadOnlySpan<string> kinds = ["Nothing", "Mud", "Frost", "Water", "Blood", "Slime", "Sweat"];
            for(int i = 0; i < kinds.Length; i++)
            {
                if(i is not (0 or 3 or 5)) // three rows, so it fits a narrow window
                    ImGui.SameLine();
                if(ImGui.RadioButton($"{kinds[i]}###pt_onyou_{i}", s.OnYou == i) && s.OnYou != i)
                {
                    s.OnYou = i;
                    s.Runny = null;
                    // Slime on you while mud flies past: then each keeps its own color.
                    s.OnYouSame = s.Shape == 39 && (i is 1 or 4 or 5) && Vector3.Distance(s.Color, ParticleLooks.UsualColor(i)) < 0.25f;
                    if(i is 3 or 6)
                        s.Shine = 1f;
                    if(i is not (0 or 3 or 6))
                    {
                        s.Shine = i == 1 ? 0.4f : i == 4 ? 0.6f : i == 5 ? 1.2f : s.Shine;
                        s.OnYouColor = i switch { 1 => ParticleLooks.MudColor, 4 => ParticleLooks.BloodColor, 5 => ParticleLooks.SlimeColor, _ => ParticleLooks.FrostColor };
                        s.OnYouColor2 = i switch { 1 => ParticleLooks.MudColor2, 4 => ParticleLooks.BloodColor2, 5 => ParticleLooks.SlimeColor2, _ => ParticleLooks.FrostColor2 };
                    }
                    s_changed = true;
                }
                Tip("Sticks to skin, hair and clothes and stays put in every pose. Goes with any look.\nWho gets it, below, is where you pick characters and props.");
            }
            if(s.OnYou != 0)
            {
                bool blood = s.OnYou == 4, slime = s.OnYou == 5, sweat = s.OnYou == 6, mud = s.OnYou == 1 || blood || slime, water = s.OnYou == 3 || sweat;
                Slider("oy_much", s.OnYouAmount, 0f, 1f, slime ? "How much slime %.2f" : sweat ? "How sweaty %.2f" : blood ? "How much blood %.2f" : mud ? "How much mud %.2f" : water ? "How wet %.2f" : "How much frost %.2f", sweat ? "A light glow on the left, dripping on the right." : slime ? "A few drips on the left, covered on the right." : blood ? "A few drops on the left, a lot more on the right." : mud ? "A few splats on the left, caked on the right." : water ? "A few wet spots on the left, soaked through on the right." : "A light dusting on the left, frozen solid on the right.", x => s.OnYouAmount = x);
                Slider("oy_reach", s.OnYouReach, 0.1f, 2f, slime || sweat ? "How far down %.2f" : mud || water ? "How far up %.2f" : "How far in %.2f", slime || sweat ? "Only the head and shoulders on the left, all the way down on the right." : mud || water ? "Only the feet and legs on the left, all the way up on the right." : "Fingers and toes on the left, the whole body on the right.", x => s.OnYouReach = x);
                Slider("oy_size", s.OnYouSize, 0.3f, 3f, mud ? "Splat size %.2f" : water ? "Drop size %.2f" : "Crystal size %.2f", mud ? "Little specks, or big splats." : water ? "The drops on the skin, and the wet patches with them." : "Fine frost, or big ice needles.", x => s.OnYouSize = x);
                if(mud)
                    Slider("oy_wet", s.OnYouWet, 0f, 1f, "Dry  <  %.2f  >  Wet", "Light and dusty on the left, dark and wet on the right.", x => s.OnYouWet = x);
                if(mud)
                    Slider("oy_runny", s.Runny ?? ParticleLooks.UsualRunny(s.OnYou), 0f, 1f, "Thick  <  %.2f  >  Runny", RunnyTip, x => s.Runny = x);
                if(s.OnYou == 1)
                    Slider("oy_grit", s.Grit, 0f, 1f, s.Grit <= 0f ? "Dirt and grit: off" : "Dirt and grit %.2f", GritTip, x => s.Grit = x);
                if(mud || water)
                    Slider("oy_shine", s.Shine, 0f, 2f, "Shine %.2f", ShineTip, x => s.Shine = x);
                if(mud || water)
                    Slider("oy_soak", s.OnYouSoak, 0f, 1f, s.OnYouSoak <= 0f ? "Wet cloth: off" : "Wet cloth %.2f", mud ? "Soaks the clothes around the mud: darker, shiny and clinging.\nHigher spreads further. 0 = only the mud." : "Makes the clothes darker, shiny and clinging where the water hit.\n0 = only drops, like steam on your skin.", x => s.OnYouSoak = x);
                if(mud && s.Shape == 39)
                {
                    bool same = s.OnYouFollows();
                    if(ImBrio.Checkbox("Same color as in the air###pt_oy_same", ref same))
                    {
                        if(!same)
                            (s.OnYouColor, s.OnYouColor2) = (s.Color, s.Color2); // go on from there
                        s.OnYouSame = same;
                        s_changed = true;
                    }
                    Tip("On: it follows the two colors under How they look.\nOff: pick its own.");
                }
                if(!water && !s.OnYouFollows())
                {
                    var color = s.OnYouColor;
                    if(ImBrio.ColorEdit3($"{(slime ? "Slime" : blood ? "Blood" : mud ? "Mud" : "Frost")} color###pt_oy_c1", ref color, ImGuiColorEditFlags.NoInputs))
                        s.OnYouColor = color;
                    s_changed |= ImGui.IsItemDeactivatedAfterEdit();
                    ResetColor(nameof(s.OnYouColor));
                    ImGui.SameLine();
                    color = s.OnYouColor2;
                    if(ImBrio.ColorEdit3("Second color###pt_oy_c2", ref color, ImGuiColorEditFlags.NoInputs))
                        s.OnYouColor2 = color;
                    s_changed |= ImGui.IsItemDeactivatedAfterEdit();
                    Tip(mud ? "Where it's thickest." : "In the thin parts.");
                    ResetColor(nameof(s.OnYouColor2));
                }
                Slider("oy_hair", s.OnYouFace ? s.OnYouHair : 0f, 0f, 1.5f, "On hair and ears %.2f",
                    "How much of it is on their hair, head and ears.\n0 = clean, 1 = as much as everywhere else.\nHair that hangs down past the neck counts as shoulders and back.", x =>
                    {
                        s.OnYouHair = x;
                        s.OnYouFace = true; // (looks from before this slider had it all off with a checkbox)
                    }, usualOf: nameof(s.OnYouHair));
                bool clear = s.KeepFacesClear;
                if(ImBrio.Checkbox("Keep faces clear###pt_oy_clear", ref clear))
                {
                    s.KeepFacesClear = clear;
                    s_changed = true;
                }
                Tip("Nothing on the skin of the face. The same button as the one further up.");
                DrawTargets(renderer, s);
            }
        }

        if(ImGui.CollapsingHeader("Magic circle###pt_h_circle", s.Circle ? ImGuiTreeNodeFlags.DefaultOpen : ImGuiTreeNodeFlags.None))
        {
            bool circle = s.Circle;
            if(ImBrio.Checkbox("Show it under you###pt_circle", ref circle))
            {
                s.Circle = circle;
                s_changed = true;
            }
            Tip("A slowly turning circle on the floor under the character closest to the camera.\nIt lights them up a little from below. Goes with any look.");
            if(s.Circle)
            {
                Slider("ci_size", s.CircleSize, 0.2f, 8f, "%.2f m to the edge", "How big the circle is.", x => s.CircleSize = x, log: true);
                Slider("ci_glow", s.CircleGlow, 0f, 3f, "Brightness %.2f", "How strongly it glows. With ReShade bloom on, it glows more.", x => s.CircleGlow = x);
                var color = s.CircleColor;
                if(ImBrio.ColorEdit3("Circle color###pt_ci_c", ref color, ImGuiColorEditFlags.NoInputs))
                    s.CircleColor = color;
                s_changed |= ImGui.IsItemDeactivatedAfterEdit();
                ResetColor(nameof(s.CircleColor));
            }
        }

        if(ImGui.CollapsingHeader("Ice on the lens###pt_h_ice", s.LensIce > 0f ? ImGuiTreeNodeFlags.DefaultOpen : ImGuiTreeNodeFlags.None))
            Slider("ice", s.LensIce, 0f, 1f, s.LensIce <= 0f ? "Off" : "How far in %.2f", "Ice crystals growing in from the edges of the picture.\nShuffle at the top gives them another shape. Goes with any look.", x => s.LensIce = x);
    }

    // Some looks only move because of where they come from (fireworks, butterflies...). Anywhere else they'd
    // just hang there, so they get a gentle drift.
    private static void WakeUp(ParticleSettings s)
    {
        if(s.Source is not (0 or 4) || MathF.Abs(s.Fall) + MathF.Abs(s.Wind) > 0.015f || s.Sway > 0.15f)
            return;
        if(s.Source == 0)
            s.Fall = 0.05f;
        s.Wind = 0.025f;
        s.Sway = 0.5f;
    }

    private static void DrawCoins(CoinPurse purse, ParticleSettings s)
    {
        var chosen = purse.Chosen(s.Coins);
        ImGui.TextUnformatted("Coins");
        foreach(var name in purse.Names)
        {
            bool on = chosen.Contains(name);
            if(ImBrio.Checkbox($"{name}###pt_coin_{name}", ref on))
            {
                // A new list each time: saved looks and scenes keep theirs.
                s.Coins = on ? [.. chosen, name] : [.. chosen.Where(n => n != name)];
                s_changed = true;
                break;
            }
        }
        if(ImGui.SmallButton("Open coins folder###pt_coin_folder"))
        {
            try
            {
                System.IO.Directory.CreateDirectory(purse.Folder);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = purse.Folder, UseShellExecute = true });
            }
            catch(Exception ex)
            {
                Brio.Log.Warning(ex, "[Particles] Couldn't open the Coins folder.");
            }
        }
        Tip("Add your own: two pictures named Name_front.png and Name_back.png.\nSee-through parts give the coin its shape. They stay on your PC.");
        ImGui.SameLine();
        if(ImGui.SmallButton("Refresh###pt_coin_refresh"))
            purse.Refresh();
        Tip("Looks in the folder again after you add or change pictures.");
    }

    // ---------- Putting one setting back ----------

    /// <summary>How the look you picked starts out (or the plain settings, for a look of your own).</summary>
    private static ParticleSettings Usual(ParticleSettings s)
    {
        ParticleSettings? look = null;
        foreach(var entry in ParticleLooks.All)
            if(entry.Name == s.Look)
                look = entry.Settings;
        var usual = (look ?? new()).Clone();
        if(usual.OnYou != s.OnYou)
        {
            // Something else on you than the look has: what's usual for that.
            var plain = new ParticleSettings();
            (usual.OnYouAmount, usual.OnYouReach, usual.OnYouSize, usual.OnYouWet, usual.OnYouSoak) = (plain.OnYouAmount, plain.OnYouReach, plain.OnYouSize, plain.OnYouWet, plain.OnYouSoak);
            usual.Shine = ParticleLooks.UsualShine(s.OnYou);
            usual.OnYouColor = ParticleLooks.UsualColor(s.OnYou);
            usual.OnYouColor2 = ParticleLooks.UsualColor2(s.OnYou);
        }
        usual.Runny ??= ParticleLooks.UsualRunny(s.OnYou);
        return usual;
    }

    private static ParticleSettings? s_now, s_usual;
    private static float ResetWidth => (25f * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale) + ImGui.GetStyle().ItemInnerSpacing.X;

    // A little arrow behind something you changed.
    private static bool ResetArrow(string id)
    {
        ImGui.SameLine(0, ImGui.GetStyle().ItemInnerSpacing.X);
        bool clicked = ImBrio.FontIconButton($"pt_reset_{id}", FontAwesomeIcon.Undo, "Only this one: back to how the look starts out.");
        s_changed |= clicked;
        return clicked;
    }

    private static readonly Dictionary<string, System.Reflection.PropertyInfo?> s_properties = [];
    private static System.Reflection.PropertyInfo? Property(string name)
        => s_properties.TryGetValue(name, out var known) ? known : s_properties[name] = typeof(ParticleSettings).GetProperty(name);
    private static object? UsualOf(string name) => Property(name)?.GetValue(s_usual);

    // For the last color picker.
    private static void ResetColor(string name)
    {
        if(s_now is not { } s || UsualOf(name) is not Vector3 usual || Property(name) is not { } property)
            return;
        if(property.GetValue(s) is Vector3 now && Vector3.Distance(now, usual) > 0.004f && ResetArrow(name))
            property.SetValue(s, usual);
    }

    private static void Slider(string id, float value, float min, float max, string format, string tip, Action<float> set, bool log = false,
        [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(value))] string from = "", string? usualOf = null)
    {
        // The setting it's for, from the call: s.Size is Size.
        var name = usualOf ?? (from.StartsWith("s.", StringComparison.Ordinal) ? from[2..].Split(' ')[0] : "");
        float? usual = s_usual is not null && UsualOf(name) is float found ? found : null;
        bool differs = usual is { } u && MathF.Abs(u - value) > 0.0005f * MathF.Max(1f, MathF.Abs(u));
        ImGui.SetNextItemWidth(MathF.Max(60f, ImGui.GetContentRegionAvail().X - ResetWidth)); // room for the arrow, so nothing jumps
        if(ImBrio.FillSlider($"###pt_{id}", ref value, min, max, format, log ? ImGuiSliderFlags.Logarithmic : ImGuiSliderFlags.None))
            set(value);
        s_changed |= ImGui.IsItemDeactivatedAfterEdit();
        Tip(tip);
        if(differs && ResetArrow(id))
            set(usual!.Value);
    }

    private static void Tip(string text)
    {
        if(ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(text);
    }
}

using Brio.UI.Controls.Stateless;
using Brio.Capabilities.World;
using Brio.Config;
using Brio.Game.World;
using Brio.UI.Widgets.Core;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using System;
using System.Linq;
using System.Numerics;

namespace Brio.UI.Widgets.World;

/// <summary>BillyBrio particles: pick a look, then play with the sliders.</summary>
public class ParticlesWidget(ParticlesCapability capability) : Widget<ParticlesCapability>(capability)
{
    public override string HeaderName => "Particles";
    public override WidgetFlags Flags => WidgetFlags.DefaultOpen | WidgetFlags.DrawBody;

    public const string LayersTip = "On: you get up to 3 pictures that line up exactly, ready to stack in Photoshop:\n- your shot without particles\n- particles_front: only the ones in front of you\n- particles_behind: only the ones behind you\n"
        + "With a normal screenshot, both go on top (the ones behind are already cut out around you).\nWith a transparent one, put particles_behind under your character.\nGlowing looks (sparkles, sparks, lightning...) match best with the layer set to Linear Dodge (Add).\n\n"
        + "Off: the particles are simply part of a normal screenshot, ReShade included.\nTransparent screenshots leave them out then.";
    private static string s_newName = "";
    private static bool s_changed;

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
                     : "Holds every particle exactly where it is: falling, spinning, glowing, everything.\nThe pause button next to Particles in the list does the same, and you can set a hotkey for it.\nScreenshots always hold them still by themselves."))
                renderer.TogglePause();
        ImGui.SameLine();
        if(ImGui.Button("Shuffle###pt_shuffle"))
        {
            s.Seed = Random.Shared.Next(1, 60000);
            s_changed = true;
        }
        Tip("A new random arrangement. Handy when one lands in a bad spot.");

        if(renderer.Status.Length > 0 && s.Enabled)
            ImGui.TextColored(new Vector4(1f, 0.6f, 0.6f, 1f), renderer.Status);

        using(ImRaii.Disabled(!s.Enabled))
            DrawScrubber(renderer, s);

        DrawLooks(renderer, config);
        s = renderer.Settings; // picking a look replaces it

        using(ImRaii.Disabled(!s.Enabled))
            DrawSliders(renderer, s);

        if(s_changed)
            config.ApplyChange();
    }

    // Like the animation scrubber: drag to any moment and they stay there until you press Play.
    private static void DrawScrubber(ParticleRenderer renderer, ParticleSettings s)
    {
        ImBrio.SeparatorText("Particle Scrubber");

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

    private static void DrawLooks(ParticleRenderer renderer, ConfigurationService config)
    {
        ImGui.Spacing();
        ImGui.TextUnformatted("Looks");
        var s = renderer.Settings;
        float right = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X;
        bool first = true;

        // Buttons that wrap to the next line when the window is narrow.
        void Flow(string label)
        {
            float w = ImGui.CalcTextSize(label).X + (ImGui.GetStyle().FramePadding.X * 2);
            if(!first)
            {
                ImGui.SameLine();
                if(ImGui.GetCursorPosX() + w > right)
                    ImGui.NewLine();
            }
            first = false;
        }

        foreach(var look in ParticleLooks.All)
        {
            Flow(look.Name);
            using(ImRaii.PushColor(ImGuiCol.Button, UI.Theming.ThemeManager.CurrentTheme.Accent.AccentColor, s.Enabled && s.Look == look.Name))
            {
                if(ImGui.Button($"{look.Name}###pt_look_{look.Name}"))
                {
                    renderer.Settings = ParticleLooks.Apply(look.Name, look.Settings, s);
                    s_changed = true;
                }
            }
            Tip(look.Tip + "\nClick again to put its sliders back.");
        }

        var saved = config.Configuration.Interface.SavedParticleLooks;
        if(saved.Count > 0)
        {
            ImGui.TextUnformatted("My looks");
            first = true;
            for(int i = 0; i < saved.Count; i++)
            {
                Flow(saved[i].Name);
                if(ImGui.Button($"{saved[i].Name}###pt_mine_{i}"))
                {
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
            ImGui.SetNextItemWidth(-1);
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

            if(s.Shape == 31)
                DrawCoins(renderer.Coins, s);

            var color = s.Color;
            if(ImGui.ColorEdit3("Color###pt_c1", ref color, ImGuiColorEditFlags.NoInputs))
                s.Color = color;
            s_changed |= ImGui.IsItemDeactivatedAfterEdit();
            ImGui.SameLine();
            color = s.Color2;
            if(ImGui.ColorEdit3("Second color###pt_c2", ref color, ImGuiColorEditFlags.NoInputs))
                s.Color2 = color;
            s_changed |= ImGui.IsItemDeactivatedAfterEdit();
            Tip("Each one gets a random mix of the two colors.");

            Slider("amount", s.Amount, 5f, 12000f, "About %.0f on screen", "How many you see at once. Stays about the same at any zoom.", x => s.Amount = x, log: true);
            Slider("size", s.Size, 0.2f, 120f, "Size %.2f", "Bigger or smaller, all of them.", x => s.Size = x, log: true);
            Slider("variety", s.Variety, 0f, 1f, "Size variety %.2f", "0 = all the same size, 1 = mostly small with a few big ones.", x => s.Variety = x);
            Slider("opacity", s.Opacity, 0f, 1f, "Opacity %.2f", "How solid they are.", x => s.Opacity = x);
            Slider("soft", s.Softness, 0.02f, 1f, "Softness %.2f", "Crisp edges on the left, fluffy on the right.", x => s.Softness = x);
            Slider("bright", s.Brightness, 0f, 3f, "Brightness %.2f", "Makes the colors themselves brighter.\nWith ReShade bloom on, bright ones glow more.", x => s.Brightness = x);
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

            ImGui.SetNextItemWidth(-1);
            string[] ways = ParticleLooks.SourceNames;
            int way = Math.Clamp(s.Source, 0, ways.Length - 1);
            if(ImGui.BeginCombo("###pt_source", $"Come from: {ways[way]}"))
            {
                for(int i = 0; i < ways.Length; i++)
                    if(ImGui.Selectable($"{ways[i]}###pt_source_{i}", i == way))
                    {
                        s.Source = i;
                        s_changed = true;
                    }
                ImGui.EndCombo();
            }
            Tip("Works with every shape: try hearts or confetti bursting from a spot.");

            if(way == 1)
            {
                Slider("sx", s.SourceX, -1.5f, 1.5f, "Left  <  Spot %.2f  >  Right", "Where the spot is in the picture. -1 and 1 are the edges.", x => s.SourceX = x);
                Slider("sy", s.SourceY, -1.5f, 1.5f, "Down  <  Spot %.2f  >  Up", "Where the spot is in the picture. -1 is the bottom edge, 1 the top.\nA bit past the edge hides where they start.", x => s.SourceY = x);
                Slider("sz", s.SourceZ, -3f, 5f, "In front  <  Spot %.2f m  >  Behind", "How far behind your character the spot is (or in front of them).", x => s.SourceZ = x);
                Slider("power", s.Power, 0f, 5f, "Burst strength %.2f", "How fast they shoot out. Rise / Fall pulls on them like gravity.", x => s.Power = x);
                Slider("waves", s.Waves, 0f, 1f, "Steady  <  %.2f  >  In waves", "Left: a constant stream. Right: separate bursts, one after the other.", x => s.Waves = x);
            }
            if(way != 0 && way != 5)
                Slider("spread", s.Spread, 0f, 3f, "Spread %.2f", way switch { 1 => "How wide they spray.", 6 => "How big the fireworks are.", _ => "How far around your character they reach." }, x => s.Spread = x);
            if(way is 3 or 4 or 5)
                Slider("power2", s.Power, 0f, 5f, way switch { 3 => "Swirl speed %.2f", 4 => "Height %.2f", _ => "Running down %.2f" },
                    way switch { 3 => "How fast the ribbons turn. Rise / Fall sets how fast they climb.", 4 => "How high it reaches off the floor.", _ => "How far some of the drops run down the lens." }, x => s.Power = x);
            if(way == 0)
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
            Tip("Nothing drifts in front of your characters' faces.");
            if(s.KeepFacesClear)
                Slider("facesize", s.FaceSize, 0.3f, 3f, "Clear area %.2f", "How much room around each face.", x => s.FaceSize = x);
        }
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

    private static void Slider(string id, float value, float min, float max, string format, string tip, Action<float> set, bool log = false)
    {
        ImGui.SetNextItemWidth(-1);
        if(ImBrio.FillSlider($"###pt_{id}", ref value, min, max, format, log ? ImGuiSliderFlags.Logarithmic : ImGuiSliderFlags.None))
            set(value);
        s_changed |= ImGui.IsItemDeactivatedAfterEdit();
        Tip(tip);
    }

    private static void Tip(string text)
    {
        if(ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(text);
    }
}

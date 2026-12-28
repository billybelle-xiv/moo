using Brio.Config;
using Brio.Entities;
using Brio.Game.Camera;
using Brio.Game.GPose;
using Brio.Game.World;
using Brio.Game.World.Clips;
using Brio.UI.Controls.Stateless;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using System;
using System.Numerics;

namespace Brio.UI.Windows.Specialized;

/// <summary>BillyBrio clips: videos, GIFs, only the particles, and the camera's move.</summary>
public class ClipWindow : Window, IDisposable
{
    private readonly GPoseService _gPose;
    private readonly ClipRecorder _clips;
    private readonly DollyService _dolly;
    private readonly ConfigurationService _config;
    private bool _changed;

    private static readonly int[] s_sizes = [0, 1440, 1080, 720, 480];
    private static readonly string[] s_sizeNames = ["Size: as big as your screen", "Size: 1440", "Size: 1080 (full HD)", "Size: 720 (good for sharing)", "Size: 480 (tiny files)"];
    private static readonly int[] s_rates = [24, 30, 60];
    private static readonly string[] s_rateNames = ["24 pictures a second (like film)", "30 pictures a second", "60 pictures a second (extra smooth)"];

    public ClipWindow(GPoseService gPose, ClipRecorder clips, DollyService dolly, ConfigurationService config) : base("Clips and camera moves###billybrio_clip_window")
    {
        Namespace = "billybrio_clip_namespace";
        _gPose = gPose;
        _clips = clips;
        _dolly = dolly;
        _config = config;
        Size = new Vector2(350, 620);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(290, 240), MaximumSize = new Vector2(700, 1400) };
        AllowBackgroundBlur = false;
        _gPose.OnGPoseStateChange += OnGPose;
    }

    public override void Draw()
    {
        ImBrio.BlurWindow();
        _changed = false;
        var s = _clips.S;
        using(ImRaii.PushColor(ImGuiCol.Text, new Vector4(0.95f, 0.62f, 0.25f, 1f)))
            ImGui.TextWrapped("Early version: recording and camera moves are brand new, so expect some bugs.");
        DrawTop(s);

        using(ImRaii.Disabled(_clips.Busy))
        {
            DrawWhat(s);
            DrawHow(s);
            if(ImGui.CollapsingHeader("Camera move###clip_h_camera", ImGuiTreeNodeFlags.DefaultOpen))
                DrawCamera();
            if(ImGui.CollapsingHeader("Moving lights###clip_h_lights"))
            {
                ImGui.TextWrapped("Select a light in the list and open Motion (moving light): it can circle your character, drive past, swing or drift. Every round is timed to fit the clip, so it loops.");
            }
        }
        if(_changed)
            _config.ApplyChange();
    }

    private void DrawTop(ClipSettings s)
    {
        float half = (ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ItemSpacing.X) * 0.5f;
        using(ImRaii.Disabled(!_gPose.IsGPosing || _clips.Finishing))
        {
            using(ImRaii.PushColor(ImGuiCol.Button, new Vector4(0.86f, 0.25f, 0.38f, 1f), _clips.Recording))
                if(ImBrio.Button(_clips.Recording ? "Stop###clip_record" : _clips.Finishing ? "Saving...###clip_record" : "Record###clip_record", _clips.Recording ? FontAwesomeIcon.Stop : FontAwesomeIcon.Video, new Vector2(half, 0),
                    "Records a clip with the settings below. The HUD hides by itself, and Esc stops it."))
                    _clips.Toggle();
            ImGui.SameLine();
            bool playing = _clips.Previewing && !_clips.PreviewPaused;
            using(ImRaii.Disabled(_clips.Busy))
                if(ImBrio.Button(playing ? "Stop###clip_preview" : "Preview###clip_preview", playing ? FontAwesomeIcon.Stop : FontAwesomeIcon.Play, new Vector2(half, 0),
                    "Plays the camera move, the lights and PixieDot over and over, without recording.\nEverything goes back when you stop."))
                    _clips.TogglePreview();
        }

        using(ImRaii.Disabled(!_gPose.IsGPosing || _clips.Busy))
        {
            float at = ClipClock.Active ? ClipClock.Time / ClipClock.Length : 0f;
            float seconds = at * (ClipClock.Active ? ClipClock.Length : s.Length);
            ImGui.SetNextItemWidth(_clips.PreviewPaused ? half : -1);
            float moment = seconds;
            float length = ClipClock.Active ? ClipClock.Length : s.Length;
            if(ImBrio.FillSlider("###clip_moment", ref moment, 0f, length, "%.2f s", ImGuiSliderFlags.AlwaysClamp))
                _clips.ShowMoment(moment / length);
            ImBrio.AttachToolTip("Drag to look at any moment of the clip.");
            if(_clips.PreviewPaused)
            {
                ImGui.SameLine();
                if(ImGui.Button("Back to your view###clip_back", new Vector2(half, 0)))
                    _clips.StopPreview();
            }
        }

        var (pictures, takes) = _clips.Estimate(ImGui.GetIO().Framerate);
        if(_clips.Recording)
            ImGui.ProgressBar(FlatBackgroundRenderer.CaptureProgress, new Vector2(-1, 0), FlatBackgroundRenderer.CaptureStage);
        else if(!_gPose.IsGPosing)
            ImGui.TextDisabled("Open GPose to record.");
        else
            ImGui.TextDisabled(s.Live ? $"{pictures} pictures, recorded as it happens." : $"{pictures} pictures, takes about {MathF.Max(1f, MathF.Ceiling(takes + 1f)):0} s at your current frame rate.");
        if(ImGui.Button("Open folder###clip_folder"))
            FlatBackgroundRenderer.OpenFolder(System.IO.Path.Combine(FlatBackgroundRenderer.TransparentPngFolder, "Clips"));
    }

    private void DrawWhat(ClipSettings s)
    {
        ImBrio.SeparatorText("What to record");
        if(ImGui.RadioButton("The whole picture###clip_whole", !s.OnlyParticles))
            Set(() => s.OnlyParticles = false);
        ImBrio.AttachToolTip("What a normal screenshot shows, moving. ReShade, BillyDrop, the camera filter and your post frame included.");
        if(ImGui.RadioButton("Only PixieDot###clip_particles", s.OnlyParticles))
            Set(() => s.OnlyParticles = true);
        ImBrio.AttachToolTip("The moving snow, petals or lanterns on nothing, to lay over a still you edited.\nThey're cut out around your characters, so the ones behind stay behind.\n\n"
            + "Take your screenshot first (with PixieDot as separate layers on, so there are none in it),\nthen record this without moving the camera. They line up exactly.");

        ImGui.SetNextItemWidth(-1);
        if(!s.OnlyParticles)
        {
            int format = Math.Clamp(s.Format, 0, 1);
            if(Choose("###clip_format", ref format, ["MP4 video", "GIF"]))
                Set(() => s.Format = format);
            ImBrio.AttachToolTip("MP4: small and sharp, for everywhere that plays videos.\nGIF: plays and repeats by itself, but has only 256 colors and gets big fast.\nGIFs are at most 720 tall or wide, and 25 pictures a second.");
        }
        else
        {
            int format = Math.Clamp(s.ParticleFormat, 0, 2);
            if(Choose("###clip_pformat", ref format, ["See-through video (.mov)", "A folder of see-through PNGs", "MP4 on black"]))
                Set(() => s.ParticleFormat = format);
            ImBrio.AttachToolTip("See-through video: for Photoshop, After Effects, Premiere and DaVinci. Put it on the layer above your picture.\n"
                + "PNGs: one picture per frame. In Photoshop: File > Open, pick the first one and tick Image Sequence.\n"
                + "MP4 on black: for phone apps that can't do see-through. Set its blend mode to Screen or Add.");
            bool split = s.SplitLayers;
            if(ImBrio.Checkbox("Front and behind as two files###clip_split", ref split))
                Set(() => s.SplitLayers = split);
            if(ParticleRenderer.Instance is not { Settings.Enabled: true })
                ImGui.TextColored(new Vector4(1f, 0.55f, 0.55f, 1f), "PixieDot is off right now.");
        }
    }

    private void DrawHow(ClipSettings s)
    {
        ImBrio.SeparatorText("Clip");
        float length = s.Length;
        ImGui.SetNextItemWidth(-1);
        if(ImBrio.FillSlider("###clip_length", ref length, 1f, 30f, "%.1f seconds", ImGuiSliderFlags.AlwaysClamp))
        {
            s.Length = length;
            if(_clips.Previewing)
                _clips.StopPreview();
        }
        _changed |= ImGui.IsItemDeactivatedAfterEdit();

        ImGui.SetNextItemWidth(-1);
        int size = Math.Max(0, Array.IndexOf(s_sizes, s.ShortSide));
        if(Choose("###clip_size", ref size, s_sizeNames))
            Set(() => s.ShortSide = s_sizes[size]);
        ImBrio.AttachToolTip("The shorter side, after cropping to your post frame. Never bigger than your screen.");
        ImGui.SetNextItemWidth(-1);
        int rate = Math.Max(0, Array.IndexOf(s_rates, s.Fps));
        if(Choose("###clip_fps", ref rate, s_rateNames))
            Set(() => s.Fps = s_rates[rate]);

        bool still = !s.Live;
        if(ImGui.RadioButton("Hold everyone still###clip_still", still))
            Set(() => s.Live = false);
        ImBrio.AttachToolTip("Your pose stays frozen while PixieDot, the lights and the camera move: a living photo.\nMade one picture at a time, so it's perfectly smooth however slow the game runs.");
        if(ImGui.RadioButton("Let them move###clip_live", s.Live))
            Set(() => s.Live = true);
        ImBrio.AttachToolTip("Records as it happens: dances, emotes, moving hair, waves.\nIt's as smooth as the game runs.");

        DrawAlive();

        bool loop = s.Loop;
        if(ImBrio.Checkbox("Loop without a jump###clip_loop", ref loop))
        {
            Set(() => s.Loop = loop);
            _clips.StopPreview();
        }
        ImBrio.AttachToolTip("The end flows back into the beginning, so it can repeat forever.\nPixieDot trades places a few at a time, and lights are timed to come out even.");
        if(s.Loop && !_dolly.Loops)
            ImGui.TextColored(new Vector4(0.95f, 0.62f, 0.25f, 1f), "This camera move ends somewhere else, so it will jump.\nTurn on There and back to fix that.");
        else if(s.Loop && s.Live && !s.OnlyParticles)
            ImGui.TextDisabled("Characters that move only loop if their animation does.");

        if(!s.Live && !s.OnlyParticles)
        {
            int clean = Math.Clamp(s.Clean, 0, 2);
            ImGui.SetNextItemWidth(-1);
            if(Choose("###clip_clean", ref clean, ["Quality: quick", "Quality: clean", "Quality: extra clean (slow)"]))
                Set(() => s.Clean = clean);
            ImBrio.AttachToolTip("How long every picture gets to settle, and how many are averaged into one.\nSee flicker or ghosting from ReShade or upscaling? Go up a step.");
        }
    }

    // One switch for the whole scene; Animation Control has one for each character.
    private static void DrawAlive()
    {
        if(!Brio.TryGetService<EntityManager>(out var entities))
            return;
        int people = 0, on = 0;
        foreach(var actor in entities.TryGetAllActors())
        {
            if(!actor.TryGetCapability<global::Brio.Capabilities.Posing.SkeletonPosingCapability>(out var posing))
                continue;
            people++;
            if(global::Brio.Game.Posing.Alive.Get(posing) is not null)
                on++;
        }
        bool alive = people > 0 && on == people;
        using(ImRaii.Disabled(people == 0))
            if(ImBrio.Checkbox("Everyone breathes and blinks###clip_alive", ref alive))
                foreach(var actor in entities.TryGetAllActors())
                    if(actor.TryGetCapability<global::Brio.Capabilities.Posing.SkeletonPosingCapability>(out var posing))
                        global::Brio.Game.Posing.Alive.Set(posing, alive ? 1f : 0f, alive);
        ImBrio.AttachToolTip("Soft breathing and blinking on top of the pose, so a still scene looks alive.\nTo change it for one character, open their Animation Control. Turn Blink off there if their eyes are closed.");
    }

    private void DrawCamera()
    {
        if(_dolly.Settings is not { } d)
        {
            ImGui.TextDisabled("Open GPose first.");
            return;
        }
        var names = new string[CameraDolly.Moves.Length];
        for(int i = 0; i < names.Length; i++)
            names[i] = CameraDolly.Moves[i].Name;
        int move = Math.Clamp(d.Move, 0, names.Length - 1);
        ImGui.SetNextItemWidth(-1);
        if(ImGui.BeginCombo("###dolly_move", names[move]))
        {
            for(int i = 0; i < names.Length; i++)
            {
                if(ImGui.Selectable($"{names[i]}###dolly_move_{i}", i == move))
                    d.Move = i;
                if(ImGui.IsItemHovered())
                    ImGui.SetTooltip(CameraDolly.Moves[i].Tip);
            }
            ImGui.EndCombo();
        }
        ImBrio.AttachToolTip("Goes from the view you have now. Your own camera isn't touched: when the clip or preview stops, you're back.\nEach camera has its own move, saved with your scenes.");
        if(d.Move == 0)
            return;

        if(d.Move == CameraDolly.MyPoints)
            DrawPoints(d);
        else
        {
            float amount = d.Amount * 100f;
            ImGui.SetNextItemWidth(-1);
            if(d.Move == CameraDolly.FullCircle)
            {
                bool other = d.Amount < 0;
                if(ImBrio.Checkbox("Other way around###dolly_other", ref other))
                    d.Amount = MathF.Max(0.1f, MathF.Abs(d.Amount)) * (other ? -1f : 1f); // never 0: that has no direction
            }
            else if(ImBrio.FillSlider("###dolly_amount", ref amount, d.Move == CameraDolly.Handheld ? 0f : -100f, 100f,
                d.Move == CameraDolly.Arc ? $"{d.Amount * 180f:0} degrees" : "Amount %.0f%%", ImGuiSliderFlags.AlwaysClamp))
                d.Amount = amount / 100f;
        }

        bool always = d.Move is CameraDolly.FullCircle or CameraDolly.Handheld || (d.Move == CameraDolly.MyPoints && d.Round && d.Points.Count > 2);
        if(!always)
        {
            bool back = d.ThereAndBack;
            if(ImBrio.Checkbox("There and back###dolly_back", ref back))
                d.ThereAndBack = back;
            ImBrio.AttachToolTip("On: it returns to where it began, so the clip loops.\nOff: one single move from start to end.");
        }
        if(d.Move is CameraDolly.Slide or CameraDolly.Rise)
        {
            bool keep = d.KeepLooking;
            if(ImBrio.Checkbox("Keep looking at your character###dolly_look", ref keep))
                d.KeepLooking = keep;
            ImBrio.AttachToolTip("The camera turns as it goes, so they stay in the same spot of the picture.");
        }
    }

    private void DrawPoints(DollySettings d)
    {
        ImGui.TextWrapped(d.Points.Count == 0 ? "Fly the camera to where the clip should begin and add that view. Then do the same for the next ones."
            : d.Points.Count == 1 ? "Now fly somewhere else and add another view." : "The camera glides through these from top to bottom.");
        using(ImRaii.Disabled(d.Points.Count >= 12))
            if(ImBrio.Button("Add this view###dolly_add", FontAwesomeIcon.Plus, new Vector2(-1, 0), "Saves where the camera is, where it looks and its zoom."))
                if(_dolly.CurrentView() is { } view)
                    d.Points.Add(view);

        int remove = -1, up = -1;
        for(int i = 0; i < d.Points.Count; i++)
        {
            using var id = ImRaii.PushId(i);
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted($"View {i + 1}");
            ImGui.SameLine(70f * ImGuiHelpers.GlobalScale);
            if(ImBrio.FontIconButton("dolly_go", FontAwesomeIcon.Eye, "Go there (free cam only)") && !_dolly.GoTo(d.Points[i]))
                Brio.PopToast("Switch this camera to a free cam (and unlock it) to jump to a saved view.", "BillyBrio");
            ImGui.SameLine();
            if(ImBrio.FontIconButton("dolly_set", FontAwesomeIcon.CameraRetro, "Replace it with the view you have now") && _dolly.CurrentView() is { } view)
                d.Points[i] = view;
            ImGui.SameLine();
            if(ImBrio.FontIconButton("dolly_up", FontAwesomeIcon.ArrowUp, "Move it up", i > 0))
                up = i;
            ImGui.SameLine();
            if(ImBrio.FontIconButton("dolly_del", FontAwesomeIcon.Trash, "Remove it"))
                remove = i;
        }
        if(up > 0)
            (d.Points[up - 1], d.Points[up]) = (d.Points[up], d.Points[up - 1]);
        if(remove >= 0)
            d.Points.RemoveAt(remove);

        if(d.Points.Count > 2)
        {
            bool round = d.Round;
            if(ImBrio.Checkbox("From the last one back to the first###dolly_round", ref round))
                d.Round = round;
            ImBrio.AttachToolTip("Goes on in a circle instead of turning around. Loops.");
        }
    }

    private void Set(Action change)
    {
        change();
        _changed = true;
    }

    private static bool Choose(string id, ref int value, string[] names)
    {
        bool picked = false;
        if(ImGui.BeginCombo(id, names[Math.Clamp(value, 0, names.Length - 1)]))
        {
            for(int i = 0; i < names.Length; i++)
                if(ImGui.Selectable($"{names[i]}{id}_{i}", i == value))
                {
                    value = i;
                    picked = true;
                }
            ImGui.EndCombo();
        }
        return picked;
    }

    // Held at a moment, the camera stays there. Without this window there's no button to get your own view back.
    public override void OnClose()
    {
        if(_clips.PreviewPaused)
            _clips.StopPreview();
    }

    private void OnGPose(bool inGPose)
    {
        if(!inGPose)
            IsOpen = false;
    }

    public void Dispose() => _gPose.OnGPoseStateChange -= OnGPose;
}

using Brio.Capabilities.Camera;
using Brio.Game.Camera;
using Brio.Game.World;
using Brio.UI.Controls.Stateless;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using System;
using System.Linq;
using System.Numerics;

namespace Brio.UI.Controls.Editors;

/// <summary>BillyBrio: a camera's own depth of field.</summary>
public static class LensEditor
{
    private static readonly (string Name, string Tip, float Amount, float Depth, float Front, float Lights, int Shape)[] s_looks =
    [
        ("Portrait", "A soft background, like a real portrait lens.", 0.4f, 0.35f, 0.6f, 0.45f, 0),
        ("Dreamy", "Very soft, with big glowing lights.", 0.8f, 0.3f, 0.8f, 0.8f, 0),
        ("Movie", "Softer background, hexagon lights.", 0.55f, 0.5f, 0.7f, 0.6f, 1),
        ("Tiny world", "Only a thin slice is sharp, so everything looks like a toy.", 1f, 0.1f, 1f, 0.5f, 0),
        ("Hearts", "Every light turns into a heart.", 0.9f, 0.35f, 0.6f, 0.95f, 2),
        ("Starlight", "Every light turns into a star.", 0.9f, 0.35f, 0.6f, 0.95f, 3),
    ];

    private static readonly string[] s_focus = ["My characters", "One of them", "Distance"];

    private static bool Slider(string label, float value, float min, float max, string format, string tip, out float now)
    {
        now = value;
        ImGui.SetNextItemWidth(ImBrio.GetRemainingWidth() - (100 * ImGuiHelpers.GlobalScale));
        bool changed = ImBrio.FillSlider(label, ref now, min, max, format);
        ImBrio.AttachToolTip(tip);
        now = Math.Clamp(now, min, max); // (Ctrl+click lets you type anything)
        return changed;
    }

    /// <summary>Returns true when the game's own blur is on, so its focus picker makes sense.</summary>
    public static bool Draw(BrioCameraCapability capability, VirtualCamera camera)
    {
        ImGui.Spacing();
        bool on = camera.Lens?.On == true;
        if(ImBrio.Checkbox("Depth of field###lens_on", ref on))
            (camera.Lens ??= new CameraLensSettings()).On = on;
        ImBrio.AttachToolTip("BillyBrio's own depth of field: what's behind (and in front of) your characters gets blurry, like with a real lens.\nEvery camera has its own, and it's saved with your scenes and camera presets.");

        if(on && camera.Lens is { } s)
        {
            ImGui.Indent();
            if(LensBlur.BlockedByBillyDrop)
                ImGui.TextDisabled("BillyDrop is on: your own picture there gets this blur.");
            else if(LensBlur.Instance?.Status is { Length: > 0 } status)
                ImGui.TextWrapped(status);

            float gap = ImGui.GetStyle().ItemSpacing.X, wide = (ImGui.GetContentRegionAvail().X - (gap * 2f)) / 3f;
            for(int i = 0; i < s_looks.Length; i++)
            {
                var look = s_looks[i];
                if(i % 3 != 0)
                    ImGui.SameLine();
                bool now = s.Shape == look.Shape && MathF.Abs(s.Amount - look.Amount) + MathF.Abs(s.Depth - look.Depth) + MathF.Abs(s.Front - look.Front) + MathF.Abs(s.Lights - look.Lights) < 0.005f;
                if(ImBrio.ToggelButton($"{look.Name}###lens_look_{i}", new Vector2(wide, 0), now, hoverText: look.Tip))
                    (s.Amount, s.Depth, s.Front, s.Lights, s.Shape) = (look.Amount, look.Depth, look.Front, look.Lights, look.Shape);
            }

            int focus = Math.Clamp(s.FocusOn, 0, 2);
            ImGui.TextDisabled("Focus on");
            if(ImBrio.ButtonSelectorStrip("lens_focus", Vector2.Zero, ref focus, s_focus))
            {
                if(focus == 2 && s.FocusOn != 2 && LensBlur.Instance?.FocusNow is > 0f and var at)
                    s.Distance = at; // from where it is now
                s.FocusOn = focus;
            }
            if(s.FocusOn == 1)
                DrawWho(capability, s);
            else if(s.FocusOn == 2 && Slider("Distance###lens_distance", s.Distance, 0.2f, 50f, "%.2f m", "How far from the camera it's sharp.", out var distance))
                s.Distance = distance;

            if(Slider("Blur###lens_amount", s.Amount, 0f, 1f, "%.2f", "How blurry it gets.", out var amount))
                s.Amount = amount;
            if(Slider("Sharp zone###lens_depth", s.Depth, 0f, 5f, "%.2f m", "This far in front of and behind the focus it's still sharp.", out var depth))
                s.Depth = depth;
            if(Slider("In front###lens_front", s.Front, 0f, 1f, "%.2f", "How much of the blur things in front of the focus get.", out var front))
                s.Front = front;
            if(Slider("Glowing lights###lens_lights", s.Lights, 0f, 1f, "%.2f", "How much bright spots grow into the shape below.", out var lights))
                s.Lights = lights;
            int shape = Math.Clamp(s.Shape, 0, LensBlur.ShapeNames.Length - 1);
            if(ImBrio.ButtonSelectorStrip("lens_shape", Vector2.Zero, ref shape, LensBlur.ShapeNames))
                s.Shape = shape;
            ImBrio.AttachToolTip("The shape of blurry lights.");

            bool keep = s.KeepSharp;
            if(ImBrio.Checkbox("Keep all my characters sharp###lens_keep", ref keep))
                s.KeepSharp = keep;
            ImBrio.AttachToolTip("On: nobody gets blurry, wherever they stand.\nOff: characters get blurry too when they're out of focus.");
            if(Slider("Hair edges###lens_hair", s.Hair, 0f, 1f, "%.2f", "Less blur right next to someone sharp, so fine hair isn't washed away.\nLower it when you see a sharp rim around them.", out var hair))
                s.Hair = hair;

            if(LensBlur.Instance is { } lens)
            {
                bool show = lens.ShowFocus;
                if(ImBrio.Checkbox("Show what's in focus###lens_show", ref show))
                    lens.ShowFocus = show;
                ImBrio.AttachToolTip("Blue is blurry behind the focus, orange is blurry in front of it. Never in a screenshot.");
            }
            if(ImGui.SmallButton("Same on all my cameras###lens_all") && VirtualCameraManager.Instance is { } cameras)
            {
                foreach(var other in cameras.GetAllCameras().Append(cameras.GetDefaultCamera()))
                    if(other?.VirtualCamera is { } view && view != camera)
                        view.Lens = s.Clone();
            }
            ImGui.Unindent();
        }

        if(global::Brio.Game.GPose.VanillaBlurService.Instance is not { } game)
            return true;
        bool vanilla = game.On;
        if(ImBrio.Checkbox("The game's own depth of field###lens_vanilla", ref vanilla))
            game.On = vanilla;
        ImBrio.AttachToolTip("Off when GPose opens (Settings has a switch for that).");
        return vanilla;
    }

    private static void DrawWho(BrioCameraCapability capability, CameraLensSettings s)
    {
        ImGui.SetNextItemWidth(ImBrio.GetRemainingWidth() - (100 * ImGuiHelpers.GlobalScale));
        using var combo = ImRaii.Combo("Who###lens_who", s.FocusName.Length > 0 ? s.FocusName : "Pick someone");
        if(!combo.Success)
            return;
        foreach(var actor in capability._entityManager.TryGetAllActors().Where(a => !global::Brio.Game.Actor.OverworldHideService.IsClearedActor(a.GameObject)))
            if(ImGui.Selectable($"{actor.FriendlyName}###lens_who_{actor.Id}", actor.FriendlyName == s.FocusName))
                s.FocusName = actor.FriendlyName;
    }
}

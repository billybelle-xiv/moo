using Brio.Game.Camera;
using Brio.Game.World;
using Brio.UI.Controls.Stateless;
using Dalamud.Bindings.ImGui;
using Dalamud.Bindings.ImGuizmo;
using Dalamud.Interface.Utility;
using System;
using System.Numerics;

namespace Brio.UI.Widgets.World;

// BillyBrio: where your own picture is, and the handles to move it.
public partial class BillydropWidget
{
    private const int PictureGizmoId = 271828;

    private static readonly (string Name, string Tip, float Yaw, float Pitch, float Roll)[] s_perspectives =
    [
        ("Straight", "Flat, right from the front.", 0f, 0f, 0f),
        ("From the left", "Like standing at its left side: the right side goes off into the distance.", 28f, 0f, 0f),
        ("From the right", "Like standing at its right side: the left side goes off into the distance.", -28f, 0f, 0f),
        ("Tilted", "Like a camera that isn't held straight.", 0f, 0f, 10f),
        ("Looking up", "From low down: the top goes off into the distance. Makes everything tall.", 0f, -28f, 0f),
        ("Looking down", "From high up: the bottom goes off into the distance.", 0f, 28f, 0f),
        ("Low corner", "From low down at the left, for a dramatic shot.", 24f, -20f, 0f),
        ("High corner", "From high up at the right.", -24f, 20f, 0f),
    ];

    private static readonly string[] s_pictureTools = ["Move", "Turn", "Size"];
    private static bool s_pictureHandles, s_pictureHeld;
    private static int s_pictureTool;

    private static void DrawPicturePlace(FlatBackgroundSettings s)
    {
        if(FlatBackgroundRenderer.Instance is not { } renderer)
            return;
        bool ready = renderer.PictureReady(s);

        bool stands = s.PictureInWorld;
        if(ImBrio.Checkbox("Stand it behind my characters###flatbg_pic_world", ref stands))
            (s.PictureInWorld, s.PicturePlaced, s.PictureYaw, s.PicturePitch, s.PictureRoll) = (stands, false, 0f, 0f, 0f);
        ImBrio.AttachToolTip("Off: it stays on the screen, whatever the camera does.\nOn: it stands there like a big photo wall. The camera moves around it and zooms in on it.");
        if(s.PictureInWorld)
        {
            ImGui.SameLine();
            if(ImGui.SmallButton("Put it there again###flatbg_pic_again"))
                (s.PicturePlaced, s.PictureYaw, s.PicturePitch, s.PictureRoll) = (false, 0f, 0f, 0f);
            ImBrio.AttachToolTip("Behind your characters, the way you're looking now, as big as the screen.");
        }

        ImBrio.Checkbox("Handles on the screen###flatbg_pic_handles", ref s_pictureHandles);
        ImBrio.AttachToolTip("Move, turn and resize it right on the screen, like with the pose tools.");
        if(s_pictureHandles)
            ImBrio.ButtonSelectorStrip("flatbg_pic_tool", Vector2.Zero, ref s_pictureTool, s_pictureTools);

        if(s.PictureInWorld)
        {
            if(Slider("Size###flatbg_pic_tall", s.PictureTall, 0.5f, 30f, "%.1f m", "How tall it is.", out var tall))
                s.PictureTall = Math.Clamp(tall, 0.1f, 200f);
            var spot = s.PictureSpot;
            ImGui.SetNextItemWidth(SliderWidth);
            if(ImGui.DragFloat3("Place###flatbg_pic_spot", ref spot, 0.02f, 0f, 0f, "%.2f"))
                s.PictureSpot = spot;
            ImBrio.AttachToolTip("Where its middle is. The handles are easier.");
        }
        else
        {
            if(Slider("Zoom###flatbg_pic_zoom", s.PictureZoom, 0.1f, 4f, "%.2fx", "1 = it just covers the screen. Below that you see your backdrop color around it.", out var zoom))
                s.PictureZoom = Math.Clamp(zoom, 0.02f, 20f);
            if(ImGui.SmallButton("Show all of it###flatbg_pic_whole") && ready)
                (s.PictureZoom, s.PictureMoveX, s.PictureMoveY, s.PictureYaw, s.PicturePitch, s.PictureRoll) = (renderer.WholePictureZoom, 0f, 0f, 0f, 0f, 0f);
            ImBrio.AttachToolTip("The whole picture, with nothing cut off.");
            ImGui.SameLine();
            if(ImGui.SmallButton("Fill the screen###flatbg_pic_fill") && renderer.CoverZoom(s) is { } fill)
                s.PictureZoom = fill;
            ImBrio.AttachToolTip("Just big enough that there's no empty edge.");
            if(Slider("Left / Right###flatbg_pic_x", s.PictureMoveX, -2f, 2f, "%.2f", "1 = as far as the screen is tall.", out var x))
                s.PictureMoveX = Math.Clamp(x, -20f, 20f);
            if(Slider("Up / Down###flatbg_pic_y", s.PictureMoveY, -2f, 2f, "%.2f", "1 = as far as the screen is tall.", out var y))
                s.PictureMoveY = Math.Clamp(y, -20f, 20f);
        }

        ImGui.TextDisabled("Perspective");
        float gap = ImGui.GetStyle().ItemSpacing.X, wide = (ImGui.GetContentRegionAvail().X - gap) / 2f;
        for(int i = 0; i < s_perspectives.Length; i++)
        {
            var p = s_perspectives[i];
            if(i % 2 == 1)
                ImGui.SameLine();
            bool now = MathF.Abs(s.PictureYaw - p.Yaw) + MathF.Abs(s.PicturePitch - p.Pitch) + MathF.Abs(s.PictureRoll - p.Roll) < 0.5f;
            if(ImBrio.ToggelButton($"{p.Name}###flatbg_pic_look_{i}", new Vector2(wide, 0), now, hoverText: p.Tip))
                renderer.TurnPicture(s, p.Yaw, p.Pitch, p.Roll);
        }
        if(Slider("Turn###flatbg_pic_yaw", s.PictureYaw, -60f, 60f, "%.0f\u00b0", "One side goes off into the distance.", out var yaw))
            s.PictureYaw = yaw;
        if(Slider("Lean###flatbg_pic_pitch", s.PicturePitch, -60f, 60f, "%.0f\u00b0", "The top or the bottom goes off into the distance.", out var pitch))
            s.PicturePitch = pitch;
        if(Slider("Tilt###flatbg_pic_roll", s.PictureRoll, -180f, 180f, "%.0f\u00b0", "Like a picture that hangs crooked.", out var roll))
            s.PictureRoll = roll;

        if(s_pictureHandles && ready)
            DrawPictureHandles(s);
        else
            s_pictureHeld = false;
    }

    private static unsafe void DrawPictureHandles(FlatBackgroundSettings s)
    {
        var io = ImGui.GetIO();
        if(FlatBackgroundRenderer.IsCapturing || io.DisplaySize.X <= 0 || io.DisplaySize.Y <= 0)
            return;

        // On the screen it has a camera of its own, one that never moves.
        Matrix4x4 view = Matrix4x4.Identity, lens;
        if(s.PictureInWorld)
        {
            if(!s.PicturePlaced || !Brio.TryGetService<CameraService>(out var cameras))
                return;
            var camera = cameras.GetCurrentCamera();
            if(camera == null)
                return;
            view = camera->GetViewMatrix();
            lens = camera->GetProjectionMatrix();
        }
        else
            lens = Matrix4x4.CreatePerspectiveFieldOfView(2f * MathF.Atan(0.5f / FlatBackgroundRenderer.PictureDeep), io.DisplaySize.X / io.DisplaySize.Y, 0.01f, 100f);

        float size = s.PictureInWorld ? s.PictureTall : s.PictureZoom;
        var place = Matrix4x4.CreateScale(size) * Matrix4x4.CreateFromQuaternion(FlatBackgroundRenderer.PictureTurn(s));
        place.Translation = s.PictureInWorld ? s.PictureSpot : new Vector3(s.PictureMoveX, s.PictureMoveY, -FlatBackgroundRenderer.PictureDeep);

        var (tool, mode) = s_pictureTool switch
        {
            0 => (s.PictureInWorld ? ImGuizmoOperation.Translate : ImGuizmoOperation.TranslateX | ImGuizmoOperation.TranslateY, s.PictureInWorld ? ImGuizmoMode.Local : ImGuizmoMode.World),
            1 => (ImGuizmoOperation.Rotate, ImGuizmoMode.Local),
            _ => (ImGuizmoOperation.Scaleu, ImGuizmoMode.Local),
        };

        var screen = ImGui.GetMainViewport().Pos;
        ImGuiHelpers.SetNextWindowPosRelativeMainViewport(Vector2.Zero, ImGuiCond.Always);
        ImGui.SetNextWindowSize(io.DisplaySize);
        var flags = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoMove
            | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoBringToFrontOnFocus | ImGuiWindowFlags.NoNav;
        if(!s_pictureHeld)
            flags |= ImGuiWindowFlags.NoInputs; // (clicks go to the game and your characters, except while you drag)
        if(ImGui.Begin("###flatbg_pic_handle_layer", flags))
        {
            ImGuizmo.SetID(PictureGizmoId);
            ImGuizmo.BeginFrame();
            ImGuizmo.SetRect(screen.X, screen.Y, io.DisplaySize.X, io.DisplaySize.Y);
            ImGuizmo.SetOrthographic(false);
            ImGuizmo.SetDrawlist();
            ImGuizmo.Enable(true);
            if(ImGuizmo.Manipulate(ref view, ref lens, tool, mode, ref place))
                TakeOver(s, place);
            s_pictureHeld = ImGuizmo.IsUsing() && ImGui.IsMouseDown(ImGuiMouseButton.Left);
            ImGuizmo.SetID(0);
        }
        ImGui.End();
    }

    private static void TakeOver(FlatBackgroundSettings s, Matrix4x4 place)
    {
        float size = new Vector3(place.M11, place.M12, place.M13).Length();
        if(!float.IsFinite(size) || size < 0.0001f || !float.IsFinite(place.M41 + place.M42 + place.M43))
            return;
        switch(s_pictureTool)
        {
            case 0 when s.PictureInWorld:
                s.PictureSpot = place.Translation;
                break;
            case 0:
                (s.PictureMoveX, s.PictureMoveY) = (Math.Clamp(place.M41, -20f, 20f), Math.Clamp(place.M42, -20f, 20f));
                break;
            case 1:
                var turned = FlatBackgroundRenderer.TurnToDegrees(Matrix4x4.CreateScale(1f / size) * place);
                float yaw = turned.X - (s.PictureInWorld ? s.PictureFacing : 0f);
                (s.PictureYaw, s.PicturePitch, s.PictureRoll) = (MathF.IEEERemainder(yaw, 360f), turned.Y, turned.Z);
                break;
            default:
                if(s.PictureInWorld)
                    s.PictureTall = Math.Clamp(size, 0.1f, 200f);
                else
                    s.PictureZoom = Math.Clamp(size, 0.02f, 20f);
                break;
        }
    }
}

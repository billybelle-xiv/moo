using Brio.Game.World;
using Brio.UI.Controls.Stateless;
using Dalamud.Bindings.ImGui;
using System;

namespace Brio.UI.Widgets.World;

// BillyBrio: blur on your own picture.
public partial class BillydropWidget
{
    private static void DrawPictureDepth(FlatBackgroundSettings s)
    {
        if(Slider("Blur###flatbg_pic_blur", s.PictureBlur, 0f, 1f, "%.2f", "All of it out of focus, like behind someone in a real photo. A little makes your character stand out.", out var blur))
            s.PictureBlur = Math.Clamp(blur, 0f, 1f);
        if(Slider("Depth###flatbg_pic_depth", s.PictureDepth, 0f, 1f, "%.2f", "Depth of field for the picture: the ground at your feet stays sharp and it gets blurrier into the distance,\nlike a camera that focuses on your character.", out var depth))
            s.PictureDepth = Math.Clamp(depth, 0f, 1f);
        if(s.PictureDepth > 0f)
        {
            ImGui.Indent();
            if(Slider("Horizon###flatbg_pic_horizon", s.PictureHorizon, 0f, 0.95f, "%.2f", "Where the ground in the picture ends. 0 = at the top, 1 = at the bottom.\nFor a picture without any ground, use Blur.", out var horizon))
                s.PictureHorizon = Math.Clamp(horizon, 0f, 0.95f);
            if(Slider("Sharp up to###flatbg_pic_sharp", s.PictureSharp, 0.1f, 1.2f, "%.2f", "Where your character stands in the picture: from here down it's sharp.", out var sharp))
                s.PictureSharp = Math.Clamp(sharp, 0.1f, 1.5f);
            ImGui.Unindent();
        }
        if((s.PictureDepth > 0f || s.PictureBlur > 0f)
            && Slider("Glowing lights###flatbg_pic_glow", s.PictureGlow, 0f, 1f, "%.2f", "Lamps and other bright spots grow into soft discs when they're blurry.", out var glow))
            s.PictureGlow = Math.Clamp(glow, 0f, 1f);
        if(LensBlur.Instance?.Current is not null)
            ImGui.TextDisabled("This camera's depth of field blurs it too.");
    }
}

using System;

namespace Brio.UI.Theming;

/// <summary>
/// BillyBrio's colorways. Each one is five colors; everything else (buttons, frames, borders,
/// hover states...) is mixed from those, so a new colorway is a single line.
/// </summary>
public static class Colorways
{
    private readonly record struct Rgb(int R, int G, int B)
    {
        public Rgb Mix(Rgb other, float t) => new(
            (int)MathF.Round(R + ((other.R - R) * t)),
            (int)MathF.Round(G + ((other.G - G) * t)),
            (int)MathF.Round(B + ((other.B - B) * t)));

        public uint At(float alpha = 1f)
            => ((uint)Math.Clamp((int)MathF.Round(alpha * 255f), 0, 255) << 24) | ((uint)B << 16) | ((uint)G << 8) | (uint)R;
    }

    //                                  name               window              text                accent (filled)     soft (icons, marks)
    public static Theme Midnight { get; } = Make("Midnight", new(18, 19, 28), new(236, 237, 246), new(108, 96, 232), new(166, 158, 255));
    public static Theme Sakura { get; } = Make("Sakura", new(31, 21, 28), new(250, 236, 242), new(208, 78, 130), new(255, 160, 198));
    public static Theme Lavender { get; } = Make("Lavender", new(27, 23, 38), new(242, 236, 252), new(142, 100, 218), new(206, 176, 255));
    public static Theme Ocean { get; } = Make("Ocean", new(14, 25, 34), new(228, 241, 248), new(22, 128, 172), new(112, 208, 242));
    public static Theme Matcha { get; } = Make("Matcha", new(21, 28, 22), new(236, 243, 232), new(76, 136, 82), new(162, 214, 160));
    public static Theme Peach { get; } = Make("Peach", new(34, 25, 22), new(252, 239, 231), new(204, 94, 56), new(255, 178, 142));
    public static Theme Noir { get; } = Make("Noir", new(17, 17, 18), new(240, 240, 240), new(98, 98, 106), new(214, 214, 220));
    public static Theme StrawberryMilk { get; } = Make("Strawberry Milk", new(253, 246, 248), new(74, 54, 64), new(247, 172, 198), new(204, 70, 122), light: true);

    public static Theme[] All { get; } = [Midnight, Sakura, Lavender, Ocean, Matcha, Peach, Noir, StrawberryMilk];

    private static Theme Make(string name, Rgb bg, Rgb text, Rgb accent, Rgb soft, bool light = false)
    {
        // See-through layers of the text color sit on top of the window, so they work with the blur too.
        // On a light window they need to be a little stronger to show.
        uint Layer(float alpha) => text.At(light ? alpha * 1.35f : alpha);

        return new Theme
        {
            Name = name,
            Preview = new ThemePreview(bg.At(), text.At(), accent.At(), soft.At(), bg.Mix(text, 0.16f).At()),
            Accent = new ThemeAccent
            {
                AccentColor = accent.At(),
                AccentColorLight = soft.At(),
                AccentColorStrong = accent.At(),
                AccentColorDim = accent.At(0.55f),
                AccentCheckMark = soft.At(),
                AccentButtonHovered = accent.At(0.42f),
                AccentTabActive = accent.At(),
                AccentTabUnfocusedActive = accent.At(0.6f),
            },
            Text = new ThemeText
            {
                Text = text.At(),
                TextDisabled = text.Mix(bg, 0.42f).At(),
                TextSelectedBg = accent.At(0.5f),
            },
            Window = new ThemeWindow
            {
                WindowBg = bg.At(),
                ChildBg = Layer(0.028f),
                PopupBg = bg.Mix(text, 0.045f).At(),
                Border = Layer(0.085f),
                BorderShadow = 0,
                TitleBg = bg.At(0.93f),
                TitleBgActive = bg.Mix(accent, 0.10f).At(0.97f),
                TitleBgCollapsed = bg.At(0.85f),
                MenuBarBg = Layer(0.05f),
            },
            Frame = new ThemeFrame
            {
                FrameBg = Layer(0.075f),
                FrameBgHovered = Layer(0.12f),
                FrameBgActive = Layer(0.16f),
            },
            Scrollbar = new ThemeScrollbar
            {
                ScrollbarBg = 0,
                ScrollbarGrab = Layer(0.16f),
                ScrollbarGrabHovered = Layer(0.26f),
                ScrollbarGrabActive = accent.At(),
            },
            Slider = new ThemeSlider
            {
                SliderGrab = soft.At(),
                SliderGrabActive = text.At(),
            },
            Button = new ThemeButton
            {
                Button = Layer(0.085f),
                ButtonHovered = accent.At(0.42f),
                ButtonActive = accent.At(0.7f),
            },
            Header = new ThemeHeader
            {
                Header = Layer(0.055f),
                HeaderHovered = accent.At(0.28f),
                HeaderActive = accent.At(0.42f),
            },
            Separator = new ThemeSeparator
            {
                Separator = Layer(0.10f),
                SeparatorHovered = accent.At(0.6f),
                SeparatorActive = accent.At(),
            },
            Tab = new ThemeTab
            {
                Tab = Layer(0.06f),
                TabHovered = accent.At(0.4f),
                TabActive = accent.At(),
                TabUnfocused = Layer(0.04f),
                TabUnfocusedActive = accent.At(0.6f),
            },
            Docking = new ThemeDocking
            {
                DockingPreview = accent.At(0.4f),
                DockingEmptyBg = bg.At(),
            },
            Table = new ThemeTable
            {
                TableHeaderBg = Layer(0.08f),
                TableBorderStrong = Layer(0.14f),
                TableBorderLight = Layer(0.08f),
                TableRowBg = 0,
                TableRowBgAlt = Layer(0.03f),
            },
            Misc = new ThemeMisc
            {
                ResizeGrip = 0,
                ResizeGripHovered = accent.At(0.5f),
                ResizeGripActive = accent.At(),
                PlotLines = soft.At(),
                DragDropTarget = soft.At(),
                NavHighlight = accent.At(0.7f),
                NavWindowingDimBg = bg.At(0.2f),
                NavWindowingHighlight = text.At(0.35f),
            },
        };
    }
}

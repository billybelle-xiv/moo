
namespace Brio.UI.Controls.Core;

public static class UIConstants
{
    // The color of an icon that's switched on: the colorway's own, or Brio's orange with a classic theme.
    public static uint ToggleButtonActive => Theming.ThemeManager.CurrentTheme.Preview is { } colors ? colors.Soft : 0xFF0050FF;
    public const uint Transparent = 0x00000000;

    public const uint SlightGrey = 0xFF999999;

    public const uint GizmoBlue = 0x88FF3333;
    public const uint GizmoGreen = 0x8833FF33;
    public const uint GizmoRed = 0x883333FF;

    public const uint GizmoMagenta = 0xFFB500FF;

}

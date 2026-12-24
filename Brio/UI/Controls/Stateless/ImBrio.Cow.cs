using Dalamud.Bindings.ImGui;
using System.Numerics;

namespace Brio.UI.Controls.Stateless;

public static partial class ImBrio
{
    /// <summary>
    /// BillyBrio's little cow, drawn from plain shapes so she's sharp at any size and reads on any colorway.
    /// She's about 2.4 x <paramref name="size"/> wide, ears included.
    /// </summary>
    public static void DrawCow(ImDrawListPtr drawList, Vector2 center, float size)
    {
        const uint ink = 0xFF322634, white = 0xFFFAFCFF, pink = 0xFFC4B2FF, cream = 0xFFB2E2FA;
        const uint patch = 0xFF3A2E3C, darkEar = 0xFF7A6478, nose = 0xFF785CBE;

        // First everything a bit bigger in dark for the outline, then the colors on top.
        for(int layer = 0; layer < 2; layer++)
        {
            bool outline = layer == 0;
            float grow = outline ? 0.13f : 0f;

            // horns and ears
            Triangle(new(-0.62f, -1.12f - (grow * 1.6f)), new(-0.20f + grow, -0.55f), new(-0.66f - grow, -0.45f), outline ? ink : cream);
            Triangle(new(0.62f, -1.12f - (grow * 1.6f)), new(0.66f + grow, -0.45f), new(0.20f - grow, -0.55f), outline ? ink : cream);
            Circle(-0.90f, -0.26f, 0.27f + grow, outline ? ink : white);
            Circle(0.90f, -0.26f, 0.27f + grow, outline ? ink : darkEar);

            // head and muzzle
            Box(new(-0.74f - grow, -0.72f - grow), new(0.74f + grow, 0.62f + grow), 0.58f, outline ? ink : white);
            Box(new(-0.62f - grow, 0.14f - grow), new(0.62f + grow, 0.94f + grow), 0.40f, outline ? ink : pink);
        }

        // the patch, eyes and nostrils
        Circle(0.36f, -0.28f, 0.34f, patch);
        Circle(-0.34f, -0.20f, 0.125f, ink);
        Circle(0.36f, -0.20f, 0.125f, white);
        Circle(-0.24f, 0.52f, 0.10f, nose);
        Circle(0.24f, 0.52f, 0.10f, nose);

        void Circle(float x, float y, float radius, uint color) => drawList.AddCircleFilled(center + (new Vector2(x, y) * size), radius * size, color, 18);
        void Box(Vector2 min, Vector2 max, float rounding, uint color) => drawList.AddRectFilled(center + (min * size), center + (max * size), color, rounding * size);
        void Triangle(Vector2 a, Vector2 b, Vector2 c, uint color) => drawList.AddTriangleFilled(center + (a * size), center + (b * size), center + (c * size), color);
    }
}

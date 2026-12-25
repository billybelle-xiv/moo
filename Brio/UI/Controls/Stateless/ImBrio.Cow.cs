using Dalamud.Bindings.ImGui;
using System;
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

    /// <summary>
    /// The strawberry cow of the report and suggestion popups: a whole little cow sitting down, with pink patches, happy eyes and a flower.
    /// She's about 2.6 x <paramref name="size"/> wide and 3.5 x tall. <paramref name="time"/> makes her bob and her heart float.
    /// </summary>
    public static void DrawStrawberryCow(ImDrawListPtr drawList, Vector2 center, float size, float time)
    {
        const uint ink = 0xFF4A2E5A, white = 0xFFFAFCFF, pink = 0xFFC4B2FF, patch = 0xFFB08CFF, cream = 0xFFB2E2FA;
        const uint blush = 0xFFA078FF, nose = 0xFF785CBE, petal = 0xFFFFFFFF, yellow = 0xFF5CCBFF, heart = 0xFF8A4CFF;

        float bob = MathF.Abs(MathF.Sin(time * 2.6f)) * -0.12f; // little hops, the body stays put

        for(int layer = 0; layer < 2; layer++)
        {
            bool outline = layer == 0;
            float grow = outline ? 0.11f : 0f;

            // body, belly and the feet in front
            Box(new(-0.72f - grow, 0.35f - grow), new(0.72f + grow, 1.62f + grow), 0.60f, outline ? ink : white);
            if(!outline)
            {
                Circle(0.50f, 0.98f, 0.20f, patch);
                Circle(-0.56f, 1.18f, 0.13f, patch);
            }
            Circle(-0.46f, 1.50f, 0.27f + grow, outline ? ink : white);
            Circle(0.46f, 1.50f, 0.27f + grow, outline ? ink : white);
            if(!outline)
            {
                Circle(-0.46f, 1.54f, 0.16f, pink);
                Circle(0.46f, 1.54f, 0.16f, pink);
            }
        }

        for(int layer = 0; layer < 2; layer++)
        {
            bool outline = layer == 0;
            float grow = outline ? 0.11f : 0f;

            // stubby horns and floppy ears
            Circle(-0.46f, -1.02f + bob, 0.17f + grow, outline ? ink : cream);
            Circle(0.46f, -1.02f + bob, 0.17f + grow, outline ? ink : cream);
            Box(new(-1.30f - grow, -0.52f - grow + bob), new(-0.70f + grow, -0.12f + grow + bob), 0.20f, outline ? ink : white);
            Box(new(0.70f - grow, -0.52f - grow + bob), new(1.30f + grow, -0.12f + grow + bob), 0.20f, outline ? ink : patch);

            // a big round head
            Box(new(-0.95f - grow, -1.00f - grow + bob), new(0.95f + grow, 0.62f + grow + bob), 0.78f, outline ? ink : white);
        }

        // the patch around one eye, muzzle, blush
        Circle(0.46f, -0.32f + bob, 0.36f, patch);
        Box(new(-0.46f, 0.02f + bob), new(0.46f, 0.50f + bob), 0.24f, pink);
        Circle(-0.15f, 0.22f + bob, 0.065f, nose);
        Circle(0.15f, 0.22f + bob, 0.065f, nose);
        Circle(-0.68f, 0.04f + bob, 0.13f, blush);
        Circle(0.68f, 0.04f + bob, 0.13f, blush);

        // happy closed eyes
        Arc(-0.44f, -0.18f + bob, 0.17f);
        Arc(0.44f, -0.18f + bob, 0.17f);

        // a flower by her ear
        for(int i = 0; i < 5; i++)
        {
            var (sin, cos) = MathF.SinCos((i * MathF.Tau / 5f) - (MathF.PI / 2f));
            Circle(-0.62f + (cos * 0.17f), -0.80f + (sin * 0.17f) + bob, 0.155f, ink);
        }
        for(int i = 0; i < 5; i++)
        {
            var (sin, cos) = MathF.SinCos((i * MathF.Tau / 5f) - (MathF.PI / 2f));
            Circle(-0.62f + (cos * 0.15f), -0.80f + (sin * 0.15f) + bob, 0.115f, petal);
        }
        Circle(-0.62f, -0.80f + bob, 0.10f, yellow);

        // and a heart that pops up, floats and shrinks away
        float rise = (time * 0.45f) % 1f;
        float h = 0.13f * MathF.Min(1f, MathF.Min(rise * 6f, (1f - rise) * 2.5f));
        float hx = 1.14f + (MathF.Sin(rise * 6f) * 0.06f), hy = -0.85f - (rise * 0.75f);
        Circle(hx - (h * 0.92f), hy, h, heart);
        Circle(hx + (h * 0.92f), hy, h, heart);
        drawList.AddTriangleFilled(center + (new Vector2(hx - (h * 1.72f), hy + (h * 0.60f)) * size), center + (new Vector2(hx + (h * 1.72f), hy + (h * 0.60f)) * size), center + (new Vector2(hx, hy + (h * 2.35f)) * size), heart);
        drawList.AddTriangleFilled(center + (new Vector2(hx - h, hy) * size), center + (new Vector2(hx + h, hy) * size), center + (new Vector2(hx, hy + (h * 1.6f)) * size), heart);

        void Circle(float x, float y, float radius, uint color) => drawList.AddCircleFilled(center + (new Vector2(x, y) * size), radius * size, color, 24);
        void Box(Vector2 min, Vector2 max, float rounding, uint color) => drawList.AddRectFilled(center + (min * size), center + (max * size), color, rounding * size);
        void Arc(float x, float y, float radius)
        {
            drawList.PathArcTo(center + (new Vector2(x, y) * size), radius * size, MathF.PI * 1.08f, MathF.PI * 1.92f, 12);
            drawList.PathStroke(ink, ImDrawFlags.None, MathF.Max(1.5f, size * 0.09f));
        }
    }
}

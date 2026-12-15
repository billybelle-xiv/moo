using Brio.Entities.World;
using Brio.Game.World.Lights;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Brio.Game.World;

/// <summary>
/// BillyBrio: coloring lights like a cinematographer: color temperature (Kelvin) with a
/// green/magenta tint, real gel colors, and color schemes for the whole rig.
/// Colors here are "how it looks" (0..1); a light stores color as look² × 6.
/// </summary>
public static class LightColors
{
    public static Vector3 ToLight(Vector3 look) => look * look * 6f;
    public static Vector3 FromLight(Vector3 stored) => Vector3.SquareRoot(Vector3.Max(stored, Vector3.Zero) / 6f);

    // ---------- Color temperature ----------

    public static readonly (float K, string Name)[] KelvinMarks =
    [
        (1900, "Candle"), (2700, "Home lamp"), (3200, "Tungsten"), (4300, "Golden hour"),
        (5600, "Daylight"), (6500, "Overcast"), (8000, "Shade"), (11000, "Blue hour"),
    ];

    public static string KelvinName(float k)
    {
        var best = KelvinMarks[0];
        foreach(var m in KelvinMarks)
            if(MathF.Abs(m.K - k) < MathF.Abs(best.K - k))
                best = m;
        return best.Name;
    }

    /// <summary>Blackbody color for a temperature (Tanner Helland's fit), brightest channel = 1.</summary>
    public static Vector3 Kelvin(float kelvin)
    {
        float t = Math.Clamp(kelvin, 1000f, 40000f) / 100f;
        float r, g, b;
        if(t <= 66f)
        {
            r = 255f;
            g = (99.4708025861f * MathF.Log(t)) - 161.1195681661f;
            b = t <= 19f ? 0f : (138.5177312231f * MathF.Log(t - 10f)) - 305.0447927307f;
        }
        else
        {
            r = 329.698727446f * MathF.Pow(t - 60f, -0.1332047592f);
            g = 288.1221695283f * MathF.Pow(t - 60f, -0.0755148492f);
            b = 255f;
        }
        var c = Vector3.Clamp(new Vector3(r, g, b) / 255f, Vector3.Zero, Vector3.One);
        float max = MathF.Max(c.X, MathF.Max(c.Y, c.Z));
        return max > 0 ? c / max : Vector3.One;
    }

    /// <summary>Green (-1) to magenta (+1), like correcting a light with Plus/Minus Green.</summary>
    public static Vector3 ApplyTint(Vector3 c, float tint)
    {
        tint = Math.Clamp(tint, -1f, 1f);
        var m = new Vector3(1f + (0.12f * tint), 1f - (0.18f * tint), 1f + (0.12f * tint));
        var r = c * m;
        float max = MathF.Max(r.X, MathF.Max(r.Y, r.Z));
        return max > 0 ? r / max : r;
    }

    // ---------- Gels ----------

    public static readonly (string Group, string Name, Vector3 Color, string Tip)[] Gels =
    [
        ("Correction", "CTO", new(1.00f, 0.72f, 0.45f), "Color Temperature Orange: turns daylight into warm tungsten light."),
        ("Correction", "1/2 CTO", new(1.00f, 0.85f, 0.68f), "Half CTO: a gentle warm-up."),
        ("Correction", "1/4 CTO", new(1.00f, 0.92f, 0.83f), "Quarter CTO: just a touch warmer."),
        ("Correction", "CTB", new(0.62f, 0.76f, 1.00f), "Color Temperature Blue: turns tungsten into cool daylight."),
        ("Correction", "1/2 CTB", new(0.80f, 0.88f, 1.00f), "Half CTB: a gentle cool-down."),
        ("Correction", "Plus Green", new(0.86f, 1.00f, 0.80f), "Adds green, to match fluorescent or sickly light."),
        ("Correction", "Minus Green", new(1.00f, 0.82f, 1.00f), "Takes green out (adds magenta): flattering on skin."),
        ("Warm", "Bastard Amber", new(1.00f, 0.74f, 0.58f), "A film classic: warm and flattering on skin."),
        ("Warm", "Straw", new(1.00f, 0.90f, 0.60f), "Pale yellow sunlight."),
        ("Warm", "Deep Amber", new(1.00f, 0.55f, 0.15f), "Rich orange: firelight, street lamps."),
        ("Warm", "Flame Red", new(1.00f, 0.25f, 0.15f), "Fiery red."),
        ("Cool", "Steel Blue", new(0.58f, 0.76f, 0.95f), "Cold, steely blue."),
        ("Cool", "Moonlight Blue", new(0.45f, 0.60f, 1.00f), "Classic movie moonlight."),
        ("Cool", "Congo Blue", new(0.22f, 0.10f, 0.80f), "Deep, saturated blue-violet."),
        ("Cool", "Cyan", new(0.30f, 0.90f, 1.00f), "Bright cyan."),
        ("Mood", "Lavender", new(0.76f, 0.62f, 1.00f), "Soft purple."),
        ("Mood", "Rose Pink", new(1.00f, 0.48f, 0.72f), "Warm pink."),
        ("Mood", "Magenta", new(1.00f, 0.22f, 0.86f), "Hot magenta."),
        ("Mood", "Surprise Pink", new(0.82f, 0.58f, 1.00f), "Lilac pink, a lighting designer favorite."),
        ("Mood", "Primary Green", new(0.20f, 0.85f, 0.30f), "Strong green."),
        ("Mood", "UV", new(0.45f, 0.20f, 1.00f), "Blacklight violet."),
    ];

    /// <summary>The light's look from its Kelvin, tint and gel.</summary>
    public static Vector3 Build(float kelvin, float tint, int gel, float gelStrength)
    {
        var c = ApplyTint(Kelvin(kelvin), tint);
        if(gel >= 0 && gel < Gels.Length)
            c *= Vector3.Lerp(Vector3.One, Gels[gel].Color, Math.Clamp(gelStrength, 0f, 1f));
        return c;
    }

    // ---------- Color schemes for the whole rig ----------

    public static readonly (string Name, string Tip, Vector3 Key, Vector3 Fill, Vector3 Rim, Vector3 Back)[] Schemes =
    [
        ("Teal & orange", "The blockbuster look: warm skin against cool shadows.", new(1f, 0.72f, 0.45f), new(0.40f, 0.72f, 0.80f), new(0.30f, 0.85f, 0.90f), new(0.20f, 0.45f, 0.55f)),
        ("Warm key, cool rim", "Warm tungsten on the face, a cool edge to separate them from the background.", new(1f, 0.80f, 0.60f), new(1f, 0.95f, 0.90f), new(0.55f, 0.75f, 1f), new(0.45f, 0.55f, 0.80f)),
        ("Golden hour", "Low, warm sunset light all around.", new(1f, 0.68f, 0.35f), new(1f, 0.85f, 0.65f), new(1f, 0.60f, 0.30f), new(1f, 0.55f, 0.40f)),
        ("Moonlight", "Cool, quiet night light.", new(0.60f, 0.72f, 1f), new(0.45f, 0.55f, 0.85f), new(0.75f, 0.85f, 1f), new(0.25f, 0.30f, 0.55f)),
        ("Neon night", "Magenta and cyan, like a city at night.", new(1f, 0.25f, 0.80f), new(0.20f, 0.90f, 1f), new(0.60f, 0.30f, 1f), new(0.35f, 0.10f, 0.60f)),
        ("Horror", "Sickly green with a blood-red edge.", new(0.60f, 1f, 0.45f), new(0.35f, 0.50f, 0.30f), new(1f, 0.15f, 0.10f), new(0.25f, 0.05f, 0.05f)),
        ("Noir", "Clean white key, cold grey fill and rim.", new(1f, 0.98f, 0.95f), new(0.55f, 0.55f, 0.60f), new(0.90f, 0.90f, 1f), new(0.30f, 0.30f, 0.35f)),
        ("Clean studio", "Neutral daylight everywhere.", Vector3.One, Vector3.One, Vector3.One, Vector3.One),
    ];

    public static readonly string[] HarmonyNames = ["Complementary", "Split complementary", "Triad", "Analogous"];

    /// <summary>key, fill, rim, background colors from one picked color, like a color wheel.</summary>
    public static (Vector3 Key, Vector3 Fill, Vector3 Rim, Vector3 Back) Harmony(Vector3 baseColor, int kind)
    {
        RgbToHsv(baseColor, out float h, out float s, out float v);
        Vector3 At(float dh, float sat = -1f) => HsvToRgb(h + dh, sat < 0 ? s : sat, 1f);
        var key = At(0f);
        var fill = Vector3.Lerp(Vector3.One, key, 0.3f);
        return kind switch
        {
            1 => (key, fill, At(150f / 360f), At(210f / 360f)),
            2 => (key, fill, At(1f / 3f), At(2f / 3f)),
            3 => (key, fill, At(30f / 360f), At(-30f / 360f)),
            _ => (key, fill, At(0.5f), At(0.5f, s * 0.7f)),
        };
    }

    /// <summary>
    /// Colors every light by its role (key/fill/rim/background). Lights without a role:
    /// the brightest counts as the key, the next as the fill, the rest as rims.
    /// Brightness isn't changed.
    /// </summary>
    public static int ApplyToRig(IEnumerable<LightEntity> lights, Vector3 key, Vector3 fill, Vector3 rim, Vector3 back)
    {
        var fx = LightFxService.Instance;
        var list = lights.Where(l => l.GameLight is { IsValid: true }).ToList();
        int count = 0;
        var unassigned = new List<(LightEntity Light, float Intensity)>();
        foreach(var l in list)
        {
            int role = fx is not null && fx.TryGet(l.GameLight, out var f) ? f.Role : 0;
            unsafe
            {
                if(l.GameLight.GameLight->RenderLight == null)
                    continue;
                if(role == 0)
                {
                    unassigned.Add((l, MathF.Abs(l.GameLight.GameLight->RenderLight->Intensity)));
                    continue;
                }
                if(role == 5)
                    continue; // practicals keep their own color
                Set(l.GameLight, role switch { 1 => key, 2 => fill, 3 => rim, _ => back });
                count++;
            }
        }
        int i = 0;
        foreach(var (light, _) in unassigned.OrderByDescending(u => u.Intensity))
        {
            Set(light.GameLight, i == 0 ? key : i == 1 ? fill : rim);
            i++;
            count++;
        }
        return count;
    }

    public static unsafe void Set(IGameLight light, Vector3 look)
    {
        if(!light.IsValid || light.GameLight->RenderLight == null)
            return;
        light.GameLight->RenderLight->Color = ToLight(look);
        if(LightFxService.Instance is { } fx && fx.TryGet(light, out var f))
            f.Gel = -1; // a scheme replaces any gel
    }

    // ---------- helpers ----------

    public static void RgbToHsv(Vector3 c, out float h, out float s, out float v)
    {
        float max = MathF.Max(c.X, MathF.Max(c.Y, c.Z));
        float min = MathF.Min(c.X, MathF.Min(c.Y, c.Z));
        float d = max - min;
        v = max;
        s = max <= 0 ? 0 : d / max;
        if(d <= 0) { h = 0; return; }
        if(max == c.X) h = ((c.Y - c.Z) / d) % 6f;
        else if(max == c.Y) h = ((c.Z - c.X) / d) + 2f;
        else h = ((c.X - c.Y) / d) + 4f;
        h /= 6f;
        if(h < 0) h += 1f;
    }

    public static Vector3 HsvToRgb(float h, float s, float v)
    {
        var hue = LightFxService.Hue(h);
        return Vector3.Lerp(Vector3.One, hue, Math.Clamp(s, 0f, 1f)) * v;
    }
}

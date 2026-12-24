using MessagePack;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace Brio.Game.World;

/// <summary>BillyBrio particles: everything the sliders change. Kept in the settings, and saved with scenes.</summary>
[Serializable]
[MessagePackObject(keyAsPropertyName: true)]
public class ParticleSettings
{
    public bool Enabled { get; set; }
    public string Look { get; set; } = "Soft snow";   // which built-in look it started from
    public int Shape { get; set; }                    // see ParticleLooks.ShapeNames

    public Vector3 Color { get; set; } = new(1f, 1f, 1f);
    public Vector3 Color2 { get; set; } = new(0.90f, 0.96f, 1f);
    public float Opacity { get; set; } = 0.85f;
    public float Brightness { get; set; } = 1f;
    public float Glow { get; set; } = 0.05f;
    public float Additive { get; set; }               // 0 = like paint, 1 = like light
    public float SceneLight { get; set; } = 1f;       // picks up the brightness and color of the picture around it

    public float Amount { get; set; } = 1500f;        // roughly how many are on screen
    public float Size { get; set; } = 1f;
    public float Variety { get; set; } = 0.8f;
    public float Softness { get; set; } = 0.35f;

    public float Fall { get; set; } = 0.12f;          // picture heights per second (negative = rises)
    public float Wind { get; set; } = -0.04f;         // the same, sideways (negative = left)
    public float Sway { get; set; } = 0.3f;
    public float Spin { get; set; } = 0.3f;
    public float Streak { get; set; } = 0.4f;
    public float Twinkle { get; set; }

    public bool ShowFront { get; set; } = true;       // the ones between the camera and your character
    public bool ShowBehind { get; set; } = true;
    public float Front { get; set; } = 0.14f;         // share of them in front of your characters
    public float Depth { get; set; } = 10f;           // how far they go behind your characters (metres)
    public float Blur { get; set; } = 0.6f;           // big soft ones right by the camera

    public int Source { get; set; }                   // see ParticleLooks.SourceNames
    public float SourceX { get; set; }                // the spot in the picture: -1 = left edge, 1 = right edge
    public float SourceY { get; set; } = -1f;         // -1 = bottom edge, 1 = top edge
    public float SourceZ { get; set; } = 0.5f;        // metres behind your character (negative = in front)
    public float Power { get; set; } = 1f;
    public float Spread { get; set; } = 0.6f;
    public float Together { get; set; }               // everywhere: 0 = on their own, 1 = in tight little groups
    public float Waves { get; set; }                  // 0 = a steady stream, 1 = separate bursts

    public List<string>? Coins { get; set; }          // the ticked coins (null = not chosen yet)

    public bool? StayPut { get; set; }                // everywhere: hung around your character for good (null = only lanterns do)
    public float StayDistance { get; set; }           // the camera distance their size was made for (0 = not hung up yet)
    public bool Stays() => Source == 0 && (StayPut ?? Shape is >= 33 and <= 37);

    public bool KeepFacesClear { get; set; } = true;
    public float FaceSize { get; set; } = 1f;
    public bool Frozen { get; set; }
    public float Speed { get; set; } = 1f;            // how fast time goes for them (1 = normal)
    public float HeldTime { get; set; }               // the paused moment, so a saved scene comes back to it (0 = none)
    public Vector3 HeldDrift { get; set; }
    public int Seed { get; set; } = 24;

    public ParticleSettings Clone() => (ParticleSettings)MemberwiseClone();
}

/// <summary>A look you saved yourself.</summary>
public class SavedParticleLook
{
    public string Name { get; set; } = "";
    public ParticleSettings Settings { get; set; } = new();
}

public static class ParticleLooks
{
    public static readonly string[] ShapeNames =
        ["Soft flake", "Snow crystal (cute)", "Sparkle", "Petal (cute)", "Leaf (cute)", "Raindrop", "Ember", "Firefly", "Bubble", "Heart", "Star", "Confetti (cute)", "Dust", "Light circle",
         "Snow crystal (3D)", "Petal (3D)", "Leaf (3D)", "Confetti (3D)", "Water drop", "Fire spark", "Lightning",
         "Smoke", "Underwater", "Drop on the lens", "Firework", "Feather (3D)", "Butterfly (3D)", "Cow money (3D)", "$1 bill (3D)", "$100 bill (3D)", "$1 and $100 bills (3D)", "Coins (3D)",
         "Rose petal (3D)", "Red lantern (3D)", "Festival lantern (3D)", "Plain paper lantern (3D)", "Lanterns, all three (3D)", "Sky lantern (3D)"];

    public static readonly string[] SourceNames =
        ["Everywhere", "Bursting from a spot", "Around your character", "Swirling up around you", "Along the floor", "On the camera lens", "Fireworks in the sky"];

    public readonly record struct Look(string Name, string Tip, ParticleSettings Settings);

    public static readonly IReadOnlyList<Look> All =
    [
        // The numbers behind the snowy Christmas picture: lots of tiny soft flakes behind, a few in front, big blurry ones by the lens.
        new("Soft snow", "The snow from the Christmas edit: tiny soft flakes behind, a few in front,\nand big blurry ones right by the camera.", new()),
        new("Blizzard", "Heavy, windy snow with streaks.", new()
        {
            Amount = 3200, Size = 1.15f, Fall = 0.45f, Wind = -0.75f, Sway = 0.5f, Streak = 2.2f, Front = 0.22f, Blur = 0.8f, Opacity = 0.8f,
        }),
        new("Snowflakes", "24 different ice crystals in 3D, turning slowly and catching the light.", new()
        {
            Shape = 14, Amount = 260, Size = 5.5f, Variety = 0.7f, Fall = 0.07f, Wind = -0.02f, Streak = 0, Spin = 0.5f, Opacity = 1f, Glow = 0, SceneLight = 0.8f, Front = 0.2f, Blur = 0.5f,
        }),
        new("Sparkles", "Little four-pointed glints that twinkle.", new()
        {
            Shape = 2, Amount = 300, Size = 6f, Variety = 1f, Softness = 0.2f, Fall = 0.015f, Wind = 0, Sway = 0.2f, Streak = 0, Spin = 0, Opacity = 1, Glow = 0.12f,
            Additive = 1, SceneLight = 0, Twinkle = 1, Front = 0.3f, Blur = 0.2f, Color = new(1f, 0.98f, 0.92f), Color2 = new(1f, 0.86f, 0.62f),
        }),
        new("Fairy dust", "Tiny pink and lilac lights drifting up.", new()
        {
            Shape = 7, Amount = 700, Size = 2.8f, Variety = 1f, Fall = -0.05f, Wind = 0.02f, Sway = 0.6f, Streak = 0, Opacity = 0.9f, Glow = 0.15f,
            Additive = 1, SceneLight = 0, Twinkle = 0.8f, Front = 0.25f, Blur = 0.5f, Color = new(1f, 0.42f, 0.78f), Color2 = new(0.58f, 0.50f, 1f),
        }),
        new("Cherry blossoms", "Curved 3D petals with fine veins, tumbling on a light breeze.", new()
        {
            Shape = 15, Amount = 230, Size = 5f, Variety = 0.5f, SceneLight = 0.8f, Fall = 0.12f, Wind = -0.12f, Sway = 0.8f, Streak = 0, Spin = 0.9f, Opacity = 1, Glow = 0,
            Front = 0.22f, Blur = 0.7f, Color = new(1f, 0.72f, 0.81f), Color2 = new(1f, 0.92f, 0.95f),
        }),
        new("Rose petals", "Velvety red petals in 3D, falling slowly.\nTry other colors: white, blush, or black with red.", new()
        {
            Shape = 32, Amount = 150, Size = 6.5f, Variety = 0.45f, SceneLight = 0.7f, Fall = 0.12f, Wind = -0.05f, Sway = 0.7f, Streak = 0, Spin = 0.7f, Opacity = 1, Glow = 0,
            Front = 0.22f, Blur = 0.7f, Color = new(0.82f, 0.02f, 0.07f), Color2 = new(0.46f, 0f, 0.04f),
        }),
        new("Autumn leaves", "Maple, oak and beech leaves in 3D, coming down.", new()
        {
            Shape = 16, Amount = 130, Size = 9f, Variety = 0.5f, SceneLight = 0.7f, Fall = 0.16f, Wind = -0.1f, Sway = 0.9f, Streak = 0, Spin = 1f, Opacity = 1, Glow = 0,
            Front = 0.2f, Blur = 0.7f, Color = new(1f, 0.56f, 0.12f), Color2 = new(0.82f, 0.16f, 0.06f),
        }),
        new("Rain", "Thin streaks. Wind sets the slant.", new()
        {
            Shape = 5, Amount = 1100, Size = 0.75f, Variety = 0.5f, Softness = 0.3f, Fall = 1.9f, Wind = -0.18f, Sway = 0, Streak = 17f, Spin = 0, Opacity = 0.42f, Glow = 0,
            Front = 0.25f, Blur = 0.12f, Color = new(0.86f, 0.92f, 1f), Color2 = new(0.75f, 0.84f, 0.95f),
        }),
        new("Beach splash", "Waves breaking next to you: drops and fine spray.\nFreeze it on a good splash, or Shuffle for another.", new()
        {
            Shape = 18, Source = 1, Amount = 6000, Size = 1.7f, Variety = 1f, Softness = 0.08f, Fall = 0.62f, Wind = 0.05f, Sway = 0.15f, Streak = 0.55f, Opacity = 0.95f, Glow = 0, SceneLight = 0.8f,
            SourceX = -0.35f, SourceY = -1.15f, SourceZ = 0.3f, Power = 2.4f, Spread = 0.7f, Waves = 0.85f, Blur = 0.6f, Color = new(1f, 1f, 1f), Color2 = new(0.86f, 0.95f, 1f),
        }),
        new("Fire sparks", "A crackling fire just out of the picture, throwing sparks up past you.", new()
        {
            Shape = 19, Source = 1, Amount = 420, Size = 0.75f, Variety = 0.8f, Softness = 0.1f, Fall = 0.16f, Wind = 0.05f, Sway = 0.5f, Streak = 2.6f, Opacity = 1, Glow = 0.10f, Additive = 1, SceneLight = 0,
            Brightness = 1.2f, SourceX = 0.3f, SourceY = -1.1f, SourceZ = -0.25f, Power = 1.9f, Spread = 0.55f, Waves = 0.6f, Blur = 0.4f, Color = new(1f, 0.50f, 0.10f), Color2 = new(1f, 0.32f, 0.05f),
        }),
        new("Electricity", "Jagged little lightning arcs flickering around your character.", new()
        {
            Shape = 20, Source = 2, Amount = 26, Size = 62f, Variety = 0.4f, Softness = 0.15f, Fall = 0, Wind = 0, Sway = 0, Streak = 0, Opacity = 1, Glow = 0, Additive = 1, SceneLight = 0,
            Spread = 0.8f, Blur = 0, Color = new(0.42f, 0.58f, 1f), Color2 = new(0.68f, 0.42f, 1f),
        }),
        new("Smoke", "Curling smoke from a spot: a cigarette, incense, a hot drink.\nMove the spot under Come from. Bigger Size and more Spread for a smoke machine.", new()
        {
            Shape = 21, Source = 1, Amount = 120, Size = 27f, Variety = 0.3f, Fall = -0.012f, Wind = 0.02f, Sway = 0.35f, Streak = 0, Spin = 0.5f, Opacity = 0.42f, Glow = 0, SceneLight = 1f,
            SourceX = 0.45f, SourceY = -0.55f, SourceZ = -0.15f, Power = 0.36f, Spread = 0.08f, Waves = 0, Blur = 0, Color = new(0.95f, 0.96f, 1f), Color2 = new(0.86f, 0.88f, 0.94f),
        }),
        new("Floor fog", "Low fog rolling over the floor around you.", new()
        {
            Shape = 21, Source = 4, Amount = 220, Size = 85f, Variety = 0.5f, Fall = 0, Wind = 0.03f, Sway = 0.5f, Streak = 0, Spin = 0.3f, Opacity = 0.38f, Glow = 0, SceneLight = 1f,
            Power = 1f, Spread = 1f, Blur = 0, Color = new(0.95f, 0.97f, 1f), Color2 = new(0.82f, 0.88f, 1f),
        }),
        new("Magic swirl", "Ribbons of sparkles spiraling up around you.", new()
        {
            Shape = 2, Source = 3, Amount = 900, Size = 2.6f, Variety = 1f, Softness = 0.2f, Fall = -0.35f, Wind = 0, Sway = 0.15f, Streak = 0, Spin = 0, Opacity = 1, Glow = 0.12f, Additive = 1, SceneLight = 0,
            Twinkle = 0.7f, Power = 1f, Spread = 1f, Blur = 0.3f, Color = new(1f, 0.80f, 0.42f), Color2 = new(1f, 0.52f, 0.86f),
        }),
        new("Butterflies", "Butterflies flying around you, flapping and gliding.\nThe two colors are their wings and markings.", new()
        {
            Shape = 26, Source = 2, Amount = 16, Size = 21f, Variety = 0.35f, Fall = 0, Wind = 0, Sway = 0, Streak = 0, Spin = 1f, Opacity = 1, Glow = 0, SceneLight = 0.7f,
            Spread = 1f, Blur = 0.5f, Color = new(0.12f, 0.42f, 1f), Color2 = new(0.62f, 0.86f, 1f),
        }),
        new("Feathers", "Soft white feathers rocking down. Very angel.", new()
        {
            Shape = 25, Amount = 110, Size = 17f, Variety = 0.5f, Fall = 0.07f, Wind = -0.02f, Sway = 1.2f, Streak = 0, Spin = 0.8f, Opacity = 1, Glow = 0, SceneLight = 0.8f,
            Front = 0.22f, Blur = 0.6f, Color = new(1f, 1f, 1f), Color2 = new(0.95f, 0.92f, 0.90f),
        }),
        new("Underwater", "Bubbles, floating specks and beams of light from the surface.\nAdd a blue Camera filter (under Lights) for the full look.", new()
        {
            Shape = 22, Amount = 260, Size = 3.4f, Variety = 1f, Softness = 0.05f, Fall = -0.14f, Wind = 0.01f, Sway = 0.6f, Streak = 0, Spin = 0, Opacity = 0.9f, Glow = 0, SceneLight = 0.5f,
            Front = 0.25f, Blur = 0.4f, Color = new(0.72f, 0.93f, 1f), Color2 = new(0.86f, 1f, 0.98f),
        }),
        new("Fireworks", "Bursts in the sky behind you. Needs open sky (or BillyDrop) behind your character.", new()
        {
            Shape = 24, Source = 6, Amount = 1500, Size = 1.4f, Variety = 0.4f, Softness = 0.1f, Fall = 0, Wind = 0, Sway = 0, Streak = 4f, Opacity = 1, Glow = 0.10f, Additive = 1, SceneLight = 0,
            Brightness = 1.2f, Spread = 1f, Depth = 30f, Blur = 0, Color = new(1f, 0.42f, 0.58f), Color2 = new(1f, 0.84f, 0.45f),
        }),
        new("Water on the lens", "Drops on the camera, with the scene upside down in them.\nGoes well after a Beach splash or in the rain.", new()
        {
            Shape = 23, Source = 5, Amount = 70, Size = 7f, Variety = 1f, Softness = 0.2f, Fall = 0, Wind = 0, Sway = 0, Streak = 0, Spin = 0, Opacity = 1, Glow = 0, SceneLight = 0.2f,
            Power = 0.6f, Blur = 0, Color = new(1f, 1f, 1f), Color2 = new(1f, 1f, 1f),
        }),
        new("Paper lanterns", "Glowing Chinese and Japanese lanterns hanging in the air around you.\nPick just one kind in the Shape list. The two colors are the paper.", new()
        {
            Shape = 36, Amount = 26, Size = 46f, Variety = 0.3f, SceneLight = 0.6f, Fall = -0.006f, Wind = 0.004f, Sway = 0.25f, Streak = 0, Spin = 0.5f, Opacity = 1, Glow = 0.45f, Brightness = 1.05f,
            Front = 0.10f, Depth = 7f, Blur = 0.35f, Color = new(0.90f, 0.05f, 0.03f), Color2 = new(1f, 0.84f, 0.58f),
        }),
        new("Sky lanterns", "Paper sky lanterns drifting up into the night.", new()
        {
            Shape = 37, Amount = 60, Size = 24f, Variety = 0.7f, SceneLight = 0.5f, Fall = -0.035f, Wind = 0.015f, Sway = 0.3f, Streak = 0, Spin = 0.4f, Opacity = 1, Glow = 0.5f, Brightness = 1.05f,
            Front = 0.08f, Depth = 22f, Blur = 0.35f, Color = new(1f, 0.52f, 0.16f), Color2 = new(1f, 0.66f, 0.30f),
        }),
        new("Falling money", "Real US $1 and $100 bills raining down.\nPick only one kind, or the Bank of Moo's cow money, in the Shape list.", new()
        {
            Shape = 30, Amount = 130, Size = 11f, Variety = 0.25f, Fall = 0.16f, Wind = 0, Sway = 0.8f, Streak = 0, Spin = 0.9f, Opacity = 1, Glow = 0, SceneLight = 0.7f,
            Front = 0.25f, Blur = 0.6f, Color = new(1f, 1f, 1f), Color2 = new(1f, 1f, 1f),
        }),
        new("Gil rain", "Spinning 3D coins. Tick which ones you want under How they look.\nTry it Bursting from a spot too.", new()
        {
            Shape = 31, Amount = 170, Size = 5f, Variety = 0.2f, Fall = 0.38f, Wind = 0, Sway = 0.15f, Streak = 0, Spin = 1.2f, Opacity = 1, Glow = 0, SceneLight = 0.7f,
            Front = 0.25f, Blur = 0.6f, Color = new(1f, 1f, 1f), Color2 = new(1f, 1f, 1f),
        }),
        new("Embers", "Hot sparks rising from a fire.", new()
        {
            Shape = 6, Amount = 320, Size = 1.6f, Variety = 1f, Fall = -0.22f, Wind = 0.05f, Sway = 0.9f, Streak = 0.8f, Opacity = 1, Glow = 0.3f,
            Additive = 1, SceneLight = 0, Twinkle = 0.6f, Front = 0.25f, Blur = 0.5f, Color = new(1f, 0.48f, 0.08f), Color2 = new(1f, 0.24f, 0.02f),
        }),
        new("Fireflies", "A few warm green lights that wander and pulse.", new()
        {
            Shape = 7, Amount = 90, Size = 6.5f, Variety = 0.6f, Fall = -0.01f, Wind = 0, Sway = 1.6f, Streak = 0, Opacity = 1, Glow = 0.4f,
            Additive = 1, SceneLight = 0, Twinkle = 0.9f, Front = 0.25f, Blur = 0.5f, Color = new(0.66f, 1f, 0.16f), Color2 = new(1f, 0.80f, 0.14f),
        }),
        new("Bubbles", "Shiny soap bubbles floating up.", new()
        {
            Shape = 8, Amount = 65, Size = 9f, Variety = 1f, Softness = 0.05f, Fall = -0.06f, Wind = 0.02f, Sway = 0.7f, Streak = 0, Spin = 0, Opacity = 0.85f, Glow = 0,
            Front = 0.25f, Blur = 0.35f, Color = new(0.86f, 0.95f, 1f), Color2 = new(1f, 0.88f, 0.97f),
        }),
        new("Hearts", "Hearts floating up.", new()
        {
            Shape = 9, Amount = 75, Size = 5.5f, Variety = 0.8f, Softness = 0.06f, Fall = -0.08f, Wind = 0, Sway = 0.6f, Streak = 0, Spin = 0.2f, Opacity = 0.95f, Glow = 0.12f,
            SceneLight = 0.3f, Front = 0.2f, Blur = 0.6f, Color = new(1f, 0.42f, 0.60f), Color2 = new(1f, 0.70f, 0.82f),
        }),
        new("Stars", "Cute little five-pointed stars.", new()
        {
            Shape = 10, Amount = 90, Size = 5f, Variety = 0.8f, Softness = 0.06f, Fall = 0.05f, Wind = 0, Sway = 0.4f, Streak = 0, Spin = 0.4f, Opacity = 1, Glow = 0.2f,
            SceneLight = 0.2f, Twinkle = 0.4f, Front = 0.2f, Blur = 0.6f, Color = new(1f, 0.88f, 0.46f), Color2 = new(1f, 0.97f, 0.82f),
        }),
        new("Confetti", "Curled paper and shiny foil in 3D. The two colors mix with a rainbow.", new()
        {
            Shape = 17, Amount = 380, Size = 4f, Variety = 0.3f, Fall = 0.26f, Wind = 0.02f, Sway = 0.6f, Streak = 0, Spin = 1.6f, Opacity = 1, Glow = 0,
            SceneLight = 0.5f, Front = 0.22f, Blur = 0.6f, Color = new(1f, 0.45f, 0.65f), Color2 = new(0.40f, 0.75f, 1f),
        }),
        new("Dust in the light", "Barely there specks, brightest where your scene is lit.", new()
        {
            Shape = 12, Amount = 900, Size = 1f, Variety = 1f, Fall = 0.008f, Wind = 0.008f, Sway = 0.5f, Streak = 0, Opacity = 0.5f, Glow = 0,
            Additive = 0.8f, SceneLight = 2f, Twinkle = 0.3f, Front = 0.35f, Blur = 0.6f, Color = new(1f, 0.95f, 0.86f), Color2 = new(1f, 1f, 1f),
        }),
        new("Bokeh lights", "Big soft circles of light, like city lights out of focus.", new()
        {
            Shape = 13, Amount = 60, Size = 18f, Variety = 0.8f, Softness = 0.06f, Fall = -0.01f, Wind = 0, Sway = 0.2f, Streak = 0, Opacity = 0.42f, Glow = 0,
            Additive = 0.8f, SceneLight = 0, Twinkle = 0.3f, Front = 0.15f, Depth = 6f, Blur = 0.2f, Color = new(1f, 0.62f, 0.22f), Color2 = new(1f, 0.38f, 0.50f),
        }),
    ];

    /// <summary>Switches to a look, keeping the things that aren't part of it.</summary>
    public static ParticleSettings Apply(string name, ParticleSettings look, ParticleSettings old)
    {
        var s = look.Clone();
        s.Look = name;
        s.Enabled = true;
        s.KeepFacesClear = old.KeepFacesClear;
        s.FaceSize = old.FaceSize;
        s.ShowFront = old.ShowFront;
        s.Coins = look.Coins ?? old.Coins;
        s.ShowBehind = old.ShowBehind;
        s.Frozen = old.Frozen;
        s.Speed = old.Speed;
        s.HeldTime = 0f; // a look never jumps in time: it goes on from the moment you're at
        s.Seed = old.Seed;
        return s;
    }
}

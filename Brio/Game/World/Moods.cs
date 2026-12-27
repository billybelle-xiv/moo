using Brio.Entities;
using Brio.Entities.Actor;
using Brio.Entities.World;
using Brio.Game.Types;
using Brio.Game.World.Interop;
using Brio.Game.World.Lights;
using Brio.Services.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Brio.Game.World;

/// <summary>BillyBrio: weather, time, lights and filter that belong together.</summary>
public unsafe class Moods(LightingService lighting, EnvironmentService environment, TimeService time, EntityManager entities)
{
    /// <summary>A light next to your character: how far around from the camera (degrees), how high and how far away (metres).</summary>
    public sealed record Lamp(float Around, float Up, float Far, Vector3 Color, float Power, int Effect = 0);

    public sealed record Mood(string Name, string Tip, Vector4 Swatch, float Hour, byte[] Weathers, Lamp[] Lamps, Action Look, int Window = -1);

    public const string LampName = "Mood light", SparkName = "Eye light";

    private static readonly Vector3 s_warm = new(1f, 0.72f, 0.42f), s_gold = new(1f, 0.62f, 0.28f), s_candle = new(1f, 0.5f, 0.18f), s_cool = new(0.55f, 0.72f, 1f),
        s_moon = new(0.42f, 0.58f, 1f), s_white = new(1f, 0.96f, 0.9f), s_pink = new(1f, 0.2f, 0.62f), s_cyan = new(0.12f, 0.75f, 1f), s_sick = new(0.45f, 1f, 0.6f);

    // The game's weathers: 1 clear, 2 fair, 3 clouds, 4 fog, 5 wind, 6 gales, 7 rain, 8 showers, 9 thunder, 10 thunderstorms, 13 hot spells, 14 heat waves, 15 snow, 16 blizzards, 17 gloom.
    public static readonly Mood[] All =
    [
        new("Golden hour", "Low warm sun and long soft light.", new(1f, 0.66f, 0.3f, 1f), 17.3f, [1, 2], [new(55, 1.9f, 2.4f, s_gold, 0.8f), new(205, 2.1f, 2.2f, s_warm, 0.9f)],
            () => { CameraFilter.Temperature = 0.28f; CameraFilter.Contrast = 1.05f; CameraFilter.Saturation = 1.1f; CameraFilter.Glow = 0.25f; CameraFilter.Vignette = 0.12f; }),
        new("Blue hour", "Just after sunset, quiet and cool.", new(0.36f, 0.5f, 0.86f, 1f), 18.8f, [1, 2, 3], [new(-45, 1.9f, 2.4f, s_cool, 0.6f), new(160, 2f, 2.2f, s_warm, 0.6f)],
            () => { CameraFilter.Temperature = -0.25f; CameraFilter.Contrast = 1.04f; CameraFilter.Glow = 0.15f; CameraFilter.Vignette = 0.18f; }),
        new("Moonlight", "Midnight with a silver edge.", new(0.3f, 0.38f, 0.72f, 1f), 0f, [1, 2], [new(35, 2.3f, 2.6f, s_moon, 0.5f), new(195, 2.4f, 2.2f, s_moon, 1f)],
            () => { CameraFilter.Temperature = -0.18f; CameraFilter.Saturation = 0.85f; CameraFilter.Contrast = 1.06f; CameraFilter.Glow = 0.2f; CameraFilter.Vignette = 0.25f; }),
        new("Candlelight", "Dark all around, one flickering flame.", new(1f, 0.52f, 0.2f, 1f), 23f, [1, 2, 3], [new(35, 1.0f, 1.1f, s_candle, 0.5f, 1), new(-150, 1.7f, 2f, s_candle, 0.35f, 1)],
            () => { CameraFilter.Exposure = -0.15f; CameraFilter.Temperature = 0.3f; CameraFilter.Contrast = 1.08f; CameraFilter.Vignette = 0.45f; CameraFilter.Glow = 0.2f; }),
        new("Dreamy", "Bright, soft and glowing.", new(1f, 0.78f, 0.88f, 1f), 10f, [2, 1], [new(25, 2f, 2.4f, s_white, 0.6f), new(180, 2.2f, 2f, new(1f, 0.8f, 0.9f), 0.9f)],
            () => { CameraFilter.Exposure = 0.18f; CameraFilter.Contrast = 0.88f; CameraFilter.Saturation = 0.95f; CameraFilter.Tint = 0.08f; CameraFilter.Glow = 0.65f; CameraFilter.GlowThreshold = 0.5f; }),
        new("Rainy day", "Grey sky and muted colors.", new(0.5f, 0.6f, 0.68f, 1f), 14f, [7, 8, 3], [new(-50, 2.1f, 2.6f, s_cool, 0.4f)],
            () => { CameraFilter.Temperature = -0.15f; CameraFilter.Saturation = 0.72f; CameraFilter.Contrast = 1.04f; CameraFilter.Vignette = 0.18f; }),
        new("Thunderstorm", "Night, rain and flashes of light.", new(0.45f, 0.42f, 0.75f, 1f), 21f, [10, 9, 8, 7], [new(150, 2.6f, 2.6f, s_cool, 1.2f, 5), new(-40, 1.9f, 2.4f, s_moon, 0.4f)],
            () => { CameraFilter.Temperature = -0.22f; CameraFilter.Saturation = 0.75f; CameraFilter.Contrast = 1.15f; CameraFilter.Vignette = 0.35f; }),
        new("Foggy morning", "Everything far away disappears.", new(0.72f, 0.76f, 0.78f, 1f), 6.4f, [4, 3], [new(170, 2.2f, 2.4f, s_white, 0.6f)],
            () => { CameraFilter.Saturation = 0.8f; CameraFilter.Contrast = 0.92f; FilmLook.HazeOn = true; FilmLook.HazeAmount = 0.4f; FilmLook.HazeStart = 3f; FilmLook.HazeDepth = 30f; }),
        new("Snow day", "Falling snow and rosy light.", new(0.82f, 0.9f, 1f, 1f), 9.5f, [15, 16], [new(35, 2f, 2.4f, new(1f, 0.86f, 0.8f), 0.5f), new(200, 2.2f, 2.2f, s_cool, 0.7f)],
            () => { CameraFilter.Exposure = 0.1f; CameraFilter.Temperature = -0.1f; CameraFilter.Contrast = 0.96f; CameraFilter.Glow = 0.3f; }),
        new("Beach day", "High sun and strong colors.", new(0.3f, 0.82f, 0.9f, 1f), 11.5f, [1, 14, 13, 2], [new(30, 1.6f, 2.6f, s_white, 0.4f)],
            () => { CameraFilter.Exposure = 0.08f; CameraFilter.Saturation = 1.22f; CameraFilter.Contrast = 1.06f; CameraFilter.Temperature = 0.08f; }),
        new("Under the palms", "Late sun through palm leaves.", new(0.62f, 0.78f, 0.36f, 1f), 16f, [1, 2, 14], [new(200, 2.1f, 2.2f, s_gold, 0.7f)],
            () => { CameraFilter.Temperature = 0.18f; CameraFilter.Saturation = 1.1f; CameraFilter.Glow = 0.2f; }, 3),
        new("Neon night", "Pink from one side, cyan from the other.", new(0.95f, 0.25f, 0.75f, 1f), 23f, [7, 3, 2], [new(-70, 1.7f, 1.9f, s_pink, 1f), new(75, 1.7f, 1.9f, s_cyan, 0.9f), new(180, 2.2f, 2.1f, s_pink, 0.8f)],
            () => { CameraFilter.Saturation = 1.18f; CameraFilter.Contrast = 1.1f; CameraFilter.Glow = 0.45f; CameraFilter.Vignette = 0.3f; }),
        new("Film noir", "Black and white, with light through the blinds.", new(0.55f, 0.55f, 0.55f, 1f), 21f, [7, 3, 2], [new(60, 2f, 2f, s_white, 1f), new(200, 2.2f, 2f, s_white, 0.7f)],
            () => { CameraFilter.Look = 6; CameraFilter.Contrast = 1.28f; CameraFilter.Vignette = 0.45f; }, 0),
        new("Haunted", "Sickly light from below.", new(0.32f, 0.55f, 0.42f, 1f), 2f, [17, 4, 3], [new(10, 0.25f, 1.3f, s_sick, 0.6f), new(190, 2.3f, 2.2f, s_moon, 0.7f)],
            () => { CameraFilter.Saturation = 0.6f; CameraFilter.Tint = -0.22f; CameraFilter.Contrast = 1.15f; CameraFilter.Vignette = 0.5f; FilmLook.HazeOn = true; FilmLook.HazeAmount = 0.25f; FilmLook.HazeStart = 4f; FilmLook.HazeDepth = 25f; }),
    ];

    private sealed record Before(WeatherId Weather, bool KeepsWeather, long Time, bool KeepsTime, Action Look, DecorSettings? Window)
    {
        public bool ChangedWeather, ChangedTime, ChangedLook;
    }

    private Before? _before;
    public bool CanGoBack => _before is not null;
    public float Power { get; private set; } = 1f;

    /// <summary>Returns what couldn't be done here, or nothing.</summary>
    public string Use(Mood mood, ActorEntity? who, Vector3 eye, bool weather, bool clock, bool filter, bool lamps)
    {
        var decor = ParticleRenderer.Instance?.Decor;
        _before ??= new Before(environment.CurrentWeather, environment.WeatherOverrideEnabled && !WorldStop.HoldsWeather, time.EorzeaTime, time.IsTimeFrozen && !WorldStop.HoldsTime, Remember(), decor?.Clone());
        _before.ChangedWeather |= weather;
        _before.ChangedTime |= clock;
        _before.ChangedLook |= filter;
        string missing = "";
        if(clock)
        {
            time.IsTimeFrozen = true;
            time.MinuteOfDay = (int)(mood.Hour * 60f);
        }
        if(weather)
        {
            // Only what this place really has: anything else can turn the sky black.
            var here = environment.TerritoryWeatherTable.Select(w => (byte)w.RowId).ToHashSet();
            byte pick = mood.Weathers.FirstOrDefault(here.Contains);
            if(pick != 0)
            {
                environment.WeatherOverrideEnabled = true;
                environment.CurrentWeather = new WeatherId(pick);
            }
            if(pick != mood.Weathers[0] && !(pick != 0 && pick <= 2 && mood.Weathers[0] <= 2))
                missing = pick == 0 ? "This place has no weather for this mood, so the sky stayed as it was." : "This place doesn't have the best weather for this mood, so it took the closest one.";
        }
        if(filter)
        {
            CameraFilter.Reset();
            FilmLook.Reset();
            CameraFilter.Enabled = true;
            mood.Look();
        }
        if(decor is not null && filter)
        {
            Bring(_before.Window, decor); // the last mood's window goes, yours comes back
            if(mood.Window >= 0)
                (decor.Window, decor.Pattern, decor.Size, decor.Turn, decor.Softness) = (true, mood.Window, 1f, 0f, mood.Window == 3 ? 0.03f : 0.015f);
        }
        if(lamps)
        {
            TakeLampsAway();
            if(who is null || !LightFxService.TryBone(who, "j_sebo_c", out var chest, out var facing) || !LightFxService.TryBone(who, "n_root", out var floor, out _))
                return (missing + " There's nobody here to light, so no lights were added.").Trim();
            foreach(var lamp in mood.Lamps)
                Light(LampName, who, 1, ReferenceEquals(lamp, mood.Lamps[0]) ? 1 : 3, lamp.Around, lamp.Up - (chest.Y - floor.Y), lamp.Far, eye, chest, facing, LightColors.ToLight(lamp.Color), lamp.Power * 2f * Power, 60f, 9f, lamp.Effect);
        }
        return missing;
    }

    private static Action Remember()
    {
        var (on, exposure, warm, tint, contrast, color) = (CameraFilter.Enabled, CameraFilter.Exposure, CameraFilter.Temperature, CameraFilter.Tint, CameraFilter.Contrast, CameraFilter.Saturation);
        var (split, balance, look, amount, glow, from, edge) = (CameraFilter.SplitAmount, CameraFilter.SplitBalance, CameraFilter.Look, CameraFilter.LookAmount, CameraFilter.Glow, CameraFilter.GlowThreshold, CameraFilter.Vignette);
        var (haze, much, start, depth, night) = (FilmLook.HazeOn, FilmLook.HazeAmount, FilmLook.HazeStart, FilmLook.HazeDepth, FilmLook.NightOn);
        return () =>
        {
            (CameraFilter.Enabled, CameraFilter.Exposure, CameraFilter.Temperature, CameraFilter.Tint, CameraFilter.Contrast, CameraFilter.Saturation) = (on, exposure, warm, tint, contrast, color);
            (CameraFilter.SplitAmount, CameraFilter.SplitBalance, CameraFilter.Look, CameraFilter.LookAmount, CameraFilter.Glow, CameraFilter.GlowThreshold, CameraFilter.Vignette) = (split, balance, look, amount, glow, from, edge);
            (FilmLook.HazeOn, FilmLook.HazeAmount, FilmLook.HazeStart, FilmLook.HazeDepth, FilmLook.NightOn) = (haze, much, start, depth, night);
        };
    }

    public void GoBack()
    {
        if(_before is not { } was)
            return;
        // Only what a mood changed: the rest may be your own work from in between.
        if(was.ChangedWeather)
        {
            environment.CurrentWeather = was.Weather;
            environment.WeatherOverrideEnabled = was.KeepsWeather;
        }
        if(was.ChangedTime)
        {
            time.EorzeaTime = was.Time;
            time.IsTimeFrozen = was.KeepsTime;
        }
        if(was.ChangedLook)
        {
            was.Look();
            if(ParticleRenderer.Instance?.Decor is { } decor)
                Bring(was.Window, decor);
        }
        TakeLampsAway();
        _before = null;
    }

    // Everything about the window light, and nothing about the webs.
    private static void Bring(DecorSettings? from, DecorSettings to)
    {
        if(from is null)
            return;
        (to.Window, to.Pattern, to.From, to.Height, to.Turn, to.Size, to.Softness, to.Strength, to.Glow) = (from.Window, from.Pattern, from.From, from.Height, from.Turn, from.Size, from.Softness, from.Strength, from.Glow);
        (to.Sway, to.MoveX, to.MoveY, to.Anchor, to.Tint, to.Warm, to.OnCharacters, to.OnScene) = (from.Sway, from.MoveX, from.MoveY, from.Anchor, from.Tint, from.Warm, from.OnCharacters, from.OnScene);
    }

    /// <summary>GPose is over: there's nothing to go back to anymore.</summary>
    public void Forget() => _before = null;

    public void TakeLampsAway()
    {
        foreach(var light in Named(LampName))
            lighting.Destroy(light.GameLight);
    }

    public void TakeAway(LightEntity light) => lighting.Destroy(light.GameLight);

    public List<LightEntity> Named(string name) => [.. lighting.SpawnedLightEntities.Where(l => l is not null && l.RawName == name && l.GameLight is { IsValid: true })];

    public void SetPower(float power)
    {
        float change = power / MathF.Max(0.01f, Power);
        Power = power;
        foreach(var light in Named(LampName))
            Brighter(light.GameLight, change);
    }

    public static void Brighter(IGameLight light, float change)
    {
        if(light.GameLight->RenderLight == null)
            return;
        if(LightFxService.Instance is { } effects && effects.TryGet(light, out var fx) && fx.HasBase)
            fx.BaseIntensity *= change; // the flicker goes around this
        else
            light.GameLight->RenderLight->Intensity *= change;
    }

    /// <summary>A spotlight that follows a bone and looks at it. around: degrees from the camera, up: metres over the bone.</summary>
    public void Light(string name, ActorEntity who, int bone, int role, float around, float up, float far, Vector3 eye, Vector3 at, Quaternion facing, Vector3 color, float power, float angle, float range, int effect = 0)
    {
        var spot = at + Beside(eye, at, around, up, far);
        lighting.SpawnFromDTO(new LightDTO
        {
            FriendlyName = name,
            LightType = LightType.SpotLight,
            Transform = new() { Position = spot, Rotation = LightFxService.LookRotation(Vector3.Normalize(at - spot)), Scale = Vector3.One },
            Color = color, Intensity = power, Range = range, Falloff = 1f, LightAngle = angle, FalloffAngle = 20f,
            CharacterShadowRange = 110f, ShadowPlaneNear = 0.01f, ShadowPlaneFar = 17f,
            FalloffMode = FalloffType.Quadratic, Flags = LightFlags.Reflection,
            Fx = new LightFxDTO
            {
                Effect = effect, BaseIntensity = power, BaseColor = color, Follow = true, Aim = true, Role = role, TargetName = who.FriendlyName, Bone = bone,
                Offset = Vector3.Transform(spot - at, Quaternion.Inverse(facing)), HasOffset = true,
            },
        });
    }

    public static Vector3 Beside(Vector3 eye, Vector3 at, float around, float up, float far)
    {
        var to = (eye - at) with { Y = 0f };
        to = to.LengthSquared() < 1e-4f ? Vector3.UnitZ : Vector3.Normalize(to);
        to = Vector3.Transform(to, Quaternion.CreateFromAxisAngle(Vector3.UnitY, around * MathF.PI / 180f));
        return (to * far) + new Vector3(0f, up, 0f);
    }

    public IEnumerable<ActorEntity> Actors => entities.TryGetAllActors();
}

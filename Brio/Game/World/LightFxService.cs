using Brio.Capabilities.Posing;
using Brio.Core;
using Brio.Entities;
using Brio.Entities.Actor;
using Brio.Entities.World;
using Brio.Game.GPose;
using Brio.Game.World.Interop;
using Brio.Game.World.Lights;
using Dalamud.Plugin.Services;
using MessagePack;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace Brio.Game.World;

/// <summary>Saved with a light in scenes: its effect and follow/aim settings.</summary>
[Serializable]
[MessagePackObject(keyAsPropertyName: true)]
public class LightFxDTO
{
    public int Effect { get; set; }
    public float Speed { get; set; } = 1f;
    public float Amount { get; set; } = 1f;
    public Vector3 Color2 { get; set; } = new(0.05f, 0.2f, 6f);
    public float BaseIntensity { get; set; }
    public Vector3 BaseColor { get; set; }
    public bool Follow { get; set; }
    public bool Aim { get; set; }
    public string? TargetName { get; set; }
    public int Bone { get; set; }
    public Vector3 Offset { get; set; }
    public bool HasOffset { get; set; }
    public int Role { get; set; }
    public float Kelvin { get; set; } = 5600f;
    public float Tint { get; set; }
    public int Gel { get; set; } = -1;
    public float GelStrength { get; set; } = 1f;
    public int Motion { get; set; }
    public float MotionTime { get; set; } = 4f;
    public float MotionSize { get; set; } = 0.5f;
    public bool MotionBack { get; set; }
    public Vector3 MotionMoved { get; set; } // how far the motion had carried it when it was saved
}

/// <summary>
/// BillyBrio: film tricks for lights, run every frame in GPose.
///  - Effects: candle, fire, TV, neon, lightning, police lights, pulse (changes brightness/color over time).
///  - Follow: the light keeps its place next to an actor's bone (a candle in a hand, a hair light that
///    moves with the head) and turns with the actor.
///  - Aim: a spot light keeps pointing at an actor's bone.
/// </summary>
public unsafe class LightFxService : IDisposable
{
    public static readonly string[] EffectNames = ["None", "Candle", "Fire", "TV", "Neon buzz", "Lightning", "Police lights", "Pulse", "Rainbow", "Color shift", "Club lights"];
    public static readonly string[] EffectTips =
    [
        "The light stays as you set it.",
        "A gentle, warm flicker.",
        "A strong, lively flicker that shifts toward orange.",
        "Jumpy changes in brightness and tint, like a TV playing in a dark room.",
        "Steady with a faint hum and the odd quick flicker-out.",
        "Dark, then sudden flashes (sometimes double). The light's brightness is the flash.",
        "Swaps between the light's color and a second color, with quick strobes.",
        "Slowly breathes brighter and dimmer.",
        "Slowly cycles through every color of the rainbow.",
        "Glides back and forth between the light's color and a second color.",
        "Jumps between bright party colors to the beat.",
    ];
    // ---------- Motion ----------
    public static readonly string[] MotionNames = ["Stays put", "Circle around", "Side to side", "Up and down", "Drive past", "Swinging lamp", "Drifting", "Figure eight"];
    public static readonly string[] MotionTips =
    [
        "The light stays where you put it.",
        "Goes all the way around your character, at the height and distance you put it.",
        "Glides left and right of where you put it, seen from the character it lights.",
        "Glides up and down from where you put it.",
        "Sweeps across and fades out at the ends, like headlights or a passing train. Then it comes again.",
        "Swings like a lamp hanging from the ceiling.",
        "Wanders slowly and softly, like someone carrying a candle.",
        "A lying figure eight, for restless, dreamy light.",
    ];

    /// <summary>
    /// Where a moving light is: from where you put it (at), around the middle of what it lights. Only math.
    /// turn goes from 0 to 1 for every round; dim is how bright it is there.
    /// </summary>
    public static Vector3 MotionAt(int motion, float turn, float size, Vector3 at, Vector3 middle, out float dim)
    {
        dim = 1f;
        float a = turn * MathF.Tau;
        var to = new Vector3(middle.X - at.X, 0, middle.Z - at.Z);
        var ahead = to.LengthSquared() > 1e-5f ? Vector3.Normalize(to) : Vector3.UnitZ;
        var side = Vector3.Cross(ahead, Vector3.UnitY);
        switch(motion)
        {
            case 1:
            {
                var out2 = new Vector3(at.X - middle.X, 0, at.Z - middle.Z);
                if(out2.LengthSquared() < 1e-4f)
                    out2 = Vector3.UnitZ * MathF.Max(0.1f, size); // right on top of them: a circle this big
                return new Vector3(middle.X, at.Y, middle.Z) + Vector3.Transform(out2, Quaternion.CreateFromAxisAngle(Vector3.UnitY, a));
            }
            case 2:
                return at + (side * (MathF.Sin(a) * size));
            case 3:
                return at + (Vector3.UnitY * (MathF.Sin(a) * size));
            case 4:
            {
                float edge = MathF.Min(turn, 1f - turn) / 0.18f;
                edge = Math.Clamp(edge, 0f, 1f);
                dim = edge * edge * (3f - (2f * edge));
                return at + (side * (((turn * 2f) - 1f) * size * 2f));
            }
            case 5:
            {
                float swing = MathF.Sin(a) * size, across = MathF.Sin(a * 2f) * size * 0.12f;
                return at + (side * swing) + (ahead * across) + (Vector3.UnitY * (swing * swing * 0.35f / MathF.Max(size, 0.3f)));
            }
            case 6:
                return at + ((side * ((MathF.Sin(a) * 0.6f) + (MathF.Sin((a * 3f) + 1.3f) * 0.22f) - 0.212f)) + (Vector3.UnitY * ((MathF.Sin(a * 2f) * 0.3f) + (MathF.Sin((a * 3f) + 0.7f) * 0.12f) - 0.077f))
                    + (ahead * ((MathF.Sin((a * 2f) + 2.1f) * 0.25f) - 0.216f))) * size;
            case 7:
                return at + (side * (MathF.Sin(a) * size)) + (Vector3.UnitY * (MathF.Sin(a * 2f) * size * 0.4f));
            default:
                return at;
        }
    }

    public static bool UsesSecondColor(int effect) => effect is 6 or 9;

    public static readonly string[] RoleNames = ["Not set", "Key", "Fill", "Rim", "Background", "Practical"];
    public static readonly (string Name, string Bone)[] Bones =
    [
        ("Face", "j_kao"), ("Chest", "j_sebo_c"), ("Waist", "j_kosi"), ("Right hand", "j_te_r"), ("Left hand", "j_te_l"), ("Feet (whole body)", "n_root"),
    ];

    public sealed class Fx
    {
        public int Effect;
        public float Speed = 1f;
        public float Amount = 1f;
        public Vector3 Color2 = new(0.05f, 0.2f, 6f);

        public int Motion;
        public float MotionTime = 4f;   // seconds for one round
        public float MotionSize = 0.5f; // metres
        public bool MotionBack;         // the other way around
        public Vector3 Home;            // where you put it (the motion goes from here)
        public bool HasHome;
        public Vector3? MovedWhenSaved;
        public float Dim = 1f;
        public bool Failed;

        public bool Follow;
        public bool Aim;
        public int Role;          // 0 not set, 1 key, 2 fill, 3 rim, 4 background, 5 practical

        // color tools (what the light's color was built from)
        public float Kelvin = 5600f;
        public float Tint;        // -1 green .. +1 magenta
        public int Gel = -1;      // -1 none
        public float GelStrength = 1f;
        public ActorEntity? Target;
        public string? TargetName;
        public int Bone;
        public Vector3 Offset;   // from the bone, in the actor's own facing
        public bool HasOffset;

        // what you set (the effect works from these)
        public float BaseIntensity;
        public Vector3 BaseColor;
        public bool HasBase;
        public float LastIntensity = float.NaN;
        public Vector3 LastColor;
        public Vector3 LastPosition = new(float.NaN);
        public Quaternion LastRotation;

        // lightning / TV timing
        public double NextEvent;
        public double EventStart;
        public float EventLevel = 1f;
        public float EventTint;
    }

    private readonly IFramework _framework;
    private readonly GPoseService _gPoseService;
    private readonly LightingService _lighting;
    private readonly EntityManager _entityManager;
    private readonly Dictionary<nint, Fx> _fx = [];
    private static readonly Random s_random = new();
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();

    public static LightFxService? Instance { get; private set; }

    public LightFxService(IFramework framework, GPoseService gPoseService, LightingService lighting, EntityManager entityManager)
    {
        Instance = this;
        _framework = framework;
        _gPoseService = gPoseService;
        _lighting = lighting;
        _entityManager = entityManager;
        _framework.Update += OnUpdate;
        _gPoseService.OnGPoseStateChange += OnGPoseStateChange;
        FilmLook.InGPose = _gPoseService.IsGPosing;
    }

    public Fx Get(IGameLight light)
    {
        var key = (nint)light.GameLight;
        if(!_fx.TryGetValue(key, out var fx))
            _fx[key] = fx = new Fx();
        return fx;
    }

    public bool TryGet(IGameLight light, out Fx fx) => _fx.TryGetValue((nint)light.GameLight, out fx!);

    /// <summary>Turns an effect on or off; off puts the light back as you set it.</summary>
    public void SetEffect(IGameLight light, int effect)
    {
        var fx = Get(light);
        if(fx.Effect == effect)
            return;
        RestoreBase(light, fx); // also from one effect to the next, or the new one starts from a flicker's dark moment
        fx.Effect = effect;
        fx.HasBase = false;
        fx.NextEvent = 0;
    }

    private static void RestoreBase(IGameLight light, Fx fx)
    {
        if(!fx.HasBase || !light.IsValid || light.GameLight->RenderLight == null)
            return;
        var r = light.GameLight->RenderLight;
        r->Intensity = fx.BaseIntensity;
        r->Color = fx.BaseColor;
        fx.HasBase = false;
    }

    public void SetFollow(IGameLight light, bool follow, ActorEntity? target, int bone)
    {
        var fx = Get(light);
        fx.Follow = follow;
        fx.Target = target;
        fx.TargetName = target?.FriendlyName ?? fx.TargetName; // (from a scene, and they haven't loaded yet)
        fx.Bone = Math.Clamp(bone, 0, Bones.Length - 1);
        fx.HasOffset = false; // measured again from where the light is now
        fx.LastPosition = new(float.NaN);
    }

    // ---------- Saving ----------

    public LightFxDTO? ToDTO(IGameLight light)
    {
        if(!TryGet(light, out var fx) || (fx.Effect == 0 && fx.Motion == 0 && !fx.Follow && !fx.Aim && fx.Role == 0 && fx.Gel < 0 && fx.Kelvin == 5600f && fx.Tint == 0f))
            return null;
        return new LightFxDTO
        {
            Effect = fx.Effect, Speed = fx.Speed, Amount = fx.Amount, Color2 = fx.Color2,
            BaseIntensity = fx.HasBase ? fx.BaseIntensity : light.GameLight->RenderLight->Intensity,
            BaseColor = fx.HasBase ? fx.BaseColor : (Vector3)light.GameLight->RenderLight->Color,
            Follow = fx.Follow, Aim = fx.Aim, TargetName = fx.Target?.FriendlyName ?? fx.TargetName,
            Bone = fx.Bone, Offset = fx.Offset, HasOffset = fx.HasOffset,
            Role = fx.Role, Kelvin = fx.Kelvin, Tint = fx.Tint, Gel = fx.Gel, GelStrength = fx.GelStrength,
            Motion = fx.Motion, MotionTime = fx.MotionTime, MotionSize = fx.MotionSize, MotionBack = fx.MotionBack,
            MotionMoved = fx.Motion != 0 && fx.HasHome && !float.IsNaN(fx.LastPosition.X) ? fx.LastPosition - fx.Home : Vector3.Zero,
        };
    }

    public void FromDTO(BrioLight* gameLight, LightFxDTO? dto)
    {
        var key = (nint)gameLight;
        if(dto is null)
        {
            _fx.Remove(key);
            return;
        }
        var fx = new Fx
        {
            Effect = dto.Effect, Speed = dto.Speed, Amount = dto.Amount, Color2 = dto.Color2,
            Follow = dto.Follow, Aim = dto.Aim, TargetName = dto.TargetName, Bone = dto.Bone,
            Offset = dto.Offset, HasOffset = dto.HasOffset,
            // (a scene from a newer version can have a gel this one doesn't know: the light's window couldn't be drawn then)
            Role = dto.Role, Kelvin = dto.Kelvin, Tint = dto.Tint, Gel = dto.Gel < LightColors.Gels.Length ? dto.Gel : -1, GelStrength = dto.GelStrength,
            Motion = Math.Clamp(dto.Motion, 0, MotionNames.Length - 1), MotionTime = dto.MotionTime, MotionSize = dto.MotionSize, MotionBack = dto.MotionBack,
            MovedWhenSaved = dto.Motion != 0 ? dto.MotionMoved : null,
        };
        if((dto.Effect != 0 || dto.Motion == 4) && gameLight->RenderLight != null)
        {
            // Saved mid-flicker: start from what you set, not that frame's value.
            gameLight->RenderLight->Intensity = dto.BaseIntensity;
            gameLight->RenderLight->Color = dto.BaseColor;
        }
        _fx[key] = fx;
    }

    // ---------- Every frame ----------

    private void OnGPoseStateChange(bool inGPose)
    {
        FilmLook.InGPose = inGPose;
        if(!inGPose)
        {
            _fx.Clear(); // the lights are gone too
            FilmLook.Reset();
            LightTools.Reset();
            global::Brio.Game.WorldObjects.HeldObjects.Clear();
        }
    }

    /// <summary>A light was dimmed from outside: its effect works from the new brightness.</summary>
    public void Dimmed(IGameLight light, float change, float now)
    {
        if(!TryGet(light, out var fx) || !fx.HasBase)
            return;
        fx.BaseIntensity *= change;
        fx.LastIntensity = now;
    }

    private readonly HashSet<nint> _alive = [];

    private void OnUpdate(IFramework framework)
    {
        LightTools.Update();
        if(_gPoseService.IsGPosing)
        {
            try
            {
                global::Brio.Game.WorldObjects.HeldObjects.Update(_entityManager);
            }
            catch(Exception ex)
            {
                Brio.Log.Warning(ex, "[Hold] Something slipped out of a hand, so everything was let go.");
                global::Brio.Game.WorldObjects.HeldObjects.Clear();
            }
        }
        if(_fx.Count == 0 || !_gPoseService.IsGPosing)
            return;
        try
        {
            if(WorldStop.IsOn || (WorldStop.HeldForShot && !Clips.ClipClock.Active)) // (a flickering light would be a different one in every picture of a screenshot)
                _clock.Stop();
            else
                _clock.Start();
            // In a clip everything follows the clip's own clock, one picture at a time.
            // With time stopped they stay as they are, there too.
            double t = Clips.ClipClock.Active && !WorldStop.IsOn ? Clips.ClipClock.Time : _clock.Elapsed.TotalSeconds;
            var alive = _alive; alive.Clear();
            foreach(var entity in _lighting.EachLight)
            {
                var light = entity.GameLight;
                if(light is null || !light.IsValid || light.GameLight->RenderLight == null)
                    continue;
                var key = (nint)light.GameLight;
                alive.Add(key);
                if(!_fx.TryGetValue(key, out var fx))
                    continue;
                try
                {
                    if(fx.Follow || fx.Aim || fx.Motion != 0)
                        Place(entity, light, fx, t);
                    if((fx.Effect != 0 || fx.Motion == 4) && !SwitchedOff(light, fx)) // (that one keeps what you set)
                        Animate(light, fx, t);
                    fx.Failed = false;
                }
                catch(Exception ex)
                {
                    // One bad moment (the actor it follows just left): the other lights go on, and this one tries again.
                    if(!fx.Failed)
                        Brio.Log.Warning(ex, "[Lights] A light effect skipped a moment.");
                    fx.Failed = true;
                }
            }
            if(alive.Count != _fx.Count)
            {
                foreach(var key in new List<nint>(_fx.Keys))
                    if(!alive.Contains(key))
                        _fx.Remove(key);
            }
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "[Lights] Light effects skipped a moment.");
        }
    }

    // smooth random 0..1
    private static float Hash(float n)
    {
        float h = MathF.Sin(n * 127.1f) * 43758.547f;
        return h - MathF.Floor(h);
    }

    private static float Smooth(double x, float seed)
    {
        // (Worked out in full precision, and starting over now and then: after hours in GPose the flicker went in steps.)
        double whole = Math.Floor(x);
        float i = (float)(whole % 4096.0);
        float f = (float)(x - whole);
        float u = f * f * (3f - (2f * f));
        return (Hash(i + seed) * (1f - u)) + (Hash(i + 1f + seed) * u);
    }

    /// <summary>The clip's version of the effects: the same at the same moment every time, and back where it began at the end.</summary>
    private static (float Level, Vector3 Color) ClipEffect(Fx fx, float seed)
    {
        float t = Clips.ClipClock.Time, speed = Math.Clamp(fx.Speed, 0.05f, 10f);
        // Rounds that fit: turn counts them, and starts over after the last one.
        (int Turn, float Into) Rounds(float seconds)
        {
            float period = Clips.ClipClock.FitPeriod(seconds / speed);
            int turn = (int)MathF.Floor((t + 1e-4f) / period);
            return (turn, Math.Clamp((t - (turn * period)) / period, 0f, 1f));
        }
        switch(fx.Effect)
        {
            case 3: // TV: a new picture every now and then
            {
                var (turn, _) = Rounds(0.4f);
                fx.EventLevel = 0.35f + (Hash(turn + seed) * 0.9f);
                fx.EventTint = Hash(turn + seed + 17f);
                return Effect(fx, t, t * speed, seed);
            }
            case 4: // neon: one flicker per round
            {
                var (turn, into) = Rounds(4f);
                float period = Clips.ClipClock.FitPeriod(4f / speed);
                fx.EventStart = ((turn + 0.15f + (Hash(turn + seed) * 0.6f)) * period);
                return Effect(fx, t, t * speed, seed);
            }
            case 5: // lightning: one strike per round
            {
                var (turn, _) = Rounds(4f);
                float period = Clips.ClipClock.FitPeriod(4f / speed);
                fx.EventStart = (turn + 0.12f + (Hash(turn + seed) * 0.3f)) * period;
                fx.EventLevel = 0.7f + (Hash(turn + seed + 5f) * 0.6f);
                return Effect(fx, t, t * speed, seed);
            }
            case 6: { var (turn, into) = Rounds(0.5f); return Effect(fx, t, (turn + into) * 0.5, seed); }
            case 7: { var (turn, into) = Rounds(MathF.PI); return Effect(fx, t, (turn + into) * Math.PI, seed); }
            case 8: { var (turn, into) = Rounds(12.5f); return Effect(fx, t, (turn + into) * 12.5, seed); }
            case 9: { var (turn, into) = Rounds(MathF.Tau / 1.2f); return Effect(fx, t, (turn + into) * Math.Tau / 1.2, seed); }
            case 10: // club: a new color every beat
            {
                var (turn, into) = Rounds(0.45f);
                fx.EventTint = Hash(turn + seed);
                fx.EventStart = t - (into * Clips.ClipClock.FitPeriod(0.45f / speed));
                return Effect(fx, t, t * speed, seed);
            }
            default: // candle and fire: they never repeat, so the end glides into the beginning
            {
                const double later = 400; // clear of zero
                var now = Effect(fx, t, (t + later) * speed, seed);
                float k = Clips.ClipClock.ChangeOver;
                if(k <= 0f)
                    return now;
                var begin = Effect(fx, t, (t + later - Clips.ClipClock.Length) * speed, seed);
                return (now.Level + ((begin.Level - now.Level) * k), Vector3.Lerp(now.Color, begin.Color, k));
            }
        }
    }

    // The map's own lights are switched off by their brightness, and a flicker can be at zero for a moment too:
    // only a zero that isn't from here means off.
    private static bool SwitchedOff(IGameLight light, Fx fx)
        => light.IsWorldLight ? fx.HasBase && light.GameLight->RenderLight->Intensity == 0f && fx.LastIntensity != 0f : !light.IsVisible;

    private void Animate(IGameLight light, Fx fx, double t)
    {
        var r = light.GameLight->RenderLight;

        // You changed the brightness or color yourself: that's the new starting point.
        Vector3 currentColor = r->Color;
        // (Each on its own: a new color picked in a dark moment mustn't make that moment's brightness yours too.)
        if(!fx.HasBase || r->Intensity != fx.LastIntensity)
            fx.BaseIntensity = r->Intensity;
        if(!fx.HasBase || currentColor != fx.LastColor)
            fx.BaseColor = currentColor;
        fx.HasBase = true;

        float seed = (float)(((nint)light.GameLight).GetHashCode() % 97);
        var (level, color) = Clips.ClipClock.Active && !WorldStop.IsOn ? ClipEffect(fx, seed) : Effect(fx, t, t * Math.Clamp(fx.Speed, 0.05f, 10f), seed, live: true);
        level *= fx.Dim;

        r->Intensity = fx.BaseIntensity * MathF.Max(0f, level);
        r->Color = color;
        fx.LastIntensity = r->Intensity;
        fx.LastColor = color;
    }

    // How bright and which color it is at a moment. live: picks its own moments for flashes and flickers.
    private static (float Level, Vector3 Color) Effect(Fx fx, double t, double s, float seed, bool live = false)
    {
        float a = Math.Clamp(fx.Amount, 0f, 2f);
        float level = 1f;
        var color = fx.BaseColor;

        switch(fx.Effect)
        {
            case 1: // candle
            {
                float n = (Smooth(s * 3.0, seed) - 0.5f) * 0.25f + (Smooth(s * 9.0, seed + 31f) - 0.5f) * 0.12f;
                level = 1f + (n * a);
                color = fx.BaseColor * new Vector3(1f, 1f - (0.15f * MathF.Max(0f, -n) * a), 1f - (0.3f * MathF.Max(0f, -n) * a));
                break;
            }
            case 2: // fire
            {
                float n = (Smooth(s * 4.0, seed) - 0.5f) * 0.6f + (Smooth(s * 13.0, seed + 11f) - 0.5f) * 0.35f;
                level = 1f + (n * a);
                float warm = Math.Clamp(0.5f - n, 0f, 1f) * a;
                color = Vector3.Lerp(fx.BaseColor, fx.BaseColor * new Vector3(1.15f, 0.7f, 0.35f), Math.Clamp(warm, 0f, 1f));
                break;
            }
            case 3: // TV
            {
                if(live && t >= fx.NextEvent)
                {
                    fx.NextEvent = t + ((0.12 + (s_random.NextDouble() * 0.55)) / Math.Clamp(fx.Speed, 0.05f, 10f));
                    fx.EventLevel = 0.35f + ((float)s_random.NextDouble() * 0.9f);
                    fx.EventTint = (float)s_random.NextDouble();
                }
                level = 1f + ((fx.EventLevel - 1f) * a) + ((Smooth(s * 20.0, seed) - 0.5f) * 0.08f * a);
                var tint = Vector3.Lerp(new Vector3(0.75f, 0.85f, 1.25f), new Vector3(1.1f, 1f, 0.85f), fx.EventTint);
                color = Vector3.Lerp(fx.BaseColor, fx.BaseColor * tint, Math.Clamp(a, 0f, 1f));
                break;
            }
            case 4: // neon buzz
            {
                level = 1f + ((float)Math.Sin(s * 120.0) * 0.03f * a);
                if(live && t >= fx.NextEvent)
                {
                    fx.NextEvent = t + ((2.0 + (s_random.NextDouble() * 6.0)) / Math.Clamp(fx.Speed, 0.05f, 10f));
                    fx.EventStart = t;
                }
                double since = t - fx.EventStart;
                if(since is >= 0 and < 0.18)
                    level *= since % 0.06 < 0.03 ? 1f - (0.85f * Math.Clamp(a, 0f, 1f)) : 1f;
                break;
            }
            case 5: // lightning
            {
                if(live && t >= fx.NextEvent)
                {
                    fx.EventStart = t;
                    fx.EventLevel = 0.7f + ((float)s_random.NextDouble() * 0.6f);
                    fx.NextEvent = t + ((3.0 + (s_random.NextDouble() * 7.0)) / Math.Clamp(fx.Speed, 0.05f, 10f));
                }
                double since = t - fx.EventStart;
                float flash = since < 0 ? 0f
                    : since < 0.08 ? 1f
                    : since < 0.16 ? 0.15f
                    : since < 0.24 ? 0.85f
                    : MathF.Exp(-(float)(since - 0.24) * 9f) * 0.8f;
                level = Math.Clamp(flash * fx.EventLevel * MathF.Max(a, 0.01f), 0f, 3f);
                break;
            }
            case 6: // police lights
            {
                double phase = (s * 2.0) % 1.0;
                bool second = phase >= 0.5;
                double local = phase % 0.5;
                bool strobeOn = local < 0.08 || (local > 0.14 && local < 0.22);
                color = second ? fx.Color2 : fx.BaseColor;
                level = strobeOn ? 1f : 1f - Math.Clamp(a, 0f, 1f);
                break;
            }
            case 7: // pulse
                level = 1f + (MathF.Sin((float)(s * 2.0)) * 0.5f * a);
                break;
            case 8: // rainbow
            {
                float hue = (float)((s * 0.08) % 1.0);
                var rgb = Hue(hue);
                float bright = MathF.Max(fx.BaseColor.X, MathF.Max(fx.BaseColor.Y, fx.BaseColor.Z));
                var target = rgb * rgb * 6f * MathF.Max(bright / 6f, 0.05f);
                color = Vector3.Lerp(fx.BaseColor, target, Math.Clamp(a, 0f, 1f));
                break;
            }
            case 9: // color shift
            {
                float k = 0.5f - (0.5f * MathF.Cos((float)(s * 1.2)));
                color = Vector3.Lerp(fx.BaseColor, fx.Color2, k * Math.Clamp(a, 0f, 1f));
                break;
            }
            case 10: // club lights
            {
                if(live && t >= fx.NextEvent)
                {
                    fx.NextEvent = t + (0.45 / Math.Clamp(fx.Speed, 0.05f, 10f));
                    fx.EventStart = t;
                    fx.EventTint = (float)s_random.NextDouble();
                }
                var rgb = Hue(MathF.Round(fx.EventTint * 6f) / 6f);
                float bright = MathF.Max(fx.BaseColor.X, MathF.Max(fx.BaseColor.Y, fx.BaseColor.Z));
                color = Vector3.Lerp(fx.BaseColor, rgb * rgb * 6f * MathF.Max(bright / 6f, 0.05f), Math.Clamp(a, 0f, 1f));
                double since = t - fx.EventStart;
                level = since < 0.06 ? 1.4f : 1f - (0.25f * Math.Clamp(a, 0f, 1f) * (float)Math.Min(1.0, since * 3.0));
                break;
            }
        }
        return (level, color);
    }

    /// <summary>A fully saturated color for a hue (0..1).</summary>
    public static Vector3 Hue(float h)
    {
        h = (h % 1f + 1f) % 1f * 6f;
        float x = 1f - MathF.Abs((h % 2f) - 1f);
        return h switch
        {
            < 1f => new Vector3(1f, x, 0f),
            < 2f => new Vector3(x, 1f, 0f),
            < 3f => new Vector3(0f, 1f, x),
            < 4f => new Vector3(0f, x, 1f),
            < 5f => new Vector3(x, 0f, 1f),
            _ => new Vector3(1f, 0f, x),
        };
    }

    /// <summary>Starts or stops a motion; stopping puts the light back where you had it.</summary>
    public void SetMotion(LightEntity? entity, IGameLight light, int motion)
    {
        var fx = Get(light);
        motion = Math.Clamp(motion, 0, MotionNames.Length - 1);
        if(fx.Motion == motion)
            return;
        if(fx.Motion == 4 && fx.Effect == 0)
            RestoreBase(light, fx);
        if(motion == 0 && fx.HasHome && light.IsValid)
        {
            Move(entity, light, fx, fx.Home, (Quaternion)light.GameLight->Transform.Rotation);
            fx.HasHome = false;
        }
        fx.Motion = motion;
        fx.Dim = 1f;
        fx.MovedWhenSaved = null;
    }

    // The middle of what a light moves around: the actor you picked, or whoever is closest.
    private Vector3 Middle(Fx fx, Vector3 near)
    {
        var bone = Bones[Math.Clamp(fx.Bone, 0, Bones.Length - 1)].Bone;
        if(fx.Target is { IsAttached: true } && fx.Target.GameObject.Address != 0 && TryBone(fx.Target, bone, out var picked, out _))
            return picked;
        float best = float.MaxValue;
        var middle = near + Vector3.UnitZ;
        foreach(var actor in _entityManager.TryGetAllActors())
        {
            if(!TryBone(actor, "j_sebo_c", out var chest, out _))
                continue;
            float far = Vector3.DistanceSquared(chest, near);
            if(far < best)
                (best, middle) = (far, chest);
        }
        return middle;
    }

    private void Place(LightEntity entity, IGameLight light, Fx fx, double t)
    {
        bool attached = fx.Follow || fx.Aim;
        // Find who to follow (after loading a scene it's known by name only).
        if((attached || fx.TargetName is not null) && (fx.Target is null || !fx.Target.IsAttached || fx.Target.GameObject.Address == 0))
        {
            fx.Target = null;
            if(fx.TargetName is not null)
                foreach(var actor in _entityManager.TryGetAllActors())
                    if(actor.FriendlyName == fx.TargetName) { fx.Target = actor; break; }
        }
        Vector3 bonePos = default;
        var actorRot = Quaternion.Identity;
        attached = attached && fx.Target is not null && TryBone(fx.Target, Bones[Math.Clamp(fx.Bone, 0, Bones.Length - 1)].Bone, out bonePos, out actorRot);
        if(!attached && fx.Motion == 0)
            return;

        var gl = light.GameLight;
        Vector3 pos = (Vector3)gl->Transform.Position;
        Quaternion rot = (Quaternion)gl->Transform.Rotation;
        bool byHand = !float.IsNaN(fx.LastPosition.X) && Vector3.DistanceSquared(pos, fx.LastPosition) > 1e-8f;

        if(fx.Motion != 0)
        {
            // Its own place goes along when you move it by hand; the motion is added on top.
            if(!fx.HasHome)
            {
                fx.Home = pos - (fx.MovedWhenSaved ?? Vector3.Zero);
                fx.MovedWhenSaved = null;
                fx.HasHome = true;
                if(attached && fx.Follow && !fx.HasOffset)
                {
                    fx.Offset = Vector3.Transform(fx.Home - bonePos, Quaternion.Inverse(actorRot));
                    fx.HasOffset = true;
                }
            }
            else if(byHand)
            {
                fx.Home += pos - fx.LastPosition;
                fx.HasOffset = false;
            }
            if(attached && fx.Follow)
            {
                if(!fx.HasOffset)
                {
                    fx.Offset = Vector3.Transform(fx.Home - bonePos, Quaternion.Inverse(actorRot));
                    fx.HasOffset = true;
                }
                fx.Home = bonePos + Vector3.Transform(fx.Offset, actorRot);
            }
            float period = Math.Clamp(fx.MotionTime, 0.2f, 120f);
            if(!WorldStop.IsOn)
                period = Clips.ClipClock.FitPeriod(period);
            float turn = (float)((t / period) % 1.0);
            if(fx.MotionBack)
                turn = (1f - turn) % 1f;
            pos = MotionAt(fx.Motion, turn, fx.MotionSize, fx.Home, Middle(fx, fx.Home), out fx.Dim);
        }
        else if(fx.Follow)
        {
            // Moved by hand (or just turned on): keep this new spot next to the bone.
            if(!fx.HasOffset || byHand)
            {
                fx.Offset = Vector3.Transform(pos - bonePos, Quaternion.Inverse(actorRot));
                fx.HasOffset = true;
            }
            pos = bonePos + Vector3.Transform(fx.Offset, actorRot);
        }

        if(attached && fx.Aim)
        {
            var dir = bonePos - pos;
            if(dir.LengthSquared() > 1e-6f)
                rot = LookRotation(Vector3.Normalize(dir));
        }
        Move(entity, light, fx, pos, rot);
    }

    private static void Move(LightEntity? entity, IGameLight light, Fx fx, Vector3 pos, Quaternion rot)
    {
        var gl = light.GameLight;
        LightTransformCapabilityOf(entity, out var transform);
        if(transform is not null)
        {
            var current = transform.Transform;
            transform.Transform = new global::Brio.Core.Transform { Position = pos, Rotation = rot, Scale = current.Scale == Vector3.Zero ? Vector3.One : current.Scale };
        }
        else
        {
            gl->Transform.Position = pos;
            gl->Transform.Rotation = rot;
        }
        fx.LastPosition = pos;
        fx.LastRotation = rot;
    }

    private static void LightTransformCapabilityOf(LightEntity? entity, out global::Brio.Capabilities.World.LightTransformCapability? transform)
    {
        transform = null;
        if(entity is not null && entity.TryGetCapability<global::Brio.Capabilities.World.LightTransformCapability>(out var found))
            transform = found;
    }

    /// <summary>A light shines along its own Z axis: turn it so Z points along dir.</summary>
    internal static Quaternion LookRotation(Vector3 dir)
    {
        var up = MathF.Abs(Vector3.Dot(dir, Vector3.UnitY)) > 0.99f ? Vector3.UnitX : Vector3.UnitY;
        var x = Vector3.Normalize(Vector3.Cross(up, dir));
        var y = Vector3.Cross(dir, x);
        var m = new Matrix4x4(
            x.X, x.Y, x.Z, 0,
            y.X, y.Y, y.Z, 0,
            dir.X, dir.Y, dir.Z, 0,
            0, 0, 0, 1);
        return Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(m));
    }

    internal static bool TryBone(ActorEntity actor, string boneName, out Vector3 position, out Quaternion actorRotation)
    {
        position = default;
        actorRotation = Quaternion.Identity;
        if(!actor.TryGetCapability<SkeletonPosingCapability>(out var posing) || posing.CharacterSkeleton is not { IsValid: true } skeleton)
            return false;
        var charaBase = skeleton.CharacterBase;
        if(charaBase == null)
            return false;
        var objPos = (Vector3)charaBase->CharacterBase.DrawObject.Object.Position;
        var objRot = (Quaternion)charaBase->CharacterBase.DrawObject.Object.Rotation;
        var objScale = (Vector3)charaBase->CharacterBase.DrawObject.Object.Scale;
        actorRotation = objRot;
        if(boneName == "n_root")
        {
            position = objPos;
            return true;
        }
        var model = new global::Brio.Core.Transform
        {
            Position = objPos,
            Rotation = objRot,
            Scale = objScale * charaBase->ScaleFactor,
        }.ToMatrix();
        var bone = skeleton.GetFirstVisibleBone(boneName);
        if(bone is null)
            return false;
        position = Vector3.Transform(bone.LastTransform.Position, model);
        return true;
    }

    public void Dispose()
    {
        _framework.Update -= OnUpdate;
        _gPoseService.OnGPoseStateChange -= OnGPoseStateChange;
        Instance = null;
        GC.SuppressFinalize(this);
    }
}

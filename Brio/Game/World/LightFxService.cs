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
    private readonly Random _random = new();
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
        if(fx.Effect != 0 && effect == 0)
            RestoreBase(light, fx);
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
        fx.TargetName = target?.FriendlyName;
        fx.Bone = Math.Clamp(bone, 0, Bones.Length - 1);
        fx.HasOffset = false; // measured again from where the light is now
        fx.LastPosition = new(float.NaN);
    }

    // ---------- Saving ----------

    public LightFxDTO? ToDTO(IGameLight light)
    {
        if(!TryGet(light, out var fx) || (fx.Effect == 0 && !fx.Follow && !fx.Aim && fx.Role == 0 && fx.Gel < 0))
            return null;
        return new LightFxDTO
        {
            Effect = fx.Effect, Speed = fx.Speed, Amount = fx.Amount, Color2 = fx.Color2,
            BaseIntensity = fx.HasBase ? fx.BaseIntensity : light.GameLight->RenderLight->Intensity,
            BaseColor = fx.HasBase ? fx.BaseColor : (Vector3)light.GameLight->RenderLight->Color,
            Follow = fx.Follow, Aim = fx.Aim, TargetName = fx.Target?.FriendlyName ?? fx.TargetName,
            Bone = fx.Bone, Offset = fx.Offset, HasOffset = fx.HasOffset,
            Role = fx.Role, Kelvin = fx.Kelvin, Tint = fx.Tint, Gel = fx.Gel, GelStrength = fx.GelStrength,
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
            Role = dto.Role, Kelvin = dto.Kelvin, Tint = dto.Tint, Gel = dto.Gel, GelStrength = dto.GelStrength,
        };
        if(dto.Effect != 0 && gameLight->RenderLight != null)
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
        }
    }

    private void OnUpdate(IFramework framework)
    {
        if(_fx.Count == 0 || !_gPoseService.IsGPosing)
            return;
        try
        {
            double t = _clock.Elapsed.TotalSeconds;
            var alive = new HashSet<nint>();
            foreach(var entity in _lighting.SpawnedLightEntities)
            {
                var light = entity.GameLight;
                if(light is null || !light.IsValid || light.GameLight->RenderLight == null)
                    continue;
                var key = (nint)light.GameLight;
                alive.Add(key);
                if(!_fx.TryGetValue(key, out var fx))
                    continue;
                if(fx.Effect != 0)
                    Animate(light, fx, t);
                if(fx.Follow || fx.Aim)
                    Place(entity, light, fx);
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
            Brio.Log.Warning(ex, "[Lights] Light effects stopped.");
            _fx.Clear();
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
        float i = MathF.Floor((float)x);
        float f = (float)x - i;
        float u = f * f * (3f - (2f * f));
        return (Hash(i + seed) * (1f - u)) + (Hash(i + 1f + seed) * u);
    }

    private void Animate(IGameLight light, Fx fx, double t)
    {
        var r = light.GameLight->RenderLight;

        // You changed the brightness or color yourself: that's the new starting point.
        Vector3 currentColor = r->Color;
        if(!fx.HasBase || r->Intensity != fx.LastIntensity || currentColor != fx.LastColor)
        {
            fx.BaseIntensity = r->Intensity;
            fx.BaseColor = currentColor;
            fx.HasBase = true;
        }

        double s = t * Math.Clamp(fx.Speed, 0.05f, 10f);
        float a = Math.Clamp(fx.Amount, 0f, 2f);
        float level = 1f;
        var color = fx.BaseColor;
        float seed = (float)(((nint)light.GameLight).GetHashCode() % 97);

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
                if(t >= fx.NextEvent)
                {
                    fx.NextEvent = t + ((0.12 + (_random.NextDouble() * 0.55)) / Math.Clamp(fx.Speed, 0.05f, 10f));
                    fx.EventLevel = 0.35f + ((float)_random.NextDouble() * 0.9f);
                    fx.EventTint = (float)_random.NextDouble();
                }
                level = 1f + ((fx.EventLevel - 1f) * a) + ((Smooth(s * 20.0, seed) - 0.5f) * 0.08f * a);
                var tint = Vector3.Lerp(new Vector3(0.75f, 0.85f, 1.25f), new Vector3(1.1f, 1f, 0.85f), fx.EventTint);
                color = Vector3.Lerp(fx.BaseColor, fx.BaseColor * tint, Math.Clamp(a, 0f, 1f));
                break;
            }
            case 4: // neon buzz
            {
                level = 1f + (MathF.Sin((float)(s * 120.0)) * 0.03f * a);
                if(t >= fx.NextEvent)
                {
                    fx.NextEvent = t + ((2.0 + (_random.NextDouble() * 6.0)) / Math.Clamp(fx.Speed, 0.05f, 10f));
                    fx.EventStart = t;
                }
                double since = t - fx.EventStart;
                if(since < 0.18)
                    level *= since % 0.06 < 0.03 ? 1f - (0.85f * Math.Clamp(a, 0f, 1f)) : 1f;
                break;
            }
            case 5: // lightning
            {
                if(t >= fx.NextEvent)
                {
                    fx.EventStart = t;
                    fx.EventLevel = 0.7f + ((float)_random.NextDouble() * 0.6f);
                    fx.NextEvent = t + ((3.0 + (_random.NextDouble() * 7.0)) / Math.Clamp(fx.Speed, 0.05f, 10f));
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
                if(t >= fx.NextEvent)
                {
                    fx.NextEvent = t + (0.45 / Math.Clamp(fx.Speed, 0.05f, 10f));
                    fx.EventStart = t;
                    fx.EventTint = (float)_random.NextDouble();
                }
                var rgb = Hue(MathF.Round(fx.EventTint * 6f) / 6f);
                float bright = MathF.Max(fx.BaseColor.X, MathF.Max(fx.BaseColor.Y, fx.BaseColor.Z));
                color = Vector3.Lerp(fx.BaseColor, rgb * rgb * 6f * MathF.Max(bright / 6f, 0.05f), Math.Clamp(a, 0f, 1f));
                double since = t - fx.EventStart;
                level = since < 0.06 ? 1.4f : 1f - (0.25f * Math.Clamp(a, 0f, 1f) * (float)Math.Min(1.0, since * 3.0));
                break;
            }
        }

        r->Intensity = fx.BaseIntensity * MathF.Max(0f, level);
        r->Color = color;
        fx.LastIntensity = r->Intensity;
        fx.LastColor = color;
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

    private void Place(LightEntity entity, IGameLight light, Fx fx)
    {
        // Find who to follow (after loading a scene it's known by name only).
        if(fx.Target is null || fx.Target.GameObject.Address == 0)
        {
            fx.Target = null;
            if(fx.TargetName is not null)
                foreach(var actor in _entityManager.TryGetAllActors())
                    if(actor.FriendlyName == fx.TargetName) { fx.Target = actor; break; }
            if(fx.Target is null)
                return;
        }
        if(!TryBone(fx.Target, Bones[Math.Clamp(fx.Bone, 0, Bones.Length - 1)].Bone, out var bonePos, out var actorRot))
            return;

        var gl = light.GameLight;
        Vector3 pos = (Vector3)gl->Transform.Position;
        Quaternion rot = (Quaternion)gl->Transform.Rotation;

        if(fx.Follow)
        {
            // Moved by hand (or just turned on): keep this new spot next to the bone.
            if(!fx.HasOffset || (!float.IsNaN(fx.LastPosition.X) && Vector3.DistanceSquared(pos, fx.LastPosition) > 1e-8f))
            {
                fx.Offset = Vector3.Transform(pos - bonePos, Quaternion.Inverse(actorRot));
                fx.HasOffset = true;
            }
            pos = bonePos + Vector3.Transform(fx.Offset, actorRot);
        }

        if(fx.Aim)
        {
            var dir = bonePos - pos;
            if(dir.LengthSquared() > 1e-6f)
                rot = LookRotation(Vector3.Normalize(dir));
        }

        if(entity.TryGetCapability<global::Brio.Capabilities.World.LightTransformCapability>(out var transform))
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

    /// <summary>A light shines along its own Z axis: turn it so Z points along dir.</summary>
    private static Quaternion LookRotation(Vector3 dir)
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

    private static bool TryBone(ActorEntity actor, string boneName, out Vector3 position, out Quaternion actorRotation)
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

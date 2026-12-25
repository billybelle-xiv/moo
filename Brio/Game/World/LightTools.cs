using Brio.Entities.World;
using Brio.Game.World.Lights;
using Brio.Services.Models;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace Brio.Game.World;

/// <summary>BillyBrio's quick helpers for a whole set of lights: solo, copy and paste, and one dimmer for all.</summary>
public static unsafe class LightTools
{
    private static LightingService? Lighting => Brio.TryGetService<LightingService>(out var lighting) ? lighting : null;

    // ---------- Solo ----------
    private static LightEntity? s_solo;
    private static bool s_soloWasHidden;
    private static readonly List<LightEntity> s_hidden = [];

    public static bool IsSolo(LightEntity light) => ReferenceEquals(s_solo, light);

    /// <summary>Switched off by you (not just for the moment because another light is alone).</summary>
    public static bool IsHidden(LightEntity light)
        => s_solo is null || (!IsSolo(light) && !s_hidden.Contains(light)) ? light.GameLight is { IsValid: true, IsVisible: false } : IsSolo(light) && s_soloWasHidden;

    /// <summary>Hides every other light, or brings them back. The map's own lights are left alone.</summary>
    public static void ToggleSolo(LightEntity light)
    {
        bool stop = IsSolo(light);
        EndSolo();
        if(stop || Lighting is not { } lighting || light.GameLight is not { IsValid: true, IsWorldLight: false })
            return;
        s_solo = light;
        s_soloWasHidden = !light.GameLight.IsVisible;
        light.GameLight.SetVisibility(true);
        foreach(var other in lighting.SpawnedLightEntities)
        {
            if(ReferenceEquals(other, light) || other.GameLight is not { IsValid: true, IsWorldLight: false, IsVisible: true } game)
                continue;
            game.SetVisibility(false);
            s_hidden.Add(other);
        }
    }

    private static void EndSolo()
    {
        foreach(var light in s_hidden)
            if(light.IsAttached && light.GameLight is { IsValid: true })
                light.GameLight.SetVisibility(true);
        if(s_soloWasHidden && s_solo is { IsAttached: true, GameLight.IsValid: true })
            s_solo.GameLight.SetVisibility(false);
        Forget();
    }

    private static void Forget()
    {
        s_hidden.Clear();
        s_solo = null;
        s_soloWasHidden = false;
    }

    /// <summary>Every frame: a light that was removed while it was alone gives the others back.</summary>
    public static void Update()
    {
        if(s_solo is { IsAttached: false })
        {
            s_soloWasHidden = false;
            EndSolo();
        }
    }

    /// <summary>GPose ended: the lights are gone.</summary>
    public static void Reset()
    {
        Forget();
        AllLights = 1f;
    }

    // ---------- Copy and paste ----------
    private static LightDTO? s_copied;

    public static bool CanPaste => s_copied is not null;

    public static void Copy(LightEntity light)
    {
        if(Lighting?.SaveLightDTO(light.GameLight, Vector3.Zero) is not { } copy)
            return;
        // Copied in the middle of a flicker: take what you set, not that moment.
        if(copy.Fx is { } fx && (fx.Effect != 0 || fx.Motion == 4))
        {
            copy.Intensity = fx.BaseIntensity;
            copy.Color = fx.BaseColor;
        }
        s_copied = copy;
        Brio.PopToast($"Copied the settings of {light.FriendlyName}.", "BillyBrio");
    }

    /// <summary>Everything but where it is, where it points, who it follows and how it moves.</summary>
    public static void Paste(LightEntity light)
    {
        if(s_copied is not { } from || Lighting is not { } lighting || lighting.SaveLightDTO(light.GameLight, Vector3.Zero) is not { } to)
            return;
        to.LightType = from.LightType;
        to.Color = from.Color;
        to.Intensity = from.Intensity;
        to.Range = from.Range;
        to.Falloff = from.Falloff;
        to.LightAngle = from.LightAngle;
        to.FalloffAngle = from.FalloffAngle;
        to.CharacterShadowRange = from.CharacterShadowRange;
        to.ShadowPlaneNear = from.ShadowPlaneNear;
        to.ShadowPlaneFar = from.ShadowPlaneFar;
        to.FlatSkew = from.FlatSkew;
        to.FalloffMode = from.FalloffMode;
        to.Flags = from.Flags;

        var fx = to.Fx ?? new LightFxDTO();
        var look = from.Fx ?? new LightFxDTO();
        fx.Effect = look.Effect;
        fx.Speed = look.Speed;
        fx.Amount = look.Amount;
        fx.Color2 = look.Color2;
        fx.Kelvin = look.Kelvin;
        fx.Tint = look.Tint;
        fx.Gel = look.Gel;
        fx.GelStrength = look.GelStrength;
        fx.BaseIntensity = from.Intensity;
        fx.BaseColor = from.Color;
        to.Fx = fx;
        lighting.LoadLightFromDTO(to, light);

        if(light.TryGetCapability<global::Brio.Capabilities.World.LightRenderingCapability>(out var rendering))
            rendering.SelectedLightType = -1; // the type buttons look again
        if(light.TryGetCapability<global::Brio.Capabilities.World.LightTransformCapability>(out var transform))
            transform.Snapshot(); // one step to undo
    }

    // ---------- One dimmer for everything ----------
    public static float AllLights { get; private set; } = 1f;

    /// <summary>Brighter or dimmer together, so they keep their balance.</summary>
    public static void SetAllLights(float level)
    {
        level = Math.Clamp(level, 0.05f, 4f);
        float change = level / AllLights;
        AllLights = level;
        if(Lighting is not { } lighting || change == 1f)
            return;
        foreach(var light in lighting.SpawnedLightEntities)
        {
            if(light.GameLight is not { IsValid: true, IsWorldLight: false } game || game.GameLight->RenderLight == null)
                continue;
            var r = game.GameLight->RenderLight;
            r->Intensity *= change;
            LightFxService.Instance?.Dimmed(game, change, r->Intensity);
        }
    }
}

using System;
using System.Numerics;

namespace Brio.Game.World;

/// <summary>
/// BillyBrio: scene-wide film looks, applied to the game's atmosphere every frame (GPose only).
///  - Haze: a thin atmospheric haze, like a hazer on a film set. Makes depth and rim light read.
///    Uses the game's fog, so it can't be used together with BillyDrop (which uses the fog itself).
///  - Day-for-night: the old film trick of shooting in daylight and making it read as moonlight:
///    the sun and ambient light go darker and cool blue, colors get quieter.
/// </summary>
public static class FilmLook
{
    public static bool InGPose; // set by LightFxService
    public static bool HazeOn;
    public static float HazeAmount = 0.25f;  // 0..1
    public static float HazeStart = 3f;      // metres from the camera before it starts
    public static float HazeDepth = 25f;     // how gradually it builds up
    public static Vector3 HazeColor = new(0.72f, 0.76f, 0.84f);

    public static bool NightOn;
    public static float NightAmount = 1f;    // 0..1

    public static bool HazeBlockedByBillyDrop => FlatBackgroundService.Instance?.IsActive == true;

    private static Vector3 _sunBase, _sunWritten, _moonBase, _moonWritten, _ambBase, _ambWritten;
    private static float _satBase, _satWritten = float.NaN;

    public static unsafe void Apply(EnvState* state)
    {
        if(state == null || !InGPose || (!HazeOn && !NightOn))
            return;
        try
        {
            if(HazeOn && !HazeBlockedByBillyDrop)
            {
                float a = Math.Clamp(HazeAmount, 0f, 1f);
                state->Fog.Color = new Vector4(HazeColor, 1f);
                state->Fog.Distance = MathF.Max(0f, HazeStart);
                state->Fog.Thickness = MathF.Max(0.5f, HazeDepth);
                state->Fog.FogOpacity = a * 10f;
                state->Fog.SkyOpacity = MathF.Max(state->Fog.SkyOpacity, a * 4f);
            }

            if(NightOn)
            {
                float k = Math.Clamp(NightAmount, 0f, 1f);
                var sun = Vector3.Lerp(Vector3.One, new Vector3(0.26f, 0.34f, 0.62f), k);
                var amb = Vector3.Lerp(Vector3.One, new Vector3(0.2f, 0.26f, 0.48f), k);
                state->EnvironmentLighting.SunlightColor = Scale(state->EnvironmentLighting.SunlightColor, ref _sunBase, ref _sunWritten, sun);
                state->EnvironmentLighting.MoonlightColor = Scale(state->EnvironmentLighting.MoonlightColor, ref _moonBase, ref _moonWritten, sun);
                state->EnvironmentLighting.AmbientColor = Scale(state->EnvironmentLighting.AmbientColor, ref _ambBase, ref _ambWritten, amb);
                float sat = state->EnvironmentLighting.AmbientSaturation;
                float satBase = sat == _satWritten ? _satBase : sat;
                _satBase = satBase;
                _satWritten = satBase * (1f - (0.45f * k));
                state->EnvironmentLighting.AmbientSaturation = _satWritten;
            }
        }
        catch(Exception ex)
        {
            Brio.Log.Debug(ex, "[Lights] Film look failed.");
        }
    }

    // The game doesn't always rewrite these every frame; don't keep scaling our own result.
    private static Vector3 Scale(Vector3 current, ref Vector3 lastBase, ref Vector3 lastWritten, Vector3 k)
    {
        var baseValue = current == lastWritten ? lastBase : current;
        lastBase = baseValue;
        lastWritten = baseValue * k;
        return lastWritten;
    }

    public static void Reset()
    {
        HazeOn = false;
        NightOn = false;
    }
}

using Brio.Entities;
using Brio.Game.Camera;
using Brio.Game.GPose;
using Brio.Game.WorldObjects;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using MessagePack;
using System;
using System.Collections.Generic;
using System.Numerics;
using SceneObject = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object;
using SceneWorld = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.World;
using Dalamud.Interface.Textures;
using System.Threading.Tasks;

namespace Brio.Game.World;

[Serializable]
[MessagePackObject(keyAsPropertyName: true)]
public partial class FlatBackgroundSettings
{
    public bool Enabled { get; set; } = false;

    public Vector3 Color { get; set; } = new(1f, 1f, 1f);
    public float Opacity { get; set; } = 1f;          // 0 = off, 1 = solid

    // Where the background starts. Auto = just behind the farthest character from the camera.
    public bool AutoDistance { get; set; } = true;
    public float Padding { get; set; } = 3f;          // metres behind the farthest character (auto)
    public float IgnoreBeyond { get; set; } = 30f;    // auto distance ignores characters farther than this from the camera
    public float Distance { get; set; } = 10f;        // metres from the camera (manual)

    public float Softness { get; set; } = 0.1f;       // how gradually it fades in (game: fog thickness)
    public bool HideSun { get; set; } = true;

    // The void: stop drawing the world (ground, buildings, scenery) so nothing shows
    // through. Characters, Brio's props and lights stay.
    public bool HideWorld { get; set; } = true;
    public float KeepRadius { get; set; } = 0f;       // keep scenery within this many metres of your characters

    // Built-in exact color: paints every empty-background pixel exactly this color (no ReShade).
    public bool ExactColor { get; set; } = true;
    public bool PaintBehindCharacters { get; set; } = true; // exact color also covers anything farther than your characters
    public bool HideCreatures { get; set; } = true;          // hide mobs, animals, NPCs and other players
    public float WorldLight { get; set; } = 1f;              // sun/moon/ambient light: 0 = off, 1 = normal
    public int UiMaskMode { get; set; } = 2;           // 0 off, 1 alpha<1 = game UI, 2 alpha>0 = game UI
    public int StencilKeepMask { get; set; } = 0;      // keep only pixels with these stencil bits (characters); 0 = off
    public bool KeepSeeThrough { get; set; } = true;
    public bool KeepGameWindows { get; set; } = true;
    public bool KeepMyStuffAnyDistance { get; set; } = true; // your actors and props are never painted, however far // leave the game's own windows readable while the HUD is on   // keep see-through bits (hair strands, lace, glass)
    public bool OnlyKeepCharacters { get; set; } = true; // paint everything the game didn't mark as a character (stencil bit 8)
    public bool KeepSpawnedProps { get; set; } = true;   // with props spawned, fall back to the distance check so they stay
    public bool HideWeather { get; set; } = true;     // rain / floating particles

    // BillyBrio gradient backdrop (solid color mode): from Color to GradientColor.
    public bool GradientEnabled { get; set; } = false;
    public bool GradientRadial { get; set; } = false;     // false = straight line, true = circle from a center
    public Vector3 GradientColor { get; set; } = new(0.15f, 0.15f, 0.2f);
    public float GradientAngle { get; set; } = 0f;       // degrees; 0 = top to bottom
    public float GradientMidpoint { get; set; } = 0.5f;  // where the blend is half-way (0..1)
    public float GradientSoftness { get; set; } = 1f;    // how wide the blend is (small = a hard edge)
    public float GradientCenterX { get; set; } = 0.5f;   // radial center (0..1 across the screen)
    public float GradientCenterY { get; set; } = 0.45f;
    public float GradientSize { get; set; } = 0.75f;     // radial: how far it reaches (1 = screen height)
    public float GradientCurve { get; set; } = 1f;       // >1 holds the first color longer, <1 the second
    // BillyBrio wall textures (solid color mode): a bit of surface on the backdrop, like how a wall is painted.
    public int WallTexture { get; set; } = 0;              // 0 = flat, see BillydropWidget.WallTextureNames
    public float WallTextureStrength { get; set; } = 0.3f; // how strong the texture shows
    public float WallTextureScale { get; set; } = 1f;      // bigger = larger pattern
    public int WallTextureSeed { get; set; } = 0;          // "Shuffle": a different random layout

    // BillyBrio glossy floor (solid color mode): your characters mirrored softly in the ground.
    public bool FloorEnabled { get; set; } = false;
    public float FloorStrength { get; set; } = 0.45f;     // how much of the reflection shows
    public float FloorBlur { get; set; } = 0.35f;         // 0 = a mirror, 1 = satin
    public float FloorReach { get; set; } = 0.8f;         // metres up that are mirrored before it fades
    public float FloorOffset { get; set; } = 0f;          // metres up or down from where your characters stand

    // Clear water instead of a glossy floor.
    public bool FloorWater { get; set; } = false;
    public float FloorRipples { get; set; } = 0.35f;
    public float FloorRippleSize { get; set; } = 1f;
    public float FloorRippleSpeed { get; set; } = 1f;
    public Vector3 FloorTint { get; set; } = new(0.45f, 0.75f, 0.85f);
    public float FloorTintAmount { get; set; } = 0.18f;

    // Advanced: raw game fog values the friendly controls feed into.
    public float StrengthScale { get; set; } = 10f;   // Opacity 1 → game fog opacity of this much
    public float SkyCover { get; set; } = 10f;        // game sky opacity
    public float SkySmoothness { get; set; } = 0f;

    public FlatBackgroundSettings Clone() => (FlatBackgroundSettings)MemberwiseClone();
}

/// <summary>
/// One-click flat color background ("void").
///  1. The world itself stops being drawn: ground, water, buildings and scenery
///     (Brio's own props, characters and lights stay), so nothing can show through.
///  2. The game's fog colors everything behind your characters (the sky) one solid
///     color that lighting and shadows don't touch. With auto distance, the fog always
///     starts just behind your farthest character, so they're clear from any angle.
/// </summary>
public partial class FlatBackgroundService : IDisposable
{
    private readonly EntityManager _entityManager;
    private readonly VirtualCameraManager _cameraManager;
    private readonly GPoseService _gPoseService;
    private readonly IFramework _framework;
    private readonly WorldObjectService _worldObjectService;
    private readonly ITextureProvider _textureProvider;
    private readonly ITextureReadbackProvider _textureReadback;
    private readonly global::Brio.Game.Actor.OverworldHideService _overworldHide;

    // World light scaling: remember what we wrote so the game's own value isn't scaled twice.
    private Vector3 _lastSunBase, _lastMoonBase, _lastAmbientBase;
    private Vector3 _lastSunWritten, _lastMoonWritten, _lastAmbientWritten;

    // World pieces we stopped drawing, so they can be shown again.
    private readonly HashSet<nint> _hidden = [];

    public static FlatBackgroundService? Instance { get; private set; }

    public int HiddenCount => _hidden.Count;

    public FlatBackgroundSettings Settings { get; set; } = new();

    /// <summary>The distance actually in use this frame (auto or manual).</summary>
    public float CurrentDistance { get; private set; } = 10f;

    /// <summary>The space everything you spawned takes up (every frame): what's in there stays in front of the color.</summary>
    public List<global::Brio.Resources.Extra.PieceBounds.Box> SolidBoxes { get; } = [];
    /// <summary>Around your effects: whatever the game draws over the color there stays.</summary>
    public List<global::Brio.Resources.Extra.PieceBounds.Box> EffectBoxes { get; } = [];

    /// <summary>The game marks characters with this stencil bit (found with the stencil debug view).</summary>
    public const int CharacterStencilBit = 8;

    /// <summary>Which stencil bits the background pass keeps right now (0 = use distance only).</summary>
    public int EffectiveStencilKeepMask
    {
        get
        {
            if(!Settings.OnlyKeepCharacters)
                return 0;
            return CharacterStencilBit;
        }
    }

    public FlatBackgroundService(EntityManager entityManager, VirtualCameraManager cameraManager, GPoseService gPoseService, IFramework framework, WorldObjectService worldObjectService,
        ITextureProvider textureProvider, ITextureReadbackProvider textureReadback, global::Brio.Game.Actor.OverworldHideService overworldHide)
    {
        Instance = this;
        _overworldHide = overworldHide;
        _textureProvider = textureProvider;
        _textureReadback = textureReadback;
        _worldObjectService = worldObjectService;
        _entityManager = entityManager;
        _cameraManager = cameraManager;
        _gPoseService = gPoseService;
        _framework = framework;

        _framework.Update += OnFrameworkUpdate;
        _gPoseService.OnGPoseStateChange += OnGPoseStateChange;
    }

    public bool IsActive => Settings.Enabled && _gPoseService.IsGPosing;

    private void OnFrameworkUpdate(IFramework framework)
    {
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            OnFrameworkUpdateInner();
            BackgroundInjector.Instance?.RestWhenIdle();
        }
        finally
        {
            if(IsActive)
                FlatBackgroundRenderer.Perf.AddCpu(System.Diagnostics.Stopwatch.GetTimestamp() - t0);
        }
    }

    private void OnFrameworkUpdateInner()
    {
        try
        {
            FlatBackgroundRenderer.CaptureWatchdog(Brio.TryGetService<global::Brio.Game.GPose.GPoseService>(out var gpose) && gpose.IsGPosing);
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "[BillyBrio] Screenshot watchdog failed.");
        }

        // Settings that no longer have a control (older scenes may have saved other values).
        {
            var st = Settings;
            st.AutoDistance = true;
            st.KeepRadius = 0f;
            st.PaintBehindCharacters = true;
            st.OnlyKeepCharacters = true;
            st.KeepMyStuffAnyDistance = true;
            st.HideSun = true;
            st.HideWeather = st.HideWorld;
            if(st.Padding < 1f) st.Padding = 3f;
        }

        if(IsActive && Settings.KeepSpawnedProps && _worldObjectService.HasAny)
            _worldObjectService.GetSpawnedBoxes(SolidBoxes, EffectBoxes);
        else
        {
            SolidBoxes.Clear();
            EffectBoxes.Clear();
        }

        // Keep the background pass running when the HUD is hidden.
        global::Brio.UI.UIManager.Instance?.SetKeepDrawingWhenHidden(IsActive && Settings.ExactColor);

        if(!IsActive || !Settings.HideWorld)
        {
            if(_hidden.Count > 0)
                RestoreWorld();

            if(!IsActive)
                return;
        }
        else
        {
            // Walking the whole scene is the costly part; the world barely changes, so a few
            // times a second is plenty (and right away when it's first switched on).
            if(_hidden.Count == 0 || ++_worldWalkFrame >= 8)
            {
                _worldWalkFrame = 0;
                long tw = System.Diagnostics.Stopwatch.GetTimestamp();
                UpdateWorldVisibility();
                FlatBackgroundRenderer.Perf.AddPart(FlatBackgroundRenderer.Perf.PartWorld, System.Diagnostics.Stopwatch.GetTimestamp() - tw);
            }
        }

        var settings = Settings;
        if(!settings.AutoDistance)
        {
            CurrentDistance = settings.Distance;
            return;
        }

        var camera = _cameraManager.CurrentCamera;
        if(camera is null)
        {
            CurrentDistance = settings.Distance;
            return;
        }

        var cameraPos = camera.ViewPosition;
        float farthest = -1f;
        float nearest = float.MaxValue;
        try
        {
            foreach(var actor in _entityManager.TryGetAllActors())
            {
                var go = actor.GameObject;
                if(go is null || !go.IsValid())
                    continue;

                // Brio moves actors by their model, and the game's own position can stay
                // behind at the spawn spot, so measure to where the model actually is.
                var position = go.Position;
                unsafe
                {
                    var native = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)go.Address;
                    if(native != null && native->DrawObject != null)
                        position = native->DrawObject->Object.Position;
                }

                var distance = Vector3.Distance(cameraPos, position);
                nearest = MathF.Min(nearest, distance);
                if(!settings.KeepMyStuffAnyDistance && distance > settings.IgnoreBeyond)
                    continue; // stray actor far away (e.g. left at another spot)

                farthest = MathF.Max(farthest, distance);
            }
        }
        catch
        {
            // keep last frame's distance
            return;
        }

        // Your props count too, so they're never painted over.
        if(settings.KeepMyStuffAnyDistance)
        {
            foreach(var box in SolidBoxes)
                farthest = MathF.Max(farthest, FarCorner(cameraPos, box.Min, box.Max));
            foreach(var box in EffectBoxes)
                farthest = MathF.Max(farthest, FarCorner(cameraPos, box.Min, box.Max));
        }

        // If every character is past 'Ignore past' (camera pulled far back), fit the closest
        // one instead, so your own character never gets painted over.
        if(farthest < 0 && nearest < float.MaxValue)
            farthest = nearest;

        CurrentDistance = farthest < 0 ? settings.Distance : farthest + settings.Padding;
    }

    private static float FarCorner(Vector3 from, Vector3 min, Vector3 max)
        => Vector3.Max(Vector3.Abs(min - from), Vector3.Abs(max - from)).Length();

    // ---------- Fog tuning (for perfect hair) ----------
    // The game's lighting and color grading change the fog color on its way to the screen,
    // so asking for red doesn't give exactly red. Each frame BillyBrio measures what actually
    // came out and nudges the fog color until the game itself draws exactly your color.
    // Then fine hair is blended against the right color by the game, like normal.
    private Vector3 _tunedFog = new(-1f);
    private Vector3 _tunedFor = new(-1f);
    private int _lastMeasuredVersion;

    private Vector3 TunedFogColor(Vector3 target)
    {
        // Painting inside the game's drawing covers the sky anyway; no need to tune the fog.
        if(FlatBackgroundRenderer.InGamePaintingActive)
            return target;

        if(_tunedFor != target || _tunedFog.X < 0)
        {
            _tunedFor = target;
            _tunedFog = target;
        }

        // Small, slow steps (the measurement is a couple of frames behind), so it settles
        // smoothly instead of flickering back and forth.
        if(FlatBackgroundRenderer.MeasuredVersion - _lastMeasuredVersion >= 4)
        {
            _lastMeasuredVersion = FlatBackgroundRenderer.MeasuredVersion;
            var error = target - FlatBackgroundRenderer.MeasuredBackground;
            if(error.Length() > 0.004f)
            {
                var step = Vector3.Clamp(error * 0.25f, new Vector3(-0.05f), new Vector3(0.05f));
                _tunedFog = Vector3.Clamp(_tunedFog + step, Vector3.Zero, new Vector3(8f));
            }
        }

        return _tunedFog;
    }

    /// <summary>Called by EnvironmentService after the game updates the environment each frame.</summary>
    public unsafe void Apply(EnvState* state)
    {
        if(!IsActive || state == null)
            return;

        var s = Settings;
        // With the solid color on, the game's own fog/sky is always full strength, so the
        // background the game draws behind your hair is (nearly) the same color already
        // and fine strands blend into it naturally.
        var opacity = s.ExactColor ? 1f : Math.Clamp(s.Opacity, 0f, 1f);

        var fogColor = s.ExactColor ? TunedFogColor(BackColor) : s.Color;
        state->Fog.Color = new Vector4(fogColor, 1f);
        state->Fog.Distance = MathF.Max(0f, CurrentDistance);
        state->Fog.Thickness = MathF.Max(0.01f, s.Softness);
        // Solid color: only the sky is colored. Fog also tints characters (it's what turned
        // your skin red), so it stays off; the world behind is hidden anyway.
        state->Fog.FogOpacity = s.ExactColor ? 0f : opacity * s.StrengthScale;
        state->Fog.SkyOpacity = opacity * s.SkyCover;
        state->Fog.SkySmoothness = s.SkySmoothness;

        if(s.HideSun)
            state->Fog.SunVisibility = 0f;

        // World light (sun, moon and ambient light on your characters).
        var k = Math.Clamp(s.WorldLight, 0f, 2f);
        if(MathF.Abs(k - 1f) > 0.001f)
        {
            state->EnvironmentLighting.SunlightColor = Scale(state->EnvironmentLighting.SunlightColor, ref _lastSunBase, ref _lastSunWritten, k);
            state->EnvironmentLighting.MoonlightColor = Scale(state->EnvironmentLighting.MoonlightColor, ref _lastMoonBase, ref _lastMoonWritten, k);
            state->EnvironmentLighting.AmbientColor = Scale(state->EnvironmentLighting.AmbientColor, ref _lastAmbientBase, ref _lastAmbientWritten, k);
        }

        // The sky has its own layers (clouds, stars, moon) drawn on top of the fog,
        // which made it a different shade from the rest. Switch them off, and paint
        // anything left of the clouds the background color.
        if(s.HideWorld)
        {
            state->Stars.StarCount = 0f;
            state->Stars.StarIntensity = 0f;
            state->Stars.ConstellationCount = 0f;
            state->Stars.ConstellationIntensity = 0f;
            state->Stars.GalaxyIntensity = 0f;
            state->Stars.MoonBrightness = 0f;

            state->Clouds.CloudColor1 = fogColor;
            state->Clouds.CloudColor2 = fogColor;
        }

        if(s.HideWorld && s.HideWeather)
        {
            state->Rain.Raindrops = 0f;
            state->Rain.Intensity = 0f;
            state->Particles.Intensity = 0f;
        }
    }

    // ---------- Mobs, animals, NPCs, other players ----------


    /// <summary>The Overworld hider reads this every frame.</summary>
    public bool WantsCreaturesHidden => IsActive && Settings.HideCreatures;

    // ---------- Auto-match the sky ----------

    public bool IsMatching { get; private set; }
    public string MatchStatus { get; private set; } = string.Empty;

    /// <summary>
    /// Looks at the screen, finds the two background shades (sky vs. the rest) and
    /// tries sky cover / sky smoothness values until they look the same.
    /// Call from the UI (needs the main viewport id).
    /// </summary>
    public void StartAutoMatch(uint viewportId)
    {
        if(IsMatching || !IsActive)
            return;

        IsMatching = true;
        MatchStatus = "Matching...";
        _ = _framework.RunOnTick(() => AutoMatchAsync(viewportId));
    }

    private async Task AutoMatchAsync(uint viewportId)
    {
        var s = Settings;
        float originalCover = s.SkyCover, originalSmooth = s.SkySmoothness;

        try
        {
            async Task<float> Try(float cover, float smooth)
            {
                s.SkyCover = cover;
                s.SkySmoothness = smooth;
                await _framework.DelayTicks(4); // let the game draw it
                var score = await MeasureMismatch(viewportId);
                MatchStatus = $"Matching... sky cover {cover:0.#}, difference {score:0.0}";
                return score;
            }

            float startScore = await Try(originalCover, originalSmooth);
            if(startScore < 1.5f)
            {
                MatchStatus = "Already matching.";
                return;
            }

            float bestCover = originalCover, bestSmooth = originalSmooth, best = startScore;

            // Coarse search over sky cover, then a finer one around the best.
            foreach(var cover in new[] { 0f, 2f, 5f, 10f, 15f, 20f, 30f, 45f, 60f, 80f, 100f })
            {
                var score = await Try(cover, bestSmooth);
                if(score < best) { best = score; bestCover = cover; }
            }

            float step = 4f;
            for(int i = 0; i < 6 && best > 0.5f; i++)
            {
                foreach(var cover in new[] { bestCover - step, bestCover + step })
                {
                    if(cover < 0f || cover > 100f) continue;
                    var score = await Try(cover, bestSmooth);
                    if(score < best) { best = score; bestCover = cover; }
                }
                step /= 2f;
            }

            // Sky smoothness can change how the sky blends near the horizon.
            foreach(var smooth in new[] { 0f, 10f, 50f, 200f, 1000f })
            {
                var score = await Try(bestCover, smooth);
                if(score < best) { best = score; bestSmooth = smooth; }
            }

            s.SkyCover = bestCover;
            s.SkySmoothness = bestSmooth;
            MatchStatus = best < 3f
                ? $"Matched! (sky cover {bestCover:0.#}, smoothness {bestSmooth:0})"
                : $"Closest match: sky cover {bestCover:0.#}, smoothness {bestSmooth:0} (difference {best:0.0})";
            Brio.Log.Info($"[FlatBG] Auto-match: {MatchStatus}");
        }
        catch(Exception ex)
        {
            s.SkyCover = originalCover;
            s.SkySmoothness = originalSmooth;
            MatchStatus = "Couldn't match (see log).";
            Brio.Log.Warning(ex, "[FlatBG] Auto-match failed.");
        }
        finally
        {
            IsMatching = false;
        }
    }

    /// <summary>
    /// Takes a small picture of the screen (without Brio's windows) and returns how
    /// different the two most common background colors are (0 = the same).
    /// Characters are a minority of the picture, so they don't count.
    /// </summary>
    private async Task<float> MeasureMismatch(uint viewportId)
    {
        using var screen = await _textureProvider.CreateFromImGuiViewportAsync(new ImGuiViewportTextureArgs
        {
            ViewportId = viewportId,
            TakeBeforeImGuiRender = true,
        }, "Brio flat background match");

        const int W = 96, H = 54;
        var (spec, data) = await _textureReadback.GetRawImageAsync(screen, new TextureModificationArgs
        {
            Uv0 = Vector2.Zero,
            Uv1 = Vector2.One,
            NewWidth = W,
            NewHeight = H,
            MakeOpaque = true,
            DxgiFormat = 87, // B8G8R8A8_UNORM
        }, leaveWrapOpen: true);

        int pitch = spec.Pitch > 0 ? spec.Pitch : spec.Width * 4;

        // Group pixels into coarse color bins (5 bits per channel).
        var bins = new Dictionary<int, (int Count, long B, long G, long R)>();
        int total = 0;
        for(int y = 0; y < spec.Height; y++)
        {
            for(int x = 0; x < spec.Width; x++)
            {
                int i = y * pitch + x * 4;
                int b = data[i], g = data[i + 1], r = data[i + 2];
                int key = (r >> 3) << 10 | (g >> 3) << 5 | (b >> 3);
                bins.TryGetValue(key, out var bin);
                bins[key] = (bin.Count + 1, bin.B + b, bin.G + g, bin.R + r);
                total++;
            }
        }

        // Merge neighbouring bins into color groups, biggest first.
        var groups = new List<(int Count, Vector3 Color)>();
        foreach(var (_, bin) in bins)
        {
            var color = new Vector3(bin.R, bin.G, bin.B) / bin.Count;
            int match = groups.FindIndex(gp => Vector3.Distance(gp.Color, color) < 6f);
            if(match >= 0)
            {
                var gp = groups[match];
                int count = gp.Count + bin.Count;
                groups[match] = (count, (gp.Color * gp.Count + color * bin.Count) / count);
            }
            else
            {
                groups.Add((bin.Count, color));
            }
        }

        groups.Sort((a, b) => b.Count.CompareTo(a.Count));

        // Only one big background color: matching.
        if(groups.Count < 2 || groups[1].Count < total * 0.08f)
            return 0f;

        return Vector3.Distance(groups[0].Color, groups[1].Color);
    }

    // ---------- The void ----------

    /// <summary>Where your GPose actors stand (yours and Brio's).</summary>
    public unsafe List<Vector3> MyActorPositions()
    {
        var positions = new List<Vector3>();
        try
        {
            foreach(var actor in _entityManager.TryGetAllActors())
            {
                var go = actor.GameObject;
                if(go is null || !go.IsValid())
                    continue;
                // Brio moves actors by their model, so use the model's position when there is one.
                var native = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)go.Address;
                if(native != null && native->DrawObject != null)
                    positions.Add(native->DrawObject->Object.Position);
                else
                    positions.Add(go.Position);
            }
        }
        catch
        {
        }
        return positions;
    }

    /// <summary>
    /// A world-space box around each of your actors, from its skeleton (every bone,
    /// including hair, tail and weapon bones), with room around it for strands and
    /// clothes that reach past the bones. Falls back to a fixed box when there's no skeleton.
    /// </summary>
    private List<(Vector3 Min, Vector3 Max)> _boundsCache = [];
    private int _boundsFrame;

    /// <summary>
    /// The box around each of your actors (from their bones). Going through every bone is
    /// costly, so it's done every 3rd frame and reused in between (the boxes already have
    /// room to spare); every frame during a screenshot.
    /// </summary>
    public List<(Vector3 Min, Vector3 Max)> MyActorBounds()
    {
        if(_boundsCache.Count > 0 && !FlatBackgroundRenderer.IsCapturing && ++_boundsFrame < 3)
            return _boundsCache;
        _boundsFrame = 0;
        _boundsCache = ComputeActorBounds();
        return _boundsCache;
    }

    private float _floorHeight = float.NaN;

    /// <summary>The ground your characters stand on: the middle of the group, and how far they spread around it.</summary>
    public bool FloorSpot(out Vector3 middle, out float spread)
    {
        middle = default;
        spread = 0f;
        var bounds = _boundsCache;
        if(bounds.Count == 0 || !float.IsFinite(_floorHeight))
            return false;
        var min = bounds[0].Min;
        var max = bounds[0].Max;
        foreach(var (a, b) in bounds)
        {
            min = Vector3.Min(min, a);
            max = Vector3.Max(max, b);
        }
        middle = ((min + max) * 0.5f) with { Y = Settings.StudioEnabled && Settings.StudioPlaced ? Settings.StudioSpot.Y : _floorHeight };
        spread = MathF.Max(max.X - min.X, max.Z - min.Z) * 0.5f;
        return true;
    }

    private unsafe List<(Vector3 Min, Vector3 Max)> ComputeActorBounds()
    {
        float lowest = float.MaxValue;
        var boxes = new List<(Vector3, Vector3)>();
        try
        {
            foreach(var actor in _entityManager.TryGetAllActors())
            {
                var go = actor.GameObject;
                if(go is null || !go.IsValid())
                    continue;

                var min = new Vector3(float.MaxValue);
                var max = new Vector3(float.MinValue);
                int bones = 0;

                if(actor.TryGetCapability<global::Brio.Capabilities.Posing.PosingCapability>(out var posing))
                {
                    foreach(var (skeleton, _) in posing.SkeletonPosing.Skeletons)
                    {
                        if(skeleton is null || !skeleton.IsValid || skeleton.CharacterBase == null || skeleton.GameSkeleton == null)
                            continue;
                        var charaBase = skeleton.CharacterBase;
                        // The lowest one you can see is on the floor; anyone higher up is floating.
                        if(ReferenceEquals(skeleton, posing.SkeletonPosing.CharacterSkeleton) && charaBase->CharacterBase.DrawObject.IsVisible)
                            lowest = MathF.Min(lowest, charaBase->CharacterBase.DrawObject.Object.Position.Y);
                        var model = global::Brio.Core.NumericsExtensions.ToMatrix(new global::Brio.Core.Transform
                        {
                            Position = (Vector3)charaBase->CharacterBase.DrawObject.Object.Position,
                            Rotation = (Quaternion)charaBase->CharacterBase.DrawObject.Object.Rotation,
                            Scale = (Vector3)charaBase->CharacterBase.DrawObject.Object.Scale * charaBase->ScaleFactor,
                        });

                        // Where every bone is was read from the game this frame already.
                        foreach(var bone in skeleton.Bones)
                        {
                            var w = Vector3.Transform(bone.LastTransform.Position, model);
                            if(!float.IsFinite(w.X) || !float.IsFinite(w.Y) || !float.IsFinite(w.Z))
                                continue;
                            min = Vector3.Min(min, w);
                            max = Vector3.Max(max, w);
                            bones++;
                        }
                    }
                }

                if(bones < 2 || Vector3.DistanceSquared(min, max) < 0.01f) // (brand new: not read yet)
                {
                    var native = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)go.Address;
                    Vector3 feet = native != null && native->DrawObject != null ? (Vector3)native->DrawObject->Object.Position : go.Position;
                    boxes.Add((feet + new Vector3(-1.5f, -0.3f, -1.5f), feet + new Vector3(1.5f, 2.8f, 1.5f)));
                    continue;
                }

                // Hair strands, skirts and sleeves reach past the bones: add a margin that
                // grows with the actor's size.
                var size = max - min;
                float pad = MathF.Max(0.15f, MathF.Max(size.X, MathF.Max(size.Y, size.Z)) * 0.12f);
                boxes.Add((min - new Vector3(pad), max + new Vector3(pad)));
            }
        }
        catch
        {
        }
        _floorHeight = lowest < float.MaxValue ? lowest : float.NaN;
        return boxes;
    }

    private List<Vector3> CharacterPositions()
    {
        var positions = new List<Vector3>();
        foreach(var actor in _entityManager.TryGetAllActors())
        {
            var go = actor.GameObject;
            if(go is not null && go.IsValid())
                positions.Add(go.Position);
        }
        return positions;
    }

    /// <summary>
    /// Walks the whole scene (not just the top level: towns and distant hills are often
    /// grouped inside other objects) and calls <paramref name="visit"/> for every object,
    /// skipping characters and everything attached to them.
    /// </summary>
    // Reused for every walk (no new big sets every time: less .NET memory cleanup pauses).
    private static readonly Stack<nint> s_walkStack = new();
    private static readonly HashSet<nint> s_walkSeen = [];
    private readonly HashSet<nint> _brioAddresses = [];

    private static unsafe void WalkScene(SceneObject* root, Action<nint, ObjectType> visit)
    {
        var stack = s_walkStack; stack.Clear();
        var seen = s_walkSeen; seen.Clear();
        stack.Push((nint)root);
        int guard = 0;

        while(stack.Count > 0 && guard++ < 500000)
        {
            var parent = (SceneObject*)stack.Pop();
            var first = parent->ChildObject;
            var obj = first;

            for(int i = 0; obj != null && i < 200000; i++)
            {
                if(!seen.Add((nint)obj))
                    break;

                var type = obj->GetObjectType();

                // Characters (and their weapons, hair, VFX...) are never touched.
                if(type != ObjectType.CharacterBase)
                {
                    visit((nint)obj, type);

                    if(obj->ChildObject != null)
                        stack.Push((nint)obj);
                }

                obj = obj->NextSiblingObject;
                if(obj == first)
                    break;
            }
        }
    }

    // Everything that's part of the world itself. Anything that isn't a character, an effect,
    // a light, or the environment/world containers counts (some town pieces use other types).
    private static readonly Dictionary<ObjectType, bool> s_isScenery = [];
    private static bool IsScenery(ObjectType type)
    {
        if(s_isScenery.TryGetValue(type, out var known))
            return known;
        var name = type.ToString();
        bool scenery = type is not (ObjectType.CharacterBase or ObjectType.VfxObject)
            && !name.Contains("Light", StringComparison.OrdinalIgnoreCase)
            && !name.StartsWith("Env", StringComparison.OrdinalIgnoreCase)
            && !name.Equals("World", StringComparison.OrdinalIgnoreCase)
            && !name.Equals("Object", StringComparison.OrdinalIgnoreCase)
            && !name.Contains("Camera", StringComparison.OrdinalIgnoreCase);
        s_isScenery[type] = scenery;
        return scenery;
    }

    private int _worldWalkFrame;

    private unsafe void UpdateWorldVisibility()
    {
        var world = SceneWorld.Instance();
        if(world == null)
            return;

        var keepRadius = MathF.Max(0f, Settings.KeepRadius);
        var hideEffects = Settings.HideWeather;
        var characters = keepRadius > 0 ? CharacterPositions() : null;

        // Brio's own props stay (by address, and anything sitting right on one, for furniture parts).
        var brioProps = _worldObjectService.GetSpawnedObjectSpots();
        var brioAddresses = _brioAddresses; brioAddresses.Clear();
        foreach(var (address, _) in brioProps)
            brioAddresses.Add(address);
        _worldObjectService.AddGroupPieces(brioAddresses);

        WalkScene((SceneObject*)world, (address, type) =>
        {
            bool isEffect = type == ObjectType.VfxObject;
            if(!IsScenery(type) && !(isEffect && hideEffects))
                return;

            var obj = (SceneObject*)address;
            var drawObject = (DrawObject*)address;

            bool keep = brioAddresses.Contains(address);

            if(!keep && type != ObjectType.Terrain)
            {
                var position = obj->Position;

                foreach(var (_, propPosition) in brioProps)
                {
                    if(Vector3.DistanceSquared(position, propPosition) < 0.25f)
                    {
                        keep = true;
                        break;
                    }
                }

                if(!keep && characters is not null)
                {
                    foreach(var c in characters)
                    {
                        if(Vector3.Distance(position, c) <= keepRadius)
                        {
                            keep = true;
                            break;
                        }
                    }
                }
            }

            // The ground is one big piece; keep it only if you asked to keep things nearby.
            if(type == ObjectType.Terrain && !brioAddresses.Contains(address))
                keep = keepRadius > 0;

            if(keep)
            {
                if(_hidden.Remove(address))
                    drawObject->IsVisible = true;
            }
            else if(drawObject->IsVisible)
            {
                drawObject->IsVisible = false;
                _hidden.Add(address);
            }
        });
    }

    /// <summary>Shows every world piece we hid (that still exists).</summary>
    public unsafe void RestoreWorld()
    {
        if(_hidden.Count == 0)
            return;

        var world = SceneWorld.Instance();
        if(world != null)
        {
            WalkScene((SceneObject*)world, (address, _) =>
            {
                if(_hidden.Contains(address))
                    ((DrawObject*)address)->IsVisible = true;
            });
        }

        _hidden.Clear();
    }

    // If the value is still what we wrote last frame (Brio's lighting override keeps it),
    // scale the original again instead of scaling our own result.
    private static Vector3 Scale(Vector3 current, ref Vector3 lastBase, ref Vector3 lastWritten, float k)
    {
        var baseValue = current == lastWritten ? lastBase : current;
        lastBase = baseValue;
        lastWritten = baseValue * k;
        return lastWritten;
    }

    private void OnGPoseStateChange(bool newState)
    {
        if(!newState)
        {
            RestoreWorld();
            Settings.Enabled = false;
        }
        else
        {
            // Remember the game's own GPose settings as they start (their defaults), for Reset.
            _ = _framework.RunOnTick(() =>
            {
                try { global::Brio.Game.GPose.VanillaGPoseSettings.CaptureDefaults(); }
                catch(Exception ex) { Brio.Log.Warning(ex, "[GPose] Couldn't remember the default GPose settings."); }
            }, delayTicks: 10);
        }
    }

    public void Dispose()
    {
        try { RestoreWorld(); } catch { }
        _framework.Update -= OnFrameworkUpdate;
        _gPoseService.OnGPoseStateChange -= OnGPoseStateChange;
        if(Instance == this)
            Instance = null;
    }
}

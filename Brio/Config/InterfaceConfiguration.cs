using System;
using System.IO;
namespace Brio.Config;

public class InterfaceConfiguration
{
    public OpenBrioBehavior OpenBrioBehavior { get; set; } = OpenBrioBehavior.OnGPoseEnter;
    public bool ShowInGPose { get; set; } = true;
    public bool ShowInCutscene { get; set; } = false;
    public bool ShowWhenUIHidden { get; set; } = false;

    // BillyBrio: hide the game's own windows in GPose (only BillyBrio's stay on screen)
    public bool HideGameWindowsInGPose { get; set; } = false;
    // BillyBrio: post frame (Aethergram etc.)
    public int FrameShape { get; set; } = 0;
    public int FrameLastShape { get; set; } = 2;
    public float FrameSize { get; set; } = 0.92f;
    public float FrameOffsetX { get; set; } = 0f;
    public float FrameOffsetY { get; set; } = 0f;
    public float FrameDim { get; set; } = 0.55f;
    public bool FrameDimOn { get; set; } = true;
    public bool FrameGrid { get; set; } = true;
    public bool FrameLevelLine { get; set; }
    public int FrameGuide { get; set; } = 0; // 0 = thirds, 1 = golden ratio, 2 = diagonals
    public bool FrameZoom { get; set; } = false;
    public bool FrameCropShots { get; set; } = true;
    public bool FramePreviewerOnAtShot { get; set; } = false;
    public bool HoverNames { get; set; } = false; // BillyBrio: in GPose, hovering a player shows their name
    public bool YoinkFreezes { get; set; } = true;       // yoinked people stay frozen at the moment you clicked
    public bool YoinkHidesOriginal { get; set; } = true; // the real person is hidden while their yoinked self is here
    public bool YoinkNpcs { get; set; } = false;         // NPCs in the yoink list too
    public float YoinkRange { get; set; } = 10f;         // "everyone within ..."
    public bool ScrollChangesCameraSpeed { get; set; } = true; // free cam: mouse wheel = movement speed
    public float ScrollCameraSpeedStep { get; set; } = 15f;     // percent per wheel notch
    public bool SteadyCameraSpeed { get; set; } = false;        // free cam moves by time (same speed at any FPS) instead of a step per frame
    public string TransparentPngFolder { get; set; } = string.Empty;
    public bool ShrinkBigTransparentPngs { get; set; } = true; // > 4K wide: save at half size (supersampled)
    public bool ConfirmScreenshots { get; set; } = true;          // click (or press the hotkey) twice to take a screenshot
    public int ScreenshotMode { get; set; } = 1;                 // 0 = transparent background, 1 = normal screenshot
    public bool SupersampleTransparentPngs { get; set; } = true;
    public bool StartGPoseIdle { get; set; } = true; // GPose starts with your character in its idle stance, not mid-emote
    public bool TransparentAutoCrop { get; set; } = true; // trim the empty space around the character in transparent PNGs
    public bool TransparentMatchHair { get; set; } = true; // center the backdrop colors on the brightness of your hair/edges
    public bool TransparentAllColors { get; set; } = true; // always all 12 colors (least speckle); off = stop early when clean // render at 2x the PNG size, then shrink
    public int TransparentPngResolution { get; set; } = 3;     // 0 = screen size, 1 = 1080p, 2 = 1440p, 3 = 4K (needs Custom Resolution) // empty = Pictures\BillyBrio
    public bool KeepChatWhenHidingGameWindows { get; set; } = false;
    public bool PosingQualityEnabled { get; set; } = false;  // lower 3D resolution while posing (off = full quality always)
    public bool FullResolutionInGPose { get; set; } = false; // 100% 3D resolution and no dynamic resolution while in GPose (keeps ReShade's depth lined up)
    public int PosingRenderScale { get; set; } = 70;         // 3D resolution while posing in GPose (percent)
    public int PosingQualitySavedScale { get; set; } = 0;    // your own 3D resolution while BillyBrio has it lowered (0 = not changed)
    public int PosingQualitySavedDynamic { get; set; } = -1; // your own dynamic resolution while BillyBrio has it off (-1 = not changed)
    public bool CleanUpAfterGPose { get; set; } = true; // tidy leftovers and free memory after GPose / destroying actors
    public bool SpawnInFrontOfCamera { get; set; } = true; // new actors and copies appear in front of the camera, facing it
    public bool SaveNearbyPlayerMcdfs { get; set; } = true; // Nearby Player / Yoink: keep an MCDF so scenes can bring them back
    /// <summary>
    /// Folder for all BillyBrio-saved MCDFs (Nearby Player, Yoink, and right-click Save MCDF).
    /// Empty = Documents/BillyBrio/Saved MCDFs.
    /// </summary>
    public string McdfSaveFolder { get; set; } = string.Empty;

    // BillyBrio: face sliders saved from a character's current expression ("Save face as slider")
    public System.Collections.Generic.List<SavedFaceSlider> SavedFaceSliders { get; set; } = [];
    // They have a file of their own (Data/Faces.json). A full expression library is over a megabyte, and that was
    // written again with every setting you changed. Still read from here, for settings from before 1.0.99.
    public bool ShouldSerializeSavedFaceSliders() => !ConfigurationService.FacesHaveOwnFile;

    /// <summary>Default: Documents/BillyBrio/Saved MCDFs. Uses <see cref="McdfSaveFolder"/> when set.</summary>
    public static string ResolveMcdfSaveFolder()
    {
        var configured = ConfigurationService.Instance?.Configuration.Interface.McdfSaveFolder;
        if(!string.IsNullOrWhiteSpace(configured))
        {
            try
            {
                // Half a path ("My MCDFs") would end up somewhere in the game's own folder.
                if(Path.IsPathFullyQualified(configured.Trim()))
                    return Path.GetFullPath(configured.Trim());
            }
            catch
            {
                // fall through to default
            }
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "BillyBrio", "Saved MCDFs");
    }

    // Emote picker: starred and recently played emotes (by name), and "play on every selected actor".
    public System.Collections.Generic.List<string> FavoriteEmotes { get; set; } = [];
    public System.Collections.Generic.List<string> RecentEmotes { get; set; } = [];
    public bool EmoteOnAllSelected { get; set; } = false;

    // BillyDrop: saved backdrop colors ("#RRGGBB").
    public System.Collections.Generic.List<string> BillyDropSwatches { get; set; } = [];
    public System.Collections.Generic.List<BillyShotPreset> ShotPresets { get; set; } = [];

    // Still camera: draw fewer frames while nothing moves (full speed the moment you touch anything).
    public bool IdleFrameCap { get; set; } = true;
    public int IdleFrameCapFps { get; set; } = 30;

    // BillyBrio: hide people and things out in the world while in GPose
    public bool HideOverworldInGPose { get; set; } = false;
    public bool HidePlayers { get; set; } = true;
    public bool HideNpcs { get; set; } = true;
    public bool HideMonsters { get; set; } = true;
    public bool HideCompanions { get; set; } = true;   // minions, mounts, fashion accessories
    public bool HideObjects { get; set; } = true;      // aetherytes, gathering points, other clickable objects
    public System.Collections.Generic.HashSet<string> ClosedFaceSections { get; set; } = []; // BillyBrio: folded-away expression slider sections
    public System.Collections.Generic.Dictionary<string, string> PaintPicks { get; set; } = []; // BillyBrio Paint: character name -> texture file name you picked
    public BackgroundBloomSettings BackgroundBloom { get; set; } = new(); // BillyBrio: bloom on the background only
    public global::Brio.Game.World.ParticleSettings Particles { get; set; } = new(); // BillyBrio: snow, petals, sparkles...
    public ClipSettings Clips { get; set; } = new(); // BillyBrio: videos and GIFs
    public System.Collections.Generic.List<string> PinnedTools { get; set; } = []; // BillyBrio: buttons on the main window
    public int ScreenshotNames { get; set; } = 0; // in the file name: 0 = nothing extra, 1 = the character, 2 = the scene
    public System.Collections.Generic.List<string> RecentColors { get; set; } = []; // the last ones you picked, in any color picker
    public int ScreenshotTimer { get; set; } = 0; // seconds to wait before a screenshot
    public bool ShutterSound { get; set; } = true; // a soft click when a screenshot or clip is saved
    public bool ParticleLayers { get; set; } = true; // screenshots save the particles as separate transparent PNGs
    public System.Collections.Generic.List<global::Brio.Game.World.SavedParticleLook> SavedParticleLooks { get; set; } = [];
    public bool HideAllOtherEffects { get; set; } = false; // every effect not clearly your actors' is hidden (world effects too)
    public bool VanillaBlurStartsOff { get; set; } = true; // the game's own depth of field is off when GPose opens
    public bool MuteHiddenPeople { get; set; } = true;  // nobody outside your scene makes a sound in GPose
    public int MutedOtherSoundSaved { get; set; } = -1; // the Other PCs volume to put back (-1 = nothing muted)
    public bool HideStrayModels { get; set; } = true;  // weapons/props left floating with no owner
    public bool CensorActorNames { get; set; } = true;

    // Transform Movement Speed
    public float DefaultTransformMovementSpeed { get; set; } = 0.01f;

    // Bone Transform Movement Speed
    public float DefaultBoneTransformMovementSpeed { get; set; } = 0.01f;

    // Free Camera Movement Speed
    public float DefaultFreeCameraMovementSpeed { get; set; } = 0.03f;

    // Free Camera Mouse Sensitivity
    public float DefaultFreeCameraMouseSensitivity { get; set; } = 0.1f;

    // The default camera starts as a free camera when you enter GPose or clear the scene.
    public bool DefaultCameraStartsAsFreeCamera { get; set; } = true;

    // Save the game's own GPose settings (sliders, light colors...) with scenes.
    public bool SaveVanillaGPoseSettings { get; set; } = true;
}

/// <summary>A face slider saved from a character's expression: how far each face bone was from the neutral face.</summary>
public class SavedFaceSlider
{
    public string Name { get; set; } = string.Empty;
    public ushort RaceSexId { get; set; }
    public bool FromLibrary { get; set; }  // made by "Build expression library" from the game's own expressions
    // bone name -> 10 numbers: move X,Y,Z, turn X,Y,Z,W, scale X,Y,Z (all relative to the neutral face)
    public System.Collections.Generic.Dictionary<string, float[]> Bones { get; set; } = [];
}

/// <summary>BillyBrio: bloom on the background only (characters are left out).</summary>
public class BackgroundBloomSettings
{
    public bool Enabled { get; set; }
    public int Style { get; set; }                       // 0 = HQ Bloom (prod80), 1 = Hyperblur
    public float Spill { get; set; } = 0.1f;             // how much of it lands on characters
    public float SoftEdge { get; set; } = 2f;            // pixels

    // HQ Bloom (the original shader's defaults)
    public float Amount { get; set; } = 0.5f;
    public float Threshold { get; set; } = 0.333f;
    public float GreyValue { get; set; } = 0.333f;
    public float Exposure { get; set; }
    public float Width { get; set; } = 30f;
    public float Saturation { get; set; }

    // Hyperblur
    public float HyperBlend { get; set; } = 0.256f;
    public float HyperWhitepoint { get; set; } = 2f;
    public float HyperSize { get; set; } = 1f;

    // Light streaks, on top of either style
    public bool Streaks { get; set; }
    public float StreakStrength { get; set; } = 0.6f;
    public float StreakLength { get; set; } = 0.45f;     // of the picture's height, both sides together
    public float StreakAngle { get; set; } = 62f;        // degrees, 0 = sideways, 90 = straight up
    public int StreakLines { get; set; } = 1;            // 1 = one line, 2 = a cross, 3 and 4 = stars
    public float StreakFan { get; set; } = 4f;           // degrees
    public float StreakLimit { get; set; } = 0.72f;      // how bright a light has to be
}

/// <summary>BillyBrio: a saved look for a set of pictures (BillyDrop setup, plus camera zoom and tilt).</summary>
public class BillyShotPreset
{
    public string Name { get; set; } = "";
    public string BillyDrop { get; set; } = "";   // the BillyDrop settings (JSON)
    public bool HasCamera { get; set; }
    public float FoV { get; set; }
    public float Tilt { get; set; }
}

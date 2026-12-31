using MessagePack;
using System;

namespace Brio.Services.Models;

[Serializable]
[MessagePackObject(keyAsPropertyName: true)]
public class SceneManifestDTO
{
    public int Version { get; set; } = 1;

    public string? Author { get; set; }
    public string? Description { get; set; }
    public string? Base64Image { get; set; }

    public SceneMetaDataDTO? MetaData { get; set; }
}

[Serializable]
[MessagePackObject(keyAsPropertyName: true)]
public class SceneMetaDataDTO
{
    public System.Numerics.Vector3? SavedAround { get; set; } // where you stood when it was saved

    public uint Map { get; set; }
    public ushort Territory { get; set; }
    public string? World { get; set; }

    // Default (game) camera state when saved; null in older scene files.
    public bool? DefaultCameraLocked { get; set; }
    public bool? DefaultCameraHardLocked { get; set; }
    public int? DefaultCameraColorTag { get; set; }
    public bool? DefaultCameraWasActive { get; set; }
    public bool? DefaultCameraIsFaceCamera { get; set; } // no longer used, kept so older saves still read
    public bool? DefaultCameraIsPreviewCamera { get; set; }

    // Full state of the default camera (FoV, pivot, zoom, free cam position...).
    // Brio never saved the default camera before; null in older scene files.
    public global::Brio.Game.Camera.VirtualCamera? DefaultCameraState { get; set; }

    // Freeze Physics on/off when saved; null in older scene files.
    public bool? PhysicsFrozen { get; set; }

    // One-click flat color background; null in older scene files.
    public global::Brio.Game.World.FlatBackgroundSettings? FlatBackground { get; set; }
    public global::Brio.Game.World.ParticleSettings? Particles { get; set; }
    public global::Brio.Game.World.DecorSettings? Decor { get; set; } // window shadows, webs and strings

    // The game's own GPose settings (sliders, light colors...); null in older scene files.
    public global::Brio.Game.GPose.VanillaGPoseSettingsDTO? VanillaGPose { get; set; }
}

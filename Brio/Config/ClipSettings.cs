using System;

namespace Brio.Config;

/// <summary>BillyBrio: how clips are recorded.</summary>
[Serializable]
public class ClipSettings
{
    public bool OnlyParticles { get; set; }
    public int Format { get; set; }          // whole picture: 0 MP4, 1 GIF
    public int ParticleFormat { get; set; }  // only particles: 0 see-through video, 1 PNGs, 2 MP4 on black
    public bool SplitLayers { get; set; }    // front and behind as two files
    public float Length { get; set; } = 4f;
    public int Fps { get; set; } = 30;
    public int ShortSide { get; set; } = 1080; // 0 = as big as the screen
    public bool Live { get; set; }           // characters keep moving, recorded as it happens
    public bool Loop { get; set; } = true;
    public int Clean { get; set; } = 1;      // 0 quick, 1 clean, 2 extra clean
}

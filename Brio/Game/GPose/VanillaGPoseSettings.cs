using FFXIVClientStructs.FFXIV.Client.Game.Event;
using MessagePack;
using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Brio.Game.GPose;

[Serializable]
[MessagePackObject(keyAsPropertyName: true)]
public class VanillaGPoseSettingsDTO
{
    // Game build these were saved on; values only go back on the same build,
    // because the layout can move when the game updates.
    public uint GameBuild { get; set; }
    public Dictionary<int, int> Values { get; set; } = [];
}

/// <summary>
/// The game's own GPose settings (the "CameraSetting" window), found with the
/// settings recorder. Only plain numbers (sliders, colors, light types) are saved:
/// dropdowns like filters make the game load files, so writing their number back
/// on its own isn't safe.
/// Offsets are from EventFramework (the GPose controller lives inside it).
/// </summary>
public static unsafe class VanillaGPoseSettings
{
    // Each pair = the setting and the game's second copy of it (current/target).
    private static readonly int[] Offsets =
    [
        0x0314,                         // depth of field mode (manual focus etc.)
        0x0320, 0x0324, 0x0328,         // depth of field focus point
        0x0330, 0x033C,                 // slider (depth of field amount)
        0x0344,                         // slider
        0x034C, 0x0354, 0x0358, 0x035C, 0x0360, // slider group
        0x0368, 0x0370, 0x0374, 0x0378, 0x037C, // ...and its second copy
        0x04A8, 0x04AC, 0x04B0, 0x04B4, // light 1: red, green, blue, type
        0x04B8, 0x04BC, 0x04C0, 0x04C4, // light 2
        0x04C8, 0x04CC, 0x04D0, 0x04D4, // light 3
        0x3E70, 0x3E74,                 // slider
    ];

    private static uint? _build;

    /// <summary>Timestamp from the game exe, unique for each game build.</summary>
    public static uint GameBuild
    {
        get
        {
            if(_build is uint b)
                return b;

            try
            {
                var module = Process.GetCurrentProcess().MainModule;
                if(module is null)
                    return 0;
                var baseAddress = module.BaseAddress;
                int peOffset = *(int*)(baseAddress + 0x3C);
                _build = *(uint*)(baseAddress + peOffset + 8); // IMAGE_FILE_HEADER.TimeDateStamp
            }
            catch
            {
                _build = 0;
            }

            return _build ?? 0;
        }
    }

    // What the settings were when GPose started (the game's defaults), for Reset.
    private static VanillaGPoseSettingsDTO? _defaults;

    public static bool HasDefaults => _defaults is not null;

    /// <summary>Called just after entering GPose, before you change anything.</summary>
    public static void CaptureDefaults()
    {
        _defaults = Capture();
        if(_defaults is not null)
            Brio.Log.Debug("[GPose] Remembered the default vanilla GPose settings.");
    }

    /// <summary>Puts the game's GPose settings back to how they were when GPose started.</summary>
    public static void ResetToDefaults()
    {
        if(_defaults is null)
        {
            Brio.Log.Info("[GPose] No default GPose settings remembered yet (re-enter GPose).");
            return;
        }

        Restore(_defaults);
        Brio.Log.Info("[GPose] Reset the vanilla GPose settings to their defaults.");
    }

    public static VanillaGPoseSettingsDTO? Capture()
    {
        var ef = EventFramework.Instance();
        if(ef == null)
            return null;

        var dto = new VanillaGPoseSettingsDTO { GameBuild = GameBuild };
        foreach(var offset in Offsets)
            dto.Values[offset] = *(int*)((byte*)ef + offset);

        return dto;
    }

    public static void Restore(VanillaGPoseSettingsDTO? dto)
    {
        if(dto is null || dto.Values.Count == 0)
            return;

        if(dto.GameBuild != GameBuild)
        {
            Brio.Log.Info("[GPose] Vanilla GPose settings were saved on a different game version; not restoring them.");
            return;
        }

        var ef = EventFramework.Instance();
        if(ef == null)
            return;

        int restored = 0;
        foreach(var (offset, value) in dto.Values)
        {
            if(Array.IndexOf(Offsets, offset) < 0)
                continue; // only ever write the known settings

            *(int*)((byte*)ef + offset) = value;
            restored++;
        }

        Brio.Log.Info($"[GPose] Restored {restored} vanilla GPose settings.");
    }
}

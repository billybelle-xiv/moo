using Brio.Entities.Camera;
using Brio.Entities.World;
using Brio.Game.World;
using Brio.Services.Models;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using MessagePack;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;

namespace Brio.Services;

public enum PresetType : int
{
    Light = 1,
    Camera = 2,
}

[MessagePackObject]
public class BrioPresets
{
    [Key(0)] public List<Preset> Presets { get; set; } = [];
}

[MessagePackObject]
public record class Preset
{
    [Key(0)] public int Version { get; set; } = 1;

    [Key(1)] public required string Name { get; set; }
    [Key(2)] public string? Description { get; set; }

    [Key(3)] public required string Path { get; set; }
    [Key(4)] public required PresetType Type { get; set; }
    [Key(5)] public int EntryCount { get; set; }

    [Key(6)] public DateTime? Created { get; set; }

    [Key(7)] public bool SupportsRelativePositions { get; set; }
}

public class PresetSystem
{
    private const int FormatVersion = 1;
    private static readonly byte[] Magic = "BRIOPST"u8.ToArray();

    private readonly string _presetRoot;
    private readonly LightingService _lightingService;
    private readonly IObjectTable _objectTable;

    private readonly Dictionary<PresetType, BrioPresets> _presets = [];

    public PresetSystem(IDalamudPluginInterface pluginInterface, LightingService lightingService, IObjectTable objectTable)
    {
        _presetRoot = Path.Combine(pluginInterface.GetPluginConfigDirectory(), "Data", "Presets");
        _lightingService = lightingService;
        _objectTable = objectTable;

        foreach(PresetType type in Enum.GetValues<PresetType>())
        {
            Directory.CreateDirectory(PresetSaveFolder(type));

            LoadPresetData(type);
        }
    }

    private string PresetSaveFolder(PresetType type)
        => Path.Combine(_presetRoot, type.ToString());
    private string BrioDataPath(PresetType type)
        => Path.Combine(PresetSaveFolder(type), "brio.data");

    public IReadOnlyList<Preset> GetPresets(PresetType type)
        => _presets[type].Presets;

    //

    public bool SaveLightPreset(string name, string? description, IReadOnlyList<LightEntity> entities)
    {
        global::Brio.Core.BeforeView.EndAll(); // a "before" that's only being looked at isn't what you want to keep
        var anchor = _objectTable.LocalPlayer?.Position;
        var dtos = entities
            .Select(entity => LightDTO.ToDTO(entity, _lightingService, anchor ?? Vector3.Zero))
            .Where(dto => dto is not null)
            .Cast<LightDTO>()
            .ToList();

        if(dtos.Count != entities.Count)
        {
            Brio.NotifyError("A selected light is unavailable. The preset was not saved.");
            return false;
        }
        return SavePreset(PresetType.Light, name, description, dtos, anchor.HasValue);
    }
    public bool SaveCameraPreset(string name, string? description, IReadOnlyList<CameraEntity> entities)
    {
        global::Brio.Core.BeforeView.EndAll();
        var anchor = _objectTable.LocalPlayer?.Position;
        var dtos = entities
            .Select(entity => new CameraDTO
            {
                CameraType = entity.CameraType,
                Camera = entity.VirtualCamera,
                Name = entity.RawName,
                ColorTag = entity.ColorTag,
                RelativePosition = entity.VirtualCamera.Position - (anchor ?? Vector3.Zero)
            })
            .ToList();

        return SavePreset(PresetType.Camera, name, description, dtos, anchor.HasValue);
    }

    public List<LightDTO> LoadLightPreset(Preset preset, bool useRelativePositions = true)
    {
        var dtos = LoadPreset<LightDTO>(preset);
        var anchor = GetRelatievPosition(preset, useRelativePositions);

        if(anchor.HasValue)
        {
            foreach(var dto in dtos)
            {
                var transform = dto.Transform;
                transform.Position = anchor.Value + dto.RelativePosition;
                dto.Transform = transform;
            }
        }

        return dtos;
    }
    public List<CameraDTO> LoadCameraPreset(Preset preset, bool useRelativePositions = true)
    {
        var dtos = LoadPreset<CameraDTO>(preset);
        var anchor = GetRelatievPosition(preset, useRelativePositions);

        if(anchor.HasValue)
        {
            foreach(var dto in dtos)
            {
                if(dto.Camera is null)
                    continue;

                var translatedPosition = anchor.Value + dto.RelativePosition;
                var translation = translatedPosition - dto.Camera.Position;

                dto.Camera.Position = translatedPosition;
                dto.Camera.SpawnPosition += translation;
                foreach(var point in dto.Camera.Dolly?.Points ?? []) // the views you saved for "My own points"
                    point.Position += translation;
            }
        }

        return dtos;
    }

    Vector3? GetRelatievPosition(Preset preset, bool useRelativePositions)
    {
        if(!useRelativePositions || !preset.SupportsRelativePositions)
            return null;

        return _objectTable.LocalPlayer?.Position;
    }

    //

    private bool SavePreset<T>(PresetType type, string name, string? description, List<T> dtos, bool supportsRelativePositions)
    {
        if(dtos.Count == 0) return false;
        var stem = global::Brio.Core.SafeFile.Name(name, "Preset");
        var path = Path.Combine(PresetSaveFolder(type), $"{stem}-{Guid.NewGuid():N}.brioprst");
        var preset = new Preset
        {
            Version = FormatVersion, Name = name, Path = path, Description = description,
            Type = type, EntryCount = dtos.Count, Created = DateTime.UtcNow,
            SupportsRelativePositions = supportsRelativePositions
        };
        try
        {
            global::Brio.Core.SafeFile.Write(path, Serialize(dtos));
            _presets[type].Presets.Add(preset);
            try { SavePresetData(type); }
            catch
            {
                _presets[type].Presets.Remove(preset);
                File.Delete(path);
                throw;
            }
            return true;
        }
        catch(Exception ex)
        {
            Brio.Log.Error(ex, $"Exception while saving new preset: {name}");
            Brio.NotifyError($"The preset \"{name}\" was NOT saved: {ex.Message}");
            return false;
        }
    }

    private List<T> LoadPreset<T>(Preset preset)
    {
        try
        {
            var entries = Deserialize<T>(File.ReadAllBytes(preset.Path));
            if(preset.EntryCount > 0 && entries.Count != preset.EntryCount)
                throw new InvalidDataException("Unexpected preset entry count.");
            return entries;
        }
        catch(Exception ex)
        {
            Brio.Log.Error(ex, $"Couldn't load the preset {preset.Name}.");
            Brio.NotifyError($"The preset \"{preset.Name}\" couldn't be loaded. Its file is gone or damaged.");
            return [];
        }
    }

    public bool DeletePreset(Preset preset)
    {
        var list = _presets[preset.Type].Presets;
        int index = list.IndexOf(preset);
        if(index < 0) return false;
        list.RemoveAt(index);
        // Older builds could give two presets the same path.
        bool shared = list.Any(p => string.Equals(p.Path, preset.Path, StringComparison.OrdinalIgnoreCase));
        var pending = preset.Path + ".deleting";
        bool moved = false;
        try
        {
            if(!shared && File.Exists(preset.Path))
            {
                File.Move(preset.Path, pending);
                moved = true;
            }
            SavePresetData(preset.Type);
        }
        catch(Exception ex)
        {
            list.Insert(index, preset);
            if(moved)
            {
                try { File.Move(pending, preset.Path); }
                catch(Exception restore) { Brio.Log.Error(restore, "Couldn't restore {path}", pending); }
            }
            Brio.Log.Error(ex, "Couldn't delete a preset.");
            Brio.NotifyError($"\"{preset.Name}\" couldn't be deleted: {ex.Message}");
            return false;
        }

        if(moved)
        {
            try { File.Delete(pending); }
            catch(Exception ex) { Brio.Log.Warning(ex, "Couldn't clean up {path}", pending); }
        }
        return true;
    }

    private void LoadPresetData(PresetType type)
    {
        var path = BrioDataPath(type);

        // A damaged list used to keep all of BillyBrio from starting. The one before it is kept as ".bak".
        foreach(var file in new[] { path, path + ".bak" })
        {
            try
            {
                if(File.Exists(file) && MessagePackSerializer.Deserialize<BrioPresets>(File.ReadAllBytes(file)) is { Presets: not null } read)
                {
                    // The plugin configuration can be moved to another machine.
                    // One damaged entry only costs that one: it used to take every other preset with it.
                    int bad = read.Presets.RemoveAll(item => item == null || string.IsNullOrWhiteSpace(item.Path) || item.Type != type
                        || !item.Path.EndsWith(".brioprst", StringComparison.OrdinalIgnoreCase));
                    if(bad > 0)
                        Brio.Log.Warning($"Left out {bad} damaged {type} preset(s).");
                    foreach(var item in read.Presets)
                    {
                        var filename = Path.GetFileName(item.Path);
                        item.Path = Path.Combine(PresetSaveFolder(type), filename);
                        if(!File.Exists(item.Path) && File.Exists(item.Path + ".deleting"))
                        {
                            try { File.Move(item.Path + ".deleting", item.Path); }
                            catch(Exception ex) { Brio.Log.Warning(ex, "Couldn't bring back a preset file."); }
                        }
                    }
                    _presets[type] = read;
                    return;
                }
            }
            catch(Exception ex)
            {
                Brio.Log.Warning(ex, $"Couldn't read the {type} preset list.");
            }
        }
        _presets[type] = new BrioPresets();
    }
    private void SavePresetData(PresetType type)
    {
        byte[] bytes = MessagePackSerializer.Serialize(_presets[type]);

        global::Brio.Core.SafeFile.Write(BrioDataPath(type), bytes, keepOld: true);
    }

    private static byte[] Serialize<T>(List<T> entries)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);

        var payload = MessagePackSerializer.Serialize(entries);

        writer.Write(Magic);
        writer.Write(FormatVersion);
        writer.Write(payload.Length);
        writer.Write(payload);

        writer.Flush();
        return stream.ToArray();
    }
    private static List<T> Deserialize<T>(byte[] data)
    {
        using var stream = new MemoryStream(data);
        using var reader = new BinaryReader(stream);

        if(!reader.ReadBytes(Magic.Length).AsSpan().SequenceEqual(Magic))
            throw new InvalidDataException("Not a preset file.");
        if(reader.ReadInt32() != FormatVersion) throw new InvalidDataException("Unsupported preset version.");
        var length = reader.ReadInt32();
        if(length <= 0 || length != stream.Length - stream.Position)
            throw new InvalidDataException("Invalid preset length.");
        var payload = reader.ReadBytes(length);

        var entries = MessagePackSerializer.Deserialize<List<T>>(payload);
        if(entries == null || entries.Count == 0 || entries.Any(item => item == null || item is CameraDTO { Camera: null }))
            throw new InvalidDataException("Missing preset data.");
        return entries;
    }
}

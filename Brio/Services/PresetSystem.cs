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

    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly LightingService _lightingService;
    private readonly IObjectTable _objectTable;

    private readonly Dictionary<PresetType, BrioPresets> _presets = [];

    public PresetSystem(IDalamudPluginInterface pluginInterface, LightingService lightingService, IObjectTable objectTable)
    {
        _pluginInterface = pluginInterface;
        _lightingService = lightingService;
        _objectTable = objectTable;

        foreach(PresetType type in Enum.GetValues<PresetType>())
        {
            Directory.CreateDirectory(PresetSaveFolder(type));

            LoadPresetData(type);
        }
    }

    private string PresetSaveFolder(PresetType type)
        => Path.Combine(_pluginInterface.GetPluginConfigDirectory(), "Data", "Presets", type.ToString());
    private string BrioDataPath(PresetType type)
        => Path.Combine(PresetSaveFolder(type), "brio.data");

    public IReadOnlyList<Preset> GetPresets(PresetType type)
        => _presets[type].Presets;

    //

    public void SaveLightPreset(string name, string? description, IReadOnlyList<LightEntity> entities)
    {
        global::Brio.Core.BeforeView.EndAll(); // a "before" that's only being looked at isn't what you want to keep
        var anchor = _objectTable.LocalPlayer?.Position;
        var dtos = entities
            .Select(entity => LightDTO.ToDTO(entity, _lightingService, anchor ?? Vector3.Zero))
            .Where(dto => dto is not null)
            .Cast<LightDTO>()
            .ToList();

        SavePreset(PresetType.Light, name, description, dtos, anchor.HasValue);
    }
    public void SaveCameraPreset(string name, string? description, IReadOnlyList<CameraEntity> entities)
    {
        global::Brio.Core.BeforeView.EndAll();
        var anchor = _objectTable.LocalPlayer?.Position;
        var dtos = entities
            .Select(entity => new CameraDTO
            {
                CameraType = entity.CameraType,
                Camera = entity.VirtualCamera,
                Name = entity.RawName,
                RelativePosition = entity.VirtualCamera.Position - (anchor ?? Vector3.Zero)
            })
            .ToList();

        SavePreset(PresetType.Camera, name, description, dtos, anchor.HasValue);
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

    private void SavePreset<T>(PresetType type, string name, string? description, List<T> dtos, bool supportsRelativePositions)
    {
        var path = Path.Combine(PresetSaveFolder(type), $"{(global::Brio.Core.SafeFile.Name(name, "Preset"))}-{DateTime.Now:yyyy-MM-dd-HH-mm-ss}.brioprst");

        try
        {
            Brio.Log.Verbose($"saving new preset: {path}");

            byte[] bytes = Serialize(dtos);
            global::Brio.Core.SafeFile.Write(path, bytes);

            _presets[type].Presets.Add(new Preset
            {
                Version = FormatVersion,
                Name = name,
                Path = path,
                Description = description,
                Type = type,
                EntryCount = dtos.Count,
                Created = DateTime.UtcNow,
                SupportsRelativePositions = supportsRelativePositions
            });

            SavePresetData(type);
        }
        catch(Exception ex)
        {
            Brio.Log.Error(ex, $"Exception while saving new preset: {name}");
            Brio.NotifyError($"The preset \"{name}\" was NOT saved: {ex.Message}");
        }
    }
    private List<T> LoadPreset<T>(Preset preset)
    {
        try
        {
            return Deserialize<T>(File.ReadAllBytes(preset.Path));
        }
        catch(Exception ex)
        {
            Brio.Log.Error(ex, $"Couldn't load the preset {preset.Name}.");
            Brio.NotifyError($"The preset \"{preset.Name}\" couldn't be loaded. Its file is gone or damaged.");
            return [];
        }
    }

    public void DeletePreset(Preset preset)
    {
        try
        {
            if(File.Exists(preset.Path))
                File.Delete(preset.Path);
        }
        catch(Exception ex)
        {
            Brio.Log.Error(ex, "Couldn't delete a preset.");
            Brio.NotifyError($"\"{preset.Name}\" couldn't be deleted: {ex.Message}");
            return;
        }

        _presets[preset.Type].Presets.Remove(preset);

        SavePresetData(preset.Type);
    }

    //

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
        _ = reader.ReadInt32();
        var length = reader.ReadInt32();
        var payload = reader.ReadBytes(length);

        return MessagePackSerializer.Deserialize<List<T>>(payload);
    }
}

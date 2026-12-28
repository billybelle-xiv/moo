using Dalamud.Plugin.Services;
using Lumina.Data;
using Lumina.Excel.Sheets;
using System;
using System.Collections.Generic;
using System.Linq;
using GameAction = Lumina.Excel.Sheets.Action;

namespace Brio.Resources.Extra;

/// <summary>
/// BillyBrio: the effects of skills, spells, buffs and boss markers, with the name of what they belong to. The effects themselves only have
/// short codes in the game's files, so this follows each skill to its animation and reads which effects that one plays.
/// </summary>
public sealed class EffectCatalog(IDataManager dataManager)
{
    public static readonly string[] Groups = ["Skills and spells", "Buffs", "Casting", "Markers"];
    public const int Skills = 0, Buffs = 1, Casting = 2, Markers = 3;

    /// <param name="Also">Other skills with the same effect, and the job. Only for searching and the tooltip.</param>
    public sealed record Effect(string Path, string Name, int Group, string Also);

    private sealed class Found(string path, string name, int group)
    {
        public readonly string Path = path, Name = name;
        public readonly int Group = group;
        public readonly List<string> Also = [];
    }

    /// <summary>Opens a few thousand small files: takes some seconds, so not for the game's own thread.</summary>
    public List<Effect> Read(Action<float> progress, System.Threading.CancellationToken stop)
    {
        var all = new Dictionary<string, Found>(StringComparer.OrdinalIgnoreCase);
        var order = new List<Found>();

        void Add(string path, string name, int group, string also = "")
        {
            path = path.ToLowerInvariant(); // the game only knows them like that
            if(!all.TryGetValue(path, out var had))
            {
                if(!dataManager.FileExists(path))
                    return;
                all[path] = had = new Found(path, name, group);
                order.Add(had);
            }
            else if(!had.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && had.Also.Count < 10 && !had.Also.Contains(name))
                had.Also.Add(name);
            if(also.Length > 0 && !had.Also.Contains(also))
                had.Also.Add(also);
        }

        var vfx = dataManager.GetExcelSheet<Lumina.Excel.Sheets.VFX>();
        string? Common(uint row) => row != 0 && vfx.GetRowOrDefault(row)?.Location.ToString() is { Length: > 0 } place ? $"vfx/common/eff/{place}.avfx" : null;

        // Your own skills first: when a monster uses the same effect, it's still called like yours.
        var actions = dataManager.GetExcelSheet<GameAction>().Where(a => !a.Name.IsEmpty).OrderBy(a => a.IsPlayerAction ? 0 : 1).ThenBy(a => a.RowId).ToList();
        var inside = new Dictionary<string, List<string>>(StringComparer.Ordinal); // animation -> its effects
        for(int i = 0; i < actions.Count; i++)
        {
            if(i % 64 == 0)
            {
                stop.ThrowIfCancellationRequested();
                progress(i / (float)actions.Count);
            }
            var action = actions[i];
            var name = action.Name.ToString();
            var job = action.IsPlayerAction ? action.ClassJob.ValueNullable?.Name.ToString() ?? "" : "";
            foreach(var key in new[] { action.AnimationEnd.ValueNullable?.Key.ToString(), action.ActionTimelineHit.ValueNullable?.Key.ToString() })
            {
                if(string.IsNullOrEmpty(key) || key.Contains('[') || key.StartsWith("normal_hit/", StringComparison.Ordinal))
                    continue;
                if(!inside.TryGetValue(key, out var effects))
                    inside[key] = effects = EffectsIn($"chara/action/{key}.tmb");
                foreach(var effect in effects)
                    Add(effect, name, Skills, job);
            }
        }

        foreach(var status in dataManager.GetExcelSheet<Status>())
        {
            var name = status.Name.ToString();
            if(name.Length == 0)
                continue;
            if(status.VFX.ValueNullable is { } loop)
                foreach(var one in loop.VFX)
                    if(Common(one.RowId) is { } path)
                        Add(path, name, Buffs);
            if(status.HitEffect.ValueNullable is { } hit && Common(hit.Location.RowId) is { } landing)
                Add(landing, name, Buffs);
        }

        foreach(var action in actions)
        {
            if(action.VFX.ValueNullable is { } cast && Common(cast.VFX.RowId) is { } path)
                Add(path, $"Casting {action.Name}", Casting);
            if(action.Omen.ValueNullable?.Path.ToString() is { Length: > 0 } area)
                Add($"vfx/omen/eff/{area}.avfx", $"Attack area, {action.Name}", Markers);
        }

        int n = 0;
        foreach(var row in dataManager.GetExcelSheet<Omen>())
            if(row.Path.ToString() is { Length: > 0 } area)
                Add($"vfx/omen/eff/{area}.avfx", "Attack area", Markers);
        foreach(var row in dataManager.GetExcelSheet<Lockon>())
            if(row.IconName.ToString() is { Length: > 0 } mark)
                Add($"vfx/lockon/eff/{mark}.avfx", $"Marker over the head {++n}", Markers);
        n = 0;
        foreach(var row in dataManager.GetExcelSheet<Channeling>())
            if(row.File.ToString() is { Length: > 0 } line)
                Add($"vfx/channeling/eff/{line}.avfx", $"Line between two {++n}", Markers);

        // One skill often has a few: they get a number.
        var used = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        return [.. order.Select(f => new Effect(f.Path, ThingNames.Numbered(used, f.Name), f.Group, string.Join(", ", f.Also)))];
    }

    private List<string> EffectsIn(string animation)
    {
        try
        {
            return dataManager.FileExists(animation) && dataManager.GetFile<FileResource>(animation) is { } file ? EffectPicture.Names(file.Data, ".avfx") : [];
        }
        catch(Exception) // one that can't be read doesn't stop the others
        {
            return [];
        }
    }
}

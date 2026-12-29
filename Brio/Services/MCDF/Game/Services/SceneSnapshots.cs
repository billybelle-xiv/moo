using Brio.Capabilities.Actor;
using Brio.Config;
using Brio.Entities;
using Brio.Entities.Actor;
using Brio.Game.Actor.Extensions;
using Brio.Game.GPose;
using Brio.IPC;
using Brio.MCDF.API.Data;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Kind = Brio.MCDF.API.Data.Enum.ObjectKind;

namespace Brio.MCDF.Game.Services;

// All live object and IPC reads stay on the framework thread. The worker receives
// only strings and captured mappings, so a queued save can outlive its actor.
internal sealed class SceneSnapshots(MCDFService service, GPoseService pose, GlamourerService glamourer, CustomizePlusService customize)
{
    private sealed record Look(string Design, string Equipment, string Scale, string Meta, string Paths);
    private sealed class Entry
    {
        public string? Source, Path;
        public Look? Saved, Candidate;
        public long NextRead, NextCheck, NextResources;
        public Task<bool>? Exists;
        public bool Warned, Dirty;
        public Guid? Collection;
        public int Index;
    }

    private readonly Dictionary<ActorEntity, Entry> _entries = [];
    private long _next;
    private int _cursor;
    private bool Enabled => pose.IsGPosing && ConfigurationService.Instance?.Configuration.Interface.SaveNearbyPlayerMcdfs == true;

    // Only keep the manifest and file locations, never texture contents.
    private sealed record Backup(MareCharaFileData Manifest, Dictionary<string, string?> Sources)
    {
        public void Write(string path) => VerifiedMcdf.Write(path, Manifest, h => Sources[h], null, overwrite: false);
    }
    private readonly ConcurrentDictionary<string, Backup> _recover = new(StringComparer.OrdinalIgnoreCase);

    internal void Remember(string path, MareCharaFileData manifest, Func<FileData, string?> resolve)
    {
        var sources = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach(var file in manifest.Files) sources[file.Hash] = resolve(file);
        _recover[path] = new(manifest, sources);
    }

    internal void Clear()
    {
        _entries.Clear();
        _recover.Clear();
    }

    internal void Redraw(int index)
    {
        foreach(var pair in _entries)
            if(pair.Value.Index == index)
            {
                pair.Value.Dirty = true;
                pair.Value.NextRead = Environment.TickCount64 + 1000;
            }
    }

    internal void Update(IFramework framework)
    {
        long now = Environment.TickCount64;
        if(now < _next || !pose.IsGPosing) return;
        _next = now + 400;
        if(!Enabled || service.IsApplyingMCDF || global::Brio.Game.World.FlatBackgroundRenderer.IsCapturing)
            return;
        try
        {
            if(!Brio.TryGetService<EntityManager>(out var entities)) return;
            var actors = entities.TryGetAllActors().ToArray();
            foreach(var old in _entries.Keys.Where(a => !actors.Contains(a)).ToArray())
                _entries.Remove(old);
            if(actors.Length == 0) return;
            var actor = actors[_cursor++ % actors.Length];
            if(actor.IsLoading || !actor.TryGetCapability<ActorAppearanceCapability>(out var cap)) return;
            var source = cap.HasMCDF ? cap.McdfPath : null;
            if(string.IsNullOrEmpty(source)) source = CopySnapshots.PathFor(actor.GameObject.Address);
            Observe(actor, source, false);
        }
        catch(Exception ex) { Brio.Log.Debug(ex, "[MCDF] Scene actor unavailable."); }
    }

    internal string? ForSave(ActorEntity actor, string? source, string? design, string? scale, Guid? collection)
    {
        try
        {
            if(Enabled && !actor.IsLoading)
            {
                if(_entries.TryGetValue(actor, out var cached) && cached.Source == source && !cached.Dirty
                    && cached.Saved is { } look && look.Design.Length > 0 && look.Design == design
                    && look.Scale == (scale ?? "") && cached.Collection == collection && cached.Candidate == null)
                    return cached.Path;
                return Observe(actor, source, true, design, scale, collection);
            }
        }
        catch(Exception ex) { Brio.Log.Warning(ex, "[MCDF] Could not capture scene actor."); }
        return _entries.TryGetValue(actor, out var entry) && entry.Source == source ? entry.Path : source;
    }

    private string? Observe(ActorEntity actor, string? source, bool saving, string? savedDesign = null, string? savedScale = null, Guid? collection = null)
    {
        if(actor.GameObject is not ICharacter ch || ch.ObjectKind != ObjectKind.Pc || !ch.IsGPose())
            return source;
        long now = Environment.TickCount64;
        if(!_entries.TryGetValue(actor, out var state) || state.Source != source)
            _entries[actor] = state = new() { Source = source, Path = source, Index = ch.ObjectIndex, NextRead = now + 1100 };

        if(state.Path is { } path && CopySnapshots.WaitForWrite(path).IsCompleted && now >= state.NextCheck)
        {
            if(state.Exists is { IsFaulted: true }) state.Exists = null; // couldn't look: look again
            state.Exists ??= Task.Run(() => File.Exists(SceneFiles.Locate(path)));
            if(state.Exists.IsCompletedSuccessfully)
            {
                var missing = !state.Exists.Result;
                state.Exists = null;
                state.NextCheck = now + 10000;
                if(missing)
                {
                    if(_recover.TryGetValue(path, out var restore))
                    {
                        // Leave user-selected imports alone. For our own sidecars
                        // restore the reserved path so older saves still work.
                        var target = path == source && CopySnapshots.PathFor(ch.Address) != path
                            ? CopySnapshots.NewPath() : path;
                        state.Path = target;
                        _recover[target] = restore;
                        CopySnapshots.Track(target, RestoreAsync(target, restore.Write, state));
                        return target;
                    }
                    if(path == source) return path;
                    state.Saved = null;
                    state.NextRead = 0;
                }
            }
        }
        if(!saving && now < state.NextRead) return state.Path;
        state.NextRead = now + 5000;
        if(service.IsApplyingMCDF || (state.Path != null && !CopySnapshots.WaitForWrite(state.Path).IsCompleted))
            return state.Path;

        var design = saving ? savedDesign ?? "" : glamourer.GetState(ch);
        var equipment = design.Length == 0 ? MCDFService.CaptureAppearanceSnapshot(ch) : "";
        var scale = (saving ? savedScale : customize.GetActiveProfile(ch).Item1) ?? "";
        if(!state.Dirty && state.Candidate == null && now < state.NextResources
            && state.Saved is { } last && last.Design == design && last.Equipment == equipment && last.Scale == scale
            && (!saving || state.Collection == collection))
            return state.Path;
        if(!service.Penumbra.IsAvailable) return state.Path;
        state.Collection = saving ? collection : service.Penumbra.GetCollectionGuidForObject(ch);
        var (paths, meta) = service.Penumbra.Snapshot(ch.ObjectIndex);
        if(paths == null) return state.Path;
        state.Dirty = false;
        state.NextResources = now + 30000;
        var files = paths.Select(p => new FileReplacement([.. p.Value], p.Key))
            .Where(f => f.HasFileReplacement && f.GamePaths.Any(p => MCDFService.AllowedFileExtensions.Contains(Path.GetExtension(p), StringComparer.OrdinalIgnoreCase)))
            .ToArray();
        var look = new Look(design, equipment, scale, meta,
            string.Join('\n', files.SelectMany(f => f.GamePaths.Select(p => p + "\0" + f.ResolvedPath)).Order(StringComparer.Ordinal)));

        // Loaded MCDFs were checked during extraction. Linked copies have their
        // own full sync manifest. Establish a baseline without exporting again.
        if(state.Saved == null && state.Path == source && source != null)
            state.Saved = look;
        if(files.Length == 0 && state.Path == null && scale.Length == 0)
            state.Saved = look;
        if(state.Saved == look)
        {
            state.Candidate = null;
            return state.Path;
        }
        if(!saving && state.Candidate != look)
        {
            state.Candidate = look;
            state.NextRead = now + 1000;
            return state.Path;
        }
        if(files.Length == 0 && state.Saved?.Paths.Length > 0 && design == state.Saved.Design)
        {
            state.Candidate = null;
            return state.Path;
        }

        // Keep every entry of the verified source when only the design or scale
        // changed, including assets that are not currently drawn by Penumbra.
        Backup? previous = null;
        if(state.Path != null && state.Saved?.Paths == look.Paths)
            _recover.TryGetValue(state.Path, out previous);
        var destination = state.Saved == null && state.Path != null ? state.Path : CopySnapshots.NewPath();
        state.Path = destination;
        state.Exists = null;
        state.NextCheck = now + 5000;
        state.Saved = look;
        state.Candidate = null;
        var package = previous == null && source == null && Brio.TryGetService<MareCaptureService>(out var sync)
            ? sync.CaptureAsync(ch, preview: false) : Task.FromResult<MareCaptureResult?>(null);
        CopySnapshots.Track(destination, SaveAsync(look, files, actor.RawName, destination, state, package, previous));
        return destination;
    }

    private static async Task RestoreAsync(string path, Action<string> restore, Entry state)
    {
        try
        {
            await VerifiedMcdf.OnWorker(() =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                restore(SceneFiles.Locate(path));
                return true;
            }).ConfigureAwait(false);
        }
        catch(Exception ex)
        {
            if(state.Warned) return;
            state.Warned = true;
            Brio.Log.Warning(ex, "[MCDF] Failed to restore snapshot.");
            Brio.NotifyError("A missing scene MCDF couldn't be restored from the active files.");
        }
    }

    private async Task SaveAsync(Look look, FileReplacement[] files, string name, string path, Entry state,
        Task<MareCaptureResult?> capture, Backup? previous)
    {
        try
        {
            var package = await capture.ConfigureAwait(false);
            var data = await VerifiedMcdf.OnWorker(() =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var dto = new CharacterData { ManipulationData = look.Meta, BrioAppearanceData = look.Equipment };
                dto.GlamourerData[Kind.Player] = look.Design;
                dto.CustomizePlusData[Kind.Player] = Convert.ToBase64String(Encoding.UTF8.GetBytes(look.Scale));
                if(previous != null)
                {
                    var original = previous.Manifest;
                    var replacements = dto.FileReplacements[Kind.Player] = [];
                    foreach(var item in original.Files)
                    {
                        dto.HashToPath[item.Hash] = previous.Sources[item.Hash] ?? throw new FileNotFoundException(item.Hash);
                        replacements.Add(new() { Hash = item.Hash, GamePaths = [.. item.GamePaths] });
                    }
                    foreach(var swap in original.FileSwaps)
                        replacements.Add(new() { FileSwapPath = swap.FileSwapPath, GamePaths = [.. swap.GamePaths] });
                    return dto;
                }
                if(package != null)
                {
                    package.ApplyTo(dto);
                    if(look.Design.Length > 0) dto.GlamourerData[Kind.Player] = look.Design;
                    return dto;
                }
                foreach(var file in files)
                {
                    if(file.IsFileSwap) continue;
                    file.Hash = Core.BLAKE3.HashFile(file.ResolvedPath);
                    dto.HashToPath[file.Hash] = file.ResolvedPath;
                }
                dto.FileReplacements[Kind.Player] = files.Select(f => f.ToFileReplacementDto()).ToList();
                return dto;
            }).ConfigureAwait(false);
            if(!await service.WriteCharacterDataToFileAsync(data, name, path, scene: true).ConfigureAwait(false))
                throw new IOException("Could not verify actor files.");
        }
        catch(Exception ex)
        {
            if(state.Warned) return;
            state.Warned = true;
            Brio.Log.Warning(ex, "[MCDF] Scene snapshot failed.");
            Brio.NotifyError($"Couldn't save {name}'s MCDF. Retrying while the actor is in GPose.");
        }
    }
}

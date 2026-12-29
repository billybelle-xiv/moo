using Brio.Game.Actor.Extensions;
using Brio.Config;
using Brio.Game.Actor;
using Brio.Game.Core;
using Brio.Game.GPose;
using Brio.IPC;
using Brio.MCDF.API.Data;
using Brio.MCDF.Game.FileCache;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.Havok.Animation;
using FFXIVClientStructs.Havok.Common.Base.Types;
using FFXIVClientStructs.Havok.Common.Serialize.Util;
using K4os.Compression.LZ4.Legacy;
using Serilog;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Brio.Game.Actor.Appearance;
using System.Threading;
using System.Threading.Tasks;

namespace Brio.MCDF.Game.Services;

public class MCDFService : IDisposable
{
    public static readonly IImmutableList<string> AllowedFileExtensions = [".mdl", ".tex", ".mtrl", ".tmb", ".pap", ".avfx", ".atex", ".sklb", ".eid", ".phyb", ".pbd", ".scd", ".skp", ".shpk", ".kdb"];

    private readonly IFramework _framework;
    private readonly TargetService _targetService;
    private readonly ConfigurationService _configurationService;
    private readonly FileCacheService _fileCacheService;
    private readonly DalamudService _dalamudService;
    private readonly ActorRedrawService _actorRedrawService;
    private readonly ActorAppearanceService _actorAppearanceService;
    private readonly TransientResourceService _transientResourceService;

    private readonly CharacterHandlerService _characterHandlerService;
    private readonly GPoseService _gPoseService;

    private readonly PenumbraService _penumbraService;
    private readonly GlamourerService _glamourerService;
    private readonly CustomizePlusService _customizePlusService;

    public bool IsIPCAvailable => _penumbraService.IsAvailable && _glamourerService.IsAvailable;

    public Task<(MareCharaFileHeader LoadedFile, long ExpectedLength)>? LoadedMcdfHeader { get; private set; }

    public Task? McdfApplicationTask { get; private set; }
    public Task? UiBlockingComputation { get; private set; }
    public string DataApplicationProgress { get; private set; } = string.Empty;

    public bool IsSavingMCDF => UiBlockingComputation is { IsCompleted: false }; // (a task made from async code never says Running)
    public bool IsApplyingMCDF => _currentApplicationCount > 0;

    //

    private int _currentApplicationCount = 0;

    //private int _globalFileCounter = 0;

    public MCDFService(IFramework framework, CharacterHandlerService characterHandlerService, GPoseService gPoseService, ActorAppearanceService actorAppearanceService, ConfigurationService configurationService, FileCacheService fileCacheService, TargetService targetService, ActorRedrawService actorRedrawService, DalamudService dalamudService,
        PenumbraService penumbraService, TransientResourceService transientResourceService, GlamourerService glamourerService, CustomizePlusService customizePlusService)
    {
        _framework = framework;
        _configurationService = configurationService;
        _fileCacheService = fileCacheService;
        _targetService = targetService;
        _dalamudService = dalamudService;
        _actorRedrawService = actorRedrawService;
        _actorAppearanceService = actorAppearanceService;
        _transientResourceService = transientResourceService;

        _characterHandlerService = characterHandlerService;
        _gPoseService = gPoseService;

        _penumbraService = penumbraService;
        _glamourerService = glamourerService;
        _customizePlusService = customizePlusService;

        _gPoseService.OnGPoseStateChange += OnGPoseStateChange;
        Instance = this;
    }

    public static MCDFService? Instance { get; private set; }

    // BillyBrio: temporary Penumbra collections still open (normally removed right after loading).
    public System.Collections.Concurrent.ConcurrentDictionary<Guid, byte> OpenTempCollections { get; } = new();
    public string TempFolder => _fileCacheService.TempPath;
    public PenumbraService Penumbra => _penumbraService;

    private void OnGPoseStateChange(bool newState)
    {
        if(newState is false)
        {
            try
            {
                if(IsApplyingMCDF)
                {
                    McdfApplicationTask?.Dispose(); //This is not good code and does nothing
                }
            }
            catch(Exception ex)
            {
                Brio.Log.Error(ex, "Exception while trying to stop the application process of a MCDF on GPose exit");
            }
        }
    }

    public async Task LoadMCDFHeader(string path)
    {
        await (LoadedMcdfHeader = LoadFileHeader(path));
    }
    public async Task SaveMCDF(string path, string description, IGameObject gameObject)
    {
        UiBlockingComputation = Task.Run(async () => await SaveOrSay(description, path, gameObject).ConfigureAwait(false));

        await UiBlockingComputation.ConfigureAwait(false);
    }

    public void ApplyMCDFToGPoseTarget()
    {
        var canApply = _targetService.CanApplyMCDFToTarget();

        if(canApply.CanApply)
            _ = ApplyMCDF(canApply.GameObject);
    }

    // Load

    private static readonly ILogger logger = Log.Logger.ForContext(typeof(MCDFService));
    /// <summary>BillyBrio: tells you if it really was applied (it used to give up without a word).</summary>
    public async Task<bool> ApplyMCDF(IGameObject gameObject)
    {
        if(gameObject.Address == IntPtr.Zero || gameObject.ObjectKind != ObjectKind.Pc)
            return false;

        bool applied = false;

        var name = gameObject.PlainName();
        var header = LoadedMcdfHeader; // the file asked for now, also when another one is opened meanwhile

        Interlocked.Increment(ref _currentApplicationCount);

        await (McdfApplicationTask = Task.Run(async () =>
        {
            List<string> actuallyExtractedFiles = [];

            logger.Information("Extracting MCDF");

            try
            {
                Guid applicationId = Guid.NewGuid();

                if(header == null)
                {
                    logger.Warning("MCDF header not loaded; aborting ApplyMCDF.");
                    return;
                }

                if(!header.IsCompletedSuccessfully)
                {
                    logger.Warning("MCDF header task not completed successfully (Status: {Status}); aborting ApplyMCDF.", header.Status);
                    return;
                }

                bool isSelf = false;
                await _framework.RunOnTick(async () =>
                 {
                     var playerChar = await _dalamudService.GetPlayerCharacterAsync().ConfigureAwait(false);
                     isSelf = playerChar is not null && string.Equals(playerChar.PlainName(), name, StringComparison.Ordinal);
                 });

                if(isSelf)
                {
                    logger.Information("Skipping MCDF apply because target is self.");
                    return;
                }

                long expectedExtractedSize = header.Result.ExpectedLength;
                var charaFile = header.Result.LoadedFile;

                DataApplicationProgress = "Extracting MCDF data";
                logger.Information("Extracting MCDF data");

                var extractedFiles = McdfExtractFiles(charaFile, expectedExtractedSize, actuallyExtractedFiles, logger);

                foreach(var entry in charaFile.CharaFileData.FileSwaps.SelectMany(k => k.GamePaths, (k, p) => new KeyValuePair<string, string>(p, k.FileSwapPath)))
                {
                    extractedFiles[entry.Key] = entry.Value;
                }

                DataApplicationProgress = "Applying MCDF data";
                logger.Information("Applying MCDF data");

                await ApplyDataAsync(applicationId, (name, gameObject), isSelf, charaFile.FilePath,
                    extractedFiles, charaFile.CharaFileData.ManipulationData, charaFile.CharaFileData.GlamourerData,
                    charaFile.CharaFileData.CustomizePlusData, CancellationToken.None, logger,
                    charaFile.CharaFileData.BrioAppearanceData).ConfigureAwait(false);
                applied = true;
            }
            catch(Exception ex)
            {
                logger.Error(ex, "Failed to extract MCDF");
            }
            finally
            {
                Interlocked.Decrement(ref _currentApplicationCount);

                // Leave extracted brio_*.tmp files in place when apply succeeded: the temp
                // Penumbra collection still points at them. CleanupService deletes them with
                // the collections after GPose. Only wipe them if apply failed.
                if(!applied)
                {
                    foreach(var file in actuallyExtractedFiles)
                    {
                        try { File.Delete(file); }
                        catch(Exception ex) { logger.Debug(ex, "Couldn't delete an extracted MCDF file yet"); }
                    }
                }
            }
        }));

        return applied;
    }

    public Task<(MareCharaFileHeader loadedCharaFile, long expectedLength)> LoadFileHeader(string filePath)
    {
        try
        {
            using var file = File.OpenRead(filePath);
            using var zipStream = new LZ4Stream(file, LZ4StreamMode.Decompress, LZ4StreamFlags.HighCompression);
            using var reader = new BinaryReader(zipStream);
            var loadedFile = MareCharaFileHeader.FromBinaryReader(filePath, reader);

            long expectedLength = 0;

            if(loadedFile != null)
            {
                var itemNr = 0;
                foreach(var item in loadedFile.CharaFileData.Files)
                {
                    itemNr++;
                    expectedLength += item.Length;
                }
            }
            else
            {
                throw new InvalidOperationException("MCDF Header was null");
            }
            return Task.FromResult((loadedFile, expectedLength));

        }
        catch(Exception ex)
        {
            throw new InvalidOperationException($"Could not parse MCDF header of file {filePath}", ex);
        }
    }

    public Dictionary<string, string> McdfExtractFiles(MareCharaFileHeader? charaFileHeader, long expectedLength, List<string> extractedFiles, ILogger logger)
    {
        if(charaFileHeader == null)
            return [];

        logger.Debug("Starting extraction of MCDF file {FileName}, expected size after extraction is {ExpectedLength}", charaFileHeader.FilePath, expectedLength.ToByteString());

        using var lz4Stream = new LZ4Stream(File.OpenRead(charaFileHeader.FilePath), LZ4StreamMode.Decompress, LZ4StreamFlags.HighCompression);
        using var reader = new BinaryReader(lz4Stream);
        MareCharaFileHeader.AdvanceReaderToData(reader);

        logger.Debug("Finished Advancing MCDF header, starting to read file data");

        long totalRead = 0;
        Dictionary<string, string> gamePathToFilePath = new(StringComparer.Ordinal);
        // Its own names: two MCDFs with the same mod would delete each other's file.
        var own = Guid.NewGuid().ToString("N")[..8];
        foreach(var fileData in charaFileHeader.CharaFileData.Files)
        {
            var fileName = Path.Combine(_fileCacheService.CacheFolder, $"brio_{own}_{fileData.Hash}.tmp");
            extractedFiles.Add(fileName);
            var length = fileData.Length;
            var bufferSize = length;
            using var fs = File.OpenWrite(fileName);
            using var wr = new BinaryWriter(fs);
            logger.Debug("Reading {Length} of {FileName}", length.ToByteString(), fileName);
            var buffer = reader.ReadBytes(bufferSize);
            wr.Write(buffer);
            wr.Flush();
            wr.Close();
            if(buffer.Length != length) throw new EndOfStreamException("The MCDF ends too early: it's damaged or wasn't downloaded all the way.");
            foreach(var path in fileData.GamePaths)
            {
                gamePathToFilePath[path] = fileName;
                logger.Debug("{Path} => {FileName} [{FileHash}]", path, fileName, fileData.Hash);
            }
            totalRead += length;
            logger.Debug("Read {TotalRead}/{ExpectedLength} bytes", totalRead.ToByteString(), expectedLength.ToByteString());
        }

        return gamePathToFilePath;
    }

    private async Task ApplyDataAsync(Guid applicationId, (string Name, IGameObject GameObject) tempHandler, bool isSelf, string UID,
        Dictionary<string, string> modPaths, string? manipData, string? glamourerData, string? customizeData, CancellationToken token, ILogger logger,
        string? brioAppearanceData = null)
    {
        Guid? cPlusId = null;
        Guid penumbraCollection = Guid.Empty;

        try
        {
            DataApplicationProgress = "Reverting previous Application";

            await _penumbraService.Redraw(tempHandler.GameObject);
            await _actorRedrawService.RedrawAndWait(tempHandler.GameObject);

            _glamourerService.UnlockAndRevertCharacter(tempHandler.GameObject);
            _glamourerService.UnlockAndRevertCharacterByName(tempHandler.Name);

            _customizePlusService.RemoveTemporaryProfile(tempHandler.GameObject);

            await Task.Delay(TimeSpan.FromMilliseconds(500), token).ConfigureAwait(false);

            // Gear/face first so Penumbra path replacements match the slots that will load.
            if(string.IsNullOrEmpty(glamourerData) && !string.IsNullOrEmpty(brioAppearanceData)
               && tempHandler.GameObject is ICharacter appearanceTarget)
            {
                DataApplicationProgress = "Applying saved equipment and face";
                logger.Information("{Progress}", DataApplicationProgress);
                try
                {
                    ActorAppearance appearance = default;
                    bool ok = await _framework.RunOnFrameworkThread(() =>
                        TryBuildAppearance(brioAppearanceData, appearanceTarget, out appearance)).ConfigureAwait(false);
                    if(ok)
                        await _actorAppearanceService.SetCharacterAppearance(appearanceTarget, appearance, AppearanceImportOptions.Default, forceRedraw: false).ConfigureAwait(false);
                }
                catch(Exception ex)
                {
                    logger.Warning(ex, "Couldn't apply Brio appearance fallback");
                }
            }

            DataApplicationProgress = "Applying Penumbra information";

            var idx = await _framework.RunOnFrameworkThread(() => tempHandler.GameObject?.ObjectIndex).ConfigureAwait(false) ?? 0;
            logger.Information("{Progress} idx:{Idx} files:{FileCount}", DataApplicationProgress, idx, modPaths.Count);

            if(modPaths.Count == 0)
                logger.Warning("[{appid}] MCDF has no file replacements — only gear/face can apply.", applicationId);

            // Unique name every apply (re-using Brio_{idx} can fail or collide in Penumbra).
            penumbraCollection = await _penumbraService.CreateTemporaryCollectionAsync($"{idx}_{applicationId:N}"[..24]).ConfigureAwait(false);
            if(penumbraCollection == Guid.Empty)
            {
                logger.Error("[{appid}] Penumbra refused to create a temporary collection — mods cannot apply.", applicationId);
            }
            else
            {
                OpenTempCollections[penumbraCollection] = 0;

                await _penumbraService.AssignTemporaryCollectionAsync(penumbraCollection, idx).ConfigureAwait(false);
                await _penumbraService.SetTemporaryModsAsync(applicationId, penumbraCollection, modPaths).ConfigureAwait(false);
                await _penumbraService.SetManipulationDataAsync(applicationId, penumbraCollection, manipData ?? string.Empty).ConfigureAwait(false);

                DataApplicationProgress = "Applying Glamourer and redrawing Character";
                logger.Information("{Progress}", DataApplicationProgress);

                _glamourerService.ApplyAllAsync(tempHandler.GameObject, glamourerData, applicationId);

                await _actorRedrawService.RedrawAndWait(tempHandler.GameObject);

                // Penumbra can drop temporary assignment across a full redraw — pin it again.
                await _penumbraService.AssignTemporaryCollectionAsync(penumbraCollection, idx).ConfigureAwait(false);
                await _penumbraService.Redraw(tempHandler.GameObject).ConfigureAwait(false);
                await _actorRedrawService.RedrawAndWait(tempHandler.GameObject);

                logger.Information("[{appid}] Kept temp Penumbra collection {coll} on idx {idx} with {n} files",
                    applicationId, penumbraCollection, idx, modPaths.Count);
            }

            DataApplicationProgress = "Applying Customize+ data";

            if(!string.IsNullOrEmpty(customizeData))
            {
                logger.Debug("{Progress}", DataApplicationProgress);
                cPlusId = await _customizePlusService.SetBodyScaleAsync(tempHandler.GameObject, customizeData).ConfigureAwait(false);
            }
            else
            {
                logger.Debug("{Progress} IsNullOrEmpty", DataApplicationProgress);
                cPlusId = await _customizePlusService.SetBodyScaleAsync(tempHandler.GameObject, Convert.ToBase64String(Encoding.UTF8.GetBytes("{}"))).ConfigureAwait(false);
            }

            // BillyBrio: swapping one MCDF for another on the same actor replaces its entry instead of piling them up.
            var address = tempHandler.GameObject?.Address ?? nint.Zero;
            _characterHandlerService.CharacterHandler.RemoveWhere(h => h.GameObject is not null && h.GameObject.Address == address);
            _characterHandlerService.CharacterHandler.Add(new CharacterHolder(tempHandler.GameObject!, cPlusId, tempHandler.Name));
        }
        catch(Exception ex)
        {
            logger.Error(ex, "Failed to apply MCDF data");
            if(penumbraCollection != Guid.Empty && OpenTempCollections.TryRemove(penumbraCollection, out _))
            {
                try { await _penumbraService.RemoveTemporaryCollectionAsync(applicationId, penumbraCollection).ConfigureAwait(false); }
                catch(Exception removeEx) { logger.Warning(removeEx, "Couldn't remove the temporary Penumbra collection after a failed MCDF"); }
            }
            throw;
        }
        finally
        {
            if(token.IsCancellationRequested)
            {
                DataApplicationProgress = "Application aborted. Reverting Character...";
                await _characterHandlerService.RevertMCDF(new CharacterHolder(tempHandler.GameObject, cPlusId, tempHandler.Name)).ConfigureAwait(false);
            }

            DataApplicationProgress = string.Empty;
        }
    }

    /// <summary>
    /// BillyBrio: copies exactly how a player looks right now (their mods as Penumbra shows
    /// them, including what Lightless / sync plugins applied, their effects, Glamourer state
    /// and Customize+ scaling) onto a GPose actor. Like them sending you an MCDF, without the file.
    /// Never uses your own mods: if they have none, the copy is plain vanilla.
    /// </summary>
    /// <summary>
    /// Link a GPose copy to the overworld player it was copied from, in Penumbra, and redraw it,
    /// so it shows that player's current mods live. Nothing is read or saved. Ends when they leave.
    /// </summary>
    public async Task<bool> LinkCopyToPlayerAsync(IGameObject source, IGameObject copy)
    {
        if(!_penumbraService.IsAvailable)
            return false;

        bool linked = await _framework.RunOnFrameworkThread(() =>
        {
            if(source.Address == 0 || copy.Address == 0)
                return false;
            return _penumbraService.SetCutsceneParent(copy.ObjectIndex, source.ObjectIndex);
        }).ConfigureAwait(false);

        // Redraw either way: the copy may also have just been dressed the way they look on screen.
        await _penumbraService.Redraw(copy).ConfigureAwait(false);
        return linked;
    }

    /// <summary>Is this character's look controlled by a sync service (Glamourer lock)? Brio never reads those.</summary>
    public bool IsLockedBySyncService(IGameObject character) => _glamourerService.CheckForLock(character);

    /// <summary>
    /// Copies how <paramref name="source"/> looks onto <paramref name="target"/>.
    /// When <paramref name="saveSnapshot"/> is true and the look can be read, writes an .mcdf
    /// from that in-memory data *before* applying (so Glamourer locks from the apply cannot
    /// block the save). Returns the saved path, or null if nothing was written.
    /// </summary>
    public async Task<string?> CopyLiveLookAsync(IGameObject source, IGameObject target, bool saveSnapshot = false, string? snapshotName = null)
    {
        if(!IsIPCAvailable)
        {
            Brio.Log.Warning("[Nearby] Penumbra/Glamourer aren't available, so the copy can't get their mods.");
            return null;
        }

        string? savedPath = null;
        Interlocked.Increment(ref _currentApplicationCount);
        try
        {
            DataApplicationProgress = "Reading their look";
            var data = await CreatePlayerData(source, keepAllEffects: true).ConfigureAwait(false);
            if(data == null)
            {
                Brio.Log.Warning("[Nearby] Couldn't read their look (are they on screen?).");
                return null;
            }

            // Snapshot first — while we still have full CharacterData and before ApplyDataAsync
            // locks the target with BillyBrio's Glamourer lock code.
            if(saveSnapshot
                && global::Brio.Config.ConfigurationService.Instance?.Configuration.Interface.SaveNearbyPlayerMcdfs == true)
            {
                try
                {
                    var nameForFile = snapshotName;
                    if(string.IsNullOrWhiteSpace(nameForFile))
                        nameForFile = await _framework.RunOnFrameworkThread(() => source.PlainName()).ConfigureAwait(false);
                    savedPath = await WriteSnapshotFromDataAsync(data, nameForFile ?? "Player").ConfigureAwait(false);
                }
                catch(Exception ex)
                {
                    Brio.Log.Warning(ex, "[Nearby] Had their look in memory but couldn't write the MCDF snapshot.");
                }
            }

            // Game path -> the actual file on disk (their mod files, from Penumbra / the sync cache).
            var modPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if(data.FileReplacements.TryGetValue(API.Data.Enum.ObjectKind.Player, out var replacements))
            {
                foreach(var replacement in replacements)
                {
                    string? realPath = null;
                    if(!string.IsNullOrEmpty(replacement.FileSwapPath))
                        realPath = replacement.FileSwapPath;
                    else if(_fileCacheService.GetFileCacheByHash(replacement.Hash) is { } cached)
                        realPath = cached.ResolvedFilepath;

                    if(realPath == null)
                        continue;
                    foreach(var gamePath in replacement.GamePaths)
                        modPaths[gamePath] = realPath;
                }
            }

            data.GlamourerData.TryGetValue(API.Data.Enum.ObjectKind.Player, out var glamourer);
            data.CustomizePlusData.TryGetValue(API.Data.Enum.ObjectKind.Player, out var customize);

            var name = await _framework.RunOnFrameworkThread(() => target.PlainName()).ConfigureAwait(false);
            Brio.Log.Info($"[Nearby] Copying their look onto {name}: {modPaths.Count} modded files.");

            await ApplyDataAsync(Guid.NewGuid(), (name, target), false, string.Empty, modPaths,
                data.ManipulationData, glamourer, customize, CancellationToken.None, logger).ConfigureAwait(false);
        }
        catch(Exception ex)
        {
            Brio.Log.Error(ex, "[Nearby] Couldn't copy their look.");
        }
        finally
        {
            Interlocked.Decrement(ref _currentApplicationCount);
            DataApplicationProgress = string.Empty;
        }

        return savedPath;
    }

    /// <summary>
    /// Reads a player's current look and writes an .mcdf without dressing anyone.
    /// Used by Yoink (and as a fallback). Returns the path, or null on failure.
    /// </summary>
    public async Task<string?> SavePlayerSnapshotAsync(IGameObject source, string displayName)
    {
        if(!IsIPCAvailable)
        {
            Brio.Log.Warning("[MCDF] Penumbra/Glamourer aren't available; can't save a snapshot.");
            return null;
        }

        if(global::Brio.Config.ConfigurationService.Instance?.Configuration.Interface.SaveNearbyPlayerMcdfs != true)
            return null;

        try
        {
            var data = await CreatePlayerData(source, keepAllEffects: true).ConfigureAwait(false);
            if(data == null)
            {
                Brio.Log.Warning($"[MCDF] Couldn't read {displayName} for a snapshot (locked, off-screen, or Penumbra returned nothing).");
                return null;
            }
            return await WriteSnapshotFromDataAsync(data, displayName).ConfigureAwait(false);
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, $"[MCDF] Snapshot of {displayName} failed.");
            return null;
        }
    }

    /// <summary>Writes an already-built CharacterData to the configured MCDF save folder.</summary>
    public async Task<string?> WriteSnapshotFromDataAsync(API.Data.CharacterData data, string displayName)
    {
        var folder = global::Brio.Config.InterfaceConfiguration.ResolveMcdfSaveFolder();
        Directory.CreateDirectory(folder);

        var safe = string.Concat((displayName ?? "Player").Select(c =>
            char.IsLetterOrDigit(c) || c == ' ' || c == '-' || c == '_' || c == '\'' ? c : '_')).Trim();
        if(safe.Length == 0)
            safe = "Player";

        var path = System.IO.Path.Combine(folder, $"{safe} {DateTime.Now:yyyy-MM-dd HH-mm-ss}.mcdf");
        var ok = await WriteCharacterDataToFileAsync(
            data, $"{displayName} (saved by BillyBrio)", path).ConfigureAwait(false);
        return ok ? path : null;
    }

    /// <summary>Serializes CharacterData to an .mcdf on disk (no second read of the actor).</summary>
    internal async Task<bool> WriteCharacterDataToFileAsync(API.Data.CharacterData data, string description, string filePath)
    {
        var tempFilePath = filePath + ".tmp";
        try
        {
            Brio.Log.Info($"Starting MCDF export to {filePath}...");
            var hashToPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if(data.FileReplacements.TryGetValue(API.Data.Enum.ObjectKind.Player, out var frs))
            {
                foreach(var fr in frs)
                {
                    if(!string.IsNullOrEmpty(fr.Hash) && !string.IsNullOrEmpty(fr.ResolvedPath) && File.Exists(fr.ResolvedPath))
                        hashToPath[fr.Hash] = fr.ResolvedPath;
                }
            }
            Brio.Log.Info("[MCDF] hashToPath has {count} entries", hashToPath.Count);
            MareCharaFileData mareCharaFileData = new MareCharaFileData(_fileCacheService, description, data, hashToPath);
            MareCharaFileHeader output = new(MareCharaFileHeader.CurrentVersion, mareCharaFileData);

            await Task.Run(async () =>
            {
                using var fs = new FileStream(tempFilePath, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
                using var lz4 = new LZ4Stream(fs, LZ4StreamMode.Compress, LZ4StreamFlags.HighCompression);
                using var writer = new BinaryWriter(lz4);
                output.WriteToStream(writer);

                foreach(var item in output.CharaFileData.Files)
                {
                    var file = _fileCacheService.GetFileCacheByHash(item.Hash)!;
                    var fsRead = File.OpenRead(file.ResolvedFilepath);
                    await using(fsRead.ConfigureAwait(false))
                    {
                        using var br = new BinaryReader(fsRead);
                        byte[] buffer = new byte[item.Length];
                        br.BaseStream.ReadExactly(buffer, 0, item.Length);
                        writer.Write(buffer);
                    }
                }

                writer.Flush();
                await lz4.FlushAsync().ConfigureAwait(false);
                await fs.FlushAsync().ConfigureAwait(false);
                fs.Close();
                File.Move(tempFilePath, filePath, true);
                Brio.Log.Info("MCDF export complete!");
            }).ConfigureAwait(false);
            return File.Exists(filePath);
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "Failure Saving Mare Chara File, deleting output");
            try { File.Delete(tempFilePath); }
            catch(Exception again) { Brio.Log.Debug(again, "Couldn't delete the half-saved MCDF."); }
            return false;
        }
    }

    // Save

    public async Task ExportSelfAsMCDFAsync(string description, string filePath)
    {
        var gposeTaget = await _framework.RunOnTick(() =>
        {
            if(_dalamudService.GetIsPlayerPresent())
            {
                return _dalamudService.GetPlayerCharacter();
            }
            return null;
        });

        if(gposeTaget is not null && gposeTaget.Address == IntPtr.Zero)
            return;

        await Task.Run(async () => await SaveOrSay(description, filePath, gposeTaget!).ConfigureAwait(false));
    }
    public async Task ExportTargetAsMCDFAsync(string description, string filePath)
    {
        var gposeTaget = await _framework.RunOnFrameworkThread(_targetService.CanApplyMCDFToTarget);

        if(gposeTaget.CanApply == false)
            return;

        await Task.Run(async () => await SaveOrSay(description, filePath, gposeTaget.GameObject).ConfigureAwait(false));
    }

    // BillyBrio: an export you asked for doesn't fail without a word.
    private async Task SaveOrSay(string description, string filePath, IGameObject gameObject)
    {
        if(await SaveCharaFileAsync(description, filePath, gameObject).ConfigureAwait(false))
            return;
        _ = _framework.RunOnFrameworkThread(() =>
        {
            if(!_glamourerService.CheckForLock(gameObject)) // (that one already got its own message)
                Brio.NotifyError("The MCDF couldn't be saved. Make sure they're on screen, then try again.");
        });
    }

    internal async Task<bool> SaveCharaFileAsync(string description, string filePath, IGameObject gameObject)
    {
        try
        {
            var data = await CreatePlayerData(gameObject).ConfigureAwait(false);
            if(data == null) return false;
            return await WriteCharacterDataToFileAsync(data, description, filePath).ConfigureAwait(false);
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "Failure Saving Mare Chara File");
            return false;
        }
    }

    public async Task<API.Data.CharacterData?> CreatePlayerData(IGameObject gameObject, bool keepAllEffects = false)
    {
        CharacterDataEX newCdata = new();
        var fragment = await BuildCharacterData(gameObject, CancellationToken.None).ConfigureAwait(false);
        if(fragment is null)
            return null; // couldn't be read: that used to be saved as an empty MCDF

        newCdata.SetFragment(API.Data.Enum.ObjectKind.Player, fragment);

        if(newCdata.FileReplacements.TryGetValue(API.Data.Enum.ObjectKind.Player, out var playerData) && playerData != null)
        {
            foreach(var data in playerData.Select(g => g.GamePaths))
            {
                data.RemoveWhere(g => g.EndsWith(".pap", StringComparison.OrdinalIgnoreCase)
                    || g.EndsWith(".tmb", StringComparison.OrdinalIgnoreCase)
                    || g.EndsWith(".scd", StringComparison.OrdinalIgnoreCase)
                    || (!keepAllEffects && g.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase)
                        && !g.Contains("/weapon/", StringComparison.OrdinalIgnoreCase)
                        && !g.Contains("/equipment/", StringComparison.OrdinalIgnoreCase))
                    || (!keepAllEffects && g.EndsWith(".atex", StringComparison.OrdinalIgnoreCase)
                        && !g.Contains("/weapon/", StringComparison.OrdinalIgnoreCase)
                        && !g.Contains("/equipment/", StringComparison.OrdinalIgnoreCase)));
            }

            playerData.RemoveWhere(g => g.GamePaths.Count == 0);
        }

        return newCdata.ToAPI();
    }

    public async Task<CharacterDataFragment?> BuildCharacterData(IGameObject playerRelatedObject, CancellationToken token)
    {
        if(IsIPCAvailable is false)
        {
            throw new InvalidOperationException("Penumbra or Glamourer is not connected");
        }

        if(playerRelatedObject == null) return null;

        bool pointerIsZero = true;
        try
        {
            pointerIsZero = playerRelatedObject.Address == IntPtr.Zero;
            try
            {
                pointerIsZero = await CheckForNullDrawObject(playerRelatedObject.Address).ConfigureAwait(false);
            }
            catch
            {
                pointerIsZero = true;
                Brio.Log.Debug("NullRef for {object}", playerRelatedObject);
            }
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "Could not create data for {object}", playerRelatedObject);
        }

        if(pointerIsZero)
        {
            Brio.Log.Debug("Pointer was zero for {objectKind}", playerRelatedObject.ObjectKind);
            return null;
        }

        try
        {
            return await CreateCharacterData(playerRelatedObject, token).ConfigureAwait(false);
        }
        catch(OperationCanceledException)
        {
            Brio.Log.Debug("Cancelled creating Character data for {object}", playerRelatedObject);
            throw;
        }
        catch(Exception e)
        {
            Brio.Log.Warning(e, "Failed to create {object} data", playerRelatedObject);
        }

        return null;
    }

    private async Task<bool> CheckForNullDrawObject(IntPtr playerPointer)
    {
        return await _framework.RunOnFrameworkThread(() => CheckForNullDrawObjectUnsafe(playerPointer)).ConfigureAwait(false);
    }
    private unsafe bool CheckForNullDrawObjectUnsafe(IntPtr playerPointer)
    {
        return ((Character*)playerPointer)->GameObject.DrawObject == null;
    }

    private async Task<CharacterDataFragment> CreateCharacterData(IGameObject playerRelatedObject, CancellationToken ct)
    {
        var objectKind = playerRelatedObject.ObjectKind;
        CharacterDataFragment fragment = objectKind == ObjectKind.Pc ? new CharacterDataFragmentPlayer() : new();

        Brio.Log.Verbose("Building character data for {obj}", playerRelatedObject);

        // wait until chara is not drawing and present so nothing spontaneously explodes
        await _actorRedrawService.WaitForDrawing(playerRelatedObject).ConfigureAwait(false);
        int totalWaitTime = 10000;
        while(!await _dalamudService.IsObjectPresentAsync(playerRelatedObject).ConfigureAwait(false) && totalWaitTime > 0)
        {
            Brio.Log.Debug("Character is null but it shouldn't be, waiting");
            await Task.Delay(50, ct).ConfigureAwait(false);
            totalWaitTime -= 50;
        }

        // Sync services (Mare etc.) lock looks in Glamourer so other plugins can't *change* them.
        // That must not block *reading* an MCDF of someone you're looking at — Penumbra still has their
        // paths, and GetStateBase64 often still returns the design. Only Apply should care about locks
        // on the target (see SaveOrSay / apply paths).
        if(_glamourerService.CheckForLock(playerRelatedObject))
            Brio.Log.Debug("Glamourer reports a lock on {obj}; still reading for MCDF (Penumbra + design if available).", playerRelatedObject);

        ct.ThrowIfCancellationRequested();

        Dictionary<string, List<ushort>>? boneIndices =
            objectKind != ObjectKind.Pc
            ? null
            : await _framework.RunOnFrameworkThread(() => GetSkeletonBoneIndices(playerRelatedObject)).ConfigureAwait(false);

        DateTime start = DateTime.UtcNow;

        // penumbra call, it's currently broken (How is this broken?) (KEN)
        Dictionary<string, HashSet<string>>? resolvedPaths;

        // Nudge Penumbra to finish resolving resources before we snapshot paths.
        try { await _penumbraService.Redraw(playerRelatedObject).ConfigureAwait(false); }
        catch { /* ignore */ }
        await Task.Delay(300, ct).ConfigureAwait(false);

        resolvedPaths = (await _penumbraService.GetCharacterData(playerRelatedObject).ConfigureAwait(false));
        if(resolvedPaths == null) throw new InvalidOperationException("Penumbra returned null data");

        ct.ThrowIfCancellationRequested();
        Brio.Log.Info("[MCDF] Penumbra resource paths for snapshot: {count}", resolvedPaths.Count);

        fragment.FileReplacements = [.. new HashSet<FileReplacement>(resolvedPaths.Select(c => new FileReplacement([.. c.Value], c.Key)), FileReplacementComparer.Instance).Where(p => p.HasFileReplacement)];
        // Only drop a replacement when *none* of its game paths are allowed (old Any() dropped valid multi-path entries).
        fragment.FileReplacements.RemoveWhere(c => c.GamePaths.All(g => !AllowedFileExtensions.Any(e => g.EndsWith(e, StringComparison.OrdinalIgnoreCase))));

        ct.ThrowIfCancellationRequested();

        Brio.Log.Verbose("== Static Replacements ==");
        foreach(var replacement in fragment.FileReplacements.Where(i => i.HasFileReplacement).OrderBy(i => i.GamePaths.First(), StringComparer.OrdinalIgnoreCase))
        {
            Brio.Log.Verbose("=> {repl}", replacement);
            ct.ThrowIfCancellationRequested();
        }

        var (manipulations, sameMods) = await _penumbraService.GetMetaManipulationsOf(playerRelatedObject).ConfigureAwait(false);

        await _transientResourceService.WaitForRecording(ct).ConfigureAwait(false);

        ct.ThrowIfCancellationRequested();

        Brio.Log.Verbose("Handling transient update for {obj}", playerRelatedObject);

        // BillyBrio: these effects were remembered from your own character. Someone with other mods never gets them.
        if(sameMods)
        {
            // remove all potentially gathered paths from the transient resource manager that are resolved through static resolving
            _transientResourceService.ClearTransientPaths(API.Data.Enum.ObjectKind.Player, fragment.FileReplacements.SelectMany(c => c.GamePaths).ToList());

            // get all remaining paths and resolve them
            var transientPaths = ManageSemiTransientData(API.Data.Enum.ObjectKind.Player);
            var resolvedTransientPaths = await GetFileReplacementsFromPaths(transientPaths, new HashSet<string>(StringComparer.Ordinal)).ConfigureAwait(false);

            Brio.Log.Verbose("== Transient Replacements ==");
            foreach(var replacement in resolvedTransientPaths.Select(c => new FileReplacement([.. c.Value], c.Key)).OrderBy(f => f.ResolvedPath, StringComparer.Ordinal))
            {
                Brio.Log.Verbose("=> {repl}", replacement);
                fragment.FileReplacements.Add(replacement);
            }

            // clean up all semi transient resources that don't have any file replacement (aka null resolve)
            _transientResourceService.CleanUpSemiTransientResources(API.Data.Enum.ObjectKind.Player, [.. fragment.FileReplacements]);

            ct.ThrowIfCancellationRequested();
        }

        // make sure we only return data that actually has file replacements
        fragment.FileReplacements = new HashSet<FileReplacement>(fragment.FileReplacements.Where(v => v.HasFileReplacement).OrderBy(v => v.ResolvedPath, StringComparer.Ordinal), FileReplacementComparer.Instance);

        // gather up data from ipc
        //Task<string> getHeelsOffset = _ipcManager.Heels.GetOffsetAsync();
        //Task<string> getHonorificTitle = _ipcManager.Honorific.GetTitle();

        Task<string> getGlamourerData = _glamourerService.GetCharacterCustomizationAsync(playerRelatedObject.Address);
        Task<string?> getCustomizeData = _customizePlusService.GetScaleAsync(playerRelatedObject);

        fragment.GlamourerString = await getGlamourerData.ConfigureAwait(false);
        Brio.Log.Verbose("Glamourer is now: {data}", fragment.GlamourerString);

        fragment.CustomizePlusScale = await getCustomizeData.ConfigureAwait(false) ?? string.Empty;
        Brio.Log.Verbose("Customize is now: {data}", fragment.CustomizePlusScale);

        // Sync locks: Glamourer often returns nothing. Capture equipment + face from the
        // drawn character so Load MCDF can still put the right gear slots on (Penumbra paths
        // alone load as a vanilla body with holes — e.g. missing feet).
        if(string.IsNullOrEmpty(fragment.GlamourerString) && playerRelatedObject is ICharacter asChar)
        {
            try
            {
                fragment.BrioAppearanceData = await _framework.RunOnFrameworkThread(() => CaptureAppearanceSnapshot(asChar)).ConfigureAwait(false);
                Brio.Log.Info("[MCDF] Glamourer was empty/locked; saved equipment+customize fallback ({Len} chars).",
                    fragment.BrioAppearanceData?.Length ?? 0);
            }
            catch(Exception ex)
            {
                Brio.Log.Warning(ex, "[MCDF] Couldn't capture appearance fallback.");
            }
        }

        if(objectKind == ObjectKind.Pc)
        {
            var playerFragment = (fragment as CharacterDataFragmentPlayer)!;
            playerFragment.ManipulationString = manipulations;

            //    playerFragment!.HonorificData = await getHonorificTitle.ConfigureAwait(false);
            //    Brio.Log.Verbose("Honorific is now: {data}", playerFragment!.HonorificData);

            //    playerFragment!.HeelsData = await getHeelsOffset.ConfigureAwait(false);
            //    Brio.Log.Verbose("Heels is now: {heels}", playerFragment!.HeelsData);

            //    playerFragment!.MoodlesData = await _ipcManager.Moodles.GetStatusAsync(playerRelatedObject.Address).ConfigureAwait(false) ?? string.Empty;
            //    Brio.Log.Verbose("Moodles is now: {moodles}", playerFragment!.MoodlesData);

            //    playerFragment!.PetNamesData = _ipcManager.PetNames.GetLocalNames();
            //    Brio.Log.Verbose("Pet Nicknames is now: {petnames}", playerFragment!.PetNamesData);
        }

        ct.ThrowIfCancellationRequested();

        var toCompute = fragment.FileReplacements.Where(f => !f.IsFileSwap && string.IsNullOrEmpty(f.Hash)).ToArray();
        if(toCompute.Length > 0)
        {
            Brio.Log.Verbose("Getting Hashes for {amount} Files", toCompute.Length);
            var computedPaths = _fileCacheService.GetFileCachesByPaths(toCompute.Select(c => c.ResolvedPath).ToArray());
            foreach(var file in toCompute)
            {
                ct.ThrowIfCancellationRequested();
                file.Hash = computedPaths[file.ResolvedPath]?.Hash ?? string.Empty;
            }
        }

        var beforeHash = fragment.FileReplacements.Count;
        var removed = fragment.FileReplacements.RemoveWhere(f => !f.IsFileSwap && string.IsNullOrEmpty(f.Hash));
        if(removed > 0)
        {
            Brio.Log.Info("[MCDF] Dropped {amount} of {before} paths that could not be hashed (missing on disk).", removed, beforeHash);
        }
        Brio.Log.Info("[MCDF] File replacements kept for export: {kept}", fragment.FileReplacements.Count);

        ct.ThrowIfCancellationRequested();

        if(objectKind == ObjectKind.Pc)
        {
            try
            {
                await VerifyPlayerAnimationBones(boneIndices, (fragment as CharacterDataFragmentPlayer)!, ct).ConfigureAwait(false);
            }
            catch(OperationCanceledException e)
            {
                Brio.Log.Debug(e, "Cancelled during player animation verification");
                throw;
            }
            catch(Exception e)
            {
                Brio.Log.Warning(e, "Failed to verify player animations, continuing without further verification");
            }
        }

        Brio.Log.Info("Building character data for {obj} took {time}ms", objectKind, TimeSpan.FromTicks(DateTime.UtcNow.Ticks - start.Ticks).TotalMilliseconds);

        return fragment;
    }

    private async Task VerifyPlayerAnimationBones(Dictionary<string, List<ushort>>? boneIndices, CharacterDataFragmentPlayer fragment, CancellationToken ct)
    {
        if(boneIndices == null) return;

        foreach(var kvp in boneIndices)
        {
            Brio.Log.Verbose("Found {skellyname} ({idx} bone indices) on player: {bones}", kvp.Key, kvp.Value.Any() ? kvp.Value.Max() : 0, string.Join(',', kvp.Value));
        }

        if(boneIndices.All(u => u.Value.Count == 0)) return;

        int noValidationFailed = 0;
        foreach(var file in fragment.FileReplacements.Where(f => !f.IsFileSwap && f.GamePaths.First().EndsWith("pap", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            ct.ThrowIfCancellationRequested();

            var skeletonIndices = await _framework.RunOnFrameworkThread(() => GetBoneIndicesFromPap(file.Hash)).ConfigureAwait(false);
            bool validationFailed = false;
            if(skeletonIndices != null)
            {
                // 105 is the maximum vanilla skellington spoopy bone index
                if(skeletonIndices.All(k => k.Value.Max() <= 105))
                {
                    Brio.Log.Verbose("All indices of {path} are <= 105, ignoring", file.ResolvedPath);
                    continue;
                }

                Brio.Log.Verbose("Verifying bone indices for {path}, found {x} skeletons", file.ResolvedPath, skeletonIndices.Count);

                foreach(var boneCount in skeletonIndices.Select(k => k).ToList())
                {
                    if(boneCount.Value.Max() > boneIndices.SelectMany(b => b.Value).Max())
                    {
                        Brio.Log.Debug("Found more bone indices on the animation {path} skeleton {skl} (max indice {idx}) than on any player related skeleton (max indice {idx2})",
                             file.ResolvedPath, boneCount.Key, boneCount.Value.Max(), boneIndices.SelectMany(b => b.Value).Max());
                        validationFailed = true;
                        break;
                    }
                }
            }

            if(validationFailed)
            {
                noValidationFailed++;
                Brio.Log.Verbose("Removing {file} from sent file replacements and transient data", file.ResolvedPath);
                fragment.FileReplacements.Remove(file);
                foreach(var gamePath in file.GamePaths)
                {
                    _transientResourceService.RemoveTransientResource(API.Data.Enum.ObjectKind.Player, gamePath);
                }
            }
        }

        if(noValidationFailed > 0)
        {
            //_mareMediator.Publish(new NotificationMessage("Invalid Skeleton Setup",
            //    $"Your client is attempting to send {noValidationFailed} animation files with invalid bone data. Those animation files have been removed from your sent data. " +
            //    $"Verify that you are using the correct skeleton for those animation files (Check /xllog for more information).",
            //    NotificationType.Warning, TimeSpan.FromSeconds(10)));
        }
    }

    private async Task<IReadOnlyDictionary<string, string[]>> GetFileReplacementsFromPaths(HashSet<string> forwardResolve, HashSet<string> reverseResolve)
    {
        var forwardPaths = forwardResolve.ToArray();
        var reversePaths = reverseResolve.ToArray();
        Dictionary<string, List<string>> resolvedPaths = new(StringComparer.Ordinal);
        var (forward, reverse) = await _penumbraService.ResolvePathsAsync(forwardPaths, reversePaths).ConfigureAwait(false);
        for(int i = 0; i < forwardPaths.Length; i++)
        {
            var filePath = forward[i].ToLowerInvariant();
            if(resolvedPaths.TryGetValue(filePath, out var list))
            {
                list.Add(forwardPaths[i].ToLowerInvariant());
            }
            else
            {
                resolvedPaths[filePath] = [forwardPaths[i].ToLowerInvariant()];
            }
        }

        for(int i = 0; i < reversePaths.Length; i++)
        {
            var filePath = reversePaths[i].ToLowerInvariant();
            if(resolvedPaths.TryGetValue(filePath, out var list))
            {
                list.AddRange(reverse[i].Select(c => c.ToLowerInvariant()));
            }
            else
            {
                resolvedPaths[filePath] = [.. reverse[i].Select(c => c.ToLowerInvariant())];
            }
        }

        return resolvedPaths.ToDictionary(k => k.Key, k => k.Value.ToArray(), StringComparer.OrdinalIgnoreCase).AsReadOnly();
    }

    private HashSet<string> ManageSemiTransientData(API.Data.Enum.ObjectKind objectKind)
    {
        _transientResourceService.PersistTransientResources(objectKind);

        HashSet<string> pathsToResolve = new(StringComparer.Ordinal);
        foreach(var path in _transientResourceService.GetSemiTransientResources(objectKind).Where(path => !string.IsNullOrEmpty(path)))
        {
            pathsToResolve.Add(path);
        }

        return pathsToResolve;
    }

    public unsafe Dictionary<string, List<ushort>>? GetSkeletonBoneIndices(IGameObject handler)
    {
        if(handler.Address == nint.Zero) return null;
        var chara = (CharacterBase*)(((Character*)handler.Address)->GameObject.DrawObject);
        if(chara->GetModelType() != CharacterBase.ModelType.Human) return null;
        var resHandles = chara->Skeleton->SkeletonResourceHandles;
        Dictionary<string, List<ushort>> outputIndices = [];
        try
        {
            for(int i = 0; i < chara->Skeleton->PartialSkeletonCount; i++)
            {
                var handle = *(resHandles + i);
                //Brio.Log.Verbose("Iterating over SkeletonResourceHandle #{i}:{x}", i, ((nint)handle).ToString("X"));
                if((nint)handle == nint.Zero) continue;
                var curBones = handle->BoneCount;
                // this is unrealistic, the filename shouldn't ever be that long
                if(handle->FileName.Length > 1024) continue;
                var skeletonName = handle->FileName.ToString();
                if(string.IsNullOrEmpty(skeletonName)) continue;
                outputIndices[skeletonName] = new();
                for(ushort boneIdx = 0; boneIdx < curBones; boneIdx++)
                {
                    var boneName = handle->HavokSkeleton->Bones[boneIdx].Name.String;
                    if(boneName == null) continue;
                    outputIndices[skeletonName].Add((ushort)(boneIdx + 1));
                }
            }
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "Could not process skeleton data");
        }

        return (outputIndices.Count != 0 && outputIndices.Values.All(u => u.Count > 0)) ? outputIndices : null;
    }

    public unsafe Dictionary<string, List<ushort>>? GetBoneIndicesFromPap(string hash)
    {
        if(_configurationService.Configuration.MCDF.DataStorage.BonesDictionary.TryGetValue(hash, out var bones)) return bones;

        var cacheEntity = _fileCacheService.GetFileCacheByHash(hash);
        if(cacheEntity == null) return null;

        using BinaryReader reader = new BinaryReader(File.Open(cacheEntity.ResolvedFilepath, FileMode.Open, FileAccess.Read, FileShare.Read));

        // most of this shit is from vfxeditor, surely nothing will change in the pap format :copium:
        reader.ReadInt32(); // ignore
        reader.ReadInt32(); // ignore
        reader.ReadInt16(); // read 2 (num animations)
        reader.ReadInt16(); // read 2 (modelid)
        var type = reader.ReadByte();// read 1 (type)
        if(type != 0) return null; // it's not human, just ignore it, whatever

        reader.ReadByte(); // read 1 (variant)
        reader.ReadInt32(); // ignore
        var havokPosition = reader.ReadInt32();
        var footerPosition = reader.ReadInt32();
        var havokDataSize = footerPosition - havokPosition;
        reader.BaseStream.Position = havokPosition;
        var havokData = reader.ReadBytes(havokDataSize);
        if(havokData.Length <= 8) return null; // no havok data

        var output = new Dictionary<string, List<ushort>>(StringComparer.OrdinalIgnoreCase);
        var tempHavokDataPath = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()) + ".hkx";
        var tempHavokDataPathAnsi = Marshal.StringToHGlobalAnsi(tempHavokDataPath);

        try
        {
            File.WriteAllBytes(tempHavokDataPath, havokData);

            var loadoptions = stackalloc hkSerializeUtil.LoadOptions[1];
            loadoptions->TypeInfoRegistry = hkBuiltinTypeRegistry.Instance()->GetTypeInfoRegistry();
            loadoptions->ClassNameRegistry = hkBuiltinTypeRegistry.Instance()->GetClassNameRegistry();
            loadoptions->Flags = new hkFlags<hkSerializeUtil.LoadOptionBits, int>
            {
                Storage = (int)(hkSerializeUtil.LoadOptionBits.Default)
            };

            var resource = hkSerializeUtil.LoadFromFile((byte*)tempHavokDataPathAnsi, null, loadoptions);
            if(resource == null)
            {
                throw new InvalidOperationException("Resource was null after loading");
            }

            var rootLevelName = @"hkRootLevelContainer"u8;
            fixed(byte* n1 = rootLevelName)
            {
                var container = (hkRootLevelContainer*)resource->GetContentsPointer(n1, hkBuiltinTypeRegistry.Instance()->GetTypeInfoRegistry());
                var animationName = @"hkaAnimationContainer"u8;
                fixed(byte* n2 = animationName)
                {
                    var animContainer = (hkaAnimationContainer*)container->findObjectByName(n2, null);
                    for(int i = 0; i < animContainer->Bindings.Length; i++)
                    {
                        var binding = animContainer->Bindings[i].ptr;
                        var boneTransform = binding->TransformTrackToBoneIndices;
                        string name = binding->OriginalSkeletonName.String! + "_" + i;
                        output[name] = [];
                        for(int boneIdx = 0; boneIdx < boneTransform.Length; boneIdx++)
                        {
                            output[name].Add((ushort)boneTransform[boneIdx]);
                        }
                        output[name].Sort();
                    }
                }
            }
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "Could not load havok file in {path}", tempHavokDataPath);
        }
        finally
        {
            Marshal.FreeHGlobal(tempHavokDataPathAnsi);
            File.Delete(tempHavokDataPath);
        }

        _configurationService.Configuration.MCDF.DataStorage.BonesDictionary[hash] = output;
        _configurationService.Save();
        return output;
    }


    /// <summary>JSON snapshot of gear + face when Glamourer won't give a design (sync lock).</summary>
    private static string CaptureAppearanceSnapshot(ICharacter character)
    {
        var app = ActorAppearance.FromCharacter(character);
        var snap = new BrioAppearanceSnapshot
        {
            ModelCharaId = app.ModelCharaId,
            Facewear = app.Facewear,
            Equipment =
            [
                app.Equipment.Head.Value,
                app.Equipment.Top.Value,
                app.Equipment.Arms.Value,
                app.Equipment.Legs.Value,
                app.Equipment.Feet.Value,
                app.Equipment.Ear.Value,
                app.Equipment.Neck.Value,
                app.Equipment.Wrist.Value,
                app.Equipment.RFinger.Value,
                app.Equipment.LFinger.Value,
            ],
            MainHand = app.Weapons.MainHand.Value,
            OffHand = app.Weapons.OffHand.Value,
            Customize =
            [
                (byte)app.Customize.Race,
                (byte)app.Customize.Gender,
                (byte)app.Customize.BodyType,
                app.Customize.Height,
                (byte)app.Customize.Tribe,
                app.Customize.FaceType,
                app.Customize.HairStyle,
                app.Customize.HasHighlights,
                app.Customize.SkinTone,
                app.Customize.REyeColor,
                app.Customize.HairColor,
                app.Customize.HairHighlightColor,
                (byte)app.Customize.FaceFeatures,
                app.Customize.FaceFeaturesColor,
                app.Customize.Eyebrows,
                app.Customize.LEyeColor,
                app.Customize.EyeShape,
                app.Customize.NoseShape,
                app.Customize.JawShape,
                app.Customize.LipStyle,
                app.Customize.LipColor,
                app.Customize.RaceFeatureSize,
                app.Customize.RaceFeatureType,
                app.Customize.BustSize,
                app.Customize.Facepaint,
                app.Customize.FacePaintColor,
            ],
        };
        return JsonSerializer.Serialize(snap);
    }

    private static bool TryBuildAppearance(string json, ICharacter character, out ActorAppearance appearance)
    {
        appearance = ActorAppearance.FromCharacter(character);
        try
        {
            var snap = JsonSerializer.Deserialize<BrioAppearanceSnapshot>(json);
            if(snap is null || snap.Equipment is null || snap.Equipment.Length < 10)
                return false;
            appearance.ModelCharaId = snap.ModelCharaId;
            appearance.Facewear = snap.Facewear;
            appearance.Equipment.Head = new EquipmentModelId { Value = snap.Equipment[0] };
            appearance.Equipment.Top = new EquipmentModelId { Value = snap.Equipment[1] };
            appearance.Equipment.Arms = new EquipmentModelId { Value = snap.Equipment[2] };
            appearance.Equipment.Legs = new EquipmentModelId { Value = snap.Equipment[3] };
            appearance.Equipment.Feet = new EquipmentModelId { Value = snap.Equipment[4] };
            appearance.Equipment.Ear = new EquipmentModelId { Value = snap.Equipment[5] };
            appearance.Equipment.Neck = new EquipmentModelId { Value = snap.Equipment[6] };
            appearance.Equipment.Wrist = new EquipmentModelId { Value = snap.Equipment[7] };
            appearance.Equipment.RFinger = new EquipmentModelId { Value = snap.Equipment[8] };
            appearance.Equipment.LFinger = new EquipmentModelId { Value = snap.Equipment[9] };
            appearance.Weapons.MainHand = new WeaponModelId { Value = snap.MainHand };
            appearance.Weapons.OffHand = new WeaponModelId { Value = snap.OffHand };
            if(snap.Customize is { Length: >= 26 })
            {
                appearance.Customize.Race = (Races)snap.Customize[0];
                appearance.Customize.Gender = (Genders)snap.Customize[1];
                appearance.Customize.BodyType = (BodyTypes)snap.Customize[2];
                appearance.Customize.Height = snap.Customize[3];
                appearance.Customize.Tribe = (Tribes)snap.Customize[4];
                appearance.Customize.FaceType = snap.Customize[5];
                appearance.Customize.HairStyle = snap.Customize[6];
                appearance.Customize.HasHighlights = snap.Customize[7];
                appearance.Customize.SkinTone = snap.Customize[8];
                appearance.Customize.REyeColor = snap.Customize[9];
                appearance.Customize.HairColor = snap.Customize[10];
                appearance.Customize.HairHighlightColor = snap.Customize[11];
                appearance.Customize.FaceFeatures = (FacialFeature)snap.Customize[12];
                appearance.Customize.FaceFeaturesColor = snap.Customize[13];
                appearance.Customize.Eyebrows = snap.Customize[14];
                appearance.Customize.LEyeColor = snap.Customize[15];
                appearance.Customize.EyeShape = snap.Customize[16];
                appearance.Customize.NoseShape = snap.Customize[17];
                appearance.Customize.JawShape = snap.Customize[18];
                appearance.Customize.LipStyle = snap.Customize[19];
                appearance.Customize.LipColor = snap.Customize[20];
                appearance.Customize.RaceFeatureSize = snap.Customize[21];
                appearance.Customize.RaceFeatureType = snap.Customize[22];
                appearance.Customize.BustSize = snap.Customize[23];
                appearance.Customize.Facepaint = snap.Customize[24];
                appearance.Customize.FacePaintColor = snap.Customize[25];
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private sealed class BrioAppearanceSnapshot
    {
        public int ModelCharaId { get; set; }
        public ushort Facewear { get; set; }
        public ulong[] Equipment { get; set; } = [];
        public ulong MainHand { get; set; }
        public ulong OffHand { get; set; }
        public byte[] Customize { get; set; } = [];
    }

    public void Dispose()
    {
        _gPoseService.OnGPoseStateChange -= OnGPoseStateChange;

        GC.SuppressFinalize(this);
    }
}

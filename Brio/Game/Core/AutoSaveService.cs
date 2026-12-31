using Brio.Capabilities.Posing;
using Brio.Config;
using Brio.Game.GPose;
using Brio.MCDF.Game.Services;
using Brio.Resources;
using Brio.Services;
using Brio.Services.MediatorMessages;
using Brio.Services.Models;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Timers;
using System.Threading.Tasks;

namespace Brio.Game.Core;

public record class AutoSaveEntry
{
    public required string FolderPath { get; init; }
    public required string DisplayName { get; init; }

    public required bool HasPoses { get; init; }
    public required int PoseCount { get; init; }

    public required DateTime SavedAt { get; init; }
    /// <summary>Worked out while you look at it: it stood still as long as the window was open.</summary>
    public string SavedAtDelta
    {
        get
        {
            var timeDelta = DateTime.Now - SavedAt;
            var savedAt = string.Empty;
            if(timeDelta.TotalSeconds < 60)
                savedAt = $"{(int)timeDelta.TotalSeconds}s ago";
            else if(timeDelta.TotalMinutes < 60)
                savedAt = $"{(int)timeDelta.TotalMinutes}m {timeDelta.Seconds}s ago";
            else if(timeDelta.TotalHours < 24)
                savedAt = $"{(int)timeDelta.TotalHours}h {timeDelta.Minutes}m ago";
            else
                savedAt = $"{(int)timeDelta.TotalDays}d {timeDelta.Hours}h ago";
            return savedAt;
        }
    }

    public string BrioSavePath => Path.Combine(FolderPath, "SceneAutoSave.brioautosave");
    public bool IsValid => File.Exists(BrioSavePath);
}

public record class AutoSavePoseEntry
{
    public required string ActorName { get; init; }
    public required string FilePath { get; init; }

    public bool IsCompanion => ActorName.EndsWith("-Companion", StringComparison.OrdinalIgnoreCase);
}

public class AutoSaveService : MediatorSubscriberBase, IDisposable
{
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly IFramework _framework;
    private readonly SceneService _sceneService;
    private readonly MCDFService _mCDFService;
    private readonly Mediator _mediator;
    private readonly GPoseService _gPoseService;

    public bool IsEnabled { get; set; } = true;

    /// <summary>When the last auto-save landed (null: none yet this time).</summary>
    public DateTime? LastSaved { get; private set; }

    private readonly IAddonLifecycle _addonLifecycle;

    public AutoSaveService(IDalamudPluginInterface pluginInterface, IFramework framework, GPoseService gPoseService, Mediator mediator, SceneService sceneService, MCDFService mCDFService, IAddonLifecycle addonLifecycle) : base(mediator)
    {
        _addonLifecycle = addonLifecycle;
        // BillyBrio: one more save the moment the game asks "End group pose?" (the scene still
        // exists then), so the last minute of work isn't lost when you leave GPose.
        _addonLifecycle.RegisterListener(Dalamud.Game.Addon.Lifecycle.AddonEvent.PostSetup, "SelectYesno", OnConfirmationOpened);
        _pluginInterface = pluginInterface;
        _framework = framework;
        _sceneService = sceneService;
        _mCDFService = mCDFService;
        _mediator = mediator;
        _gPoseService = gPoseService;

        if(_gPoseService.IsGPosing)
            Start();

        _mediator.Subscribe<GposeEndMessage>(this, _ => OnGPoseStateChange(false));
        _mediator.Subscribe<GposeStartMessage>(this, _ => OnGPoseStateChange(true));
    }

    private Timer? _timer = null;
    private string AutoSaveFolder => Path.Combine(_pluginInterface.GetPluginConfigDirectory(), "Data", "AutoSaves");

    // You can type any number into those sliders (Ctrl+click): 0 seconds would stop auto-saving, and keeping 0 would delete them all.
    private static TimeSpan Every => TimeSpan.FromSeconds(Math.Clamp(ConfigurationService.Instance.Configuration.AutoSave.AutoSaveInterval, 15, 3600));
    private static int Keep => Math.Max(3, ConfigurationService.Instance.Configuration.AutoSave.MaxAutoSaves);

    public void Start()
    {
        _timer?.Dispose();

        if(!Directory.Exists(AutoSaveFolder))
        {
            Directory.CreateDirectory(AutoSaveFolder);
        }

        _timer = new Timer(Every);
        _timer.Elapsed += OnElapsed;

        _timer.Start();
    }

    public void Stop()
    {
        _timer?.Stop();

        Brio.Log.Verbose($"AutoSave: Stop");

        // After the save that may still be on its way (one is made as you leave): cleaning first left that one behind.
        // In the background, so leaving GPose doesn't wait for the disk.
        bool all = ConfigurationService.Instance.Configuration.AutoSave.CleanAutoSaveOnLeavingGpose;
        _writing = (_writing ?? System.Threading.Tasks.Task.CompletedTask).ContinueWith(_ =>
        {
            lock(_disk)
            {
                if(all)
                    CleanAllSaves();
                else
                    CleanOldSaves();
            }
        }, System.Threading.Tasks.TaskScheduler.Default);
    }

    private DateTime _lastConfirmSave = DateTime.MinValue;

    private void OnConfirmationOpened(Dalamud.Game.Addon.Lifecycle.AddonEvent type, Dalamud.Game.Addon.Lifecycle.AddonArgTypes.AddonArgs args)
    {
        // (Also with the auto-save list open: the list doesn't change, but leaving still keeps your work.)
        if(!_gPoseService.IsGPosing || _sceneService.IsLoading || global::Brio.Game.World.FlatBackgroundRenderer.IsCapturing)
            return;
        if(DateTime.Now - _lastConfirmSave < TimeSpan.FromSeconds(10))
            return;
        _lastConfirmSave = DateTime.Now;
        Brio.Log.Info("[BillyBrio] A question popped up in GPose (like \"End group pose?\"): auto-saving the scene first.");
        AutoSave();
    }

    private void OnElapsed(object? sender, ElapsedEventArgs e)
    {
        if(IsEnabled && _gPoseService.IsGPosing)
        {
            _framework.RunOnFrameworkThread(AutoSaveWhenFree);
        }
    }

    private bool _waitingToSave;
    private long _comparingSince;
    private static bool Configured => ConfigurationService.Instance.Configuration.AutoSave.AutoSaveSystemEnabled;

    // BillyBrio: not in the middle of a screenshot or clip. Saving takes a moment, which would show as a hitch.
    private void AutoSaveWhenFree()
    {
        if(!_gPoseService.IsGPosing)
        {
            _waitingToSave = false;
            return;
        }
        // Nor while a scene is loading: that would keep only the half that has arrived.
        // Nor in the middle of comparing before and now: saving ends that. (After two minutes the save goes first.)
        bool comparing = Configured && global::Brio.Core.BeforeView.AnyOpen;
        if(!comparing)
            _comparingSince = 0;
        else if(_comparingSince == 0)
            _comparingSince = Environment.TickCount64;
        comparing &= Environment.TickCount64 - _comparingSince < 120_000;
        if(comparing || global::Brio.Game.World.FlatBackgroundRenderer.IsCapturing || _sceneService.IsLoading || _mCDFService.IsApplyingMCDF)
        {
            if(_waitingToSave)
                return;
            _waitingToSave = true;
            _ = _framework.RunOnTick(() => { _waitingToSave = false; AutoSaveWhenFree(); }, TimeSpan.FromSeconds(3));
            return;
        }
        AutoSave();
    }

    private void AutoSave()
    {
        if(!_gPoseService.IsGPosing)
            return; // you left while it was waiting: everything's gone, and an empty save would push out a good one
        if(Configured && global::Brio.Core.BeforeView.EndAll()) // (with auto-save off it still ended your comparing, once a minute)
        {
            _ = _framework.RunOnTick(AutoSave, delayTicks: 4);
            return;
        }

        Update();

        if(ConfigurationService.Instance.Configuration.AutoSave.AutoSaveSystemEnabled)
        {
            if(_mCDFService.IsApplyingMCDF)
            {
                // A copy may be applying its look when the confirmation dialog opens.
                AutoSaveWhenFree();
                return;
            }

            try
            {
                var scene = _sceneService.CaptureScene();

                var path = Path.Combine(AutoSaveFolder, $"autosave-{DateTime.Now:yyyy-MM-dd-HH-mm-ss-fffffff}");
                var saved = SceneFiles.SaveAsync(_sceneService, scene, Path.Combine(path, "SceneAutoSave.brioautosave"), auto: true);

                // Only the reading has to happen here. Writing waits for the disk, and that was a hitch in the game.
                bool poses = ConfigurationService.Instance.Configuration.AutoSave.AutoSaveIndividualPoses;
                _writing = (_writing ?? System.Threading.Tasks.Task.CompletedTask).ContinueWith(
                    _ => WriteSave(scene, saved, path, poses), System.Threading.Tasks.TaskScheduler.Default).Unwrap();
            }
            catch(Exception ex)
            {
                Brio.Log.Error(ex, "Exception AutoSaving!");
            }
        }
    }

    private readonly System.Threading.Lock _disk = new();
    private System.Threading.Tasks.Task? _writing;

    private async Task WriteSave(BrioScene scene, Task saved, string path, bool poses)
    {
        try
        {
            await saved.ConfigureAwait(false);
            lock(_disk)
            {
                try
                {
                    if(poses) SavePoses(scene, path);
                }
                catch(Exception ex)
                {
                    Brio.Log.Warning(ex, "Scene saved but some individual poses could not be written.");
                }
                CleanOldSaves();
            }
            Brio.Log.Verbose("AutoSaved!");
            _ = _framework.RunOnFrameworkThread(() => LastSaved = DateTime.Now);
        }
        catch(Exception ex)
        {
            Brio.Log.Error(ex, "Exception AutoSaving!");
        }
    }

    internal static string UniquePoseName(HashSet<string> taken, string plain)
    {
        string name = plain;
        for(int n = 2; !taken.Add(name); n++) name = $"{plain} ({n})";
        return name + ".pose";
    }

    private static void SavePoses(BrioScene scene, string path)
    {
        var poses = Directory.CreateDirectory(Path.Combine(path, "Poses")).FullName;
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var actor in scene.Actors)
        {
            var name = global::Brio.Core.SafeFile.Name(actor.FriendlyName, "Actor");
            ResourceProvider.Instance.SaveFileDocument(Path.Combine(poses, UniquePoseName(taken, name)), actor.PoseFile);
            if(actor.HasChild && actor.Child?.PoseFile != null)
                ResourceProvider.Instance.SaveFileDocument(Path.Combine(poses, UniquePoseName(taken, name + "-Companion")), actor.Child.PoseFile);
        }
    }

    // One that can't be deleted (open somewhere, say) doesn't keep the rest from going.
    private static void Delete(DirectoryInfo folder)
    {
        try { SceneFiles.RemoveFolder(folder.FullName, auto: true); }
        catch(Exception ex) { Brio.Log.Warning(ex, "Couldn't delete an old auto-save."); }
    }

    internal void Update()
    {
        var timeInterval = Every.TotalMilliseconds;
        if(_timer is not null && _timer.Interval != timeInterval)
        {
            _timer.Interval = timeInterval;
        }
    }

    public IReadOnlyList<AutoSaveEntry> GetAutoSaves()
    {
        if(Directory.Exists(AutoSaveFolder) == false)
            return [];

        return [.. Directory.EnumerateDirectories(AutoSaveFolder, "autosave-*").Where(d => File.Exists(Path.Combine(d, "SceneAutoSave.brioautosave")))
            .Select(d => new DirectoryInfo(d))
            .OrderByDescending(d => d.LastWriteTime)
            .Select(d =>
            {
                var posesPath = Path.Combine(d.FullName, "Poses");

                bool hasPoses = Directory.Exists(posesPath);
                int poseCount = hasPoses
                    ? Directory.EnumerateFiles(posesPath, "*.pose").Count()
                    : 0;


                return new AutoSaveEntry
                {
                    FolderPath = d.FullName,
                    DisplayName = $"Auto-Save {d.LastWriteTime:g}",
                    SavedAt = d.LastWriteTime,
                    HasPoses = hasPoses,
                    PoseCount = poseCount
                };
            })];
    }

    public void LoadAutoSave(AutoSaveEntry entry, bool destroyAll = true, bool useRelativeLightPositions = true, bool useRelativeWorldObjectPositions = true, SceneImportOptions importOptions = SceneImportOptions.All)
    {
        try
        {
            var result = _sceneService.Deserialize(File.ReadAllBytes(entry.BrioSavePath));
            SceneFiles.Resolve(result, entry.BrioSavePath);
            _sceneService.ImportScene(result, destroyAll, useRelativeLightPositions, useRelativeWorldObjectPositions, importOptions);
        }
        catch(Exception ex)
        {
            Brio.NotifyError("Brio AutoSave was corrupted!");
            Brio.Log.Error(ex, "Exception while loading an AutoSave!");
        }
    }

    public void LoadPoseOnActor(AutoSavePoseEntry poseEntry, PosingCapability capability)
    {
        capability.ImportPose(poseEntry.FilePath);
    }

    public IReadOnlyList<AutoSavePoseEntry> GetAllAutoSavePoses(AutoSaveEntry entry)
    {
        var posesPath = Path.Combine(entry.FolderPath, "Poses");
        if(Directory.Exists(posesPath) == false)
            return [];

        return [.. Directory.EnumerateFiles(posesPath, "*.pose")
            .OrderBy(f => f)
            .Select(f => new AutoSavePoseEntry
            {
                ActorName = Path.GetFileNameWithoutExtension(f),
                FilePath = f
            })];
    }

    public void CleanOldSaves()
    {
        if(!Directory.Exists(AutoSaveFolder))
            return;

        try
        {
            var saveFolders = Directory.EnumerateDirectories(AutoSaveFolder, "autosave-*").Where(d => File.Exists(Path.Combine(d, "SceneAutoSave.brioautosave")))
                                 .Select(d => new DirectoryInfo(d))
                                 .OrderByDescending(d => d.LastWriteTime)
                                 .ToList();

            // Keep the newest files and delete the rest
            var foldersToDelete = saveFolders.Skip(Keep);

            foreach(var folder in foldersToDelete)
            {
                Delete(folder);
            }

            // Saves that were never finished (the game crashed in the middle). They aren't in your list, so nothing ever took them away.
            foreach(var folder in Directory.EnumerateDirectories(AutoSaveFolder, "autosave-*").Select(d => new DirectoryInfo(d)).ToList())
                if(!File.Exists(Path.Combine(folder.FullName, "SceneAutoSave.brioautosave")) && DateTime.Now - folder.LastWriteTime > TimeSpan.FromDays(1))
                    Delete(folder);
        }
        catch(Exception ex)
        {
            Brio.Log.Error(ex, "Exception While Cleaning old AutoSaves!");
        }
    }

    public void CleanAllSaves()
    {
        if(!Directory.Exists(AutoSaveFolder))
            return;

        try
        {
            var saveFolders = Directory.EnumerateDirectories(AutoSaveFolder, "autosave-*").Where(d => File.Exists(Path.Combine(d, "SceneAutoSave.brioautosave")))
                                 .Select(d => new DirectoryInfo(d))
                                 .ToList();

            foreach(var folder in saveFolders)
            {
                Delete(folder);
            }
        }
        catch(Exception ex)
        {
            Brio.Log.Error(ex, "Exception While Cleaning all AutoSaves!");
        }
    }

    private void OnGPoseStateChange(bool newState)
    {
        if(newState)
        {
            Brio.Log.Verbose($"AutoSave: GPoseStateChange Start");
            Start();
        }
        else
        {
            Brio.Log.Verbose($"AutoSave: GPoseStateChange Stop");
            Stop();
        }
    }

    public override void Dispose()
    {
        base.Dispose();
        _addonLifecycle.UnregisterListener(Dalamud.Game.Addon.Lifecycle.AddonEvent.PostSetup, "SelectYesno", OnConfirmationOpened);

        // Only the timer. BillyBrio updating or restarting isn't leaving GPose, so your auto-saves stay.
        _timer?.Stop();
        _timer?.Dispose();
        try { _writing?.Wait(3000); } catch { } // let the last one land

        GC.SuppressFinalize(this);
    }
}

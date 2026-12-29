using Brio.Config;
using Brio.Game.GPose;
using Brio.MCDF.Game.Services;
using Brio.Services;
using Brio.Services.MediatorMessages;
using Dalamud.Plugin.Services;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime;
using System.Threading.Tasks;

namespace Brio.Game.Core;

/// <summary>
/// BillyBrio: tidies up after GPose and after actors are destroyed.
/// Removes leftover temporary Penumbra collections and MCDF temp files, then gives
/// back the memory BillyBrio itself was holding (big MCDF reads stay in memory otherwise).
/// It can't make the game unload textures it still has cached: a zone change or restart does that.
/// </summary>
public class CleanupService : MediatorSubscriberBase
{
    private readonly GPoseService _gPoseService;
    private readonly ConfigurationService _configurationService;
    private readonly IFramework _framework;

    private readonly Stopwatch _sinceRequest = new();
    private bool _fullPending;
    private bool _lightPending;

    public static CleanupService? Instance { get; private set; }

    public CleanupService(Mediator mediator, GPoseService gPoseService, ConfigurationService configurationService, IFramework framework) : base(mediator)
    {
        _gPoseService = gPoseService;
        _configurationService = configurationService;
        _framework = framework;

        _gPoseService.OnGPoseStateChange += OnGPoseStateChange;
        Mediator.Subscribe<ActorDespawnedMessage>(this, _ => Request(full: false));
        _framework.Update += OnUpdate;
        Instance = this;
    }

    private void OnGPoseStateChange(bool inGPose)
    {
        if(!inGPose)
            Request(full: true);
        else
            _fullPending = false; // back already: what's loaded from here on is in use. It's all tidied up when you leave again.
    }

    /// <summary>full = after leaving GPose (also removes leftover Penumbra collections and temp files).</summary>
    public void Request(bool full)
    {
        if(!_configurationService.Configuration.Interface.CleanUpAfterGPose)
            return;

        if(full)
            _fullPending = true;
        else
            _lightPending = true;
        _sinceRequest.Restart(); // wait until things have been quiet for a few seconds
    }

    private void OnUpdate(IFramework framework)
    {
        if((!_fullPending && !_lightPending) || _sinceRequest.Elapsed.TotalSeconds < 4)
            return;

        var mcdf = MCDFService.Instance;
        if((mcdf is not null && (mcdf.IsApplyingMCDF || mcdf.IsSavingMCDF)) || CopySnapshots.AnyPending)
        {
            _sinceRequest.Restart(); // never while an MCDF is loading or saving (the auto-save you leave with still reads the temp files)
            return;
        }

        bool full = _fullPending;
        _fullPending = _lightPending = false;
        _ = Task.Run(() => RunAsync(full));
    }

    public async Task RunAsync(bool full)
    {
        // In GPose those collections and files are what your MCDF people are wearing. ("Clean up now" took their looks away.)
        full &= !_gPoseService.IsGPosing && !CopySnapshots.AnyPending;
        try
        {
            long before = GC.GetTotalMemory(false);
            int collections = 0, files = 0;
            var mcdf = MCDFService.Instance;

            if(full && mcdf is not null)
            {
                foreach(var id in mcdf.OpenTempCollections.Keys.ToArray())
                {
                    if(!mcdf.OpenTempCollections.TryRemove(id, out _))
                        continue;
                    try
                    {
                        await mcdf.Penumbra.RemoveTemporaryCollectionAsync(Guid.Empty, id).ConfigureAwait(false);
                        collections++;
                    }
                    catch(Exception ex)
                    {
                        Brio.Log.Debug(ex, "[Cleanup] Couldn't remove a temporary Penumbra collection.");
                    }
                }

                try
                {
                    var folder = mcdf.TempFolder;
                    if(Directory.Exists(folder))
                    {
                        foreach(var file in Directory.EnumerateFiles(folder, "brio_*.tmp").Concat(Directory.EnumerateFiles(folder, "*.mcdf.tmp")))
                        {
                            try { File.Delete(file); files++; }
                            catch { /* still in use: next time */ }
                        }
                    }
                }
                catch(Exception ex)
                {
                    Brio.Log.Debug(ex, "[Cleanup] Couldn't tidy the MCDF temp folder.");
                }
            }

            // Give back BillyBrio's own memory, including big one-off buffers.
            // (Dalamud and every plugin share this memory, so the full squeeze only runs after GPose,
            // where a short hitch doesn't matter. After destroying actors it's a gentle one.)
            if(full)
            {
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                GC.Collect();
            }
            else
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);
            }

            long after = GC.GetTotalMemory(false);
            Brio.Log.Info($"[Cleanup] {(full ? "After GPose" : "After destroying")}: freed {Math.Max(0, before - after) / (1024 * 1024)} MB of BillyBrio memory"
                + (full ? $", removed {collections} leftover Penumbra collection(s) and {files} temp file(s)." : "."));
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "[Cleanup] Cleanup failed.");
        }
    }

    public override void Dispose()
    {
        _framework.Update -= OnUpdate;
        _gPoseService.OnGPoseStateChange -= OnGPoseStateChange;
        base.Dispose();
    }
}

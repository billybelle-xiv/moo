using Brio.Config;
using Brio.MCDF.API.Data;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Brio.MCDF.Game.Services;

/// <summary>One durable MCDF per Nearby Player or Yoink copy, shared by every save of that actor.</summary>
internal static class CopySnapshots
{
    private static readonly ConcurrentDictionary<nint, string> Copies = new();
    private static readonly ConcurrentDictionary<string, Task> Pending = new(StringComparer.OrdinalIgnoreCase);
    private static readonly SemaphoreSlim Writer = new(1, 1);

    public static string? PathFor(nint address) => Copies.TryGetValue(address, out var path) ? path : null;
    public static void Forget(nint address) => Copies.TryRemove(address, out _);
    public static void Clear() => Copies.Clear();
    public static Task WaitForWrite(string path) => Pending.TryGetValue(path, out var task) ? task : Task.CompletedTask;

    // Called on the framework thread as soon as the copy exists. Scene capture can
    // serialize this unique destination even during a long write or a queued export.
    public static Task Start(IPlayerCharacter? source, ICharacter copy, string name, Task<CharacterData?> dressed)
    {
        if(ConfigurationService.Instance?.Configuration.Interface.SaveNearbyPlayerMcdfs != true)
            return Task.CompletedTask;

        try
        {
            var path = NewPath(name);
            var address = copy.Address;
            Copies[address] = path;
            var saving = SaveAsync(source, copy, address, name, path, dressed);
            Track(path, saving);
            return saving;
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "[MCDF] Couldn't start scene snapshot.");
            Brio.NotifyError($"Couldn't start saving {name}'s look for scenes.");
            return Task.CompletedTask;
        }
    }

    internal static string NewPath(string name)
    {
        var safe = string.Concat(name.Take(64).Select(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' or '\'' ? c : '_')).Trim();
        return Path.Combine(InterfaceConfiguration.ResolveMcdfSaveFolder(),
            $"{safe} {DateTime.Now:yyyy-MM-dd HH-mm-ss} {Guid.NewGuid():N}.mcdf");
    }

    internal static void Track(string path, Task saving)
    {
        Pending[path] = saving;
        _ = saving.ContinueWith(done => Pending.TryRemove(new(path, done)), TaskScheduler.Default);
    }

    private static async Task SaveAsync(IPlayerCharacter? source, ICharacter copy, nint address, string name, string path, Task<CharacterData?> dressed)
    {
        try
        {
            if(MCDFService.Instance is not { } mcdf || !Brio.TryGetService<IFramework>(out var framework)
                || !Brio.TryGetService<IObjectTable>(out var objects))
                throw new InvalidOperationException("MCDF services unavailable.");

            var index = copy.ObjectIndex;
            var sourceIndex = source?.ObjectIndex ?? 0;
            var sourceId = source?.GameObjectId;
            MareCaptureResult? package = null;
            if(source != null && Brio.TryGetService<MareCaptureService>(out var mare))
            {
                // Take the pair data now, before hiding the source or waiting on other copies.
                package = await mare.CaptureAsync(source, preview: false).ConfigureAwait(false);
                for(int retry = 0; package is { Complete: false } && retry < 6; retry++)
                {
                    await Task.Delay(TimeSpan.FromSeconds(Math.Min(2 << retry, 10))).ConfigureAwait(false);
                    var next = await framework.RunOnTick(async () =>
                    {
                        if(objects[sourceIndex] is not IPlayerCharacter player || player.GameObjectId != sourceId
                            || player.Address != source.Address || PathFor(address) != path)
                            return null;
                        return await mare.CaptureAsync(player, preview: false).ConfigureAwait(false);
                    }).ConfigureAwait(false);
                    if(next == null)
                        break;
                    package = next;
                }
            }
            if(package is { Complete: false })
            {
                Brio.NotifyError($"{name}'s scene MCDF couldn't be saved. {package.SkippedCount} files unavailable.");
                return;
            }

            bool needsActor = string.IsNullOrEmpty(package?.GlamourerString);
            CharacterData? data = needsActor ? await dressed.ConfigureAwait(false) : new();

            await Writer.WaitAsync().ConfigureAwait(false);
            try
            {
                if(data == null)
                {
                    data = await framework.RunOnTick(async () =>
                    {
                        if(PathFor(address) != path || objects[index] is not ICharacter actor || actor.Address != address)
                            return null;
                        var snapshot = await mcdf.CreatePlayerData(actor, keepAllEffects: true);
                        if(snapshot != null)
                            return snapshot;
                        if(source == null || objects[sourceIndex] is not IPlayerCharacter player
                            || player.GameObjectId != sourceId || player.Address != source.Address)
                            return null;
                        return await mcdf.CreatePlayerData(player, keepAllEffects: true);
                    }).ConfigureAwait(false);
                }
                if(data == null)
                    throw new InvalidOperationException("The copy is no longer available.");
                package?.ApplyTo(data);
                if(string.IsNullOrEmpty(data.BrioAppearanceData)
                    && (!data.GlamourerData.TryGetValue(API.Data.Enum.ObjectKind.Player, out var design) || string.IsNullOrEmpty(design)))
                    throw new InvalidOperationException("No appearance was captured.");

                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if(!await mcdf.WriteCharacterDataToFileAsync(data, $"{name} (saved by BillyBrio)", path, scene: true).ConfigureAwait(false))
                    throw new IOException("Failed to write scene snapshot.");
            }
            finally
            {
                Writer.Release();
            }
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "[MCDF] Scene snapshot failed.");
            Brio.NotifyError($"Couldn't save {name}'s look for scenes.");
        }
    }
}

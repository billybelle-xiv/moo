using Brio.MCDF.API.Data;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;

namespace Brio.MCDF.Game.Services;

/// <summary>
/// Pulls a full character package from MareSempiterne (or compatible forks) via reflection,
/// the same approach Snappy uses. Returns null if Mare isn't loaded or has no data for the target.
/// </summary>
public class MareCaptureService
{
    private readonly IDalamudPluginInterface _pluginInterface;

    // Most popular first (user preference).
    private static readonly string[] PluginKeys =
    [
        "PlayerSync",
        "LightlessSync",
        "Snowcloak",
        "Sundouleia",
        "MareSempiterne",
        "LaciSynchroni",
        "MareSynchronos",
    ];

    public MareCaptureService(IDalamudPluginInterface pluginInterface)
    {
        _pluginInterface = pluginInterface;
    }

    private sealed record Replacement(string Hash, string DataHash, string Swap, string[] Paths);

    // Capture player and pair information on the framework thread. Only cache lookups
    // and filesystem work run in the background. Browsing and saving use the same resolver.
    internal Task<MareCaptureResult?> CaptureAsync(IGameObject target, bool preview)
    {
        var installed = _pluginInterface.InstalledPlugins;
        foreach(var key in PluginKeys)
        {
            if(!installed.Any(p => p.IsLoaded && (Normalize(p.InternalName) == key || Normalize(p.Name) == key)))
                continue;
            try
            {
                var data = FindCharacterData(key, target, out var cache, out var redirects);
                if(data is null || GetProperty(data, "FileReplacements") is not { } replacements
                    || PlayerFiles(replacements) is not { } entries)
                    continue;

                var files = new List<Replacement>();
                foreach(var entry in entries)
                {
                    if(entry is null)
                        throw new InvalidOperationException("Empty sync file entry.");
                    var hash = GetStringProp(entry, "Hash");
                    var dataHash = GetStringProp(entry, "DataHash");
                    var alternate = ActiveAlternate(redirects, hash);
                    // A compressed texture has its own content ID. Never label those
                    // bytes with the original hash or require both variants.
                    files.Add(new Replacement(alternate ?? hash, alternate == null ? dataHash : "",
                        GetStringProp(entry, "FileSwapPath"), [.. GetStringList(GetProperty(entry, "GamePaths"))]));
                }
                if(files.Count == 0)
                    continue;

                var result = new MareCaptureResult { Provider = key == "MareSempiterne" ? "PlayerSync" : key };
                if(!preview)
                {
                    result.GlamourerString = GetDataAsString(data, "GlamourerData", "GlamourerString") ?? "";
                    result.ManipulationString = GetDataAsString(data, "ManipulationData", "ManipulationString") ?? "";
                    result.CustomizePlusString = GetDataAsString(data, "CustomizePlusData", "CustomizePlusScale") ?? "";
                }

                // Snapshot the collection ID on the framework thread, never retain
                // a live game object in a background cache job.
                Guid? collection = null;
                Brio.TryGetService<global::Brio.IPC.PenumbraService>(out var penumbra);
                try { collection = penumbra?.GetCollectionGuidForObject(target); }
                catch(Exception) { /* PlayerSync's cache is still usable. */ }
                var folder = cache == null ? "" : GetStringProp(cache, "CacheFolder");
                return Task.Run<MareCaptureResult?>(async () =>
                {
                    var hashes = files.Where(f => f.Swap.Length == 0)
                        .SelectMany(f => new[] { f.Hash, f.DataHash }).Where(h => h.Length > 0)
                        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    async Task<Dictionary<string, string>> ActiveFiles(string[] missingHashes)
                    {
                        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        if(collection is not Guid id || penumbra == null)
                            return found;
                        var wanted = missingHashes.ToHashSet(StringComparer.OrdinalIgnoreCase);
                        var candidates = files.Where(f => f.Swap.Length == 0 && (wanted.Contains(f.Hash) || wanted.Contains(f.DataHash)))
                            .SelectMany(f => f.Paths.Select(path => (File: f, Path: path))).ToArray();
                        try
                        {
                            var resolved = await penumbra.ResolveCollectionFiles(id, candidates.Select(c => c.Path).ToArray()).ConfigureAwait(false);
                            if(resolved?.Length == candidates.Length)
                            {
                                for(int i = 0; i < candidates.Length; i++)
                                {
                                    var file = candidates[i].File;
                                    foreach(var hash in new[] { file.Hash, file.DataHash })
                                        if(wanted.Contains(hash) && !found.ContainsKey(hash) && SyncFileResolver.MatchesFile(resolved[i], hash))
                                            found[hash] = resolved[i];
                                }
                            }
                        }
                        catch(Exception) { /* Fall back to the remaining cache lookups. */ }
                        return found;
                    }

                    var paths = cache == null ? await ActiveFiles(hashes).ConfigureAwait(false)
                        : await new SyncFileResolver(cache).ResolveAsync(hashes, ActiveFiles).ConfigureAwait(false);
                    var missing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach(var file in files)
                    {
                        var hash = file.Hash.Length > 0 ? file.Hash : file.DataHash;
                        var path = file.Swap;
                        if(path.Length == 0)
                        {
                            path = paths.GetValueOrDefault(file.Hash);
                            if(path == null && paths.TryGetValue(file.DataHash, out path))
                                hash = file.DataHash;
                            path ??= SyncFileResolver.FindCachedFile(folder, file.Hash, file.Paths);
                            if(path == null && file.DataHash.Length > 0)
                            {
                                path = SyncFileResolver.FindCachedFile(folder, file.DataHash, file.Paths);
                                if(path != null) hash = file.DataHash;
                            }
                            if(string.IsNullOrEmpty(path) || hash.Length == 0)
                            {
                                if(hash.Length > 0)
                                    missing.Add(hash);
                                else
                                    result.InvalidCount++;
                                continue;
                            }
                            result.HashToPath[hash] = path;
                        }
                        else
                            hash = string.Empty;

                        if(file.Paths.Length == 0)
                        {
                            result.InvalidCount++;
                            continue;
                        }
                        result.FileReplacements.Add(new FileReplacement(file.Paths, path) { Hash = hash });
                    }
                    // A file can serve multiple game paths. Count it once, but never
                    // allow an unresolved reference to be silently omitted.
                    result.InvalidCount += missing.RemoveWhere(result.HashToPath.ContainsKey);
                    result.MissingCount = missing.Count;
                    if(!preview)
                        Brio.Log.Info("[MCDF] {plugin}: resolved {count} replacements, missing {missing}",
                            key, result.FileReplacements.Count, result.SkippedCount);
                    return result;
                });
            }
            catch(Exception ex)
            {
                if(!preview)
                    Brio.Log.Warning(ex, "[MCDF] Could not read {plugin} pair data", key);
            }
        }
        return Task.FromResult<MareCaptureResult?>(null);
    }

    internal static string? ActiveAlternate(IDictionary<string, string>? redirects, string hash)
    {
        if(redirects == null || hash.Length == 0)
            return null;
        if(!redirects.TryGetValue(hash, out var alternate)
            && !redirects.TryGetValue(hash.ToUpperInvariant(), out alternate)
            && !redirects.TryGetValue(hash.ToLowerInvariant(), out alternate))
            return null;
        return alternate is { Length: 40 or 64 } && alternate.All(Uri.IsHexDigit) ? alternate : null;
    }

    // Refresh the inexpensive online roster separately from the file checks.
    // A crowded area should not put a synced player behind every unpaired PC.
    internal HashSet<nint> OnlineAddresses()
    {
        var addresses = new HashSet<nint>();
        try
        {
            var plugin = FindLoadedPlugin("PlayerSync") ?? FindLoadedPlugin("MareSempiterne");
            if(plugin != null && GetServiceProvider(plugin) is { } services
                && GetService(services, plugin, "PlayerSync", "PlayerData.Pairs.PairManager") is { } manager
                && InvokeMethod(manager, "GetOnlineUserPairs") is { } online)
            {
                foreach(var pair in EnumeratePairs(online))
                    if(GetProperty(pair, "Address") is nint address && address != 0)
                        addresses.Add(address);
            }
        }
        catch(Exception) { /* Ordinary per-player lookup remains available. */ }
        return addresses;
    }

    private object? FindCharacterData(string pluginKey, IGameObject target, out object? fileCache, out IDictionary<string, string>? redirects)
    {
        redirects = null;
        fileCache = null;
        var plugin = FindLoadedPlugin(pluginKey);
        if(plugin is null)
            return null;
        var serviceProvider = GetServiceProvider(plugin);
        if(serviceProvider is null)
            return null;

        var pairManager = GetService(serviceProvider, plugin, pluginKey, "PlayerData.Pairs.PairManager")
                          ?? GetService(serviceProvider, plugin, pluginKey, "Pairs.PairManager")
                          ?? GetService(serviceProvider, plugin, pluginKey, "Pairs.SundesmoManager");
        fileCache = GetService(serviceProvider, plugin, pluginKey, "FileCache.FileCacheManager");

        if(pairManager is null)
            return null;

        var pair = FindPair(pairManager, target, pluginKey);
        if(pair is null)
            return null;

        redirects = GetProperty(pair, "ActiveCompressionRedirects") as IDictionary<string, string>;
        // Snappy: LastReceivedCharacterData or GetCopyOfPairCharacterData().
        var characterData = GetProperty(pair, "LastReceivedCharacterData")
                            ?? InvokeMethod(pair, "GetCopyOfPairCharacterData");
        if(characterData is null)
        {
            var handler = GetProperty(pair, "Handler") ?? GetProperty(pair, "DataHandler");
            if(handler is not null && !ReferenceEquals(handler, pair))
            {
                characterData = GetProperty(handler, "LastReceivedCharacterData")
                                ?? InvokeMethod(handler, "GetCopyOfPairCharacterData");
            }
        }
        return characterData;
    }

    // Glamourer's public state IPC serializes ModelData (the displayed look).
    // Read BaseData instead, with empty material overrides, without touching the actor.
    internal CharacterData? CaptureVanilla(IGameObject target)
    {
        var plugin = FindLoadedPlugin("Glamourer");
        if(plugin is null)
            return null;

        var services = GetFieldOrProp(plugin, "_services") ?? GetFieldOrProp(plugin, "Services");
        if(services is null)
            return null;

        var assembly = plugin.GetType().Assembly;
        var getService = services.GetType().GetMethods()
            .Single(m => m.Name == "GetService" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0);
        object Resolve(string name) => getService.MakeGenericMethod(assembly.GetType(name, true)!)
            .Invoke(services, null)!;

        var helpers = Resolve("Glamourer.Api.ApiHelpers");
        var state = helpers.GetType().GetMethod("FindState", BindingFlags.Instance | BindingFlags.NonPublic,
            null, [typeof(int)], null)?.Invoke(helpers, [(int)target.ObjectIndex]);
        if(state is null || GetFieldOrProp(state, "BaseData") is not { } baseData)
            return null;

        var converter = Resolve("Glamourer.Designs.DesignConverter");
        var share = converter.GetType().GetMethods().Single(m =>
            m.Name == "ShareBase64" && m.GetParameters().Length == 3
            && m.GetParameters()[0].ParameterType == baseData.GetType().MakeByRefType());
        var parameters = share.GetParameters();
        var materials = Activator.CreateInstance(parameters[1].ParameterType.GetElementType()!);
        var rules = parameters[2].ParameterType.GetElementType()!.GetField("All")?.GetValue(null);
        if(materials is null || rules is null
            || share.Invoke(converter, [baseData, materials, rules]) is not byte[] { Length: > 0 } bytes)
            return null;

        var data = new CharacterData();
        data.GlamourerData[API.Data.Enum.ObjectKind.Player] = System.Text.Encoding.UTF8.GetString(bytes);
        return data;
    }

    private object? FindLoadedPlugin(string key)
    {
        try
        {
            // Same approach as ECommons DalamudReflector: get PluginManager via
            // Dalamud.Service<PluginManager>.Get(), then read instance from InstalledPlugins.
            var dalamudAssembly = _pluginInterface.GetType().Assembly;
            var serviceType = dalamudAssembly.GetType("Dalamud.Service`1");
            var pluginManagerType = dalamudAssembly.GetType("Dalamud.Plugin.Internal.PluginManager");
            if(serviceType is null || pluginManagerType is null)
                return FindLoadedPluginFallback(key);

            var closed = serviceType.MakeGenericType(pluginManagerType);
            var getMethod = closed.GetMethod("Get", BindingFlags.Public | BindingFlags.Static);
            var pluginManager = getMethod?.Invoke(null, null);
            if(pluginManager is null)
            {
                return FindLoadedPluginFallback(key);
            }

            var installed = GetProperty(pluginManager, "InstalledPlugins") as System.Collections.IList;
            if(installed is null)
                return FindLoadedPluginFallback(key);

            var normKey = Normalize(key);
            foreach(var t in installed)
            {
                if(t is null) continue;
                var internalName = GetStringProp(t, "InternalName");
                var displayName = GetStringProp(t, "Name");
                // Match on either InternalName or Name.
                if(Normalize(internalName) != normKey && Normalize(displayName) != normKey)
                    continue;

                var type = t.GetType().Name == "LocalDevPlugin" ? t.GetType().BaseType! : t.GetType();
                var instance = type.GetField("instance", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(t);
                if(instance is not null)
                    return instance;
            }
        }
        catch { }

        return FindLoadedPluginFallback(key);
    }

    private object? FindLoadedPluginFallback(string key)
    {
        try
        {
            var plugins = _pluginInterface.InstalledPlugins;
            if(plugins is null)
                return null;
            var normKey = Normalize(key);
            foreach(var p in plugins)
            {
                var name = GetStringProp(p, "Name", "InternalName");
                if(Normalize(name) == normKey)
                    return GetFieldOrProp(p, "instance") ?? p;
            }
        }
        catch { }
        return null;
    }

    private static string Normalize(string? s)
        => string.IsNullOrEmpty(s) ? string.Empty : s.Replace(" ", string.Empty).Replace("-", string.Empty);

    private static object? GetServiceProvider(object plugin)
    {
        // LocalPlugin.serviceScope is an IServiceScope; try it first.
        var scope = GetFieldOrProp(plugin, "serviceScope");
        if(scope is not null)
        {
            var sp = GetFieldOrProp(scope, "ServiceProvider") ?? GetProperty(scope, "ServiceProvider");
            if(sp is not null)
                return sp;
            // Some scopes expose it as a field with a different name.
            sp = GetFieldOrProp(scope, "_serviceProvider") ?? GetFieldOrProp(scope, "serviceProvider");
            if(sp is not null)
                return sp;
        }

        // Snappy: _host.Services, or _lifecycle._host.Services for Lightless.
        var host = GetFieldOrProp(plugin, "_host");
        if(host is not null)
        {
            var services = GetFieldOrProp(host, "Services");
            if(services is not null)
                return services;
        }

        var lifecycle = GetFieldOrProp(plugin, "_lifecycle");
        host = lifecycle is not null ? GetFieldOrProp(lifecycle, "_host") : null;
        if(host is not null)
        {
            var services = GetFieldOrProp(host, "Services");
            if(services is not null)
                return services;
        }

        // Fallback to direct ServiceProvider.
        return GetProperty(plugin, "ServiceProvider")
               ?? GetFieldOrProp(plugin, "_serviceProvider");
    }

    private static object? GetFieldOrProp(object obj, string name)
    {
        var t = obj.GetType();
        var flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var f = t.GetField(name, flags);
        if(f is not null) return f.GetValue(obj);
        var p = t.GetProperty(name, flags);
        return p?.GetValue(obj);
    }

    private static object? GetService(object serviceProvider, object plugin, string pluginKey, string typeSuffix)
    {
        var getService = serviceProvider.GetType().GetMethod("GetService", BindingFlags.Instance | BindingFlags.Public, null, [typeof(Type)], null);
        if(getService is null)
            return null;

        // Snappy: get the type from the plugin's own assembly, not all assemblies.
        // PlayerSync uses MareSynchronos namespace; others use their own.
        var pluginAssembly = plugin.GetType().Assembly;
        var normKey = pluginKey.Replace(" ", string.Empty);
        var namespaces = new[] { "MareSynchronos", "Sundouleia.Pairs", normKey, pluginKey };
        Type? type = null;
        foreach(var ns in namespaces)
        {
            type = pluginAssembly.GetType($"{ns}.{typeSuffix}");
            if(type is not null)
                break;
        }

        if(type is null)
        {
            return null;
        }

        try
        {
            var result = getService.Invoke(serviceProvider, [type]);
            return result;
        }
        catch
        {
            return null;
        }
    }

    private static object? FindPair(object pairManager, IGameObject target, string pluginKey)
    {
        // Snappy: plugin-specific probe order.
        var probes = pluginKey switch
        {
            "LightlessSync" => new[] { "EnumeratePairs" },
            "Snowcloak" => new[] { "GetOnlineUserPairs", "_allClientPairs" },
            "Sundouleia" => new[] { "DirectPairs", "_allSundesmos" },
            "MareSempiterne" or "PlayerSync" => new[] { "GetOnlineUserPairs", "_allClientPairs" },
            _ => new[] { "GetOnlineUserPairs", "GetAllPairObjects", "EnumeratePairs", "DirectPairs", "_allClientPairs", "_allSundesmos" },
        };

        foreach(var probe in probes)
        {
            var result = probe == "_allClientPairs"
                ? GetFieldOrProp(pairManager, "_allClientPairs")
                : InvokeMethod(pairManager, probe);
            if(result is null) continue;

            foreach(var pair in EnumeratePairs(result))
            {
                if(MatchesTarget(pair, target))
                    return pair;
                var handler = GetProperty(pair, "Handler") ?? GetProperty(pair, "DataHandler") ?? GetProperty(pair, "CachedPlayer");
                if(handler is not null && MatchesTarget(handler, target))
                    return pair;
            }
        }

        return null;
    }

    private static IEnumerable<object> EnumeratePairs(object container)
    {
        if(container is IDictionary dict)
        {
            foreach(var value in dict.Values)
                if(value is not null)
                    yield return value;
            yield break;
        }
        if(container is IEnumerable list)
        {
            foreach(var item in list)
            {
                if(item is null) continue;
                var valueProp = item.GetType().GetProperty("Value");
                if(valueProp is not null && valueProp.GetIndexParameters().Length == 0)
                {
                    var value = valueProp.GetValue(item);
                    if(value is not null)
                    {
                        yield return value;
                        continue;
                    }
                }
                yield return item;
            }
        }
    }

    private static bool MatchesTarget(object pair, IGameObject target)
    {
        var addr = GetProperty(pair, "PlayerAddress") ?? GetProperty(pair, "Address") ?? GetProperty(pair, "GameObjectAddress");
        if(addr is nint n && n != 0)
            return n == target.Address;

        var name = GetStringProp(pair, "PlayerName", "Name", "CharacterName");
        return !string.IsNullOrEmpty(name) && string.Equals(name, target.Name.TextValue, StringComparison.OrdinalIgnoreCase);
    }

    private static object? GetProperty(object obj, string name)
        => obj.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(obj)
           ?? obj.GetType().GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(obj);

    private static string GetStringProp(object obj, params string[] names)
    {
        foreach(var name in names)
        {
            if(GetProperty(obj, name) is string s && !string.IsNullOrEmpty(s))
                return s;
        }
        return string.Empty;
    }

    private static List<string> GetStringList(object? obj)
    {
        var list = new List<string>();
        if(obj is IEnumerable e)
        {
            foreach(var item in e)
                if(item is string s)
                    list.Add(s);
        }
        return list;
    }

    private static object? InvokeMethod(object target, string methodName)
    {
        try
        {
            var method = target.GetType().GetMethod(methodName,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null, Type.EmptyTypes, null);
            return method?.Invoke(target, null);
        }
        catch
        {
            return null;
        }
    }

    private static string? GetDataAsString(object target, params string[] props)
    {
        foreach(var prop in props)
        {
            var val = GetProperty(target, prop);
            if(val is null) continue;
            if(val is string s && !string.IsNullOrEmpty(s)) return s;

            // Companions can appear before the player in a sync package.
            if(val is IDictionary dict)
            {
                foreach(var kind in dict.Keys)
                    if(IsPlayerObjectKind(kind) && dict[kind] is string ds && !string.IsNullOrEmpty(ds))
                        return ds;
                continue;
            }

            // Try ToString for other types.
            var toString = val.GetType().GetMethod("ToString", Type.EmptyTypes);
            if(toString is not null)
            {
                var str = toString.Invoke(val, null) as string;
                if(!string.IsNullOrEmpty(str) && str != val.GetType().FullName && str != val.GetType().Name)
                    return str;
            }
        }
        return null;
    }

    private static IEnumerable? PlayerFiles(object replacements)
    {
        if(replacements is not IDictionary dict)
            return replacements as IEnumerable;
        foreach(var key in dict.Keys)
            if(IsPlayerObjectKind(key))
                return dict[key] as IEnumerable;
        return null;
    }

    private static bool IsPlayerObjectKind(object? key)
    {
        if(key is null) return false;
        try
        {
            return Convert.ToInt32(key) == 0;
        }
        catch
        {
            return string.Equals(key.ToString(), "Player", StringComparison.Ordinal);
        }
    }

}

public sealed class MareCaptureResult
{
    internal void ApplyTo(CharacterData data)
    {
        if(!Complete)
            throw new InvalidOperationException("Cannot export an incomplete sync package.");
        data.FileReplacements[API.Data.Enum.ObjectKind.Player] =
            FileReplacements.Select(f => f.ToFileReplacementDto()).ToList();
        data.HashToPath = HashToPath;
        if(!string.IsNullOrEmpty(GlamourerString))
            data.GlamourerData[API.Data.Enum.ObjectKind.Player] = GlamourerString;
        if(!string.IsNullOrEmpty(ManipulationString))
            data.ManipulationData = ManipulationString;
        if(!string.IsNullOrEmpty(CustomizePlusString))
            data.CustomizePlusData[API.Data.Enum.ObjectKind.Player] = CustomizePlusString;
    }

    public bool Complete => FileReplacements.Count > 0 && SkippedCount == 0;
    public string GlamourerString { get; set; } = string.Empty;
    public string ManipulationString { get; set; } = string.Empty;
    public string CustomizePlusString { get; set; } = string.Empty;
    public List<FileReplacement> FileReplacements { get; } = [];
    public string Provider { get; init; } = "";
    public int CachedCount => HashToPath.Count;
    public int MissingCount { get; set; }
    public int InvalidCount { get; set; }
    public int SkippedCount => MissingCount + InvalidCount;
    public Dictionary<string, string> HashToPath { get; } = new(StringComparer.OrdinalIgnoreCase);
}

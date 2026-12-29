using Brio.MCDF.API.Data;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using System;
using System.Collections;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace Brio.MCDF.Game.Services;

/// <summary>
/// Pulls a full character package from MareSempiterne (or compatible forks) via reflection,
/// the same approach Snappy uses. Returns null if Mare isn't loaded or has no data for the target.
/// </summary>
public class MareCaptureService
{
    private readonly IDalamudPluginInterface _pluginInterface;
    private bool _dumpedNames;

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

    /// <summary>
    /// True when the sync service has a full, ready package for this player
    /// (enough files and zero skipped textures).
    /// </summary>
    public bool IsFullyLoaded(IGameObject target)
    {
        if(target is null || target.Address == 0)
            return false;

        var result = TryCapture(target);
        return result is not null
               && result.SkippedCount == 0
               && result.FileReplacements.Count > 50;
    }

    /// <summary>
    /// Try to get the full file set + Glamourer/Customize+ strings from Mare for this actor.
    /// </summary>
    public MareCaptureResult? TryCapture(IGameObject target)
    {
        if(target is null || target.Address == 0)
            return null;

        var loaded = ListLoadedPluginNames();
        Brio.Log.Info("[MCDF] Loaded plugins matching sync keys: {list}", loaded);

        foreach(var key in PluginKeys)
        {
            try
            {
                var result = TryCaptureFromPlugin(key, target);
                if(result is not null && result.FileReplacements.Count > 0)
                {
                    Brio.Log.Info("[MCDF] Mare capture from {plugin}: {files} files, glam={glam}",
                        key, result.FileReplacements.Count, !string.IsNullOrEmpty(result.GlamourerString));
                    return result;
                }
                Brio.Log.Info("[MCDF] {plugin} returned no usable package", key);
            }
            catch(Exception ex)
            {
                Brio.Log.Warning(ex, "[MCDF] Mare capture failed for {plugin}", key);
            }
        }

        Brio.Log.Info("[MCDF] No sync service returned a package; falling back to GPose.");
        return null;
    }

    private MareCaptureResult? TryCaptureFromPlugin(string pluginKey, IGameObject target)
    {
        var plugin = FindLoadedPlugin(pluginKey);
        if(plugin is null)
        {
            Brio.Log.Info("[MCDF] {plugin} not loaded", pluginKey);
            return null;
        }

        var serviceProvider = GetServiceProvider(plugin);
        if(serviceProvider is null)
        {
            var pluginType = plugin.GetType();
            var flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var fields = string.Join(", ", pluginType.GetFields(flags).Select(f => f.Name).Take(15));
            Brio.Log.Info("[MCDF] {plugin} has no service provider. Type={type}, fields=[{fields}]",
                pluginKey, pluginType.FullName, fields);
            return null;
        }

        var pairManager = GetService(serviceProvider, plugin, pluginKey, "PlayerData.Pairs.PairManager")
                          ?? GetService(serviceProvider, plugin, pluginKey, "Pairs.PairManager")
                          ?? GetService(serviceProvider, plugin, pluginKey, "Pairs.SundesmoManager");
        var fileCache = GetService(serviceProvider, plugin, pluginKey, "FileCache.FileCacheManager");

        if(pairManager is null)
        {
            Brio.Log.Info("[MCDF] {plugin} has no PairManager (service provider type: {type})",
                pluginKey, serviceProvider.GetType().FullName);
            return null;
        }

        var pair = FindPair(pairManager, target, pluginKey);
        if(pair is null)
        {
            Brio.Log.Info("[MCDF] {plugin} has no pair for target", pluginKey);
            return null;
        }

        // Snappy: LastReceivedCharacterData or GetCopyOfPairCharacterData().
        var characterData = GetProperty(pair, "LastReceivedCharacterData")
                            ?? InvokeMethod(pair, "GetCopyOfPairCharacterData");
        if(characterData is null)
        {
            var handler = GetProperty(pair, "Handler");
            if(handler is not null && !ReferenceEquals(handler, pair))
            {
                characterData = GetProperty(handler, "LastReceivedCharacterData")
                                ?? InvokeMethod(handler, "GetCopyOfPairCharacterData");
            }
        }
        if(characterData is null)
        {
            Brio.Log.Info("[MCDF] {plugin} pair has no CharacterData (type={type})", pluginKey, pair.GetType().Name);
            return null;
        }

        // Log CharacterData properties for debugging.
        var cdProps = string.Join(", ", characterData.GetType().GetProperties().Select(p => p.Name).Take(15));
        Brio.Log.Info("[MCDF] {plugin} CharacterData type={type} props=[{props}]", pluginKey, characterData.GetType().Name, cdProps);

        var result = new MareCaptureResult
        {
            GlamourerString = GetDataAsString(characterData, "GlamourerData", "GlamourerString"),
            ManipulationString = GetDataAsString(characterData, "ManipulationData", "ManipulationString"),
            CustomizePlusString = GetDataAsString(characterData, "CustomizePlusData", "CustomizePlusScale"),
        };
        Brio.Log.Info("[MCDF] {plugin} Glamourer len={g} Manip len={m} C+ len={c}", pluginKey, result.GlamourerString?.Length ?? 0, result.ManipulationString?.Length ?? 0, result.CustomizePlusString?.Length ?? 0);

        // FileReplacements is a property on CharacterData (Dictionary or similar).
        var fileReps = GetProperty(characterData, "FileReplacements");
        if(fileReps is not null)
        {
            Brio.Log.Info("[MCDF] {plugin} FileReplacements type={type}", pluginKey, fileReps.GetType().Name);
            ExtractFileReplacements(result, fileReps, fileCache);
        }

        var fileReplacements = GetProperty(characterData, "FileReplacements");
        if(fileReplacements is IEnumerable list)
        {
            foreach(var fileData in list)
            {
                if(fileData is null) continue;
                var hash = GetStringProp(fileData, "Hash");
                var gamePaths = GetStringList(GetProperty(fileData, "GamePaths"));
                if(gamePaths.Count == 0) continue;

                string? localPath = null;
                if(!string.IsNullOrEmpty(hash) && fileCache is not null)
                    localPath = ResolveHash(fileCache, hash);

                if(string.IsNullOrEmpty(localPath))
                {
                    // File swap or unresolved — skip for now.
                    continue;
                }

                result.FileReplacements.Add(new FileReplacement([.. gamePaths], localPath)
                {
                    Hash = hash,
                });
            }
        }

        return result.FileReplacements.Count > 0 || !string.IsNullOrEmpty(result.GlamourerString)
            ? result
            : null;
    }

    private object? FindLoadedPlugin(string key)
    {
        Brio.Log.Info("[MCDF] FindLoadedPlugin({key})", key);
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
                Brio.Log.Info("[MCDF] PluginManager.Get returned null for {key}", key);
                return FindLoadedPluginFallback(key);
            }

            var installed = GetProperty(pluginManager, "InstalledPlugins") as System.Collections.IList;
            if(installed is null)
                return FindLoadedPluginFallback(key);

            var normKey = Normalize(key);
            // Dump names once.
            if(!_dumpedNames)
            {
                _dumpedNames = true;
                var names = new List<string>();
                foreach(var item in installed)
                {
                    if(item is null) continue;
                    var n = GetStringProp(item, "InternalName");
                    var dn = GetStringProp(item, "Name");
                    if(!string.IsNullOrEmpty(n))
                        names.Add($"{n}/{dn}");
                }
                Brio.Log.Info("[MCDF] PluginManager names: {names}", string.Join(", ", names.Take(50)));
            }
            foreach(var t in installed)
            {
                if(t is null) continue;
                var internalName = GetStringProp(t, "InternalName");
                var displayName = GetStringProp(t, "Name");
                // Match on either InternalName or Name.
                if(Normalize(internalName) != normKey && Normalize(displayName) != normKey)
                    continue;

                var isLoaded = GetProperty(t, "IsLoaded") is bool loaded && loaded;
                var type = t.GetType().Name == "LocalDevPlugin" ? t.GetType().BaseType! : t.GetType();
                var instance = type.GetField("instance", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(t);
                if(instance is not null)
                    return instance;
                Brio.Log.Info("[MCDF] PluginManager matched {key} (InternalName={internal}, Name={name}, IsLoaded={loaded}) but instance null",
                    key, internalName, displayName, isLoaded);
            }
            Brio.Log.Info("[MCDF] PluginManager did not find {key} in InstalledPlugins", key);
        }
        catch(Exception ex)
        {
            Brio.Log.Info(ex, "[MCDF] PluginManager lookup failed for {key}", key);
        }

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
            Brio.Log.Info("[MCDF] serviceScope type={type}", scope.GetType().FullName);
            var scopeFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var scopeFields = string.Join(", ", scope.GetType().GetFields(scopeFlags).Select(f => f.Name).Take(10));
            Brio.Log.Info("[MCDF] serviceScope fields=[{fields}]", scopeFields);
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
            Brio.Log.Info("[MCDF] type {suffix} not in {key} assembly", typeSuffix, pluginKey);
            return null;
        }

        Brio.Log.Info("[MCDF] found type {full} in {key} assembly", type.FullName, pluginKey);
        try
        {
            var result = getService.Invoke(serviceProvider, [type]);
            if(result is null)
                Brio.Log.Info("[MCDF] GetService returned null for {full}", type.FullName);
            return result;
        }
        catch(Exception ex)
        {
            Brio.Log.Info(ex, "[MCDF] GetService threw for {full}", type.FullName);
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
                var handler = GetProperty(pair, "Handler") ?? GetProperty(pair, "CachedPlayer");
                if(handler is not null && MatchesTarget(handler, target))
                    return handler;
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
        if(addr is nint n && n == target.Address)
            return true;
        if(addr is IntPtr p && p == target.Address)
            return true;

        var name = GetStringProp(pair, "PlayerName", "Name", "CharacterName");
        return !string.IsNullOrEmpty(name) && string.Equals(name, target.Name.TextValue, StringComparison.OrdinalIgnoreCase);
    }

    private static string? ResolveHash(object fileCache, string hash)
    {
        var methods = fileCache.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(m => m.Name is "GetFileCacheByHash" or "GetByHash" or "ResolveHash")
            .Where(m => m.GetParameters().Length >= 1 && m.GetParameters()[0].ParameterType == typeof(string))
            .ToList();

        foreach(var method in methods)
        {
            try
            {
                var args = new object[method.GetParameters().Length];
                args[0] = hash;
                for(int i = 1; i < args.Length; i++)
                {
                    var pt = method.GetParameters()[i].ParameterType;
                    args[i] = pt == typeof(bool) ? false : Activator.CreateInstance(pt)!;
                }

                var result = method.Invoke(fileCache, args);
                if(result is Task task)
                {
                    task.GetAwaiter().GetResult();
                    result = task.GetType().GetProperty("Result")?.GetValue(task);
                }

                if(result is null) continue;
                var path = GetStringProp(result, "ResolvedFilepath", "FilePath", "Path");
                if(!string.IsNullOrEmpty(path))
                    return path;
            }
            catch { /* try next */ }
        }

        return null;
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

    private string ListLoadedPluginNames()
    {
        try
        {
            var plugins = _pluginInterface.InstalledPlugins;
            if(plugins is null) return "(none)";
            var names = new List<string>();
            foreach(var p in plugins)
            {
                var name = GetPluginName(p);
                if(!string.IsNullOrEmpty(name))
                    names.Add(name);
            }
            return names.Count == 0 ? "(none)" : string.Join(", ", names);
        }
        catch
        {
            return "(error listing)";
        }
    }

    private static string? GetPluginName(object plugin)
    {
        var t = plugin.GetType();
        foreach(var prop in new[] { "Name", "InternalName", "Manifest" })
        {
            var pi = t.GetProperty(prop);
            if(pi is null) continue;
            var val = pi.GetValue(plugin);
            if(val is string s && !string.IsNullOrEmpty(s)) return s;
            if(val is not null && prop == "Manifest")
            {
                var mn = val.GetType().GetProperty("InternalName")?.GetValue(val) as string
                         ?? val.GetType().GetProperty("Name")?.GetValue(val) as string;
                if(!string.IsNullOrEmpty(mn)) return mn;
            }
        }
        return null;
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

            // Dictionary<ObjectKind, string> - get the first/player value.
            if(val is IDictionary dict && dict.Count > 0)
            {
                foreach(var value in dict.Values)
                {
                    if(value is string ds && !string.IsNullOrEmpty(ds))
                        return ds;
                }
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

    private static void ExtractFileReplacements(MareCaptureResult result, object fileReplacements, object? fileCache)
    {
        // Snappy: FileReplacements is Dictionary<ObjectKind, List<FileReplacementData>>.
        // Get the Player key (ObjectKind=0) value, which is the list of file replacements.
        if(fileReplacements is not IDictionary dict)
        {
            Brio.Log.Info("[MCDF] FileReplacements is not a dictionary");
            return;
        }
        Brio.Log.Info("[MCDF] FileReplacements dict count: {count}", dict.Count);

        // Log all keys and value types.
        foreach(var key in dict.Keys)
        {
            var val = dict[key];
            var valType = val?.GetType().Name ?? "null";
            var valCount = val is IEnumerable e ? e.Cast<object>().Count() : -1;
            Brio.Log.Info("[MCDF] key={key} (type={kt}) value type={vt} count={vc}", key, key?.GetType().Name, valType, valCount);
        }

        // Find the Player ObjectKind (0) entry.
        object? playerFiles = null;
        foreach(var key in dict.Keys)
        {
            if(IsPlayerObjectKind(key))
            {
                playerFiles = dict[key];
                break;
            }
        }
        if(playerFiles is not IEnumerable fileList)
        {
            Brio.Log.Info("[MCDF] no Player ObjectKind in FileReplacements (playerFiles type={type})", playerFiles?.GetType().Name ?? "null");
            return;
        }

        int count = 0;
        int skipped = 0;
        bool loggedProps = false;
        foreach(var fileRep in fileList)
        {
            if(fileRep is null) continue;
            if(!loggedProps)
            {
                var props = fileRep.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                Brio.Log.Info("[MCDF] FileReplacementData props: {props}", string.Join(", ", props.Select(pr => pr.Name)));
                loggedProps = true;
            }
            var hash = GetStringProp(fileRep, "Hash");
            var dataHash = GetStringProp(fileRep, "DataHash");
            if(skipped < 1)
                Brio.Log.Info("[MCDF] hash={hash} dataHash={dataHash} hashLen={hl} dataHashLen={dhl}", hash ?? "null", dataHash ?? "null", hash?.Length ?? 0, dataHash?.Length ?? 0);
            var fileSwapPath = GetStringProp(fileRep, "FileSwapPath");
            var gamePaths = GetProperty(fileRep, "GamePaths");

            string? resolvedPath = null;
            if(!string.IsNullOrEmpty(fileSwapPath))
                resolvedPath = fileSwapPath;
            else if(fileCache is not null && !string.IsNullOrEmpty(hash))
            {
                var cacheEntity = LookupFileCache(fileCache, hash);
                if(cacheEntity is not null)
                    resolvedPath = GetStringProp(cacheEntity, "ResolvedFilepath");
                else
                {
                    // Try direct file lookup in cache folder and Penumbra mods
                    var searchPaths = new List<string>();
                    var cacheFolder = GetStringProp(fileCache, "CacheFolder");
                    if(!string.IsNullOrEmpty(cacheFolder) && Directory.Exists(cacheFolder))
                        searchPaths.Add(cacheFolder);
                    // Also search Penumbra mod folder
                    var penumbraMods = @"C:\Frostify\Games\ff mods";
                    if(Directory.Exists(penumbraMods))
                        searchPaths.Add(penumbraMods);

                    if(skipped < 3)
                        Brio.Log.Info("[MCDF] searching {count} paths for hash={hash}", searchPaths.Count, hash?[..Math.Min(16, hash?.Length ?? 0)]);

                    foreach(var searchPath in searchPaths)
                    {
                        var files = Directory.GetFiles(searchPath, hash + ".*", SearchOption.AllDirectories);
                        if(files.Length > 0)
                        {
                            resolvedPath = files[0];
                            if(count < 3)
                                Brio.Log.Info("[MCDF] found file on disk: {path}", resolvedPath);
                            break;
                        }
                    }
                }
            }
            else if(skipped < 3)
                Brio.Log.Info("[MCDF] no hash or swap: hash={hash} swap={swap} fileCache={fc}", hash ?? "null", fileSwapPath ?? "null", fileCache is not null);

            if(string.IsNullOrEmpty(resolvedPath))
            {
                if(skipped < 5)
                {
                    var gp = GetProperty(fileRep, "GamePaths");
                    var gpStr = gp is IEnumerable ge ? string.Join(",", ge.Cast<object>().Take(2)) : "none";
                    Brio.Log.Info("[MCDF] skipped: hash={hash} paths={paths}", hash?[..Math.Min(16, hash?.Length ?? 0)] ?? "null", gpStr);
                }
                skipped++;
                continue;
            }

            var paths = new List<string>();
            if(gamePaths is IEnumerable gpEnum)
            {
                foreach(var gp in gpEnum)
                    if(gp is string gps) paths.Add(gps);
            }

            if(count < 3)
                Brio.Log.Info("[MCDF] resolvedPath={path} exists={exists}", resolvedPath ?? "null", !string.IsNullOrEmpty(resolvedPath) && File.Exists(resolvedPath));
            var fr = new FileReplacement(paths.Count > 0 ? paths.ToArray() : [resolvedPath], resolvedPath);
            fr.Hash = (!string.IsNullOrEmpty(dataHash) && dataHash.Length > (hash?.Length ?? 0)) ? dataHash : (hash ?? string.Empty);
            result.FileReplacements.Add(fr);
            if(!string.IsNullOrEmpty(fr.Hash) && !string.IsNullOrEmpty(resolvedPath))
                result.HashToPath[fr.Hash] = resolvedPath;
            count++;
        }
        result.SkippedCount = skipped;
        Brio.Log.Info("[MCDF] extracted {count} file replacements, skipped {skipped}", count, skipped);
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

    private static object? LookupFileCache(object fileCache, string hash)
    {
        // Try GetAllFileCachesByHash with validate=false first
        var allMethod = fileCache.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .FirstOrDefault(m => m.Name == "GetAllFileCachesByHash" && m.GetParameters().Length >= 1);
        if(allMethod is not null)
        {
            try
            {
                var args = new object[allMethod.GetParameters().Length];
                args[0] = hash;
                for(int i = 1; i < args.Length; i++)
                {
                    var pt = allMethod.GetParameters()[i].ParameterType;
                    if(pt == typeof(bool)) args[i] = false; // validate=false
                    else args[i] = null!;
                }
                var result = allMethod.Invoke(fileCache, args);
                if(result is System.Collections.IList list && list.Count > 0)
                    return list[0];
            }
            catch { }
        }

        // Snappy tries: GetFileCacheByHash, GetFirstFileCacheEntityByHash
        var methodNames = new[] { "GetFileCacheByHash", "GetFirstFileCacheEntityByHash" };
        foreach(var methodName in methodNames)
        {
            var methods = fileCache.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .Where(m => m.Name == methodName && m.GetParameters().Length >= 1 && m.GetParameters()[0].ParameterType == typeof(string))
                .ToList();
            foreach(var method in methods)
            {
                try
                {
                    var args = new object[method.GetParameters().Length];
                    args[0] = hash;
                    for(int i = 1; i < args.Length; i++)
                    {
                        var pt = method.GetParameters()[i].ParameterType;
                        if(pt == typeof(bool)) args[i] = false;
                        else if(pt == typeof(CancellationToken)) args[i] = CancellationToken.None;
                        else args[i] = null!;
                    }
                    var result = method.Invoke(fileCache, args);
                    if(result is not null)
                        return result;
                }
                catch { }
            }
        }
        return null;
    }

    private static object? InvokeMethodWithArg(object target, string methodName, string arg)
    {
        try
        {
            var method = target.GetType().GetMethod(methodName,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null, [typeof(string)], null);
            return method?.Invoke(target, [arg]);
        }
        catch { return null; }
    }
}

public sealed class MareCaptureResult
{
    public string GlamourerString { get; set; } = string.Empty;
    public string ManipulationString { get; set; } = string.Empty;
    public string CustomizePlusString { get; set; } = string.Empty;
    public List<FileReplacement> FileReplacements { get; } = [];
    /// <summary>Files that are part of the look but weren't found on this PC.</summary>
    public int SkippedCount { get; set; }
    public Dictionary<string, string> HashToPath { get; } = new(StringComparer.OrdinalIgnoreCase);
}

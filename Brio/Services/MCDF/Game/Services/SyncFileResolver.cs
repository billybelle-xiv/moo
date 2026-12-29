using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace Brio.MCDF.Game.Services;

// One resolver per package. Never retain a plugin instance across player checks.
internal sealed class SyncFileResolver(object cache)
{
    // Cache only positive results for this plugin instance. The next check
    // still verifies existence, and always queries missing or redirected hashes.
    private static readonly ConditionalWeakTable<object, ConcurrentDictionary<string, (string Path, long Until)>> Recent = new();
    private readonly MethodInfo[] _methods = cache.GetType().GetMethods(
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private readonly Dictionary<string, string> _paths = new(StringComparer.OrdinalIgnoreCase);

    public async Task<Dictionary<string, string>> ResolveAsync(string[] hashes,
        Func<string[], Task<Dictionary<string, string>>>? activeFiles = null)
    {
        var recent = Recent.GetValue(cache, _ => new(StringComparer.OrdinalIgnoreCase));
        var now = Environment.TickCount64;
        if(recent.Count > 8192)
            recent.Clear();
        foreach(var hash in hashes)
            if(recent.TryGetValue(hash, out var hit) && hit.Until > now && File.Exists(hit.Path))
                _paths[hash] = hit.Path;
        hashes = hashes.Where(h => !_paths.ContainsKey(h)).ToArray();
        if(hashes.Length == 0)
            return _paths;

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = timeout.Token;
        // PlayerSync's database-backed lookup returns Task<Dictionary<string, List<FileCacheEntity>>>.
        // The synchronous single-result overload may only have a stale or missing first entry.
        var batch = _methods.FirstOrDefault(m => m.Name == "GetAllFileCacheEntitiesByHashes"
            && m.GetParameters() is [var keys, var cancellation, var populate]
            && keys.ParameterType.IsInstanceOfType(hashes)
            && cancellation.ParameterType == typeof(CancellationToken) && populate.ParameterType == typeof(bool));
        if(batch != null)
        {
            try
            {
                if(await UnwrapAsync(batch.Invoke(cache, [hashes, token, true]), token).ConfigureAwait(false)
                    is IDictionary entries)
                    foreach(DictionaryEntry entry in entries)
                        if(entry.Key is string hash)
                            Remember(hash, entry.Value);
            }
            catch(Exception) { /* Older builds may only support individual lookups. */ }
        }

        if(activeFiles != null)
        {
            var remaining = hashes.Where(h => !_paths.ContainsKey(h)).ToArray();
            if(remaining.Length != 0)
                foreach(var entry in await activeFiles(remaining).ConfigureAwait(false))
                    _paths[entry.Key] = entry.Value;
        }

        var lookups = _methods.Where(m => m.Name is "GetAllFileCacheEntitiesByHash" or "GetAllFileCachesByHash"
                or "GetFirstFileCacheEntityByHash" or "GetFileCacheByHash" or "GetByHash" or "ResolveHash")
            .Where(m => m.GetParameters() is [var first, ..] && first.ParameterType == typeof(string))
            .OrderByDescending(m => m.Name.StartsWith("GetAll", StringComparison.Ordinal)).ToArray();
        foreach(var hash in hashes)
        {
            foreach(var method in lookups)
            {
                if(_paths.ContainsKey(hash) || token.IsCancellationRequested)
                    break;
                try
                {
                    var args = method.GetParameters().Select(p => p.ParameterType == typeof(CancellationToken)
                        ? (object)token : p.ParameterType == typeof(bool)
                            ? p.Name == "cacheResults" : p.HasDefaultValue ? p.DefaultValue : null).ToArray();
                    args[0] = hash;
                    Remember(hash, await UnwrapAsync(method.Invoke(cache, args), token).ConfigureAwait(false));
                }
                catch(Exception) { /* Try the next compatible overload. */ }
            }
        }
        foreach(var hash in hashes)
            if(_paths.TryGetValue(hash, out var found))
                recent[hash] = (found, now + 30000);
        return _paths;
    }

    // A cold database can miss PlayerSync's <hash>.<extension> files. Verify
    // unindexed files against the expected content before trusting a filename.
    internal static string? FindCachedFile(string folder, string hash, string[] gamePaths)
    {
        if(!Path.IsPathFullyQualified(folder) || hash.Length != 40 || !hash.All(Uri.IsHexDigit))
            return null;
        foreach(var ext in gamePaths.Select(Path.GetExtension).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if(string.IsNullOrEmpty(ext) || ext.Length < 2 || !ext.Skip(1).All(char.IsAsciiLetterOrDigit))
                continue;
            var path = Path.Combine(folder, hash.ToLowerInvariant() + ext);
            if(MatchesFile(path, hash))
                return path;
        }
        return null;
    }

    internal static bool MatchesFile(string path, string hash)
    {
        if(hash.Length != 40 || !Path.IsPathFullyQualified(path) || !File.Exists(path))
            return false;
        try
        {
            using var stream = File.OpenRead(path);
            return stream.Length > 0 && Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(stream))
                .Equals(hash, StringComparison.OrdinalIgnoreCase);
        }
        catch(IOException) { return false; }
        catch(UnauthorizedAccessException) { return false; }
    }

    private static async Task<object?> UnwrapAsync(object? value, CancellationToken token)
    {
        if(value is not Task task)
            return value;
        await task.WaitAsync(token).ConfigureAwait(false);
        return task.GetType().GetProperty("Result")?.GetValue(task);
    }

    private void Remember(string hash, object? value)
    {
        if(value is IEnumerable entries && value is not string)
        {
            foreach(var entry in entries)
            {
                Remember(hash, entry);
                if(_paths.ContainsKey(hash))
                    break;
            }
            return;
        }
        if(value is null)
            return;
        foreach(var name in new[] { "ResolvedFilepath", "FilePath", "Path" })
        {
            var path = value as string ?? value.GetType().GetProperty(name)?.GetValue(value) as string;
            if(File.Exists(path))
            {
                _paths[hash] = path;
                return;
            }
        }
    }
}

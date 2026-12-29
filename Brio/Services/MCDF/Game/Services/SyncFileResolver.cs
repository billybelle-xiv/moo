using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace Brio.MCDF.Game.Services;

// One resolver per package. Never retain a plugin instance across player checks.
internal sealed class SyncFileResolver(object cache)
{
    private readonly MethodInfo[] _methods = cache.GetType().GetMethods(
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private readonly Dictionary<string, string> _paths = new(StringComparer.OrdinalIgnoreCase);

    public async Task<Dictionary<string, string>> ResolveAsync(string[] hashes)
    {
        // PlayerSync's database-backed lookup returns Task<Dictionary<string, List<FileCacheEntity>>>.
        // The synchronous single-result overload may only have a stale or missing first entry.
        var batch = _methods.FirstOrDefault(m => m.Name == "GetAllFileCacheEntitiesByHashes"
            && m.GetParameters() is [var keys, var token, var populate]
            && keys.ParameterType.IsInstanceOfType(hashes)
            && token.ParameterType == typeof(CancellationToken) && populate.ParameterType == typeof(bool));
        if(batch != null)
        {
            try
            {
                if(await UnwrapAsync(batch.Invoke(cache, [hashes, CancellationToken.None, true])).ConfigureAwait(false)
                    is IDictionary entries)
                    foreach(DictionaryEntry entry in entries)
                        if(entry.Key is string hash)
                            Remember(hash, entry.Value);
            }
            catch(Exception) { /* Older builds may only support individual lookups. */ }
        }

        var lookups = _methods.Where(m => m.Name is "GetAllFileCacheEntitiesByHash" or "GetAllFileCachesByHash"
                or "GetFirstFileCacheEntityByHash" or "GetFileCacheByHash" or "GetByHash" or "ResolveHash")
            .Where(m => m.GetParameters() is [var first, ..] && first.ParameterType == typeof(string))
            .OrderByDescending(m => m.Name.StartsWith("GetAll", StringComparison.Ordinal)).ToArray();
        foreach(var hash in hashes)
        {
            foreach(var method in lookups)
            {
                if(_paths.ContainsKey(hash))
                    break;
                try
                {
                    var args = method.GetParameters().Select(p => p.ParameterType == typeof(CancellationToken)
                        ? (object)CancellationToken.None : p.ParameterType == typeof(bool)
                            ? p.Name == "cacheResults" : p.HasDefaultValue ? p.DefaultValue : null).ToArray();
                    args[0] = hash;
                    Remember(hash, await UnwrapAsync(method.Invoke(cache, args)).ConfigureAwait(false));
                }
                catch(Exception) { /* Try the next compatible overload. */ }
            }
        }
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
            if(!File.Exists(path))
                continue;
            try
            {
                using var stream = File.OpenRead(path);
                if(stream.Length > 0 && Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(stream))
                    .Equals(hash, StringComparison.OrdinalIgnoreCase))
                    return path;
            }
            catch(IOException) { /* Download still in progress. */ }
            catch(UnauthorizedAccessException) { }
        }
        return null;
    }

    private static async Task<object?> UnwrapAsync(object? value)
    {
        if(value is not Task task)
            return value;
        await task.ConfigureAwait(false);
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

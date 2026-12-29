using Brio.Config;
using Brio.Core;
using Brio.IPC;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace Brio.MCDF.Game.FileCache;

public class FileCacheService : IDisposable
{
    public const string CachePrefix = "{cache}";
    public const string PenumbraPrefix = "{penumbra}";
    public const string CsvSplit = "|";

    private readonly PenumbraService _penumbraService;

    private readonly Dictionary<string, List<FileCacheEntity>> _fileCaches = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    public string TempPath { get; } = Path.Join(Path.GetTempPath(), "Brio", Guid.NewGuid().ToString("N"));

    public string CacheFolder => GetTempPath();

    public FileCacheService(ConfigurationService configurationService, PenumbraService penumbraService)
    {
        _penumbraService = penumbraService;
    }

    private string GetTempPath()
    {
        if(Directory.Exists(TempPath) is false)
        {
            Directory.CreateDirectory(TempPath);
        }

        return TempPath;
    }
    public void ClearTemp()
    {
        try
        {
            if(Directory.Exists(TempPath))
            {
                Directory.Delete(TempPath, true);
            }
        }
        catch(Exception ex)
        {
            Brio.Log.Error(ex, "Failed to clear temporary files");
        }
    }

    private void AddHashedFile(FileCacheEntity fileCache)
    {
        if(!_fileCaches.TryGetValue(fileCache.Hash, out var entries) || entries is null)
        {
            _fileCaches[fileCache.Hash] = entries = [];
        }

        if(!entries.Exists(u => string.Equals(u.PrefixedFilePath, fileCache.PrefixedFilePath, StringComparison.OrdinalIgnoreCase)))
        {
            //Brio.Log.Debug("Adding to DB: {hash} => {path}", fileCache.Hash, fileCache.PrefixedFilePath);
            entries.Add(fileCache);
        }
    }
    private void RemoveHashedFile(string hash, string prefixedFilePath)
    {
        if(_fileCaches.TryGetValue(hash, out var caches))
        {
            caches?.RemoveAll(c => string.Equals(c.PrefixedFilePath, prefixedFilePath, StringComparison.Ordinal));

            if(caches?.Count == 0)
            {
                _fileCaches.Remove(hash, out var entity);
            }
        }
    }

    private FileCacheEntity? Validate(FileCacheEntity fileCache)
    {
        var file = new FileInfo(fileCache.ResolvedFilepath);
        if(!file.Exists)
        {
            RemoveHashedFile(fileCache.Hash, fileCache.PrefixedFilePath);
            return null;
        }

        if(file.Length != fileCache.Size || !string.Equals(file.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture), fileCache.LastModifiedDateTicks, StringComparison.Ordinal))
        {
            UpdateHashedFile(fileCache);
        }

        return fileCache;
    }

    private void UpdateHashedFile(FileCacheEntity fileCache, bool computeProperties = true)
    {
        //Brio.Log.Debug("Updating hash for {path}", fileCache.ResolvedFilepath);
        var oldHash = fileCache.Hash;
        var prefixedPath = fileCache.PrefixedFilePath;
        if(computeProperties)
        {
            var fi = new FileInfo(fileCache.ResolvedFilepath);
            var size = fi.Length;
            var hash = BLAKE3.HashFile(fileCache.ResolvedFilepath);
            fileCache.Size = size;
            fileCache.CompressedSize = null;
            fileCache.Hash = hash;
            fileCache.LastModifiedDateTicks = fi.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture);
        }
        RemoveHashedFile(oldHash, prefixedPath);
        AddHashedFile(fileCache);
    }

    private static string? Prefix(string path, string? root, string prefix)
    {
        if(string.IsNullOrWhiteSpace(root)) return null;
        var relative = Path.GetRelativePath(root, path);
        if(Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            return null;
        return Path.Combine(prefix, relative);
    }

    private FileCacheEntity? CreateFileEntry(string path, string? prefixed)
    {
        var fi = new FileInfo(path);
        if(!fi.Exists) return null;
        if(prefixed != null) return CreateFileCacheEntity(fi, prefixed);

        // Sync files may be evicted while an export is queued. Keep a private
        // copy and publish only after the copy completed and the hash matches.
        var hash = BLAKE3.HashFile(fi.FullName);
        var dest = Path.Combine(CacheFolder, $"ext_{hash}.bin");
        if(!File.Exists(dest) || BLAKE3.HashFile(dest) != hash)
        {
            var temp = dest + ".new";
            try
            {
                File.Copy(fi.FullName, temp, true);
                if(BLAKE3.HashFile(temp) != hash) throw new IOException("Mod changed while caching.");
                File.Move(temp, dest, true);
            }
            finally { File.Delete(temp); }
        }
        return CreateFileCacheEntity(new FileInfo(dest), Path.Combine(CachePrefix, Path.GetFileName(dest)), hash);
    }

    private FileCacheEntity? CreateFileCacheEntity(FileInfo fileInfo, string prefixedPath, string? hash = null)
    {
        hash ??= BLAKE3.HashFile(fileInfo.FullName);
        var entity = new FileCacheEntity(hash, prefixedPath, fileInfo.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture), fileInfo.Length);
        entity = ReplacePathPrefixes(entity);
        AddHashedFile(entity);
        var result = GetValidatedFileCache(entity);
        return result;
    }

    public FileCacheEntity? GetFileCacheByHash(string hash)
    {
        lock(_gate)
        {
            if(!_fileCaches.TryGetValue(hash, out var hashes)) return null;
            // Validation can remove or reindex an entry. Try every remaining
            // candidate for the requested content, in local-first order.
            foreach(var item in hashes.OrderBy(p => p.IsCacheEntry).ToArray())
            {
                var valid = GetValidatedFileCache(item);
                if(valid != null && string.Equals(valid.Hash, hash, StringComparison.OrdinalIgnoreCase))
                    return valid;
            }
            return null;
        }
    }

    public Dictionary<string, FileCacheEntity?> GetFileCachesByPaths(string[] paths)
    {
        lock(_gate)
        {
            var known = new Dictionary<string, FileCacheEntity>(StringComparer.OrdinalIgnoreCase);
            foreach(var entry in _fileCaches.Values.SelectMany(entries => entries))
                known[entry.PrefixedFilePath] = entry;
            var result = new Dictionary<string, FileCacheEntity?>(StringComparer.OrdinalIgnoreCase);
            foreach(var path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var prefixed = Prefix(path, TempPath, CachePrefix) ?? Prefix(path, _penumbraService.ModDirectory, PenumbraPrefix);
                result[path] = prefixed != null && known.TryGetValue(prefixed, out var entity)
                    ? GetValidatedFileCache(entity) : CreateFileEntry(path, prefixed);
            }
            return result;
        }
    }

    private FileCacheEntity ReplacePathPrefixes(FileCacheEntity fileCache)
    {
        var prefix = fileCache.IsCacheEntry ? CachePrefix : PenumbraPrefix;
        var root = fileCache.IsCacheEntry ? TempPath : _penumbraService.ModDirectory;
        fileCache.SetResolvedFilePath(string.IsNullOrEmpty(root) ? string.Empty
            : Path.Combine(root, fileCache.PrefixedFilePath[(prefix.Length + 1)..]));
        return fileCache;
    }

    private FileCacheEntity? GetValidatedFileCache(FileCacheEntity fileCache)
    {
        var resultingFileCache = ReplacePathPrefixes(fileCache);
        //Brio.Log.Debug("Validating {path}", fileCache.PrefixedFilePath);
        if(string.IsNullOrEmpty(resultingFileCache.ResolvedFilepath)) return null;
        resultingFileCache = Validate(resultingFileCache);
        return resultingFileCache;
    }

    public void Dispose()
    {
        ClearTemp();

        GC.SuppressFinalize(this);
    }
}

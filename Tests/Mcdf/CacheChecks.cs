using Brio.MCDF.Game.FileCache;
using Brio.MCDF.API.Data;
using Brio.IPC;
using System.Reflection;
using System.Runtime.CompilerServices;

internal static class CacheChecks
{
    public static void Run(string root)
    {
        var penumbra = (PenumbraService)RuntimeHelpers.GetUninitializedObject(typeof(PenumbraService));
        void SetRoot(string path) => typeof(PenumbraService).GetField("_penumbraModDirectory",
            BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(penumbra, path);
        var mods = Directory.CreateDirectory(Path.Combine(root, "mods")).FullName;
        string Make(string folder, string name, string value)
        {
            var path = Path.Combine(Directory.CreateDirectory(folder).FullName, name);
            File.WriteAllText(path, value);
            return path;
        }
        using var cache = new FileCacheService(null!, penumbra);
        using var other = new FileCacheService(null!, penumbra);
        if(cache.TempPath == other.TempPath) throw new Exception("Shared temp directory");
        SetRoot(mods);
        var a = Make(mods, "a.tex", "test");
        var b = Make(mods, "b.tex", "test");
        var c = Make(mods + "Extra", "c.tex", "outside");
        var entries = cache.GetFileCachesByPaths([a, b, c]);
        if(!entries[c]!.IsCacheEntry) throw new Exception("Prefix collision");
        var hash = entries[a]!.Hash;
        File.Delete(a);
        if(cache.GetFileCacheByHash(hash)?.ResolvedFilepath != b) throw new Exception("Lost alternate");
        var time = File.GetLastWriteTimeUtc(b);
        File.WriteAllText(b, "replacement");
        File.SetLastWriteTimeUtc(b, time);
        if(cache.GetFileCacheByHash(hash) != null) throw new Exception("Returned stale hash");
        var changed = cache.GetFileCachesByPaths([b])[b]!.Hash;
        File.WriteAllText(b, "same length");
        File.SetLastWriteTimeUtc(b, time.AddMinutes(1));
        if(cache.GetFileCacheByHash(changed) != null) throw new Exception("Reindexed entry returned for old hash");
        SetRoot("");
        File.WriteAllText(entries[c]!.ResolvedFilepath, "bad");
        var fresh = cache.GetFileCachesByPaths([c])[c]!;
        if(File.ReadAllText(fresh.ResolvedFilepath) != "outside") throw new Exception("Damaged cache");
        Parallel.For(0, 40, i =>
        {
            if(i % 2 == 0) cache.GetFileCachesByPaths([Make(mods, $"p{i}.tex", $"data{i}")]);
            else if(cache.GetFileCacheByHash(fresh.Hash) == null) throw new Exception("Concurrent lookup");
        });
        var x = new FileReplacement(["a.tex", "b.tex"], @"\\server\share\foo.tex");
        var y = new FileReplacement(["b.tex", "a.tex"], "//server/share/foo.tex");
        if(x.IsFileSwap || !FileReplacementComparer.Instance.Equals(x, y)) throw new Exception("Replacement identity");
        Console.WriteLine("PASS cache isolation, boundaries, fallback, rehash, repair, concurrency, UNC and alias sets");
    }
}

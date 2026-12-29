using Brio.Resources;
using Brio.Resources.Extra;
using Dalamud.Plugin;
using System;
using System.IO;

namespace Brio.Services;

public enum PathTarget
{
    User,
    Plugin,
}

public class PathMetadataService
{
    private readonly PathDatabase _db;
    private readonly string _userFile;
    private readonly string _pluginFile;

    public PathStore UserStore => _db.UserStore;
    public PathStore PluginStore => _db.PluginStore;

    public PathDatabase PathDatabase => _db;

    public PathMetadataService(GameDataProvider gameData, IDalamudPluginInterface pluginInterface, ResourceProvider resourceProvider)
    {
        _db = gameData.PathDatabase;

        var dataDir = Path.Combine(pluginInterface.GetPluginConfigDirectory(), "Data");
        _userFile = Path.Combine(dataDir, "PathStore.user.bpath");
        _pluginFile = Path.Combine(dataDir, "PathStore.plugin.bpath");

        Load(PathTarget.User);
        if(!Load(PathTarget.Plugin))
        {
            using var stream = resourceProvider.GetRawResourceStream("Data.PathStore.bpath");
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            Load(PathTarget.Plugin, ms.ToArray());
        }
    }

    public PathStore StoreFor(PathTarget target)
        => target == PathTarget.Plugin ? _db.PluginStore : _db.UserStore;
    private string FileFor(PathTarget target)
        => target == PathTarget.Plugin ? _pluginFile : _userFile;

    //

    private PathStore Stage(PathTarget target)
    {
        var original = StoreFor(target);
        return new PathStore { KeyVersion = original.KeyVersion, Entries = new(original.Entries) };
    }

    private void Commit(PathTarget target, PathStore staged)
    {
        PathDatabase.Save(FileFor(target), staged, PathStore.Magic, PathStore.FormatVersion);
        StoreFor(target).Entries = staged.Entries;
    }

    public bool Set(PathTarget target, string path, PathData meta)
    {
        var staged = Stage(target);
        _db.SetMetaData(staged, path, meta.Clone());
        return TryCommit(target, staged);
    }

    public bool Remove(PathTarget target, string path)
    {
        var staged = Stage(target);
        return _db.RemoveMetaData(staged, path) && TryCommit(target, staged);
    }

    private bool TryCommit(PathTarget target, PathStore staged)
    {
        try
        {
            Commit(target, staged);
            return true;
        }
        catch(Exception ex)
        {
            Brio.Log.Error(ex, "Failed to save path metadata store");
            Brio.NotifyError("Catalog changes could not be saved. Check the configuration folder.");
            return false;
        }
    }

    private bool Load(PathTarget target, byte[]? data = null)
    {
        try
        {
            if(data == null && !File.Exists(FileFor(target))) return false;
            var loaded = PathDatabase.Deserialize<PathStore>(data ?? File.ReadAllBytes(FileFor(target)), PathStore.Magic);
            PathDatabase.ValidateStore(loaded);
            var store = StoreFor(target);
            store.KeyVersion = loaded.KeyVersion;
            store.Entries = loaded.Entries;
            return true;
        }
        catch(Exception ex)
        {
            Brio.Log.Error(ex, $"Failed to load data for store {target}");
            return false;
        }
    }

    public bool Export(PathTarget target, string file)
    {
        try
        {
            var export = new PathMetaExport
            {
                ExportedUTC = DateTime.UtcNow.Ticks,
                DB = StoreFor(target),
            };
            PathDatabase.Save(file, export, PathMetaExport.Magic, PathMetaExport.FormatVersion);
            return true;
        }
        catch(Exception ex)
        {
            Brio.Log.Error(ex, "Failed to export path metadata store");
            Brio.NotifyError("Catalog export failed. Check the destination.");
            return false;
        }
    }
    public MergeResult Import(PathTarget target, string file, PathDatabase.ConflictPolicy policy = PathDatabase.ConflictPolicy.LastWriteWins)
    {
        var import = PathDatabase.Deserialize<PathMetaExport>(File.ReadAllBytes(file), PathMetaExport.Magic);
        var staged = Stage(target);
        var result = PathDatabase.MergeStore(staged, import, policy);
        Commit(target, staged);
        return result;
    }
}

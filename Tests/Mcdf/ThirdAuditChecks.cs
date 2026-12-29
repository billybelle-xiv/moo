using Brio.Capabilities.Posing;
using Brio.Core;
using Brio.Files;
using Brio.Game.WorldObjects.Objects;
using Brio.Resources.Extra;
using Brio.Services;
using Brio.Services.Models;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;

internal static class ThirdAuditChecks
{
    private const BindingFlags Static = BindingFlags.NonPublic | BindingFlags.Static;
    private const BindingFlags Instance = BindingFlags.NonPublic | BindingFlags.Instance;

    public static void Run(string root)
    {
        if(2000.ToName() != "2000" || 95.ToName() != "Ninety Five")
            throw new Exception("Camera name boundary");
        var bones = typeof(PosingCapability).GetMethod("HasPoseBones", Static)!.CreateDelegate<Func<PoseData, bool>>();
        var placement = typeof(PosingCapability).GetMethod("HasAbsolutePlacement", Static)!.CreateDelegate<Func<PoseData, bool>>();
        var pose = new PoseData();
        if(bones(pose) || placement(pose)) throw new Exception("Empty legacy pose");
        pose.Prop.Add("root", new());
        if(!bones(pose)) throw new Exception("Prop-only pose");
        pose.Prop.Clear();
        pose.Ornament.Add("root", new());
        pose.ModelAbsoluteValues.Scale = Vector3.One;
        if(!bones(pose) || !placement(pose)) throw new Exception("Ornament or world origin");
        Console.WriteLine("PASS camera numbering, prop and ornament poses, exact placement at origin");

        CheckCatalog(root);
        CheckEffects();
    }

    private static void CheckCatalog(string root)
    {
        var assembly = typeof(PathStore).Assembly;
        var resource = assembly.GetManifestResourceNames().Single(n => n.EndsWith(".PathStore.bpath"));
        using var stream = assembly.GetManifestResourceStream(resource)!;
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        var raw = bytes.ToArray();
        var bundled = PathDatabase.Deserialize<PathStore>(raw, PathStore.Magic);
        typeof(PathDatabase).GetMethod("ValidateStore", Static)!.Invoke(null, [bundled]);
        if(bundled.Entries.Count == 0) throw new Exception("Empty bundled catalog");
        foreach(int offset in new[] { 8, 12 })
        {
            var bad = (byte[])raw.Clone();
            bad[offset]++;
            try
            {
                PathDatabase.Deserialize<PathStore>(bad, PathStore.Magic);
                throw new Exception("Accepted unsupported catalog header");
            }
            catch(InvalidDataException) { }
        }

        var db = new PathDatabase(PathIndex.FromLines([]), PathIndex.FromLines([]), new(), new());
        var type = typeof(PathMetadataService);
        var service = (PathMetadataService)RuntimeHelpers.GetUninitializedObject(type);
        type.GetField("_db", Instance)!.SetValue(service, db);
        type.GetField("_userFile", Instance)!.SetValue(service, Path.Combine(root, "user.bpath"));
        type.GetField("_pluginFile", Instance)!.SetValue(service, Path.Combine(root, "plugin.bpath"));
        const string path = "bg/test.mdl";
        var id = PathData.Hash(path);
        foreach(var target in new[] { PathTarget.User, PathTarget.Plugin })
        {
            if(!service.Set(target, path, new PathData { Name = target.ToString(), Path = path }))
                throw new Exception("Save failed");
            service.StoreFor(target).Entries.Clear();
            if(!(bool)type.GetMethod("Load", Instance)!.Invoke(service, [target, null])! ||
                service.StoreFor(target).Entries[id].Name != target.ToString())
                throw new Exception("Catalog store persistence");
        }
        var file = Path.Combine(root, "export.briopdb");
        if(!service.Export(PathTarget.Plugin, file)) throw new Exception("Catalog export");
        var import = PathDatabase.Deserialize<PathMetaExport>(File.ReadAllBytes(file), PathMetaExport.Magic);
        import.DB.Entries[123] = new PathData { Tags = null! };
        try
        {
            PathDatabase.MergeStore(db.UserStore, import, PathDatabase.ConflictPolicy.PreferIncoming);
            throw new Exception("Invalid records accepted");
        }
        catch(InvalidDataException) { }
        // A regular file in place of the parent directory forces a write failure, even as root.
        type.GetField("_userFile", Instance)!.SetValue(service, Path.Combine(file, "cannot-write"));
        try
        {
            service.Import(PathTarget.User, file, PathDatabase.ConflictPolicy.PreferIncoming);
            throw new Exception("Broken destination accepted");
        }
        catch(IOException) { }
        if(db.UserStore.Entries[id].Name != "User") throw new Exception("Partial catalog merge");
        Console.WriteLine("PASS embedded catalog, corrupt headers, store isolation, invalid entries and failed import rollback");
    }

    private static void CheckEffects()
    {
        static byte[] Block(string tag, byte[] payload)
            => [.. Encoding.ASCII.GetBytes(tag).Reverse(), .. BitConverter.GetBytes(payload.Length), .. payload];
        static byte[] End(int frame) => Block("Item", Block("EdTm", BitConverter.GetBytes(frame)));
        var analyze = typeof(EffectLength).GetMethod("Analyze", Static)!
            .CreateDelegate<Func<ReadOnlySpan<byte>, (int, bool)>>();
        if(analyze(Block("AVFX", Block("TmLn", End(540)))) != (600, true) ||
           analyze(Block("AVFX", Block("TmLn", End(-1)))) != (600, false) ||
           analyze(Block("AVFX", Block("TmLn", [.. End(-1), .. End(900)]))) != (960, false))
            throw new Exception("Loop policy depends on scrubber length");
        var effect = (StaticVfxObject)RuntimeHelpers.GetUninitializedObject(typeof(StaticVfxObject));
        new WorldObjectDTO { VfxEvery = int.MaxValue }.GiveVfx(effect);
        if(effect.VfxRefreshIntervalSeconds != 3600 || effect.Expires > DateTime.Now.AddHours(1))
            throw new Exception("Loop deadline escaped the interval clamp");
        Console.WriteLine("PASS finite, endless and mixed VFX timelines and loop interval bounds");
    }
}

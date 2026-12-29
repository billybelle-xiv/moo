using Brio.Services;
using Brio.Services.Models;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

internal static class SceneStorage
{
    public static async Task Check(string root)
    {
        AssemblyLoadContext.Default.Resolving += (context, name) =>
        {
            var path = Path.Combine(Environment.GetEnvironmentVariable("DALAMUD_HOME") ?? "", name.Name + ".dll");
            return File.Exists(path) ? context.LoadFromAssemblyPath(Path.GetFullPath(path)) : null;
        };
        var service = (SceneService)RuntimeHelpers.GetUninitializedObject(typeof(SceneService));
        var store = typeof(SceneService).Assembly.GetType("Brio.MCDF.Game.Services.SceneFiles", true)!;
        object? Call(string method, params object[] args) =>
            store.GetMethod(method, BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, args);
        Call("Initialize", root);
        var source = (string)Call("Reserve")!;
        var autos = Path.GetDirectoryName(source)!;
        Directory.CreateDirectory(autos);
        File.WriteAllText(source, "original");
        string Auto(int n) => Path.Combine(autos, $"autosave-{n}", "SceneAutoSave.brioautosave");
        string Project(string name) => Path.Combine(root, "Data", "Projects", name, name + ".brioproj");
        Task Save(string file, bool auto, string mcdf) => (Task)Call("SaveAsync", service,
            new BrioScene { Actors = [new ActorDTO { AnamnesisCharaFile = default!, PoseFile = default!, WasMCDF = true, McdfPath = mcdf }] }, file, auto, !auto, false)!;
        string Read(string path)
        {
            var scene = service.Deserialize(File.ReadAllBytes(path));
            Call("Resolve", scene, path);
            return File.ReadAllText(scene.Actors.Single().McdfPath!);
        }
        int Count(string folder) => Directory.GetFiles(folder, "*.mcdf", SearchOption.AllDirectories).Length;
        var writer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var copies = store.Assembly.GetType("Brio.MCDF.Game.Services.CopySnapshots", true)!;
        copies.GetMethod("Track", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [source, writer.Task]);
        var pending = Save(Auto(0), true, source);
        if(pending.IsCompleted) throw new Exception("Published before verification");
        Call("Identify", source, "verified manifest"u8.ToArray());
        writer.SetResult();
        await pending;
        if(Read(Auto(0)) != "original") throw new Exception("Lost in-flight snapshot");
        await Task.WhenAll(Enumerable.Range(1, 19).Select(n => Save(Auto(n), true, source)));
        var duplicate = (string)Call("Reserve")!;
        File.WriteAllText(duplicate, "original");
        Call("Identify", duplicate, "verified manifest"u8.ToArray());
        await Save(Auto(21), true, duplicate);
        if(Read(Auto(21)) != "original") throw new Exception("Duplicate was not reusable");
        if(Count(autos) != 1) throw new Exception("Autosaves duplicated a look");
        Call("RemoveFolder", Path.GetDirectoryName(Auto(0))!, true);
        if(Read(Auto(19)) != "original" || Count(autos) != 1) throw new Exception("Rotation lost the only file");
        var project = Project("Test");
        await Save(project, false, source);
        await Save(Auto(20), true, source);
        if(Count(autos) != 0 || Count(root) != 1 || Read(Auto(1)) != "original" || Read(project) != "original")
            throw new Exception("Project transfer broke autosaves");
        var changed = (string)Call("Reserve")!;
        File.WriteAllText(changed, "changed");
        Call("Identify", changed, "different manifest"u8.ToArray());
        await Save(project, false, changed);
        if(Read(project) != "changed" || Read(project + ".bak") != "original")
            throw new Exception("Overwrite lost previous look");
        await Save(Project("Copy"), false, changed);
        Call("RemoveFolder", Path.GetDirectoryName(project)!, false);
        if(Read(Auto(20)) != "original" || Read(Project("Copy")) != "changed")
            throw new Exception("Deleting project broke other saves");
        Call("EndSession");
        await (Task)store.GetField("_tail", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        if(Read(Auto(1)) != "original") throw new Exception("Cold lookup failed");
        foreach(var folder in Directory.GetDirectories(autos))
            Call("RemoveFolder", folder, true);
        Call("EndSession");
        await (Task)store.GetField("_tail", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        if(Count(autos) != 0 || Read(Project("Copy")) != "changed") throw new Exception("Cleanup failed");
        var import = Path.Combine(root, "import.mcdf");
        File.WriteAllText(import, "manual");
        Call("RegisterImport", import, "import manifest"u8.ToArray());
        await Save(Auto(42), true, import);
        await Save(Auto(43), true, import);
        if(Count(autos) != 1) throw new Exception("Duplicate import");
        await Save(Project("Imported"), false, import);
        if(File.ReadAllText(import) != "manual" || Count(autos) != 0) throw new Exception("Moved external original");
        File.Delete(import);
        if(Read(Auto(42)) != "manual" || Read(Project("Imported")) != "manual") throw new Exception("Dependent on original");
        Console.WriteLine("PASS independent imports, pending saves, duplicate captures, cold lookup, cleanup, shared autosaves, rotation, promotion, save as, backups and owner deletion");
    }
}

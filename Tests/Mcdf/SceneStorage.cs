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
        var cameraScene = new BrioScene();
        cameraScene.Manifest.MetaData = new() { DefaultCameraLocked = true, DefaultCameraHardLocked = true, DefaultCameraColorTag = 4 };
        if(service.Deserialize(service.Serialize(cameraScene)).Manifest.MetaData is not
            { DefaultCameraLocked: true, DefaultCameraHardLocked: true, DefaultCameraColorTag: 4 })
            throw new Exception("Default camera lost hard lock or tag");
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
        var good = File.ReadAllBytes(Auto(0));
        foreach(var invalid in new[] { good[..^1], good[..15], good.ToArray() })
        {
            if(invalid.Length == good.Length) Array.Clear(invalid, "BRIOSCN".Length + sizeof(int), sizeof(int));
            try { service.Deserialize(invalid); throw new Exception("Accepted malformed scene"); }
            catch(InvalidDataException) { }
        }
        await Task.WhenAll(Enumerable.Range(1, 19).Select(n => Save(Auto(n), true, source)));
        File.WriteAllText(Directory.GetFiles(autos, "*.mcdf", SearchOption.AllDirectories).Single(), "bad");
        var duplicate = (string)Call("Reserve")!;
        File.WriteAllText(duplicate, "original");
        Call("Identify", duplicate, "verified manifest"u8.ToArray());
        await Save(Auto(21), true, duplicate);
        if(Read(Auto(21)) != "original") throw new Exception("Duplicate was not reusable");
        if(Count(autos) != 1) throw new Exception("Autosaves duplicated a look");
        Call("RemoveFolder", Path.GetDirectoryName(Auto(0))!, true);
        if(Read(Auto(19)) != "original" || Count(autos) != 1) throw new Exception("Rotation lost the only file");
        var project = Project("Test");
        Directory.CreateDirectory(project + ".new");
        try { await Save(project, false, source); throw new Exception("Write should fail"); }
        catch(UnauthorizedAccessException) { }
        catch(IOException) { }
        if(Count(autos) != 1 || Read(Auto(4)) != "original") throw new Exception("Failed promotion lost the source");
        Directory.Delete(project + ".new");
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
        var manifest = new Brio.MCDF.API.Data.MareCharaFileData { GlamourerData = "manual" };
        Call("RegisterImport", import, manifest.ToByteArray());
        void WriteImport() => Brio.MCDF.Game.Services.VerifiedMcdf.Write(import, manifest, _ => null, null);
        manifest.GlamourerData = "different";
        WriteImport();
        await Save(Auto(41), true, import);
        if(Count(autos) != 0 || service.Deserialize(File.ReadAllBytes(Auto(41))).Actors.Single().McdfPath != import)
            throw new Exception("Changed import was silently accepted");
        manifest.GlamourerData = "manual";
        WriteImport();
        var originalBytes = File.ReadAllBytes(import);
        await Save(Auto(42), true, import);
        await Save(Auto(43), true, import);
        if(Count(autos) != 1) throw new Exception("Duplicate import");
        await Save(Project("Imported"), false, import);
        if(!File.ReadAllBytes(import).SequenceEqual(originalBytes) || Count(autos) != 0) throw new Exception("Moved external original");
        File.Delete(import);
        if(Read(Auto(42)) != Read(Project("Imported"))) throw new Exception("Dependent on original");
        // One look that never got written: the scene and everybody else are still saved.
        var never = (string)Call("Reserve")!;
        var fine = (string)Call("Reserve")!;
        File.WriteAllText(fine, "fine");
        ActorDTO Person(string name, string mcdf) => new() { Name = name, AnamnesisCharaFile = default!, PoseFile = default!, WasMCDF = true, McdfPath = mcdf };
        var pair = new BrioScene { Actors = [Person("Lost", never), Person("Fine", fine), Person("Twin", never)] };
        await (Task)Call("SaveAsync", service, pair, Project("Half"), false, true, false)!;
        var half = service.Deserialize(File.ReadAllBytes(Project("Half")));
        Call("Resolve", half, Project("Half"));
        if(half.Actors.Count != 3 || half.Actors[0].McdfPath != null || half.Actors[2].McdfPath != null || !half.Actors[0].WasMCDF
            || File.ReadAllText(half.Actors[1].McdfPath!) != "fine")
            throw new Exception("A missing look cost the scene");
        Console.WriteLine("PASS scenes with a missing look, independent imports, pending saves, duplicate captures, cold lookup, cleanup, shared autosaves, rotation, promotion, save as, backups and owner deletion");
    }
}

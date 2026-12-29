using Brio.Files;
using Brio.Game.Camera;
using Brio.Game.Input;
using TypeFilter = Brio.Library.Filters.TypeFilter;
using Brio.Library.Sources;
using Brio.Services;
using Brio.Services.Models;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;

internal static class RoundTwoChecks
{
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Instance;
    private const BindingFlags Static = BindingFlags.NonPublic | BindingFlags.Static;

    public static void Run(string root)
    {
        var flip = typeof(VirtualCameraManager).GetMethod("FlipAxes", Static)!.CreateDelegate<Func<float, bool>>();
        if(flip(0) || flip(MathF.PI / 2) || !flip(MathF.PI) || flip(-MathF.Tau) || !flip(-3 * MathF.PI))
            throw new Exception("Camera axis inversion did not wrap");
        var valid = typeof(KeyboardFrame).GetMethod("IsValidKey", Static)!.CreateDelegate<Func<int, bool>>();
        if(valid(-1) || valid(0) || !valid(1) || !valid(253) || valid(254) || valid(255))
            throw new Exception("Invalid key bounds");
        var manager = (VirtualCameraManager)RuntimeHelpers.GetUninitializedObject(typeof(VirtualCameraManager));
        manager._forward = Vector3.One;
        manager._lastMousePosition = Vector2.One;
        typeof(VirtualCameraManager).GetMethod("DiscardInput", Hidden)!.Invoke(manager, null);
        if(manager._forward != Vector3.Zero || manager._lastMousePosition != Vector2.Zero)
            throw new Exception("Camera retained input");
        Console.WriteLine("PASS camera pivot wrap, pending motion and key bounds");

        var library = Path.Combine(root, "library2");
        var deep = Directory.CreateDirectory(Path.Combine(library, string.Join("/", Enumerable.Repeat("d", 43))));
        File.WriteAllText(Path.Combine(deep.FullName, "deep.mcdf"), "");
        File.WriteAllText(Path.Combine(library, "root.mcdf"), "");
        if(!OperatingSystem.IsWindows())
            Directory.CreateSymbolicLink(Path.Combine(library, "loop"), library);
        var source = new FileSource(new FileService([new MareCharacterDataFileInfo(null!, null!)]), "test", library);
        source.Scan();
        source.FilterEntries(new TypeFilter("MCDF", typeof(MareCharacterDataFile)));
        var files = source.GetFilteredEntries(true)!.OfType<FileEntry>().Select(e => Path.GetFileName(e.FilePath)).Order();
        if(!files.SequenceEqual(["deep.mcdf", "root.mcdf"])) throw new Exception("Missing or duplicated library files");
        source.Dispose();
        Console.WriteLine("PASS deep folder scan and file counts");

        var type = typeof(PresetSystem);
        var system = (PresetSystem)RuntimeHelpers.GetUninitializedObject(type);
        var folder = Path.Combine(root, "presets");
        Directory.CreateDirectory(Path.Combine(folder, "Light"));
        var field = type.GetField("_presetRoot", Hidden)!;
        field.SetValue(system, folder);
        var index = new Dictionary<PresetType, BrioPresets> { [PresetType.Light] = new() };
        type.GetField("_presets", Hidden)!.SetValue(system, index);
        var save = type.GetMethod("SavePreset", Hidden)!.MakeGenericMethod(typeof(LightDTO));
        foreach(int value in new[] { 1, 2 })
            if(!(bool)save.Invoke(system, [PresetType.Light, "Same", null, new List<LightDTO> { new() { Intensity = value } }, false])!)
                throw new Exception("Save failed");
        Directory.Move(folder, folder + "2");
        field.SetValue(system, folder + "2");
        type.GetMethod("LoadPresetData", Hidden)!.Invoke(system, [PresetType.Light]);
        var items = system.GetPresets(PresetType.Light);
        if(items.Count != 2 || items[0].Path == items[1].Path ||
            system.LoadLightPreset(items[0], false).Single().Intensity != 1 ||
            system.LoadLightPreset(items[1], false).Single().Intensity != 2)
            throw new Exception("Preset collision or stale absolute path");
        var read = type.GetMethod("Deserialize", Static)!.MakeGenericMethod(typeof(LightDTO));
        var bytes = File.ReadAllBytes(items[0].Path);
        try
        {
            read.Invoke(null, [bytes[..^1]]);
            throw new Exception("Accepted truncated preset");
        }
        catch(TargetInvocationException ex) when(ex.InnerException is InvalidDataException) { }
        var alias = items[0] with { Name = "Legacy alias" };
        index[PresetType.Light].Presets.Add(alias);
        if(!system.DeletePreset(alias) || !File.Exists(alias.Path) || !system.DeletePreset(items[0]) ||
            File.Exists(alias.Path) || !File.Exists(items.Single().Path))
            throw new Exception("Preset removal deleted wrong file");
        Console.WriteLine("PASS preset collisions, relocation, truncation and shared deletion");
    }
}

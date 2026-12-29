using Brio.Game.Actor;
using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;

internal static class NearbyChecks
{
    public static void Run()
    {
        const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Instance;
        var type = typeof(YoinkService);
        var flags = type.GetMethod("EventFlags", BindingFlags.Static | BindingFlags.NonPublic)!;
        uint Flags(bool nearby) => (uint)flags.Invoke(null, [nearby])!;
        // Check against the original native mask and the client enum in this build.
        var enumType = Assembly.Load("FFXIVClientStructs").GetType(
            "FFXIVClientStructs.FFXIV.Client.Game.Character.CharacterSetupContainer+CopyFlags", true)!;
        uint Mask(string names) => Convert.ToUInt32(Enum.Parse(enumType, names));
        if(Flags(false) != (uint.MaxValue & ~0x4u & ~0x8000u))
            throw new Exception("Changed Yoink's native copy flags");
        if(Flags(true) != (Flags(false) & ~Mask("Position, Mode, Mount, Companion, Ornament, Target")))
            throw new Exception("Nearby must retain Yoink's appearance and skip source activity");

        // Exercise the mixed queue and hide settings without accessing live objects.
        var service = (YoinkService)RuntimeHelpers.GetUninitializedObject(type);
        IList List(string field)
        {
            var member = type.GetField(field, hidden)!;
            var list = (IList)Activator.CreateInstance(member.FieldType)!;
            member.SetValue(service, list);
            return list;
        }
        var jobs = List("_jobs");
        var jobType = type.GetNestedType("Job", BindingFlags.NonPublic)!;
        var nearby = Activator.CreateInstance(jobType)!;
        jobType.GetField("Spawn")!.SetValue(nearby, (System.Numerics.Vector3.One, 1f));
        jobs.Add(nearby);
        jobs.Add(Activator.CreateInstance(jobType)!);
        if(service.Waiting != 1) throw new Exception("Nearby counted as a queued Yoink");
        var step = jobType.GetField("Step")!;
        step.SetValue(jobs[1], Enum.Parse(step.FieldType, "Arrive"));
        if(service.Waiting != 0 || !service.Busy) throw new Exception("Submitted copy offered for cancellation");

        var config = RuntimeHelpers.GetUninitializedObject(typeof(Brio.Config.ConfigurationService));
        var settings = RuntimeHelpers.GetUninitializedObject(typeof(Brio.Config.Configuration));
        var ui = typeof(Brio.Config.Configuration).GetProperty("Interface")!;
        var options = RuntimeHelpers.GetUninitializedObject(ui.PropertyType);
        ui.PropertyType.GetProperty("YoinkHidesOriginal")!.SetValue(options, true);
        ui.SetValue(settings, options);
        config.GetType().GetProperty("Configuration")!.SetValue(config, settings);
        type.GetField("_config", hidden)!.SetValue(service, config);
        var copies = List("_copies");
        var copy = type.GetNestedType("Copy", BindingFlags.NonPublic)!;
        copies.Add(Activator.CreateInstance(copy, 10UL, 201, (nint)1, true));
        var hides = type.GetMethod("HidesOriginal", [typeof(ulong)])!;
        bool Hidden(ulong id) => (bool)hides.Invoke(service, [id])!;
        if(service.HidesAnyone || Hidden(10)) throw new Exception("Nearby hid the source");
        copies.Add(Activator.CreateInstance(copy, 11UL, 202, (nint)2, false));
        if(!service.HidesAnyone || Hidden(10) || !Hidden(11)) throw new Exception("Mixed copy visibility");
        Console.WriteLine("PASS native copy flags, mixed Nearby/Yoink queue and original visibility");
    }
}

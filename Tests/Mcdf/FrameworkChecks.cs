using Brio.MCDF.Game.Services;
using System.Reflection;
using System.Runtime.CompilerServices;

// DispatchProxy keeps the test project independent of the installed Dalamud SDK version.
public class FrameworkChecks : DispatchProxy
{
    private Func<MethodInfo, object?[], object?> handler = null!;
    protected override object? Invoke(MethodInfo? method, object?[]? args) => handler(method!, args!);

    private static object Fake(Type type, Func<MethodInfo, object?[], object?> callback)
    {
        var instance = (FrameworkChecks)Create(type, typeof(FrameworkChecks));
        instance.handler = callback;
        return instance;
    }

    public static async Task Run()
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        var type = typeof(MCDFService);
        var service = RuntimeHelpers.GetUninitializedObject(type);
        var framework = type.GetField("_framework", flags)!;
        var apply = type.GetMethod("ApplyMCDF")!;
        bool dispatched = false;
        var reads = new List<string>();
        framework.SetValue(service, Fake(framework.FieldType, (method, args) =>
        {
            if(method.Name != "RunOnFrameworkThread") throw new Exception(method.Name);
            dispatched = true;
            try
            {
                var result = ((Delegate)args[0]!).DynamicInvoke();
                return typeof(Task).GetMethod("FromResult")!.MakeGenericMethod(method.GetGenericArguments()).Invoke(null, [result]);
            }
            finally { dispatched = false; }
        }));

        object? Read(MethodInfo method, object?[] args)
        {
            if(!dispatched) throw new Exception($"Worker accessed {method.Name}");
            reads.Add(method.Name);
            return method.Name switch
            {
                "get_Address" => (nint)42,
                "IsValid" => true,
                "get_ObjectKind" => Enum.Parse(method.ReturnType, "Pc"),
                "get_Name" => method.ReturnType.GetMethod("op_Implicit", [typeof(string)])!.Invoke(null, ["Test Player"]),
                _ => throw new Exception(method.Name)
            };
        }
        var actor = Fake(apply.GetParameters()[0].ParameterType, Read);
        var dalamud = type.GetField("_dalamudService", flags)!;
        var api = RuntimeHelpers.GetUninitializedObject(dalamud.FieldType);
        var table = dalamud.FieldType.GetField("_objectTable", flags)!;
        table.SetValue(api, Fake(table.FieldType, (method, _) =>
            method.Name == "get_LocalPlayer" && dispatched ? Fake(method.ReturnType, Read) : throw new Exception(method.Name)));
        dalamud.SetValue(service, api);

        // Simulate the continuation after header I/O. A self target must stop before extraction.
        bool applied = await Task.Run(() => (Task<bool>)apply.Invoke(service, [actor, null])!);
        if(applied || !reads.Contains("get_ObjectKind") || reads.Count(m => m == "get_Name") != 2 ||
            ((MCDFService)service).McdfApplicationTask != null)
            throw new Exception("MCDF target validation or self protection failed");
        var reserve = type.GetMethod("TryLoadAndApplyAsync", flags)!;
        var count = type.GetField("_currentApplicationCount", flags)!;
        count.SetValue(service, 1);
        if(reserve.Invoke(service, [actor, "ignored"]) != null || (int)count.GetValue(service)! != 1)
            throw new Exception("A busy MCDF load lost its exclusive reservation");
        count.SetValue(service, 0);
        Console.WriteLine("PASS worker MCDF load dispatches actor reads and rejects self before extraction");
    }
}

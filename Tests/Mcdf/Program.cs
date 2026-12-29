// After a Release build run dotnet run --project Tests/Mcdf
using Brio.MCDF.API.Data;
using Brio.MCDF.Game.Services;
using System.Security.Cryptography;

var dir = Directory.CreateTempSubdirectory();
try
{
    await SceneStorage.Check(Path.Combine(dir.FullName, "storage"));
    CacheChecks.Run(dir.FullName);
    EditorChecks.Run(dir.FullName);
    NearbyChecks.Run();
    await FrameworkChecks.Run();
    RoundTwoChecks.Run(dir.FullName);
    ThirdAuditChecks.Run(dir.FullName);
    var source = Path.Combine(dir.FullName, "test.tex");
    var output = Path.Combine(dir.FullName, "test.mcdf");
    var manifest = new MareCharaFileData { GlamourerData = "design" };
    void Write() => VerifiedMcdf.Write(output, manifest, _ => source, null);
    Write(); // A vanilla look has no embedded files.
    try
    {
        VerifiedMcdf.Write(output, manifest, _ => source, () => File.WriteAllText(output, "newer"), overwrite: false);
        throw new Exception("Popup overwrote a competing save");
    }
    catch(IOException) { }
    if(File.ReadAllText(output) != "newer") throw new Exception("Competing save lost");

    var bytes = new byte[1024 * 1024 + 17];
    new Random(42).NextBytes(bytes);
    File.WriteAllBytes(source, bytes);
    manifest.Files.Add(new(["a.tex", "alias.tex"], bytes.Length, Convert.ToHexString(SHA1.HashData(bytes))));
    manifest.Files.Add(new(["b.tex"], bytes.Length, Brio.Core.BLAKE3.HashFile(source)));
    manifest.FileSwaps.Add(new(["a.mdl"], "b.mdl"));
    Write();
    var good = File.ReadAllBytes(output);

    void Reject()
    {
        try
        {
            Write();
            throw new Exception("Accepted invalid export");
        }
        catch(Exception e) when(e is IOException or InvalidDataException) { }
        if(!good.SequenceEqual(File.ReadAllBytes(output)) || dir.GetFiles("*.tmp").Length != 0)
            throw new Exception("Failed write changed destination or left temporary files");
    }

    manifest.FileSwaps.Add(new(["a.tex"], "conflict.tex"));
    Reject();
    manifest.FileSwaps.RemoveAt(1);
    bytes[11] ^= 1;
    File.WriteAllBytes(source, bytes);
    Reject();
    File.WriteAllBytes(source, [1]);
    Reject();
    File.Delete(source);
    Reject();

    // The archive queue must yield to the caller and run just one job at a time.
    var active = 0;
    await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => VerifiedMcdf.OnWorker(() =>
    {
        if(Interlocked.Increment(ref active) != 1) throw new Exception("Concurrent archive jobs");
        Thread.Sleep(10);
        return Interlocked.Decrement(ref active);
    })));
    Console.WriteLine("PASS vanilla, aliases, swaps, SHA-1, BLAKE3, invalid inputs, atomic writes and worker serialization");
}
finally { dir.Delete(true); }

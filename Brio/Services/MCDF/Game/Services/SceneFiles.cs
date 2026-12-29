using Brio.Core;
using Brio.Services;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;

namespace Brio.MCDF.Game.Services;

/// <summary>Autosaves reference immutable snapshots by ID. A snapshot lives in
/// one autosave until a project takes ownership. No hard-link support required.</summary>
internal static class SceneFiles
{
    private const string Assets = "MCDFs";
    private static readonly object Queue = new(), Disk = new();
    private static readonly ConcurrentDictionary<string, string> Locations = new();
    private static readonly ConcurrentDictionary<string, string> Aliases = new();
    private static readonly Dictionary<string, string> Imports = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> Session = [];
    private static Task _tail = Task.CompletedTask;
    private static string _autos = "", _projects = "";

    internal static void Initialize(string config)
    {
        _autos = Path.Combine(config, "Data", "AutoSaves");
        _projects = Path.Combine(config, "Data", "Projects");
    }

    // Before the first save, the writer needs a stable name even if the player
    // disappears. Loose files here are working files, never autosave entries.
    internal static string Reserve()
    {
        lock(Queue)
        {
            var name = Guid.NewGuid().ToString("N") + ".mcdf";
            Session.Add(name);
            return Path.Combine(_autos, name);
        }
    }

    // The verified manifest already contains every payload hash, mapping and
    // appearance field. Hash it once on the writer, never reread textures to
    // recognize identical captures across actors or later GPose sessions.
    private static string ContentName(byte[] manifest) =>
        new Guid(SHA256.HashData(manifest).AsSpan(0, 16)).ToString("N") + ".mcdf";

    internal static void RegisterImport(string source, byte[] manifest)
    {
        if(Managed(source) && Valid(Path.GetFileName(source))) return;
        var name = ContentName(manifest);
        lock(Queue) Imports[source] = name;
    }

    internal static void Identify(string working, byte[] manifest)
    {
        if(Path.GetDirectoryName(working) != _autos) return;
        var name = ContentName(manifest);
        var canonical = Path.Combine(_autos, name);
        lock(Disk)
        {
            if(working == canonical) return;
            var owner = Locate(canonical);
            // A matching name alone does not prove an older archive survived
            // intact. Atomically replace it with the newly verified bytes.
            File.Move(working, owner, true);
            Aliases[working] = canonical;
            lock(Queue)
                if(Session.Contains(Path.GetFileName(working))) Session.Add(name);
        }
    }

    private static string Canonical(string path) => Aliases.GetValueOrDefault(path, path);

    private static bool Valid(string name) => name.EndsWith(".mcdf", StringComparison.Ordinal)
        && Guid.TryParseExact(Path.GetFileNameWithoutExtension(name), "N", out _);

    private static bool Managed(string path)
    {
        var folder = Path.GetDirectoryName(path);
        if(folder == _autos) return true;
        if(Path.GetFileName(folder) != Assets) return false;
        var root = Path.GetDirectoryName(Path.GetDirectoryName(folder));
        return root == _projects || root == _autos;
    }

    private static IEnumerable<string> Folders(string root) => Directory.Exists(root)
        ? Directory.EnumerateDirectories(root) : [];

    // Cache hits do one existence check. After a restart, look for the owner
    // by ID, so moving it never requires rewriting historical scene files.
    internal static string Locate(string source)
    {
        source = Canonical(source);
        var name = Path.GetFileName(source);
        if(!Valid(name) || !Managed(source) || File.Exists(source)) return source;
        if(Locations.TryGetValue(name, out var hit) && File.Exists(hit)) return hit;
        var working = Path.Combine(_autos, name);
        if(File.Exists(working)) return working;
        foreach(var folder in Folders(_projects).Concat(Folders(_autos)))
        {
            var candidate = Path.Combine(folder, Assets, name);
            if(File.Exists(candidate)) return Locations[name] = candidate;
        }
        return source;
    }

    internal static void Resolve(BrioScene scene, string scenePath)
    {
        foreach(var actor in scene.Actors)
        {
            if(actor.McdfPath is not { } path) continue;
            var name = Path.GetFileName(path);
            if(!Valid(name) || path != Path.Combine(Assets, name)) continue;
            var full = Path.Combine(Path.GetDirectoryName(scenePath)!, path);
            actor.McdfPath = Locate(full);
            if(Managed(full)) lock(Queue) Session.Add(name);
        }
    }

    // Freeze the scene on the framework thread. Everything that waits on an
    // archive or touches the filesystem runs in save order on a worker.
    internal static Task SaveAsync(SceneService service, BrioScene scene, string path, bool auto = false, bool keepOld = false, bool export = false)
    {
        lock(Queue)
        {
            var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach(var actor in scene.Actors)
            {
                if(actor.McdfPath is not { Length: > 0 } source) continue;
                if(!Imports.TryGetValue(source, out var name))
                {
                    if(!Managed(source) || !Valid(Path.GetFileName(source))) continue;
                    name = Path.GetFileName(Canonical(source));
                }
                files[source] = name;
                Session.Add(name);
                actor.McdfPath = Path.Combine(Assets, name);
            }
            var bytes = service.Serialize(scene);
            var previous = _tail;
            return _tail = Task.Run(async () =>
            {
                await previous.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                foreach(var source in files.Keys)
                    await CopySnapshots.WaitForWrite(source).ConfigureAwait(false);
                // An in-flight writer may only have learned its stable name
                // after capture. Patch the frozen DTO, never the live actor.
                if(files.Any(f => Aliases.ContainsKey(f.Key) && f.Value != Path.GetFileName(Canonical(f.Key))))
                {
                    var frozen = service.Deserialize(bytes);
                    foreach(var actor in frozen.Actors)
                    {
                        if(actor.McdfPath is not { } relative) continue;
                        foreach(var pair in files)
                            if(Aliases.ContainsKey(pair.Key) && relative == Path.Combine(Assets, pair.Value))
                                actor.McdfPath = Path.Combine(Assets, Path.GetFileName(Canonical(pair.Key)));
                    }
                    bytes = service.Serialize(frozen);
                }
                lock(Disk)
                {
                    var folder = Path.GetDirectoryName(path)!;
                    string Prepare(KeyValuePair<string, string> f)
                    {
                        if(Managed(f.Key) && Valid(Path.GetFileName(f.Key))) return Locate(f.Key);
                        // An explicit import was verified during extraction. Keep
                        // the original untouched and cache only one private copy.
                        var copy = Locate(Path.Combine(_autos, f.Value));
                        if(!File.Exists(copy)) CopyAtomic(f.Key, copy, f.Value);
                        return copy;
                    }
                    // One look that can't be found must not cost the whole scene: poses, lights and everyone else are still saved.
                    var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var lost = new Dictionary<string, string?>(StringComparer.Ordinal);
                    foreach(var file in files)
                    {
                        try
                        {
                            var source = Prepare(file);
                            if(!File.Exists(source)) throw new FileNotFoundException("An actor's MCDF is unavailable.", source);
                            found.Add(source);
                        }
                        catch(Exception ex) when(ex is IOException or InvalidDataException or UnauthorizedAccessException)
                        {
                            // Your own file keeps its old address: put it back there and it loads again.
                            var own = Managed(file.Key) && Valid(Path.GetFileName(file.Key));
                            lost[file.Value] = lost[Path.GetFileName(Canonical(file.Key))] = own ? null : file.Key;
                            Brio.Log?.Warning(ex, "[MCDF] A scene is saved without one look.");
                        }
                    }
                    // (two actors can share one look: it isn't lost when either of them still has it)
                    foreach(var source in found) lost.Remove(Path.GetFileName(source));
                    if(lost.Count > 0)
                    {
                        var without = service.Deserialize(bytes);
                        var names = new List<string>();
                        foreach(var actor in without.Actors)
                        {
                            if(actor.McdfPath is not { } relative || Path.GetDirectoryName(relative) != Assets
                                || !lost.TryGetValue(Path.GetFileName(relative), out var original)) continue;
                            actor.McdfPath = original;
                            names.Add(actor.Name);
                        }
                        bytes = service.Serialize(without);
                        if(!auto) SayWithout(names);
                    }
                    var sources = found.ToArray();
                    Directory.CreateDirectory(folder);
                    var rollback = new Stack<Action>();
                    try
                    {
                        foreach(var source in sources) Store(source, folder, auto, export, rollback);
                        SafeFile.Write(path, bytes, keepOld);
                    }
                    catch
                    {
                        foreach(var undo in rollback)
                        {
                            try { undo(); }
                            catch(Exception ex) { Brio.Log.Warning(ex, "Could not roll back a snapshot transfer."); }
                        }
                        throw;
                    }
                }
            });
        }
    }

    private static void SayWithout(List<string> names)
    {
        if(names.Count == 0 || UI.UIManager.Instance is null) return;
        Brio.NotifyError($"Saved, but without the MCDF of {string.Join(", ", names.Distinct())}: that file isn't there. Their pose and place are in it.");
    }

    private static void Store(string source, string folder, bool auto, bool export, Stack<Action> rollback)
    {
        var name = Path.GetFileName(source);
        var assets = Path.Combine(folder, Assets);
        Directory.CreateDirectory(assets);
        var target = Path.Combine(assets, name);
        // Tiny reference markers let retention find surviving users without
        // deserializing every autosave. They never contain arbitrary file paths.
        if(auto)
        {
            if(!File.Exists(target + ".ref"))
            {
                File.WriteAllBytes(target + ".ref", Array.Empty<byte>());
                rollback.Push(() => File.Delete(target + ".ref"));
            }
            if(Path.GetDirectoryName(source) != _autos)
            {
                Locations[name] = source;
                return;
            }
        }
        if(!File.Exists(target))
        {
            if(!export && source.StartsWith(_autos + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                File.Move(source, target);
                rollback.Push(() => File.Move(target, source));
            }
            else
            {
                // Save As must leave the other project self-contained.
                CopyAtomic(source, target);
                rollback.Push(() => File.Delete(target));
            }
        }
        if(!export) Locations[name] = target;
    }

    private static void CopyAtomic(string source, string target, string? expected = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.Copy(source, temp);
            if(expected != null)
            {
                // An imported file can change between Load and Save As.
                using var input = File.OpenRead(temp);
                using var stream = new K4os.Compression.LZ4.Legacy.LZ4Stream(input, K4os.Compression.LZ4.Legacy.LZ4StreamMode.Decompress);
                using var reader = new BinaryReader(stream);
                var manifest = API.Data.MareCharaFileHeader.FromBinaryReader(temp, reader)?.CharaFileData;
                if(manifest == null || ContentName(manifest.ToByteArray()) != expected)
                    throw new InvalidDataException("The imported MCDF changed after loading.");
                VerifiedMcdf.ReadPayload(stream, manifest);
            }
            File.Move(temp, target);
        }
        finally { File.Delete(temp); }
    }

    // Before removing an owner, transfer the file to a surviving autosave or
    // back to working storage if only the live GPose session still needs it.
    internal static void RemoveFolder(string folder, bool auto)
    {
        lock(Disk)
        {
            var assets = Path.Combine(folder, Assets);
            if(Directory.Exists(assets))
            {
                foreach(var source in Directory.EnumerateFiles(assets, "*.mcdf"))
                {
                    var name = Path.GetFileName(source);
                    if(!Valid(name)) continue;
                    var other = Folders(_projects).Where(d => d != folder)
                        .Select(d => Path.Combine(d, Assets, name)).FirstOrDefault(File.Exists);
                    string? next = other ?? Folders(_autos).Where(d => d != folder && File.Exists(Path.Combine(d, "SceneAutoSave.brioautosave")))
                        .Select(d => Path.Combine(d, Assets, name)).FirstOrDefault(f => File.Exists(f + ".ref"));
                    lock(Queue)
                        if(next == null && Session.Contains(name)) next = Path.Combine(_autos, name);
                    if(next != null && !File.Exists(next)) File.Move(source, next);
                    else File.Delete(source);
                    Locations.TryRemove(name, out _);
                }
                if(!Directory.EnumerateFileSystemEntries(assets).Any()) Directory.Delete(assets);
            }
            if(auto) Directory.Delete(folder, true);
            else if(!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch(Exception ex) { Brio.Log.Warning(ex, "Could not remove a working MCDF."); }
    }

    internal static void EndSession()
    {
        lock(Queue)
        {
            var names = Session.ToArray();
            Session.Clear();
            Imports.Clear();
            var previous = _tail;
            _tail = Task.Run(async () =>
            {
                await previous.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                foreach(var name in names)
                {
                    var path = Path.Combine(_autos, name);
                    await CopySnapshots.WaitForWrite(path).ConfigureAwait(false);
                    lock(Disk)
                    {
                        lock(Queue) if(Session.Contains(name)) continue;
                        if(Aliases.TryRemove(path, out var canonical))
                        {
                            lock(Queue)
                                if(!Session.Contains(Path.GetFileName(canonical)))
                                    TryDelete(canonical);
                        }
                        Locations.TryRemove(name, out _);
                        TryDelete(path);
                    }
                }
            });
        }
    }
}

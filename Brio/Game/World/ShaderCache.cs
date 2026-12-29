using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using TerraFX.Interop.DirectX;

namespace Brio.Game.World;

/// <summary>
/// BillyBrio: keeps BillyDrop's compiled shaders on disk. Compiling them all took several
/// seconds (the game froze the first time BillyDrop was turned on); now they're compiled
/// once in the background when BillyBrio starts, and loaded instantly after that.
/// </summary>
public static unsafe class ShaderCache
{
    private static string? s_folder;

    /// <summary>Where to keep the shaders (the plugin's own config folder).</summary>
    public static void Init(Dalamud.Plugin.IDalamudPluginInterface pi)
    {
        try
        {
            s_folder ??= Path.Combine(pi.ConfigDirectory.FullName, "ShaderCache");
            Directory.CreateDirectory(s_folder);
        }
        catch
        {
            s_folder = null;
        }
    }

    private static string? Folder
    {
        get
        {
            if(s_folder is not null)
                return s_folder;
            try
            {
                if(!Brio.TryGetService<Dalamud.Plugin.IDalamudPluginInterface>(out var pi))
                    return null;
                s_folder = Path.Combine(pi.ConfigDirectory.FullName, "ShaderCache");
                Directory.CreateDirectory(s_folder);
            }
            catch
            {
                s_folder = null;
            }
            return s_folder;
        }
    }

    private sealed class SameText : System.Collections.Generic.IEqualityComparer<(string Source, string Entry, string Target)>
    {
        // (the source is one long text that's always the same one: no need to read it to know that)
        public bool Equals((string Source, string Entry, string Target) a, (string Source, string Entry, string Target) b) => ReferenceEquals(a.Source, b.Source) && a.Entry == b.Entry && a.Target == b.Target;
        public int GetHashCode((string Source, string Entry, string Target) x) => HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(x.Source), x.Entry, x.Target);
    }
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Source, string Entry, string Target), string> s_paths = new(new SameText());

    private static string? PathFor(string source, string entry, string target)
    {
        var folder = Folder;
        if(folder is null)
            return null;
        // Asked every frame while they're being made, and it goes through the whole text of the shaders.
        return s_paths.GetOrAdd((source, entry, target), static (key, folder) =>
        {
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{key.Source}\n{key.Entry}\n{key.Target}\nv1"));
            return Path.Combine(folder, Convert.ToHexString(hash, 0, 16) + ".cso");
        }, folder);
    }

    /// <summary>The shader from the cache, or compiled now (and stored). Null on a compile error.</summary>
    public static ID3DBlob* Get(string source, string entry, string target, string name)
    {
        var path = PathFor(source, entry, target);
        try
        {
            if(path is not null && File.Exists(path))
            {
                var bytes = File.ReadAllBytes(path);
                if(bytes.Length > 0)
                {
                    ID3DBlob* blob = null;
                    if(DirectX.D3DCreateBlob((nuint)bytes.Length, &blob).SUCCEEDED && blob != null)
                    {
                        fixed(byte* b = bytes)
                            Buffer.MemoryCopy(b, blob->GetBufferPointer(), bytes.Length, bytes.Length);
                        return blob;
                    }
                }
            }
        }
        catch(Exception ex)
        {
            Brio.Log.Debug(ex, $"[BillyBrio] Couldn't read cached shader {entry}; compiling it.");
        }

        var code = CompileNow(source, entry, target, name, out var error);
        if(code == null)
        {
            Brio.Log.Error($"[FlatBG] Shader compile error ({name} {entry}): {error}");
            return null;
        }
        Store(path, code);
        return code;
    }

    private static readonly System.Collections.Generic.HashSet<string> s_warming = [];
    private static readonly System.Collections.Generic.HashSet<string> s_warmedOnce = [];

    /// <summary>
    /// True when every one of these shaders is ready on disk. Otherwise starts compiling the
    /// missing ones in the background and returns false: compiling on the game's own thread
    /// can take long enough to freeze the game (it did after an update changed the shader).
    /// </summary>
    public static bool EnsureReady(string source, string name, params (string Entry, string Target)[] shaders)
    {
        bool ready = true;
        foreach(var (entry, target) in shaders)
        {
            var path = PathFor(source, entry, target);
            if(path is null)
                return true; // no cache folder: Get compiles as before
            if(!File.Exists(path))
                ready = false;
        }
        if(ready)
            return true;
        lock(s_warming)
        {
            if(s_warming.Contains(name))
                return false; // already being compiled
            // Compiled in the background already and still missing: it doesn't compile (an error).
            // Let the caller compile it itself, so the error shows instead of waiting forever.
            if(s_warmedOnce.Contains(name))
                return true;
            s_warming.Add(name);
        }
        Brio.Log.Info($"[BillyBrio] Preparing {name} shaders in the background (first use after an update).");
        Task.Run(() =>
        {
            try
            {
                WarmNow(source, name, shaders);
            }
            finally
            {
                lock(s_warming)
                {
                    s_warming.Remove(name);
                    s_warmedOnce.Add(name);
                }
                Brio.Log.Info($"[BillyBrio] {name} shaders are ready.");
            }
        });
        return false;
    }

    /// <summary>Compiles any missing shaders in the background (so turning BillyDrop on is instant).</summary>
    public static void Warm(string source, string name, params (string Entry, string Target)[] shaders)
    {
        lock(s_warming)
        {
            if(!s_warming.Add(name))
                return;
        }
        Task.Run(() =>
        {
            try
            {
                WarmNow(source, name, shaders);
            }
            finally
            {
                lock(s_warming)
                {
                    s_warming.Remove(name);
                    s_warmedOnce.Add(name);
                }
            }
        });
    }

    private static void WarmNow(string source, string name, (string Entry, string Target)[] shaders)
    {
        {
            // Two at a time: one of BillyDrop's takes longer than all the others together. (Not more, you're still playing.)
            Parallel.ForEach(shaders, new ParallelOptions { MaxDegreeOfParallelism = 2 }, shader =>
            {
                var (entry, target) = shader;
                try
                {
                    var path = PathFor(source, entry, target);
                    if(path is null || File.Exists(path))
                        return;
                    var code = CompileNow(source, entry, target, name, out _);
                    if(code == null)
                        return;
                    Store(path, code);
                    code->Release();
                }
                catch(Exception ex)
                {
                    Brio.Log.Debug(ex, $"[BillyBrio] Background shader compile failed ({entry}).");
                }
            });
        }
    }

    private static void Store(string? path, ID3DBlob* code)
    {
        if(path is null || code == null)
            return;
        try
        {
            var bytes = new byte[(int)code->GetBufferSize()];
            fixed(byte* b = bytes)
                Buffer.MemoryCopy(code->GetBufferPointer(), b, bytes.Length, bytes.Length);
            var tmp = path + "." + Environment.CurrentManagedThreadId + ".tmp";
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, path, overwrite: true);
        }
        catch(Exception ex)
        {
            Brio.Log.Debug(ex, "[BillyBrio] Couldn't store a compiled shader.");
        }
    }

    private static ID3DBlob* CompileNow(string source, string entry, string target, string name, out string error)
    {
        error = string.Empty;
        var src = Encoding.ASCII.GetBytes(source);
        var entryBytes = Encoding.ASCII.GetBytes(entry + "\0");
        var targetBytes = Encoding.ASCII.GetBytes(target + "\0");
        var nameBytes = Encoding.ASCII.GetBytes(name + "\0");
        ID3DBlob* code = null;
        ID3DBlob* errors = null;
        fixed(byte* s = src)
        fixed(byte* e = entryBytes)
        fixed(byte* t = targetBytes)
        fixed(byte* n = nameBytes)
        {
            var hr = DirectX.D3DCompile(s, (nuint)src.Length, (sbyte*)n, null, null, (sbyte*)e, (sbyte*)t, 0, 0, &code, &errors);
            if(hr.FAILED)
            {
                error = errors != null
                    ? System.Runtime.InteropServices.Marshal.PtrToStringAnsi((nint)errors->GetBufferPointer(), (int)errors->GetBufferSize()) ?? string.Empty
                    : $"HRESULT 0x{hr.Value:X8}";
                if(errors != null) errors->Release();
                if(code != null) code->Release();
                return null;
            }
        }
        if(errors != null) errors->Release();
        return code;
    }
}

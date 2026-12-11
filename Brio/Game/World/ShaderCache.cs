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

    private static string? PathFor(string source, string entry, string target)
    {
        var folder = Folder;
        if(folder is null)
            return null;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{source}\n{entry}\n{target}\nv1"));
        return Path.Combine(folder, Convert.ToHexString(hash, 0, 16) + ".cso");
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

    /// <summary>Compiles any missing shaders in the background (so turning BillyDrop on is instant).</summary>
    public static void Warm(string source, string name, params (string Entry, string Target)[] shaders)
    {
        Task.Run(() =>
        {
            foreach(var (entry, target) in shaders)
            {
                try
                {
                    var path = PathFor(source, entry, target);
                    if(path is null || File.Exists(path))
                        continue;
                    var code = CompileNow(source, entry, target, name, out _);
                    if(code == null)
                        continue;
                    Store(path, code);
                    code->Release();
                }
                catch(Exception ex)
                {
                    Brio.Log.Debug(ex, $"[BillyBrio] Background shader compile failed ({entry}).");
                }
            }
        });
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

using Dalamud.Hooking;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using TerraFX.Interop.DirectX;
using KernelTexture = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Texture;

namespace Brio.Game.World;

/// <summary>
/// BillyBrio developer tool: records the order the game draws one frame in
/// (which pictures it draws into, how many draws, when see-through blending starts),
/// read-only. Used to find the exact moment to paint the flat background *inside*
/// the game's drawing, so hair is blended against it by the game itself.
/// Nothing is hooked until you press Record, and everything is unhooked right after.
/// </summary>
public unsafe class RenderPassRecorder : IDisposable
{
    [UnmanagedFunctionPointer(CallingConvention.ThisCall)] private delegate void OMSetRenderTargetsDelegate(nint ctx, uint num, nint ppRtv, nint dsv);
    [UnmanagedFunctionPointer(CallingConvention.ThisCall)] private delegate void DrawIndexedDelegate(nint ctx, uint count, uint start, int baseVertex);
    [UnmanagedFunctionPointer(CallingConvention.ThisCall)] private delegate void DrawDelegate(nint ctx, uint count, uint start);
    [UnmanagedFunctionPointer(CallingConvention.ThisCall)] private delegate void DrawIndexedInstancedDelegate(nint ctx, uint indexCount, uint instances, uint startIndex, int baseVertex, uint startInstance);
    [UnmanagedFunctionPointer(CallingConvention.ThisCall)] private delegate void DrawInstancedDelegate(nint ctx, uint vertexCount, uint instances, uint startVertex, uint startInstance);
    [UnmanagedFunctionPointer(CallingConvention.ThisCall)] private delegate void OMSetBlendStateDelegate(nint ctx, nint blend, nint factor, uint mask);
    [UnmanagedFunctionPointer(CallingConvention.ThisCall)] private delegate void OMSetDepthStencilStateDelegate(nint ctx, nint dss, uint stencilRef);
    [UnmanagedFunctionPointer(CallingConvention.ThisCall)] private delegate void ClearRenderTargetViewDelegate(nint ctx, nint rtv, nint color);
    [UnmanagedFunctionPointer(CallingConvention.ThisCall)] private delegate void ClearDepthStencilViewDelegate(nint ctx, nint dsv, uint flags, float depth, byte stencil);
    [UnmanagedFunctionPointer(CallingConvention.ThisCall)] private delegate void DispatchDelegate(nint ctx, uint x, uint y, uint z);
    [UnmanagedFunctionPointer(CallingConvention.ThisCall)] private delegate void CopyResourceDelegate(nint ctx, nint dst, nint src);
    [UnmanagedFunctionPointer(CallingConvention.ThisCall)] private delegate void ExecuteCommandListDelegate(nint ctx, nint list, int restore);
    [UnmanagedFunctionPointer(CallingConvention.ThisCall)] private delegate int FinishCommandListDelegate(nint ctx, int restore, nint ppList);

    private enum State { Idle, Armed, Recording }

    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly IGameInteropProvider _interop;


    private volatile State _state = State.Idle;
    private readonly StringBuilder _log = new();
    private readonly Dictionary<nint, string> _names = [];
    private readonly Dictionary<nint, string> _blendInfo = [];
    private readonly Dictionary<nint, string> _dssInfo = [];

    // The game records most of its drawing on helper threads ("deferred contexts") into
    // command lists, then plays them back in order. So each context gets its own log, and
    // a command list's log is put into the frame log where it's played back.
    private sealed class ContextLog
    {
        public readonly StringBuilder Text = new();
        public int Draws;
        public string Blend = "?";
        public string Dss = "?";
    }

    private readonly object _lock = new();
    private readonly Dictionary<nint, ContextLog> _contexts = [];
    private readonly Dictionary<nint, string> _commandLists = [];
    private readonly Dictionary<nint, bool> _isDeferred = [];
    private int _eventCount;

    public static RenderPassRecorder? Instance { get; private set; }
    public string Status { get; private set; } = string.Empty;
    public bool IsBusy => _state != State.Idle;

    public RenderPassRecorder(IDalamudPluginInterface pluginInterface, IGameInteropProvider interop)
    {
        Instance = this;
        _pluginInterface = pluginInterface;
        _interop = interop;
        _pluginInterface.UiBuilder.Draw += OnDraw;
    }

    /// <summary>Records the next whole frame the game draws.</summary>
    public void RecordOneFrame()
    {
        if(_state != State.Idle)
            return;

        try
        {
            if(!CreateHooks())
            {
                Status = "Couldn't hook the game's drawing (see log).";
                return;
            }

            NameKnownTextures();
            lock(_lock)
            {
                _contexts.Clear();
                _commandLists.Clear();
                _isDeferred.Clear();
            }
            _eventCount = 0;
            _log.Clear();
            _log.AppendLine($"BillyBrio render pass recording, {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            _log.AppendLine("Hooks:");
            _log.Append(HookInfo);
            _log.AppendLine("Known pictures:");
            foreach(var (ptr, name) in _names)
                _log.AppendLine($"  {name} = 0x{ptr:X}");
            _log.AppendLine();

            _state = State.Armed;
            Status = "Recording the next frame...";
        }
        catch(Exception ex)
        {
            Brio.Log.Error(ex, "[RenderRec] Couldn't start.");
            Status = $"Couldn't start: {ex.Message}";
            RemoveHooks();
            _state = State.Idle;
        }
    }

    // UiBuilder.Draw runs once per frame, at the end of it: a clean frame boundary.
    // Armed for one frame (so helper threads start logging their lists), then the next
    // whole frame is recorded.
    private void OnDraw()
    {
        if(_state == State.Armed)
        {
            lock(_lock)
            {
                foreach(var (ctx, log) in _contexts)
                    if(!IsDeferred(ctx)) { log.Text.Clear(); log.Draws = 0; }
            }
            _state = State.Recording;
            return;
        }

        if(_state == State.Recording)
        {
            _state = State.Idle;
            RemoveHooks();
            lock(_lock)
            {
                foreach(var (ctx, log) in _contexts)
                {
                    if(IsDeferred(ctx))
                        continue;
                    Flush(log);
                    _log.AppendLine($"##### Main drawing context 0x{ctx:X} #####");
                    _log.Append(log.Text);
                    _log.AppendLine();
                }
                _log.AppendLine($"(helper threads seen: {_contexts.Keys.Count(IsDeferred)}, command lists recorded: {_commandLists.Count})");
            }
            Save();
        }
    }

    private void Save()
    {
        try
        {
            var folder = _pluginInterface.GetPluginConfigDirectory();
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, $"RenderPasses-{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.txt");
            File.WriteAllText(path, _log.ToString());
            Status = $"Saved ({_eventCount} steps): {path}";
            Brio.Log.Info($"[RenderRec] {Status}");
        }
        catch(Exception ex)
        {
            Status = $"Couldn't save: {ex.Message}";
        }
    }

    // ---------- Naming ----------

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        public nint BaseAddress, AllocationBase;
        public uint AllocationProtect;
        public nint RegionSize;
        public uint State, Protect, Type;
    }

    [DllImport("kernel32.dll")]
    private static extern nint VirtualQuery(nint address, out MemoryBasicInformation info, nint length);

    // True if [address, address+size) is committed, readable memory (so reading it can't crash).
    private static bool IsReadable(nint address, int size)
    {
        if(address < 0x10000)
            return false;
        if(VirtualQuery(address, out var info, Marshal.SizeOf<MemoryBasicInformation>()) == 0)
            return false;
        const uint MemCommit = 0x1000, NoAccess = 0x01, Guard = 0x100;
        if(info.State != MemCommit || (info.Protect & NoAccess) != 0 || (info.Protect & Guard) != 0)
            return false;
        return address + size <= info.BaseAddress + info.RegionSize;
    }

    private void NameKnownTextures()
    {
        _names.Clear();
        var rtm = RenderTargetManager.Instance();
        if(rtm == null)
            return;

        // A shader view we know is real (the depth buffer's): every real one shares its method table.
        var depth = *(KernelTexture**)((byte*)rtm + 0x70);
        if(depth == null || depth->D3D11ShaderResourceView == null)
            return;
        var srvMethods = *(nint*)depth->D3D11ShaderResourceView;

        // Every texture in the first part of the RenderTargetManager, by offset (checked
        // carefully so nothing that isn't a texture is ever touched).
        for(int offset = 0x20; offset <= 0x400; offset += 8)
        {
            var tex = *(KernelTexture**)((byte*)rtm + offset);
            if(!IsReadable((nint)tex, 0x80))
                continue;
            var srv = (nint)tex->D3D11ShaderResourceView;
            if(!IsReadable(srv, 8) || *(nint*)srv != srvMethods)
                continue;

            ID3D11Resource* res = null;
            ((ID3D11ShaderResourceView*)srv)->GetResource(&res);
            if(res == null)
                continue;
            if(!_names.ContainsKey((nint)res))
                _names[(nint)res] = $"RTM+0x{offset:X} ({tex->ActualWidth}x{tex->ActualHeight})";
            res->Release();
        }
    }

    private string Describe(nint view)
    {
        if(view == 0)
            return "-";

        ID3D11Resource* res = null;
        ((ID3D11View*)view)->GetResource(&res);
        if(res == null)
            return "?";

        string text;
        if(_names.TryGetValue((nint)res, out var name))
        {
            text = name;
        }
        else
        {
            D3D11_TEXTURE2D_DESC desc;
            ((ID3D11Texture2D*)res)->GetDesc(&desc);
            text = $"0x{(nint)res:X} {desc.Width}x{desc.Height} {desc.Format}";
            _names[(nint)res] = text;
        }

        res->Release();
        return text;
    }

    private string DescribeBlend(nint blend)
    {
        if(blend == 0)
            return "opaque";
        if(_blendInfo.TryGetValue(blend, out var s))
            return s;
        D3D11_BLEND_DESC d;
        ((ID3D11BlendState*)blend)->GetDesc(&d);
        var rt = d.RenderTarget[0];
        s = rt.BlendEnable ? $"blend {rt.SrcBlend}/{rt.DestBlend}" : "opaque";
        _blendInfo[blend] = s;
        return s;
    }

    private string DescribeDss(nint dss, uint stencilRef)
    {
        string s;
        if(dss == 0)
        {
            s = "depth default";
        }
        else if(!_dssInfo.TryGetValue(dss, out s!))
        {
            D3D11_DEPTH_STENCIL_DESC d;
            ((ID3D11DepthStencilState*)dss)->GetDesc(&d);
            s = $"depth {(d.DepthEnable ? "test" : "off")}{(d.DepthWriteMask == D3D11_DEPTH_WRITE_MASK.D3D11_DEPTH_WRITE_MASK_ALL ? "+write" : "")}"
                + (d.StencilEnable ? $" stencil(w{d.StencilWriteMask:X2})" : "");
            _dssInfo[dss] = s;
        }
        return $"{s} ref {stencilRef}";
    }

    // ---------- Recording ----------

    private bool IsDeferred(nint ctx)
    {
        if(_isDeferred.TryGetValue(ctx, out var d))
            return d;
        d = ((ID3D11DeviceContext*)ctx)->GetType() == D3D11_DEVICE_CONTEXT_TYPE.D3D11_DEVICE_CONTEXT_DEFERRED;
        _isDeferred[ctx] = d;
        return d;
    }

    private ContextLog LogFor(nint ctx)
    {
        if(!_contexts.TryGetValue(ctx, out var log))
            _contexts[ctx] = log = new ContextLog();
        return log;
    }

    // Deferred contexts log all the time while hooked (their lists are played back later);
    // the immediate context only logs during the recorded frame.
    private bool Active(nint ctx) => _state == State.Recording || (_state == State.Armed && IsDeferred(ctx));

    private static void Flush(ContextLog log)
    {
        if(log.Draws > 0)
        {
            log.Text.AppendLine($"      {log.Draws} draws  [{log.Blend}, {log.Dss}]");
            log.Draws = 0;
        }
    }

    private void Event(nint ctx, string line)
    {
        var log = LogFor(ctx);
        Flush(log);
        log.Text.AppendLine(line);
        _eventCount++;
    }

    private void CountDraw(nint ctx)
    {
        if(_state == State.Idle)
            return;
        lock(_lock)
        {
            if(Active(ctx))
                LogFor(ctx).Draws++;
        }
    }

    // ---------- Hooks ----------
    // The game may draw through more than one D3D11 context (its own, the one Dalamud sees,
    // ReShade's wrapper, helper-thread contexts), each with its own method table. Every
    // distinct method address gets one hook; each hook remembers its own original.

    private readonly List<IDisposable> _hooks = [];
    private readonly HashSet<nint> _hooked = [];
    public string HookInfo { get; private set; } = string.Empty;

    private sealed class Holder<T> where T : Delegate { public Hook<T>? Hook; public T Original => Hook!.Original; }

    private void HookOne<T>(nint address, Func<Holder<T>, T> makeDetour) where T : Delegate
    {
        if(address == 0 || !_hooked.Add(address))
            return;
        var holder = new Holder<T>();
        holder.Hook = _interop.HookFromAddress<T>(address, makeDetour(holder));
        holder.Hook.Enable();
        _hooks.Add(holder.Hook);
    }

    private void LogEvent(nint ctx, Func<string> line)
    {
        if(_state == State.Idle)
            return;
        lock(_lock)
        {
            try { if(Active(ctx)) Event(ctx, line()); } catch { }
        }
    }

    private void HookTable(nint* v, bool deferred)
    {
        HookOne<DrawIndexedDelegate>(v[12], h => (c, a, b, e) => { CountDraw(c); h.Original(c, a, b, e); });
        HookOne<DrawDelegate>(v[13], h => (c, a, b) => { CountDraw(c); h.Original(c, a, b); });
        HookOne<DrawIndexedInstancedDelegate>(v[20], h => (c, a, b, x, y, z) => { CountDraw(c); h.Original(c, a, b, x, y, z); });
        HookOne<DrawInstancedDelegate>(v[21], h => (c, a, b, x, y) => { CountDraw(c); h.Original(c, a, b, x, y); });

        HookOne<OMSetRenderTargetsDelegate>(v[33], h => (c, n, pp, ds) =>
        {
            LogEvent(c, () =>
            {
                var sb = new StringBuilder("SET TARGETS: ");
                for(int i = 0; i < n; i++)
                    sb.Append($"[{i}] {Describe(pp == 0 ? 0 : ((nint*)pp)[i])}  ");
                sb.Append($"| depth {Describe(ds)}");
                return sb.ToString();
            });
            h.Original(c, n, pp, ds);
        });

        HookOne<OMSetBlendStateDelegate>(v[35], h => (c, b, f, m) =>
        {
            if(_state != State.Idle)
                lock(_lock) { try { if(Active(c)) { var log = LogFor(c); var t = DescribeBlend(b); if(t != log.Blend) { Flush(log); log.Blend = t; } } } catch { } }
            h.Original(c, b, f, m);
        });

        HookOne<OMSetDepthStencilStateDelegate>(v[36], h => (c, d, r) =>
        {
            if(_state != State.Idle)
                lock(_lock) { try { if(Active(c)) { var log = LogFor(c); var t = DescribeDss(d, r); if(t != log.Dss) { Flush(log); log.Dss = t; } } } catch { } }
            h.Original(c, d, r);
        });

        HookOne<DispatchDelegate>(v[41], h => (c, x, y, z) => { LogEvent(c, () => $"  compute {x}x{y}x{z}"); h.Original(c, x, y, z); });

        HookOne<CopyResourceDelegate>(v[47], h => (c, dst, src) =>
        {
            LogEvent(c, () =>
            {
                string Name(nint r) => _names.TryGetValue(r, out var n) ? n : $"0x{r:X}";
                return $"  copy {Name(src)} -> {Name(dst)}";
            });
            h.Original(c, dst, src);
        });

        HookOne<ClearRenderTargetViewDelegate>(v[50], h => (c, r, col) =>
        {
            LogEvent(c, () => { var f = (float*)col; return $"  clear {Describe(r)} to ({f[0]:0.##}, {f[1]:0.##}, {f[2]:0.##}, {f[3]:0.##})"; });
            h.Original(c, r, col);
        });

        HookOne<ClearDepthStencilViewDelegate>(v[53], h => (c, d, fl, dep, st) =>
        {
            LogEvent(c, () => $"  clear depth {Describe(d)} flags {fl} depth {dep} stencil {st}");
            h.Original(c, d, fl, dep, st);
        });

        if(!deferred)
        {
            // Playing a helper thread's command list back: its drawing happens here.
            HookOne<ExecuteCommandListDelegate>(v[58], h => (c, list, restore) =>
            {
                if(_state == State.Recording)
                {
                    lock(_lock)
                    {
                        try
                        {
                            var main = LogFor(c);
                            Flush(main);
                            main.Text.AppendLine($"=== PLAY COMMAND LIST 0x{list:X} ===");
                            main.Text.Append(_commandLists.TryGetValue(list, out var text) ? text : "    (recorded before the capture started)\n");
                            main.Text.AppendLine("=== end of list ===");
                            _eventCount++;
                        }
                        catch { }
                    }
                }
                h.Original(c, list, restore);
            });
        }
        else
        {
            // A helper thread finished a command list: keep its log under the list.
            HookOne<FinishCommandListDelegate>(v[114], h => (c, restore, pp) =>
            {
                var result = h.Original(c, restore, pp);
                if(_state != State.Idle && pp != 0)
                {
                    lock(_lock)
                    {
                        try
                        {
                            var log = LogFor(c);
                            Flush(log);
                            _commandLists[*(nint*)pp] = log.Text.ToString();
                            log.Text.Clear();
                        }
                        catch { }
                    }
                }
                return result;
            });
        }
    }

    private bool CreateHooks()
    {
        if(_hooks.Count > 0)
            return true;

        var info = new StringBuilder();
        var tables = new List<(nint Table, bool Deferred, string From)>();

        void AddDevice(ID3D11Device* device, string from)
        {
            if(device == null)
                return;
            ID3D11DeviceContext* immediate;
            device->GetImmediateContext(&immediate);
            if(immediate != null)
            {
                tables.Add(((nint)(*(nint**)immediate), false, $"{from} immediate 0x{(nint)immediate:X}"));
                immediate->Release();
            }
            ID3D11DeviceContext* deferred;
            if(device->CreateDeferredContext(0, &deferred).SUCCEEDED && deferred != null)
            {
                tables.Add(((nint)(*(nint**)deferred), true, $"{from} deferred"));
                deferred->Release();
            }
        }

        // The device Dalamud draws with...
        AddDevice((ID3D11Device*)_pluginInterface.UiBuilder.DeviceHandle, "Dalamud device");

        // ...and the game's own device and context (they can differ, e.g. with ReShade).
        var kernel = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Device.Instance();
        if(kernel != null)
        {
            AddDevice((ID3D11Device*)kernel->D3D11Forwarder, "game device");
            var gameContext = (nint)kernel->D3D11DeviceContext;
            if(gameContext != 0)
                tables.Add((*(nint*)gameContext, false, $"game context 0x{gameContext:X}"));
        }

        foreach(var (table, deferred, from) in tables)
        {
            info.AppendLine($"  hooked method table 0x{table:X} ({from})");
            HookTable((nint*)table, deferred);
        }

        HookInfo = info.ToString();
        return _hooks.Count > 0;
    }

    private void RemoveHooks()
    {
        foreach(var h in _hooks)
            h.Dispose();
        _hooks.Clear();
        _hooked.Clear();
    }

    public void Dispose()
    {
        _pluginInterface.UiBuilder.Draw -= OnDraw;
        _state = State.Idle;
        RemoveHooks();
        if(Instance == this)
            Instance = null;
    }
}

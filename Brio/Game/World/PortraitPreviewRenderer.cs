using Brio.Config;
using Brio.Game.Camera;
using Dalamud.Bindings.ImGui;
using Dalamud.Plugin;
using System;
using System.Numerics;
using System.Runtime.InteropServices;
using TerraFX.Interop.DirectX;

namespace Brio.Game.World;

/// <summary>
/// BillyBrio's own portrait previewer (no ReShade needed). In Portrait Mode the camera is turned
/// on its side, so the game draws a tall shot using the screen's full width as its height. This
/// shows that picture upright, smaller, in the middle of the screen, the same way ReShade's
/// "Vertical Previewer and Composition" does, with the same four settings (angle, scale, position),
/// so the posing tools, gizmo and post frame line up with it exactly like they do with ReShade's.
/// It's drawn after the screenshot reads the picture, so shots always come out full size.
/// The math matches VerticalPreviewMapping (written from the shader's behavior).
/// </summary>
public unsafe class PortraitPreviewRenderer : IDisposable
{
    // No double quotes in here (it's inside a C# verbatim string).
    private const string ShaderSource = @"
cbuffer Preview : register(b0)
{
    float4 A; // cos, sin, scale squared, border width
    float4 B; // screen width, screen height, preview center x, preview center y
    float4 C; // background color rgb, 1 = show the sideways picture behind instead
    float4 D; // 1 = we have the before-windows picture, unused, number of game windows, unused
    float4 R[32]; // the game's windows on screen (left, top, right, bottom in pixels)
};

Texture2D Src : register(t0);     // the picture now (scene, game windows, BillyDrop)
Texture2D Clean : register(t1);   // the scene right before the game drew its windows
SamplerState Smp : register(s0);

struct VSOut
{
    float4 pos : SV_Position;
    float2 uv : TEXCOORD0;
};

VSOut VSMain(uint id : SV_VertexID)
{
    VSOut o;
    float2 uv = float2((id << 1) & 2, id & 2);
    o.uv = uv;
    o.pos = float4(uv * float2(2, -2) + float2(-1, 1), 0, 1);
    return o;
}

int WindowIndexAt(float2 px)
{
    int n = (int)D.z;
    [loop]
    for (int k = 0; k < n; k++)
    {
        float4 r = R[k];
        if (px.x >= r.x && px.y >= r.y && px.x < r.z && px.y < r.w)
            return k;
    }
    return -1;
}

bool GameWindowAt(float2 px) { return WindowIndexAt(px) >= 0; }

// The clean copy is taken before ReShade finishes, so it's a bit off from the finished picture.
// Compare the two just outside the window's edges and color-match the patch to its surroundings.
float3 MatchedClean(float2 guv, int k)
{
    // Match the average and the contrast (spread) of the clean copy to the finished picture,
    // measured on 24 spots just outside the window's edges.
    float4 r = R[k];
    float3 sumS = 0, sumC = 0, sqS = 0, sqC = 0;
    [loop]
    for (int i = 0; i < 24; i++)
    {
        float t = (i / 4 + 0.5) / 6.0;
        float2 p;
        int side = i % 4;
        if (side == 0) p = float2(lerp(r.x, r.z, t), r.y - 5);
        else if (side == 1) p = float2(lerp(r.x, r.z, t), r.w + 5);
        else if (side == 2) p = float2(r.x - 5, lerp(r.y, r.w, t));
        else p = float2(r.z + 5, lerp(r.y, r.w, t));
        float2 uv = saturate(p / B.xy);
        float3 a = Src.SampleLevel(Smp, uv, 0).rgb;
        float3 c = Clean.SampleLevel(Smp, uv, 0).rgb;
        sumS += a; sumC += c; sqS += a * a; sqC += c * c;
    }
    float3 meanS = sumS / 24.0, meanC = sumC / 24.0;
    float3 sdS = sqrt(max(sqS / 24.0 - meanS * meanS, 0.0001));
    float3 sdC = sqrt(max(sqC / 24.0 - meanC * meanC, 0.0001));
    float3 gain = clamp(sdS / sdC, 0.5, 2.0);
    float3 c0 = Clean.SampleLevel(Smp, guv, 0).rgb;
    return saturate((c0 - meanC) * gain + meanS);
}

float4 PSMain(VSOut i) : SV_Target
{
    float2 here = i.pos.xy / B.xy;

    // The game's own windows (GPose settings...) stay upright, right where the game put them.
    if (GameWindowAt(i.pos.xy))
        return float4(Src.SampleLevel(Smp, here, 0).rgb, 1);

    // Where this spot of the screen comes from in the game's (sideways) picture:
    // game = center + R(display - previewCenter) / scale^2
    float2 d = i.pos.xy - B.zw;
    float2 r = float2(d.x * A.x + d.y * A.y, -d.x * A.y + d.y * A.x);
    float2 g = B.xy * 0.5 + r / A.z;

    // A thin edge around the preview, so you can see where the picture ends.
    float2 outside = max(-g, g - B.xy) * A.z;
    float edge = max(outside.x, outside.y);
    if (edge > 0)
    {
        if (edge < A.w)
            return float4(0.35, 0.35, 0.38, 1);
        // Behind the preview: plain dark, or the game's own sideways picture (like ReShade's previewer)
        if (C.w > 0.5)
            return float4(Src.SampleLevel(Smp, here, 0).rgb, 1);
        return float4(C.rgb, 1);
    }

    // Inside the preview: where a game window covers the sideways picture, use the clean scene
    // (taken right before the game drew its windows), or plain dark if we don't have it.
    float2 guv = g / B.xy;
    int wk = WindowIndexAt(g);
    if (wk >= 0)
    {
        if (D.x > 0.5)
            return float4(MatchedClean(guv, wk), 1);
        return float4(Src.SampleLevel(Smp, guv, 0).rgb, 1);
    }
    return float4(Src.SampleLevel(Smp, guv, 0).rgb, 1);
}
";

    [StructLayout(LayoutKind.Sequential)]
    private struct Values
    {
        public Vector4 A, B, C, D;
        public fixed float R[32 * 4];
    }

    private readonly Vector4[] _windows = new Vector4[32];
    private int _windowCount;

    /// <summary>
    /// A window you'd click on (GPose settings, menus...), not one of the game's always-on screen
    /// layers: the mouse cursor, on-screen text, the screen log, HUD bits (names starting with _),
    /// or full-screen layers like GPose photo frames (those belong to the picture).
    /// </summary>
    private static bool IsRealWindow(string name)
    {
        if(string.IsNullOrEmpty(name) || name.StartsWith('_'))
            return false;
        if(name.Equals("CursorAddon", StringComparison.OrdinalIgnoreCase) || name.Equals("ScreenLog", StringComparison.OrdinalIgnoreCase))
            return false;
        return !(name.Contains("Stamp", StringComparison.OrdinalIgnoreCase) || name.Contains("Image", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Frame", StringComparison.OrdinalIgnoreCase) || name.Contains("Filter", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Where the game's own windows are right now (read from the game, not guessed from pixels).</summary>
    private void ReadGameWindows()
    {
        _windowCount = 0;
        var manager = FFXIVClientStructs.FFXIV.Client.UI.RaptureAtkUnitManager.Instance();
        if(manager == null)
            return;
        var screen = ImGui.GetIO().DisplaySize;
        float screenArea = Math.Max(1f, screen.X * screen.Y);
        var list = manager->AtkUnitManager.AllLoadedUnitsList;
        int count = Math.Min((int)list.Count, 256);
        for(int i = 0; i < count && _windowCount < _windows.Length; i++)
        {
            var addon = list.Entries[i].Value;
            if(addon == null || !addon->IsVisible || addon->RootNode == null)
                continue;
            if(!IsRealWindow(addon->NameString))
                continue;
            float scale = addon->Scale <= 0 ? 1f : addon->Scale;
            float x = addon->X, y = addon->Y;
            float w = addon->RootNode->Width * scale, h = addon->RootNode->Height * scale;
            if(w < 2 || h < 2 || w * h > screenArea * 0.4f)
                continue;
            _windows[_windowCount++] = new Vector4(x, y, x + w, y + h);
        }
    }

    // ---------- Keeping the game's windows upright ----------
    // The game draws the scene, then its own windows on top, then Dalamud draws ours. We take
    // the scene right before the game's windows (BackgroundInjector spots the moment) and right
    // after (first thing in our own drawing): where those two differ is a game window.

    private ID3D11Texture2D* _clean;
    private ID3D11ShaderResourceView* _cleanSrv;
    private ID3D11Texture2D* _withUi;
    private ID3D11ShaderResourceView* _withUiSrv;
    private uint _snapW, _snapH;
    private int _snapFormat;
    private bool _haveClean;        // the before-windows picture was taken this frame
    private int _framesWithoutClean;
    private bool _loggedClean;

    /// <summary>Couldn't find when the game draws its windows: they're hidden while the preview is on instead.</summary>
    public bool WindowsFallback { get; private set; }

    /// <summary>The picture Dalamud draws into (seen from our own drawing), for spotting the game's windows.</summary>
    public nint LastScreenPicture;

    private bool EnsureSnap(D3D11_TEXTURE2D_DESC rt)
    {
        if(_clean != null && _snapW == rt.Width && _snapH == rt.Height && _snapFormat == (int)rt.Format)
            return true;
        ReleaseSnaps();
        if(!MakeTex(rt, out _clean, out _cleanSrv))
        {
            ReleaseSnaps();
            return false;
        }
        _snapW = rt.Width;
        _snapH = rt.Height;
        _snapFormat = (int)rt.Format;
        return true;
    }

    private bool MakeTex(D3D11_TEXTURE2D_DESC rt, out ID3D11Texture2D* tex, out ID3D11ShaderResourceView* srv)
    {
        tex = null;
        srv = null;
        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = rt.Width, Height = rt.Height, MipLevels = 1, ArraySize = 1, Format = rt.Format,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
            Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE,
        };
        ID3D11Texture2D* t;
        if(_device->CreateTexture2D(&desc, null, &t).FAILED)
            return false;
        var srvDesc = new D3D11_SHADER_RESOURCE_VIEW_DESC
        {
            Format = TypedFormat(rt.Format),
            ViewDimension = D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_TEXTURE2D,
        };
        srvDesc.Texture2D.MipLevels = 1;
        ID3D11ShaderResourceView* v;
        if(_device->CreateShaderResourceView((ID3D11Resource*)t, &srvDesc, &v).FAILED)
        {
            t->Release();
            return false;
        }
        tex = t;
        srv = v;
        return true;
    }

    private void ReleaseSnaps()
    {
        if(_cleanSrv != null) { _cleanSrv->Release(); _cleanSrv = null; }
        if(_clean != null) { _clean->Release(); _clean = null; }
        if(_withUiSrv != null) { _withUiSrv->Release(); _withUiSrv = null; }
        if(_withUi != null) { _withUi->Release(); _withUi = null; }
    }

    /// <summary>Called by BackgroundInjector inside the game's drawing, right before its first window.</summary>
    public void GrabBeforeWindows(ID3D11DeviceContext* ctx, nint screenPicture)
    {
        if(_device == null || screenPicture == 0)
            return;
        var res = (ID3D11Resource*)screenPicture;
        D3D11_TEXTURE2D_DESC desc;
        ((ID3D11Texture2D*)res)->GetDesc(&desc);
        if(desc.SampleDesc.Count != 1 || !EnsureSnap(desc))
            return;
        ctx->CopyResource((ID3D11Resource*)_clean, res);
        if(!_loggedClean)
        {
            _loggedClean = true;
            Brio.Log.Info($"[PortraitPreview] Found when the game draws its windows ({desc.Width}x{desc.Height}): they stay upright.");
        }
    }

    [UnmanagedCallersOnly]
    private static void GrabWithWindowsCallback(nint drawList, nint cmd)
    {
        try { Instance?.GrabWithWindows(); }
        catch(Exception ex) { Brio.Log.Warning(ex, "[PortraitPreview] Couldn't take the picture with the game's windows."); }
    }

    // First thing in our own drawing: the scene plus the game's windows, before anything of ours.
    private void GrabWithWindows()
    {
        if(_context == null)
            return;
        if(BackgroundInjector.Instance is { } inj)
            inj.InImGui = true; // from here on, draws are ours/Dalamud's, not the game's windows
        ID3D11RenderTargetView* rtv = null;
        ID3D11DepthStencilView* dsv = null;
        _context->OMGetRenderTargets(1, &rtv, &dsv);
        if(dsv != null) dsv->Release();
        if(rtv == null)
            return;
        ID3D11Resource* res = null;
        rtv->GetResource(&res);
        try
        {
            LastScreenPicture = (nint)res;
        }
        finally
        {
            if(res != null) res->Release();
            rtv->Release();
        }
    }

    /// <summary>Called first thing each frame (before anything else is drawn), when the preview is on.</summary>
    public void QueueFirst()
    {
        try
        {
            var inj = BackgroundInjector.Instance;
            // Normally the end of our drawing does this. When that got skipped, bloom and particles waited for it from then on.
            if(inj is not null)
                inj.InImGui = false;
            if(_failed || !ShouldShow || inj is null)
            {
                if(inj is not null)
                {
                    inj.WantBeforeWindows = false;
                    inj.BeforeWindowsDone = false;
                }
                _haveClean = false;
                if(!FlatBackgroundRenderer.IsCapturing && (_clean != null || _copy != null))
                {
                    ReleaseSnaps(); // give the video memory back
                    ReleaseCopy();
                }
                SetFallback(false);
                return;
            }
            if(_device == null && !Initialize())
                return;

            // Did the game's drawing this frame hand us the before-windows picture?
            _haveClean = inj.BeforeWindowsDone;
            inj.BeforeWindowsDone = false;
            inj.ScreenPicture = LastScreenPicture;
            inj.WantBeforeWindows = !WindowsFallback;
            if(!WindowsFallback)
                inj.EnsureReady();

            // Not found for a while with real windows on screen: just note it (once). The windows still
            // stay upright; only the bits of them inside the preview can't be cleaned up.
            if(_haveClean)
                _framesWithoutClean = 0;
            else if(AnyGameWindowShown() && ++_framesWithoutClean == 120)
                Brio.Log.Warning("[PortraitPreview] Couldn't find when the game draws its windows this time: bits of them may show sideways inside the preview.");

            ReadGameWindows();

            var dlist = ImGui.GetBackgroundDrawList();
            delegate* unmanaged<nint, nint, void> cbk = &GrabWithWindowsCallback;
            ImGui.AddCallback(dlist, (delegate*<ImDrawListPtr, ImDrawCmdPtr, void>)(nint)cbk, null);
            ImGui.AddCallback(dlist, ImDrawCallbackEnum.ResetRenderState);
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "[PortraitPreview] Keeping the game's windows upright failed.");
        }
    }

    private void SetFallback(bool on)
    {
        if(WindowsFallback == on)
            return;
        WindowsFallback = on;
        global::Brio.Game.GPose.GameWindowHider.PreviewHide = on;
        if(!on)
            _framesWithoutClean = 0;
    }

    private static bool AnyGameWindowShown()
    {
        var manager = FFXIVClientStructs.FFXIV.Client.UI.RaptureAtkUnitManager.Instance();
        if(manager == null)
            return false;
        var list = manager->AtkUnitManager.AllLoadedUnitsList;
        int count = Math.Min((int)list.Count, 256);
        for(int i = 0; i < count; i++)
        {
            var addon = list.Entries[i].Value;
            if(addon != null && addon->IsVisible && IsRealWindow(addon->NameString))
                return true;
        }
        return false;
    }

    /// <summary>On when Portrait Mode is on, the Vertical Previewer fix is on, and "use BillyBrio's own previewer" is ticked.</summary>
    public static bool ShouldShow
    {
        get
        {
            var posing = ConfigurationService.Instance.Configuration.Posing;
            if(!posing.BuiltInVerticalPreview || !posing.VerticalPreviewCompat)
                return false;
            if(!FilmLook.InGPose || FlatBackgroundRenderer.IsCapturing)
                return false; // while a screenshot is being taken the screen shows the real (sideways) picture
            return VirtualCameraManager.Instance?.CurrentCamera?.IsPortraitMode == true;
        }
    }

    private static Values MakeValues(uint width, uint height)
    {
        var posing = ConfigurationService.Instance.Configuration.Posing;
        float theta = global::Brio.UI.VerticalPreviewMapping.AngleRadiansFor(posing);
        var (k, center) = global::Brio.UI.VerticalPreviewMapping.Placement(new Vector2(width, height), posing);
        return new Values
        {
            A = new Vector4(MathF.Cos(theta), MathF.Sin(theta), k, 2f),
            B = new Vector4(width, height, center.X, center.Y),
            C = new Vector4(0.035f, 0.035f, 0.04f, posing.BuiltInPreviewShowBehind ? 1f : 0f),
            D = new Vector4(0f, 0.03f, 0f, 0f),
        };
    }

    private readonly IDalamudPluginInterface _pluginInterface;
    private ID3D11Device* _device;
    private ID3D11DeviceContext* _context;
    private ID3D11VertexShader* _vs;
    private ID3D11PixelShader* _ps;
    private ID3D11Buffer* _cb;
    private ID3D11SamplerState* _sampler;
    private ID3D11RasterizerState* _raster;
    private ID3D11BlendState* _blend;
    private ID3D11Texture2D* _copy;
    private ID3D11ShaderResourceView* _copySrv;
    private uint _copyW, _copyH;
    private int _copyFormat;
    private bool _failed;

    public static PortraitPreviewRenderer? Instance { get; private set; }
    public string Status { get; private set; } = "";

    public PortraitPreviewRenderer(IDalamudPluginInterface pluginInterface)
    {
        Instance = this;
        _pluginInterface = pluginInterface;
        // Compiled the first time it's needed (most people never turn it on).
    }

    /// <summary>Called by BillyDrop's renderer every frame, after its own work is queued.</summary>
    public void Queue()
    {
        try
        {
            if(_failed || !ShouldShow)
                return;
            if(_device == null && !Initialize())
                return;
            var dlist = ImGui.GetBackgroundDrawList();
            delegate* unmanaged<nint, nint, void> cbk = &DrawCallback;
            ImGui.AddCallback(dlist, (delegate*<ImDrawListPtr, ImDrawCmdPtr, void>)(nint)cbk, null);
            ImGui.AddCallback(dlist, ImDrawCallbackEnum.ResetRenderState);
        }
        catch(Exception ex)
        {
            _failed = true;
            Status = ex.Message;
            Brio.Log.Warning(ex, "[PortraitPreview] Turned off after an error.");
        }
    }

    [UnmanagedCallersOnly]
    private static void DrawCallback(nint drawList, nint cmd)
    {
        try
        {
            Instance?.Render();
        }
        catch(Exception ex)
        {
            if(Instance is { } r)
            {
                r._failed = true;
                r.Status = ex.Message;
            }
            Brio.Log.Error(ex, "[PortraitPreview] Drawing failed; turning it off.");
        }
        finally
        {
            if(BackgroundInjector.Instance is { } inj)
                inj.InImGui = false; // our drawing is done: the game's next frame comes next
        }
    }

    private bool Initialize()
    {
        if(!ShaderCache.EnsureReady(ShaderSource, "BillyBrioPortraitPreview", [("VSMain", "vs_5_0"), ("PSMain", "ps_5_0")]))
        {
            Status = "Getting the portrait preview ready...";
            return false;
        }
        var handle = _pluginInterface.UiBuilder.DeviceHandle;
        if(handle == 0)
            return false;
        _device = (ID3D11Device*)handle;
        _device->AddRef();
        ID3D11DeviceContext* context;
        _device->GetImmediateContext(&context);
        _context = context;

        var vsCode = ShaderCache.Get(ShaderSource, "VSMain", "vs_5_0", "BillyBrioPortraitPreview");
        var psCode = ShaderCache.Get(ShaderSource, "PSMain", "ps_5_0", "BillyBrioPortraitPreview");
        if(vsCode == null || psCode == null)
            return Fail("Couldn't compile the portrait preview shader (see log).");
        ID3D11VertexShader* vs = null;
        ID3D11PixelShader* ps = null;
        bool okVs = _device->CreateVertexShader(vsCode->GetBufferPointer(), vsCode->GetBufferSize(), null, &vs).SUCCEEDED;
        bool okPs = _device->CreatePixelShader(psCode->GetBufferPointer(), psCode->GetBufferSize(), null, &ps).SUCCEEDED;
        vsCode->Release();
        psCode->Release();
        if(!okVs || !okPs)
        {
            if(vs != null) vs->Release();
            if(ps != null) ps->Release();
            return Fail("Couldn't create the portrait preview shaders.");
        }
        _vs = vs;
        _ps = ps;

        var cbDesc = new D3D11_BUFFER_DESC
        {
            ByteWidth = (uint)((sizeof(Values) + 15) & ~15),
            Usage = D3D11_USAGE.D3D11_USAGE_DYNAMIC,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER,
            CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_WRITE,
        };
        ID3D11Buffer* cb;
        if(_device->CreateBuffer(&cbDesc, null, &cb).FAILED)
            return Fail("Couldn't create the portrait preview buffer.");
        _cb = cb;

        var samplerDesc = new D3D11_SAMPLER_DESC
        {
            Filter = D3D11_FILTER.D3D11_FILTER_MIN_MAG_MIP_LINEAR,
            AddressU = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
            AddressV = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
            AddressW = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
            ComparisonFunc = D3D11_COMPARISON_FUNC.D3D11_COMPARISON_NEVER,
            MaxLOD = float.MaxValue,
        };
        ID3D11SamplerState* sampler;
        if(_device->CreateSamplerState(&samplerDesc, &sampler).FAILED)
            return Fail("Couldn't create the portrait preview sampler.");
        _sampler = sampler;

        var rasterDesc = new D3D11_RASTERIZER_DESC
        {
            FillMode = D3D11_FILL_MODE.D3D11_FILL_SOLID,
            CullMode = D3D11_CULL_MODE.D3D11_CULL_NONE,
            DepthClipEnable = true,
        };
        ID3D11RasterizerState* raster;
        if(_device->CreateRasterizerState(&rasterDesc, &raster).FAILED)
            return Fail("Couldn't create the portrait preview rasterizer.");
        _raster = raster;

        // Write color only (like the camera filter).
        var blendDesc = new D3D11_BLEND_DESC();
        blendDesc.RenderTarget[0].BlendEnable = false;
        blendDesc.RenderTarget[0].RenderTargetWriteMask = (byte)(D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_RED
            | D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_GREEN | D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_BLUE);
        ID3D11BlendState* blend;
        if(_device->CreateBlendState(&blendDesc, &blend).FAILED)
            return Fail("Couldn't create the portrait preview blend state.");
        _blend = blend;

        Status = "Ready.";
        return true;
    }

    private bool Fail(string message)
    {
        _failed = true;
        Status = message;
        Brio.Log.Warning($"[PortraitPreview] {message}");
        return false;
    }

    private static DXGI_FORMAT TypedFormat(DXGI_FORMAT format) => format switch
    {
        DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_TYPELESS => DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM,
        DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_TYPELESS => DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
        DXGI_FORMAT.DXGI_FORMAT_R10G10B10A2_TYPELESS => DXGI_FORMAT.DXGI_FORMAT_R10G10B10A2_UNORM,
        DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_TYPELESS => DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT,
        _ => format,
    };

    private bool EnsureCopy(D3D11_TEXTURE2D_DESC rt)
    {
        if(_copy != null && _copyW == rt.Width && _copyH == rt.Height && _copyFormat == (int)rt.Format)
            return true;
        ReleaseCopy();
        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = rt.Width, Height = rt.Height, MipLevels = 1, ArraySize = 1, Format = rt.Format,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
            Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE,
        };
        ID3D11Texture2D* tex;
        if(_device->CreateTexture2D(&desc, null, &tex).FAILED)
            return false;
        var srvDesc = new D3D11_SHADER_RESOURCE_VIEW_DESC
        {
            Format = TypedFormat(rt.Format),
            ViewDimension = D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_TEXTURE2D,
        };
        srvDesc.Texture2D.MipLevels = 1;
        ID3D11ShaderResourceView* srv;
        if(_device->CreateShaderResourceView((ID3D11Resource*)tex, &srvDesc, &srv).FAILED)
        {
            tex->Release();
            return false;
        }
        _copy = tex;
        _copySrv = srv;
        _copyW = rt.Width;
        _copyH = rt.Height;
        _copyFormat = (int)rt.Format;
        return true;
    }

    private void ReleaseCopy()
    {
        if(_copySrv != null) { _copySrv->Release(); _copySrv = null; }
        if(_copy != null) { _copy->Release(); _copy = null; }
    }

    private void Render()
    {
        if(_context == null || !ShouldShow)
            return;

        ID3D11RenderTargetView* rtv = null;
        ID3D11DepthStencilView* dsv = null;
        _context->OMGetRenderTargets(1, &rtv, &dsv);
        if(dsv != null) dsv->Release();
        if(rtv == null)
            return;

        ID3D11Resource* res = null;
        rtv->GetResource(&res);
        try
        {
            D3D11_TEXTURE2D_DESC desc;
            ((ID3D11Texture2D*)res)->GetDesc(&desc);
            if(!EnsureCopy(desc))
                return;

            _context->OMSetRenderTargets(0, null, null);
            _context->CopyResource((ID3D11Resource*)_copy, res);
            _context->OMSetRenderTargets(1, &rtv, null);

            var values = MakeValues(desc.Width, desc.Height);
            bool windows = _haveClean && _clean != null && _snapW == desc.Width && _snapH == desc.Height;
            values.D.X = windows ? 1f : 0f;
            values.D.Z = _windowCount;
            for(int k = 0; k < _windowCount; k++)
            {
                values.R[k * 4 + 0] = _windows[k].X;
                values.R[k * 4 + 1] = _windows[k].Y;
                values.R[k * 4 + 2] = _windows[k].Z;
                values.R[k * 4 + 3] = _windows[k].W;
            }
            D3D11_MAPPED_SUBRESOURCE mapped;
            if(_context->Map((ID3D11Resource*)_cb, 0, D3D11_MAP.D3D11_MAP_WRITE_DISCARD, 0, &mapped).SUCCEEDED)
            {
                *(Values*)mapped.pData = values;
                _context->Unmap((ID3D11Resource*)_cb, 0);
            }

            var viewport = new D3D11_VIEWPORT { TopLeftX = 0, TopLeftY = 0, Width = desc.Width, Height = desc.Height, MinDepth = 0, MaxDepth = 1 };
            _context->RSSetViewports(1, &viewport);
            _context->RSSetState(_raster);
            float* blendFactor = stackalloc float[4] { 0, 0, 0, 0 };
            _context->OMSetBlendState(_blend, blendFactor, 0xFFFFFFFF);
            _context->OMSetDepthStencilState(null, 0);
            _context->IASetInputLayout(null);
            _context->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            _context->VSSetShader(_vs, null, 0);
            _context->PSSetShader(_ps, null, 0);
            var cb = _cb;
            _context->PSSetConstantBuffers(0, 1, &cb);
            var srvs = stackalloc ID3D11ShaderResourceView*[3];
            srvs[0] = _copySrv;
            srvs[1] = windows ? _cleanSrv : _copySrv;
            srvs[2] = _copySrv;
            _context->PSSetShaderResources(0, 3, srvs);
            var smp = _sampler;
            _context->PSSetSamplers(0, 1, &smp);
            _context->Draw(3, 0);
            var none = stackalloc ID3D11ShaderResourceView*[3];
            none[0] = null; none[1] = null; none[2] = null;
            _context->PSSetShaderResources(0, 3, none);
        }
        finally
        {
            if(res != null) res->Release();
            rtv->Release();
        }
    }

    public void Dispose()
    {
        ReleaseSnaps();
        global::Brio.Game.GPose.GameWindowHider.PreviewHide = false;
        if(BackgroundInjector.Instance is { } injector)
            injector.WantBeforeWindows = false;
        ReleaseCopy();
        if(_blend != null) _blend->Release();
        if(_raster != null) _raster->Release();
        if(_sampler != null) _sampler->Release();
        if(_cb != null) _cb->Release();
        if(_ps != null) _ps->Release();
        if(_vs != null) _vs->Release();
        if(_context != null) _context->Release();
        if(_device != null) _device->Release();
        _blend = null; _raster = null; _sampler = null; _cb = null; _ps = null; _vs = null; _context = null; _device = null;
        Instance = null;
        GC.SuppressFinalize(this);
    }
}

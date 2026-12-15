using Dalamud.Bindings.ImGui;
using Dalamud.Plugin;
using System;
using System.Numerics;
using System.Runtime.InteropServices;
using TerraFX.Interop.DirectX;

namespace Brio.Game.World;

/// <summary>
/// BillyBrio: draws the camera filter (CameraFilter) over the game's picture, after BillyDrop.
/// Screenshots are taken before this runs; normal ones get the same filter on the CPU.
/// </summary>
public unsafe class CameraFilterRenderer : IDisposable
{
    // No double quotes in here (it's inside a C# verbatim string).
    private const string ShaderSource = @"
cbuffer Grade : register(b0)
{
    float4 A;      // exposure, contrast, saturation, temperature
    float4 B;      // tint, split amount, split balance, look
    float4 Shadow; // rgb, look amount
    float4 High;   // rgb, glow
    float4 C;      // glow threshold, vignette, width, height
};

Texture2D Src : register(t0);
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

float Lum(float3 c) { return dot(c, float3(0.2126, 0.7152, 0.0722)); }
float3 Overlay(float3 a, float3 b) { return a < 0.5 ? 2.0 * a * b : 1.0 - 2.0 * (1.0 - a) * (1.0 - b); }

float3 Grade(float3 c, float2 uv)
{
    c *= A.x;
    float t = A.w;
    c *= float3(1.0 + 0.12 * t, 1.0 + 0.02 * t, 1.0 - 0.18 * t);
    float m = B.x;
    c *= float3(1.0 + 0.06 * m, 1.0 - 0.10 * m, 1.0 + 0.06 * m);
    c = saturate(c);

    int look = (int)(B.w + 0.5);
    if (look > 0 && Shadow.w > 0)
    {
        float l = Lum(c);
        float3 lk = c;
        if (look == 1) lk = lerp(Overlay(c, l.xxx), l.xxx, 0.35);
        else if (look == 2) lk = float3(smoothstep(0.05, 0.95, c.r) * 1.05, smoothstep(0.0, 1.0, c.g) * 0.98 + 0.02, c.b * 0.75 + 0.12);
        else if (look == 3) { lk = c * 0.85 + 0.07; lk = lerp(Lum(lk).xxx, lk, 0.8) + float3(0.02, 0.01, -0.01); }
        else if (look == 4) lk = l.xxx * float3(1.07, 0.86, 0.62) + float3(0.02, 0, 0);
        else if (look == 5) lk = lerp(Shadow.rgb, High.rgb, smoothstep(0.0, 1.0, l));
        else if (look == 6) lk = saturate((l - 0.5) * 1.15 + 0.5).xxx;
        else if (look == 7) { lk = float3(pow(c.r, 0.95) * 1.06, c.g, pow(c.b, 1.1) * 0.88); lk = lk * 0.94 + 0.04; }
        else if (look == 8) lk = c + float3(-0.05, 0.02, 0.06) * (1.0 - l) + float3(0.05, 0.01, -0.04) * l;
        c = lerp(c, saturate(lk), saturate(Shadow.w));
    }

    if (B.y > 0)
    {
        float l = Lum(c);
        float w = smoothstep(0.0, 1.0, saturate(l + B.z * 0.5));
        float3 tone = lerp(Shadow.rgb, High.rgb, w);
        c = lerp(c, Overlay(c, tone), saturate(B.y));
    }

    c = (c - 0.5) * A.y + 0.5;
    c = lerp(Lum(c).xxx, c, A.z);

    if (C.y > 0)
    {
        float2 d = (uv - 0.5) * float2(C.z / max(C.w, 1.0), 1.0);
        c *= 1.0 - C.y * smoothstep(0.35, 0.95, length(d));
    }
    return saturate(c);
}

float4 PSMain(VSOut i) : SV_Target
{
    float3 c = Src.SampleLevel(Smp, i.uv, 0).rgb;
    if (High.w > 0)
    {
        float aspect = C.w / max(C.z, 1.0);
        float thr = C.x;
        float3 sum = 0;
        [unroll] for (int k = 0; k < 12; k++)
        {
            float ring = k < 6 ? 0.012 : 0.03;
            float ang = (k < 6 ? k : (k - 6) + 0.5) * 1.0471975512;
            float2 off = float2(cos(ang), sin(ang)) * ring;
            float3 s = Src.SampleLevel(Smp, i.uv + float2(off.x * aspect, off.y), 0).rgb;
            float b = max(0.0, Lum(s) - thr) / (1.0 - thr);
            sum += s * b;
        }
        float3 g = saturate(sum / 12.0 * High.w * 1.5);
        c = 1.0 - (1.0 - c) * (1.0 - g);
    }
    return float4(Grade(c, i.uv), 1);
}
";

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

    public static CameraFilterRenderer? Instance { get; private set; }
    public string Status { get; private set; } = "";

    public CameraFilterRenderer(IDalamudPluginInterface pluginInterface)
    {
        Instance = this;
        _pluginInterface = pluginInterface;
        ShaderCache.Warm(ShaderSource, "BillyBrioCameraFilter", [("VSMain", "vs_5_0"), ("PSMain", "ps_5_0")]);
    }

    /// <summary>Called by BillyDrop's renderer every frame, after its own work is queued.</summary>
    public void Queue()
    {
        try
        {
            if(_failed || !CameraFilter.IsActive || !FilmLook.InGPose)
                return;
            // Transparent screenshots measure the background by flashing colors: leave those frames alone.
            if(FlatBackgroundRenderer.IsCapturing && !FlatBackgroundRenderer.NormalScreenshotMode)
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
            Brio.Log.Warning(ex, "[CameraFilter] Turned off after an error.");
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
            Brio.Log.Error(ex, "[CameraFilter] Drawing failed; turning it off.");
        }
    }

    private bool Initialize()
    {
        if(!ShaderCache.EnsureReady(ShaderSource, "BillyBrioCameraFilter", [("VSMain", "vs_5_0"), ("PSMain", "ps_5_0")]))
        {
            Status = "Getting the camera filter ready...";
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

        var vsCode = ShaderCache.Get(ShaderSource, "VSMain", "vs_5_0", "BillyBrioCameraFilter");
        var psCode = ShaderCache.Get(ShaderSource, "PSMain", "ps_5_0", "BillyBrioCameraFilter");
        if(vsCode == null || psCode == null)
            return Fail("Couldn't compile the camera filter shader (see log).");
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
            return Fail("Couldn't create the camera filter shaders.");
        }
        _vs = vs;
        _ps = ps;

        var cbDesc = new D3D11_BUFFER_DESC
        {
            ByteWidth = (uint)((sizeof(CameraFilter.Values) + 15) & ~15),
            Usage = D3D11_USAGE.D3D11_USAGE_DYNAMIC,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER,
            CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_WRITE,
        };
        ID3D11Buffer* cb;
        if(_device->CreateBuffer(&cbDesc, null, &cb).FAILED)
            return Fail("Couldn't create the camera filter buffer.");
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
            return Fail("Couldn't create the camera filter sampler.");
        _sampler = sampler;

        var rasterDesc = new D3D11_RASTERIZER_DESC
        {
            FillMode = D3D11_FILL_MODE.D3D11_FILL_SOLID,
            CullMode = D3D11_CULL_MODE.D3D11_CULL_NONE,
            DepthClipEnable = true,
        };
        ID3D11RasterizerState* raster;
        if(_device->CreateRasterizerState(&rasterDesc, &raster).FAILED)
            return Fail("Couldn't create the camera filter rasterizer.");
        _raster = raster;

        // Write color only: keep whatever alpha the picture has.
        var blendDesc = new D3D11_BLEND_DESC();
        blendDesc.RenderTarget[0].BlendEnable = false;
        blendDesc.RenderTarget[0].RenderTargetWriteMask = (byte)(D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_RED
            | D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_GREEN | D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_BLUE);
        ID3D11BlendState* blend;
        if(_device->CreateBlendState(&blendDesc, &blend).FAILED)
            return Fail("Couldn't create the camera filter blend state.");
        _blend = blend;

        Status = "Ready.";
        return true;
    }

    private bool Fail(string message)
    {
        _failed = true;
        Status = message;
        Brio.Log.Warning($"[CameraFilter] {message}");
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
        if(_context == null || !CameraFilter.IsActive)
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

            var values = CameraFilter.Snapshot(desc.Width, desc.Height);
            D3D11_MAPPED_SUBRESOURCE mapped;
            if(_context->Map((ID3D11Resource*)_cb, 0, D3D11_MAP.D3D11_MAP_WRITE_DISCARD, 0, &mapped).SUCCEEDED)
            {
                *(CameraFilter.Values*)mapped.pData = values;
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
            var srv = _copySrv;
            _context->PSSetShaderResources(0, 1, &srv);
            var smp = _sampler;
            _context->PSSetSamplers(0, 1, &smp);
            _context->Draw(3, 0);
            ID3D11ShaderResourceView* none = null;
            _context->PSSetShaderResources(0, 1, &none);
        }
        finally
        {
            if(res != null) res->Release();
            rtv->Release();
        }
    }

    public void Dispose()
    {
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

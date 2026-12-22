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
    float4 C; // background color rgb, unused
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

float4 PSMain(VSOut i) : SV_Target
{
    // Where this spot of the screen comes from in the game's (sideways) picture:
    // game = center + R(display - previewCenter) / scale^2
    float2 d = i.pos.xy - B.zw;
    float2 r = float2(d.x * A.x + d.y * A.y, -d.x * A.y + d.y * A.x);
    float2 g = B.xy * 0.5 + r / A.z;

    // A thin edge around the preview, so you can see where the picture ends.
    float2 outside = max(-g, g - B.xy) * A.z;
    float edge = max(outside.x, outside.y);
    if (edge > 0)
        return float4(edge < A.w ? float3(0.35, 0.35, 0.38) : C.rgb, 1);

    return float4(Src.SampleLevel(Smp, g / B.xy, 0).rgb, 1);
}
";

    [StructLayout(LayoutKind.Sequential)]
    private struct Values
    {
        public Vector4 A, B, C;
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
        float s = Math.Clamp(posing.VerticalPreviewScale, 0.5f, 1f);
        return new Values
        {
            A = new Vector4(MathF.Cos(theta), MathF.Sin(theta), s * s, 2f),
            B = new Vector4(width, height, posing.VerticalPreviewPosX * width, posing.VerticalPreviewPosY * height),
            C = new Vector4(0.035f, 0.035f, 0.04f, 0f),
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

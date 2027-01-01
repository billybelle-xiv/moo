using Dalamud.Hooking;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using TerraFX.Interop.DirectX;
using KernelTexture = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Texture;

namespace Brio.Game.World;

/// <summary>
/// BillyBrio: paints the flat background color *inside* the game's drawing, at the moment
/// the solid parts of the scene are finished and before anything see-through (fine hair
/// strands, lace, effects) is drawn. The game then blends hair against your color itself
/// and runs all its effects on top, exactly like its normal rendering.
///
/// From a frame recording: the game draws the lit scene into its main picture
/// (RenderTargetManager +0x68), and the first blended draw into that picture starts the
/// see-through part. Right before that draw, the background pixels (the ones the game
/// didn't mark as a character in the stencil) are painted with a full-screen triangle,
/// using the game's own depth/stencil buffer, so nothing has to be guessed.
/// </summary>
public unsafe class BackgroundInjector : IDisposable
{
    [UnmanagedFunctionPointer(CallingConvention.ThisCall)] private delegate void OMSetRenderTargetsDelegate(nint ctx, uint num, nint ppRtv, nint dsv);
    [UnmanagedFunctionPointer(CallingConvention.ThisCall)] private delegate void OMSetBlendStateDelegate(nint ctx, nint blend, nint factor, uint mask);
    [UnmanagedFunctionPointer(CallingConvention.ThisCall)] private delegate void OMSetDepthStencilStateDelegate(nint ctx, nint dss, uint stencilRef);
    [UnmanagedFunctionPointer(CallingConvention.ThisCall)] private delegate void DrawIndexedDelegate(nint ctx, uint count, uint start, int baseVertex);
    [UnmanagedFunctionPointer(CallingConvention.ThisCall)] private delegate void DrawDelegate(nint ctx, uint count, uint start);
    [UnmanagedFunctionPointer(CallingConvention.ThisCall)] private delegate void DrawIndexedInstancedDelegate(nint ctx, uint indexCount, uint instances, uint startIndex, int baseVertex, uint startInstance);
    [UnmanagedFunctionPointer(CallingConvention.ThisCall)] private delegate void DrawInstancedDelegate(nint ctx, uint vertexCount, uint instances, uint startVertex, uint startInstance);

    private const int MainPictureOffset = 0x68;

    private const string ShaderSource = @"
cbuffer InjectParams : register(b0)
{
    float4 Color;   // linear, before the game's color grading
    float  Depth;   // where the triangle sits (distance mode)
    float  Count;   // things you spawned
    float2 Size;    // the part of the picture the game uses, in pixels
    float4 Lens;    // depth -> metres
    float4 Cam;     // the camera, and the way into the picture (1 metre deep) at the top left corner, plus what's added right and down
    float4 Ray0;
    float4 RayX;
    float4 RayY;
    float4 PropMin[48];
    float4 PropMax[48];
};

Texture2D<float> DepthCopy : register(t0);

float4 VSMain(uint id : SV_VertexID) : SV_Position
{
    float2 uv = float2((id << 1) & 2, id & 2);
    return float4(uv * float2(2, -2) + float2(-1, 1), Depth, 1);
}

float4 PSMain(float4 pos : SV_Position) : SV_Target
{
    return float4(Color.rgb, 1);
}

// The same, but around the things you spawned: the game has no mark for those, so it's where they are that counts.
float4 PSProps(float4 pos : SV_Position) : SV_Target
{
    float d = DepthCopy.Load(int3(int2(pos.xy), 0));
    float denom = d * Lens.y - Lens.x;
    if (d > 0.0 && d < 1.0 && abs(denom) > 1e-12)
    {
        float away = abs((Lens.z - d * Lens.w) / denom);
        float2 uv = pos.xy / Size;
        float3 p = Cam.xyz + (Ray0.xyz + RayX.xyz * uv.x + RayY.xyz * uv.y) * away;
        float slack = 0.06 + away * 0.006; // (the camera may have moved a little since)
        [loop] for (int i = 0; i < (int)Count; i++)
        {
            if (all(p >= PropMin[i].xyz - slack) && all(p <= PropMax[i].xyz + slack))
                discard;
        }
    }
    return float4(Color.rgb, 1);
}";

    [StructLayout(LayoutKind.Sequential)]
    private struct InjectParams
    {
        public Vector4 Color;
        public float Depth;
        public float Count;
        public Vector2 Size;
        public Vector4 Lens, Cam, Ray0, RayX, RayY;
        public fixed float PropMin[MostProps * 4];
        public fixed float PropMax[MostProps * 4];
    }

    public const int MostProps = 48;

    /// <summary>The boxes around what you spawned (before Enabled is set).</summary>
    public readonly Vector4[] PropMin = new Vector4[MostProps], PropMax = new Vector4[MostProps];
    public int PropCount;

    // The game's depth, copied: it can't be read while it's being drawn into.
    private ID3D11PixelShader* _psProps;
    private ID3D11Texture2D* _depthCopy;
    private ID3D11ShaderResourceView* _depthView;
    private D3D11_TEXTURE2D_DESC _depthLike;
    private bool _noDepthCopy;

    private bool CopyDepth(ID3D11DeviceContext* c, ID3D11DepthStencilView* dsv)
    {
        if(_noDepthCopy || _psProps == null)
            return false;
        ID3D11Resource* from = null;
        dsv->GetResource(&from);
        if(from == null)
            return false;
        try
        {
            D3D11_TEXTURE2D_DESC desc;
            ((ID3D11Texture2D*)from)->GetDesc(&desc);
            if(_depthCopy == null || desc.Width != _depthLike.Width || desc.Height != _depthLike.Height || desc.Format != _depthLike.Format)
            {
                ReleaseDepthCopy();
                _depthLike = desc;
                var view = desc.Format switch
                {
                    DXGI_FORMAT.DXGI_FORMAT_R24G8_TYPELESS => DXGI_FORMAT.DXGI_FORMAT_R24_UNORM_X8_TYPELESS,
                    DXGI_FORMAT.DXGI_FORMAT_R32G8X24_TYPELESS => DXGI_FORMAT.DXGI_FORMAT_R32_FLOAT_X8X24_TYPELESS,
                    _ => DXGI_FORMAT.DXGI_FORMAT_UNKNOWN,
                };
                var like = desc;
                like.BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE;
                like.MiscFlags = like.CPUAccessFlags = 0;
                like.Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT;
                var look = new D3D11_SHADER_RESOURCE_VIEW_DESC { Format = view, ViewDimension = D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_TEXTURE2D };
                look.Texture2D.MipLevels = 1;
                ID3D11Texture2D* t;
                ID3D11ShaderResourceView* srv;
                if(view == DXGI_FORMAT.DXGI_FORMAT_UNKNOWN || desc.SampleDesc.Count != 1 || desc.ArraySize != 1 || _device->CreateTexture2D(&like, null, &t).FAILED)
                {
                    _noDepthCopy = true;
                    Brio.Log.Warning($"[FlatBG] Can't copy the game's depth ({desc.Format}): things you spawned are told apart by distance.");
                    return false;
                }
                _depthCopy = t;
                if(_device->CreateShaderResourceView((ID3D11Resource*)t, &look, &srv).FAILED)
                {
                    ReleaseDepthCopy();
                    _noDepthCopy = true;
                    return false;
                }
                _depthView = srv;
            }
            c->CopyResource((ID3D11Resource*)_depthCopy, from);
            return true;
        }
        finally
        {
            from->Release();
        }
    }

    private void ReleaseDepthCopy()
    {
        if(_depthView != null) _depthView->Release();
        if(_depthCopy != null) _depthCopy->Release();
        _depthView = null;
        _depthCopy = null;
    }

    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly IGameInteropProvider _interop;

    private Hook<OMSetRenderTargetsDelegate>? _omSetRenderTargets;
    private Hook<OMSetBlendStateDelegate>? _omSetBlendState;
    private Hook<OMSetDepthStencilStateDelegate>? _omSetDepthStencilState;
    private nint _currentDss;
    private readonly System.Collections.Generic.Dictionary<nint, bool> _dssDepthTest = [];
    private Hook<DrawIndexedDelegate>? _drawIndexed;
    private Hook<DrawDelegate>? _draw;
    private Hook<DrawIndexedInstancedDelegate>? _drawIndexedInstanced;
    private Hook<DrawInstancedDelegate>? _drawInstanced;

    private ID3D11Device* _device;
    private ID3D11VertexShader* _vs;
    private ID3D11PixelShader* _ps;
    private ID3D11Buffer* _cb;
    private ID3D11RasterizerState* _rasterizer;
    private ID3D11DepthStencilState* _stencilMode;   // paint where the character bit isn't set
    private ID3D11DepthStencilState* _depthMode;     // paint what's farther than the triangle
    private ID3D11DepthStencilState* _charFarMode;   // character-marked pixels with nothing solid there (see-through strand leftovers)
    private bool _failed;

    // What the game has bound right now (tracked through the hooks).
    private nint _boundTarget;
    private bool _watchDraws; // the bound picture is one we're waiting for: look at the draws into it
    private nint _currentBlend;
    private readonly System.Collections.Generic.Dictionary<nint, bool> _blendIsAlpha = [];

    [ThreadStatic] private static bool t_busy;

    // Set by the flat background each frame.
    public volatile bool Enabled;
    public nint MainPicture;            // the game's main picture (resource) to paint into
    public Vector3 LinearColor;         // what to paint (before the game's color grading)
    public bool StencilMode = true;     // true: paint non-characters; false: paint beyond DepthValue
    public float DepthValue;            // depth of "farther than your characters" (distance mode)
    public byte CharacterBit = 8;

    /// <summary>True if the background was painted inside the game's drawing this frame.</summary>
    public volatile bool InjectedThisFrame;
    // The low-resolution character layer was blended into the main picture this frame
    // (it comes right before the see-through drawing).
    public volatile bool SawCharacterLayer;

    public string Status { get; private set; } = "Not started.";
    public static BackgroundInjector? Instance { get; private set; }

    // ---------- BillyBrio portrait previewer: the scene right before the game draws its windows ----------
    public volatile bool WantBeforeWindows;  // the previewer wants it this frame
    public volatile bool BeforeWindowsDone;  // taken this frame
    public volatile bool InImGui;            // our/Dalamud's drawing is going on: not the game's windows
    public nint ScreenPicture;               // the picture Dalamud draws into (seen from our side)

    private bool IsScreenPicture(nint target)
    {
        if(target == 0)
            return false;
        if(target == ScreenPicture)
            return true;
        var kernel = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Device.Instance();
        if(kernel == null || kernel->SwapChain == null || kernel->SwapChain->BackBuffer == null)
            return false;
        return target == (nint)kernel->SwapChain->BackBuffer->D3D11Texture2D;
    }

    private readonly System.Collections.Generic.Dictionary<nint, bool> _blendOn = [];

    private bool IsBlending(nint blend)
    {
        if(blend == 0)
            return false;
        if(_blendOn.TryGetValue(blend, out var b))
            return b;
        D3D11_BLEND_DESC d;
        ((ID3D11BlendState*)blend)->GetDesc(&d);
        b = d.RenderTarget[0].BlendEnable;
        _blendOn[blend] = b;
        return b;
    }

    // The game's windows are drawn blended into the screen picture, after the scene is put there.
    private void CheckBeforeWindows(nint ctx)
    {
        bool bloom = WantFinishing && !BloomDone;
        bool preview = WantBeforeWindows && !BeforeWindowsDone;
        if(t_busy || (!bloom && !preview) || InImGui || _presenting)
            return;
        if(!IsScreenPicture(_boundTarget) || !IsBlending(_currentBlend))
            return;
        // The bloom first, so the previewer's picture has it too.
        if(bloom)
            ApplyBloom(ctx, _boundTarget);
        if(!preview)
            return;
        t_busy = true;
        try
        {
            PortraitPreviewRenderer.Instance?.GrabBeforeWindows((ID3D11DeviceContext*)ctx, _boundTarget);
            BeforeWindowsDone = true;
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "[PortraitPreview] Taking the picture before the game's windows failed.");
            WantBeforeWindows = false;
        }
        finally
        {
            t_busy = false;
        }
    }

    // ---------- BillyBrio background bloom ----------
    public volatile bool WantBloom;     // on this frame
    public volatile bool WantParticles; // on this frame (drawn right after the bloom)
    public volatile bool WantLens;      // on this frame (BillyBrio's depth of field, before the bloom)
    private bool WantFinishing => WantBloom || WantParticles || WantLens;
    public volatile bool BloomDone;     // already drawn this frame (both)
    public bool SeesFrameEnd => _present != null;
    private bool _presenting;           // the game is showing the frame (ReShade and Dalamud draw in here)

    private delegate void PresentDelegate(FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.SwapChain* swapChain);
    private Hook<PresentDelegate>? _present;

    private void ApplyBloom(nint ctx, nint screenPicture)
    {
        BloomDone = true; // once per frame, whatever happens
        t_busy = true;
        var c = (ID3D11DeviceContext*)ctx;
        ID3D11PixelShader* gameShader = null;
        bool stoodBy = false;
        try
        {
            stoodBy = StandBy(c, &gameShader);
            if(WantLens)
                LensBlur.Instance?.Apply(c, screenPicture);
        }
        catch(Exception ex)
        {
            WantLens = false;
            LensBlur.Instance?.Stop(ex);
        }
        try
        {
            if(WantBloom)
                BackgroundBloom.Instance?.Apply(c, screenPicture);
        }
        catch(Exception ex)
        {
            WantBloom = false;
            BackgroundBloom.Instance?.Stop(ex);
        }
        try
        {
            if(WantParticles)
                ParticleRenderer.Instance?.Apply(c, screenPicture);
        }
        catch(Exception ex)
        {
            WantParticles = false;
            ParticleRenderer.Instance?.Stop(ex);
        }
        finally
        {
            if(stoodBy)
            {
                // The game's own shader again: this is what makes ReShade's add-on get ready for the game's draw.
                c->PSSetShader(gameShader, null, 0);
                if(gameShader != null)
                    gameShader->Release();
            }
            t_busy = false;
        }
    }

    // ReShade can run before the game's windows with its Effect Shader Toggler add-on (REST). It waits for the
    // shader the windows use, then runs every effect on the next draw, into whatever picture is bound. That's
    // the very moment we draw at, so it ran ReShade on one of our small work pictures instead of the screen, and
    // ReShade looked switched off. It lets go of the next draw as soon as it sees another shader it knows. It only
    // knows shaders made on the game's own device (ours are made on Dalamud's), so one of those goes first.
    private ID3D11PixelShader* _standBy;
    private bool _standByFailed;

    private bool StandBy(ID3D11DeviceContext* c, ID3D11PixelShader** gameShader)
    {
        if(_standBy == null)
        {
            if(_standByFailed)
                return false;
            ID3D11Device* device = null;
            c->GetDevice(&device); // from the game's drawing itself, so ReShade is told about the new shader
            var code = device == null ? null : Compile("PSMain", "ps_5_0");
            if(code != null)
            {
                ID3D11PixelShader* made;
                if(device->CreatePixelShader(code->GetBufferPointer(), code->GetBufferSize(), null, &made).SUCCEEDED)
                    _standBy = made;
                code->Release();
            }
            if(device != null)
                device->Release();
            if(_standBy == null)
            {
                _standByFailed = true;
                Brio.Log.Warning("[Bloom] Couldn't make the stand-by shader: ReShade's Effect Shader Toggler may skip its effects.");
                return false;
            }
        }
        c->PSGetShader(gameShader, null, null);
        c->PSSetShader(_standBy, null, 0);
        return true;
    }

    // The game is about to show the frame, with ReShade and Dalamud drawing inside this call. With no game
    // windows on screen (hidden, or during a screenshot) the bloom hasn't been drawn yet: last chance.
    private void PresentDetour(FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.SwapChain* swapChain)
    {
        if(WantFinishing && !BloomDone && swapChain != null)
        {
            var kernel = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Device.Instance();
            if(kernel != null && kernel->SwapChain == swapChain && kernel->D3D11DeviceContext != null && swapChain->BackBuffer != null)
                ApplyBloom((nint)kernel->D3D11DeviceContext, (nint)swapChain->BackBuffer->D3D11Texture2D);
        }
        _presenting = true;
        try
        {
            _present!.Original(swapChain);
        }
        finally
        {
            _presenting = false;
            BloomDone = false; // next frame
        }
    }

    public BackgroundInjector(IDalamudPluginInterface pluginInterface, IGameInteropProvider interop)
    {
        Instance = this;
        _pluginInterface = pluginInterface;
        _interop = interop;
        ShaderCache.Init(pluginInterface);
        ShaderCache.Warm(ShaderSource, "BillyBrioInject", ("VSMain", "vs_5_0"), ("PSMain", "ps_5_0"), ("PSProps", "ps_5_0"));
    }

    // ---------- Setup ----------

    /// <summary>Hooks the game's drawing (once). Safe to call every frame.</summary>
    public bool EnsureReady()
    {
        if(_failed)
            return false;
        _lastNeeded = System.Diagnostics.Stopwatch.GetTimestamp();
        if(_omSetRenderTargets != null)
        {
            if(!_hooksOn)
                SwitchHooks(true);
            return true;
        }

        try
        {
            // Shaders are compiled in the background, never on the game's thread.
            if(!ShaderCache.EnsureReady(ShaderSource, "BillyBrioInject", ("VSMain", "vs_5_0"), ("PSMain", "ps_5_0"), ("PSProps", "ps_5_0")))
                return false;

            var kernel = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Device.Instance();
            if(kernel == null || kernel->D3D11Forwarder == null || kernel->D3D11DeviceContext == null)
                return false;

            _device = (ID3D11Device*)kernel->D3D11Forwarder;
            _device->AddRef();

            if(!CreateObjects())
                return Fail("Couldn't create the drawing objects.");

            var vtable = *(nint**)kernel->D3D11DeviceContext;
            _drawIndexed = _interop.HookFromAddress<DrawIndexedDelegate>(vtable[12], DrawIndexedDetour);
            _draw = _interop.HookFromAddress<DrawDelegate>(vtable[13], DrawDetour);
            _drawIndexedInstanced = _interop.HookFromAddress<DrawIndexedInstancedDelegate>(vtable[20], DrawIndexedInstancedDetour);
            _drawInstanced = _interop.HookFromAddress<DrawInstancedDelegate>(vtable[21], DrawInstancedDetour);
            _omSetBlendState = _interop.HookFromAddress<OMSetBlendStateDelegate>(vtable[35], OMSetBlendStateDetour);
            _omSetRenderTargets = _interop.HookFromAddress<OMSetRenderTargetsDelegate>(vtable[33], OMSetRenderTargetsDetour);
            _omSetDepthStencilState = _interop.HookFromAddress<OMSetDepthStencilStateDelegate>(vtable[36], OMSetDepthStencilStateDetour);

            try
            {
                _present = _interop.HookFromAddress<PresentDelegate>((nint)FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.SwapChain.Addresses.Present.Value, PresentDetour);
            }
            catch(Exception ex)
            {
                // Only the background bloom needs it (when the game's windows are hidden); BillyDrop doesn't.
                _present = null;
                Brio.Log.Warning(ex, "[Bloom] Couldn't watch for the end of the frame: background bloom only shows while a game window is on screen.");
            }

            SwitchHooks(true);
            Status = "Ready.";
            Brio.Log.Info("[FlatBG] In-game background painting is ready.");
            return true;
        }
        catch(Exception ex)
        {
            Brio.Log.Error(ex, "[FlatBG] Couldn't set up in-game background painting.");
            return Fail(ex.Message);
        }
    }

    // ---------- Stepping out of the way ----------
    // With BillyDrop, BillyBloom, the particles and the previewer all off, the hooks come off the game's
    // drawing entirely, so the game runs exactly like it would without them.
    private bool _hooksOn;
    private long _lastNeeded;
    private const double UnhookAfterSeconds = 5;

    /// <summary>Call every frame (from the game's update, not while a frame is being shown).</summary>
    public void RestWhenIdle()
    {
        if(!_hooksOn || Enabled || WantFinishing || WantBeforeWindows)
            return;
        if(System.Diagnostics.Stopwatch.GetElapsedTime(_lastNeeded).TotalSeconds < UnhookAfterSeconds)
            return;
        SwitchHooks(false);
    }

    private void SwitchHooks(bool on)
    {
        // What the game had bound while we weren't looking is unknown.
        _boundTarget = 0;
        _watchDraws = false;
        _currentBlend = 0;
        _currentDss = 0;
        BloomDone = false;
        _hooksOn = on;

        if(on)
        {
            _omSetDepthStencilState?.Enable(); _omSetBlendState?.Enable(); _omSetRenderTargets?.Enable();
            _drawIndexed?.Enable(); _draw?.Enable(); _drawIndexedInstanced?.Enable(); _drawInstanced?.Enable();
            _present?.Enable();
        }
        else
        {
            _drawIndexed?.Disable(); _draw?.Disable(); _drawIndexedInstanced?.Disable(); _drawInstanced?.Disable();
            _omSetDepthStencilState?.Disable(); _omSetBlendState?.Disable(); _omSetRenderTargets?.Disable();
            _present?.Disable();
        }
    }

    private bool Fail(string message)
    {
        _failed = true;
        Status = message;
        RemoveHooks();
        return false;
    }

    private bool CreateObjects()
    {
        var vsCode = Compile("VSMain", "vs_5_0");
        var psCode = Compile("PSMain", "ps_5_0");
        if(vsCode == null || psCode == null)
            return false;

        ID3D11VertexShader* vs;
        ID3D11PixelShader* ps;
        bool ok = _device->CreateVertexShader(vsCode->GetBufferPointer(), vsCode->GetBufferSize(), null, &vs).SUCCEEDED
               & _device->CreatePixelShader(psCode->GetBufferPointer(), psCode->GetBufferSize(), null, &ps).SUCCEEDED;
        vsCode->Release();
        psCode->Release();
        if(!ok)
            return false;
        _vs = vs;
        _ps = ps;
        var propsCode = Compile("PSProps", "ps_5_0");
        if(propsCode != null)
        {
            ID3D11PixelShader* props;
            if(_device->CreatePixelShader(propsCode->GetBufferPointer(), propsCode->GetBufferSize(), null, &props).SUCCEEDED)
                _psProps = props;
            propsCode->Release();
        }

        var cbDesc = new D3D11_BUFFER_DESC
        {
            ByteWidth = (uint)((sizeof(InjectParams) + 15) & ~15),
            Usage = D3D11_USAGE.D3D11_USAGE_DYNAMIC,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER,
            CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_WRITE,
        };
        ID3D11Buffer* cb;
        if(_device->CreateBuffer(&cbDesc, null, &cb).FAILED)
            return false;
        _cb = cb;

        var rasterDesc = new D3D11_RASTERIZER_DESC
        {
            FillMode = D3D11_FILL_MODE.D3D11_FILL_SOLID,
            CullMode = D3D11_CULL_MODE.D3D11_CULL_NONE,
            DepthClipEnable = false,
        };
        ID3D11RasterizerState* rs;
        if(_device->CreateRasterizerState(&rasterDesc, &rs).FAILED)
            return false;
        _rasterizer = rs;

        // Stencil mode: paint only where (stencil & character bit) == 0. It also writes a
        // depth just behind your characters there, so see-through world things drawn later
        // (glass, water, decals...) are hidden behind the color, while hair (in front) isn't.
        var stencilDesc = new D3D11_DEPTH_STENCIL_DESC
        {
            DepthEnable = true,
            DepthWriteMask = D3D11_DEPTH_WRITE_MASK.D3D11_DEPTH_WRITE_MASK_ALL,
            DepthFunc = D3D11_COMPARISON_FUNC.D3D11_COMPARISON_ALWAYS,
            StencilEnable = true,
            StencilReadMask = CharacterBit,
            StencilWriteMask = 0,
        };
        var face = new D3D11_DEPTH_STENCILOP_DESC
        {
            StencilFailOp = D3D11_STENCIL_OP.D3D11_STENCIL_OP_KEEP,
            StencilDepthFailOp = D3D11_STENCIL_OP.D3D11_STENCIL_OP_KEEP,
            StencilPassOp = D3D11_STENCIL_OP.D3D11_STENCIL_OP_KEEP,
            StencilFunc = D3D11_COMPARISON_FUNC.D3D11_COMPARISON_EQUAL,
        };
        stencilDesc.FrontFace = face;
        stencilDesc.BackFace = face;
        ID3D11DepthStencilState* sm;
        if(_device->CreateDepthStencilState(&stencilDesc, &sm).FAILED)
            return false;
        _stencilMode = sm;

        // Distance mode (props spawned): paint what's farther than the triangle.
        // The game's depth is reversed (cleared to 0 = infinitely far), so "farther" = smaller.
        var depthDesc = new D3D11_DEPTH_STENCIL_DESC
        {
            DepthEnable = true,
            DepthWriteMask = D3D11_DEPTH_WRITE_MASK.D3D11_DEPTH_WRITE_MASK_ALL,
            DepthFunc = D3D11_COMPARISON_FUNC.D3D11_COMPARISON_GREATER,
            StencilEnable = false,
        };
        ID3D11DepthStencilState* dm;
        if(_device->CreateDepthStencilState(&depthDesc, &dm).FAILED)
            return false;
        _depthMode = dm;

        // Pixels marked as character but with nothing solid in them (only faint see-through
        // strands over the original sky/city): paint those too, behind your characters.
        var charFarDesc = stencilDesc;
        charFarDesc.DepthFunc = D3D11_COMPARISON_FUNC.D3D11_COMPARISON_GREATER;
        ID3D11DepthStencilState* cf;
        if(_device->CreateDepthStencilState(&charFarDesc, &cf).SUCCEEDED)
            _charFarMode = cf;

        return true;
    }

    private static ID3DBlob* Compile(string entry, string target)
        => ShaderCache.Get(ShaderSource, entry, target, "BillyBrioInject");

    /// <summary>The game's main picture (as a D3D resource), looked up fresh each frame.</summary>
    public static nint FindMainPicture()
    {
        var rtm = RenderTargetManager.Instance();
        if(rtm == null)
            return 0;
        var tex = *(KernelTexture**)((byte*)rtm + MainPictureOffset);
        if(tex == null || tex->D3D11ShaderResourceView == null)
            return 0;
        ID3D11Resource* res = null;
        ((ID3D11ShaderResourceView*)tex->D3D11ShaderResourceView)->GetResource(&res);
        if(res == null)
            return 0;
        var ptr = (nint)res;
        res->Release();
        return ptr;
    }

    // ---------- Hooks (run on the game's drawing thread) ----------

    private void OMSetRenderTargetsDetour(nint ctx, uint num, nint ppRtv, nint dsv)
    {
        // Safety net: some camera angles have no see-through drawing at all after the
        // character layer, so the usual moment never comes. Paint as the game leaves the
        // main picture instead (it's still bound right now).
        if(!t_busy && Enabled && !InjectedThisFrame && SawCharacterLayer && MainPicture != 0 && _boundTarget == MainPicture)
        {
            t_busy = true;
            try
            {
                Paint((ID3D11DeviceContext*)ctx);
                InjectedThisFrame = true;
            }
            catch(Exception ex)
            {
                Brio.Log.Error(ex, "[FlatBG] In-game background painting failed; turning it off.");
                Enabled = false;
                _failed = true;
                Status = $"Stopped after an error: {ex.Message}";
            }
            finally
            {
                t_busy = false;
            }
        }

        _omSetRenderTargets!.Original(ctx, num, ppRtv, dsv);
        if(t_busy)
            return;
        // Only needed until the background is painted for this frame (or not at all when off),
        // and while the portrait previewer is waiting for the game's windows.
        bool forBillyDrop = Enabled && !InjectedThisFrame && MainPicture != 0;
        bool forPreview = ((WantBeforeWindows && !BeforeWindowsDone) || (WantFinishing && !BloomDone)) && !InImGui && !_presenting;
        if(!forBillyDrop && !forPreview)
        {
            _boundTarget = 0;
            _watchDraws = false;
            return;
        }
        try
        {
            _boundTarget = 0;
            _watchDraws = false;
            if(num > 0 && ppRtv != 0)
            {
                var rtv = ((nint*)ppRtv)[0];
                if(rtv != 0)
                {
                    ID3D11Resource* res = null;
                    ((ID3D11View*)rtv)->GetResource(&res);
                    if(res != null)
                    {
                        _boundTarget = (nint)res;
                        res->Release();
                        _watchDraws = (forBillyDrop && _boundTarget == MainPicture) || (forPreview && IsScreenPicture(_boundTarget));
                    }
                }
            }
        }
        catch { _boundTarget = 0; _watchDraws = false; }
    }

    private void OMSetDepthStencilStateDetour(nint ctx, nint dss, uint stencilRef)
    {
        _omSetDepthStencilState!.Original(ctx, dss, stencilRef);
        if(!t_busy)
            _currentDss = dss;
    }

    // Real see-through geometry (hair strands, lace, effects) is drawn with depth testing;
    // the game's screen-wide layers before it (a low-resolution character layer, fog) aren't.
    private bool HasDepthTest(nint dss)
    {
        if(dss == 0)
            return true; // the default state tests depth
        if(_dssDepthTest.TryGetValue(dss, out var t))
            return t;
        D3D11_DEPTH_STENCIL_DESC d;
        ((ID3D11DepthStencilState*)dss)->GetDesc(&d);
        t = d.DepthEnable;
        _dssDepthTest[dss] = t;
        return t;
    }

    private void OMSetBlendStateDetour(nint ctx, nint blend, nint factor, uint mask)
    {
        _omSetBlendState!.Original(ctx, blend, factor, mask);
        if(!t_busy)
            _currentBlend = blend;
    }

    // Normal see-through blending (source alpha / inverse source alpha). The game's fog and
    // light-shaft pass uses a different blend (one / inverse source alpha) and comes first:
    // painting after it means fog can't tint or pattern the color.
    private bool IsAlphaBlend(nint blend)
    {
        if(blend == 0)
            return false;
        if(_blendIsAlpha.TryGetValue(blend, out var b))
            return b;
        D3D11_BLEND_DESC d;
        ((ID3D11BlendState*)blend)->GetDesc(&d);
        var rt = d.RenderTarget[0];
        b = rt.BlendEnable && rt.SrcBlend == D3D11_BLEND.D3D11_BLEND_SRC_ALPHA && rt.DestBlend == D3D11_BLEND.D3D11_BLEND_INV_SRC_ALPHA;
        _blendIsAlpha[blend] = b;
        return b;
    }

    // The first see-through draw into the main picture: paint the background first.
    private void BeforeDraw(nint ctx)
    {
        if(t_busy || !Enabled || InjectedThisFrame || MainPicture == 0 || _boundTarget != MainPicture)
            return;
        if(!IsAlphaBlend(_currentBlend))
            return;
        if(!HasDepthTest(_currentDss))
        {
            SawCharacterLayer = true;
            return;
        }

        t_busy = true;
        try
        {
            Paint((ID3D11DeviceContext*)ctx);
            InjectedThisFrame = true;
        }
        catch(Exception ex)
        {
            Brio.Log.Error(ex, "[FlatBG] In-game background painting failed; turning it off.");
            Enabled = false;
            _failed = true;
            Status = $"Stopped after an error: {ex.Message}";
        }
        finally
        {
            t_busy = false;
        }
    }

    // Every single thing the game draws passes through the four hooks below (thousands per frame), so all
    // they do is look at one flag. Only draws into a picture we're waiting for get here.
    private void TimedBeforeDraw(nint ctx)
    {
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        CheckBeforeWindows(ctx);
        BeforeDraw(ctx);
        FlatBackgroundRenderer.Perf.HookCalls++;
        FlatBackgroundRenderer.Perf.AddPart(FlatBackgroundRenderer.Perf.PartHooks, System.Diagnostics.Stopwatch.GetTimestamp() - t0);
    }

    private void DrawIndexedDetour(nint ctx, uint count, uint start, int baseVertex) { if(_watchDraws) TimedBeforeDraw(ctx); _drawIndexed!.Original(ctx, count, start, baseVertex); }
    private void DrawDetour(nint ctx, uint count, uint start) { if(_watchDraws) TimedBeforeDraw(ctx); _draw!.Original(ctx, count, start); }
    private void DrawIndexedInstancedDetour(nint ctx, uint a, uint b, uint c, int d, uint e) { if(_watchDraws) TimedBeforeDraw(ctx); _drawIndexedInstanced!.Original(ctx, a, b, c, d, e); }
    private void DrawInstancedDetour(nint ctx, uint a, uint b, uint c, uint d) { if(_watchDraws) TimedBeforeDraw(ctx); _drawInstanced!.Original(ctx, a, b, c, d); }

    // ---------- Painting ----------

    private void Paint(ID3D11DeviceContext* c)
    {
        // Save everything we touch.
        ID3D11BlendState* oldBlend; var oldFactor = stackalloc float[4]; uint oldMask;
        c->OMGetBlendState(&oldBlend, oldFactor, &oldMask);
        ID3D11DepthStencilState* oldDss; uint oldRef;
        c->OMGetDepthStencilState(&oldDss, &oldRef);
        ID3D11RasterizerState* oldRs;
        c->RSGetState(&oldRs);
        uint vpCount = 16;
        var oldViewports = stackalloc D3D11_VIEWPORT[16];
        c->RSGetViewports(&vpCount, oldViewports);
        D3D_PRIMITIVE_TOPOLOGY oldTopology;
        c->IAGetPrimitiveTopology(&oldTopology);
        ID3D11InputLayout* oldLayout;
        c->IAGetInputLayout(&oldLayout);
        ID3D11VertexShader* oldVs; c->VSGetShader(&oldVs, null, null);
        ID3D11PixelShader* oldPs; c->PSGetShader(&oldPs, null, null);
        ID3D11GeometryShader* oldGs; c->GSGetShader(&oldGs, null, null);
        ID3D11HullShader* oldHs; c->HSGetShader(&oldHs, null, null);
        ID3D11DomainShader* oldDs; c->DSGetShader(&oldDs, null, null);
        ID3D11Buffer* oldVsCb; c->VSGetConstantBuffers(0, 1, &oldVsCb);
        ID3D11Buffer* oldPsCb; c->PSGetConstantBuffers(0, 1, &oldPsCb);
        ID3D11ShaderResourceView* oldSrv; c->PSGetShaderResources(0, 1, &oldSrv);

        // The picture we're painting into, for its size.
        ID3D11RenderTargetView* rtv = null; ID3D11DepthStencilView* dsv = null;
        c->OMGetRenderTargets(1, &rtv, &dsv);

        try
        {
            if(rtv == null || dsv == null)
                return;

            ID3D11Resource* res = null;
            rtv->GetResource(&res);
            D3D11_TEXTURE2D_DESC desc;
            ((ID3D11Texture2D*)res)->GetDesc(&desc);
            res->Release();

            // With things you spawned: paint around them, just like around your characters. (Can't: by distance, like it used to be.)
            var values = new InjectParams { Color = new Vector4(LinearColor, 1f), Depth = DepthValue };
            bool around = StencilMode && PropCount > 0;
            bool byDistance = !StencilMode;
            if(around)
            {
                var depth = *(KernelTexture**)((byte*)RenderTargetManager.Instance() + 0x70);
                if(depth != null && depth->ActualWidth > 0 && FlatBackgroundRenderer.LensNow(out values.Lens, out values.Cam, out values.Ray0, out values.RayX, out values.RayY) && CopyDepth(c, dsv))
                {
                    values.Size = new(depth->ActualWidth, depth->ActualHeight);
                    values.Count = Math.Min(PropCount, MostProps);
                    for(int i = 0; i < (int)values.Count; i++)
                    {
                        *(Vector4*)(values.PropMin + (i * 4)) = PropMin[i];
                        *(Vector4*)(values.PropMax + (i * 4)) = PropMax[i];
                    }
                }
                else
                {
                    around = false;
                    byDistance = true;
                }
            }

            // Constants
            D3D11_MAPPED_SUBRESOURCE mapped;
            if(c->Map((ID3D11Resource*)_cb, 0, D3D11_MAP.D3D11_MAP_WRITE_DISCARD, 0, &mapped).FAILED)
                return;
            *(InjectParams*)mapped.pData = values;
            c->Unmap((ID3D11Resource*)_cb, 0);

            var viewport = new D3D11_VIEWPORT(0, 0, desc.Width, desc.Height, 0, 1);
            c->RSSetViewports(1, &viewport);
            c->RSSetState(_rasterizer);
            c->OMSetBlendState(null, null, 0xffffffff);
            c->OMSetDepthStencilState(byDistance ? _depthMode : _stencilMode, 0);
            c->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            c->IASetInputLayout(null);
            c->VSSetShader(_vs, null, 0);
            c->PSSetShader(around ? _psProps : _ps, null, 0);
            if(around)
            {
                var view = _depthView;
                c->PSSetShaderResources(0, 1, &view);
            }
            c->GSSetShader(null, null, 0);
            c->HSSetShader(null, null, 0);
            c->DSSetShader(null, null, 0);
            var cb = _cb;
            c->VSSetConstantBuffers(0, 1, &cb);
            c->PSSetConstantBuffers(0, 1, &cb);

            c->Draw(3, 0);

            if(!byDistance && _charFarMode != null)
            {
                c->OMSetDepthStencilState(_charFarMode, CharacterBit);
                c->Draw(3, 0);
            }
        }
        finally
        {
            // Put everything back exactly as it was.
            c->OMSetBlendState(oldBlend, oldFactor, oldMask);
            c->OMSetDepthStencilState(oldDss, oldRef);
            c->RSSetState(oldRs);
            if(vpCount > 0) c->RSSetViewports(vpCount, oldViewports);
            c->IASetPrimitiveTopology(oldTopology);
            c->IASetInputLayout(oldLayout);
            c->VSSetShader(oldVs, null, 0);
            c->PSSetShader(oldPs, null, 0);
            c->GSSetShader(oldGs, null, 0);
            c->HSSetShader(oldHs, null, 0);
            c->DSSetShader(oldDs, null, 0);
            c->VSSetConstantBuffers(0, 1, &oldVsCb);
            c->PSSetConstantBuffers(0, 1, &oldPsCb);
            c->PSSetShaderResources(0, 1, &oldSrv);

            if(oldSrv != null) oldSrv->Release();
            if(oldBlend != null) oldBlend->Release();
            if(oldDss != null) oldDss->Release();
            if(oldRs != null) oldRs->Release();
            if(oldLayout != null) oldLayout->Release();
            if(oldVs != null) oldVs->Release();
            if(oldPs != null) oldPs->Release();
            if(oldGs != null) oldGs->Release();
            if(oldHs != null) oldHs->Release();
            if(oldDs != null) oldDs->Release();
            if(oldVsCb != null) oldVsCb->Release();
            if(oldPsCb != null) oldPsCb->Release();
            if(rtv != null) rtv->Release();
            if(dsv != null) dsv->Release();
        }
    }

    // ---------- Cleanup ----------

    private void RemoveHooks()
    {
        _drawIndexed?.Dispose(); _draw?.Dispose(); _drawIndexedInstanced?.Dispose(); _drawInstanced?.Dispose();
        _omSetBlendState?.Dispose(); _omSetRenderTargets?.Dispose(); _omSetDepthStencilState?.Dispose();
        _present?.Dispose();
        _present = null;
        _hooksOn = false;
        _omSetDepthStencilState = null;
        _drawIndexed = null; _draw = null; _drawIndexedInstanced = null; _drawInstanced = null;
        _omSetBlendState = null; _omSetRenderTargets = null;
    }

    public void Dispose()
    {
        Enabled = false;
        RemoveHooks();
        ReleaseDepthCopy();
        if(_psProps != null) _psProps->Release();
        _psProps = null;
        if(_depthMode != null) _depthMode->Release();
        if(_charFarMode != null) _charFarMode->Release();
        _charFarMode = null;
        if(_stencilMode != null) _stencilMode->Release();
        if(_rasterizer != null) _rasterizer->Release();
        if(_cb != null) _cb->Release();
        if(_ps != null) _ps->Release();
        if(_standBy != null) _standBy->Release();
        _standBy = null;
        if(_vs != null) _vs->Release();
        if(_device != null) _device->Release();
        _depthMode = null; _stencilMode = null; _rasterizer = null; _cb = null; _ps = null; _vs = null; _device = null;
        if(Instance == this)
            Instance = null;
    }
}

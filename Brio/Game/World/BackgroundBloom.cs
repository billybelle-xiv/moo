using Brio.Config;
using Dalamud.Plugin;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using TerraFX.Interop.DirectX;
using KernelTexture = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Texture;

namespace Brio.Game.World;

/// <summary>
/// BillyBrio: bloom on the background only. Runs inside the game's frame, on the finished picture
/// right before the game draws its windows (or right before the frame is shown, when there are no
/// windows). That's before ReShade, so ReShade's own effects run over the result like normal,
/// characters included. Characters are told apart with the game's own mark (the stencil), like BillyDrop.
///
/// Two styles:
/// - HQ Bloom: ported from PD80_02_Bloom.fx by prod80 (Bas Veth). MIT License, Copyright (c) 2020 prod80.
///   The full license text is in Resources/Embedded/BillyBrio/licenses.txt.
/// - Hyperblur: our own implementation of a wide dual-filter blur (the method Marius Bjorge presented at
///   SIGGRAPH 2015), blended in HDR, made to match the look and settings of Anagrama's hyperblur.
/// Light streaks go on top of either: small bright lights are drawn out into long lines, a few steps per line,
/// each one reaching eight times further than the last.
/// </summary>
public unsafe class BackgroundBloom : IDisposable
{
    // No double quotes in here (it's inside a C# verbatim string).
    private const string ShaderSource = @"
cbuffer Bloom : register(b0)
{
    float4 Texel;   // source texel size (x, y), soft edge in uv (x, y)
    float4 Mix;     // amount, spill onto characters, noise seed, unused
    float4 Hyper;   // 10^-whitepoint, blur offset x, y, unused
    float4 Hq;      // threshold, grey value, exposure, saturation
    float4 Depth;   // depth uv scale (x, y), depth texture size (x, y)
    float4 Gauss;   // sigma, direction x, y (uv per pixel), dither strength
    float4 Streak;  // how bright a light has to be, strength, how much is left after one pixel, this step's stride (pixels)
};

Texture2D Tex0 : register(t0);
Texture2D Tex1 : register(t1);
Texture2D Tex2 : register(t2);
Texture2D<uint2> StencilTex : register(t3);
SamplerState Clamped : register(s0);
SamplerState Mirrored : register(s1);
SamplerState Border : register(s2);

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

float3 ToLinear(float3 c)
{
    c = saturate(c);
    float3 lo = c / 12.92;
    float3 hi = pow((c + 0.055) / 1.055, 2.4);
    return lerp(hi, lo, step(c, 0.04045));
}

float3 ToGamma(float3 c)
{
    c = saturate(c);
    float3 lo = c * 12.92;
    float3 hi = 1.055 * pow(max(c, 0.000001), 1.0 / 2.4) - 0.055;
    return lerp(hi, lo, step(c, 0.0031308));
}

float Noise(float2 px)
{
    return frac(52.9829189 * frac(dot(px + Mix.z * 5.588238, float2(0.06711056, 0.00583715)))) - 0.5;
}

// ---------- Which pixels are background (1) or character (0) ----------

float PSMask(VSOut i) : SV_Target
{
    int2 p = int2(i.uv * Depth.xy * Depth.zw);
    uint s = StencilTex.Load(int3(p, 0)).g;
    return (s & 8) != 0 ? 0.0 : 1.0;
}

// Background only, and not right at a character's edge: no light from characters gets in.
float SourceWeight(Texture2D mask, float2 uv)
{
    float2 o = Texel.zw;
    float w = mask.SampleLevel(Clamped, uv, 0).r;
    w = min(w, mask.SampleLevel(Clamped, uv + float2(o.x, o.y), 0).r);
    w = min(w, mask.SampleLevel(Clamped, uv + float2(-o.x, o.y), 0).r);
    w = min(w, mask.SampleLevel(Clamped, uv + float2(o.x, -o.y), 0).r);
    w = min(w, mask.SampleLevel(Clamped, uv + float2(-o.x, -o.y), 0).r);
    return w;
}

// 1 on the background, fading out over the soft edge inside a character's outline.
float Coverage(Texture2D mask, float2 uv)
{
    float2 o = Texel.zw;
    float w = mask.SampleLevel(Clamped, uv, 0).r;
    w += mask.SampleLevel(Clamped, uv + float2(o.x, 0), 0).r;
    w += mask.SampleLevel(Clamped, uv - float2(o.x, 0), 0).r;
    w += mask.SampleLevel(Clamped, uv + float2(0, o.y), 0).r;
    w += mask.SampleLevel(Clamped, uv - float2(0, o.y), 0).r;
    w += mask.SampleLevel(Clamped, uv + o * 0.7, 0).r;
    w += mask.SampleLevel(Clamped, uv - o * 0.7, 0).r;
    w += mask.SampleLevel(Clamped, uv + float2(o.x, -o.y) * 0.7, 0).r;
    w += mask.SampleLevel(Clamped, uv + float2(-o.x, o.y) * 0.7, 0).r;
    return saturate(w / 9.0 * 2.0);
}

// ---------- Hyperblur ----------

float3 ToHdr(float3 lin) { return lin / (1.0 + Hyper.x - lin); }

// Alpha carries how much background is in the blur, so characters leave no dark hole in it.
float4 PSHyperIn(VSOut i) : SV_Target
{
    float w = SourceWeight(Tex1, i.uv);
    return float4(ToHdr(ToLinear(Tex0.SampleLevel(Clamped, i.uv, 0).rgb)) * w, w);
}

float4 PSDown(VSOut i) : SV_Target
{
    float2 h = Texel.xy;
    float4 sum = Tex0.SampleLevel(Mirrored, i.uv, 0) * 4.0;
    sum += Tex0.SampleLevel(Mirrored, i.uv + float2(-h.x, -h.y), 0);
    sum += Tex0.SampleLevel(Mirrored, i.uv + float2(h.x, h.y), 0);
    sum += Tex0.SampleLevel(Mirrored, i.uv + float2(h.x, -h.y), 0);
    sum += Tex0.SampleLevel(Mirrored, i.uv + float2(-h.x, h.y), 0);
    return sum / 8.0;
}

float4 Up(Texture2D t, float2 uv)
{
    float2 p = Texel.xy * Hyper.yz;
    float2 h = p * 0.5;
    float4 sum = t.SampleLevel(Mirrored, uv + float2(-p.x, 0), 0);
    sum += t.SampleLevel(Mirrored, uv + float2(p.x, 0), 0);
    sum += t.SampleLevel(Mirrored, uv + float2(0, p.y), 0);
    sum += t.SampleLevel(Mirrored, uv + float2(0, -p.y), 0);
    sum += t.SampleLevel(Mirrored, uv + float2(-h.x, h.y), 0) * 2.0;
    sum += t.SampleLevel(Mirrored, uv + float2(h.x, h.y), 0) * 2.0;
    sum += t.SampleLevel(Mirrored, uv + float2(h.x, -h.y), 0) * 2.0;
    sum += t.SampleLevel(Mirrored, uv + float2(-h.x, -h.y), 0) * 2.0;
    return sum / 12.0;
}

float4 PSUp(VSOut i) : SV_Target { return Up(Tex0, i.uv); }

// Tex0 = the picture, Tex1 = mask, Tex2 = level 1 of the blur (all the wider ones added in)
float4 PSHyperOut(VSOut i) : SV_Target
{
    float3 src = Tex0.Load(int3(int2(i.pos.xy), 0)).rgb;
    float3 hdr = ToHdr(ToLinear(src));
    float w = SourceWeight(Tex1, i.uv);
    float4 sum = float4(hdr * w, w) + Up(Tex2, i.uv);
    // Full background adds up to 7 layers, and the blur is their sum over 6.
    float3 blur = sum.rgb / max(sum.a, 0.0001) * (7.0 / 6.0);
    float closeBy = saturate(sum.a / 7.0 * 2.0);
    float k = Mix.x * lerp(Mix.y * closeBy, 1.0, Coverage(Tex1, i.uv)) * saturate(sum.a * 4.0);
    float3 c = lerp(hdr, blur, k);
    c = ToGamma(c / (1.0 + c) * (1.0 + Hyper.x));
    c += Noise(i.pos.xy) / 255.0 * saturate(k * 8.0) * Gauss.w;
    return float4(saturate(c), 1);
}

// ---------- HQ Bloom (from PD80_02_Bloom.fx, MIT License, Copyright (c) 2020 prod80) ----------

float Lum(float3 c) { return dot(c, float3(0.212656, 0.715158, 0.072186)); }

float PSLuma(VSOut i) : SV_Target
{
    return log2(max(Lum(ToLinear(Tex0.SampleLevel(Clamped, i.uv, 0).rgb)), max(Hq.x, 0.0001)));
}

float PSLumaAverage(VSOut i) : SV_Target
{
    return exp2(Tex0.SampleLevel(Clamped, float2(0.5, 0.5), 8).r);
}

float4 PSHqIn(VSOut i) : SV_Target
{
    float2 q = Texel.xy * 0.25;
    float4 sum = 0;
    [unroll]
    for (int k = 0; k < 4; k++)
    {
        float2 uv = i.uv + q * float2((k & 1) * 2 - 1, (k >> 1) * 2 - 1);
        float w = SourceWeight(Tex1, uv);
        sum += float4(Tex0.SampleLevel(Clamped, uv, 0).rgb * w, w);
    }
    float3 c = sum.rgb / max(sum.a, 0.0001);
    float luma = clamp(Tex2.Load(int3(0, 0, 0)).r, 0.000001, 0.999999);
    c = saturate(c - luma) / saturate(1.0 - luma);
    c *= exp2(log2(max(Hq.y, 0.0001) / luma) + Hq.z);
    return float4(c * (sum.a * 0.25), 1);
}

float4 PSGauss(VSOut i) : SV_Target
{
    float3 sigma;
    sigma.x = 1.0 / (sqrt(2.0 * 3.141592) * Gauss.x);
    sigma.y = exp(-0.5 / (Gauss.x * Gauss.x));
    sigma.z = sigma.y * sigma.y;
    float4 color = Tex0.SampleLevel(Border, i.uv, 0) * sigma.x;
    float total = sigma.x;
    sigma.xy *= sigma.yz;
    float offset = 1.5;
    [loop]
    for (int n = 0; n < 300 && sigma.x > 0.0001; ++n)
    {
        float b = sigma.x * sigma.y;
        float pair = sigma.x + b;
        color += Tex0.SampleLevel(Border, i.uv + Gauss.yz * offset, 0) * pair;
        color += Tex0.SampleLevel(Border, i.uv - Gauss.yz * offset, 0) * pair;
        total += 2.0 * pair;
        offset += 2.0;
        sigma.xy *= sigma.yz;
        sigma.xy *= sigma.yz;
    }
    return color / total;
}

// Tex0 = the picture, Tex1 = mask, Tex2 = the blurred bright parts
float4 PSHqOut(VSOut i) : SV_Target
{
    float3 src = Tex0.Load(int3(int2(i.pos.xy), 0)).rgb;
    float3 bloom = Tex2.SampleLevel(Clamped, i.uv, 0).rgb;
    bloom = saturate(bloom + Noise(i.pos.xy) * Gauss.w / 255.0 * smoothstep(0.0, 0.012, bloom));
    float lo = min(min(bloom.r, bloom.g), bloom.b);
    float hi = max(max(bloom.r, bloom.g), bloom.b);
    float l = Lum(bloom);
    bloom = saturate(lerp(float3(l, l, l), bloom, 1.0 + Hq.w * (1.0 - (hi - lo))));
    float3 lit = 1.0 - (1.0 - src) * (1.0 - bloom);
    float k = Mix.x * lerp(Mix.y, 1.0, Coverage(Tex1, i.uv));
    return float4(lerp(src, lit, k), 1);
}

// ---------- Light streaks ----------

// Only small lights: something bright that has darker things around it. A white wall or the sky isn't one.
float4 PSStreakIn(VSOut i) : SV_Target
{
    float2 q = Texel.xy * 0.25;
    float4 sum = 0;
    [unroll]
    for (int k = 0; k < 4; k++)
    {
        float2 uv = i.uv + q * float2((k & 1) * 2 - 1, (k >> 1) * 2 - 1);
        sum += float4(ToLinear(Tex0.SampleLevel(Clamped, uv, 0).rgb), 1.0) * SourceWeight(Tex1, uv);
    }
    float3 c = sum.rgb / max(sum.a, 0.0001);
    float peak = max(c.r, max(c.g, c.b));
    float around = 0;
    float size = Hyper.w;
    [unroll]
    for (int n = 0; n < 12; n++)
    {
        float a = n * 0.5235988, r = (n & 1) ? 0.075 : 0.04;
        float3 o = Tex0.SampleLevel(Clamped, i.uv + float2(cos(a) * size, sin(a)) * r, 0).rgb;
        around += max(o.r, max(o.g, o.b)) / 12.0;
    }
    // Big lamps only streak from their middle, so their lines stay thin too.
    float close2 = 0;
    [unroll]
    for (int j = 0; j < 8; j++)
    {
        float3 o = ToLinear(Tex0.SampleLevel(Clamped, i.uv + float2(cos(j * 0.7853982) * size, sin(j * 0.7853982)) * 0.0095, 0).rgb);
        close2 += max(o.r, max(o.g, o.b)) / 8.0;
    }
    float full = saturate(close2 / max(peak, 0.05));
    float thin = lerp(1.0, 0.03 + 0.42 * pow(full, 7.0), smoothstep(0.10, 0.42, full));
    float limit = pow(max(Streak.x, 0.02), 2.2);
    float w = smoothstep(limit, limit + 0.30, peak) * smoothstep(0.92, 0.55, around);
    return float4(c * w * thin * (0.6 + 1.4 * peak * peak) * sum.a * 0.25, 1);
}

// One line, in one direction: every step looks eight strides back towards the light.
float4 PSStreak(VSOut i) : SV_Target
{
    float3 sum = 0;
    [unroll]
    for (int n = 0; n < 8; n++)
        sum += Tex0.SampleLevel(Border, i.uv - Gauss.yz * n * Streak.w, 0).rgb * pow(abs(Streak.z), n * Streak.w);
    return float4(sum, 1);
}

// Laid over the picture like light (a screen blend). Tex0 = all lines together, Tex1 = mask
float4 PSStreakOut(VSOut i) : SV_Target
{
    float3 c = Tex0.SampleLevel(Clamped, i.uv, 0).rgb * Streak.y;
    float peak = max(c.r, max(c.g, c.b));
    c = lerp(c, peak.xxx, 0.35 * saturate(peak * 0.5));         // the strongest ones go white in the middle
    c = ToGamma(1.0 - exp(-c)) * lerp(Mix.y, 1.0, Coverage(Tex1, i.uv));
    c = saturate(c + Noise(i.pos.xy) / 255.0 * smoothstep(0.0, 0.02, c));
    return float4(c, 1);
}
";

    private const string ShaderName = "BillyBrioBackgroundBloom";
    private static readonly (string Entry, string Target)[] Shaders =
    [
        ("VSMain", "vs_5_0"), ("PSMask", "ps_5_0"), ("PSHyperIn", "ps_5_0"), ("PSDown", "ps_5_0"), ("PSUp", "ps_5_0"),
        ("PSHyperOut", "ps_5_0"), ("PSLuma", "ps_5_0"), ("PSLumaAverage", "ps_5_0"), ("PSHqIn", "ps_5_0"),
        ("PSGauss", "ps_5_0"), ("PSHqOut", "ps_5_0"), ("PSStreakIn", "ps_5_0"), ("PSStreak", "ps_5_0"), ("PSStreakOut", "ps_5_0"),
    ];

    [StructLayout(LayoutKind.Sequential)]
    private struct Values
    {
        public Vector4 Texel, Mix, Hyper, Hq, Depth, Gauss, Streak;
    }

    private struct Pic
    {
        public ID3D11Texture2D* Tex;
        public ID3D11RenderTargetView* Rtv;
        public ID3D11ShaderResourceView* Srv;
        public uint W, H;
    }

    public static readonly string[] StyleNames = ["HQ Bloom (prod80)", "Hyperblur"];

    public static BackgroundBloom? Instance { get; private set; }
    public string Status { get; private set; } = "";

    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly ConfigurationService _config;

    private ID3D11Device* _device;
    private ID3D11VertexShader* _vs;
    private ID3D11PixelShader* _psMask, _psHyperIn, _psDown, _psUp, _psHyperOut, _psLuma, _psLumaAverage, _psHqIn, _psGauss, _psHqOut, _psStreakIn, _psStreak, _psStreakOut;
    private ID3D11Buffer* _cb;
    private ID3D11SamplerState* _clamped, _mirrored, _border;
    private ID3D11RasterizerState* _raster;
    private ID3D11DepthStencilState* _noDepth;
    private ID3D11BlendState* _opaque;   // color only (the picture's alpha is left alone)
    private ID3D11BlendState* _write;    // everything
    private ID3D11BlendState* _add;
    private ID3D11BlendState* _addSome;  // adds, as strong as the blend factor
    private ID3D11BlendState* _screen;   // like light: never burns out
    private ID3D11BlendState* _towards;  // mixes by the blend factor (brightness adapting over time)
    private bool _failed;

    private Pic _copy, _mask, _luma, _average;
    private readonly Pic[] _levels = new Pic[7]; // 0 = full size ... 6 = 1/64 (Hyperblur)
    private readonly Pic[] _blur = new Pic[2];   // HQ Bloom
    private readonly Pic[] _streak = new Pic[4]; // the lights, two to work in, all lines together
    private DXGI_FORMAT _copyFormat;

    private nint _stencilResource;
    private ID3D11ShaderResourceView* _stencil;

    private Vector2 _reference; // the window's size: the glow keeps its size when a screenshot renders bigger
    private long _lastRun;

    public BackgroundBloom(IDalamudPluginInterface pluginInterface, ConfigurationService config)
    {
        Instance = this;
        _pluginInterface = pluginInterface;
        _config = config;
        ShaderCache.Init(pluginInterface);
        // Compiled the first time it's turned on.
    }

    private BackgroundBloomSettings S => _config.Configuration.Interface.BackgroundBloom;

    /// <summary>BillyDrop replaces the background, so there's nothing for the bloom to glow from.</summary>
    public static bool BlockedByBillyDrop => FlatBackgroundService.Instance is { IsActive: true };

    private bool ShouldRun => !_failed && S.Enabled && FilmLook.InGPose && !BlockedByBillyDrop && !CameraFilter.Comparing;

    /// <summary>Called once per frame from our own drawing: gets things ready for the game's next frame.</summary>
    public void Prepare()
    {
        var injector = BackgroundInjector.Instance;
        if(injector is null)
            return;
        try
        {
            if(!injector.SeesFrameEnd)
                injector.BloomDone = false; // normally done when the game shows the frame
            if(!ShouldRun)
            {
                injector.WantBloom = false;
                if(_copy.Tex != null || _mask.Tex != null)
                    ReleasePictures(); // give the video memory back
                return;
            }
            if(_device == null && !Initialize())
            {
                injector.WantBloom = false;
                return;
            }
            _reference = Dalamud.Bindings.ImGui.ImGui.GetIO().DisplaySize;
            injector.WantBloom = _reference.X >= 64 && _reference.Y >= 64 && injector.EnsureReady();
        }
        catch(Exception ex)
        {
            injector.WantBloom = false;
            Fail(ex.Message);
            Brio.Log.Error(ex, "[Bloom] Couldn't get the background bloom ready.");
        }
    }

    // ---------- Drawing (called by BackgroundInjector, inside the game's frame) ----------

    /// <summary>Puts the bloom on the finished picture. Everything it touches is put back afterwards.</summary>
    public void Apply(ID3D11DeviceContext* c, nint screenPicture)
    {
        if(c == null || screenPicture == 0 || _device == null || !ShouldRun)
            return;

        var res = (ID3D11Resource*)screenPicture;
        D3D11_TEXTURE2D_DESC desc;
        ((ID3D11Texture2D*)res)->GetDesc(&desc);
        if(desc.SampleDesc.Count != 1 || desc.Width < 64 || desc.Height < 64)
            return;

        var stencil = FindStencil(out var depth);
        if(stencil == null)
        {
            Status = "Can't tell characters apart right now, so the bloom is paused.";
            return;
        }

        var s = S;
        bool hyper = s.Style == 1;
        if(!EnsurePictures(desc, hyper, s.Width) || !EnsureStreaks(s.Streaks))
        {
            Status = "Not enough video memory for the background bloom.";
            return;
        }

        // Made fresh each time: holding on to the screen picture would block the game from resizing it.
        var viewDesc = new D3D11_RENDER_TARGET_VIEW_DESC
        {
            Format = TypedFormat(desc.Format),
            ViewDimension = D3D11_RTV_DIMENSION.D3D11_RTV_DIMENSION_TEXTURE2D,
        };
        ID3D11RenderTargetView* screen;
        if(_device->CreateRenderTargetView(res, &viewDesc, &screen).FAILED)
        {
            Status = "Couldn't draw into the game's picture.";
            return;
        }

        var saved = new SavedState();
        saved.Save(c);
        try
        {
            c->OMSetRenderTargets(0, null, null);
            c->CopyResource((ID3D11Resource*)_copy.Tex, res);

            c->IASetInputLayout(null);
            c->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            c->VSSetShader(_vs, null, 0);
            c->GSSetShader(null, null, 0);
            c->HSSetShader(null, null, 0);
            c->DSSetShader(null, null, 0);
            c->RSSetState(_raster);
            c->OMSetDepthStencilState(_noDepth, 0);
            var samplers = stackalloc ID3D11SamplerState*[3];
            samplers[0] = _clamped;
            samplers[1] = _mirrored;
            samplers[2] = _border;
            c->PSSetSamplers(0, 3, samplers);

            float edge = Math.Clamp(s.SoftEdge, 0.5f, 12f);
            var v = new Values
            {
                Texel = new Vector4(0, 0, 1.5f / _mask.W, 1.5f / _mask.H),
                Mix = new Vector4(Math.Clamp(hyper ? s.HyperBlend : s.Amount, 0f, 1f), Math.Clamp(s.Spill, 0f, 1f), 0, 0),
                Hyper = new Vector4(MathF.Pow(10f, -Math.Clamp(s.HyperWhitepoint, 1f, 3f)), Math.Clamp(s.HyperSize, 1f, 4f), Math.Clamp(s.HyperSize, 1f, 4f), 0),
                Hq = new Vector4(Math.Clamp(s.Threshold, 0f, 1f), Math.Clamp(s.GreyValue, 0f, 1f), Math.Clamp(s.Exposure, -1f, 5f), Math.Clamp(s.Saturation, 0f, 2f)),
                Depth = depth,
                Gauss = new Vector4(0, 0, 0, hyper ? 1f : 2f),
            };
            var softEdge = new Vector2(edge / _mask.W, edge / _mask.H);

            Pass(c, _psMask, _mask, _write, v, null, null, null, stencil);

            if(hyper)
                DrawHyperblur(c, v, softEdge, screen, desc);
            else
                DrawHqBloom(c, v, softEdge, screen, desc, s);
            if(s.Streaks)
                DrawStreaks(c, v, softEdge, screen, desc, s);

            _lastRun = Stopwatch.GetTimestamp();
            Status = "";
        }
        finally
        {
            saved.Restore(c);
            screen->Release();
        }
    }

    // Down six sizes, then back up adding each size in on the way. Same sum as blurring back up from
    // every size separately (the filters are linear), with 6 passes instead of 21.
    private void DrawHyperblur(ID3D11DeviceContext* c, Values v, Vector2 softEdge, ID3D11RenderTargetView* screen, D3D11_TEXTURE2D_DESC desc)
    {
        Pass(c, _psHyperIn, _levels[0], _write, v, _copy.Srv, _mask.Srv);
        for(int n = 1; n <= 6; n++)
        {
            v.Texel.X = 1f / _levels[n - 1].W;
            v.Texel.Y = 1f / _levels[n - 1].H;
            Pass(c, _psDown, _levels[n], _write, v, _levels[n - 1].Srv);
        }
        for(int n = 6; n >= 2; n--)
        {
            v.Texel.X = 1f / _levels[n].W;
            v.Texel.Y = 1f / _levels[n].H;
            Pass(c, _psUp, _levels[n - 1], _add, v, _levels[n].Srv);
        }
        v.Texel = new Vector4(1f / _levels[1].W, 1f / _levels[1].H, softEdge.X, softEdge.Y);
        PassTo(c, _psHyperOut, screen, desc.Width, desc.Height, _opaque, 1f, v, _copy.Srv, _mask.Srv, _levels[1].Srv, null);
    }

    private void DrawHqBloom(ID3D11DeviceContext* c, Values v, Vector2 softEdge, ID3D11RenderTargetView* screen, D3D11_TEXTURE2D_DESC desc, BackgroundBloomSettings s)
    {
        // Average brightness, adapting over about a second (right away when it was just turned on).
        Pass(c, _psLuma, _luma, _write, v, _copy.Srv);
        c->GenerateMips(_luma.Srv);
        double since = _lastRun == 0 ? 10 : Stopwatch.GetElapsedTime(_lastRun).TotalSeconds;
        float adapt = since > 1 ? 1f : Math.Clamp((float)since * 2f, 0f, 1f);
        PassTo(c, _psLumaAverage, _average.Rtv, 1, 1, _towards, adapt, v, _luma.Srv, null, null, null);

        v.Texel.X = 1f / _blur[0].W;
        v.Texel.Y = 1f / _blur[0].H;
        Pass(c, _psHqIn, _blur[0], _write, v, _copy.Srv, _mask.Srv, _average.Srv);

        float sigma = Math.Clamp(s.Width, 10f, 300f) * _blur[0].W / _reference.X;
        v.Gauss = new Vector4(sigma, 1f / _blur[0].W, 0, v.Gauss.W);
        Pass(c, _psGauss, _blur[1], _write, v, _blur[0].Srv);
        v.Gauss = new Vector4(sigma, 0, 1f / _blur[0].H, v.Gauss.W);
        Pass(c, _psGauss, _blur[0], _write, v, _blur[1].Srv);

        v.Texel.Z = softEdge.X;
        v.Texel.W = softEdge.Y;
        PassTo(c, _psHqOut, screen, desc.Width, desc.Height, _opaque, 1f, v, _copy.Srv, _mask.Srv, _blur[0].Srv, null);
    }

    private void DrawStreaks(ID3D11DeviceContext* c, Values v, Vector2 softEdge, ID3D11RenderTargetView* screen, D3D11_TEXTURE2D_DESC desc, BackgroundBloomSettings s)
    {
        ref var lights = ref _streak[0];
        ref var all = ref _streak[3];
        v.Texel.X = 1f / lights.W;
        v.Texel.Y = 1f / lights.H;
        v.Hyper.W = (float)lights.H / lights.W;
        v.Streak.X = Math.Clamp(s.StreakLimit, 0f, 0.98f);
        Pass(c, _psStreakIn, lights, _write, v, _copy.Srv, _mask.Srv);

        // Every line goes both ways from its light. A little fan makes them look like smeared glass instead of a ruler.
        int lines = Math.Clamp(s.StreakLines, 1, 4);
        float fan = Math.Clamp(s.StreakFan, 0f, 15f);
        int hairs = fan > 0.05f ? 3 : 1;
        float length = Math.Clamp(s.StreakLength, 0.02f, 1f) * lights.H * 0.5f;
        bool first = true;
        for(int line = 0; line < lines; line++)
            for(int hair = 0; hair < hairs; hair++)
                for(int side = 0; side < 2; side++)
                {
                    float share = hair == 0 ? 1f : 0.55f;
                    float angle = (s.StreakAngle + (line * 180f / lines) + (hair == 0 ? 0f : hair == 1 ? fan : -fan * 0.6f)) * MathF.PI / 180f + (side * MathF.PI);
                    v.Gauss = new Vector4(0, MathF.Cos(angle) / lights.W, -MathF.Sin(angle) / lights.H, v.Gauss.W);
                    v.Streak.Z = MathF.Exp(-4f / MathF.Max(2f, length * (hair == 0 ? 1f : hair == 1 ? 0.62f : 0.8f)));
                    var from = lights.Srv;
                    for(int step = 0; step < 3; step++)
                    {
                        v.Streak.W = step == 0 ? 1f : step == 1 ? 8f : 64f;
                        if(step < 2)
                        {
                            Pass(c, _psStreak, _streak[1 + step], _write, v, from);
                            from = _streak[1 + step].Srv;
                        }
                        else
                            PassTo(c, _psStreak, all.Rtv, all.W, all.H, first ? _write : _addSome, share, v, from, null, null, null);
                    }
                    first = false;
                }

        v.Texel.Z = softEdge.X;
        v.Texel.W = softEdge.Y;
        v.Streak.Y = Math.Clamp(s.StreakStrength, 0f, 2f) * 0.75f;
        PassTo(c, _psStreakOut, screen, desc.Width, desc.Height, _screen, 1f, v, all.Srv, _mask.Srv, null, null);
    }

    private bool EnsureStreaks(bool on)
    {
        if(!on)
        {
            for(int i = 0; i < _streak.Length; i++) Release(ref _streak[i]);
            return true;
        }
        for(int i = 0; i < _streak.Length; i++)
            if(!Ensure(ref _streak[i], Math.Max(1, (uint)_reference.X / 2), Math.Max(1, (uint)_reference.Y / 2), DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT))
                return false;
        return true;
    }

    private void Pass(ID3D11DeviceContext* c, ID3D11PixelShader* ps, in Pic target, ID3D11BlendState* blend, in Values v,
        ID3D11ShaderResourceView* t0 = null, ID3D11ShaderResourceView* t1 = null, ID3D11ShaderResourceView* t2 = null, ID3D11ShaderResourceView* t3 = null)
        => PassTo(c, ps, target.Rtv, target.W, target.H, blend, 1f, v, t0, t1, t2, t3);

    private void PassTo(ID3D11DeviceContext* c, ID3D11PixelShader* ps, ID3D11RenderTargetView* target, uint w, uint h, ID3D11BlendState* blend, float factor, in Values v,
        ID3D11ShaderResourceView* t0, ID3D11ShaderResourceView* t1, ID3D11ShaderResourceView* t2, ID3D11ShaderResourceView* t3)
    {
        // Let go of the last pass first (a picture can't be read and drawn into at once).
        c->OMSetRenderTargets(0, null, null);
        var srvs = stackalloc ID3D11ShaderResourceView*[4];
        srvs[0] = t0; srvs[1] = t1; srvs[2] = t2; srvs[3] = t3;
        c->PSSetShaderResources(0, 4, srvs);
        c->OMSetRenderTargets(1, &target, null);

        D3D11_MAPPED_SUBRESOURCE mapped;
        if(c->Map((ID3D11Resource*)_cb, 0, D3D11_MAP.D3D11_MAP_WRITE_DISCARD, 0, &mapped).FAILED)
            return;
        *(Values*)mapped.pData = v;
        c->Unmap((ID3D11Resource*)_cb, 0);

        var viewport = new D3D11_VIEWPORT(0, 0, w, h, 0, 1);
        c->RSSetViewports(1, &viewport);
        var f = stackalloc float[4] { factor, factor, factor, factor };
        c->OMSetBlendState(blend, f, 0xffffffff);
        c->PSSetShader(ps, null, 0);
        var cb = _cb;
        c->PSSetConstantBuffers(0, 1, &cb);
        c->Draw(3, 0);
    }

    // The game's drawing state that the passes above change: kept and put back exactly.
    internal struct SavedState
    {
        private fixed ulong _rtvs[8];
        private fixed ulong _srvs[4];
        private fixed ulong _samplers[3];
        private ID3D11DepthStencilView* _dsv;
        private ID3D11BlendState* _blend;
        private fixed float _factor[4];
        private uint _mask;
        private ID3D11DepthStencilState* _dss;
        private uint _ref;
        private ID3D11RasterizerState* _rs;
        private uint _viewportCount;
        private fixed float _viewports[16 * 6];
        private D3D_PRIMITIVE_TOPOLOGY _topology;
        private ID3D11InputLayout* _layout;
        private ID3D11VertexShader* _vs;
        private ID3D11PixelShader* _ps;
        private ID3D11GeometryShader* _gs;
        private ID3D11HullShader* _hs;
        private ID3D11DomainShader* _ds;
        private ID3D11Buffer* _psCb;

        public void Save(ID3D11DeviceContext* c)
        {
            fixed(SavedState* p = &this)
            {
                c->OMGetRenderTargets(8, (ID3D11RenderTargetView**)p->_rtvs, &p->_dsv);
                c->PSGetShaderResources(0, 4, (ID3D11ShaderResourceView**)p->_srvs);
                c->PSGetSamplers(0, 3, (ID3D11SamplerState**)p->_samplers);
                c->OMGetBlendState(&p->_blend, p->_factor, &p->_mask);
                c->OMGetDepthStencilState(&p->_dss, &p->_ref);
                c->RSGetState(&p->_rs);
                p->_viewportCount = 16;
                c->RSGetViewports(&p->_viewportCount, (D3D11_VIEWPORT*)p->_viewports);
                c->IAGetPrimitiveTopology(&p->_topology);
                c->IAGetInputLayout(&p->_layout);
                c->VSGetShader(&p->_vs, null, null);
                c->PSGetShader(&p->_ps, null, null);
                c->GSGetShader(&p->_gs, null, null);
                c->HSGetShader(&p->_hs, null, null);
                c->DSGetShader(&p->_ds, null, null);
                c->PSGetConstantBuffers(0, 1, &p->_psCb);
            }
        }

        public void Restore(ID3D11DeviceContext* c)
        {
            fixed(SavedState* p = &this)
            {
                // Our pictures go first, so none of the game's can clash with them.
                var none = stackalloc ID3D11ShaderResourceView*[4];
                none[0] = null; none[1] = null; none[2] = null; none[3] = null;
                c->PSSetShaderResources(0, 4, none);
                c->OMSetRenderTargets(8, (ID3D11RenderTargetView**)p->_rtvs, p->_dsv);
                c->PSSetShaderResources(0, 4, (ID3D11ShaderResourceView**)p->_srvs);
                c->PSSetSamplers(0, 3, (ID3D11SamplerState**)p->_samplers);
                c->OMSetBlendState(p->_blend, p->_factor, p->_mask);
                c->OMSetDepthStencilState(p->_dss, p->_ref);
                c->RSSetState(p->_rs);
                if(p->_viewportCount > 0)
                    c->RSSetViewports(p->_viewportCount, (D3D11_VIEWPORT*)p->_viewports);
                c->IASetPrimitiveTopology(p->_topology);
                c->IASetInputLayout(p->_layout);
                c->VSSetShader(p->_vs, null, 0);
                c->PSSetShader(p->_ps, null, 0);
                c->GSSetShader(p->_gs, null, 0);
                c->HSSetShader(p->_hs, null, 0);
                c->DSSetShader(p->_ds, null, 0);
                c->PSSetConstantBuffers(0, 1, &p->_psCb);

                for(int i = 0; i < 8; i++) Free((void*)p->_rtvs[i]);
                for(int i = 0; i < 4; i++) Free((void*)p->_srvs[i]);
                for(int i = 0; i < 3; i++) Free((void*)p->_samplers[i]);
                Free(p->_dsv); Free(p->_blend); Free(p->_dss); Free(p->_rs); Free(p->_layout);
                Free(p->_vs); Free(p->_ps); Free(p->_gs); Free(p->_hs); Free(p->_ds); Free(p->_psCb);
            }
        }
    }

    private static void Free(void* o)
    {
        if(o != null)
            ((TerraFX.Interop.Windows.IUnknown*)o)->Release();
    }

    // ---------- The game's character marks ----------

    private ID3D11ShaderResourceView* FindStencil(out Vector4 depth)
    {
        depth = default;
        var rtm = RenderTargetManager.Instance();
        if(rtm == null)
            return null;
        var tex = *(KernelTexture**)((byte*)rtm + FlatBackgroundRenderer.DepthSources[0].Offset);
        if(tex == null || tex->D3D11ShaderResourceView == null || tex->AllocatedWidth == 0 || tex->AllocatedHeight == 0)
            return null;
        depth = new Vector4((float)tex->ActualWidth / tex->AllocatedWidth, (float)tex->ActualHeight / tex->AllocatedHeight, tex->AllocatedWidth, tex->AllocatedHeight);

        ID3D11Resource* res = null;
        ((ID3D11ShaderResourceView*)tex->D3D11ShaderResourceView)->GetResource(&res);
        if(res == null)
            return null;
        try
        {
            if((nint)res == _stencilResource)
                return _stencil;
            Free(_stencil);
            _stencil = null;
            _stencilResource = (nint)res;

            D3D11_TEXTURE2D_DESC desc;
            ((ID3D11Texture2D*)res)->GetDesc(&desc);
            var format = desc.Format switch
            {
                DXGI_FORMAT.DXGI_FORMAT_R24G8_TYPELESS => DXGI_FORMAT.DXGI_FORMAT_X24_TYPELESS_G8_UINT,
                DXGI_FORMAT.DXGI_FORMAT_R32G8X24_TYPELESS => DXGI_FORMAT.DXGI_FORMAT_X32_TYPELESS_G8X24_UINT,
                _ => DXGI_FORMAT.DXGI_FORMAT_UNKNOWN,
            };
            if(format == DXGI_FORMAT.DXGI_FORMAT_UNKNOWN || desc.SampleDesc.Count > 1)
                return null;
            var srvDesc = new D3D11_SHADER_RESOURCE_VIEW_DESC { Format = format, ViewDimension = D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_TEXTURE2D };
            srvDesc.Texture2D.MipLevels = 1;
            ID3D11ShaderResourceView* srv;
            if(_device->CreateShaderResourceView(res, &srvDesc, &srv).FAILED)
                return null;
            _stencil = srv;
            return srv;
        }
        finally
        {
            res->Release();
        }
    }

    // ---------- Pictures ----------

    private static DXGI_FORMAT TypedFormat(DXGI_FORMAT format) => format switch
    {
        DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_TYPELESS => DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM,
        DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_TYPELESS => DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
        DXGI_FORMAT.DXGI_FORMAT_R10G10B10A2_TYPELESS => DXGI_FORMAT.DXGI_FORMAT_R10G10B10A2_UNORM,
        DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_TYPELESS => DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT,
        _ => format,
    };

    private bool EnsurePictures(D3D11_TEXTURE2D_DESC screen, bool hyper, float width)
    {
        uint w = (uint)_reference.X, h = (uint)_reference.Y;
        if(_copyFormat != screen.Format)
        {
            Release(ref _copy);
            _copyFormat = screen.Format;
        }
        if(!Ensure(ref _copy, screen.Width, screen.Height, screen.Format, target: false)
            || !Ensure(ref _mask, w, h, DXGI_FORMAT.DXGI_FORMAT_R8_UNORM))
            return false;

        if(hyper)
        {
            for(int i = 0; i < _blur.Length; i++) Release(ref _blur[i]);
            Release(ref _luma);
            Release(ref _average);
            for(int n = 0; n < _levels.Length; n++)
                if(!Ensure(ref _levels[n], Math.Max(1, w >> n), Math.Max(1, h >> n), DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT))
                    return false;
            return true;
        }

        for(int n = 0; n < _levels.Length; n++) Release(ref _levels[n]);
        // Half size, or a quarter for very wide glows (prod80's own High and Medium quality).
        int shift = width > 60f ? 2 : 1;
        for(int i = 0; i < _blur.Length; i++)
            if(!Ensure(ref _blur[i], w >> shift, h >> shift, DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT))
                return false;
        bool newAverage = _average.Tex == null;
        if(!Ensure(ref _luma, 256, 256, DXGI_FORMAT.DXGI_FORMAT_R16_FLOAT, mips: true) || !Ensure(ref _average, 1, 1, DXGI_FORMAT.DXGI_FORMAT_R16_FLOAT))
            return false;
        if(newAverage)
            _lastRun = 0; // nothing to adapt from yet
        return true;
    }

    private bool Ensure(ref Pic pic, uint w, uint h, DXGI_FORMAT format, bool target = true, bool mips = false)
    {
        if(pic.Tex != null && pic.W == w && pic.H == h)
            return true;
        Release(ref pic);
        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = w, Height = h, MipLevels = mips ? 0u : 1u, ArraySize = 1, Format = format,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
            Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE | (target ? (uint)D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET : 0u),
            MiscFlags = mips ? (uint)D3D11_RESOURCE_MISC_FLAG.D3D11_RESOURCE_MISC_GENERATE_MIPS : 0u,
        };
        ID3D11Texture2D* tex;
        if(_device->CreateTexture2D(&desc, null, &tex).FAILED)
            return false;
        pic.Tex = tex;
        pic.W = w;
        pic.H = h;
        var srvDesc = new D3D11_SHADER_RESOURCE_VIEW_DESC { Format = TypedFormat(format), ViewDimension = D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_TEXTURE2D };
        srvDesc.Texture2D.MipLevels = mips ? uint.MaxValue : 1u;
        ID3D11ShaderResourceView* srv;
        if(_device->CreateShaderResourceView((ID3D11Resource*)tex, &srvDesc, &srv).FAILED)
        {
            Release(ref pic);
            return false;
        }
        pic.Srv = srv;
        if(target)
        {
            ID3D11RenderTargetView* rtv;
            if(_device->CreateRenderTargetView((ID3D11Resource*)tex, null, &rtv).FAILED)
            {
                Release(ref pic);
                return false;
            }
            pic.Rtv = rtv;
        }
        return true;
    }

    private static void Release(ref Pic pic)
    {
        Free(pic.Rtv);
        Free(pic.Srv);
        Free(pic.Tex);
        pic = default;
    }

    private void ReleasePictures()
    {
        Release(ref _copy);
        Release(ref _mask);
        Release(ref _luma);
        Release(ref _average);
        for(int i = 0; i < _levels.Length; i++) Release(ref _levels[i]);
        for(int i = 0; i < _blur.Length; i++) Release(ref _blur[i]);
        for(int i = 0; i < _streak.Length; i++) Release(ref _streak[i]);
        Free(_stencil);
        _stencil = null;
        _stencilResource = 0;
        _lastRun = 0;
    }

    // ---------- Setup ----------

    private bool Initialize()
    {
        if(!ShaderCache.EnsureReady(ShaderSource, ShaderName, Shaders))
        {
            Status = "Getting the bloom ready...";
            return false;
        }
        var handle = _pluginInterface.UiBuilder.DeviceHandle;
        if(handle == 0)
            return false;
        var device = (ID3D11Device*)handle;

        var vsCode = ShaderCache.Get(ShaderSource, "VSMain", "vs_5_0", ShaderName);
        if(vsCode == null)
            return Fail("Couldn't compile the bloom shader (see log).");
        ID3D11VertexShader* vs;
        bool ok = device->CreateVertexShader(vsCode->GetBufferPointer(), vsCode->GetBufferSize(), null, &vs).SUCCEEDED;
        vsCode->Release();
        if(!ok)
            return Fail("Couldn't create the bloom shaders.");
        _vs = vs;

        if((_psMask = MakePs(device, "PSMask")) == null || (_psHyperIn = MakePs(device, "PSHyperIn")) == null || (_psDown = MakePs(device, "PSDown")) == null
            || (_psUp = MakePs(device, "PSUp")) == null || (_psHyperOut = MakePs(device, "PSHyperOut")) == null || (_psLuma = MakePs(device, "PSLuma")) == null
            || (_psLumaAverage = MakePs(device, "PSLumaAverage")) == null || (_psHqIn = MakePs(device, "PSHqIn")) == null
            || (_psGauss = MakePs(device, "PSGauss")) == null || (_psHqOut = MakePs(device, "PSHqOut")) == null
            || (_psStreakIn = MakePs(device, "PSStreakIn")) == null || (_psStreak = MakePs(device, "PSStreak")) == null || (_psStreakOut = MakePs(device, "PSStreakOut")) == null)
            return Fail("Couldn't create the bloom shaders (see log).");

        var cbDesc = new D3D11_BUFFER_DESC
        {
            ByteWidth = (uint)((sizeof(Values) + 15) & ~15),
            Usage = D3D11_USAGE.D3D11_USAGE_DYNAMIC,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER,
            CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_WRITE,
        };
        ID3D11Buffer* cb;
        if(device->CreateBuffer(&cbDesc, null, &cb).FAILED)
            return Fail("Couldn't create the bloom buffer.");
        _cb = cb;

        _clamped = MakeSampler(device, D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP);
        _mirrored = MakeSampler(device, D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_MIRROR);
        _border = MakeSampler(device, D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_BORDER);

        const byte all = (byte)D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_ALL;
        const byte color = (byte)(D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_RED | D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_GREEN | D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_BLUE);
        _write = MakeBlend(device, false, D3D11_BLEND.D3D11_BLEND_ONE, D3D11_BLEND.D3D11_BLEND_ZERO, all);
        _opaque = MakeBlend(device, false, D3D11_BLEND.D3D11_BLEND_ONE, D3D11_BLEND.D3D11_BLEND_ZERO, color);
        _add = MakeBlend(device, true, D3D11_BLEND.D3D11_BLEND_ONE, D3D11_BLEND.D3D11_BLEND_ONE, all);
        _addSome = MakeBlend(device, true, D3D11_BLEND.D3D11_BLEND_BLEND_FACTOR, D3D11_BLEND.D3D11_BLEND_ONE, all);
        _screen = MakeBlend(device, true, D3D11_BLEND.D3D11_BLEND_ONE, D3D11_BLEND.D3D11_BLEND_INV_SRC_COLOR, color);
        _towards = MakeBlend(device, true, D3D11_BLEND.D3D11_BLEND_BLEND_FACTOR, D3D11_BLEND.D3D11_BLEND_INV_BLEND_FACTOR, all);

        var rasterDesc = new D3D11_RASTERIZER_DESC
        {
            FillMode = D3D11_FILL_MODE.D3D11_FILL_SOLID,
            CullMode = D3D11_CULL_MODE.D3D11_CULL_NONE,
            DepthClipEnable = true,
        };
        ID3D11RasterizerState* raster;
        if(device->CreateRasterizerState(&rasterDesc, &raster).SUCCEEDED)
            _raster = raster;
        var depthDesc = new D3D11_DEPTH_STENCIL_DESC
        {
            DepthEnable = false,
            DepthWriteMask = D3D11_DEPTH_WRITE_MASK.D3D11_DEPTH_WRITE_MASK_ZERO,
            DepthFunc = D3D11_COMPARISON_FUNC.D3D11_COMPARISON_ALWAYS,
        };
        ID3D11DepthStencilState* noDepth;
        if(device->CreateDepthStencilState(&depthDesc, &noDepth).SUCCEEDED)
            _noDepth = noDepth;

        if(_clamped == null || _mirrored == null || _border == null || _write == null || _opaque == null || _add == null || _addSome == null || _screen == null || _towards == null || _raster == null || _noDepth == null)
            return Fail("Couldn't create the bloom's drawing objects.");

        _device = device;
        _device->AddRef();
        Status = "";
        Brio.Log.Info("[Bloom] Background bloom is ready.");
        return true;
    }

    private static ID3D11PixelShader* MakePs(ID3D11Device* device, string entry)
    {
        var code = ShaderCache.Get(ShaderSource, entry, "ps_5_0", ShaderName);
        if(code == null)
            return null;
        ID3D11PixelShader* ps;
        bool ok = device->CreatePixelShader(code->GetBufferPointer(), code->GetBufferSize(), null, &ps).SUCCEEDED;
        code->Release();
        return ok ? ps : null;
    }

    private static ID3D11SamplerState* MakeSampler(ID3D11Device* device, D3D11_TEXTURE_ADDRESS_MODE mode)
    {
        var desc = new D3D11_SAMPLER_DESC
        {
            Filter = D3D11_FILTER.D3D11_FILTER_MIN_MAG_MIP_LINEAR,
            AddressU = mode, AddressV = mode, AddressW = mode,
            ComparisonFunc = D3D11_COMPARISON_FUNC.D3D11_COMPARISON_NEVER,
            MaxLOD = float.MaxValue,
        };
        ID3D11SamplerState* s;
        return device->CreateSamplerState(&desc, &s).SUCCEEDED ? s : null;
    }

    private static ID3D11BlendState* MakeBlend(ID3D11Device* device, bool on, D3D11_BLEND src, D3D11_BLEND dst, byte mask)
    {
        var desc = new D3D11_BLEND_DESC();
        desc.RenderTarget[0].BlendEnable = on;
        desc.RenderTarget[0].SrcBlend = src;
        desc.RenderTarget[0].DestBlend = dst;
        desc.RenderTarget[0].BlendOp = D3D11_BLEND_OP.D3D11_BLEND_OP_ADD;
        desc.RenderTarget[0].SrcBlendAlpha = src;
        desc.RenderTarget[0].DestBlendAlpha = dst;
        desc.RenderTarget[0].BlendOpAlpha = D3D11_BLEND_OP.D3D11_BLEND_OP_ADD;
        desc.RenderTarget[0].RenderTargetWriteMask = mask;
        ID3D11BlendState* b;
        return device->CreateBlendState(&desc, &b).SUCCEEDED ? b : null;
    }

    private bool Fail(string message)
    {
        _failed = true;
        Status = message;
        Brio.Log.Warning($"[Bloom] {message}");
        return false;
    }

    /// <summary>Drawing it failed: off until the plugin is reloaded (the game keeps running normally).</summary>
    public void Stop(Exception ex)
    {
        Fail($"Stopped after an error: {ex.Message}");
        Brio.Log.Error(ex, "[Bloom] Drawing failed; turning it off.");
    }

    public void Dispose()
    {
        if(BackgroundInjector.Instance is { } injector)
            injector.WantBloom = false;
        _failed = true;
        Instance = null;
        ReleasePictures();
        Free(_vs); Free(_psMask); Free(_psHyperIn); Free(_psDown); Free(_psUp); Free(_psHyperOut);
        Free(_psLuma); Free(_psLumaAverage); Free(_psHqIn); Free(_psGauss); Free(_psHqOut); Free(_psStreakIn); Free(_psStreak); Free(_psStreakOut);
        Free(_cb); Free(_clamped); Free(_mirrored); Free(_border); Free(_raster); Free(_noDepth);
        Free(_opaque); Free(_write); Free(_add); Free(_addSome); Free(_screen); Free(_towards);
        _vs = null; _cb = null;
        Free(_device);
        _device = null;
        GC.SuppressFinalize(this);
    }
}

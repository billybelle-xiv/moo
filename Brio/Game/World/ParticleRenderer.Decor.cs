using Brio.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace Brio.Game.World;

// BillyBrio: window shadows, spider webs and the strings of garlands. They share PixieDot's drawing, so they're
// also in screenshots, clips and separate layers. The shaders are on their own: PixieDot's don't have to be made again.
public unsafe partial class ParticleRenderer
{
    // No double quotes in here (it's inside a C# verbatim string).
    private const string DecorSource = @"
// The first part of PixieDot's own values: same place, same order.
cbuffer Particles : register(b0)
{
    float4 Cam; float4 CamRight; float4 CamUp; float4 CamFwd; float4 Proj; float4 Screen; float4 DepthUv; float4 Drift; float4 Flow; float4 Place;
    float4 Look; float4 Fx; float4 Mode; float4 Color1; float4 Color2; float4 Misc; float4 Upright; float4 Source; float4 Burst; float4 Body; float4 Extra; float4 Purse;
};
cbuffer Decor : register(b1)
{
    float4 Sun;    // toward the light, pattern
    float4 Side;   // the pattern's sideways direction, strength
    float4 Above;  // its up direction, softness (metres)
    float4 Tint;   // color of the shadow, how much the light itself glows
    float4 Warm;   // color of the light, size
    float4 Shift;  // moved by (x, y), sway, 1 = the picture's light is known
    float4 On;     // on characters, on everything else, draw what's in front, draw what's behind
};
struct Thread { float4 A; float4 B; float4 Color; }; // from + thickness, to + kind (0 thread, 1 drop, 2 string), color + opacity

Texture2D Tex0 : register(t0);
Texture2D<uint2> StencilTex : register(t1);
Texture2D LightTex : register(t2);
StructuredBuffer<Thread> Lines : register(t3);
SamplerState Clamped : register(s0);

float DepthAt(int2 at)
{
    int2 last = int2(DepthUv.xy * DepthUv.zw) - 1;
    float depth = Tex0.Load(int3(clamp(at, 0, last), 0)).r;
    float bottom = depth * Proj.y - Proj.x;
    return abs(bottom) < 1e-9 ? 1e6 : abs((Proj.z - depth * Proj.w) / bottom);
}
float3 RayAt(float2 uv)
{
    float2 ndc = float2(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0) - Upright.zw;
    return CamFwd.xyz + CamRight.xyz * ndc.x / CamRight.w + CamUp.xyz * ndc.y / CamUp.w;
}
// ---------- What stands in the light: 1 = the light comes through ----------

float Rnd(float2 p, float n)
{
    float3 q = frac(float3(p.x, p.y, p.x) * float3(0.1031, 0.1030, 0.0973) + n * 0.137);
    q += dot(q, float3(q.y, q.z, q.x) + 33.33);
    return frac((q.x + q.y) * q.z);
}
float Soft(float edge, float s) { return saturate(edge / s * 0.5 + 0.5); }  // above 0 = inside
float Band(float x, float duty, float s) { return Soft(duty * 0.5 - abs(frac(x) - 0.5), s); }
float2 Spin(float2 v, float a) { float s = sin(a), c = cos(a); return float2(v.x * c - v.y * s, v.x * s + v.y * c); }

// A leaf along x, from 0 to len.
float LeafAt(float2 p, float len, float wide, float s)
{
    float t = saturate(p.x / len);
    float w = wide * 4.0 * t * (1.0 - t) * (1.25 - 0.5 * t);
    float far = max(-p.x, p.x - len);
    return Soft(w - abs(p.y) - max(far, 0.0) * 4.0 - 0.002, s) * Soft(-far + 0.01, 0.02);
}

// Twigs with leaves, in cells.
float Twigs(float2 p, float size, float sway, float n, float s)
{
    p /= size;
    float2 cell = floor(p);
    float dark = 0.0;
    float leafFar = 0.532 * 0.532 + (0.066 + s) * (0.066 + s), twigFar = 1.16 + s; // nothing of a leaf or a twig is further out than this
    [loop] for (int y = -1; y <= 1; y++)
        [loop] for (int x = -1; x <= 1; x++)
        {
            float2 c = cell + float2(x, y);
            float2 at = p - c - float2(Rnd(c, n), Rnd(c, n + 1.0));
            if (dot(at, at) > twigFar * twigFar || Rnd(c, n + 9.0) < 0.22)
                continue;
            float a = Rnd(c, n + 2.0) * 6.2832 + sin(sway + Rnd(c, n + 3.0) * 6.2832) * 0.07;
            float2 q = Spin(at, a);
            dark = max(dark, Soft(0.008 - abs(q.y + q.x * q.x * 0.12), s) * step(abs(q.x), 0.75));
            [loop] for (int k = 0; k < 5; k++)
            {
                float along = -0.55 + k * 0.27;
                float2 r = q - float2(along, -along * along * 0.12);
                if (dot(r, r) > leafFar)
                    continue;
                float turn = (k % 2 == 0 ? 0.85 : -0.85) + (Rnd(c, n + 4.0 + k) - 0.5) * 0.7;
                dark = max(dark, LeafAt(Spin(r, turn), 0.36 + 0.14 * Rnd(c, n + 12.0 + k), 0.062, s));
            }
        }
    return dark;
}

// Big palm leaves.
float Palms(float2 p, float size, float sway, float n, float s)
{
    float palmHigh = max(0.40, 0.022 + s) + 0.30, palmFar = 0.76 * 0.76 + palmHigh * palmHigh; // nothing of a leaf is further out
    p /= size;
    float2 cell = floor(p);
    float dark = 0.0;
    [loop] for (int y = -1; y <= 1; y++)
        [loop] for (int x = -1; x <= 1; x++)
        {
            float2 c = cell + float2(x, y);
            float2 at = p - c - float2(Rnd(c, n), Rnd(c, n + 1.0));
            if (dot(at, at) > palmFar)
                continue;
            float2 q = Spin(at, 0.5 + (Rnd(c, n + 2.0) - 0.5) * 2.6 + sin(sway + Rnd(c, n + 3.0) * 6.2832) * 0.05);
            q.y += (q.x + 0.6) * (q.x + 0.6) * 0.16; // it hangs over
            float t = saturate((q.x + 0.75) / 1.5);
            float wide = 0.36 * pow(max(1.0 - t, 0.0001), 0.55) * smoothstep(0.0, 0.16, t);
            float across = abs(q.y);
            float stripe = (q.x - across * 1.05) * 15.0 + (q.y > 0.0 ? 0.35 : 0.0);
            float share = 0.62 * (1.0 - 0.75 * saturate(across / max(wide, 0.001))); // leaflets get thin at the end
            float leaf = Soft(share * 0.5 - abs(frac(stripe) - 0.5), s * 9.0) * step(across, wide * (0.9 + 0.2 * Rnd(floor(float2(stripe, n)), 5.0))) * step(abs(q.x), 0.75);
            float stem = Soft(0.011 * (1.2 - t) - across, s) * step(abs(q.x), 0.75);
            dark = max(dark, max(leaf, stem));
        }
    return dark;
}

float HeartAt(float2 p)
{
    p.x = abs(p.x); p.y += 0.42;
    float a = length(p - float2(0.25, 0.75)) - 0.3536;
    float m = max(p.x + p.y, 0.0) * 0.5;
    float b = min(length(p - float2(0.0, 1.0)), length(p - float2(m, m)));
    return p.x + p.y > 1.0 ? -a : b * (p.x > p.y ? -1.0 : 1.0);
}
float StarAt(float2 p)
{
    float a = atan2(p.x, p.y), part = 6.2832 / 5.0;
    a = (frac(a / part + 0.5) - 0.5) * part;
    float2 q = length(p) * float2(abs(sin(a)), cos(a));
    float2 tip = float2(0.0, 0.52), dent = float2(0.1235, 0.17);
    float2 e = dent - tip, w = q - tip;
    return -(e.x * w.y - e.y * w.x) / length(e);
}

float LaceAt(float2 p, float s)
{
    // Flowers in a net of little holes, with a row of loops.
    float2 g = p / 0.26;
    float row = floor(g.y);
    g.x += frac(row * 0.5);
    float2 q = frac(g) - 0.5;
    float r = length(q), a = atan2(q.y, q.x);
    float petals = cos(a * 6.0);
    float open = Soft(0.055 - r, s * 3.0);                                                        // its heart
    float at = 0.205 + 0.02 * petals;
    float w = 0.5 * 6.2832 / 6.0;
    float pa = (frac(a / (2.0 * w) + 0.5) - 0.5) * 2.0 * w;
    open = max(open, Soft(0.072 - length(float2((r - at) * 0.68, r * sin(pa) * 1.05)), s * 3.0)); // six petals
    float ba = (frac(a * 18.0 / 6.2832 + 0.5) - 0.5) * 6.2832 / 18.0;
    open = max(open, Soft(0.021 - length(float2(r - 0.355, r * sin(ba))), s * 3.0));              // beads around it
    float2 n = Spin(g, 0.7854) * 9.0;
    float2 nq = abs(frac(n) - 0.5);
    float net = Soft(0.33 - max(nq.x, nq.y), s * 14.0);
    return max(open, net * step(0.415, r));
}

float LightThrough(float2 uv, float kind, float s, float sway)
{
    if (kind < 0.5) // blinds
        return Band(uv.y / 0.105 + 0.05 * Rnd(float2(floor(uv.y / 0.105), 3.0), 1.0), 0.56, s / 0.105) * (1.0 - 0.85 * Soft(0.006 - abs(frac(uv.x / 0.85) - 0.5) * 0.85, s));
    if (kind < 1.5) // a window with panes
    {
        float2 q = float2((frac(uv.x / 1.7 + 0.5) - 0.5) * 1.7, (frac(uv.y / 2.5 + 0.5) - 0.5) * 2.5);
        float hole = min(0.62 - abs(q.x), 0.95 - abs(q.y));
        float bars = min(abs(q.x) - 0.022, abs(frac((q.y + 0.95) / 0.6333 + 0.5) - 0.5) * 0.6333 - 0.022);
        return Soft(hole, s) * Soft(bars, s);
    }
    if (kind < 2.5) // leaves
    {
        float a = Twigs(uv, 0.52, sway, 1.0, s * 1.2 / 0.52);
        if (a >= 1.0)
            return 0.0; // dark already
        return (1.0 - a) * (1.0 - 0.8 * Twigs(uv + 3.7, 0.80, sway, 40.0, s * 3.0 / 0.80));
    }
    if (kind < 3.5) // palms
    {
        float a = Palms(uv, 1.25, sway, 1.0, s * 1.2 / 1.25);
        if (a >= 1.0)
            return 0.0;
        return (1.0 - a) * (1.0 - 0.75 * Palms(uv + 5.3, 1.7, sway, 50.0, s * 3.0 / 1.7));
    }
    if (kind < 4.5) // lace
        return 0.14 + 0.86 * LaceAt(uv, s);
    if (kind < 5.5) // garden lattice
    {
        float2 q = Spin(uv, 0.7854) / 0.17;
        return Band(q.x, 0.70, s / 0.17) * Band(q.y, 0.70, s / 0.17);
    }
    float2 h = uv / 0.34;
    h.x += frac(floor(h.y) * 0.5);
    float2 hq = Spin(frac(h) - 0.5, (Rnd(floor(h), 2.0) - 0.5) * 0.5);
    return kind < 6.5 ? Soft(-HeartAt(-float2(hq.x, -hq.y) * 1.9) * -0.16, s) : Soft(StarAt(hq * 1.15) * 0.3, s);
}

struct FullOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };
FullOut VSFull(uint id : SV_VertexID)
{
    FullOut o;
    float2 uv = float2((id << 1) & 2, id & 2);
    o.uv = uv;
    o.pos = float4(uv * float2(2, -2) + float2(-1, 1), 0, 1);
    return o;
}

float4 PSWindow(FullOut i) : SV_Target
{
    float2 full = DepthUv.xy * DepthUv.zw;
    int2 at = int2(i.uv * full);
    float z = DepthAt(at);
    bool someone = Screen.w > 0.5 && (StencilTex.Load(int3(at, 0)).g & 8u) != 0;
    float3 P = RayAt(i.uv) * z, N;
    bool wall = Misc.z > 0 && z > Misc.z * 0.985;
    if ((someone && !wall ? On.x * On.z : On.y * On.w) < 0.5 || (!wall && z > 90.0))
        return 0; // no light there (first: which way everything looks is more work)
    if (Misc.z > 0 && z > Misc.z * 0.985)
    {
        // BillyDrop: it falls on the backdrop, like on a studio wall.
        P = RayAt(i.uv) * Misc.z;
        N = -normalize(float3(CamFwd.x, 0.0001, CamFwd.z));
        someone = false;
        z = Misc.z;
    }
    else
    {
        float2 texel = 1.0 / full, uv0 = (at + 0.5) * texel;
        float l = DepthAt(at - int2(2, 0)), r = DepthAt(at + int2(2, 0)), u = DepthAt(at - int2(0, 2)), b = DepthAt(at + int2(0, 2));
        float3 P0 = RayAt(uv0) * z;
        float3 dx = abs(r - z) < abs(l - z) ? RayAt(uv0 + float2(texel.x * 2.0, 0)) * r - P0 : P0 - RayAt(uv0 - float2(texel.x * 2.0, 0)) * l;
        float3 dy = abs(u - z) < abs(b - z) ? RayAt(uv0 - float2(0, texel.y * 2.0)) * u - P0 : P0 - RayAt(uv0 + float2(0, texel.y * 2.0)) * b;
        N = normalize(cross(dx, dy) + 1e-9);
        if (dot(N, P) > 0)
            N = -N;
    }
    float wanted = someone ? On.x * On.z : On.y * On.w;
    if (wanted < 0.5 || z > 90.0)
        return 0;

    float3 W = Cam.xyz + P;
    float2 uv = (float2(dot(W, Side.xyz), dot(W, Above.xyz)) + Shift.xy) / Warm.w;
    float px = z / (abs(CamUp.w) * Screen.y) * 2.0; // one pixel, in metres: finer than that would shimmer
    float lit = LightThrough(uv, Sun.w, max(Above.w, px) / Warm.w, Shift.z);
    float facing = lerp(0.12, 1.0, saturate(dot(N, Sun.xyz) * 2.2 + 0.25)); // the far side is dark already
    float near = 1.0 - smoothstep(55.0, 90.0, z);
    float shade = (1.0 - lit) * Side.w * facing * near;
    float3 wide = Shift.w > 0.5 ? LightTex.SampleLevel(Clamped, i.uv, 0).rgb : float3(0.4, 0.4, 0.4);
    float3 glow = Warm.rgb * (0.12 + wide) * lit * facing * near * Tint.w * 0.55;
    return float4(Tint.rgb * shade * (0.15 + max(wide.r, max(wide.g, wide.b))) + glow, shade);
}

struct LineOut
{
    float4 pos : SV_Position;
    float2 q : TEXCOORD0;                       // pixels along and across
    nointerpolation float4 color : TEXCOORD1;
    nointerpolation float4 info : TEXCOORD2;    // half as thick, length (pixels), kind, a random number
    float far : TEXCOORD3;                      // 1 / distance
};

float3 OnScreen(float3 rel)
{
    float z = dot(rel, CamFwd.xyz);
    return float3((dot(rel, CamRight.xyz) * CamRight.w / z + Upright.z) * 0.5 * Screen.x, -(dot(rel, CamUp.xyz) * CamUp.w / z + Upright.w) * 0.5 * Screen.y, z);
}

LineOut VSLine(uint v : SV_VertexID, uint id : SV_InstanceID)
{
    LineOut o = (LineOut)0;
    o.pos = float4(-2, -2, 0, 1);
    Thread t = Lines[id];
    float3 a = t.A.xyz - Cam.xyz, b = t.B.xyz - Cam.xyz;
    float za = dot(a, CamFwd.xyz), zb = dot(b, CamFwd.xyz);
    const float close = 0.06;
    if (max(za, zb) < close)
        return o;
    if (za < close) a = lerp(a, b, (close - za) / (zb - za));
    if (zb < close) b = lerp(b, a, (close - zb) / (za - zb));
    float3 A = OnScreen(a), B = OnScreen(b);
    float2 along = B.xy - A.xy;
    float len = length(along);
    along = len > 0.001 ? along / len : float2(1, 0);
    float2 side = float2(-along.y, along.x);
    float z = min(A.z, B.z);
    float thick = t.A.w * abs(CamUp.w) * 0.5 * Screen.y / z * 0.5;
    // Thinner than a pixel: stay a pixel wide and get fainter, or it breaks up into dots.
    float least = 0.55 * max(Screen.z, 0.6), wide = max(thick, least);
    float out1 = wide + 1.0;
    uint k = v % 6;
    float2 corner = float2(k == 1 || k == 2 || k == 4 ? 1.0 : 0.0, k == 2 || k == 4 || k == 5 ? 1.0 : -1.0);
    float2 at = lerp(A.xy, B.xy, corner.x) + along * (corner.x * 2.0 - 1.0) * out1 + side * corner.y * out1;
    o.pos = float4(at.x / Screen.x * 2.0, -at.y / Screen.y * 2.0, 0.5, 1);
    o.q = float2(corner.x * len + (corner.x * 2.0 - 1.0) * out1, corner.y * out1);
    o.color = float4(t.Color.rgb, t.Color.a * lerp(0.35, 1.0, saturate(thick / least)));
    o.info = float4(wide, len, t.B.w, frac(id * 0.61803));
    o.far = 1.0 / lerp(A.z, B.z, corner.x);
    return o;
}

float4 PSLine(LineOut i) : SV_Target
{
    float2 uv = i.pos.xy / Screen.xy;
    float z = 1.0 / i.far, scene = DepthAt(int2(uv * DepthUv.xy * DepthUv.zw));
    if (Misc.z > 0 && z > Misc.z)
        return 0;
    if (z > Misc.w ? On.w < 0.5 : On.z < 0.5)
        return 0;
    float seen = Misc.z > 0 && scene > Misc.z ? 1.0 : saturate((scene - z) / 0.012 + 1.0);
    float2 past = float2(max(max(-i.q.x, i.q.x - i.info.y), 0.0), i.q.y);
    float d = length(past);
    float a = saturate(i.info.x + 0.5 - d) * i.color.a * seen;
    if (a < 0.002)
        return 0;
    float3 wide = Shift.w > 0.5 ? LightTex.SampleLevel(Clamped, uv, 0).rgb : float3(0.5, 0.5, 0.5);
    float3 color = i.color.rgb * clamp(wide * 1.5 + 0.10, 0.0, 1.1);
    float2 n = float2(past.x, i.q.y) / max(i.info.x, 0.5);
    if (i.info.z > 1.5) // a string: round, darker underneath
        color *= 1.0 - 0.45 * saturate(n.y * n.y);
    else if (i.info.z > 0.5) // a drop of dew: clear, with a dark rim and a sparkle
    {
        float2 q = float2(i.q.x, i.q.y) / max(i.info.x, 0.5);
        float r = saturate(length(q));
        float spark = saturate(1.0 - length(q - float2(-0.35, -0.38)) * 2.6), low = saturate(1.0 - length(q - float2(0.25, 0.42)) * 1.6);
        color = wide * (0.35 + 0.9 * low) * (1.0 - 0.45 * r * r) + spark * (0.35 + wide * 1.6);
        a *= lerp(0.55, 0.95, max(r * r, spark));
    }
    else
        color *= 0.62 + 0.75 * i.info.w * i.info.w; // some catch the light more than others
    return float4(color * a, a);
}
";
    private const string DecorName = "BillyBrioDecor";
    private static readonly (string Entry, string Target)[] DecorShaders = [("VSFull", "vs_5_0"), ("PSWindow", "ps_5_0"), ("VSLine", "vs_5_0"), ("PSLine", "ps_5_0")];
    private const int MaxThreads = 30000;

    [StructLayout(LayoutKind.Sequential)]
    private struct DecorValues
    {
        public Vector4 Sun, Side, Above, Tint, Warm, Shift, On;
    }

    /// <summary>What you hung up. Saved with your scenes, gone when you leave GPose.</summary>
    public DecorSettings Decor { get; set; } = new();
    public string DecorStatus { get; private set; } = "";
    private bool HasDecor => !_decorFailed && (Decor.Window || Decor.Webs.Count > 0);

    private ID3D11VertexShader* _vsDecorFull, _vsLine;
    private ID3D11PixelShader* _psWindow, _psLine;
    private ID3D11Buffer* _decorCb, _lines;
    private ID3D11ShaderResourceView* _linesSrv;
    private bool _decorReady, _decorFailed;
    private DecorSettings? _linesFrom;
    private int _linesVersion = -1;
    private uint _lineCount;

    private bool EnsureDecor()
    {
        if(_decorReady)
            return true;
        if(_decorFailed || _device == null)
            return false;
        if(!ShaderCache.EnsureReady(DecorSource, DecorName, DecorShaders))
        {
            DecorStatus = "Getting ready...";
            return false;
        }
        _vsDecorFull = DecorVs("VSFull"); _vsLine = DecorVs("VSLine");
        _psWindow = DecorPs("PSWindow"); _psLine = DecorPs("PSLine");

        var desc = new D3D11_BUFFER_DESC
        {
            ByteWidth = (uint)sizeof(DecorValues),
            Usage = D3D11_USAGE.D3D11_USAGE_DYNAMIC,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER,
            CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_WRITE,
        };
        ID3D11Buffer* made;
        if(_device->CreateBuffer(&desc, null, &made).SUCCEEDED)
            _decorCb = made;
        desc.ByteWidth = (uint)(MaxThreads * sizeof(DecorThread.Line));
        desc.BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE;
        desc.MiscFlags = (uint)D3D11_RESOURCE_MISC_FLAG.D3D11_RESOURCE_MISC_BUFFER_STRUCTURED;
        desc.StructureByteStride = (uint)sizeof(DecorThread.Line);
        if(_device->CreateBuffer(&desc, null, &made).SUCCEEDED)
        {
            _lines = made;
            ID3D11ShaderResourceView* srv;
            if(_device->CreateShaderResourceView((ID3D11Resource*)made, null, &srv).SUCCEEDED)
                _linesSrv = srv;
        }
        if(_vsDecorFull == null || _vsLine == null || _psWindow == null || _psLine == null || _decorCb == null || _linesSrv == null)
        {
            _decorFailed = true;
            DecorStatus = "Webs and window shadows couldn't start (see log).";
            Brio.Log.Warning("[Decor] Couldn't get the shaders ready.");
            ReleaseDecor();
            return false;
        }
        DecorStatus = "";
        return _decorReady = true;
    }

    private ID3D11VertexShader* DecorVs(string entry)
    {
        var code = ShaderCache.Get(DecorSource, entry, "vs_5_0", DecorName);
        if(code == null)
            return null;
        ID3D11VertexShader* vs;
        bool ok = _device->CreateVertexShader(code->GetBufferPointer(), code->GetBufferSize(), null, &vs).SUCCEEDED;
        code->Release();
        return ok ? vs : null;
    }

    private ID3D11PixelShader* DecorPs(string entry)
    {
        var code = ShaderCache.Get(DecorSource, entry, "ps_5_0", DecorName);
        if(code == null)
            return null;
        ID3D11PixelShader* ps;
        bool ok = _device->CreatePixelShader(code->GetBufferPointer(), code->GetBufferSize(), null, &ps).SUCCEEDED;
        code->Release();
        return ok ? ps : null;
    }

    private bool SendLines(ID3D11DeviceContext* c)
    {
        if(ReferenceEquals(_linesFrom, Decor) && _linesVersion == Decor.Version)
            return _lineCount > 0;
        var lines = new List<DecorThread.Line>();
        foreach(var web in Decor.Webs)
            web.Build(lines);
        D3D11_MAPPED_SUBRESOURCE m;
        if(c->Map((ID3D11Resource*)_lines, 0, D3D11_MAP.D3D11_MAP_WRITE_DISCARD, 0, &m).FAILED)
            return false;
        _lineCount = (uint)Math.Min(lines.Count, MaxThreads);
        CollectionsMarshal.AsSpan(lines)[..(int)_lineCount].CopyTo(new Span<DecorThread.Line>(m.pData, MaxThreads));
        c->Unmap((ID3D11Resource*)_lines, 0);
        (_linesFrom, _linesVersion) = (Decor, Decor.Version);
        return _lineCount > 0;
    }

    private void DrawDecor(ID3D11DeviceContext* c, ID3D11RenderTargetView* target, in D3D11_TEXTURE2D_DESC desc, in Values v, ID3D11ShaderResourceView* depth, Part part)
    {
        if(!HasDecor || !EnsureDecor() || !Upload(c, v))
            return;
        var s = Decor;
        var turn = Quaternion.CreateFromYawPitchRoll(s.From * MathHelpers.DegreesToRadians, -s.Height * MathHelpers.DegreesToRadians, 0f) * Quaternion.CreateFromAxisAngle(Vector3.UnitZ, s.Turn * MathHelpers.DegreesToRadians);
        Vector3 side = Vector3.Transform(Vector3.UnitX, turn), above = Vector3.Transform(Vector3.UnitY, turn);
        float sway = s.Sway, round = Clips.ClipClock.Length * Math.Clamp(Settings.Speed, 0.05f, 4f);
        if(v.Purse.Y > 0f && sway > 0f && round > 0.1f) // a looping clip ends where it began
            sway = MathF.Max(1f, MathF.Round(round * sway / MathF.Tau)) * MathF.Tau / round;
        var values = new DecorValues
        {
            Sun = new Vector4(Vector3.Transform(Vector3.UnitZ, turn), s.Pattern),
            Side = new Vector4(side, Math.Clamp(s.Strength, 0f, 1f)),
            Above = new Vector4(above, MathF.Max(0.001f, s.Softness)),
            Tint = new Vector4(s.Tint, s.Glow),
            Warm = new Vector4(s.Warm, MathF.Max(0.05f, s.Size)),
            Shift = new Vector4(s.MoveX - Vector3.Dot(s.Anchor, side), s.MoveY - Vector3.Dot(s.Anchor, above), v.Cam.W * sway, _lightReady ? 1f : 0f),
            On = new Vector4(s.OnCharacters ? 1f : 0f, s.OnScene ? 1f : 0f, part is Part.OnlyBehind or Part.OnlyBehindUncut ? 0f : 1f, part == Part.OnlyFront ? 0f : 1f),
        };
        D3D11_MAPPED_SUBRESOURCE mapped;
        if(c->Map((ID3D11Resource*)_decorCb, 0, D3D11_MAP.D3D11_MAP_WRITE_DISCARD, 0, &mapped).FAILED)
            return;
        *(DecorValues*)mapped.pData = values;
        c->Unmap((ID3D11Resource*)_decorCb, 0);

        ID3D11Buffer* oldVs, oldPs;
        c->VSGetConstantBuffers(1, 1, &oldVs);
        c->PSGetConstantBuffers(1, 1, &oldPs);
        try
        {
            var viewport = new D3D11_VIEWPORT(0, 0, desc.Width, desc.Height, 0, 1);
            c->RSSetViewports(1, &viewport);
            c->OMSetRenderTargets(1, &target, null);
            float* factor = stackalloc float[4] { 0, 0, 0, 0 };
            c->OMSetBlendState(part == Part.Everything ? _over : _overAll, factor, 0xffffffff);
            var cb = _decorCb;
            c->VSSetConstantBuffers(1, 1, &cb);
            c->PSSetConstantBuffers(1, 1, &cb);
            var srvs = stackalloc ID3D11ShaderResourceView*[3];
            srvs[0] = depth;
            srvs[1] = _stencil;
            srvs[2] = _lightSrv;
            c->PSSetShaderResources(0, 3, srvs);
            if(s.Window)
            {
                c->VSSetShader(_vsDecorFull, null, 0);
                c->PSSetShader(_psWindow, null, 0);
                c->Draw(3, 0);
            }
            if(s.Webs.Count > 0 && SendLines(c))
            {
                var lines = _linesSrv; // (slot 3 is put back with the rest)
                c->VSSetShaderResources(3, 1, &lines);
                c->VSSetShader(_vsLine, null, 0);
                c->PSSetShader(_psLine, null, 0);
                c->IASetIndexBuffer(_corners, DXGI_FORMAT.DXGI_FORMAT_R16_UINT, 0); // (the old one is put back with the rest)
                c->DrawIndexedInstanced(6, _lineCount, LineCorners, 0, 0);
            }
        }
        finally
        {
            c->VSSetConstantBuffers(1, 1, &oldVs);
            c->PSSetConstantBuffers(1, 1, &oldPs);
            Free(oldVs);
            Free(oldPs);
        }
    }

    private void ReleaseDecor()
    {
        Free(_vsDecorFull); Free(_vsLine); Free(_psWindow); Free(_psLine); Free(_decorCb); Free(_linesSrv); Free(_lines);
        _vsDecorFull = _vsLine = null;
        _psWindow = _psLine = null;
        _decorCb = _lines = null;
        _linesSrv = null;
        _decorReady = false;
    }
}

namespace Brio.Game.World;

public unsafe partial class LensBlur
{
    private const string ShaderName = "BillyBrioLens";
    private static readonly (string Entry, string Target)[] Shaders =
        [("VSMain", "vs_5_0"), ("PSCoc", "ps_5_0"), ("PSSetup", "ps_5_0"), ("PSReach", "ps_5_0"), ("PSSpread", "ps_5_0"), ("PSLens", "ps_5_0"), ("PSSmooth", "ps_5_0"), ("PSOut", "ps_5_0")];

    // No double quotes in here (it's inside a C# verbatim string).
    private const string ShaderSource = @"
cbuffer Lens : register(b0)
{
    float4 Size;     // the finished picture: width, height, and height / width
    float4 DepthUv;  // depth uv scale (x, y), depth texture size (x, y)
    float4 Project;  // depth -> metres
    float4 Focus;    // how far away it's sharp, how far around that too, blur far away (in screen heights), how much of it in front
    float4 Look;     // glowing lights, the most blur there can be, 1 = characters stay sharp, 1 = show what's in focus
    float4 Hair;     // how much the edges of sharp characters are looked after, how wide that is (screen heights)
    float4 Small;    // the working size: width, height
    float4 Taps[64]; // places in the shape of the blur: x, y, how far out that is (1 = its edge), how much it counts
};

Texture2D Tex0 : register(t0);
Texture2D Tex1 : register(t1);
Texture2D Tex2 : register(t2);
Texture2D Tex3 : register(t3);
Texture2D<uint2> StencilTex : register(t1);
SamplerState Smooth : register(s0);
SamplerState Point : register(s1);

struct VSOut
{
    float4 pos : SV_Position;
    float2 uv : TEXCOORD0;
};

struct Two
{
    float4 far : SV_Target0;
    float4 near : SV_Target1;
};

VSOut VSMain(uint id : SV_VertexID)
{
    VSOut o;
    float2 uv = float2((id << 1) & 2, id & 2);
    o.uv = uv;
    o.pos = float4(uv * float2(2, -2) + float2(-1, 1), 0, 1);
    return o;
}

// Real lenses mix light, not screen colors. And a lamp is much brighter than the white a screen can show,
// so the brightest spots count for more while they're spread out.
float3 ToLight(float3 c)
{
    c = saturate(c);
    float3 lo = c / 12.92;
    float3 hi = pow((c + 0.055) / 1.055, 2.4);
    c = lerp(hi, lo, step(c, 0.04045));
    return c / (1.0 - Look.x * max(c.r, max(c.g, c.b)));
}

float3 ToScreen(float3 c)
{
    c = max(c, 0.0);
    c = saturate(c / (1.0 + Look.x * max(c.r, max(c.g, c.b))));
    float3 lo = c * 12.92;
    float3 hi = 1.055 * pow(max(c, 0.000001), 1.0 / 2.4) - 0.055;
    return lerp(hi, lo, step(c, 0.0031308));
}

float Away(float d)
{
    float denom = d * Project.y - Project.x;
    return abs(denom) < 1e-12 ? 1e6 : min(abs((Project.z - d * Project.w) / denom), 1e6);
}

// ---------- How blurry every spot is: behind the focus more than 0, in front of it less ----------

float Blurry(float away)
{
    float off = away - Focus.x;
    float c = Focus.z * max(abs(off) - Focus.y, 0.0) / max(away, 0.05);
    return off < 0.0 ? -min(c * Focus.w, Look.y) : min(c, Look.y);
}

bool Someone(float2 uv)
{
    int2 p = int2(saturate(uv) * DepthUv.xy * DepthUv.zw);
    return (StencilTex.Load(int3(p, 0)).g & 8) != 0;
}

float At(float2 uv, out bool who)
{
    int2 p = int2(saturate(uv) * DepthUv.xy * DepthUv.zw);
    who = Someone(uv);
    return who && Look.z > 0.5 ? 0.0 : Blurry(Away(Tex0.Load(int3(p, 0)).r));
}

float PSCoc(VSOut i) : SV_Target
{
    bool who;
    float c = At(i.uv, who);
    if (who || c <= 0.0 || Hair.x <= 0.0)
        return c;
    // Fine strands have the depth of what's behind them, so they'd be washed away. Right next to someone sharp it's blurred less.
    static const float2 dirs[8] = {
        float2(1, 0), float2(-1, 0), float2(0, 1), float2(0, -1),
        float2(0.7071, 0.7071), float2(-0.7071, 0.7071), float2(0.7071, -0.7071), float2(-0.7071, -0.7071) };
    float close = 0.0;
    [unroll] for (int k = 0; k < 8; k++)
    {
        bool a, b;
        float2 o = dirs[k] * float2(Size.z, 1.0) * Hair.y;
        float ca = At(i.uv + o, a), cb = At(i.uv + o * 0.45, b);
        close += a ? saturate(1.0 - abs(ca) * Size.y * 0.5) : 0.0;
        close += b ? saturate(1.0 - abs(cb) * Size.y * 0.5) * 1.5 : 0.0;
    }
    return c * saturate(1.0 - Hair.x * close / 7.0);
}

// ---------- A smaller picture to work with ----------

float4 PSSetup(VSOut i) : SV_Target
{
    float2 o = 0.25 / Small.xy;
    float2 at[4] = { i.uv + float2(-o.x, -o.y), i.uv + float2(o.x, -o.y), i.uv + float2(-o.x, o.y), i.uv + float2(o.x, o.y) };
    float c[4];
    float front = 1e9;
    int n;
    [unroll] for (n = 0; n < 4; n++)
    {
        c[n] = Tex1.SampleLevel(Point, at[n], 0).r;
        front = min(front, c[n]);
    }
    // Only what's equally blurry goes together, or the colors of a sharp edge would end up in the blur behind it.
    float4 sum = float4(0, 0, 0, 0);
    [unroll] for (n = 0; n < 4; n++)
    {
        float w = saturate(1.0 - abs(c[n] - front) * Size.y * 0.5) + 0.0001;
        sum += float4(ToLight(Tex0.SampleLevel(Smooth, at[n], 0).rgb), 1) * w;
    }
    return float4(sum.rgb / sum.a, front);
}

// ---------- How far something blurry in front reaches over what's behind it ----------

float PSReach(VSOut i) : SV_Target
{
    float most = 0.0;
    float2 cell = 1.0 / float2(160, 90);
    [unroll] for (int y = 0; y < 8; y++)
        [unroll] for (int x = 0; x < 8; x++)
            most = max(most, -Tex0.SampleLevel(Point, i.uv + (float2(x, y) - 3.5) / 8.0 * cell, 0).a);
    return most;
}

float PSSpread(VSOut i) : SV_Target
{
    float most = 0.0;
    float2 cell = 1.0 / float2(160, 90);
    [loop] for (int y = -7; y <= 7; y++)
        [loop] for (int x = -7; x <= 7; x++)
        {
            float2 o = float2(x, y) * cell;
            float r = Tex0.SampleLevel(Point, i.uv + o, 0).r;
            float gap = length(max(abs(o) - cell, 0.0) * float2(1.0 / Size.z, 1.0));
            if (r > gap)
                most = max(most, r);
        }
    return most;
}

// ---------- The blur itself, in the shape you picked ----------

Two PSLens(VSOut i)
{
    Two o;
    float4 here = Tex0.SampleLevel(Point, i.uv, 0);
    float2 shape = float2(Size.z, 1.0);
    float pixel = 1.0 / Small.y;

    // Behind: something sharp never gets into it, and something less blurry only as far as it reaches itself.
    float r = max(here.a, 0.0);
    o.far = float4(here.rgb, 1) * saturate(r * Small.y * 2.0);
    [branch] if (r > pixel * 0.5)
    {
        float4 sum = float4(here.rgb, 1) * 0.05;
        [loop] for (int t = 0; t < 64; t++)
        {
            float2 uv = i.uv + Taps[t].xy * r * shape;
            float4 there = Tex0.SampleLevel(Point, uv, 0);
            float w = there.a > 0.0 ? saturate((there.a - Taps[t].z * r) / pixel + 1.0) : 0.0;
            sum += float4(there.rgb, 1) * w * Taps[t].w; // (not mixed with its neighbors: one of them may be sharp, and its color would glow around it)
        }
        o.far = float4(sum.rgb / sum.a, 1);
    }

    // In front: it goes over everything around it, thinner the further out.
    float n = Tex1.SampleLevel(Smooth, i.uv, 0).r;
    o.near = float4(0, 0, 0, 0);
    [branch] if (n > pixel * 0.5)
    {
        float4 sum = float4(0, 0, 0, 0);
        float cover = 0.0;
        [loop] for (int t = 0; t < 64; t++)
        {
            float2 uv = i.uv + Taps[t].xy * n * shape;
            float4 there = Tex0.SampleLevel(Point, uv, 0);
            float c = -there.a;
            if (c <= 0.0)
                continue;
            float w = saturate((c - Taps[t].z * n) / pixel + 1.0);
            float thin = max(c, pixel);
            w *= min(n * n / (thin * thin), 64.0) * Taps[t].w;
            sum += float4(there.rgb, 1) * w;
            cover += w / 64.0;
        }
        if (sum.a > 0.0)
            o.near = float4(sum.rgb / sum.a, 1) * saturate(cover);
    }
    return o;
}

// 64 places leave small gaps in a big blur: a little round around each closes them.
Two PSSmooth(VSOut i)
{
    Two o;
    float2 shape = float2(Size.z, 1.0);
    float r = max(Tex2.SampleLevel(Point, i.uv, 0).a, 0.0) * 0.13;
    float n = Tex3.SampleLevel(Smooth, i.uv, 0).r * 0.13;
    o.far = Tex0.SampleLevel(Point, i.uv, 0);
    o.near = Tex1.SampleLevel(Point, i.uv, 0);
    float4 a = o.far, b = o.near;
    [unroll] for (int t = 0; t < 12; t++)
    {
        float turn = t * 2.39996;
        float2 to = float2(cos(turn), sin(turn)) * sqrt((t + 1.0) / 12.0) * shape;
        a += Tex0.SampleLevel(Smooth, i.uv + to * r, 0);
        b += Tex1.SampleLevel(Smooth, i.uv + to * n, 0);
    }
    o.far = a / 13.0;
    o.near = b / 13.0;
    return o;
}

// ---------- Back onto the finished picture. What's sharp isn't touched at all. ----------

float4 PSOut(VSOut i) : SV_Target
{
    float4 src = Tex0.Load(int3(int2(i.pos.xy), 0));
    float c = Tex1.Load(int3(int2(i.pos.xy), 0)).r * Size.y; // in pixels
    float4 far = Tex2.SampleLevel(Smooth, i.uv, 0);
    float4 near = Tex3.SampleLevel(Smooth, i.uv, 0);
    float f = far.a > 0.01 ? smoothstep(0.6, 2.6, c) : 0.0;
    float a = near.a > 0.01 ? max(near.a, smoothstep(0.6, 2.6, -c)) : 0.0;
    float3 col = src.rgb;
    if (f > 0.0 || a > 0.0)
    {
        float3 l = ToLight(src.rgb);
        l = lerp(l, far.rgb / max(far.a, 0.0001), f);
        l = lerp(l, near.rgb / max(near.a, 0.0001), a);
        float noise = frac(52.9829189 * frac(dot(i.pos.xy, float2(0.06711056, 0.00583715)))) - 0.5;
        col = saturate(ToScreen(l) + noise / 255.0);
    }
    if (Look.w > 0.5)
    {
        float g = dot(src.rgb, float3(0.299, 0.587, 0.114));
        float3 tint = c > 0.0 ? float3(0.35, 0.55, 1.0) : float3(1.0, 0.55, 0.25);
        col = lerp(src.rgb, tint * (0.25 + 0.75 * g), saturate(abs(c) / 8.0) * 0.75);
    }
    return float4(col, 1);
}
";
}

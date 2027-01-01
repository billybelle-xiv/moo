using System.Linq;
using Brio.UI.Controls.Stateless;
using Dalamud.Bindings.ImGui;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using TerraFX.Interop.DirectX;
using KernelTexture = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Texture;

namespace Brio.Game.World;

/// <summary>
/// Built-in exact flat background (no ReShade needed).
///
/// Every frame, while Flat Background is on, a draw step is added to Dalamud's
/// background draw list. Dalamud runs it after the game has finished its image and
/// before any windows are drawn. The step reads the game's depth buffer and paints
/// every "empty background" pixel (nothing drawn there, i.e. the far clear depth)
/// with exactly the chosen color. Characters and props are closer, so they're
/// never touched.
/// </summary>
public unsafe partial class FlatBackgroundRenderer : IDisposable
{
    private const int MaxUiRects = 32;
    private const int MaxCharRects = 32;
    private const int MaxCapColors = 12;
    private const int MaxProps = 48;

    [StructLayout(LayoutKind.Sequential)]
    private struct Params
    {
        public Vector4 Color;
        public Vector2 DepthUvScale;
        public float Epsilon;
        public uint Mode;            // 0 = paint, 1 = show background mask (for testing)
        public float BeyondDistance; // > 0: also paint everything farther than this (metres)
        public uint StencilKeepMask; // > 0: keep only pixels whose stencil has one of these bits (characters)
        public uint HasStencil;
        public uint HasSeeThrough;   // keep pixels where the see-through layer (hair strands...) has something
        public Vector4 Projection;   // P[2][2], P[2][3], P[3][2], P[3][3]: turns depth into distance
        public Vector2 DepthSize;    // allocated size of the depth texture (for reading the stencil)
        public Vector2 SeeThroughUvScale;
        public Vector2 ScreenSize;
        public uint RectCount;       // game windows to leave alone
        public uint EdgeRadius;      // blend character edges into the color over this many pixels
        public float SeeThroughMax;  // see-through bits farther than this (metres) aren't kept
        public uint HasScene;        // a copy of the screen is bound (for soft hair edges)
        public uint FringeRadius;    // how far from a character to look for fine hair strands (pixels)
        public uint KeepCharacters;  // 1 = characters are never painted, however far away
        public fixed float Rects[MaxUiRects * 4]; // x0, y0, x1, y1 in pixels
        public uint CharRectCount;   // where your own actors are on screen (0 = don't check)
        public uint HasTiles;        // 1 = the near-character tile map (t9) is ready
        public uint CapDone;         // transparent screenshot: how many colors are in the running sums
        public uint PropCount;       // things you spawned: solid things inside one of these boxes stay
        public fixed float CharRects[MaxCharRects * 4];
        public Vector4 BgShift;      // w = 1: the game already drew the color; just nudge the background by rgb
        public fixed float CapBack[MaxCapColors * 4]; // transparent screenshot: measured background of each shot (w = 1: known)
        public uint CapCount;        // how many background colors the screenshot uses
        public uint CapScale;        // 1 = full size, 2 = shrunk to half (each pixel = a 2x2 average)
        public float CapWeight;      // 1 / frames averaged per color
        public uint CapPhase;        // which background color is being added in (0-based)
        // Gradient backdrop: color 2 (w = 1: on), the line (direction xy, midpoint, softness),
        // the circle (center xy, size, curve), type (x = 1: circle).
        public Vector4 GradColor;
        public Vector4 GradLine;
        public Vector4 GradShape;
        public Vector4 GradType;
        // From a spot on the screen to where it is in the world.
        public Vector4 PropCam;
        public Vector4 PropRay0;
        public Vector4 PropRayX;
        public Vector4 PropRayY;
        public fixed float PropMin[MaxProps * 4];
        public fixed float PropMax[MaxProps * 4];
    }

    private const string ShaderSource = @"
cbuffer Params : register(b0)
{
    float4 Color;
    float2 DepthUvScale;
    float  Epsilon;
    uint   Mode;
    float  BeyondDistance;
    uint   StencilKeepMask;
    uint   HasStencil;
    uint   HasSeeThrough;
    float4 Projection;
    float2 DepthSize;
    float2 SeeThroughUvScale;
    float2 ScreenSize;
    uint   RectCount;
    uint   EdgeRadius;
    float  SeeThroughMax;
    uint   HasScene;
    uint   FringeRadius;
    uint   KeepCharacters;
    float4 Rects[32];
    uint   CharRectCount;
    uint   HasTiles;
    uint   CapDone;
    uint   PropCount;
    float4 CharRects[32];
    float4 BgShift;
    float4 CapBack[12];
    uint   CapCount;
    uint   CapScale;
    float  CapWeight;
    uint   CapPhase;
    float4 GradColor;
    float4 GradLine;
    float4 GradShape;
    float4 GradType;
    float4 PropCam;
    float4 PropRay0;
    float4 PropRayX;
    float4 PropRayY;
    float4 PropMin[48];
    float4 PropMax[48];
};

Texture2D DepthTex : register(t0);
Texture2D SceneTex : register(t1);
Texture2D<uint2> StencilTex : register(t2);
Texture2D SeeThroughTex : register(t3);
SamplerState PointSampler : register(s0);

// Depth buffer value -> distance from the camera (metres), works for any projection.
float ViewDistance(float d)
{
    float denom = d * Projection.y - Projection.x;
    if (abs(denom) < 1e-12)
        return 1e30;
    return abs((Projection.z - d * Projection.w) / denom);
}

// Inside the screen area of one of your own actors? (Leftover weapons and props of
// hidden people are marked as characters too; this tells them apart.)
bool InMyActorArea(int2 px)
{
    if (CharRectCount == 0)
        return true;
    for (uint r = 0; r < CharRectCount; r++)
    {
        float4 rc = CharRects[r];
        if (px.x >= rc.x && px.y >= rc.y && px.x < rc.z && px.y < rc.w)
            return true;
    }
    return false;
}

// Game windows: RectCount's low bits = how many; bit 16 set = cover them with the color
// (Keep the game's windows visible: off) instead of keeping them.
uint WindowCount() { return RectCount & 0xFFFF; }
bool CoverWindows() { return (RectCount & 0x10000) != 0; }
// Is this spot on the screen at all? (Spots past the edge can't be used as background:
// where your character touches the edge of the picture they'd read the character itself.)
bool OnScreen(int2 px)
{
    return px.x >= 0 && px.y >= 0 && px.x < (int)ScreenSize.x && px.y < (int)ScreenSize.y;
}

// (with the few pixels of frame and shadow around it)
bool InGameWindow(int2 px)
{
    for (uint r = 0; r < WindowCount(); r++)
    {
        float4 rc = Rects[r] + float4(-10, -10, 10, 10);
        if (px.x >= rc.x && px.y >= rc.y && px.x < rc.z && px.y < rc.w)
            return true;
    }
    return false;
}

// One pixel per 4x4 block: r = a close character pixel is in it, g = background, b = part of something you spawned.
Texture2D<float4> Blocks4 : register(t11);
static bool g_Building = false; // the blocks are being made right now

// Part of something you spawned? The world is hidden, but bits of it can be left (grass, someone's umbrella):
// only what really is where your things are counts.
bool IsProp(int2 px)
{
    if (PropCount == 0 || px.x < 0 || px.y < 0 || px.x >= (int)ScreenSize.x || px.y >= (int)ScreenSize.y)
        return false;
    // (going through all the boxes is slow: a block without any answers right away)
    if (HasTiles != 0 && !g_Building && Blocks4.Load(int3(px / 4, 0)).b < 0.5)
        return false;
    float2 uv = (float2(px) + 0.5) / ScreenSize;
    float d = DepthTex.SampleLevel(PointSampler, uv * DepthUvScale, 0).r;
    if (d <= Epsilon || d >= 1.0 - Epsilon)
        return false;
    float away = ViewDistance(d);
    float3 p = PropCam.xyz + (PropRay0.xyz + PropRayX.xyz * uv.x + PropRayY.xyz * uv.y) * away;
    float slack = 0.03 + away * 0.002;
    [loop] for (uint i = 0; i < PropCount; i++)
    {
        if (all(p >= PropMin[i].xyz - slack) && all(p <= PropMax[i].xyz + slack))
            return true;
    }
    return false;
}

// Is a character pixel (stencil) within about 12 pixels?
bool NearCharacter(float2 uv)
{
    if (HasStencil == 0 || StencilKeepMask == 0)
        return true; // can't tell; the distance checks still apply
    float2 texel = 1.0 / ScreenSize;
    [loop] for (int ring = 1; ring <= 3; ring++)
    {
        [loop] for (int k = 0; k < 8; k++)
        {
            float a = k * 0.785398;
            float2 o = float2(cos(a), sin(a)) * (ring * 4.0) * texel;
            uint s = StencilTex.Load(int3(int2((uv + o) * DepthUvScale * DepthSize), 0)).g;
            if ((s & StencilKeepMask) != 0)
                return true;
        }
    }
    return false;
}

// Should this screen pixel become the flat color? (prop: 1 or 0 when it's known already if it's something you spawned, else -1)
bool IsBackgroundIf(int2 px, int prop)
{
    float2 uv = (float2(px) + 0.5) / ScreenSize;
    float d = DepthTex.SampleLevel(PointSampler, uv * DepthUvScale, 0).r;
    bool empty = (d <= Epsilon) || (d >= 1.0 - Epsilon);
    bool isFar = BeyondDistance > 0 && ViewDistance(d) > BeyondDistance;

    bool background;
    if (StencilKeepMask != 0 && HasStencil != 0)
    {
        // Only keep pixels the game marked as characters (and only close ones,
        // so 'Ignore past' / the Gap still paint far-away people).
        uint stencil = StencilTex.Load(int3(int2(uv * DepthUvScale * DepthSize), 0)).g;
        bool character = (stencil & StencilKeepMask) != 0 && InMyActorArea(px);
        background = !character || (isFar && KeepCharacters == 0);
        if (background)
        {
            bool mine = prop > 0;
            if (prop < 0)
                mine = IsProp(px);
            if (mine)
                background = false;
        }
    }
    else
    {
        background = empty || isFar;
    }

    // See-through things (fine hair strands, lace) don't mark the depth or stencil,
    // but the game draws them into their own layer (their position from the camera).
    // Keep one only if it really sits in front of what's behind it, within your
    // characters' distance, and right next to a character.
    if (background && HasSeeThrough != 0 && SeeThroughMax > 0)
    {
        float4 st = SeeThroughTex.SampleLevel(PointSampler, uv * SeeThroughUvScale, 0);
        float sd = length(st.xyz);
        float opaque = empty ? 1e30 : ViewDistance(d);
        if (sd > 0.05 && sd <= SeeThroughMax && sd < opaque - 0.02 && NearCharacter(uv))
            background = false;
    }

    return background;
}

bool IsBackground(int2 px) { return IsBackgroundIf(px, -1); }

// A close character pixel (not a far-away one that 'Ignore past' paints).
bool IsCloseCharacter(int2 px)
{
    float2 uv = (float2(px) + 0.5) / ScreenSize;
    uint stencil = StencilTex.Load(int3(int2(uv * DepthUvScale * DepthSize), 0)).g;
    if ((stencil & StencilKeepMask) == 0 || !InMyActorArea(px))
        return false;
    if (BeyondDistance <= 0 || KeepCharacters != 0)
        return true;
    float d = DepthTex.SampleLevel(PointSampler, uv * DepthUvScale, 0).r;
    return ViewDistance(d) <= BeyondDistance;
}

struct VSOut2 { float4 pos : SV_Position; float2 uv : TEXCOORD0; };

// ---------- Near-character tile map (speed) ----------
// Most of the screen is far from any character. A small map (one pixel per 16x16 block)
// says which blocks have a character close by, so everywhere else skips the expensive
// look-around entirely. It's built each frame in two tiny passes (PSTile, PSDilate).
// r = a (close) character is in or near this block, g = background is in or next to it.
Texture2D<float2> NearTiles : register(t9);
Texture2D<float2> TileMask : register(t10);

// Exactly IsCloseCharacter, but a 4x4 block with no character answers no without the
// costly reads (most of the samples around hair land in empty blocks).
bool CloseCharFast(int2 p)
{
    if (HasTiles != 0 && Blocks4.Load(int3(p / 4, 0)).r < 0.5)
        return false;
    return IsCloseCharacter(p);
}

// One pixel per 4x4 block: is any pixel a (close) character (r) / background (g) / something you spawned (b)?
float4 PSBlock4(VSOut2 i) : SV_Target
{
    g_Building = true;
    int2 origin = int2(i.pos.xy) * 4;
    float chara = 0, back = 0, thing = 0;
    [unroll] for (int y = 0; y < 4; y++)
    {
        [unroll] for (int x = 0; x < 4; x++)
        {
            int2 p = origin + int2(x, y);
            bool prop = IsProp(p);
            if (prop) thing = 1;
            if (IsCloseCharacter(p)) chara = 1;
            if (IsBackgroundIf(p, prop ? 1 : 0)) back = 1;
        }
    }
    return float4(chara, back, thing, 0);
}

bool MaybeNearCharacter(int2 px)
{
    if (HasTiles == 0)
        return true;
    return NearTiles.Load(int3(px / 16, 0)).r > 0.5;
}

// Inside a character, far from any background (the middle of a face or a dress): the
// edge blending can't find anything there, so it's skipped.
bool MaybeNearBackground(int2 px)
{
    if (HasTiles == 0)
        return true;
    return NearTiles.Load(int3(px / 16, 0)).g > 0.5;
}

// One pixel per 16x16 block: is any pixel in the block a (close) character (r) / background (g)?
float4 PSTile(VSOut2 i) : SV_Target
{
    int2 origin = int2(i.pos.xy) * 16;
    float chara = 0;
    // Blocks on the screen's edge count as next to background (off-screen reads as background).
    float back = (origin.x <= 0 || origin.y <= 0 || origin.x + 16 >= (int)ScreenSize.x || origin.y + 16 >= (int)ScreenSize.y) ? 1 : 0;
    // Built from the 4x4 block map (16 reads instead of 256 pixel checks).
    int2 b0 = int2(i.pos.xy) * 4;
    [unroll] for (int y = 0; y < 4; y++)
    {
        [unroll] for (int x = 0; x < 4; x++)
        {
            float2 m = Blocks4.Load(int3(b0 + int2(x, y), 0)).rg;
            chara = max(chara, m.x > 0.5 ? 1 : 0);
            back = max(back, m.y > 0.5 ? 1 : 0);
        }
    }
    return float4(chara, back, 0, 0);
}

// Grow the character blocks by the farthest distance the look-around reaches (plus a
// margin), and the background blocks by one block (edge blending reaches 4 pixels at most).
float4 PSDilate(VSOut2 i) : SV_Target
{
    int2 t = int2(i.pos.xy);
    int reach = max((int)FringeRadius, 8) + 8;
    int R = (reach + 15) / 16 + 1;
    float chara = 0, back = 0;
    [loop] for (int y = -R; y <= R; y++)
    {
        [loop] for (int x = -R; x <= R; x++)
        {
            float2 m = TileMask.Load(int3(t + int2(x, y), 0));
            if (m.x > 0.5)
                chara = 1;
            if (m.y > 0.5 && abs(x) <= 1 && abs(y) <= 1)
                back = 1;
        }
    }
    return float4(chara, back, 0, 0);
}

// ---- Wall textures (GradType.y = which, z = strength, w = size + 16 * seed) ----
float WtHash(float2 p)
{
    float3 p3 = frac(float3(p.xyx) * 0.1031);
    p3 += dot(p3, p3.yzx + 33.33);
    return frac((p3.x + p3.y) * p3.z);
}

float2 WtHash2(float2 p)
{
    float3 p3 = frac(float3(p.xyx) * float3(0.1031, 0.1030, 0.0973));
    p3 += dot(p3, p3.yzx + 33.33);
    return frac((p3.xx + p3.yz) * p3.zy);
}

float WtNoise(float2 p)
{
    float2 i = floor(p);
    float2 f = frac(p);
    float2 u = f * f * (3.0 - 2.0 * f);
    float a = WtHash(i);
    float b = WtHash(i + float2(1, 0));
    float c = WtHash(i + float2(0, 1));
    float d = WtHash(i + float2(1, 1));
    return lerp(lerp(a, b, u.x), lerp(c, d, u.x), u.y);
}

float WtFbm(float2 p)
{
    float sum = 0;
    float amp = 0.5;
    [loop] for (int o = 0; o < 5; o++)
    {
        sum += amp * WtNoise(p);
        p = p * 2.03 + float2(17.1, 9.7);
        amp *= 0.5;
    }
    return sum / 0.96875;
}

float WtCells(float2 p)
{
    float2 i = floor(p);
    float2 f = frac(p);
    float d = 8.0;
    [loop] for (int y = -1; y <= 1; y++)
    {
        [loop] for (int x = -1; x <= 1; x++)
        {
            float2 o = float2(x, y);
            float2 r = o + WtHash2(i + o) - f;
            d = min(d, dot(r, r));
        }
    }
    return sqrt(d);
}

// Height of the bumpy finishes (lit from the top left by the caller).
float WtHeight(int type, float2 q)
{
    if (type == 4) // orange peel: lots of small soft bumps
        return 1.0 - WtCells(q * 22.0) + 0.35 * WtNoise(q * 60.0);
    if (type == 5) // knockdown: flattened splotches
        return smoothstep(0.52, 0.62, WtFbm(q * 2.6));
    // concrete: gentle waves with small pits
    float pits = smoothstep(0.12, 0.0, WtCells(q * 16.0)) * step(0.72, WtHash(floor(q * 16.0)));
    return WtFbm(q * 3.0) * 0.6 - pits;
}

// How much the wall texture brightens/darkens this pixel. Worked out ONCE per pixel (at the
// start of PSMain) and kept in g_Wall: Paint() is used in many places and would otherwise
// copy all of this into each of them (a huge shader that took ages to compile).
static float g_Wall = 1.0;

// The finish itself, around 0. It never moves, so it's drawn once into a picture (GradType.y below 0: that one is ready).
Texture2D<float> WallTex : register(t16);

float WallRaw(float2 px)
{
    int type = (int)(abs(GradType.y) + 0.5);
    float seed = floor(GradType.w / 16.0);
    float size = max(GradType.w - seed * 16.0, 0.05);
    float2 q = px / ScreenSize.y * (6.0 / size) + seed * float2(17.31, 7.93);
    float v = 0;

    if (type == 1) // paper: fine fibers and grain
        v = (WtFbm(q * 6.0) - 0.5) * 0.9 + (WtNoise(q * 90.0) - 0.5) * 0.6 + (WtNoise(float2(q.x * 40.0, q.y * 4.0)) - 0.5) * 0.4;
    else if (type == 2) // canvas: woven threads
    {
        float a = sin(q.x * 70.0);
        float b = sin(q.y * 70.0);
        float over = sin(q.x * 35.0) * sin(q.y * 35.0);
        v = (over > 0 ? a : b) * 0.45 + (WtNoise(q * 25.0) - 0.5) * 0.5;
    }
    else if (type == 3) // venetian plaster: smooth, mottled clouds
    {
        float2 w = float2(WtFbm(q * 0.9), WtFbm(q * 0.9 + 5.2));
        v = (WtFbm(q * 1.1 + w * 2.0) - 0.5) * 2.2;
    }
    else if (type == 4 || type == 5 || type == 9) // bumpy finishes: shaded by a light from the top left
    {
        float e = 0.004 * (6.0 / size);
        float h = WtHeight(type, q);
        float hl = WtHeight(type, q + float2(-e, -e));
        v = (hl - h) * (type == 5 ? 6.0 : 3.5) + (h - 0.5) * 0.35;
        v = clamp(v, -1.2, 1.2);
    }
    else if (type == 6) // sponged: soft dabs in two sizes
        v = (WtFbm(q * 3.5) * 0.6 + WtFbm(q * 9.0) * 0.4 - 0.5) * 2.6;
    else if (type == 7) // rag rolled: folded, crumpled streaks
    {
        float2 w = float2(WtFbm(q * 1.3), WtFbm(q * 1.3 + 3.7));
        float n = WtFbm(float2(q.x * 1.6, q.y * 4.0) + w * 3.0);
        v = (n - 0.5) * 1.6 + (0.25 - abs(frac(n * 5.0) - 0.5)) * 1.2;
    }
    else if (type == 8) // brushed: long strokes
        v = (WtFbm(float2(q.x * 0.5, q.y * 16.0)) - 0.5) * 2.0 + (WtNoise(float2(q.x * 2.0, q.y * 60.0)) - 0.5) * 0.5;
    else if (type == 10) // film grain
        v = (WtHash(floor(q * 260.0)) - 0.5) * 2.0;

    return v;
}

float WallMul(float2 px)
{
    if (abs(GradType.y) < 0.5 || GradColor.w < 0.5)
        return 1.0;
    float v = 0;
    [branch] if (GradType.y < 0.0)
        v = WallTex.Load(int3(int2(px), 0));
    else
        v = WallRaw(px);
    return 1.0 + v * GradType.z * 0.5;
}

" + StudioShader + @"// The backdrop color at a pixel: the solid color, or the gradient when it's on.
float3 Paint(int2 px)
{
    if (GradColor.w < 0.5)
        return Color.rgb;
    float2 p = (float2(px) + 0.5) / ScreenSize;
    float t;
    if (GradType.x > 0.5)
    {
        float2 d = (p - GradShape.xy) * float2(ScreenSize.x / ScreenSize.y, 1);
        t = length(d) / max(GradShape.z, 0.001);
    }
    else
    {
        t = dot(p - 0.5, GradLine.xy) + 0.5;
    }
    t = saturate((t - GradLine.z) / max(GradLine.w, 0.001) + 0.5);
    t = pow(t, max(GradShape.w, 0.05));
    t = t * t * (3.0 - 2.0 * t);
    // (with a picture, Color is the picture's average, for what the game blends hair with)
    float3 near = StPicLook.x > 0.5 ? StPicBack.rgb : Color.rgb;
    float3 c = lerp(near, StPicLook.x > 0.5 && StPicBack.w > 0.5 ? near : GradColor.rgb, t);
    c = StudioColor(c, px);
    c *= g_Wall;
    // A touch of noise so the blend has no visible bands.
    float n = frac(sin(dot(float2(px), float2(12.9898, 78.233))) * 43758.5453) - 0.5;
    return saturate(c + n / 255.0);
}

float3 SceneAt(int2 px)
{
    return SceneTex.Load(int3(clamp(px, int2(0, 0), int2(ScreenSize) - 1), 0)).rgb;
}

// Fine hair strands aren't marked as character, so they'd be painted over.
// Near a character, work out how much of this pixel is strand and how much is
// the old background (from nearby hair and nearby background), then swap only
// the background part for the new color.
float3 ReplaceBackground(int2 px)
{
    if (HasScene == 0 || StencilKeepMask == 0 || HasStencil == 0 || FringeRadius == 0)
        return Paint(px);

    static const float2 dirs[8] = {
        float2(1, 0), float2(-1, 0), float2(0, 1), float2(0, -1),
        float2(0.7071, 0.7071), float2(-0.7071, 0.7071), float2(0.7071, -0.7071), float2(-0.7071, -0.7071) };

    int reach = (int)FringeRadius;

    // Quick check first: no character nearby means plain color (most of the screen).
    bool nearChar = false;
    if (MaybeNearCharacter(px))
    {
        [loop] for (int c = 0; c < 8 && !nearChar; c++)
        {
            nearChar = CloseCharFast(px + int2(round(dirs[c] * reach)))
                || CloseCharFast(px + int2(round(dirs[c] * (reach * 0.66))))
                || CloseCharFast(px + int2(round(dirs[c] * (reach * 0.33))));
        }
    }
    if (!nearChar)
        return Paint(px);

    float3 hairSum = 0; float hairCount = 0;
    float3 backSum = 0; float backCount = 0;

    [loop] for (int k = 0; k < 8; k++)
    {
        bool hit = false;
        [loop] for (int r = 2; r <= reach; r += 4)
        {
            int2 q = px + int2(round(dirs[k] * r));
            if (CloseCharFast(q))
            {
                hairSum += SceneAt(q);
                hairCount += 1;
                hit = true;
                break;
            }
        }
        if (!hit)
        {
            int2 q = px + int2(round(dirs[k] * (reach + 4)));
            if (!CloseCharFast(q) && !IsProp(q))
            {
                backSum += SceneAt(q);
                backCount += 1;
            }
        }
    }

    if (hairCount == 0 || backCount == 0)
        return Paint(px);

    float3 hair = hairSum / hairCount;
    float3 back = backSum / backCount;
    float3 here = SceneAt(px);

    // Only rescue strands where the game drew (nearly) your color behind them. If real
    // scenery is still behind this spot (ground, buildings), just paint it, so the
    // scenery can't show through as a ring around you.
    if (length(back - Color.rgb) > 0.08 || length(here - Color.rgb) > length(hair - Color.rgb) + 0.15)
        return Paint(px);

    float3 span = hair - back;
    float amount = saturate(dot(here - back, span) / max(dot(span, span), 0.0004));

    return saturate(here + (Paint(px) - back) * (1.0 - amount));
}

// With the color painted inside the game's drawing: near your characters keep the game's
// own picture (hair was blended against the color by the game), only nudged by the small
// local difference; everywhere else it's just the color (so birds, fog patterns and
// anything drawn later are covered).
// The most typical of up to 8 samples (the one closest to all the others), averaged with
// the samples that agree with it. A stray strand or a stale sample can't throw it off.
float3 RobustMean(float3 v[8], bool ok[8], float3 fallback)
{
    float best = 1e30; int bi = -1;
    [unroll] for (int i = 0; i < 8; i++)
    {
        if (!ok[i]) continue;
        float sum = 0;
        [unroll] for (int j = 0; j < 8; j++)
            if (ok[j]) sum += length(v[i] - v[j]);
        if (sum < best) { best = sum; bi = i; }
    }
    if (bi < 0)
        return fallback;
    float3 med = v[bi];
    float3 acc = 0; float n = 0;
    [unroll] for (int k = 0; k < 8; k++)
    {
        float3 dk = abs(v[k] - med);
        if (ok[k] && max(dk.r, max(dk.g, dk.b)) < 0.02) { acc += v[k]; n += 1; }
    }
    // Too few samples agreeing (e.g. a narrow gap between an arm and the body, where most
    // samples land on clothes or strands): trust the measured background instead.
    return n >= 3 ? acc / n : fallback;
}

// The game draws a faint brighten-whatever-is-behind layer around hair strands. Over a
// real sky it's invisible; over a flat color it shows as light scratches. It's easy to spot:
// the pixel is just the background made brighter (same color, scaled up). Pure colors hide it
// because their channels are already 0 or full.
bool IsBrightenedBackground(float3 here, float3 back)
{
    float3 w = float3(here.r < 0.995 ? 1 : 0, here.g < 0.995 ? 1 : 0, here.b < 0.995 ? 1 : 0);
    float bb = dot(w * back, back);
    if (bb < 0.0004)
        return false;
    float k = dot(w * here, back) / bb;
    if (k <= 1.004)
        return false;
    float3 diff = abs(here - saturate(back * k));
    return max(diff.r, max(diff.g, diff.b)) < 0.018;
}

float3 InjectedBackground(int2 px)
{
    static const float2 dirs[8] = {
        float2(1, 0), float2(-1, 0), float2(0, 1), float2(0, -1),
        float2(0.7071, 0.7071), float2(-0.7071, 0.7071), float2(0.7071, -0.7071), float2(-0.7071, -0.7071) };

    if (HasScene == 0 || StencilKeepMask == 0 || HasStencil == 0)
        return Paint(px);

    int reach = max((int)FringeRadius, 8);
    bool nearChar = false;
    if (MaybeNearCharacter(px))
    {
        [loop] for (int c = 0; c < 8 && !nearChar; c++)
        {
            nearChar = CloseCharFast(px + int2(round(dirs[c] * reach)))
                || CloseCharFast(px + int2(round(dirs[c] * (reach * 0.66))))
                || CloseCharFast(px + int2(round(dirs[c] * (reach * 0.33))))
                || CloseCharFast(px + int2(round(dirs[c] * 3)));
        }
    }
    // Long flyaway strands can reach far from the solid hair: inside your actors' area,
    // anything the game drew over the color is kept wherever it is.
    if (!nearChar && (!InMyActorArea(px) || InGameWindow(px)))
        return Paint(px);

    // Away from the solid hair, a pixel that is just the background the game drew (most of
    // your actors' box) is plain color: no need to look around it.
    if (!nearChar)
    {
        float3 dg = abs(SceneAt(px) - (Color.rgb - BgShift.rgb));
        if (max(dg.r, max(dg.g, dg.b)) < 0.012)
            return Paint(px);
    }

    // The background the game drew around here (just outside the hair).
    float3 globalBack = Color.rgb - BgShift.rgb; // what the game measured for the background
    float3 v[8]; bool ok[8];
    [unroll] for (int k = 0; k < 8; k++)
    {
        int2 q = px + int2(round(dirs[k] * (reach + 6)));
        ok[k] = OnScreen(q) && !CloseCharFast(q) && !IsProp(q) && !InGameWindow(q);
        v[k] = ok[k] ? SceneAt(q) : 0;
    }
    float3 back = RobustMean(v, ok, globalBack);
    float3 here = SceneAt(px);

    if (IsBrightenedBackground(here, back))
        return Paint(px);

    if (!nearChar)
    {
        // Far from the solid hair: only keep it if something was really drawn here.
        float3 dh = abs(here - back);
        if (max(dh.r, max(dh.g, dh.b)) < 0.012)
            return Paint(px);
    }
    // Solid color: the game drew (nearly) this color behind, so the small leftover
    // difference is just added.
    if (GradColor.w < 0.5)
        return saturate(here + (Paint(px) - back));

    // Gradient: the game drew the FIRST color behind everything, which can be far from the
    // gradient here. Only the background part of this pixel may change, or strands and
    // edges keep a ring of the first color (or get tinted). How much of it is strand:
    // compared with the hair right next to it, if any is found, else by how different it is.
    float3 hairSum = 0; float hairCount = 0;
    [loop] for (int h = 0; h < 8; h++)
    {
        [loop] for (int r = 2; r <= reach; r += 3)
        {
            int2 q = px + int2(round(dirs[h] * r));
            if (CloseCharFast(q))
            {
                hairSum += SceneAt(q);
                hairCount += 1;
                break;
            }
        }
    }
    float amount = saturate(length(here - back) / 0.25);
    if (hairCount > 0)
    {
        float3 span = hairSum / hairCount - back;
        if (dot(span, span) > 0.0025)
            amount = max(amount * 0.5, saturate(dot(here - back, span) / dot(span, span)));
    }
    return saturate(here + (Paint(px) - back) * (1.0 - amount));
}

// Gradient with the color painted inside the game: your character's own outermost pixels
// were blended by the game against the FIRST color. Swap that part for the gradient here.
float4 GradientEdge(int2 px)
{
    float covered = 0, total = 0;
    [loop] for (int y = -2; y <= 2; y++)
    {
        [loop] for (int x = -2; x <= 2; x++)
        {
            if (x == 0 && y == 0) continue;
            float w = 1.0 / (1.0 + x * x + y * y);
            total += w;
            if (IsBackground(px + int2(x, y)))
                covered += w;
        }
    }
    float f = covered / max(total, 1e-6);
    if (f <= 0.001)
        return float4(0, 0, 0, 0);

    float3 here = SceneAt(px);
    float3 back = Color.rgb - BgShift.rgb;

    // Your character's own color just inside the edge: of the nearby character pixels,
    // the one least like the first color.
    static const int2 dirs[8] = { int2(1,0), int2(-1,0), int2(0,1), int2(0,-1), int2(1,1), int2(-1,1), int2(1,-1), int2(-1,-1) };
    float3 inside = here; float best = -1;
    [loop] for (int k = 0; k < 8; k++)
    {
        [loop] for (int r = 2; r <= 3; r++)
        {
            int2 q = px + dirs[k] * r;
            if (!OnScreen(q) || IsBackground(q))
                continue;
            float3 c = SceneAt(q);
            float d = dot(c - back, c - back);
            if (d > best) { best = d; inside = c; }
        }
    }

    // How much of this pixel is the first color (the rest is your character).
    float bg;
    float3 span = inside - back;
    if (dot(span, span) > 0.004)
        bg = 1.0 - saturate(dot(here - back, span) / dot(span, span));
    else
        bg = saturate(f * 1.25); // character about the same color as the backdrop: by area
    bg = min(bg, saturate(f * 3.0)); // never deep inside the character
    return float4(saturate(here + (Paint(px) - back) * bg), 1);
}

// Transparent screenshot pictures:
Texture2D CapAvg : register(t5);       // this color's averaged frames
Texture2D CapSumA : register(t6);      // running: mean of picture (rgb), mean of picture.background (a)
Texture2D CapSumB : register(t7);      // running: mean of background (rgb), mean of background.background (a)
Texture2D CapBright : register(t8);    // running: share of colors where the pixel was just brightened background

// Is this pixel part of your scene (characters, or with props spawned, anything close)?
bool IsSubject(int2 px)
{
    if (StencilKeepMask != 0 && HasStencil != 0)
        return CloseCharFast(px) || IsProp(px);
    return !IsBackground(px);
}

// (screenshot pictures may be half size: px is in their own pixels)
float3 CapAt(Texture2D tex, int2 px)
{
    int2 size = int2(ScreenSize) / max((int)CapScale, 1);
    return tex.Load(int3(clamp(px, int2(0, 0), size - 1), 0)).rgb;
}

struct VSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };

// Transparent screenshot, step 1 (once per background color): finds the background right
// around each pixel in this color's averaged picture and adds everything the final step
// needs into running averages. Doing it one color at a time keeps memory use small.
struct PhaseOut
{
    float4 a : SV_Target0;
    float4 b : SV_Target1;
    float  c : SV_Target2;
};

PhaseOut PSPhase(VSOut i)
{
    static const float2 dirs[8] = {
        float2(1, 0), float2(-1, 0), float2(0, 1), float2(0, -1),
        float2(0.7071, 0.7071), float2(-0.7071, 0.7071), float2(0.7071, -0.7071), float2(-0.7071, -0.7071) };

    int S = max((int)CapScale, 1);
    int2 outPx = int2(i.pos.xy);
    int2 px = outPx * S + S / 2;
    int reach = max((int)FringeRadius, 8);
    float w = 1.0 / max(CapCount, 1);

    bool ok[8]; float3 v[8];
    [unroll] for (int s = 0; s < 8; s++)
    {
        int2 qf = px + int2(round(dirs[s] * (reach + 6)));
        ok[s] = OnScreen(qf) && !IsSubject(qf) && !InGameWindow(qf);
        v[s] = ok[s] ? CapAt(CapAvg, qf / S) : 0;
    }

    float3 I = CapAt(CapAvg, outPx);
    float4 known = CapBack[min(CapPhase, 11)];
    float3 B = RobustMean(v, ok, known.w > 0 ? known.rgb : I);
    // Around dense flyaways the spots further out can land on other strands, so the guess
    // turns into hair colour (and the strand here then looks like background: a missing
    // pixel). The game drew a flat colour back there: if the guess is far from the measured
    // background, trust the measurement.
    if (known.w > 0 && length(B - known.rgb) > 0.15)
        B = known.rgb;

    PhaseOut o;
    o.a = float4(I, dot(I, B)) * w;
    o.b = float4(B, dot(B, B)) * w;
    o.c = IsBrightenedBackground(I, B) ? w : 0;
    return o;
}

// Transparent screenshot, step 2: the best fit over all the background colors. Anything
// solid looks the same over every color; a see-through strand changes exactly as much as
// it lets the background through, which gives its true transparency and its own color.
float4 MatteAt(int2 outPx)
{
    static const float2 dirs[8] = {
        float2(1, 0), float2(-1, 0), float2(0, 1), float2(0, -1),
        float2(0.7071, 0.7071), float2(-0.7071, 0.7071), float2(0.7071, -0.7071), float2(-0.7071, -0.7071) };

    int S = max((int)CapScale, 1);
    int2 px = outPx * S + S / 2;
    int reach = max((int)FringeRadius, 8);

    bool subject = IsSubject(px);
    bool nearSubject = subject;
    [loop] for (int c = 0; c < 8 && !nearSubject; c++)
    {
        nearSubject = IsSubject(px + int2(round(dirs[c] * reach)))
            || IsSubject(px + int2(round(dirs[c] * (reach * 0.66))))
            || IsSubject(px + int2(round(dirs[c] * (reach * 0.33))))
            || IsSubject(px + int2(round(dirs[c] * 3)));
    }
    if (!nearSubject && (!InMyActorArea(px) || InGameWindow(px)))
        return float4(0, 0, 0, 0);

    // The running sums hold CapDone of CapCount colors (fewer when the shot finished early).
    float sumScale = CapDone > 0 ? (float)max(CapCount, 1) / (float)CapDone : 1.0;
    float4 A = CapSumA.Load(int3(outPx, 0)) * sumScale;
    float4 Bs = CapSumB.Load(int3(outPx, 0)) * sumScale;
    float bright = CapBright.Load(int3(outPx, 0)).r * sumScale;

    float3 meanI = A.rgb, meanB = Bs.rgb;
    float den = Bs.a - dot(meanB, meanB);   // how much the background changed between colors
    float num = A.a - dot(meanI, meanB);    // how much of that showed through here
    if (den < 0.0004)
        return subject ? float4(saturate(meanI), 1) : float4(0, 0, 0, 0);

    // The game's faint brightening layer around strands: not part of your character.
    if (!subject && bright > 0.999)
        return float4(0, 0, 0, 0);

    float showThrough = saturate(num / den);
    float alpha = 1.0 - showThrough;
    if (alpha < 0.004)
        return float4(0, 0, 0, 0);

    float3 color = saturate((meanI - meanB * showThrough) / alpha);
    return float4(color, alpha);
}

float4 PSMatte(VSOut i) : SV_Target
{
    return MatteAt(int2(i.pos.xy));
}

// A small sample of the transparency (256x144 spots spread over the picture), read back
// after each color: tells whether more colors still change anything (stop early) or
// whether the last color made edges jump (a ghost: do that color again).
float4 PSProbe(VSOut i) : SV_Target
{
    int S = max((int)CapScale, 1);
    float2 capSize = ScreenSize / S;
    int2 outPx = int2((float2(i.pos.xy) + 0.5) / float2(256, 144) * capSize);
    return float4(MatteAt(outPx).a, 0, 0, 1);
}

// Transparent screenshot, last touch: tidy single stray pixels in the fine strands only (never
// on your character's body, face or jewelry, which are marked as character):
//  - a see-through pixel whose neighbours are nearly all solid hair: a hole, filled from them
//  - a lone pixel floating in empty space: removed
//  - an odd-coloured pixel inside a strand whose neighbours all agree: given their colour
Texture2D CapOutTex : register(t13);
float4 PSClean(VSOut i) : SV_Target
{
    static const int2 nb[8] = { int2(1, 0), int2(-1, 0), int2(0, 1), int2(0, -1), int2(1, 1), int2(-1, 1), int2(1, -1), int2(-1, -1) };
    int S = max((int)CapScale, 1);
    int2 o = int2(i.pos.xy);
    int2 size = int2(ScreenSize) / S;
    float4 c = CapOutTex.Load(int3(o, 0));
    if (IsSubject(o * S + S / 2))
        return c;

    float4 n[8];
    int moreSolid = 0, lessSolid = 0;
    float3 solidSum = 0; float solidA = 0;
    float3 allSum = 0; float allA = 0;
    [unroll] for (int k = 0; k < 8; k++)
    {
        n[k] = CapOutTex.Load(int3(clamp(o + nb[k], int2(0, 0), size - 1), 0));
        allSum += n[k].rgb * n[k].a; allA += n[k].a;
        if (n[k].a > c.a + 0.35) { moreSolid++; solidSum += n[k].rgb * n[k].a; solidA += n[k].a; }
        if (n[k].a < c.a - 0.35) lessSolid++;
    }

    // A hole in a strand.
    if (moreSolid >= 6 && solidA > 0)
        return float4(solidSum / solidA, solidA / moreSolid);

    // A lone speck in empty space.
    if (lessSolid >= 7)
        return allA > 0.001 ? float4(allSum / allA, allA / 8.0) : float4(0, 0, 0, 0);

    // An odd-coloured pixel in a strand whose neighbours agree with each other.
    if (c.a > 0.25)
    {
        float3 mean = 0; float cnt = 0;
        [unroll] for (int a = 0; a < 8; a++)
            if (n[a].a > 0.25) { mean += n[a].rgb; cnt += 1; }
        if (cnt >= 6)
        {
            mean /= cnt;
            float spread = 0;
            [unroll] for (int b = 0; b < 8; b++)
                if (n[b].a > 0.25) spread = max(spread, length(n[b].rgb - mean));
            if (spread < 0.12 && length(c.rgb - mean) > 0.3)
                return float4(mean, c.a);
        }
    }
    return c;
}

// Normal screenshot: the averaged picture, fully solid.
float4 PSOpaque(VSOut i) : SV_Target
{
    return float4(saturate(CapAt(CapAvg, int2(i.pos.xy))), 1);
}

// Transparent screenshot, waiting for things to settle: a small fingerprint of the whole
// screen (corners included). When it stops changing, ReShade and the game have caught up.
float4 PSFingerprint(VSOut i) : SV_Target
{
    int2 cell = int2(i.pos.xy);
    float2 cellSize = ScreenSize / float2(128, 72);
    float3 sum = 0;
    [unroll] for (int y = 0; y < 4; y++)
        [unroll] for (int x = 0; x < 4; x++)
        {
            int2 p = int2((float2(cell) + (float2(x, y) + 0.5) / 4.0) * cellSize);
            sum += SceneTex.Load(int3(clamp(p, int2(0, 0), int2(ScreenSize) - 1), 0)).rgb;
        }
    return float4(sum / 16.0, 1);
}

// When shrinking, each screenshot pixel is the average of a 2x2 block (supersampling).
float4 PSAccum(VSOut i) : SV_Target
{
    int S = max((int)CapScale, 1);
    int2 o = int2(i.pos.xy) * S;
    float3 sum = 0;
    [loop] for (int y = 0; y < S; y++)
        [loop] for (int x = 0; x < S; x++)
            sum += SceneTex.Load(int3(o + int2(x, y), 0)).rgb;
    return float4(sum / (S * S) * CapWeight, 0);
}

// ---------- Glossy floor ----------
// Everything here is in the game's own units: from a spot on the screen to the floor, and from there up again
// (mirrored) until it meets a character that's in the picture. It can only mirror what the camera sees.
cbuffer FloorParams : register(b1)
{
    float4 FCam;    // camera, and the floor's height
    float4 FRay0;   // the way into the picture at the top left corner (1 metre deep)...
    float4 FRayX;   // ...and what's added going right and down
    float4 FRayY;
    float4 FCol0;   // world -> picture
    float4 FCol1;
    float4 FCol3;
    float4 FLook;   // strength, how high it reaches, blur (pixels per metre up at 1 metre away), how far everything that's mirrored is around the middle
    float4 FSpot;   // middle of your characters (x, z), how far they spread, how far the floor goes on around them
    float4 FWater;  // 1 = water, how strong the ripples are, the time, how big they are
    float4 FTint;   // the water's color, how much of it
    float4 FSize;   // how many pixels of the screen one of the first pass is
};

float3 FloorClip(float3 p)
{
    float4 q = float4(p, 1);
    return float3(dot(q, FCol0), dot(q, FCol1), dot(q, FCol3));
}

float2 FloorPixel(float3 c)
{
    return float2(c.x / c.z * 0.5 + 0.5, 0.5 - c.y / c.z * 0.5) * ScreenSize;
}

// The first pass: color, and in one number how high up it is (centimetres, the whole part, +1; 0 = nothing there) and how sure that is (the rest).
Texture2D FloorTex : register(t14);

float FloorHigh(float a) { return (floor(a) - 1.0) * 0.01; }

// Something that shows in the floor? Your characters and the things you spawned.
bool FloorSolid(int2 p)
{
    if (StencilKeepMask != 0 && HasStencil != 0)
    {
        if (HasTiles != 0)
        {
            float4 around = Blocks4.Load(int3(p / 4, 0)); // most steps go past nothing at all
            if (max(around.r, around.b) < 0.5)
                return false;
        }
        if (CloseCharFast(p))
            return true;
        return IsProp(p);
    }
    return OnScreen(p) && !IsBackground(p);
}

float FloorDepth(int2 p)
{
    float2 uv = (float2(p) + 0.5) / ScreenSize;
    return ViewDistance(DepthTex.SampleLevel(PointSampler, uv * DepthUvScale, 0).r);
}

// Which way the water leans here: long slow waves with small ones on top. The small ones disappear in the distance.
float2 WaterSlope(float2 p, float away)
{
    float2 s = float2(0, 0);
    float t = FWater.z;
    float grow = 1.0;
    float size = 2.2 / max(FWater.w, 0.05);
    float seen = away * 0.0025;
    [loop] for (int w = 0; w < 9; w++)
    {
        float turn = w * 2.4 + 0.7;
        float2 way = float2(cos(turn), sin(turn));
        float a = dot(p, way) * size + t * sqrt(size) * 1.3 + sin(dot(p, float2(-way.y, way.x)) * size * 0.37 + w * 1.7 + t * 0.21) * 1.5;
        s += way * cos(a) * grow * exp(-seen * size);
        size *= 1.42;
        grow *= 0.84;
    }
    return s * FWater.y * 0.03;
}

// The spot on the floor at this place on the screen, and the way the light came from that you see in it.
bool FloorAt(float2 at, out float3 f, out float ahead, out float3 up, out float cosv, out float2 slope)
{
    f = float3(0, 0, 0);
    up = float3(0, 1, 0);
    cosv = 1.0;
    ahead = 0.0;
    slope = float2(0, 0);
    float3 dir = FRay0.xyz + FRayX.xyz * at.x + FRayY.xyz * at.y;
    if (dir.y > -0.0001)
        return false;
    ahead = (FCam.w - FCam.y) / dir.y;
    if (ahead <= 0.05)
        return false; // the camera is under the floor
    f = FCam.xyz + dir * ahead;
    float size = length(dir);
    cosv = -dir.y / size;
    up = float3(dir.x, -dir.y, dir.z);
    if (FWater.x > 0.5 && FWater.y > 0.0)
    {
        // (as seen from low down the waves hide their own backs, so they lean less)
        slope = WaterSlope(f.xz, ahead * size) * (0.25 + 0.75 * saturate(cosv * 2.5));
        float3 n = normalize(float3(-slope.x, 1.0, -slope.y));
        up = dir - n * 2.0 * dot(dir, n);
        up.y = max(up.y, 0.02 * size);
    }
    return true;
}

// Step 1: what does this spot of the floor mirror?
float4 PSFloorTrace(VSOut i) : SV_Target
{
    float3 f, up;
    float ahead, cosv;
    float2 slope;
    if (!FloorAt(i.pos.xy * FSize.x / ScreenSize, f, ahead, up, cosv, slope))
        return 0;

    // Only where it can meet something at all: a ring around your characters and things.
    float2 rel = f.xz - FSpot.xy, side = up.xz;
    float sideLong = length(side);
    float A = max(dot(side, side), 1e-8), B = dot(rel, side), C = dot(rel, rel) - FLook.w * FLook.w;
    float root = B * B - A * C;
    if (root <= 0.0)
        return 0;
    float far1 = (-B + sqrt(root)) / A;
    if (far1 <= 0.0)
        return 0;
    float len = min(FLook.y * 4.0 / up.y, far1);

    float3 a = FloorClip(f);
    float3 b = FloorClip(f + up * len);
    if (b.z < 0.05)
    {
        len *= saturate((a.z - 0.05) / max(a.z - b.z, 0.0001));
        b = FloorClip(f + up * len);
    }
    if (a.z < 0.05 || b.z < 0.04)
        return 0;
    float2 pa = FloorPixel(a), pb = FloorPixel(b);

    // Only as far as the edge of the picture.
    float2 way = pb - pa;
    float room = 1.0;
    if (way.y < 0) room = min(room, pa.y / -way.y);
    if (way.y > 0) room = min(room, (ScreenSize.y - pa.y) / way.y);
    if (way.x < 0) room = min(room, pa.x / -way.x);
    if (way.x > 0) room = min(room, (ScreenSize.x - pa.x) / way.x);
    float pixels = length(way) * room;
    if (pixels < 1.0)
        return 0;

    int steps = (int)clamp(pixels / (ScreenSize.y / 220.0), 8.0, 110.0);
    float lo = 0, hi = 0, w0 = a.z;
    bool hit = false;
    [loop] for (int n = 1; n <= steps; n++)
    {
        float k = room * n / steps;
        float w = 1.0 / lerp(1.0 / a.z, 1.0 / b.z, k);
        int2 q = int2(pa + way * k);
        if (FloorSolid(q))
        {
            float d = FloorDepth(q);
            if (d < w + 0.02 && w - d < 0.35 + abs(w - w0))
            {
                hi = k;
                hit = true;
                break;
            }
        }
        lo = k;
        w0 = w;
    }
    if (!hit)
        return 0;
    [loop] for (int m = 0; m < 6; m++)
    {
        float k2 = (lo + hi) * 0.5;
        float w2 = 1.0 / lerp(1.0 / a.z, 1.0 / b.z, k2);
        int2 q2 = int2(pa + way * k2);
        if (FloorSolid(q2) && FloorDepth(q2) < w2 + 0.02)
            hi = k2;
        else
            lo = k2;
    }

    float height = up.y * len * (hi * a.z) / ((1.0 - hi) * b.z + hi * a.z);
    float2 spot = pa + way * hi;
    float2 rim = min(spot, ScreenSize - spot) / (ScreenSize * 0.04);
    float sure = min(rim.x, rim.y); // (near the picture's edge it fades out instead of ending in a line)
    // Passing behind an arm or a skirt: what would be mirrored there isn't in the picture. From high up that's nearly everything.
    float behind = 1.0 / lerp(1.0 / a.z, 1.0 / b.z, hi) - FloorDepth(int2(spot));
    sure = saturate(min(sure, 1.0 - smoothstep(0.12, 0.5, behind)));
    if (sure < 0.01)
        return 0;
    return float4(SceneAt(int2(spot)), 1.0 + floor(clamp(height, 0.0, 50.0) * 100.0) + sure * 0.96875);
}

// Step 2: blurrier the further things are from the floor, like a real shiny one, and laid over the backdrop.
float4 PSFloorOver(VSOut i) : SV_Target
{
    int2 px = int2(i.pos.xy);
    [branch] if (!IsBackground(px) || InGameWindow(px)) // (first: the waves and the looking around are a lot of work)
    {
        discard;
        return float4(0, 0, 0, 0);
    }
    float2 at = (float2(px) + 0.5) / ScreenSize;
    float3 f, up;
    float ahead, cosv;
    float2 slope;
    if (!FloorAt(at, f, ahead, up, cosv, slope))
        discard;
    bool water = FWater.x > 0.5;
    float away = length(f.xz - FSpot.xy) - FSpot.z;
    if (away >= FSpot.w)
        discard;

    // How high up are the things mirrored around here?
    float2 mid = (float2(px) + 0.5) / FSize.x;
    int2 last = int2(ScreenSize / FSize.x) - 1;
    float unit = FLook.z / (FSize.x * ahead);
    float high = FloorHigh(FloorTex.Load(int3(clamp(int2(mid), int2(0, 0), last), 0)).a);
    if (high < 0)
    {
        float sumH = 0, countH = 0;
        [loop] for (int g = 0; g < 12; g++)
        {
            float turnG = g * 2.39996;
            float farG = unit * FLook.y * 2.0 * sqrt((g + 0.5) / 12.0) + 1.0;
            float hG = FloorHigh(FloorTex.Load(int3(clamp(int2(mid + float2(cos(turnG), sin(turnG)) * farG), int2(0, 0), last), 0)).a);
            if (hG >= 0)
            {
                sumH += hG;
                countH += 1;
            }
        }
        if (countH < 1 && !water)
            discard;
        high = countH < 1 ? 0.0 : sumH / countH;
    }

    // With a set there: only its flat part.
    float level = 1.0;
    if (StSetAt.w > 0.0)
    {
        g_NoShadow = true;
        StudioAt(at);
        level = g_Level;
        if (level <= 0.0)
            discard;
    }

    float blur = clamp(unit * high, 0.7, 40.0);
    float3 sum = 0;
    float found = 0;
    [loop] for (int t = 0; t < 24; t++)
    {
        float turn = t * 2.39996;
        float4 c = FloorTex.Load(int3(clamp(int2(mid + float2(cos(turn), sin(turn)) * (blur * sqrt((t + 0.5) / 24.0))), int2(0, 0), last), 0));
        if (c.a > 0)
        {
            float sure = frac(c.a) / 0.96875;
            sum += c.rgb * sure;
            found += sure;
        }
    }
    float rest = saturate(1.0 - max(away, 0.0) / FSpot.w);
    float fade = exp(-pow(high / max(FLook.y, 0.05), 1.5) * (water ? 0.35 : 1.4));
    float cover = found / 24.0 * fade;
    if (!water)
    {
        if (found < 0.05)
            discard;
        float shine = 0.12 + 0.88 * pow(saturate(1.0 - cosv), 1.3); // from above you look into a floor, from low down it shines
        return float4(sum / found, saturate(FLook.x * cover * shine * rest * level));
    }

    // Water: from low down it's a mirror for everything, from above you look through it.
    float mirror = saturate((0.03 + 0.97 * pow(saturate(1.0 - cosv), 2.2)) * (0.35 + 0.65 * FLook.x) * 1.15) * level;
    float3 toUp = normalize(up);
    float3 sky;
    float3 ends = float3(dot(toUp, FCol0.xyz), dot(toUp, FCol1.xyz), dot(toUp, FCol3.xyz));
    float2 at2 = ends.z > 0.02 ? float2(ends.x / ends.z * 0.5 + 0.5, 0.5 - ends.y / ends.z * 0.5) : float2(0.5, -0.5);
    at2 = clamp(at2, float2(-0.5, -1.0), float2(1.5, 1.0));
    g_NoShadow = true;
    StudioRay(at2, f + float3(0, 0.0005, 0), up);
    g_Level = 0.0;
    sky = Paint(int2(at2 * ScreenSize));
    float3 seen = found > 0.05 ? lerp(sky, sum / found, saturate(cover * 1.1)) : sky;

    // The waves catch the light.
    float3 l = length(StKey.xyz) > 0.1 ? StKey.xyz : float3(0.4, 0.8, -0.45);
    float glint = pow(saturate(dot(toUp, l)), 260.0) * 0.8;
    seen = saturate(seen * (1.0 + dot(slope, float2(2.2, 1.6))) + glint);

    // Its own color, a little uneven like light on the bottom of a pool.
    float2 bed = f.xz * 1.1 + slope * 3.0;
    float web = WtCells(bed + float2(WtNoise(bed * 0.8 + FWater.z * 0.15), WtNoise(bed * 0.8 - FWater.z * 0.12)) * 1.2);
    float lines = smoothstep(0.45, 0.95, web) * saturate(FWater.y * 2.0) * exp(-ahead * 0.06);
    float tint = FTint.w * level * (1.0 - 0.55 * lines) * (0.55 + 0.45 * cosv);
    float all = 1.0 - (1.0 - tint) * (1.0 - mirror);
    float3 color = (FTint.rgb * tint * (1.0 - mirror) + seen * mirror) / max(all, 0.0001);
    return float4(color, saturate(all * smoothstep(0.0, 0.35, rest)));
}

// Measures what color the game itself is drawing as the background right now
// (pure background spots well away from characters and game windows), so BillyBrio
// can tune the game's fog until it draws exactly your color. Then the game blends
// hair against the right color itself, which is the only way to get it perfect.
// Step 1: one GPU thread per spot of a 24x24 grid (all in parallel): the background there, or nothing.
float4 PSMeasureCell(VSOut i) : SV_Target
{
    static const float2 dirs[8] = {
        float2(1, 0), float2(-1, 0), float2(0, 1), float2(0, -1),
        float2(0.7071, 0.7071), float2(-0.7071, 0.7071), float2(0.7071, -0.7071), float2(-0.7071, -0.7071) };

    int2 g = int2(i.pos.xy);
    int2 px = int2((g.x + 0.5) / 24.0 * ScreenSize.x, (g.y + 0.5) / 24.0 * ScreenSize.y);
    if (!IsBackground(px))
        return float4(0, 0, 0, 0);

    for (uint r = 0; r < WindowCount(); r++)
    {
        float4 rc = Rects[r];
        if (px.x >= rc.x - 8 && px.y >= rc.y - 8 && px.x < rc.z + 8 && px.y < rc.w + 8)
            return float4(0, 0, 0, 0);
    }
    [loop] for (int k = 0; k < 8; k++)
    {
        if (CloseCharFast(px + int2(round(dirs[k] * 48))))
            return float4(0, 0, 0, 0);
    }
    return float4(SceneAt(px), 1);
}

// Transparent screenshot, before it starts: the color along your character's edges (mostly
// hair), so the backdrop colors can be centered on its brightness. Each of the 24x24 cells
// looks at 6x6 spots: character pixels with background just beside them.
// Returns the sum of their colors and how many there were (added up by PSMeasure).
float4 PSEdgeCell(VSOut i) : SV_Target
{
    static const int2 nb[8] = { int2(6, 0), int2(-6, 0), int2(0, 6), int2(0, -6), int2(4, 4), int2(-4, 4), int2(4, -4), int2(-4, -4) };
    int2 g = int2(i.pos.xy);
    float2 cell = ScreenSize / 24.0;
    float3 sum = 0;
    float count = 0;
    [loop] for (int y = 0; y < 6; y++)
    {
        [loop] for (int x = 0; x < 6; x++)
        {
            int2 px = int2((float2(g) + (float2(x, y) + 0.5) / 6.0) * cell);
            if (!OnScreen(px) || InGameWindow(px) || !IsSubject(px))
                continue;
            bool edge = false;
            [loop] for (int k = 0; k < 8 && !edge; k++)
                edge = OnScreen(px + nb[k]) && IsBackground(px + nb[k]);
            if (edge)
            {
                sum += SceneAt(px);
                count += 1;
            }
        }
    }
    return float4(sum, count);
}

// Step 2: add the 576 spots up (plain reads, quick).
Texture2D MeasureCells : register(t12);
float4 PSMeasure(VSOut i) : SV_Target
{
    float3 sum = 0;
    float count = 0;
    [loop] for (int gy = 0; gy < 24; gy++)
    {
        [loop] for (int gx = 0; gx < 24; gx++)
        {
            float4 c = MeasureCells.Load(int3(gx, gy, 0));
            sum += c.rgb;
            count += c.a;
        }
    }
    return float4(count > 0 ? sum / count : float3(0, 0, 0), count);
}

VSOut VSMain(uint id : SV_VertexID)
{
    VSOut o;
    float2 uv = float2((id << 1) & 2, id & 2);
    o.uv = uv;
    o.pos = float4(uv * float2(2, -2) + float2(-1, 1), 0, 1);
    return o;
}

// The wall's finish, for WallTex.
float4 PSWall(VSOut i) : SV_Target
{
    return float4(WallRaw(i.pos.xy), 0, 0, 1);
}

// The picture out of focus, at half the size, for StBlurTex.
float4 PSBlurPic(VSOut i) : SV_Target
{
    g_NoShadow = true;
    StudioAt(i.pos.xy * 2.0 / ScreenSize);
    return float4(g_Pic.rgb / max(StPicLook.w, 0.0001), g_Pic.a);
}

// The soft shadows at half the size, for StShadeTex.
float4 PSShade(VSOut i) : SV_Target
{
    if (StSetRig.z < 0.5 && !MaybeNearBackground(min(int2(i.pos.xy * 2.0), int2(ScreenSize) - 1)))
        return float4(0, 0, 0, 1); // the middle of a character: nobody looks there
    StudioAt(i.pos.xy * 2.0 / ScreenSize);
    return float4(g_Plain, 0, 0, 1);
}

float4 PSMain(VSOut i) : SV_Target
{
    int2 px = int2(i.pos.xy);
    // The middle of a character: nothing below would paint there, so don't work out the backdrop behind it.
    [branch] if (Mode != 1 && !MaybeNearBackground(px) && !InGameWindow(px))
    {
        discard;
        return float4(0, 0, 0, 0);
    }
    g_Wall = WallMul(float2(px) + 0.5);
    g_Ready = StudioReady(px);
    StudioAt((float2(px) + 0.5) / ScreenSize);

    // The game's own windows (GPose settings etc.) are already in the image. Inside a
    // window's box, keep what's window and paint what's just background showing through
    // (shadows, see-through margins), by comparing with the background right outside it.
    for (uint r = 0; r < WindowCount(); r++)
    {
        // Covering: include the window's frame and shadow too.
        float4 rc = Rects[r] + (CoverWindows() ? float4(-10, -10, 10, 10) : float4(0, 0, 0, 0));
        if (px.x >= rc.x && px.y >= rc.y && px.x < rc.z && px.y < rc.w)
        {
            if (HasScene == 0)
                discard;

            // Covering the windows: only your characters (seen through the window) stay.
            if (CoverWindows())
            {
                if (IsCloseCharacter(px))
                    discard;
                return float4(Paint(px), 1);
            }

            // With the color painted inside the game, the window was drawn on top of the
            // right picture already (your character or the color): keep it exactly.
            if (BgShift.w > 0)
                discard;

            // The nearest edge, and a pixel just outside it.
            float dl = px.x - rc.x, dr = rc.z - 1 - px.x, dt = px.y - rc.y, db = rc.w - 1 - px.y;
            float m = min(min(dl, dr), min(dt, db));
            int2 outside = px;
            if (m == dl) outside.x = (int)rc.x - 3;
            else if (m == dr) outside.x = (int)rc.z + 2;
            else if (m == dt) outside.y = (int)rc.y - 3;
            else outside.y = (int)rc.w + 2;

            float3 here = SceneAt(px);
            // With the color painted inside the game, the window was drawn over the color
            // already: compare with the measured background instead of a pixel outside
            // (which can be another window or HUD and made colored triangles).
            float3 back = BgShift.w > 0 ? Color.rgb - BgShift.rgb : SceneAt(outside);
            float a = saturate(length(here - back) / 0.2);
            if (a >= 0.999)
                discard;
            return float4(saturate(here + (Paint(px) - back) * (1.0 - a)), 1);
        }
    }

    bool background = IsBackground(px);

    if (Mode == 1)
        return background ? float4(1, 0, 1, 1) : float4(1, 1, 1, 1);

    if (background)
    {
        // The game already drew your color behind everything (and blended hair against it):
        // keep its picture, only correcting the tiny leftover difference.
        if (BgShift.w > 0)
        {
            // A character-marked bit outside your actors (a stray weapon or prop): paint it.
            if (StencilKeepMask != 0 && HasStencil != 0)
            {
                float2 suv = (float2(px) + 0.5) / ScreenSize;
                uint st = StencilTex.Load(int3(int2(suv * DepthUvScale * DepthSize), 0)).g;
                if ((st & StencilKeepMask) != 0)
                    return float4(Paint(px), 1);
            }
            return float4(InjectedBackground(px), 1);
        }
        return float4(ReplaceBackground(px), 1);
    }

    // Character edges: the game blended them with whatever was behind (a bright city
    // makes a white outline). Blend them with the new color instead, by how much
    // of their neighbourhood is background.
    if (GradColor.w >= 0.5 && BgShift.w > 0 && HasScene != 0)
    {
        if (!MaybeNearBackground(px))
            discard;
        float4 g = GradientEdge(px);
        if (g.a <= 0)
            discard;
        return g;
    }

    int radius = (int)EdgeRadius;
    if (radius <= 0 || !MaybeNearBackground(px))
        discard;

    float covered = 0, total = 0;
    [loop] for (int y = -radius; y <= radius; y++)
    {
        [loop] for (int x = -radius; x <= radius; x++)
        {
            if (x == 0 && y == 0) continue;
            float w = 1.0 / (1.0 + x * x + y * y);
            total += w;
            if (IsBackground(px + int2(x, y)))
                covered += w;
        }
    }

    float f = covered / max(total, 1e-6);
    if (f <= 0.001)
        discard;

    // Output alpha = how much color to mix in (alpha blending is on).
    return float4(Paint(px), saturate(f * 1.25));
}";

    // Depth-like textures in the game's RenderTargetManager, tried in this order.
    public static readonly (string Name, int Offset)[] DepthSources =
    [
        ("DepthStencil", 0x70),
        ("Depth copy A", 0x80),
        ("Depth copy B", 0x88),
        ("Depth copy C", 0x90),
        ("Depth copy D", 0xE8),
    ];

    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly IGameGui _gameGui;

    private ID3D11Device* _device;
    private ID3D11DeviceContext* _context;
    private ID3D11VertexShader* _vs;
    private ID3D11PixelShader* _ps;
    private ID3D11Buffer* _cb;
    private ID3D11SamplerState* _sampler;
    private ID3D11RasterizerState* _rasterizer;
    private ID3D11BlendState* _blend;
    private ID3D11PixelShader* _psMeasure;
    private ID3D11Texture2D* _measureTex;
    private ID3D11RenderTargetView* _measureRtv;
    private ID3D11Texture2D* _measureStaging0;
    private ID3D11Texture2D* _measureStaging1;
    private int _measureFrame;
    private ID3D11Texture2D* _sceneCopy;
    private ID3D11ShaderResourceView* _sceneCopySrv;
    private uint _sceneW, _sceneH;
    private int _sceneFormat;
    private bool _initFailed;
    private bool _hasLoggedDepth;

    public static FlatBackgroundRenderer? Instance { get; private set; }

    // Read by the draw callback (render thread = the thread that runs Draw).
    public static Vector3 PaintColor;
    private static FlatBackgroundSettings? Gradient;
    public static int DebugView;          // 0 off, 1 background mask (for testing only)
    public static int DepthSourceIndex;
    public static float Epsilon = 0.000001f;
    public static float BeyondDistance;   // 0 = only empty background
    public static uint StencilKeepMask;   // keep only pixels with these stencil bits (0 = off)
    public static bool KeepSeeThrough = true;
    public static int EdgeRadius = 0;    // off: the game already blended edges against (nearly) this color
    public static int FringeRadius = 56;

    // What the game is drawing as background (measured on the GPU, read back a frame later).
    public static Vector3 MeasuredBackground;
    public static float MeasuredCount;
    // The color along your character's edges (mostly hair), measured just before a transparent shot.
    private static Vector3 s_edgeColor;
    private static float s_edgeCount;
    private ID3D11PixelShader* _psEdgeCell;
    private readonly bool[] _stagingIsEdge = new bool[2];
    public static int MeasuredVersion;
    public static bool KeepCharacters = true;  // look this far (pixels) around characters for fine hair
    public static float SeeThroughMax;    // your characters' distance (+ Gap)

    // Where your own actors are on screen this frame (x0, y0, x1, y1 in pixels).
    private readonly float[] _charRects = new float[MaxCharRects * 4];
    private int _charRectCount;

    // Game windows to leave alone this frame (x0, y0, x1, y1 in pixels).
    private readonly float[] _uiRects = new float[MaxUiRects * 4];
    private int _uiRectCount;
    public static bool IsGameUiHidden => Instance?._gameGui.GameUiHidden ?? false;

    // The game's layer for see-through things (RenderTargetManager +0x118).
    private const int SeeThroughOffset = 0x118;

    private ID3D11ShaderResourceView* _stencilSrv;
    private nint _stencilResource;
    public string StencilInfo { get; private set; } = "unknown";

    public string Status { get; private set; } = "Not started.";
    public bool Failed => _initFailed;

    public FlatBackgroundRenderer(IDalamudPluginInterface pluginInterface, IGameGui gameGui)
    {
        Instance = this;
        _pluginInterface = pluginInterface;
        _gameGui = gameGui;
        _pluginInterface.UiBuilder.Draw += OnDraw;
        ShaderCache.Init(pluginInterface);
        ShaderCache.Warm(ShaderSource, "BrioFlatBackground", AllShaders); // compile in the background now
    }

    // ---------- Per frame ----------

    private bool _captureOnly;

    private void OnDraw()
    {
        // Portrait previewer: the picture with the game's windows, before anything of ours is drawn.
        PortraitPreviewRenderer.Instance?.QueueFirst();
        // Background bloom: gets ready for the game's next frame (it's drawn inside it).
        LensBlur.Instance?.Prepare();
        BackgroundBloom.Instance?.Prepare();
        ParticleRenderer.Instance?.Prepare();
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            OnDrawInner();
        }
        finally
        {
            Perf.AddCpu(System.Diagnostics.Stopwatch.GetTimestamp() - t0);
        }
        // Particles: normally already in the game's picture, but BillyDrop just painted over that.
        ParticleRenderer.Instance?.QueueAfterBillyDrop();
        // BillyBrio camera filter: drawn after BillyDrop (and after the screenshot reads the picture).
        // BillyBrio's own portrait previewer (no ReShade needed), then the camera filter over it,
        // then the post frame on top.
        PortraitPreviewRenderer.Instance?.Queue();
        CameraFilterRenderer.Instance?.Queue();
        AethergramFrame.Instance?.DrawOverlay();
    }

    // ---------- What BillyDrop costs per frame (shown in its settings) ----------
    public static class Perf
    {
        private static long s_cpuTicks;
        public static double CpuMs { get; private set; }  // BillyDrop's own work on the CPU, per frame
        public static double GpuMs { get; private set; }  // BillyDrop's passes on the GPU, per frame
        public static bool GpuKnown { get; private set; }
        /// <summary>Only for looking into something: nothing shows it, and asking the graphics card every frame isn't free.</summary>
        public static bool TimeTheGpu = false;

        public static void AddCpu(long ticks) => System.Threading.Interlocked.Add(ref s_cpuTicks, ticks);

        // A breakdown of BillyBrio's CPU work per frame (smoothed), and the slowest single part.
        public const int PartHide = 0, PartWorld = 1, PartHooks = 2;
        public static readonly string[] PartNames = ["Hiding people and strays", "Hide the world (scene walk)", "In-game painting hooks"];
        private static readonly long[] s_partTicks = new long[3];
        private static readonly long[] s_partWorst = new long[3];
        public static readonly double[] PartMs = new double[3];
        public static readonly double[] PartWorstMs = new double[3];
        public static long HookCalls, HookCallsShown;
        public static long GameReshows, GameReshowsPerSecond; // times the game tried to draw a hidden person again

        public static void AddPart(int part, long ticks)
        {
            System.Threading.Interlocked.Add(ref s_partTicks[part], ticks);
            if(ticks > s_partWorst[part]) s_partWorst[part] = ticks;
        }

        private static long s_lastFrame;
        private static double s_worstThisSecond, s_secondStart;
        public static double Fps { get; private set; }
        public static double WorstFrameMs { get; private set; } // slowest frame in the last second (stutters)

        /// <summary>Called once a frame: folds this frame's CPU time into a smooth average.</summary>
        public static void EndFrame()
        {
            long ticks = System.Threading.Interlocked.Exchange(ref s_cpuTicks, 0);
            double ms = ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            CpuMs = CpuMs * 0.95 + ms * 0.05;
            for(int i = 0; i < PartMs.Length; i++)
            {
                long pt = System.Threading.Interlocked.Exchange(ref s_partTicks[i], 0);
                PartMs[i] = PartMs[i] * 0.95 + pt * 1000.0 / System.Diagnostics.Stopwatch.Frequency * 0.05;
            }
            HookCallsShown = System.Threading.Interlocked.Exchange(ref HookCalls, 0);

            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            if(s_lastFrame != 0)
            {
                double frameMs = (now - s_lastFrame) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                if(frameMs > 0 && frameMs < 2000)
                {
                    Fps = Fps <= 0 ? 1000.0 / frameMs : Fps * 0.95 + (1000.0 / frameMs) * 0.05;
                    s_worstThisSecond = Math.Max(s_worstThisSecond, frameMs);
                }
                double secs = now / (double)System.Diagnostics.Stopwatch.Frequency;
                if(secs - s_secondStart >= 1.0)
                {
                    WorstFrameMs = s_worstThisSecond;
                    GameReshowsPerSecond = System.Threading.Interlocked.Exchange(ref GameReshows, 0);
                    s_worstThisSecond = 0;
                    s_secondStart = secs;
                    for(int i = 0; i < PartWorstMs.Length; i++)
                    {
                        PartWorstMs[i] = s_partWorst[i] * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                        s_partWorst[i] = 0;
                    }
                }
            }
            s_lastFrame = now;
        }

        public static void AddGpu(double ms)
        {
            GpuMs = GpuKnown ? GpuMs * 0.9 + ms * 0.1 : ms;
            GpuKnown = true;
        }
    }

    private void OnDrawInner()
    {
        DrawTimer();
        var flat = FlatBackgroundService.Instance;
        var injector = BackgroundInjector.Instance;
        _captureOnly = false;
        if(flat is null || !flat.IsActive || !flat.Settings.ExactColor || _initFailed)
        {
            if(injector is not null)
                injector.Enabled = false;
            LetGoOfPicture();
            if(!IsCapturing)
                LetGoOfAhead();

            // A normal screenshot works without the BillyDrop: just run the capture steps.
            if(IsCapturing && s_normalShot && !_initFailed && (_device != null || Initialize()))
            {
                _captureOnly = true;
                _charRectCount = 0;
                _uiRectCount = 0;
                _uiDisplay = ImGui.GetIO().DisplaySize;
                DrawCaptureProgressBar();
                var dlist = ImGui.GetBackgroundDrawList();
                delegate* unmanaged<nint, nint, void> cbk = &DrawCallback;
                ImGui.AddCallback(dlist, (delegate*<ImDrawListPtr, ImDrawCmdPtr, void>)(nint)cbk, null);
                ImGui.AddCallback(dlist, ImDrawCallbackEnum.ResetRenderState);
            }
            return;
        }

        if(_device == null && !Initialize())
            return;

        PaintColor = flat.BackColor;
        Gradient = flat.Settings;
        StencilKeepMask = (uint)Math.Clamp(flat.EffectiveStencilKeepMask, 0, 255);
        KeepGameWindows = flat.Settings.KeepGameWindows;
        KeepCharacters = flat.Settings.KeepMyStuffAnyDistance;
        KeepSeeThrough = false; // the game's see-through layer isn't hair-only; it left a band around characters
        CollectGameWindows();
        CollectMyActors(flat);
        CollectProps(flat);
        _uiDisplay = ImGui.GetIO().DisplaySize;
        CollectStudio(flat);
        DrawCaptureProgressBar();
        BeyondDistance = flat.Settings.PaintBehindCharacters ? flat.CurrentDistance : 0f;
        SeeThroughMax = flat.CurrentDistance;

        // Paint inside the game's drawing too (so hair is blended against the color by the game).
        if(injector is not null && UseInGamePainting && injector.EnsureReady())
        {
            injector.MainPicture = BackgroundInjector.FindMainPicture();
            // Around the things you spawned too. (It used to go by distance as soon as there was one, and then everything closer
            // than the farthest of them was left as the game drew it.)
            injector.StencilMode = StencilKeepMask != 0;
            for(int i = 0; i < _propCount; i++)
                (injector.PropMin[i], injector.PropMax[i]) = (_propMin[i], _propMax[i]);
            injector.PropCount = _propCount;
            // Just behind your farthest character (the same distance the background fits to).
            injector.DepthValue = DepthForDistance(BeyondDistance > 0 ? BeyondDistance : flat.CurrentDistance);
            injector.LinearColor = CaptureOverrideLinear ?? TunedInjectColor(PaintColor);
            injector.Enabled = injector.MainPicture != 0;
        }
        else if(injector is not null)
        {
            injector.Enabled = false;
        }

        var drawList = ImGui.GetBackgroundDrawList();
        delegate* unmanaged<nint, nint, void> callback = &DrawCallback;
        ImGui.AddCallback(drawList, (delegate*<ImDrawListPtr, ImDrawCmdPtr, void>)(nint)callback, null);
        ImGui.AddCallback(drawList, ImDrawCallbackEnum.ResetRenderState);
    }

    /// <summary>
    /// A thin progress bar across the top of the screen while a screenshot is being taken.
    /// Sized from the window (not the game's picture), so it looks the same when Custom
    /// Resolution changes the picture size. It's drawn after the shot is taken from the
    /// screen, so it never shows up in the screenshot.
    /// </summary>
    private static void DrawCaptureProgressBar()
    {
        if(!IsCapturing)
            return;
        DrawCancelButton();
        var vp = ImGui.GetMainViewport();
        var dl = ImGui.GetForegroundDrawList(vp);
        // Custom Resolution makes the window's pixels bigger or smaller; size everything by
        // how much it changed since the shot started, so it looks the same on your monitor.
        float zoom = s_baseDisplayH > 0 ? vp.Size.Y / s_baseDisplayH : 1f;
        float scale = Math.Max(0.5f, (s_baseDisplayH > 0 ? s_baseDisplayH : vp.Size.Y) / 1440f) * zoom;
        float fontSize = ImGui.GetFontSize() * zoom;
        float h = 6f * scale;
        var p0 = vp.Pos;
        var p1 = new Vector2(vp.Pos.X + vp.Size.X, vp.Pos.Y + h);
        dl.AddRectFilled(p0, p1, ImGui.GetColorU32(new Vector4(0f, 0f, 0f, 0.55f)));
        float f = Math.Clamp(CaptureProgress, 0f, 1f);
        dl.AddRectFilled(p0, new Vector2(vp.Pos.X + vp.Size.X * f, vp.Pos.Y + h), ImGui.GetColorU32(new Vector4(1f, 0.55f, 0.75f, 0.95f)));
        var label = $"BillyBrio {(s_clip ? "clip" : "screenshot")}: {CaptureStage}... {(int)(f * 100)}%";
        var size = ImGui.CalcTextSize(label) * zoom;
        var tp = new Vector2(vp.Pos.X + (vp.Size.X - size.X) / 2f, vp.Pos.Y + h + 4f * scale);
        dl.AddRectFilled(tp - new Vector2(8, 3) * zoom, tp + size + new Vector2(8, 3) * zoom, ImGui.GetColorU32(new Vector4(0f, 0f, 0f, 0.55f)), 6f * zoom);
        dl.AddText(ImGui.GetFont(), fontSize, tp, ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 1f)), label);
    }

    /// <summary>A Cancel button under the progress bar (Esc works too).</summary>
    private static void DrawCancelButton()
    {
        if(s_saving)
            return;
        try
        {
            var vp = ImGui.GetMainViewport();
            float zoom = s_baseDisplayH > 0 ? vp.Size.Y / s_baseDisplayH : 1f;
            float scale = Math.Max(0.5f, (s_baseDisplayH > 0 ? s_baseDisplayH : vp.Size.Y) / 1440f) * zoom;
            ImGui.SetNextWindowPos(new Vector2(vp.Pos.X + (vp.Size.X / 2f), vp.Pos.Y + (40f * scale)), ImGuiCond.Always, new Vector2(0.5f, 0f));
            ImGui.SetNextWindowBgAlpha(0.6f);
            const ImGuiWindowFlags flags = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoSavedSettings
                | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoMove;
            bool cancel = false;
            if(ImGui.Begin("###billybrio_capture_cancel", flags))
            {
                if(ImGui.Button(s_clip ? "Stop recording (Esc)" : "Cancel screenshot (Esc)"))
                    cancel = true;
            }
            ImGui.End();
            if(ImGui.IsKeyPressed(ImGuiKey.Escape, false))
                cancel = true;
            if(cancel)
                AbortCapture("you cancelled it.");
        }
        catch(Exception ex)
        {
            Brio.Log.Debug(ex, "[BillyBrio] Couldn't draw the screenshot Cancel button.");
        }
    }

    public static bool KeepGameWindows = true;
    public static bool UseInGamePainting = true;

    // ---------- Transparent screenshot ----------
    public static bool CaptureRequested;
    private static int s_captureWait;
    private static bool? s_restoreEnabled;
    private static bool? s_restoreExact;

    /// <summary>The screenshot is taken, but its file isn't finished yet.</summary>
    public static bool IsSaving => s_saving || s_retrySoon;
    private static bool s_retrySoon; // about to be taken again at a smaller size
    /// <summary>Hair and cloth are only frozen for the shot.</summary>
    public static bool HoldsPhysics => s_frozePhysics;
    public static bool IsCapturing => s_clip || CaptureRequested || CaptureOverrideLinear.HasValue || (!s_finished && !s_saving);

    public static string DefaultPngFolder =>
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "BillyBrio");

    /// <summary>Where transparent screenshots go (Settings or the BillyDrop panel; default Pictures\BillyBrio).</summary>
    public static string TransparentPngFolder
    {
        get
        {
            var chosen = global::Brio.Config.ConfigurationService.Instance?.Configuration.Interface.TransparentPngFolder;
            return string.IsNullOrWhiteSpace(chosen) ? DefaultPngFolder : chosen;
        }
    }

    /// <summary>Opens a folder picker for where transparent screenshots are saved.</summary>
    public static void ChoosePngFolder()
    {
        global::Brio.UI.UIManager.Instance.FileDialogManager.OpenFolderDialog(
            "Save screenshots in...",
            (success, path) =>
            {
                if(!success || string.IsNullOrWhiteSpace(path))
                    return;
                var config = global::Brio.Config.ConfigurationService.Instance;
                config.Configuration.Interface.TransparentPngFolder = path;
                config.ApplyChange();
            },
            TransparentPngFolder,
            true);
    }

    public static void ResetPngFolder()
    {
        var config = global::Brio.Config.ConfigurationService.Instance;
        config.Configuration.Interface.TransparentPngFolder = string.Empty;
        config.ApplyChange();
    }

    /// <summary>A small clickable link that opens the plugin installer on Custom Resolution.</summary>
    public static void DrawGetCustomResolutionButton(string id, string label = "Get Custom Resolution")
    {
        if(ImGui.SmallButton($"{label}###{id}"))
            CustomResolutionLink.OpenInstaller();
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("Optional, free plugin by 0x0ade (official plugin list, no custom repo needed).\nBillyBrio uses it to render transparent PNGs at double size for super smooth edges.\nClick to open the plugin installer.");
    }

    /// <summary>What you want in the names of your pictures, ending in "_", or nothing.</summary>
    internal static string NameForFiles()
    {
        try
        {
            string name = "";
            switch(global::Brio.Config.ConfigurationService.Instance?.Configuration.Interface.ScreenshotNames)
            {
                case 1 when global::Brio.Brio.TryGetService<global::Brio.Entities.EntityManager>(out var entities):
                    var actors = entities.TryGetAllActors().Where(a => a.TryGetCapability<global::Brio.Capabilities.Posing.PosingCapability>(out _)).ToList();
                    var selected = entities.SelectedEntity as global::Brio.Entities.Actor.ActorEntity;
                    name = (selected is not null && actors.Contains(selected) ? selected : actors.FirstOrDefault())?.FriendlyName ?? "";
                    if(actors.Count > 1 && name.Length > 0)
                        name += $" and {actors.Count - 1} more";
                    break;
                case 2 when global::Brio.Brio.TryGetService<global::Brio.Game.Core.ProjectSystem>(out var projects):
                    name = projects.CurrentProject?.Name ?? "";
                    break;
            }
            return string.IsNullOrWhiteSpace(name) ? "" : global::Brio.Core.SafeFile.Name(name) + "_";
        }
        catch(System.Exception ex)
        {
            global::Brio.Brio.Log.Warning(ex, "Couldn't put a name in the file name.");
            return ""; // never lose a picture over its name
        }
    }

    /// <summary>The "where PNGs go" controls, shared by the BillyDrop panel and the PNG button's right-click.</summary>
    public static void DrawPngFolderControls()
    {
        var modeCfg = global::Brio.Config.ConfigurationService.Instance;
        if(modeCfg is not null)
        {
            int mode = Math.Clamp(modeCfg.Configuration.Interface.ScreenshotMode, 0, 1);
            if(ImGui.RadioButton("Normal screenshot###billydrop_mode1", mode == 1))
            {
                modeCfg.Configuration.Interface.ScreenshotMode = 1;
                modeCfg.ApplyChange();
            }
            if(ImGui.IsItemHovered())
                ImGui.SetTooltip("Exactly what's on screen (BillyDrop or the world, ReShade included), with the same\nsize, double size, freezing and waiting for ReShade. Many frames averaged, so it's extra clean.");
            ImGui.SameLine();
            if(ImGui.RadioButton("Transparent background###billydrop_mode0", mode == 0))
            {
                modeCfg.Configuration.Interface.ScreenshotMode = 0;
                modeCfg.ApplyChange();
            }
            if(ImGui.IsItemHovered())
                ImGui.SetTooltip("Your characters and props with no background at all, ready for Photoshop.");
            bool confirm = modeCfg.Configuration.Interface.ConfirmScreenshots;
            if(ImBrio.Checkbox("Click twice to take a screenshot###billydrop_confirm", ref confirm))
            {
                modeCfg.Configuration.Interface.ConfirmScreenshots = confirm;
                modeCfg.ApplyChange();
            }
            if(ImGui.IsItemHovered())
                ImGui.SetTooltip("The first click (or hotkey press) only asks; click again within 3 seconds to take it.\nStops accidental shots. A screenshot in progress can always be cancelled (button or Esc).");
            bool layers = modeCfg.Configuration.Interface.ParticleLayers;
            if(ImBrio.Checkbox("PixieDot as separate layers###billydrop_layers", ref layers))
            {
                modeCfg.Configuration.Interface.ParticleLayers = layers;
                modeCfg.ApplyChange();
            }
            if(ImGui.IsItemHovered())
                ImGui.SetTooltip(global::Brio.UI.Widgets.World.ParticlesWidget.LayersTip);
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted("Self timer");
            foreach(var (seconds, name) in new[] { (0, "Off"), (3, "3 s"), (10, "10 s") })
            {
                ImGui.SameLine();
                if(ImGui.RadioButton($"{name}###billydrop_timer_{seconds}", modeCfg.Configuration.Interface.ScreenshotTimer == seconds))
                {
                    modeCfg.Configuration.Interface.ScreenshotTimer = seconds;
                    modeCfg.ApplyChange();
                }
            }
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted("Name in the file");
            foreach(var (kind, name, tip) in new[] { (0, "None", "BillyBrio_Screenshot_ and the date."),
                (1, "Character", "The one you've selected, or the first in the list, with \"and 2 more\" for groups.\nUses the names BillyBrio shows: rename someone in the list to pick your own, or see Censor names in Settings.\nThink of it before sharing the file, the name goes along."),
                (2, "Scene", "The name of the project you saved or loaded last.") })
            {
                ImGui.SameLine();
                if(ImGui.RadioButton($"{name}###billydrop_names_{kind}", modeCfg.Configuration.Interface.ScreenshotNames == kind))
                {
                    modeCfg.Configuration.Interface.ScreenshotNames = kind;
                    modeCfg.ApplyChange();
                }
                if(ImGui.IsItemHovered())
                    ImGui.SetTooltip(tip);
            }
            bool sound = modeCfg.Configuration.Interface.ShutterSound;
            if(ImBrio.Checkbox("Soft shutter sound when it's done###billydrop_sound", ref sound))
            {
                modeCfg.Configuration.Interface.ShutterSound = sound;
                modeCfg.ApplyChange();
                Clips.ShutterSound.Play();
            }
            ImGui.Spacing();
        }

        ImGui.TextDisabled("Screenshots are saved in:");
        ImGui.TextWrapped(TransparentPngFolder);
        if(ImGui.Button("Change folder...###billydrop_pngfolder"))
            ChoosePngFolder();
        ImGui.SameLine();
        if(ImGui.Button("Open folder###billydrop_pngopen"))
        {
            try
            {
                System.IO.Directory.CreateDirectory(TransparentPngFolder);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = TransparentPngFolder, UseShellExecute = true });
            }
            catch { }
        }
        var chosen = global::Brio.Config.ConfigurationService.Instance?.Configuration.Interface.TransparentPngFolder;
        if(!string.IsNullOrWhiteSpace(chosen))
        {
            ImGui.SameLine();
            if(ImGui.Button("Reset###billydrop_pngreset"))
                ResetPngFolder();
        }

        var cfg = global::Brio.Config.ConfigurationService.Instance;
        if(cfg is not null)
        {
            ImGui.Spacing();
            int choice = Math.Clamp(cfg.Configuration.Interface.TransparentPngResolution, 0, PngResolutionNames.Length - 1);
            bool hasCres = CustomResolutionLink.IsInstalled;
            ImGui.SetNextItemWidth(200 * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale);
            if(ImGui.Combo("PNG size###billydrop_pngres", ref choice, PngResolutionNames))
            {
                cfg.Configuration.Interface.TransparentPngResolution = choice;
                cfg.ApplyChange();
            }
            if(ImGui.IsItemHovered())
                ImGui.SetTooltip("The size of the saved screenshot. With Custom Resolution, BillyBrio switches the game to this size\n(or double, see below) just for the shot, waits for ReShade to catch up, then switches back.");

            if(choice > 0 && hasCres)
            {
                bool dbl = cfg.Configuration.Interface.SupersampleTransparentPngs;
                if(ImBrio.Checkbox("Render at double size (smoothest, needs a strong PC)###billydrop_pngdouble", ref dbl))
                {
                    cfg.Configuration.Interface.SupersampleTransparentPngs = dbl;
                    cfg.ApplyChange();
                }
                if(ImGui.IsItemHovered())
                    ImGui.SetTooltip("On: the shot is rendered at twice the PNG size (8K for a 4K PNG) and shrunk down,\nfor the smoothest hair strands. Very heavy at 4K: if the game gets too slow, Custom Resolution\nturns itself off and the shot stops. Off: the shot is rendered right at the PNG size.");
            }

            bool autoCrop = cfg.Configuration.Interface.TransparentAutoCrop;
            if(ImBrio.Checkbox("Trim the empty space around you###billydrop_autocrop", ref autoCrop))
            {
                cfg.Configuration.Interface.TransparentAutoCrop = autoCrop;
                cfg.ApplyChange();
            }
            if(ImGui.IsItemHovered())
                ImGui.SetTooltip("Transparent shots: cut off the empty see-through space around your character (keeping a small margin),\nso the PNG is ready to post or edit. Off: the PNG keeps the full screen size.");

            bool matchHair = cfg.Configuration.Interface.TransparentMatchHair;
            if(ImBrio.Checkbox("Match the backdrop to your hair (cleanest strands)###billydrop_matchhair", ref matchHair))
            {
                cfg.Configuration.Interface.TransparentMatchHair = matchHair;
                cfg.ApplyChange();
            }
            if(ImGui.IsItemHovered())
                ImGui.SetTooltip("On: right before the shot, BillyDrop measures the color along your character's edges (mostly hair)\nand uses backdrop colors just as bright, so the thinnest strands come out cleanest whatever color you had on.\nOff: the backdrop colors follow the brightness of your current BillyDrop color.");

            bool allColors = cfg.Configuration.Interface.TransparentAllColors;
            if(ImBrio.Checkbox("Smoothest hair (always use all 12 colors)###billydrop_allcolors", ref allColors))
            {
                cfg.Configuration.Interface.TransparentAllColors = allColors;
                cfg.ApplyChange();
            }
            if(ImGui.IsItemHovered())
                ImGui.SetTooltip("On: every transparent shot uses all 12 background colors: the least speckle in fine hair.\nOff: shots stop as soon as more colors stop making a difference (at least 8): quicker.");

            if(choice > 0 && !hasCres)
            {
                ImGui.TextColored(new Vector4(1f, 0.8f, 0.4f, 1f), "Needs the free Custom Resolution plugin");
                ImGui.TextDisabled("(until then, PNGs are saved at your screen size)");
                DrawGetCustomResolutionButton("billydrop_getcres");
            }
        }

    }

    /// <summary>
    /// Takes a transparent screenshot. If the flat background is off, it's switched on just
    /// for the screenshot and switched back off afterwards.
    /// </summary>
    public static void RequestCapture() => StartCapture(isRetry: false);

    // ---------- Click twice to take a screenshot ----------
    private static long s_armedUntil;

    /// <summary>True for a few seconds after the first click: the next click takes the shot.</summary>
    public static bool IsArmed => Environment.TickCount64 < s_armedUntil;

    // ---------- Self timer ----------
    private static long s_timerEnds;

    /// <summary>Counting down to a screenshot.</summary>
    public static bool TimerRunning => s_timerEnds > 0;

    // The big number in the middle. It's gone before the shot is taken.
    private static void DrawTimer()
    {
        if(s_timerEnds == 0)
            return;
        if(!FilmLook.InGPose || IsCapturing || s_saving)
        {
            s_timerEnds = 0;
            return;
        }
        long left = s_timerEnds - Environment.TickCount64;
        if(left <= 0)
        {
            s_timerEnds = 0;
            RequestCapture();
            return;
        }
        int number = (int)((left + 999) / 1000);
        float part = 1f - ((left % 1000) / 1000f); // every second starts big and settles
        var vp = ImGui.GetMainViewport();
        var dl = ImGui.GetForegroundDrawList(vp);
        float size = vp.Size.Y * (0.13f - (0.03f * MathF.Min(1f, part * 3f)));
        var text = number.ToString();
        var wide = ImGui.CalcTextSize(text) * (size / ImGui.GetFontSize());
        var at = vp.Pos + ((vp.Size - wide) * 0.5f);
        dl.AddText(ImGui.GetFont(), size, at + new Vector2(size * 0.03f), 0x90000000u, text);
        dl.AddText(ImGui.GetFont(), size, at, 0xE6FFFFFFu, text);
    }

    /// <summary>The screenshot button and hotkey: with "click twice" on, the first press only asks.</summary>
    public static void RequestCaptureConfirmed()
    {
        if(IsCapturing || s_saving)
            return;
        if(TimerRunning)
        {
            s_timerEnds = 0;
            Brio.PopToast("Self timer stopped.", "BillyBrio");
            return;
        }
        int wait = global::Brio.Config.ConfigurationService.Instance?.Configuration.Interface.ScreenshotTimer ?? 0;
        if(wait > 0)
        {
            // Pressing it again stops the countdown, so there's no need to ask twice.
            s_timerEnds = Environment.TickCount64 + (wait * 1000L);
            return;
        }
        bool confirm = global::Brio.Config.ConfigurationService.Instance?.Configuration.Interface.ConfirmScreenshots ?? true;
        if(!confirm || IsArmed)
        {
            s_armedUntil = 0;
            RequestCapture();
            return;
        }
        s_armedUntil = Environment.TickCount64 + 3000;
        Brio.PopToast(NormalScreenshotMode
            ? "Click again (or press the hotkey again) to take the screenshot."
            : "Click again (or press the hotkey again) to take the transparent screenshot.", "BillyBrio");
    }

    private static void StartCapture(bool isRetry)
    {
        s_retrySoon = false;
        var flat = FlatBackgroundService.Instance;
        if(flat is null || IsCapturing || s_saving)
        {
            if(isRetry && !IsCapturing && !s_saving)
                NoRetry();
            return;
        }

        s_finished = false;
        s_isRetry = isRetry;
        s_edgeCount = 0;
        CapAverageFrames = AllColors ? 16 : 12;
        s_usedDoubleSize = false;
        s_abortRequested = false;
        s_lastStep.Restart();
        s_wholeCapture.Restart();

        s_normalShot = (global::Brio.Config.ConfigurationService.Instance?.Configuration.Interface.ScreenshotMode ?? 1) == 1;

        // The shot's size is worked out from the screen size, which BillyDrop only sees while
        // it's on. If it was off (or never on yet), ask the game instead: otherwise the chosen
        // PNG size and double-size rendering were silently skipped (blurrier shots).
        if(!flat.Settings.Enabled || s_lastBackW <= 0 || s_lastBackH <= 0)
            RefreshScreenSizeFromGame();

        // What it looks like now, to know when ReShade is done. (Without BillyDrop on, a transparent shot looks different anyway.)
        (s_startW, s_startH) = (s_lastBackW, s_lastBackH);
        s_sizeChanges = false;
        s_canCompare = s_normalShot || (flat.Settings.Enabled && flat.Settings.ExactColor);
        ReShadeLog.Start();

        // Transparent shots need the BillyDrop (it's switched on just for the shot);
        // normal screenshots keep whatever is on screen.
        if(!s_normalShot && (!flat.Settings.Enabled || !flat.Settings.ExactColor))
        {
            s_restoreEnabled = flat.Settings.Enabled;
            s_restoreExact = flat.Settings.ExactColor;
            flat.Settings.Enabled = true;
            flat.Settings.ExactColor = true;
        }

        FreezeForCapture();
        global::Brio.Game.Posing.SkeletonService.HoldForShot = true; // Customize+ and everything else on your characters' bodies too
        WorldStop.HoldForShot(); // the moment you pressed it, not the one when everything is ready
        global::Brio.Game.Core.PosingQualityService.Instance?.FullQualityForScreenshot(true);
        global::Brio.Game.GPose.GameWindowHider.CaptureHideAll = true;
        s_newCapture = true;

        s_captureWait = 0;
        s_resizeWait = 0;
        s_stageTimer.Restart();
        s_baseDisplayH = ImGui.GetIO().DisplaySize.Y;
        CaptureProgress = 0f;
        CaptureStage = "Getting ready";
        s_expectW = s_expectH = 0;
        s_forceScale = 0;
        CaptureStatus = "Getting ready...";

        // Chosen size: render at twice that size with Custom Resolution, then shrink.
        int choice = global::Brio.Config.ConfigurationService.Instance?.Configuration.Interface.TransparentPngResolution ?? 0;
        if(choice > 0 && CustomResolutionLink.IsInstalled && s_lastBackW > 0 && s_lastBackH > 0)
        {
            int outH = choice switch { 1 => 1080, 2 => 1440, _ => 2160 };
            float aspect = (float)s_lastBackW / s_lastBackH;
            int outW = (int)MathF.Round(outH * aspect / 2f) * 2;
            bool doubleSize = !isRetry && (global::Brio.Config.ConfigurationService.Instance?.Configuration.Interface.SupersampleTransparentPngs ?? true);

            // #2: check the video memory first. Double size only if it fits (with room to spare);
            // otherwise take it at normal size right away instead of failing half-way.
            if(doubleSize && Instance is { } r && r.TryGetFreeVideoMemory(out long free))
            {
                long needDouble = EstimateCaptureBytes(outW * 2, outH * 2, outW, outH, ghostGuard: false, s_normalShot);
                if(needDouble > free * 0.85)
                {
                    doubleSize = false;
                    Brio.Log.Info($"[BillyBrio] Screenshot: double size needs about {needDouble / (1024 * 1024)} MB of video memory, {free / (1024 * 1024)} MB free: taking it at normal size.");
                    CaptureStatus = "Not enough video memory for double size: taking it at normal size.";
                }
            }
            int factor = doubleSize ? 2 : 1;
            s_usedDoubleSize = doubleSize;
            int w = outW * factor, h = outH * factor;
            s_expectW = (uint)w; s_expectH = (uint)h;
            s_forceScale = factor;
            if(s_lastBackW != w || s_lastBackH != h)
            {
                s_sizeChanges = true;
                CustomResolutionLink.SetSize(w, h);
                CaptureStatus = $"Switching to {w}x{h} for the shot...";
            }
        }

        // The ghost guard keeps a spare copy of the screenshot's sums: only when there's room.
        s_wantGhostGuard = true;
        if(!s_normalShot && Instance is { } inst && inst.TryGetFreeVideoMemory(out long freeNow))
        {
            int rw = s_expectW > 0 ? (int)s_expectW : s_lastBackW, rh = s_expectH > 0 ? (int)s_expectH : s_lastBackH;
            int scale = s_forceScale > 0 ? s_forceScale : 1;
            if(rw > 0 && rh > 0)
            {
                long withGuard = EstimateCaptureBytes(rw, rh, rw / scale, rh / scale, ghostGuard: true, normal: false);
                s_wantGhostGuard = withGuard <= freeNow * 0.85;
            }
        }

        CaptureRequested = true;
    }

    /// <summary>The game's current screen (swap chain) size, for when BillyDrop hasn't drawn yet.</summary>
    private static unsafe void RefreshScreenSizeFromGame()
    {
        try
        {
            var device = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Device.Instance();
            if(device == null || device->Width == 0 || device->Height == 0)
                return;
            s_lastBackW = (int)device->Width;
            s_lastBackH = (int)device->Height;
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "[BillyBrio] Couldn't read the game's screen size.");
        }
    }

    /// <summary>
    /// Rough video memory a screenshot needs: the game and ReShade growing to the render size,
    /// plus BillyBrio's own pictures at the PNG size.
    /// </summary>
    private static long EstimateCaptureBytes(int renderW, int renderH, int outW, int outH, bool ghostGuard, bool normal)
    {
        long current = (long)Math.Max(1, s_lastBackW) * Math.Max(1, s_lastBackH);
        long growth = Math.Max(0, (long)renderW * renderH - current) * 140; // game + ReShade render targets per extra pixel (rough)
        long sceneCopy = (long)renderW * renderH * 8;
        sceneCopy += LensBlur.Instance?.BytesFor(renderW, renderH) ?? 0;
        long perOut = 16 + 4 + 4 + (normal ? 0 : 16 + 16 + 2 + 4) + (ghostGuard ? 34 : 0); // avg, out, readback, transparent: sums, bright, cleanup (+ guard copies)
        return growth + sceneCopy + (long)outW * outH * perOut;
    }

    /// <summary>Free video memory right now (the budget Windows gives the game minus what it uses).</summary>
    private bool TryGetFreeVideoMemory(out long free)
    {
        free = 0;
        // (BillyDrop may not have been on yet: then it's asked from the same graphics card Dalamud uses)
        var device = _device != null ? _device : (ID3D11Device*)_pluginInterface.UiBuilder.DeviceHandle;
        if(device == null)
            return false;
        try
        {
            var iidDevice = new Guid("54ec77fa-1377-44e6-8c32-88fd5f44c84c");   // IDXGIDevice
            var iidAdapter3 = new Guid("645967a4-1392-4310-a798-8053ce3e93fd"); // IDXGIAdapter3
            IDXGIDevice* dxgiDevice = null;
            if(device->QueryInterface(&iidDevice, (void**)&dxgiDevice).FAILED || dxgiDevice == null)
                return false;
            IDXGIAdapter* adapter = null;
            var hr = dxgiDevice->GetAdapter(&adapter);
            dxgiDevice->Release();
            if(hr.FAILED || adapter == null)
                return false;
            IDXGIAdapter3* adapter3 = null;
            hr = adapter->QueryInterface(&iidAdapter3, (void**)&adapter3);
            adapter->Release();
            if(hr.FAILED || adapter3 == null)
                return false;
            DXGI_QUERY_VIDEO_MEMORY_INFO info;
            hr = adapter3->QueryVideoMemoryInfo(0, DXGI_MEMORY_SEGMENT_GROUP.DXGI_MEMORY_SEGMENT_GROUP_LOCAL, &info);
            adapter3->Release();
            if(hr.FAILED)
                return false;
            free = (long)info.Budget - (long)info.CurrentUsage;
            return true;
        }
        catch(Exception ex)
        {
            Brio.Log.Debug(ex, "[BillyBrio] Couldn't read free video memory.");
            return false;
        }
    }

    // ---------- Holding still for the screenshot ----------
    // Anything moving between the shots (hair physics, an idle animation) would smear, so
    // the screenshot freezes physics and every actor's motion, and puts back only what it froze.
    private static bool s_frozePhysics;
    private static readonly System.Collections.Generic.List<(global::Brio.Capabilities.Actor.ActionTimelineCapability Cap, float? Old)> s_frozenActors = [];

    private static void FreezeForCapture()
    {
        try
        {
            if(Brio.TryGetService<global::Brio.Game.Posing.PhysicsService>(out var physics) && !physics.IsFreezeEnabled)
                s_frozePhysics = physics.FreezeEnable();

            // (the list is empty, or it's a second try: then the ones from the first are still held, and stay on it)
            if(Brio.TryGetService<global::Brio.Entities.EntityManager>(out var entities))
            {
                foreach(var actor in entities.TryGetAllActors())
                {
                    if(!actor.TryGetCapability<global::Brio.Capabilities.Actor.ActionTimelineCapability>(out var timeline))
                        continue;
                    if(timeline.SpeedMultiplierOverride == 0f)
                        continue; // already frozen by you
                    s_frozenActors.Add((timeline, timeline.SpeedMultiplierOverride));
                    timeline.SetOverallSpeedOverride(0f);
                }
            }
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "[BillyBrio] Couldn't freeze everything for the screenshot.");
        }
    }

    private static void UnfreezeAfterCapture()
    {
        global::Brio.Game.Posing.SkeletonService.HoldForShot = false;
        s_shotEndedAt = Environment.TickCount64;
        WorldStop.LetGoOfShot();
        try
        {
            foreach(var (cap, old) in s_frozenActors)
            {
                try
                {
                    if(old.HasValue) cap.SetOverallSpeedOverride(old.Value);
                    else cap.ResetOverallSpeedOverride();
                }
                catch(Exception ex)
                {
                    // Someone left in the meantime: everyone else still has to move again.
                    Brio.Log.Debug(ex, "[BillyBrio] An actor was gone after the screenshot.");
                }
            }
            s_frozenActors.Clear();

            if(s_frozePhysics && Brio.TryGetService<global::Brio.Game.Posing.PhysicsService>(out var physics))
                physics.FreezeRevert();
            s_frozePhysics = false;
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "[BillyBrio] Couldn't unfreeze after the screenshot.");
        }
    }

    // Transparent screenshot size (with Custom Resolution).
    private static int s_lastBackW, s_lastBackH;
    private static uint s_expectW, s_expectH;
    private static int s_resizeWait;
    private static readonly System.Diagnostics.Stopwatch s_stageTimer = new();
    private static readonly System.Diagnostics.Stopwatch s_phaseTimer = new();

    /// <summary>Screenshot progress for the bar at the top of the screen (0..1), and what it's doing.</summary>
    public static float CaptureProgress;
    private static float s_baseDisplayH;
    public static string CaptureStage = "";
    private static int s_forceScale;
    private static bool s_newCapture;
    private static bool s_normalShot;     // true: a normal screenshot (no transparency)

    /// <summary>True when the screenshot button takes normal screenshots.</summary>
    public static bool NormalScreenshotMode => (global::Brio.Config.ConfigurationService.Instance?.Configuration.Interface.ScreenshotMode ?? 1) == 1;

    public static readonly string[] PngResolutionNames = ["Screen size", "1080p (1920x1080)", "1440p (2560x1440)", "4K (3840x2160)"];

    /// <summary>A popup that opens the folder with the new file selected, and a soft click.</summary>
    public static void SavedPopup(string message, string savedPath)
    {
        Clips.ShutterSound.Play();
        // Saved: clicking the popup opens the folder with the picture selected.
        try
        {
            var note = Brio.NotificationManager.AddNotification(new Dalamud.Interface.ImGuiNotification.Notification
            {
                Title = "BillyBrio",
                Content = message + "\n(Click to open the folder.)",
                Type = Dalamud.Interface.ImGuiNotification.NotificationType.Success,
                RespectUiHidden = false,
            });
            note.Click += _ =>
            {
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{savedPath}\"") { UseShellExecute = true });
                }
                catch(Exception ex)
                {
                    Brio.Log.Warning(ex, "[BillyBrio] Couldn't open the screenshot folder.");
                }
                note.DismissNow();
            };
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "[BillyBrio] Couldn't show the clickable screenshot popup.");
            Brio.PopToast(message, "BillyBrio", Dalamud.Interface.ImGuiNotification.NotificationType.Success);
        }
    }

    /// <summary>Opens a folder in Windows (and makes it first if it isn't there yet).</summary>
    public static void OpenFolder(string folder)
    {
        try
        {
            System.IO.Directory.CreateDirectory(folder);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(folder) { UseShellExecute = true });
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "[BillyBrio] Couldn't open the folder.");
            Brio.PopToast("Couldn't open that folder.", "BillyBrio");
        }
    }

    // The second try isn't coming: put back what was kept for it.
    private static void NoRetry()
    {
        s_retrySoon = false;
        CustomResolutionLink.Restore();
        UnfreezeAfterCapture();
        global::Brio.Game.Core.PosingQualityService.Instance?.FullQualityForScreenshot(false);
    }

    private static void BillyDropAsItWas()
    {
        if(FlatBackgroundService.Instance is { } flat)
        {
            if(s_restoreEnabled.HasValue) flat.Settings.Enabled = s_restoreEnabled.Value;
            if(s_restoreExact.HasValue) flat.Settings.ExactColor = s_restoreExact.Value;
        }
        s_restoreEnabled = null;
        s_restoreExact = null;
    }

    private static void FinishCapture(string message, bool ok, bool vramProblem = false)
    {
        // Always on the game's thread, and only once per screenshot.
        if(!Brio.Framework.IsInFrameworkUpdateThread)
        {
            Brio.Framework.RunOnFrameworkThread(() => FinishCapture(message, ok, vramProblem));
            return;
        }
        if(s_finished)
            return;
        s_finished = true;
        s_saving = false;
        s_lastStep.Reset();

        // Double size didn't fit in video memory: try once more right away at normal size.
        bool retry = !ok && vramProblem && s_usedDoubleSize && !s_isRetry;
        bool wasRetry = s_isRetry;
        s_isRetry = false;
        s_usedDoubleSize = false;
        if(ok && wasRetry)
            message += "\n(Double size didn't fit in video memory, so it was taken at normal size.)";
        if(retry)
            message = "Double size didn't fit in video memory: trying again at normal size...";

        CaptureStatus = message;
        BillyDropAsItWas();
        s_expectW = s_expectH = 0;
        s_forceScale = 0;
        // On a retry Custom Resolution goes straight to the smaller size (it still remembers
        // how you had it, so the size you normally play at comes back at the very end).
        if(!retry)
            CustomResolutionLink.Restore();
        global::Brio.Game.GPose.GameWindowHider.CaptureHideAll = false;
        if(!retry) // (a second try is of the same moment)
        {
            UnfreezeAfterCapture();
            global::Brio.Game.Core.PosingQualityService.Instance?.FullQualityForScreenshot(false);
        }

        var savedPath = ok ? s_lastSavedPath : null;
        s_lastSavedPath = null;
        if(savedPath is not null && System.IO.File.Exists(savedPath))
        {
            SavedPopup(message, savedPath);
        }
        else
        {
            Brio.PopToast(message, "BillyBrio",
                ok ? Dalamud.Interface.ImGuiNotification.NotificationType.Success
                : retry ? Dalamud.Interface.ImGuiNotification.NotificationType.Info
                : Dalamud.Interface.ImGuiNotification.NotificationType.Warning);
        }

        if(retry)
        {
            // Give Custom Resolution a moment to switch back first.
            s_retrySoon = true;
            _ = Brio.Framework.RunOnTick(() =>
            {
                if(!s_retrySoon)
                    return; // you took another one yourself in the meantime
                if(FilmLook.InGPose)
                    StartCapture(isRetry: true);
                else
                    NoRetry();
            }, TimeSpan.FromSeconds(2));
        }
    }

    // ---------- Keeping the screenshot from ever getting stuck ----------
    private static bool s_finished = true;
    private static string? s_lastSavedPath;
    private static bool s_saving;
    private static bool s_isRetry;
    private static bool s_usedDoubleSize;
    private static volatile bool s_abortRequested;
    private static readonly System.Diagnostics.Stopwatch s_lastStep = new();
    private static readonly System.Diagnostics.Stopwatch s_wholeCapture = new();

    /// <summary>Stops a screenshot in progress and puts everything back (HUD, freeze, size, BillyDrop).</summary>
    public static void AbortCapture(string reason)
    {
        if(s_clip)
        {
            if(Clips.ClipRecorder.Instance is { Recording: true } recorder)
                recorder.Stop(reason);
            EndClip();
            return;
        }
        // (While it's being saved there's nothing left to stop: the picture is taken, and everything is back already. The file just gets finished.
        // Stopping it then let a new one start, which the old one's "done" would end half-way.)
        if(!IsCapturing || s_saving)
            return;
        Brio.Log.Warning($"[BillyBrio] Screenshot stopped: {reason}");
        CaptureRequested = false;
        CaptureOverrideLinear = null;
        s_abortRequested = true;
        FinishCapture($"The screenshot stopped: {reason}", false);
    }

    /// <summary>Runs every frame (from the BillyDrop service): stops a screenshot that can't finish.</summary>
    public static void CaptureWatchdog(bool inGPose)
    {
        if(!IsCapturing || s_saving)
            return;

        if(!inGPose)
        {
            AbortCapture("you left GPose.");
            return;
        }

        // Each step normally runs every frame; nothing for 15 seconds means it's stuck
        // (the game stopped drawing the picture we work on, BillyDrop was turned off...).
        if(s_lastStep.IsRunning && s_lastStep.Elapsed.TotalSeconds > 15)
        {
            AbortCapture("it stopped getting new frames from the game.");
            return;
        }

        // Hard limit: even the biggest shot on a slow PC finishes well within 10 minutes.
        if(!s_clip && s_wholeCapture.IsRunning && s_wholeCapture.Elapsed.TotalMinutes > 10)
            AbortCapture("it took too long (over 10 minutes).");
    }
    public static string CaptureStatus = string.Empty;
    public static Vector3? CaptureOverrideLinear;
    // Two backgrounds with the same brightness (so the game's auto-exposure doesn't change
    // between them) but very different colors: green and magenta.
    private const int CapSettleFrames = 8;   // frames to wait after each color change
    private static int CapAverageFrames = 12; // frames averaged per color (16 with Smoothest hair; fixed for each shot)
    private readonly Vector3[] _captureColors = new Vector3[MaxCapColors];
    private readonly Vector3[] _capBack = new Vector3[MaxCapColors];
    private int _capCount = 2;
    private int _capScale = 1;
    private Vector2 _uiDisplay;

    /// <summary>
    /// Two backgrounds for the transparent screenshot (a greenish and a magenta-ish one) that
    /// are exactly as bright as your BillyDrop color, so the game's auto-exposure doesn't
    /// brighten or darken your character for the shot.
    /// </summary>
    private void PickCaptureColors(int count)
    {
        var c = _injectColor.X >= 0 ? _injectColor : new Vector3(ToLinear(PaintColor.X), ToLinear(PaintColor.Y), ToLinear(PaintColor.Z));
        float lum = 0.2126f * c.X + 0.7152f * c.Y + 0.0722f * c.Z;

        // Match your hair: the thinnest strands come out cleanest when the backdrop colors are
        // about as bright as the strands themselves (the game's picture isn't perfectly linear,
        // so a big brightness gap leaves a little backdrop color in see-through strands).
        bool matchHair = global::Brio.Config.ConfigurationService.Instance?.Configuration.Interface.TransparentMatchHair ?? true;
        if(matchHair && s_edgeCount >= 16)
        {
            var e = new Vector3(ToLinear(Math.Clamp(s_edgeColor.X, 0f, 1f)), ToLinear(Math.Clamp(s_edgeColor.Y, 0f, 1f)), ToLinear(Math.Clamp(s_edgeColor.Z, 0f, 1f)));
            float hairLum = 0.2126f * e.X + 0.7152f * e.Y + 0.0722f * e.Z;
            Brio.Log.Info($"[BillyBrio] Screenshot: edge color {s_edgeColor} ({s_edgeCount:0} spots), backdrop brightness {hairLum:0.000} instead of {lum:0.000}.");
            lum = hairLum;
        }
        lum = Math.Clamp(lum, 0.08f, 0.5f);

        // Two color changes that don't change brightness (green-magenta and orange-blue),
        // and colors spread evenly around them.
        var u = new Vector3(1f, -0.3982f, 1f);
        var v = new Vector3(0.3396f, 0f, -1f);
        var dirs = new Vector3[count];
        float spread = float.MaxValue;
        for(int k = 0; k < count; k++)
        {
            float a = MathF.PI * 2f * k / count;
            dirs[k] = u * MathF.Cos(a) + v * MathF.Sin(a);
            // The most this direction can go before a channel leaves 0..1.
            float maxHere = float.MaxValue;
            for(int ch = 0; ch < 3; ch++)
            {
                float d = ch == 0 ? dirs[k].X : ch == 1 ? dirs[k].Y : dirs[k].Z;
                if(d > 1e-4f) maxHere = MathF.Min(maxHere, (1f - lum) / d);
                else if(d < -1e-4f) maxHere = MathF.Min(maxHere, lum / -d);
            }
            spread = MathF.Min(spread, maxHere);
        }
        spread = Math.Max(spread, 0.05f);
        for(int k = 0; k < count; k++)
            _captureColors[k] = Vector3.Clamp(new Vector3(lum) + dirs[k] * spread, Vector3.Zero, Vector3.One);
    }
    private int _capPhase;

    private int _capFrames;
    // One "picture" = texture + render target view + shader resource view.
    private struct CapPic
    {
        public ID3D11Texture2D* Tex;
        public ID3D11RenderTargetView* Rtv;
        public ID3D11ShaderResourceView* Srv;
    }
    private CapPic _capAvg, _capSumA, _capSumB, _capBrightPic, _fpPic;
    private ID3D11Texture2D* _fpStaging0;
    private ID3D11Texture2D* _fpStaging1;
    private int _fpFrame;
    private float[]? _fpLast;
    private int _fpStable;
    private long _fpStillSince;
    private long _fpCalmSince;
    private bool _colorIsOn, _shotHold, _fpWasStill, _shotWatched;
    // Looked at every frame: new ones each time were big enough to make the .NET memory cleanup pause the game.
    private readonly float[]?[] _fpStore = new float[]?[2], _probeStore = new float[]?[3];
    private int _fpTurn, _probeTurn;
    private int _fpWaited;
    private float _fpLastDiff = float.MaxValue;
    private int _capRestarts;
    // Colors fully added to the running sums (the final step uses however many there are).
    private int _capDone;
    private const int MinColorsToSave = 6;
    private static bool AllColors => global::Brio.Config.ConfigurationService.Instance?.Configuration.Interface.TransparentAllColors ?? true;  // enough for a clean result if the shot can't finish
    // The probe: a 256x144 sample of the transparency after each color, read back without waiting.
    private ID3D11Texture2D* _probeStaging0;
    private ID3D11Texture2D* _probeStaging1;
    private int _probeRequest = -1, _probePendingColors = -1, _probeLastColors = -1, _probeDeltaColors = -1;
    private ID3D11Texture2D* _probePendingStaging;
    private float[]? _probeLast, _probePrev;
    private int _probeEdges, _probeBig, _probeSmall;
    private readonly System.Diagnostics.Stopwatch _gateTimer = new();
    // The ghost guard: a copy of the sums from before the last color, to undo a bad one.
    private CapPic _bakA, _bakB, _bakBright;
    private bool _ghostGuard;
    private int _bakColors = -1, _ghostRedos;
    private readonly int[] _colorRedos = new int[MaxCapColors];
    private static bool s_wantGhostGuard = true;
    private static string? s_partialNote;
    private static int s_earlyColors;
    private int _measureTick;
    private const int FpW = 128, FpH = 72;       // the settle check's picture (finer = notices edges)
    private const int SettleReadings = 8;        // fresh still readings in a row after a color change
    private const double MinSettleSeconds = 0.5; // and at least this long after it
    private const double MaxSettleSeconds = 20;  // give up waiting (moving ReShade grain never settles)
    private const float JumpDiff = 0.03f;        // a change this big while averaging: start that color over
    private uint _capSrcW, _capSrcH;   // the game's picture size when the shot started
    private int _capStrip;            // big steps are done a slice at a time, over several frames
    private int _capStrips = 6;
    private ID3D11PixelShader* _psAccum;
    private ID3D11PixelShader* _psPhase;
    private ID3D11PixelShader* _psFingerprint;
    private ID3D11PixelShader* _psOpaque;
    private ID3D11PixelShader* _psTile;
    private ID3D11PixelShader* _psDilate;
    private ID3D11PixelShader* _psBlock4;
    private ID3D11PixelShader* _psMeasureCell;
    private ID3D11PixelShader* _psProbe;
    private ID3D11PixelShader* _psClean;
    private ID3D11ShaderResourceView* _capOutSrv;
    private CapPic _capClean;
    private bool _capCleaned;
    private CapPic _tileMask, _nearTiles, _blocks4, _measureCells, _probePic;
    private uint _tileW, _tileH, _blockW, _blockH;
    private ID3D11BlendState* _blendAdd;
    private ID3D11Texture2D* _capOut;
    private ID3D11RenderTargetView* _capOutRtv;
    private ID3D11Texture2D* _capStaging;
    private uint _capW, _capH;
    private ID3D11PixelShader* _psMatte;

    /// <summary>True while the last frame's background was painted inside the game's drawing.</summary>
    public static bool InGamePaintingActive;

    private static float ToLinear(float c) => c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);

    // The color handed to the game is before its color grading (exposure, tone mapping...),
    // so it's tuned with the same screen measurement until the screen shows exactly your color.
    private Vector3 _injectColor = new(-1f);
    private Vector3 _injectFor = new(-1f);
    private int _injectMeasured;

    // A flash or a shimmer that goes by: the backdrop's color used to follow it, and then took a while to find its way back.
    private Vector3 _usualBack, _usualFor = new(-1f);
    private int _usualSeen;
    private long _passingSince;

    private bool OnlyPassing(Vector3 seen)
    {
        var off = Vector3.Abs(seen - _usualBack);
        bool same = MathF.Max(off.X, MathF.Max(off.Y, off.Z)) < 0.015f;
        if(!IsCapturing && _usualFor == PaintColor)
        {
            if(same)
            {
                _usualSeen++;
                _passingSince = 0;
                return false;
            }
            if(_usualSeen >= 15)
            {
                if(_passingSince == 0)
                    _passingSince = Environment.TickCount64;
                if(Environment.TickCount64 - _passingSince < 1500)
                    return true; // (still there after that: then the light really changed)
            }
        }
        (_usualBack, _usualFor, _usualSeen, _passingSince) = (seen, PaintColor, 0, 0);
        return false;
    }

    private Vector3 TunedInjectColor(Vector3 target)
    {
        var targetLinear = new Vector3(ToLinear(target.X), ToLinear(target.Y), ToLinear(target.Z));
        if(_injectFor != target || _injectColor.X < 0)
        {
            _injectFor = target;
            _injectColor = targetLinear;
            _injectMeasured = MeasuredVersion;
        }

        if(InGamePaintingActive && MeasuredVersion - _injectMeasured >= 6)
        {
            _injectMeasured = MeasuredVersion;
            var m = MeasuredBackground;
            var measuredLinear = new Vector3(ToLinear(Math.Clamp(m.X, 0f, 1f)), ToLinear(Math.Clamp(m.Y, 0f, 1f)), ToLinear(Math.Clamp(m.Z, 0f, 1f)));
            const float eps = 0.002f;
            float Step(float current, float want, float got)
            {
                // A channel at (or near) full brightness can't show any more, so pushing it
                // higher only hides it: the game would then blend hair against a color far
                // brighter than it shows (red rims, light scratches on pastel colors).
                // Aim just under full and let the final pass add the last bit.
                float top = ToLinear(0.97f);
                want = MathF.Min(want, top);
                // Close enough: leave it (stops it hunting back and forth as exposure shifts).
                if(MathF.Abs(want - got) < 0.004f)
                    return current;
                var ratio = Math.Clamp((want + eps) / (got + eps), 0.5f, 2f);
                return Math.Clamp(current * MathF.Pow(ratio, 0.3f), 0.00001f, 1000f);
            }
            _injectColor = new Vector3(
                Step(_injectColor.X, targetLinear.X, measuredLinear.X),
                Step(_injectColor.Y, targetLinear.Y, measuredLinear.Y),
                Step(_injectColor.Z, targetLinear.Z, measuredLinear.Z));
        }

        return _injectColor;
    }

    /// <summary>The depth-buffer value for a distance from the camera (the game's depth is reversed).</summary>
    private static float DepthForDistance(float distance)
    {
        if(distance <= 0)
            return 0f;
        var cams = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CameraManager.Instance();
        if(cams == null || cams->CurrentCamera == null || cams->CurrentCamera->RenderCamera == null)
            return 0f;
        var p = cams->CurrentCamera->RenderCamera->ProjectionMatrix;

        float Dist(float d)
        {
            float denom = d * p.M34 - p.M33;
            return MathF.Abs(denom) < 1e-12f ? 1e30f : MathF.Abs((p.M43 - d * p.M44) / denom);
        }

        // Closer = bigger depth. Find d where Dist(d) == distance.
        float lo = 0f, hi = 1f;
        for(int i = 0; i < 48; i++)
        {
            float mid = (lo + hi) * 0.5f;
            if(Dist(mid) > distance) lo = mid; else hi = mid;
        }
        return (lo + hi) * 0.5f;
    }

    /// <summary>Where the game's own windows are, so the color doesn't paint over them.</summary>
    private void CollectGameWindows()
    {
        _uiRectCount = 0;
        if(_gameGui.GameUiHidden)
            return;

        var manager = FFXIVClientStructs.FFXIV.Client.UI.RaptureAtkUnitManager.Instance();
        if(manager == null)
            return;

        var screen = ImGui.GetIO().DisplaySize;
        float screenArea = Math.Max(1f, screen.X * screen.Y);

        var list = manager->AtkUnitManager.AllLoadedUnitsList;
        int count = Math.Min((int)list.Count, 256);
        for(int i = 0; i < count && _uiRectCount < MaxUiRects; i++)
        {
            var addon = list.Entries[i].Value;
            if(addon == null || !addon->IsVisible || addon->RootNode == null)
                continue;
            if(addon->RootNode->Color.A == 0)
                continue;

            // The box around what's actually drawn (frames, pictures, text), so the
            // patch sits flush with the window and invisible windows get no patch at all.
            if(!VisibleBounds(addon, out var x0, out var y0, out var x1, out var y1))
                continue;

            float area = (x1 - x0) * (y1 - y0);

            // Skip tiny bits and full-screen layers (name plates, screen effects...).
            if(area < 16 || area > screenArea * 0.5f)
                continue;

            // Game window frames have a few see-through pixels of shadow around them; trim those.
            float inset = 6f * (addon->Scale > 0 ? addon->Scale : 1f);
            int o = _uiRectCount * 4;
            _uiRects[o] = MathF.Floor(x0 + inset); _uiRects[o + 1] = MathF.Floor(y0 + inset);
            _uiRects[o + 2] = MathF.Ceiling(x1 - inset); _uiRects[o + 3] = MathF.Ceiling(y1 - inset);
            _uiRectCount++;
        }
    }

    internal static bool VisibleBounds(FFXIVClientStructs.FFXIV.Component.GUI.AtkUnitBase* addon, out float x0, out float y0, out float x1, out float y1)
    {
        x0 = y0 = float.MaxValue;
        x1 = y1 = float.MinValue;
        bool any = false;

        var uld = addon->UldManager;
        int nodeCount = Math.Min((int)uld.NodeListCount, 2048);
        for(int n = 0; n < nodeCount; n++)
        {
            var node = uld.NodeList[n];
            if(node == null)
                continue;

            // Frames, pictures, text and whole components (the window frame and title bar
            // are a component).
            var type = node->Type;
            bool counts = (int)type >= 1000 ||
                type == FFXIVClientStructs.FFXIV.Component.GUI.NodeType.Image ||
                type == FFXIVClientStructs.FFXIV.Component.GUI.NodeType.NineGrid ||
                type == FFXIVClientStructs.FFXIV.Component.GUI.NodeType.Text ||
                type == FFXIVClientStructs.FFXIV.Component.GUI.NodeType.Counter;
            if(!counts || node->Width == 0 || node->Height == 0)
                continue;

            // Visible only if it and every parent are shown and not fully transparent.
            float scaleX = 1f, scaleY = 1f;
            bool shown = true;
            for(var p = node; p != null; p = p->ParentNode)
            {
                if((p->NodeFlags & FFXIVClientStructs.FFXIV.Component.GUI.NodeFlags.Visible) == 0 || p->Color.A == 0)
                {
                    shown = false;
                    break;
                }
                scaleX *= p->ScaleX;
                scaleY *= p->ScaleY;
            }
            if(!shown)
                continue;

            float nx0 = node->ScreenX, ny0 = node->ScreenY;
            float nx1 = nx0 + node->Width * scaleX, ny1 = ny0 + node->Height * scaleY;
            x0 = MathF.Min(x0, nx0); y0 = MathF.Min(y0, ny0);
            x1 = MathF.Max(x1, nx1); y1 = MathF.Max(y1, ny1);
            any = true;
        }

        if(!any)
            return false;

        // Never bigger than the window's own box (glows and shadows can stick out past it).
        var root = addon->RootNode;
        if(root != null && root->Width > 0 && root->Height > 0)
        {
            float scale = addon->Scale > 0 ? addon->Scale : 1f;
            float rx0 = addon->X, ry0 = addon->Y;
            float rx1 = rx0 + root->Width * scale, ry1 = ry0 + root->Height * scale;
            x0 = MathF.Max(x0, rx0); y0 = MathF.Max(y0, ry0);
            x1 = MathF.Min(x1, rx1); y1 = MathF.Min(y1, ry1);
        }

        return x1 > x0 && y1 > y0;
    }


    /// <summary>
    /// The screen area around each of your GPose actors (a 3 m wide, 3 m tall box around
    /// them, so held weapons and big hair fit), so stray character bits elsewhere get painted.
    /// </summary>
    private void CollectMyActors(FlatBackgroundService flat)
    {
        _charRectCount = 0;
        var screen = ImGui.GetIO().DisplaySize;

        // Each actor's own size: the box around its whole skeleton (hair, tails, weapons and
        // all), so tall, tiny and long-haired characters all get a fitting area.
        // Also around your effects, and things small enough to have glass or light on them: what the game draws over the
        // color there is yours.
        foreach(var (bmin, bmax) in flat.MyActorBounds()
            .Concat(flat.EffectBoxes.Select(b => (b.Min, b.Max)))
            .Concat(flat.SolidBoxes.Where(b => b.Size.Length() < 12f).Select(b => (b.Min, b.Max))))
        {
            if(_charRectCount >= MaxCharRects)
                break;

            float x0 = float.MaxValue, y0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue;
            bool behind = false;
            for(int c = 0; c < 8; c++)
            {
                var corner = new Vector3((c & 1) == 0 ? bmin.X : bmax.X, (c & 2) == 0 ? bmin.Y : bmax.Y, (c & 4) == 0 ? bmin.Z : bmax.Z);
                if(!_gameGui.WorldToScreen(corner, out var p, out _))
                {
                    behind = true;
                    break;
                }
                x0 = MathF.Min(x0, p.X); y0 = MathF.Min(y0, p.Y);
                x1 = MathF.Max(x1, p.X); y1 = MathF.Max(y1, p.Y);
            }

            int o = _charRectCount * 4;
            if(behind)
            {
                // Partly behind the camera (very close): allow the whole screen.
                _charRects[o] = 0; _charRects[o + 1] = 0; _charRects[o + 2] = screen.X; _charRects[o + 3] = screen.Y;
            }
            else
            {
                // The box already has room for strands; just a few pixels of slack here.
                float padX = 6f, padY = 6f;
                _charRects[o] = x0 - padX; _charRects[o + 1] = y0 - padY;
                _charRects[o + 2] = x1 + padX; _charRects[o + 3] = y1 + padY;
            }
            _charRectCount++;
        }
    }

    private readonly Vector4[] _propMin = new Vector4[MaxProps], _propMax = new Vector4[MaxProps];
    private int _propCount;
    private readonly System.Collections.Generic.List<global::Brio.Resources.Extra.PieceBounds.Box> _propsOf = [];

    /// <summary>The boxes around the things you spawned. More than fit: the last ones share.</summary>
    private void CollectProps(FlatBackgroundService flat)
    {
        // Sharing them out is slow with hundreds of things, and they mostly stand still.
        var boxes = CollectionsMarshal.AsSpan(flat.SolidBoxes);
        if(MemoryExtensions.SequenceEqual<global::Brio.Resources.Extra.PieceBounds.Box>(CollectionsMarshal.AsSpan(_propsOf), boxes))
            return;
        _propsOf.Clear();
        _propsOf.AddRange(flat.SolidBoxes);
        _propCount = 0;
        foreach(var box in flat.SolidBoxes)
        {
            Vector4 min = new(box.Min, 0f), max = new(box.Max, 0f);
            if(_propCount < MaxProps)
            {
                (_propMin[_propCount], _propMax[_propCount]) = (min, max);
                _propCount++;
                continue;
            }
            int best = 0;
            float least = float.MaxValue;
            for(int i = 0; i < MaxProps; i++)
            {
                float grows = (Vector4.Max(_propMax[i], max) - Vector4.Min(_propMin[i], min)).LengthSquared() - (_propMax[i] - _propMin[i]).LengthSquared();
                if(grows < least)
                    (least, best) = (grows, i);
            }
            (_propMin[best], _propMax[best]) = (Vector4.Min(_propMin[best], min), Vector4.Max(_propMax[best], max));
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
                r._initFailed = true;
                r.Status = $"Stopped after an error: {ex.Message}";
            }
            Brio.Log.Error(ex, "[FlatBG] Built-in background pass failed; turning it off.");
        }
    }

    private void Render()
    {
        if(_context == null)
            return;

        // The depth texture the game used for this frame.
        var rtm = RenderTargetManager.Instance();
        if(rtm == null)
            return;

        var index = Math.Clamp(DepthSourceIndex, 0, DepthSources.Length - 1);
        var depthTexture = *(KernelTexture**)((byte*)rtm + DepthSources[index].Offset);
        if(depthTexture == null || depthTexture->D3D11ShaderResourceView == null)
        {
            Status = $"{DepthSources[index].Name}: not available this frame (try another depth source).";
            return;
        }

        var depthSrv = (ID3D11ShaderResourceView*)depthTexture->D3D11ShaderResourceView;
        var uvScale = new Vector2(
            depthTexture->AllocatedWidth > 0 ? (float)depthTexture->ActualWidth / depthTexture->AllocatedWidth : 1f,
            depthTexture->AllocatedHeight > 0 ? (float)depthTexture->ActualHeight / depthTexture->AllocatedHeight : 1f);

        if(!_hasLoggedDepth)
        {
            _hasLoggedDepth = true;
            Brio.Log.Info($"[FlatBG] Depth source {DepthSources[index].Name}: {depthTexture->ActualWidth}x{depthTexture->ActualHeight} (allocated {depthTexture->AllocatedWidth}x{depthTexture->AllocatedHeight}), format {depthTexture->TextureFormat}.");
        }

        // Where Dalamud is drawing (the game's final image).
        ID3D11RenderTargetView* rtv = null;
        ID3D11DepthStencilView* dsv = null;
        _context->OMGetRenderTargets(1, &rtv, &dsv);
        if(rtv == null)
        {
            if(dsv != null) dsv->Release();
            return;
        }

        ID3D11Resource* rtResource = null;
        rtv->GetResource(&rtResource);
        var rtTexture = (ID3D11Texture2D*)rtResource;
        D3D11_TEXTURE2D_DESC rtDesc;
        rtTexture->GetDesc(&rtDesc);

        try
        {
            // The see-through layer (hair strands, lace...).
            ID3D11ShaderResourceView* seeThroughSrv = null;
            var seeThroughScale = Vector2.One;
            if(KeepSeeThrough)
            {
                var seeThroughTexture = *(KernelTexture**)((byte*)rtm + SeeThroughOffset);
                if(seeThroughTexture != null && seeThroughTexture->D3D11ShaderResourceView != null)
                {
                    seeThroughSrv = (ID3D11ShaderResourceView*)seeThroughTexture->D3D11ShaderResourceView;
                    seeThroughScale = new Vector2(
                        seeThroughTexture->AllocatedWidth > 0 ? (float)seeThroughTexture->ActualWidth / seeThroughTexture->AllocatedWidth : 1f,
                        seeThroughTexture->AllocatedHeight > 0 ? (float)seeThroughTexture->ActualHeight / seeThroughTexture->AllocatedHeight : 1f);
                }
            }
            ID3D11ShaderResourceView* nullSrv = null;

            // Was the background painted inside the game's drawing this frame?
            var injectorNow = BackgroundInjector.Instance;
            bool injectedNow = injectorNow is not null && injectorNow.InjectedThisFrame;
            if(injectorNow is not null)
            {
                injectorNow.InjectedThisFrame = false;
                injectorNow.SawCharacterLayer = false;
            }
            InGamePaintingActive = injectedNow;

            int gpuSlot = BeginGpuTiming();

            // The background meter runs every 4th frame (every frame during a screenshot).
            bool measureDue = IsCapturing || (_measureTick & 3) == 0;
            _measureTick++;

            // A copy of the screen, so fine hair strands can be kept (see ReplaceBackground).
            // #7: while posing, only the box around your characters is ever read from it, so
            // only that part is copied (the whole screen when the meter or a screenshot needs it).
            // The glossy floor (not in a transparent shot: that has no floor to lie on).
            var floorValues = default(FloorParams);
            bool floor = !_captureOnly && DebugView == 0 && !(IsCapturing && !s_normalShot) && FloorValues(rtDesc.Height, out floorValues) && EnsureFloor(rtDesc.Width, rtDesc.Height, floorValues.Water.X > 0.5f);

            bool hasScene = false;
            if(EnsureSceneCopy(rtDesc))
            {
                _context->OMSetRenderTargets(0, null, null);
                if(injectedNow && !measureDue && !IsCapturing && !(floor && StencilKeepMask == 0) && _propCount == 0 && TryActorCopyBox(rtDesc, out var box))
                    _context->CopySubresourceRegion((ID3D11Resource*)_sceneCopy, 0, box.left, box.top, 0, rtResource, 0, &box);
                else
                    _context->CopyResource((ID3D11Resource*)_sceneCopy, rtResource);
                hasScene = true;
            }

            // The stencil part of the depth buffer (the game may mark characters there).
            var stencilSrv = GetStencilSrv(depthSrv);

            // The camera's projection, to turn depth into distance.
            var projection = Vector4.Zero;
            var sceneCameras = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CameraManager.Instance();
            if(sceneCameras != null && sceneCameras->CurrentCamera != null && sceneCameras->CurrentCamera->RenderCamera != null)
            {
                var p = sceneCameras->CurrentCamera->RenderCamera->ProjectionMatrix;
                projection = new Vector4(p.M33, p.M34, p.M43, p.M44);
            }

            // Window and actor boxes are in window pixels; the picture can be bigger than the
            // window (Custom Resolution, DSR...), so scale them to picture pixels.
            float uiToPxX = _uiDisplay.X > 0 ? rtDesc.Width / _uiDisplay.X : 1f;
            float uiToPxY = _uiDisplay.Y > 0 ? rtDesc.Height / _uiDisplay.Y : 1f;

            // Near-character tile map: only useful when characters are told apart by the stencil.
            bool tilesReady = !_captureOnly && stencilSrv != null && StencilKeepMask != 0 && EnsureTiles(rtDesc.Width, rtDesc.Height);
            // #3: a screenshot reads the game's picture, not this pass, so it's skipped then. A normal one still
            // needs it when there's something the game itself doesn't draw: a gradient, a texture or the floor.
            bool paintedShot = IsCapturing && s_normalShot && !_captureOnly && hasScene
                && (floor || _studioOn || !injectedNow || Gradient is { GradientEnabled: true } or { WallTexture: > 0, WallTextureStrength: > 0f });
            bool skipScreenPass = IsCapturing && !paintedShot;

            TakePicture();
            bool studio = false;

            // Constants
            D3D11_MAPPED_SUBRESOURCE mapped;
            if(_context->Map((ID3D11Resource*)_cb, 0, D3D11_MAP.D3D11_MAP_WRITE_DISCARD, 0, &mapped).SUCCEEDED)
            {
                var prm = new Params
                {
                    Color = new Vector4(PaintColor, 1f),
                    DepthUvScale = uvScale,
                    Epsilon = Epsilon,
                    Mode = (uint)Math.Clamp(DebugView, 0, 1),
                    BeyondDistance = projection == Vector4.Zero ? 0f : BeyondDistance,
                    Projection = projection,
                    DepthSize = new Vector2(depthTexture->AllocatedWidth, depthTexture->AllocatedHeight),
                    StencilKeepMask = StencilKeepMask,
                    HasStencil = stencilSrv != null ? 1u : 0u,
                    SeeThroughUvScale = seeThroughScale,
                    HasSeeThrough = seeThroughSrv != null ? 1u : 0u,
                    ScreenSize = new Vector2(rtDesc.Width, rtDesc.Height),
                    RectCount = (uint)_uiRectCount | (KeepGameWindows ? 0u : 0x10000u),
                    EdgeRadius = (uint)Math.Clamp(EdgeRadius, 0, 4),
                    SeeThroughMax = projection == Vector4.Zero ? 0f : SeeThroughMax,
                    BgShift = injectedNow && hasScene && MeasuredCount > 0
                        ? new Vector4(PaintColor - MeasuredBackground, 1f)
                        : new Vector4(0, 0, 0, injectedNow && hasScene ? 1f : 0f),
                    HasScene = hasScene ? 1u : 0u,
                    FringeRadius = (uint)Math.Clamp(FringeRadius, 0, 64),
                    CharRectCount = (uint)_charRectCount,
                    KeepCharacters = KeepCharacters ? 1u : 0u,
                    CapCount = (uint)_capCount,
                    CapScale = (uint)Math.Max(1, _capScale),
                    CapWeight = s_clip ? 1f / s_clipAverage : s_normalShot ? 1f / 16f : 1f / CapAverageFrames,
                    CapPhase = (uint)Math.Max(0, _capPhase - 1),
                    HasTiles = tilesReady ? 1u : 0u,
                    CapDone = (uint)Math.Max(1, _capDone),
                };
                if(_propCount > 0 && projection != Vector4.Zero && CameraRays(out var from, out var ray0, out var rayX, out var rayY))
                {
                    prm.PropCount = (uint)_propCount;
                    (prm.PropCam, prm.PropRay0, prm.PropRayX, prm.PropRayY) = (from, ray0, rayX, rayY);
                    for(int i = 0; i < _propCount; i++)
                    {
                        *(Vector4*)(prm.PropMin + (i * 4)) = _propMin[i];
                        *(Vector4*)(prm.PropMax + (i * 4)) = _propMax[i];
                    }
                }
                // Gradient backdrop (never during a transparent shot: that needs the plain colors).
                var g = Gradient;
                bool wallTexture = g is { WallTexture: > 0 } && g.WallTextureStrength > 0f;
                if(g is not null && (g.GradientEnabled || wallTexture || _studioOn) && !(IsCapturing && !s_normalShot))
                {
                    studio = _studioOn;
                    if(g.GradientEnabled)
                    {
                        float a = g.GradientAngle * MathF.PI / 180f;
                        prm.GradColor = new Vector4(g.GradientColor, 1f);
                        prm.GradLine = new Vector4(MathF.Sin(a), MathF.Cos(a), g.GradientMidpoint, Math.Max(0.01f, g.GradientSoftness));
                        prm.GradShape = new Vector4(g.GradientCenterX, g.GradientCenterY, Math.Max(0.01f, g.GradientSize), Math.Clamp(g.GradientCurve, 0.1f, 5f));
                    }
                    else
                    {
                        // Texture without a gradient: a "gradient" from the color to itself, so the
                        // textured color goes through the same careful path (hair edges included).
                        prm.GradColor = new Vector4(prm.Color.X, prm.Color.Y, prm.Color.Z, 1f);
                        prm.GradLine = new Vector4(0f, 1f, 0.5f, 1f);
                        prm.GradShape = new Vector4(0.5f, 0.45f, 0.75f, 1f);
                    }
                    float wtSize = Math.Clamp(g.WallTextureScale, 0.1f, 8f);
                    prm.GradType = new Vector4(
                        g.GradientEnabled && g.GradientRadial ? 1f : 0f,
                        wallTexture ? (WallReady(g, rtDesc) ? -g.WallTexture : g.WallTexture) : 0f,
                        Math.Clamp(g.WallTextureStrength, 0f, 1f),
                        wtSize + (16f * Math.Clamp(g.WallTextureSeed, 0, 999)));
                }
                for(int c = 0; c < MaxCapColors; c++)
                {
                    prm.CapBack[c * 4] = _capBack[c].X;
                    prm.CapBack[c * 4 + 1] = _capBack[c].Y;
                    prm.CapBack[c * 4 + 2] = _capBack[c].Z;
                    prm.CapBack[c * 4 + 3] = _capBack[c] == Vector3.Zero ? 0f : 1f;
                }
                for(int r = 0; r < _uiRectCount * 4; r++)
                    prm.Rects[r] = _uiRects[r] * ((r & 1) == 0 ? uiToPxX : uiToPxY);
                for(int r = 0; r < _charRectCount * 4; r++)
                    prm.CharRects[r] = _charRects[r] * ((r & 1) == 0 ? uiToPxX : uiToPxY);
                *(Params*)mapped.pData = prm;
                _context->Unmap((ID3D11Resource*)_cb, 0);
            }

            // Pipeline
            var viewport = new D3D11_VIEWPORT(0, 0, rtDesc.Width, rtDesc.Height);
            _context->RSSetViewports(1, &viewport);
            _context->RSSetState(_rasterizer);
            _context->IASetInputLayout(null);
            _context->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            _context->VSSetShader(_vs, null, 0);
            _context->PSSetShader(_ps, null, 0);
            var cb = _cb;
            _context->PSSetConstantBuffers(0, 1, &cb);
            var sampler = _sampler;
            _context->PSSetSamplers(0, 1, &sampler);
            _context->PSSetShaderResources(0, 1, &depthSrv);
            var sceneSrv = hasScene ? _sceneCopySrv : null;
            _context->PSSetShaderResources(1, 1, &sceneSrv);
            _context->PSSetShaderResources(2, 1, &stencilSrv);
            _context->PSSetShaderResources(3, 1, &seeThroughSrv);
            _context->OMSetBlendState(_blend, null, 0xffffffff);
            _context->OMSetDepthStencilState(null, 0);
            _context->OMSetRenderTargets(1, &rtv, null);

            // Build the near-character tile map (two tiny passes), then use it in the main pass.
            if(tilesReady)
            {
                _context->OMSetBlendState(null, null, 0xffffffff);

                // 4x4 blocks first (the only pass that reads every pixel's depth and stencil).
                var blockVp = new D3D11_VIEWPORT(0, 0, _blockW, _blockH);
                _context->RSSetViewports(1, &blockVp);
                var blockRtv = _blocks4.Rtv;
                _context->OMSetRenderTargets(1, &blockRtv, null);
                _context->PSSetShader(_psBlock4, null, 0);
                _context->Draw(3, 0);
                var blockSrv = _blocks4.Srv;

                var tileVp = new D3D11_VIEWPORT(0, 0, _tileW, _tileH);
                _context->RSSetViewports(1, &tileVp);
                var maskRtv = _tileMask.Rtv;
                _context->OMSetRenderTargets(1, &maskRtv, null);
                _context->PSSetShaderResources(11, 1, &blockSrv);
                _context->PSSetShader(_psTile, null, 0);
                _context->Draw(3, 0);

                var nearRtv = _nearTiles.Rtv;
                _context->OMSetRenderTargets(1, &nearRtv, null);
                var maskSrv = _tileMask.Srv;
                _context->PSSetShaderResources(10, 1, &maskSrv);
                _context->PSSetShader(_psDilate, null, 0);
                _context->Draw(3, 0);
                _context->PSSetShaderResources(10, 1, &nullSrv);

                var nearSrv = _nearTiles.Srv;
                _context->OMSetRenderTargets(1, &rtv, null);
                _context->PSSetShaderResources(9, 1, &nearSrv);
                _context->RSSetViewports(1, &viewport);
                _context->OMSetBlendState(_blend, null, 0xffffffff);
                _context->PSSetShader(_ps, null, 0);
            }

            // (A normal screenshot with the BillyDrop off only needs the capture steps. During any
            // screenshot the on-screen pass is skipped too: the shot is taken from the game's own
            // picture before this pass, so it's pure extra work then, at up to 8K.)
            if(!_captureOnly && !skipScreenPass)
            {
                _blurDue = false;
                if(studio)
                    BlurReady(rtDesc);
                bool shade = studio && EnsureShade(rtDesc.Width, rtDesc.Height), shadeReady = shade && ShadeIsReady(rtDesc.Width, rtDesc.Height);
                BindStudio(studio);
                if(shade)
                    DrawShade(shadeReady, rtv, viewport);
                var ahead = stackalloc ID3D11ShaderResourceView*[2] { _wallPic.Srv, _blurPic.Srv };
                _context->PSSetShaderResources(16, 2, ahead);
                _context->Draw(3, 0);
                _context->PSSetShaderResources(4, 1, &nullSrv);
                _context->PSSetShaderResources(16, 1, &nullSrv); // (the picture stays: the water mirrors it. UnbindStudio takes it off)
                DrawWall(rtv, viewport); // (for the next frames)
                DrawBlur(rtv, viewport);
            }
            if(floor && hasScene && !skipScreenPass)
                DrawFloor(floorValues, rtv, viewport);
            UnbindStudio(); // (the floor mirrors the studio too)

            // Measure the background the game drew (reads the screen copy, not what we painted).
            // (Every 4th frame is plenty: the background color barely changes. Every frame
            // during a screenshot, where each color's background is measured.)
            if(hasScene && _psMeasure != null && _measureRtv != null && _psMeasureCell != null && measureDue)
            {
                var measureRtv = _measureRtv;
                _context->OMSetBlendState(null, null, 0xffffffff);
                // While a transparent shot is getting ready, every other reading measures your
                // character's edge color instead of the background.
                bool edgeNow = _psEdgeCell != null && CaptureRequested && _capPhase == 0 && !s_normalShot && (_measureFrame & 1) == 1;
                if(_psMeasureCell != null)
                {
                    // 576 spots in parallel, then a tiny pass adds them up.
                    var cellsVp = new D3D11_VIEWPORT(0, 0, 24, 24);
                    _context->RSSetViewports(1, &cellsVp);
                    var cellsRtv = _measureCells.Rtv;
                    _context->OMSetRenderTargets(1, &cellsRtv, null);
                    _context->PSSetShader(edgeNow ? _psEdgeCell : _psMeasureCell, null, 0);
                    _context->Draw(3, 0);
                }
                var one = new D3D11_VIEWPORT(0, 0, 1, 1);
                _context->RSSetViewports(1, &one);
                _context->OMSetRenderTargets(1, &measureRtv, null);
                var cellsSrv = _measureCells.Srv;
                _context->PSSetShaderResources(12, 1, &cellsSrv);
                _context->PSSetShader(_psMeasure, null, 0);
                _context->Draw(3, 0);
                _context->PSSetShaderResources(12, 1, &nullSrv);
                _context->OMSetRenderTargets(1, &rtv, null);

                // Copy into one staging texture, read the other (from a frame ago) without waiting.
                var write = (_measureFrame & 1) == 0 ? _measureStaging0 : _measureStaging1;
                var read = (_measureFrame & 1) == 0 ? _measureStaging1 : _measureStaging0;
                _context->CopyResource((ID3D11Resource*)write, (ID3D11Resource*)_measureTex);
                bool readIsEdge = _stagingIsEdge[(_measureFrame + 1) & 1];
                _stagingIsEdge[_measureFrame & 1] = edgeNow;
                if(_measureFrame > 0)
                {
                    D3D11_MAPPED_SUBRESOURCE m;
                    if(_context->Map((ID3D11Resource*)read, 0, D3D11_MAP.D3D11_MAP_READ, 0x100000 /* don't wait */, &m).SUCCEEDED)
                    {
                        var v = *(Vector4*)m.pData;
                        _context->Unmap((ID3D11Resource*)read, 0);
                        if(readIsEdge)
                        {
                            if(v.W >= 16)
                            {
                                s_edgeColor = new Vector3(v.X, v.Y, v.Z);
                                s_edgeCount = v.W;
                            }
                        }
                        else if(v.W >= 8 && !OnlyPassing(new Vector3(v.X, v.Y, v.Z)))
                        {
                            MeasuredBackground = new Vector3(v.X, v.Y, v.Z);
                            MeasuredCount = v.W;
                            MeasuredVersion++;
                        }
                    }
                }
                _measureFrame++;
            }

            // The shot takes the finished picture (the meter above needed the game's own one).
            if(paintedShot)
            {
                _context->OMSetRenderTargets(0, null, null);
                _context->CopyResource((ID3D11Resource*)_sceneCopy, rtResource);
                _context->OMSetRenderTargets(1, &rtv, null);
            }

            if(hasScene)
            {
                s_lastBackW = (int)rtDesc.Width;
                s_lastBackH = (int)rtDesc.Height;
            }
            if(s_abortRequested)
            {
                // A capture was stopped from outside (left GPose, watchdog...): drop its state here.
                s_abortRequested = false;
                _capPhase = 0;
                ReleaseCaptureTextures();
            }
            else if(!hasScene && IsCapturing && _capPhase > 0 && _capPhase <= _capCount)
            {
                // No copy of the screen this frame (out of video memory): finish with the colors
                // already taken if there are enough, otherwise the shot can't be finished.
                if(!TrySalvage("the game ran out of video memory part-way."))
                {
                    _capPhase = 0;
                    CaptureRequested = false;
                    CaptureOverrideLinear = null;
                    ReleaseCaptureTextures();
                    FinishCapture("Couldn't take the transparent screenshot: not enough video memory at this size.", false, vramProblem: true);
                }
            }
            else if(hasScene || _capReading || (IsCapturing && _capPhase > _capCount))
            {
                try
                {
                    StepCapture(rtDesc, injectedNow);
                }
                catch(Exception ex)
                {
                    Brio.Log.Error(ex, "[BillyBrio] Screenshot step failed.");
                    if(s_clip)
                        Clips.ClipRecorder.Instance?.Stop($"{ex.Message}.");
                    else if(!TrySalvage("a step failed (" + ex.Message + ")."))
                    {
                        _capPhase = 0;
                        CaptureRequested = false;
                        CaptureOverrideLinear = null;
                        ReleaseCaptureTextures();
                        FinishCapture($"Couldn't take the screenshot: {ex.Message}", false);
                    }
                }
            }

            // Unbind what we bound; Dalamud's reset callback restores the rest.
            _context->PSSetShaderResources(0, 1, &nullSrv);
            _context->PSSetShaderResources(1, 1, &nullSrv);
            _context->PSSetShaderResources(2, 1, &nullSrv);
            _context->PSSetShaderResources(3, 1, &nullSrv);
            _context->PSSetShaderResources(9, 1, &nullSrv);
            _context->PSSetShaderResources(11, 1, &nullSrv);
            EndGpuTiming(gpuSlot);
            _context->OMSetRenderTargets(1, &rtv, dsv);

            Status = "Running.";
        }
        finally
        {
            rtResource->Release();
            rtv->Release();
            if(dsv != null) dsv->Release();
        }
    }

    // ---------- Transparent screenshot ----------

    private void StepCapture(D3D11_TEXTURE2D_DESC rtDesc, bool injectedNow)
    {
        if(IsCapturing)
            s_lastStep.Restart();
        if(s_clip)
        {
            try
            {
                StepClip(rtDesc);
            }
            catch(Exception ex)
            {
                // Only the clip stops. Without this, screenshots and BillyDrop would be off until a restart too.
                Brio.Log.Error(ex, "[Clip] Taking a picture failed.");
                AbortCapture("something went wrong while taking the pictures.");
            }
            return;
        }

        // A new screenshot while an old one was left half-way (stopped while BillyDrop was off):
        // start clean.
        if(s_newCapture && (_capPhase != 0 || _capReading))
        {
            _capPhase = 0;
            CaptureOverrideLinear = null;
            ReleaseCaptureTextures();
        }
        if(_capReading)
        {
            SaveCapture(); // (as soon as it's here)
            return;
        }
        if(_capPhase == 0)
        {
            if(!CaptureRequested)
                return;

            if(s_newCapture)
            {
                s_newCapture = false;
                RememberLook(rtDesc);
                _fpFrame = 0; _fpLast = null; _fpStable = 0; _fpWaited = 0;
            }

            // 1) Waiting for Custom Resolution to switch the game to the chosen size.
            if(s_expectW > 0)
            {
                bool sized = rtDesc.Width == s_expectW && rtDesc.Height == s_expectH;
                if(!sized)
                {
                    s_resizeWait++;
                    if(s_stageTimer.Elapsed.TotalSeconds < 25)
                    {
                        CaptureStatus = $"Switching to {s_expectW}x{s_expectH}...";
                        CaptureStage = $"Switching to {s_expectW}x{s_expectH}";
                        CaptureProgress = 0.02f;
                        return;
                    }
                    Brio.Log.Warning($"[BillyBrio] Custom Resolution didn't switch to {s_expectW}x{s_expectH}; taking the shot at {rtDesc.Width}x{rtDesc.Height}.");
                    s_expectW = s_expectH = 0;
                    s_forceScale = 0;
                }
            }

            // 2) The background painting may need a few frames to start (if it was just switched on).
            if((!injectedNow && !s_normalShot) || _psMatte == null || _psAccum == null || _psPhase == null || _psFingerprint == null || _psOpaque == null || _blendAdd == null)
            {
                if(++s_captureWait < 240 || s_stageTimer.Elapsed.TotalSeconds < 10)
                    return;
                CaptureRequested = false;
                FinishCapture("Couldn't take the transparent screenshot: the background painting didn't start (are you in GPose?).", false);
                return;
            }

            // 3) Wait until the picture stops changing: ReShade reloading its effects after a
            //    size change, its loading circle, the freeze settling... (up to about a minute).
            if(!EnsureFingerprint())
            {
                CaptureRequested = false;
                FinishCapture("Couldn't take the transparent screenshot (out of video memory?).", false, vramProblem: true);
                return;
            }
            bool stable = StepFingerprint();
            if(_fpWaited == 0)
                s_phaseTimer.Restart();
            _fpWaited++;
            if(stable && !EffectsAreBack())
            {
                stable = false;
                if(s_phaseTimer.Elapsed.TotalSeconds < 45)
                {
                    CaptureStatus = "Waiting for ReShade to load its effects again...";
                    CaptureStage = "Waiting for ReShade to load its effects again";
                    CaptureProgress = 0.06f;
                    return;
                }
                Brio.Log.Info("[BillyBrio] Screenshot: ReShade still looked different after 45 seconds; taking it anyway.");
            }
            if(!stable && s_phaseTimer.Elapsed.TotalSeconds < 45)
            {
                CaptureStatus = "Waiting for ReShade and the game to settle...";
                CaptureStage = "Waiting for ReShade and the game to settle";
                CaptureProgress = 0.05f;
                return;
            }

            CaptureRequested = false;
            if(!EnsureCaptureTextures(rtDesc))
            {
                FinishCapture("Couldn't take the transparent screenshot: not enough video memory at this size. Try a smaller PNG size or turn off double size.", false, vramProblem: true);
                return;
            }

            _capSrcW = rtDesc.Width;
            _capSrcH = rtDesc.Height;
            float* zero = stackalloc float[4];
            zero[0] = 0; zero[1] = 0; zero[2] = 0; zero[3] = 0;
            if(!s_normalShot)
            {
                _context->ClearRenderTargetView(_capSumA.Rtv, zero);
                _context->ClearRenderTargetView(_capSumB.Rtv, zero);
                _context->ClearRenderTargetView(_capBrightPic.Rtv, zero);
            }

            _capPhase = 1;
            _colorIsOn = false;
            _shotHold = false;
            _shotWatched = _fpWasStill; // (with moving film grain there's no telling)
            _capFrames = 0;
            _capRestarts = 0;
            _capStrip = 0;
            _capDone = 0;
            _ghostRedos = 0;
            _bakColors = -1;
            Array.Clear(_colorRedos);
            _probeRequest = _probePendingColors = _probeLastColors = _probeDeltaColors = -1;
            _probeLast = _probePrev = null;
            s_partialNote = null;
            s_earlyColors = 0;
            Array.Clear(_capBack);
            if(!s_normalShot)
            {
                PickCaptureColors(_capCount);
                CaptureOverrideLinear = _captureColors[0];
            }
            CaptureStatus = "Taking it... hold still!";
            return;
        }

        // The game changed size in the middle (e.g. Custom Resolution turned itself off
        // because the game got too slow): the shots wouldn't line up, so stop.
        if(rtDesc.Width != _capSrcW || rtDesc.Height != _capSrcH)
        {
            _capPhase = 0;
            CaptureOverrideLinear = null;
            ReleaseCaptureTextures();
            FinishCapture("The transparent screenshot stopped: the game changed size in the middle (Custom Resolution may have switched itself off because the game got too slow). Try a smaller PNG size, or turn off double size.", false, vramProblem: true);
            return;
        }

        // Normal screenshot: average a bunch of frames (smooth, no shimmer), shrink if
        // double size, done. No color changes at all.
        if(s_normalShot)
        {
            const int normalFrames = 16;
            // The camera moved, or something popped in: that would be a double picture. Wait until it's still again and start over.
            // (What's read back is a frame or two old, so also once after the last frame.)
            if(_shotWatched && _capFrames <= normalFrames)
            {
                _fpLastDiff = 0f;
                StepFingerprint();
                if(_capFrames > 0 && _fpLastDiff > JumpDiff && _fpLastDiff < float.MaxValue && _capRestarts < 3)
                {
                    _capRestarts++;
                    _capFrames = 0;
                    _shotHold = true;
                    s_phaseTimer.Restart();
                    Brio.Log.Info($"[BillyBrio] Screenshot: the picture changed while it was taken ({_fpLastDiff:0.000}); starting over.");
                }
                if(_shotHold)
                {
                    if(_fpStable < SettleReadings && s_phaseTimer.Elapsed.TotalSeconds < 5)
                    {
                        CaptureStage = "Something moved: waiting until it's still";
                        return;
                    }
                    _shotHold = false;
                }
            }
            if(_capFrames == 0)
            {
                float* clear0 = stackalloc float[4];
                clear0[0] = 0; clear0[1] = 0; clear0[2] = 0; clear0[3] = 0;
                _context->ClearRenderTargetView(_capAvg.Rtv, clear0);
            }
            // With BillyDrop on, particles go onto the finished average (they aren't in the game's picture).
            if(_capFrames == normalFrames)
                ParticleRenderer.Instance?.ApplyToScreenshot(_capAvg.Rtv);
            if(_capFrames < normalFrames)
                DrawCapturePass(_psAccum, _capAvg.Rtv, null, null, 0, 1, matte: false, sceneInput: true);
            else
                DrawCapturePass(_psOpaque, _capOutRtv, null, null, _capFrames - normalFrames, _capStrips, matte: true, avgInput: true);
            _capFrames++;
            CaptureStatus = $"Taking it... {Math.Min(99, _capFrames * 100 / (normalFrames + _capStrips))}% (hold still!)";
            CaptureProgress = 0.08f + 0.9f * _capFrames / (normalFrames + _capStrips);
            CaptureStage = "Taking it";
            if(_capFrames < normalFrames + _capStrips)
                return;
            _capPhase = 0;
            FetchCapture();
            return;
        }

        int perPhase = CapSettleFrames + CapAverageFrames + _capStrips;
        int total = _capCount * perPhase + _capStrips;

        // All colors done: the final step, a slice per frame, then save.
        if(_capPhase > _capCount)
        {
            DrawCapturePass(_psMatte, _capOutRtv, null, null, _capStrip, _capStrips, matte: true);
            _capStrip++;
            CaptureStatus = $"Taking it... {Math.Min(99, (_capCount * perPhase + _capStrip) * 100 / total)}% (hold still!)";
            CaptureProgress = 0.08f + 0.9f * (_capCount * perPhase + _capStrip) / total;
            CaptureStage = "Finishing up";
            if(_capStrip < _capStrips)
                return;
            _capCleaned = DrawCleanup();
            _capPhase = 0;
            FetchCapture();
            return;
        }

        StepProbe();

        int k = _capPhase - 1;

        // What the game shows as the background behind this color (used where the
        // screenshot can't see any background nearby, e.g. in the middle of your body).
        if(_capFrames >= 4 && _capFrames < CapSettleFrames && MeasuredCount > 0)
            _capBack[k] = MeasuredBackground;

        // After a color change the game (and ReShade effects that blend frames over time)
        // need a moment: wait until the picture stops changing before using it.
        if(_capFrames == 0)
        {
            _fpFrame = 0; _fpLast = null; _fpStable = 0;
            if(!_colorIsOn) // (usually it was switched on while the last one was being added: that time counts)
                s_phaseTimer.Restart();
            _colorIsOn = false;
        }
        if(_capFrames < CapSettleFrames)
        {
            StepFingerprint();
            // Settled = several fresh readings in a row with nothing changing, and a moment
            // has passed. Readings only count when the GPU has actually delivered them, so a
            // struggling GPU waits longer instead of going ahead on old pictures.
            bool settled = _fpStable >= SettleReadings && s_phaseTimer.Elapsed.TotalSeconds >= MinSettleSeconds;
            if(_capFrames == CapSettleFrames - 1 && !settled && s_phaseTimer.Elapsed.TotalSeconds < MaxSettleSeconds)
            {
                CaptureStage = $"Taking it: color {k + 1} of {_capCount} (settling)";
                return; // hold here until it's still
            }
        }

        if(_capFrames == CapSettleFrames)
        {
            float* clear = stackalloc float[4];
            clear[0] = 0; clear[1] = 0; clear[2] = 0; clear[3] = 0;
            _context->ClearRenderTargetView(_capAvg.Rtv, clear);
        }

        if(_capFrames >= CapSettleFrames && _capFrames < CapSettleFrames + CapAverageFrames)
        {
            // Keep watching: if the picture jumps while averaging (an effect still catching
            // up), throw this color's average away and settle again (up to twice).
            if(_capFrames > CapSettleFrames)
            {
                _fpLastDiff = 0f;
                StepFingerprint();
                if(_fpLastDiff > JumpDiff && _fpLastDiff < float.MaxValue && _capRestarts < 2)
                {
                    _capRestarts++;
                    Brio.Log.Info($"[BillyBrio] Screenshot: the picture was still changing on color {k + 1} ({_fpLastDiff:0.000}); settling again.");
                    _capFrames = 0;
                    return;
                }
            }

            // Add this frame into the average for this color.
            DrawCapturePass(_psAccum, _capAvg.Rtv, null, null, 0, 1, matte: false, sceneInput: true);
        }
        else if(_capFrames >= CapSettleFrames + CapAverageFrames)
        {
            // Before adding this color: look at what the last color did (the probe).
            if(_capFrames == CapSettleFrames + CapAverageFrames)
            {
                // Wait (briefly) for the last color's probe, so the decisions below are made.
                bool probeWanted = _probePic.Tex != null && k >= 2 && _probeDeltaColors != k
                    && (_probeRequest == k || _probePendingColors == k);
                if(probeWanted)
                {
                    if(!_gateTimer.IsRunning)
                        _gateTimer.Restart();
                    if(_gateTimer.Elapsed.TotalSeconds < 3)
                    {
                        CaptureStage = $"Taking it: color {k + 1} of {_capCount} (checking)";
                        return;
                    }
                }
                _gateTimer.Reset();

                if(_probeDeltaColors == k && _probeEdges >= 40)
                {
                    // #5 Ghost guard: the last color made a lot of edges jump (it caught a frame
                    // that wasn't settled): undo it and take that color again (once per color).
                    if(_ghostGuard && k >= 3 && _bakColors == k - 1 && _probeBig > _probeEdges * 0.04f
                        && _colorRedos[k - 1] == 0 && _ghostRedos < 3)
                    {
                        _context->CopyResource((ID3D11Resource*)_capSumA.Tex, (ID3D11Resource*)_bakA.Tex);
                        _context->CopyResource((ID3D11Resource*)_capSumB.Tex, (ID3D11Resource*)_bakB.Tex);
                        _context->CopyResource((ID3D11Resource*)_capBrightPic.Tex, (ID3D11Resource*)_bakBright.Tex);
                        Brio.Log.Info($"[BillyBrio] Screenshot: color {k} made {_probeBig} of {_probeEdges} edge spots jump (a ghost); taking it again.");
                        _colorRedos[k - 1]++;
                        _ghostRedos++;
                        _capDone = k - 1;
                        _probeLast = _probePrev;
                        _probePrev = null;
                        _probeLastColors = k - 1;
                        _probeDeltaColors = -1;
                        _capPhase = k;           // back to that color (phases count from 1)
                        _capFrames = 0;
                        _capRestarts = 0;
                        _colorIsOn = false;
                        CaptureOverrideLinear = _captureColors[k - 1];
                        return;
                    }

                    // #4 Stop early: the last color hardly changed anything, so more won't either.
                    if(!AllColors && k >= 8 && _probeBig == 0 && _probeSmall <= _probeEdges * 0.01f)
                    {
                        Brio.Log.Info($"[BillyBrio] Screenshot: clean after {k} colors ({_probeSmall} of {_probeEdges} edge spots still moving); finishing.");
                        s_earlyColors = k;
                        _capPhase = _capCount + 1;
                        _capStrip = 0;
                        CaptureOverrideLinear = null;
                        return;
                    }
                }

                // Keep a copy of the sums from before this color (to undo it if it's a ghost).
                if(_ghostGuard)
                {
                    _context->CopyResource((ID3D11Resource*)_bakA.Tex, (ID3D11Resource*)_capSumA.Tex);
                    _context->CopyResource((ID3D11Resource*)_bakB.Tex, (ID3D11Resource*)_capSumB.Tex);
                    _context->CopyResource((ID3D11Resource*)_bakBright.Tex, (ID3D11Resource*)_capBrightPic.Tex);
                    _bakColors = k;
                }
            }

            // Add this color into the running averages, a slice per frame. The background
            // is back to your color meanwhile (so the screen doesn't stay on a test color).
            if(_capFrames == CapSettleFrames + CapAverageFrames)
            {
                CaptureOverrideLinear = _capPhase < _capCount ? _captureColors[_capPhase] : null;
                s_phaseTimer.Restart();
                _colorIsOn = true;
            }
            int strip = _capFrames - (CapSettleFrames + CapAverageFrames);
            DrawCapturePass(_psPhase, _capSumA.Rtv, _capSumB.Rtv, _capBrightPic.Rtv, strip, _capStrips, matte: false, avgInput: true);
        }

        int done = k * perPhase + _capFrames;
        CaptureStatus = $"Taking it... {Math.Min(99, done * 100 / Math.Max(1, total))}% (hold still!)";
        CaptureProgress = 0.08f + 0.9f * done / Math.Max(1, total);
        CaptureStage = $"Taking it: color {k + 1} of {_capCount}";

        if(++_capFrames < perPhase)
            return;

        // Next color (it was already switched on above), or the final step.
        _capDone = k + 1;
        if(_capDone < _capCount)
            _probeRequest = _capDone;
        _capPhase++;
        _capFrames = 0;
        _capRestarts = 0;
        _capStrip = 0;
        if(_capPhase > _capCount)
            CaptureOverrideLinear = null;
    }

    /// <summary>
    /// Draws one capture step into the given target(s), optionally only one horizontal slice
    /// of it (so the heavy steps are spread over several frames).
    /// </summary>
    private void DrawCapturePass(ID3D11PixelShader* ps, ID3D11RenderTargetView* rt0, ID3D11RenderTargetView* rt1, ID3D11RenderTargetView* rt2,
        int strip, int strips, bool matte, bool sceneInput = false, bool avgInput = false)
    {
        ID3D11RenderTargetView* oldRtv = null; ID3D11DepthStencilView* oldDsv = null;
        _context->OMGetRenderTargets(1, &oldRtv, &oldDsv);

        float sliceH = (float)_capH / strips;
        var vp = new D3D11_VIEWPORT(0, 0, _capW, _capH);
        _context->RSSetViewports(1, &vp);
        // Only this slice: a scissor-free trick, the fullscreen triangle is drawn into a
        // viewport covering just the slice's rows (pixel positions stay screen positions).
        vp = new D3D11_VIEWPORT(0, sliceH * strip, _capW, sliceH);
        _context->RSSetViewports(1, &vp);

        _context->OMSetBlendState(matte ? null : _blendAdd, null, 0xffffffff);
        var rts = stackalloc ID3D11RenderTargetView*[3];
        rts[0] = rt0; rts[1] = rt1; rts[2] = rt2;
        uint count = rt2 != null ? 3u : rt1 != null ? 2u : 1u;
        _context->OMSetRenderTargets(count, rts, null);

        if(sceneInput)
        {
            var sceneSrv = _sceneCopySrv;
            _context->PSSetShaderResources(1, 1, &sceneSrv);
        }
        if(avgInput)
        {
            var avg = _capAvg.Srv;
            _context->PSSetShaderResources(5, 1, &avg);
        }
        if(matte)
        {
            var a = _capSumA.Srv; var b = _capSumB.Srv; var c = _capBrightPic.Srv;
            _context->PSSetShaderResources(6, 1, &a);
            _context->PSSetShaderResources(7, 1, &b);
            _context->PSSetShaderResources(8, 1, &c);
        }

        _context->PSSetShader(ps, null, 0);
        _context->Draw(3, 0);

        ID3D11ShaderResourceView* none = null;
        if(avgInput) _context->PSSetShaderResources(5, 1, &none);
        if(matte)
        {
            _context->PSSetShaderResources(6, 1, &none);
            _context->PSSetShaderResources(7, 1, &none);
            _context->PSSetShaderResources(8, 1, &none);
        }
        _context->OMSetRenderTargets(1, &oldRtv, oldDsv);
        if(oldRtv != null) oldRtv->Release();
        if(oldDsv != null) oldDsv->Release();
    }

    private bool _capReading;
    private ParticleRenderer.LayersComing? _layersComing;
    private readonly System.Diagnostics.Stopwatch _readTimer = new();

    // The graphics card sends it over by itself. Asking for it right away would stop the game until everything it still has to do is done.
    private void FetchCapture()
    {
        // Everything is in the finished picture now: make room.
        ReleasePic(ref _capSumA); ReleasePic(ref _capSumB); ReleasePic(ref _capBrightPic);
        ReleasePic(ref _bakA); ReleasePic(ref _bakB); ReleasePic(ref _bakBright);
        ReleasePic(ref _capAvg);
        _ghostGuard = false;
        // The particles as their own transparent pictures, the same size as the shot. Sent over together with it.
        _layersComing = ParticleRenderer.Instance?.StartLayers((int)_capW, (int)_capH, uncut: !s_normalShot);
        _context->CopyResource((ID3D11Resource*)_capStaging, _capCleaned ? (ID3D11Resource*)_capClean.Tex : (ID3D11Resource*)_capOut);
        _capReading = true;
        _readTimer.Restart();
    }

    private void SaveCapture()
    {
        try
        {
            D3D11_MAPPED_SUBRESOURCE m;
            bool wait = _readTimer.Elapsed.TotalSeconds > 3; // that's long enough: then the game waits for it after all
            var asked = _context->Map((ID3D11Resource*)_capStaging, 0, D3D11_MAP.D3D11_MAP_READ, wait ? 0u : 0x100000u /* don't wait */, &m);
            if(asked.FAILED && !wait)
                return; // the next frame, then
            _capReading = false;
            if(asked.FAILED)
            {
                ReleaseCaptureTextures();
                FinishCapture("Couldn't read the screenshot back.", false);
                return;
            }

            int w = (int)_capW, h = (int)_capH;
            var pixels = new byte[w * h * 4];
            for(int y = 0; y < h; y++)
                Marshal.Copy((nint)((byte*)m.pData + y * m.RowPitch), pixels, y * w * 4, w * 4);
            _context->Unmap((ID3D11Resource*)_capStaging, 0);

            // A character that came out pure black means the game couldn't draw it properly at
            // this size (usually out of video memory): say so instead of saving a silhouette.
            if(!s_normalShot)
            {
                long solid = 0, black = 0;
                for(int n = 0; n < pixels.Length; n += 4 * 7)
                {
                    if(pixels[n + 3] < 230) continue;
                    solid++;
                    if(pixels[n] < 6 && pixels[n + 1] < 6 && pixels[n + 2] < 6) black++;
                }
                if(solid > 2000 && black > solid * 0.9)
                {
                    ReleaseCaptureTextures();
                    FinishCapture("The screenshot came out as a black silhouette: the game couldn't draw your character at this size (usually not enough video memory). Try a smaller size or turn off double size.", false, vramProblem: true);
                    return;
                }
            }

            // Done: put Custom Resolution and the HUD back right away and free the big pictures.
            CustomResolutionLink.Restore();
            global::Brio.Game.GPose.GameWindowHider.CaptureHideAll = false;
            var layers = _layersComing is { } coming ? ParticleRenderer.ReadLayers(_context, coming) : [];
            ReleaseCaptureTextures();
            int fullW = w, fullH = h;

            var folder = TransparentPngFolder;
            var path = System.IO.Path.Combine(folder, $"BillyBrio_{NameForFiles()}{(s_normalShot ? "Screenshot" : "Transparent")}_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.png");
            // The camera filter is drawn after the shot is taken: put it on normal screenshots here.
            CameraFilter.Values? filter = s_normalShot && CameraFilter.IsActive ? CameraFilter.Snapshot(w, h) : null;
            // Post frame: cut the shot to the frame you posed in.
            bool framed = AethergramFrame.TryGetCrop(s_normalShot, out var frameMin, out var frameMax, out float frameTurn);
            // Everything that's in the picture is here now: nobody has to hold still until the file is written.
            Brio.Framework.RunOnFrameworkThread(() =>
            {
                BillyDropAsItWas();
                UnfreezeAfterCapture();
                global::Brio.Game.Core.PosingQualityService.Instance?.FullQualityForScreenshot(false);
            });
            CaptureStatus = "Saving...";
            s_saving = true;
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    System.IO.Directory.CreateDirectory(folder);
                    if(filter is { } f)
                        CameraFilter.GradeImage(pixels, w, h, f);
                    if(framed && frameTurn != 0)
                    {
                        // Portrait Mode: the game drew it sideways. Turn it upright first.
                        pixels = TurnUpright(pixels, w, h, frameTurn, out int tw, out int th);
                        w = tw;
                        h = th;
                    }
                    if(framed && CropToFrame(pixels, w, h, frameMin, frameMax, out var framedPixels, out int fw, out int fh))
                    {
                        Brio.Log.Info($"[FlatBG] Cropped to the post frame: {w}x{h} -> {fw}x{fh}.");
                        pixels = framedPixels;
                        w = fw;
                        h = fh;
                    }
                    bool crop = layers.Count == 0 && !framed && !s_normalShot && // layers have to line up: no trimming
                        (global::Brio.Config.ConfigurationService.Instance?.Configuration.Interface.TransparentAutoCrop ?? false);
                    if(crop && TryAutoCrop(pixels, w, h, out var cropped, out int cw, out int ch))
                    {
                        Brio.Log.Info($"[FlatBG] Trimmed the empty space: {w}x{h} -> {cw}x{ch}.");
                        PngWriter.Write(path, cw, ch, cropped);
                    }
                    else
                    {
                        PngWriter.Write(path, w, h, pixels);
                    }
                    int saved = 0;
                    foreach(var layer in layers)
                    {
                        // Turned and cut exactly like the shot.
                        if(ParticleRenderer.ToPicture(layer) is not { } picture)
                            continue;
                        int lw = fullW, lh = fullH;
                        if(framed && frameTurn != 0)
                        {
                            picture = TurnUpright(picture, lw, lh, frameTurn, out int tw, out int th);
                            lw = tw;
                            lh = th;
                        }
                        if(framed && CropToFrame(picture, lw, lh, frameMin, frameMax, out var cutPicture, out int cw2, out int ch2))
                        {
                            picture = cutPicture;
                            lw = cw2;
                            lh = ch2;
                        }
                        PngWriter.Write(System.IO.Path.Combine(folder, $"{System.IO.Path.GetFileNameWithoutExtension(path)}_{layer.Name}.png"), lw, lh, picture);
                        saved++;
                    }
                    if(saved > 0)
                        s_partialNote = (s_partialNote is null ? "" : s_partialNote + "; ") + $"plus {saved} PixieDot layer{(saved == 1 ? "" : "s")} next to it";
                    s_lastSavedPath = path;
                    Brio.Log.Info($"[FlatBG] {(s_normalShot ? "Screenshot" : "Transparent screenshot")} saved: {path}");
                    var note = s_partialNote is not null ? $"\n({s_partialNote}.)" : string.Empty;
                    FinishCapture($"{(s_normalShot ? "Screenshot" : "Transparent screenshot")} saved to {path}{note}", true);
                }
                catch(Exception ex)
                {
                    FinishCapture($"Couldn't save the screenshot: {ex.Message}", false);
                }
            });
        }
        catch(Exception ex)
        {
            Brio.Log.Error(ex, "[FlatBG] Transparent screenshot failed.");
            ReleaseCaptureTextures();
            FinishCapture($"Couldn't take the transparent screenshot: {ex.Message}", false);
        }
    }

    /// <summary>Turns a sideways (Portrait Mode) shot upright: the same turn as the Vertical Previewer shader.</summary>
    internal static byte[] TurnUpright(byte[] src, int width, int height, float angle, out int outWidth, out int outHeight)
    {
        float c = MathF.Round(MathF.Cos(angle));
        float sn = MathF.Round(MathF.Sin(angle));
        bool swap = MathF.Abs(sn) > 0.5f;
        outWidth = swap ? height : width;
        outHeight = swap ? width : height;
        int ow = outWidth, oh = outHeight;
        var dst = new byte[ow * oh * 4];
        float halfW = width / 2f, halfH = height / 2f, halfOutW = ow / 2f, halfOutH = oh / 2f;
        System.Threading.Tasks.Parallel.For(0, oh, oy =>
        {
            var from = MemoryMarshal.Cast<byte, uint>(src.AsSpan());
            var row = MemoryMarshal.Cast<byte, uint>(dst.AsSpan(oy * ow * 4, ow * 4));
            float v = oy + 0.5f - halfOutH;
            for(int ox = 0; ox < ow; ox++)
            {
                float u = ox + 0.5f - halfOutW;
                int sx = Math.Clamp((int)MathF.Floor(halfW + u * c + v * sn), 0, width - 1);
                int sy = Math.Clamp((int)MathF.Floor(halfH - u * sn + v * c), 0, height - 1);
                row[ox] = from[(sy * width) + sx];
            }
        });
        return dst;
    }

    /// <summary>Cuts a shot down to the post frame (given as parts of the screen, 0..1).</summary>
    internal static bool CropToFrame(byte[] rgba, int w, int h, Vector2 min01, Vector2 max01, out byte[] cropped, out int cw, out int ch)
    {
        cropped = rgba; cw = w; ch = h;
        int x0 = Math.Clamp((int)MathF.Round(min01.X * w), 0, w - 1);
        int y0 = Math.Clamp((int)MathF.Round(min01.Y * h), 0, h - 1);
        int x1 = Math.Clamp((int)MathF.Round(max01.X * w), x0 + 1, w);
        int y1 = Math.Clamp((int)MathF.Round(max01.Y * h), y0 + 1, h);
        int nw = x1 - x0, nh = y1 - y0;
        if(nw < 16 || nh < 16 || (nw == w && nh == h))
            return false;
        var outPixels = new byte[nw * nh * 4];
        for(int y = 0; y < nh; y++)
            Buffer.BlockCopy(rgba, ((y0 + y) * w + x0) * 4, outPixels, y * nw * 4, nw * 4);
        cropped = outPixels; cw = nw; ch = nh;
        return true;
    }

    /// <summary>
    /// Trims fully see-through borders off a transparent shot, keeping a small margin so the
    /// character isn't touching the edge. False if there's nothing worth trimming.
    /// </summary>
    private static bool TryAutoCrop(byte[] rgba, int w, int h, out byte[] cropped, out int cw, out int ch)
    {
        cropped = rgba; cw = w; ch = h;
        int minX = w, minY = h, maxX = -1, maxY = -1;
        for(int y = 0; y < h; y++)
        {
            int row = y * w * 4;
            for(int x = 0; x < w; x++)
            {
                if(rgba[row + x * 4 + 3] <= 2)
                    continue;
                if(x < minX) minX = x;
                if(x > maxX) maxX = x;
                if(y < minY) minY = y;
                if(y > maxY) maxY = y;
            }
        }
        if(maxX < 0)
            return false; // nothing in the picture

        int pad = Math.Max(16, Math.Max(w, h) / 50);
        minX = Math.Max(0, minX - pad); minY = Math.Max(0, minY - pad);
        maxX = Math.Min(w - 1, maxX + pad); maxY = Math.Min(h - 1, maxY + pad);
        int nw = maxX - minX + 1, nh = maxY - minY + 1;
        if(nw >= w - 2 && nh >= h - 2)
            return false; // already fills the picture

        var outPixels = new byte[nw * nh * 4];
        for(int y = 0; y < nh; y++)
            Buffer.BlockCopy(rgba, ((minY + y) * w + minX) * 4, outPixels, y * nw * 4, nw * 4);
        cropped = outPixels; cw = nw; ch = nh;
        return true;
    }

    // ---------- Waiting for the picture to settle ----------

    private bool EnsureFingerprint()
    {
        if(_fpPic.Tex != null)
            return true;
        if(!CreatePic(FpW, FpH, DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT, out _fpPic))
            return false;
        var sd = new D3D11_TEXTURE2D_DESC
        {
            Width = FpW, Height = FpH, MipLevels = 1, ArraySize = 1,
            Format = DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
            Usage = D3D11_USAGE.D3D11_USAGE_STAGING,
            CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ,
        };
        ID3D11Texture2D* s0; ID3D11Texture2D* s1;
        // (All or nothing: with only half of it there, the next try would copy into nothing and crash.)
        if(_device->CreateTexture2D(&sd, null, &s0).FAILED) { ReleaseFingerprint(); return false; }
        _fpStaging0 = s0;
        if(_device->CreateTexture2D(&sd, null, &s1).FAILED) { ReleaseFingerprint(); return false; }
        _fpStaging1 = s1;
        _fpFrame = 0; _fpLast = null; _fpStable = 0; _fpWaited = 0;
        return true;
    }

    private void DrawFingerprint()
    {
        ID3D11RenderTargetView* oldRtv = null; ID3D11DepthStencilView* oldDsv = null;
        _context->OMGetRenderTargets(1, &oldRtv, &oldDsv);
        var vp = new D3D11_VIEWPORT(0, 0, FpW, FpH);
        _context->RSSetViewports(1, &vp);
        _context->OMSetBlendState(null, null, 0xffffffff);
        var rtv = _fpPic.Rtv;
        _context->OMSetRenderTargets(1, &rtv, null);
        var sceneSrv = _sceneCopySrv;
        _context->PSSetShaderResources(1, 1, &sceneSrv);
        _context->PSSetShader(_psFingerprint, null, 0);
        _context->Draw(3, 0);
        _context->OMSetRenderTargets(1, &oldRtv, oldDsv);
        if(oldRtv != null) oldRtv->Release();
        if(oldDsv != null) oldDsv->Release();
    }

    /// <summary>Draws this frame's fingerprint and compares the last one read back. True once stable.</summary>
    private bool StepFingerprint()
    {
        DrawFingerprint();
        var write = (_fpFrame & 1) == 0 ? _fpStaging0 : _fpStaging1;
        var read = (_fpFrame & 1) == 0 ? _fpStaging1 : _fpStaging0;
        _context->CopyResource((ID3D11Resource*)write, (ID3D11Resource*)_fpPic.Tex);
        bool first = _fpFrame == 0;
        _fpFrame++;
        if(first)
            return false;

        D3D11_MAPPED_SUBRESOURCE m;
        if(_context->Map((ID3D11Resource*)read, 0, D3D11_MAP.D3D11_MAP_READ, 0x100000 /* don't wait */, &m).FAILED)
            return false;
        _fpTurn ^= 1; // (the other one is the last one)
        var now = _fpStore[_fpTurn] ??= new float[FpW * FpH * 3];
        CopyFingerprint(m, now);
        _context->Unmap((ID3D11Resource*)read, 0);

        float maxDiff = float.MaxValue;
        if(_fpLast != null)
        {
            maxDiff = 0;
            for(int n = 0; n < now.Length; n++)
                maxDiff = MathF.Max(maxDiff, MathF.Abs(now[n] - _fpLast[n]));
        }
        _fpLast = now;
        _fpLastDiff = maxDiff;

        // Still for half a second, and at least a second overall. (In real time: counted in frames, a slow PC or an 8K shot waited many seconds.)
        // (Also compared with where it was when it stopped: effects that fade in slowly hardly change from one frame to the next.)
        if(maxDiff < 0.008f && _fpAnchor is not null && Drift(now, _fpAnchor) < 0.012f)
            _fpStable++;
        else
        {
            _fpStable = 0;
            now.CopyTo(_fpAnchor ??= new float[now.Length], 0);
        }
        if(_fpStable <= 1)
            _fpStillSince = Environment.TickCount64;
        if(!(maxDiff < JumpDiff))
            _fpCalmSince = Environment.TickCount64;
        // Moving film grain never stands still. If that's all it is, it goes after ten seconds instead of forty-five: the average takes care of it.
        _fpWasStill = _fpStable >= 10;
        if(s_phaseTimer.Elapsed.TotalSeconds >= 10 && Environment.TickCount64 - _fpCalmSince >= 4000 && _fpWaited >= 40)
            return true;
        return _fpStable >= 10 && Environment.TickCount64 - _fpStillSince >= 500 && _fpWaited >= 20 && s_phaseTimer.Elapsed.TotalSeconds >= 1;
    }

    private static float Drift(float[] a, float[] b)
    {
        float most = 0f;
        for(int i = 0; i < a.Length; i++)
            most = MathF.Max(most, MathF.Abs(a[i] - b[i]));
        return most;
    }

    private bool CreatePic(uint w, uint h, DXGI_FORMAT format, out CapPic pic)
    {
        pic = default;
        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = w, Height = h, MipLevels = 1, ArraySize = 1,
            Format = format,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
            Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
            BindFlags = (uint)(D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET),
        };
        ID3D11Texture2D* t; ID3D11RenderTargetView* r; ID3D11ShaderResourceView* v;
        if(_device->CreateTexture2D(&desc, null, &t).FAILED) return false;
        pic.Tex = t;
        if(_device->CreateRenderTargetView((ID3D11Resource*)t, null, &r).FAILED) { ReleasePic(ref pic); return false; }
        pic.Rtv = r;
        if(_device->CreateShaderResourceView((ID3D11Resource*)t, null, &v).FAILED) { ReleasePic(ref pic); return false; }
        pic.Srv = v;
        return true;
    }

    private static void ReleasePic(ref CapPic pic)
    {
        if(pic.Srv != null) pic.Srv->Release();
        if(pic.Rtv != null) pic.Rtv->Release();
        if(pic.Tex != null) pic.Tex->Release();
        pic = default;
    }

    private void ReleaseFingerprint()
    {
        ReleaseLook();
        ReleasePic(ref _fpPic);
        if(_fpStaging0 != null) _fpStaging0->Release();
        if(_fpStaging1 != null) _fpStaging1->Release();
        _fpStaging0 = null; _fpStaging1 = null;
        _fpLast = null;
    }

    private bool EnsureCaptureTextures(D3D11_TEXTURE2D_DESC rtDesc)
    {
        // Big shots (wider than 4K, or when double size is used) are shrunk to half size,
        // each pixel averaging a 2x2 block: smooth, supersampled edges.
        bool shrink = global::Brio.Config.ConfigurationService.Instance?.Configuration.Interface.ShrinkBigTransparentPngs ?? true;
        int scale = s_forceScale > 0 ? s_forceScale : (shrink && rtDesc.Width > 3840 ? 2 : 1);
        uint outW = rtDesc.Width / (uint)scale, outH = rtDesc.Height / (uint)scale;

        ReleaseCaptureTextures();
        _capScale = scale;
        _capCount = MaxCapColors; // one color at a time now, so all 12 always fit

        // Big steps in slices, small pictures in fewer of them. (A normal shot has no big steps.)
        long pixels = (long)outW * outH;
        _capStrips = s_normalShot ? 1 : pixels <= 2_400_000 ? 2 : pixels <= 4_200_000 ? 3 : 6;

        // The sums are only for transparent shots: at 4K that's 280 MB a normal one doesn't have to find.
        // Frames are added up in full precision: in half floats every one of them is rounded, and a transparent shot is worked out
        // from tiny differences. (No room for it: then half floats after all.)
        if((!CreatePic(outW, outH, DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_FLOAT, out _capAvg)
                && !CreatePic(outW, outH, DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT, out _capAvg))
            || (!s_normalShot && (!CreatePic(outW, outH, DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_FLOAT, out _capSumA)
            || !CreatePic(outW, outH, DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_FLOAT, out _capSumB)
            || !CreatePic(outW, outH, DXGI_FORMAT.DXGI_FORMAT_R16_FLOAT, out _capBrightPic))))
        {
            ReleaseCaptureTextures();
            return false;
        }

        var outDesc = new D3D11_TEXTURE2D_DESC
        {
            Width = outW, Height = outH, MipLevels = 1, ArraySize = 1,
            Format = DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
            Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
            BindFlags = (uint)(D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET | D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE),
        };
        ID3D11Texture2D* o;
        if(_device->CreateTexture2D(&outDesc, null, &o).FAILED) { ReleaseCaptureTextures(); return false; }
        _capOut = o;
        ID3D11RenderTargetView* ortv;
        if(_device->CreateRenderTargetView((ID3D11Resource*)o, null, &ortv).FAILED) { ReleaseCaptureTextures(); return false; }
        _capOutRtv = ortv;
        // For the cleanup pass (transparent shots): read the result, write a tidied copy.
        if(_psClean != null && !s_normalShot)
        {
            ID3D11ShaderResourceView* osrv;
            if(_device->CreateShaderResourceView((ID3D11Resource*)o, null, &osrv).SUCCEEDED)
            {
                _capOutSrv = osrv;
                if(!CreatePic(outW, outH, DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM, out _capClean))
                {
                    _capOutSrv->Release();
                    _capOutSrv = null;
                }
            }
        }

        var stagingDesc = outDesc;
        stagingDesc.Usage = D3D11_USAGE.D3D11_USAGE_STAGING;
        stagingDesc.BindFlags = 0;
        stagingDesc.CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ;
        ID3D11Texture2D* st;
        if(_device->CreateTexture2D(&stagingDesc, null, &st).FAILED) { ReleaseCaptureTextures(); return false; }
        _capStaging = st;

        _capW = outW;
        _capH = outH;

        // The probe (tiny) and, when there's room, the ghost guard's copy of the sums.
        if(_psProbe != null && !s_normalShot && CreatePic(256, 144, DXGI_FORMAT.DXGI_FORMAT_R16_FLOAT, out _probePic))
        {
            var pd = new D3D11_TEXTURE2D_DESC
            {
                Width = 256, Height = 144, MipLevels = 1, ArraySize = 1,
                Format = DXGI_FORMAT.DXGI_FORMAT_R16_FLOAT,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
                Usage = D3D11_USAGE.D3D11_USAGE_STAGING,
                CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ,
            };
            ID3D11Texture2D* p0; ID3D11Texture2D* p1;
            if(_device->CreateTexture2D(&pd, null, &p0).SUCCEEDED) _probeStaging0 = p0;
            if(_device->CreateTexture2D(&pd, null, &p1).SUCCEEDED) _probeStaging1 = p1;
            if(_probeStaging0 == null || _probeStaging1 == null)
                ReleaseProbe();
        }
        _ghostGuard = false;
        if(s_wantGhostGuard && !s_normalShot && _probePic.Tex != null)
        {
            _ghostGuard = CreatePic(outW, outH, DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_FLOAT, out _bakA)
                && CreatePic(outW, outH, DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_FLOAT, out _bakB)
                && CreatePic(outW, outH, DXGI_FORMAT.DXGI_FORMAT_R16_FLOAT, out _bakBright);
            if(!_ghostGuard)
            {
                ReleasePic(ref _bakA); ReleasePic(ref _bakB); ReleasePic(ref _bakBright);
                Brio.Log.Info("[BillyBrio] Screenshot: no room for the ghost guard at this size; taking it without.");
            }
        }
        return true;
    }

    /// <summary>The cleanup pass over the finished transparent shot (true when it ran).</summary>
    private bool DrawCleanup()
    {
        if(_psClean == null || _capOutSrv == null || _capClean.Tex == null || s_normalShot)
            return false;
        // Twice: the second pass catches little 2-3 pixel clusters. Result ends up back in _capOut.
        CleanPass(_capOutSrv, _capClean.Rtv);
        CleanPass(_capClean.Srv, _capOutRtv);
        return false; // the tidied picture is in _capOut again
    }

    private void CleanPass(ID3D11ShaderResourceView* source, ID3D11RenderTargetView* target)
    {
        ID3D11RenderTargetView* oldRtv = null; ID3D11DepthStencilView* oldDsv = null;
        _context->OMGetRenderTargets(1, &oldRtv, &oldDsv);
        var vp = new D3D11_VIEWPORT(0, 0, _capW, _capH);
        _context->RSSetViewports(1, &vp);
        _context->OMSetBlendState(null, null, 0xffffffff);
        var rt = target;
        _context->OMSetRenderTargets(1, &rt, null);
        var srv = source;
        _context->PSSetShaderResources(13, 1, &srv);
        _context->PSSetShader(_psClean, null, 0);
        _context->Draw(3, 0);
        ID3D11ShaderResourceView* none = null;
        _context->PSSetShaderResources(13, 1, &none);
        _context->OMSetRenderTargets(1, &oldRtv, oldDsv);
        if(oldRtv != null) oldRtv->Release();
        if(oldDsv != null) oldDsv->Release();
    }

    private void ReleaseProbe()
    {
        ReleasePic(ref _probePic);
        if(_probeStaging0 != null) _probeStaging0->Release();
        if(_probeStaging1 != null) _probeStaging1->Release();
        _probeStaging0 = null; _probeStaging1 = null; _probePendingStaging = null;
        _probeRequest = _probePendingColors = _probeLastColors = _probeDeltaColors = -1;
        _probeLast = _probePrev = null;
    }

    // Draws a requested probe, or reads back a finished one (never waits).
    private void StepProbe()
    {
        if(_probePic.Tex == null || _psProbe == null)
            return;

        if(_probeRequest >= 0 && _probePendingColors < 0 && _capDone == _probeRequest)
        {
            DrawCapturePass(_psProbe, _probePic.Rtv, null, null, 0, 1, matte: true);
            _probePendingStaging = (_probeRequest & 1) == 0 ? _probeStaging0 : _probeStaging1;
            _context->CopyResource((ID3D11Resource*)_probePendingStaging, (ID3D11Resource*)_probePic.Tex);
            _probePendingColors = _probeRequest;
            _probeRequest = -1;
            return;
        }

        if(_probePendingColors < 0 || _probePendingStaging == null)
            return;

        D3D11_MAPPED_SUBRESOURCE m;
        if(_context->Map((ID3D11Resource*)_probePendingStaging, 0, D3D11_MAP.D3D11_MAP_READ, 0x100000 /* don't wait */, &m).FAILED)
            return;
        _probeTurn = (_probeTurn + 1) % _probeStore.Length; // (the last two are still needed)
        var now = _probeStore[_probeTurn] ??= new float[256 * 144];
        for(int y = 0; y < 144; y++)
        {
            var row = (Half*)((byte*)m.pData + y * m.RowPitch);
            for(int x = 0; x < 256; x++)
                now[y * 256 + x] = (float)row[x];
        }
        _context->Unmap((ID3D11Resource*)_probePendingStaging, 0);

        if(_probeLast != null && _probeLastColors == _probePendingColors - 1)
        {
            int edges = 0, big = 0, small = 0;
            for(int i = 0; i < now.Length; i++)
            {
                float a0 = _probeLast[i], a1 = now[i], d = MathF.Abs(a1 - a0);
                bool edge = (a0 > 0.02f && a0 < 0.98f) || (a1 > 0.02f && a1 < 0.98f) || d > 0.12f;
                if(!edge)
                    continue;
                edges++;
                if(d > 0.12f) big++;
                if(d > 0.01f) small++;
            }
            _probeEdges = edges; _probeBig = big; _probeSmall = small;
            _probeDeltaColors = _probePendingColors;
        }
        _probePrev = _probeLast;
        _probeLast = now;
        _probeLastColors = _probePendingColors;
        _probePendingColors = -1;
    }

    /// <summary>
    /// #1: something went wrong part-way, but enough colors are already in: finish with those
    /// instead of throwing the shot away. True when it switched to the final step.
    /// </summary>
    private bool TrySalvage(string reason)
    {
        if(s_normalShot || _capDone < MinColorsToSave || _capSumA.Tex == null || _capPhase <= 0 || _capPhase > _capCount)
            return false;
        Brio.Log.Warning($"[BillyBrio] Screenshot: {reason} Finishing with the {_capDone} colors already taken.");
        s_partialNote = $"finished with {_capDone} of {_capCount} colors because {reason.TrimEnd('.').ToLowerInvariant()}";
        _capPhase = _capCount + 1;
        _capStrip = 0;
        CaptureOverrideLinear = null;
        return true;
    }

    // GPU timing: a few frames in flight, read back without waiting.
    [StructLayout(LayoutKind.Sequential)]
    private struct TimestampDisjoint { public ulong Frequency; public int Disjoint; public int Pad; }
    private const int GpuSlots = 4;
    private readonly ID3D11Query*[] _qDisjoint = new ID3D11Query*[GpuSlots];
    private readonly ID3D11Query*[] _qStart = new ID3D11Query*[GpuSlots];
    private readonly ID3D11Query*[] _qEnd = new ID3D11Query*[GpuSlots];
    private readonly bool[] _qPending = new bool[GpuSlots];
    private int _qFrame;
    private bool _qFailed;

    private int BeginGpuTiming()
    {
        if(!Perf.TimeTheGpu || _qFailed || _device == null)
            return -1;
        int slot = _qFrame % GpuSlots;
        if(_qDisjoint[slot] == null)
        {
            var dd = new D3D11_QUERY_DESC { Query = D3D11_QUERY.D3D11_QUERY_TIMESTAMP_DISJOINT };
            var td = new D3D11_QUERY_DESC { Query = D3D11_QUERY.D3D11_QUERY_TIMESTAMP };
            ID3D11Query* a; ID3D11Query* b; ID3D11Query* c;
            if(_device->CreateQuery(&dd, &a).FAILED) { _qFailed = true; return -1; }
            _qDisjoint[slot] = a;
            if(_device->CreateQuery(&td, &b).FAILED) { _qFailed = true; return -1; }
            _qStart[slot] = b;
            if(_device->CreateQuery(&td, &c).FAILED) { _qFailed = true; return -1; }
            _qEnd[slot] = c;
        }
        if(_qPending[slot])
            return -1; // still waiting on the GPU for this slot: skip timing this frame
        _context->Begin((ID3D11Asynchronous*)_qDisjoint[slot]);
        _context->End((ID3D11Asynchronous*)_qStart[slot]);
        return slot;
    }

    private void EndGpuTiming(int slot)
    {
        Perf.EndFrame();
        if(slot >= 0)
        {
            _context->End((ID3D11Asynchronous*)_qEnd[slot]);
            _context->End((ID3D11Asynchronous*)_qDisjoint[slot]);
            _qPending[slot] = true;
        }
        _qFrame++;

        // Read any finished slots (never waits).
        for(int i = 0; i < GpuSlots; i++)
        {
            if(!_qPending[i])
                continue;
            TimestampDisjoint dj;
            ulong t0, t1;
            const uint doNotFlush = 0x1;
            if(_context->GetData((ID3D11Asynchronous*)_qDisjoint[i], &dj, (uint)sizeof(TimestampDisjoint), doNotFlush).Value != 0)
                continue;
            if(_context->GetData((ID3D11Asynchronous*)_qStart[i], &t0, sizeof(ulong), doNotFlush).Value != 0)
                continue;
            if(_context->GetData((ID3D11Asynchronous*)_qEnd[i], &t1, sizeof(ulong), doNotFlush).Value != 0)
                continue;
            _qPending[i] = false;
            if(dj.Disjoint == 0 && dj.Frequency > 0 && t1 >= t0)
                Perf.AddGpu((t1 - t0) * 1000.0 / dj.Frequency);
        }
    }

    private void ReleaseGpuTiming()
    {
        for(int i = 0; i < GpuSlots; i++)
        {
            if(_qDisjoint[i] != null) _qDisjoint[i]->Release();
            if(_qStart[i] != null) _qStart[i]->Release();
            if(_qEnd[i] != null) _qEnd[i]->Release();
            _qDisjoint[i] = null; _qStart[i] = null; _qEnd[i] = null; _qPending[i] = false;
        }
    }

    /// <summary>
    /// The box (in picture pixels) around your characters plus how far the hair check reaches.
    /// False when it's most of the screen anyway, or unknown: then the whole screen is copied.
    /// </summary>
    private bool TryActorCopyBox(D3D11_TEXTURE2D_DESC rtDesc, out D3D11_BOX box)
    {
        box = default;
        if(_charRectCount <= 0 || _uiDisplay.X <= 0 || _uiDisplay.Y <= 0)
            return false;
        float sx = rtDesc.Width / _uiDisplay.X, sy = rtDesc.Height / _uiDisplay.Y;
        float x0 = float.MaxValue, y0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue;
        for(int r = 0; r < _charRectCount; r++)
        {
            x0 = MathF.Min(x0, _charRects[r * 4] * sx); y0 = MathF.Min(y0, _charRects[r * 4 + 1] * sy);
            x1 = MathF.Max(x1, _charRects[r * 4 + 2] * sx); y1 = MathF.Max(y1, _charRects[r * 4 + 3] * sy);
        }
        // A pixel up to the hair reach outside the box can still be near a character, and it
        // then reads the picture another reach + 6 pixels further out: twice the reach, plus slack.
        float margin = 2 * Math.Max(FringeRadius, 8) + 24;
        int ix0 = (int)MathF.Max(0, MathF.Floor(x0 - margin)), iy0 = (int)MathF.Max(0, MathF.Floor(y0 - margin));
        int ix1 = (int)MathF.Min(rtDesc.Width, MathF.Ceiling(x1 + margin)), iy1 = (int)MathF.Min(rtDesc.Height, MathF.Ceiling(y1 + margin));
        if(ix1 <= ix0 || iy1 <= iy0)
            return false;
        long area = (long)(ix1 - ix0) * (iy1 - iy0);
        if(area > (long)rtDesc.Width * rtDesc.Height * 7 / 10)
            return false; // most of the screen: a plain full copy is just as fast
        box = new D3D11_BOX { left = (uint)ix0, top = (uint)iy0, front = 0, right = (uint)ix1, bottom = (uint)iy1, back = 1 };
        return true;
    }

    private bool EnsureTiles(uint width, uint height)
    {
        if(_psTile == null || _psDilate == null || _psBlock4 == null || !UseTileMap)
            return false;
        uint tw = (width + 15) / 16, th = (height + 15) / 16;
        uint bw = tw * 4, bh = th * 4; // the 4x4 map covers exactly the 16x16 tiles
        if(_tileMask.Tex != null && _tileW == tw && _tileH == th)
            return true;
        ReleaseTiles();
        if(!CreatePic(tw, th, DXGI_FORMAT.DXGI_FORMAT_R8G8_UNORM, out _tileMask) || !CreatePic(tw, th, DXGI_FORMAT.DXGI_FORMAT_R8G8_UNORM, out _nearTiles)
            || !CreatePic(bw, bh, DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM, out _blocks4))
        {
            ReleaseTiles();
            return false;
        }
        _tileW = tw; _tileH = th; _blockW = bw; _blockH = bh;
        return true;
    }

    private void ReleaseTiles()
    {
        ReleasePic(ref _tileMask);
        ReleasePic(ref _nearTiles);
        ReleasePic(ref _blocks4);
        _tileW = _tileH = 0; _blockW = _blockH = 0;
    }

    /// <summary>Speed switch for testing: the near-character tile map (on by default).</summary>
    public static bool UseTileMap = true;

    private void ReleaseCaptureTextures()
    {
        ReleasePic(ref _capAvg);
        ReleasePic(ref _capSumA);
        ReleasePic(ref _capSumB);
        ReleasePic(ref _capBrightPic);
        if(_capOutRtv != null) _capOutRtv->Release();
        if(_capOut != null) _capOut->Release();
        if(_capStaging != null) _capStaging->Release();
        _capOutRtv = null; _capOut = null; _capStaging = null;
        _capW = _capH = 0;
        _capReading = false;
        _layersComing?.Dispose();
        _layersComing = null;
        ReleaseProbe();
        ReleasePic(ref _bakA); ReleasePic(ref _bakB); ReleasePic(ref _bakBright);
        if(_capOutSrv != null) _capOutSrv->Release();
        _capOutSrv = null;
        ReleasePic(ref _capClean);
        _capCleaned = false;
        _ghostGuard = false;
        _bakColors = -1;
    }

    // ---------- Setup ----------

    private bool Initialize()
    {
        try
        {
            // Never compile on the game's thread (it froze the game after an update):
            // BillyDrop's picture pass waits until the shaders are ready in the background.
            if(!ShaderCache.EnsureReady(ShaderSource, "BrioFlatBackground", AllShaders))
            {
                Status = "Getting BillyDrop ready (first time after an update, a few seconds)...";
                return false;
            }

            var handle = _pluginInterface.UiBuilder.DeviceHandle;
            if(handle == 0)
            {
                Status = "No graphics device yet.";
                return false;
            }

            _device = (ID3D11Device*)handle;
            _device->AddRef();

            ID3D11DeviceContext* context;
            _device->GetImmediateContext(&context);
            _context = context;

            var vsCode = Compile("VSMain", "vs_5_0");
            var psCode = Compile("PSMain", "ps_5_0");
            if(vsCode == null || psCode == null)
                return Fail("Couldn't compile the background shader (see log).");

            ID3D11VertexShader* vs;
            ID3D11PixelShader* ps;
            if(_device->CreateVertexShader(vsCode->GetBufferPointer(), vsCode->GetBufferSize(), null, &vs).FAILED)
                return Fail("Couldn't create the vertex shader.");
            if(_device->CreatePixelShader(psCode->GetBufferPointer(), psCode->GetBufferSize(), null, &ps).FAILED)
                return Fail("Couldn't create the pixel shader.");
            vsCode->Release();
            psCode->Release();
            _vs = vs;
            _ps = ps;

            var accumCode = Compile("PSAccum", "ps_5_0");
            if(accumCode != null)
            {
                ID3D11PixelShader* psAccum;
                if(_device->CreatePixelShader(accumCode->GetBufferPointer(), accumCode->GetBufferSize(), null, &psAccum).SUCCEEDED)
                    _psAccum = psAccum;
                accumCode->Release();
            }

            var phaseCode = Compile("PSPhase", "ps_5_0");
            if(phaseCode != null)
            {
                ID3D11PixelShader* psPhase;
                if(_device->CreatePixelShader(phaseCode->GetBufferPointer(), phaseCode->GetBufferSize(), null, &psPhase).SUCCEEDED)
                    _psPhase = psPhase;
                phaseCode->Release();
            }
            var opaqueCode = Compile("PSOpaque", "ps_5_0");
            if(opaqueCode != null)
            {
                ID3D11PixelShader* psOpaque;
                if(_device->CreatePixelShader(opaqueCode->GetBufferPointer(), opaqueCode->GetBufferSize(), null, &psOpaque).SUCCEEDED)
                    _psOpaque = psOpaque;
                opaqueCode->Release();
            }
            var fpCode = Compile("PSFingerprint", "ps_5_0");
            if(fpCode != null)
            {
                ID3D11PixelShader* psFp;
                if(_device->CreatePixelShader(fpCode->GetBufferPointer(), fpCode->GetBufferSize(), null, &psFp).SUCCEEDED)
                    _psFingerprint = psFp;
                fpCode->Release();
            }

            var matteCode = Compile("PSMatte", "ps_5_0");
            if(matteCode != null)
            {
                ID3D11PixelShader* psMatte;
                if(_device->CreatePixelShader(matteCode->GetBufferPointer(), matteCode->GetBufferSize(), null, &psMatte).SUCCEEDED)
                    _psMatte = psMatte;
                matteCode->Release();
            }

            // The near-character tile map (speed: most of the screen skips the look-around).
            var tileCode = Compile("PSTile", "ps_5_0");
            var dilateCode = Compile("PSDilate", "ps_5_0");
            if(tileCode != null && dilateCode != null)
            {
                ID3D11PixelShader* psTile;
                ID3D11PixelShader* psDilate;
                if(_device->CreatePixelShader(tileCode->GetBufferPointer(), tileCode->GetBufferSize(), null, &psTile).SUCCEEDED)
                    _psTile = psTile;
                if(_device->CreatePixelShader(dilateCode->GetBufferPointer(), dilateCode->GetBufferSize(), null, &psDilate).SUCCEEDED)
                    _psDilate = psDilate;
            }
            if(tileCode != null) tileCode->Release();
            if(dilateCode != null) dilateCode->Release();

            // The 4x4 block map, the parallel background meter and the screenshot probe.
            foreach(var (entry, which) in new[] { ("PSBlock4", 0), ("PSMeasureCell", 1), ("PSProbe", 2), ("PSClean", 3), ("PSEdgeCell", 4) })
            {
                var code = Compile(entry, "ps_5_0");
                if(code == null)
                    continue;
                ID3D11PixelShader* shader;
                if(_device->CreatePixelShader(code->GetBufferPointer(), code->GetBufferSize(), null, &shader).SUCCEEDED)
                {
                    if(which == 0) _psBlock4 = shader;
                    else if(which == 1) _psMeasureCell = shader;
                    else if(which == 2) _psProbe = shader;
                    else if(which == 3) _psClean = shader;
                    else _psEdgeCell = shader;
                }
                code->Release();
            }
            if(_psMeasureCell != null && !CreatePic(24, 24, DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_FLOAT, out _measureCells))
            {
                _psMeasureCell->Release();
                _psMeasureCell = null;
            }

            // The background meter (a 1x1 float picture plus two copies the CPU can read).
            var measureCode = Compile("PSMeasure", "ps_5_0");
            if(measureCode != null)
            {
                ID3D11PixelShader* psMeasure;
                if(_device->CreatePixelShader(measureCode->GetBufferPointer(), measureCode->GetBufferSize(), null, &psMeasure).SUCCEEDED)
                    _psMeasure = psMeasure;
                measureCode->Release();

                var texDesc = new D3D11_TEXTURE2D_DESC
                {
                    Width = 1, Height = 1, MipLevels = 1, ArraySize = 1,
                    Format = DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_FLOAT,
                    SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
                    Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
                    BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET,
                };
                ID3D11Texture2D* measureTex;
                if(_device->CreateTexture2D(&texDesc, null, &measureTex).SUCCEEDED)
                {
                    _measureTex = measureTex;
                    ID3D11RenderTargetView* measureRtv;
                    if(_device->CreateRenderTargetView((ID3D11Resource*)measureTex, null, &measureRtv).SUCCEEDED)
                        _measureRtv = measureRtv;

                    texDesc.Usage = D3D11_USAGE.D3D11_USAGE_STAGING;
                    texDesc.BindFlags = 0;
                    texDesc.CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ;
                    ID3D11Texture2D* s0;
                    ID3D11Texture2D* s1;
                    if(_device->CreateTexture2D(&texDesc, null, &s0).SUCCEEDED) _measureStaging0 = s0;
                    if(_device->CreateTexture2D(&texDesc, null, &s1).SUCCEEDED) _measureStaging1 = s1;
                    if(_measureStaging0 == null || _measureStaging1 == null)
                    {
                        if(_measureRtv != null) { _measureRtv->Release(); _measureRtv = null; }
                    }
                }
            }

            var cbDesc = new D3D11_BUFFER_DESC
            {
                ByteWidth = (uint)((sizeof(Params) + 15) & ~15),
                Usage = D3D11_USAGE.D3D11_USAGE_DYNAMIC,
                BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER,
                CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_WRITE,
            };
            ID3D11Buffer* cb;
            if(_device->CreateBuffer(&cbDesc, null, &cb).FAILED)
                return Fail("Couldn't create the constant buffer.");
            _cb = cb;

            var samplerDesc = new D3D11_SAMPLER_DESC
            {
                Filter = D3D11_FILTER.D3D11_FILTER_MIN_MAG_MIP_POINT,
                AddressU = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
                AddressV = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
                AddressW = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
                ComparisonFunc = D3D11_COMPARISON_FUNC.D3D11_COMPARISON_NEVER,
                MaxLOD = float.MaxValue,
            };
            ID3D11SamplerState* sampler;
            if(_device->CreateSamplerState(&samplerDesc, &sampler).FAILED)
                return Fail("Couldn't create the sampler.");
            _sampler = sampler;

            var rasterDesc = new D3D11_RASTERIZER_DESC
            {
                FillMode = D3D11_FILL_MODE.D3D11_FILL_SOLID,
                CullMode = D3D11_CULL_MODE.D3D11_CULL_NONE,
                DepthClipEnable = true,
            };
            ID3D11RasterizerState* rasterizer;
            if(_device->CreateRasterizerState(&rasterDesc, &rasterizer).FAILED)
                return Fail("Couldn't create the rasterizer state.");
            _rasterizer = rasterizer;

            // Alpha blending, so character edges can be mixed with the color.
            var blendDesc = new D3D11_BLEND_DESC();
            blendDesc.RenderTarget[0].BlendEnable = true;
            blendDesc.RenderTarget[0].SrcBlend = D3D11_BLEND.D3D11_BLEND_SRC_ALPHA;
            blendDesc.RenderTarget[0].DestBlend = D3D11_BLEND.D3D11_BLEND_INV_SRC_ALPHA;
            blendDesc.RenderTarget[0].BlendOp = D3D11_BLEND_OP.D3D11_BLEND_OP_ADD;
            blendDesc.RenderTarget[0].SrcBlendAlpha = D3D11_BLEND.D3D11_BLEND_ZERO;
            blendDesc.RenderTarget[0].DestBlendAlpha = D3D11_BLEND.D3D11_BLEND_ONE;
            blendDesc.RenderTarget[0].BlendOpAlpha = D3D11_BLEND_OP.D3D11_BLEND_OP_ADD;
            blendDesc.RenderTarget[0].RenderTargetWriteMask = (byte)D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_ALL;
            ID3D11BlendState* blend;
            if(_device->CreateBlendState(&blendDesc, &blend).FAILED)
                return Fail("Couldn't create the blend state.");
            _blend = blend;

            // Adding frames together (transparent screenshot averaging).
            var addDesc = new D3D11_BLEND_DESC();
            addDesc.RenderTarget[0].BlendEnable = true;
            addDesc.RenderTarget[0].SrcBlend = D3D11_BLEND.D3D11_BLEND_ONE;
            addDesc.RenderTarget[0].DestBlend = D3D11_BLEND.D3D11_BLEND_ONE;
            addDesc.RenderTarget[0].BlendOp = D3D11_BLEND_OP.D3D11_BLEND_OP_ADD;
            addDesc.RenderTarget[0].SrcBlendAlpha = D3D11_BLEND.D3D11_BLEND_ONE;
            addDesc.RenderTarget[0].DestBlendAlpha = D3D11_BLEND.D3D11_BLEND_ONE;
            addDesc.RenderTarget[0].BlendOpAlpha = D3D11_BLEND_OP.D3D11_BLEND_OP_ADD;
            addDesc.RenderTarget[0].RenderTargetWriteMask = (byte)D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_ALL;
            ID3D11BlendState* blendAdd;
            if(_device->CreateBlendState(&addDesc, &blendAdd).SUCCEEDED)
                _blendAdd = blendAdd;

            Status = "Ready.";
            Brio.Log.Info("[FlatBG] Built-in background pass ready.");
            return true;
        }
        catch(Exception ex)
        {
            Brio.Log.Error(ex, "[FlatBG] Couldn't set up the built-in background pass.");
            return Fail($"Setup error: {ex.Message}");
        }
    }

    private bool Fail(string message)
    {
        _initFailed = true;
        Status = message;
        Brio.Log.Error($"[FlatBG] {message}");
        return false;
    }

    private ID3DBlob* Compile(string entry, string target)
        => ShaderCache.Get(ShaderSource, entry, target, "BrioFlatBackground");

    private static readonly (string, string)[] AllShaders =
    [
        ("VSMain", "vs_5_0"), ("PSMain", "ps_5_0"), ("PSAccum", "ps_5_0"), ("PSPhase", "ps_5_0"), ("PSOpaque", "ps_5_0"),
        ("PSFingerprint", "ps_5_0"), ("PSMatte", "ps_5_0"), ("PSTile", "ps_5_0"), ("PSDilate", "ps_5_0"), ("PSMeasure", "ps_5_0"),
        ("PSBlock4", "ps_5_0"), ("PSMeasureCell", "ps_5_0"), ("PSProbe", "ps_5_0"), ("PSClean", "ps_5_0"), ("PSEdgeCell", "ps_5_0"),
        ("PSFloorTrace", "ps_5_0"), ("PSFloorOver", "ps_5_0"), ("PSWall", "ps_5_0"), ("PSShade", "ps_5_0"), ("PSBlurPic", "ps_5_0"),
    ];

    /// <summary>A view of the depth buffer's stencil bits, made once per depth texture.</summary>
    private ID3D11ShaderResourceView* GetStencilSrv(ID3D11ShaderResourceView* depthSrv)
    {
        ID3D11Resource* resource = null;
        depthSrv->GetResource(&resource);
        if(resource == null)
            return null;

        try
        {
            if((nint)resource == _stencilResource)
                return _stencilSrv;

            if(_stencilSrv != null) { _stencilSrv->Release(); _stencilSrv = null; }
            _stencilResource = (nint)resource;

            D3D11_TEXTURE2D_DESC desc;
            ((ID3D11Texture2D*)resource)->GetDesc(&desc);

            DXGI_FORMAT stencilFormat = desc.Format switch
            {
                DXGI_FORMAT.DXGI_FORMAT_R24G8_TYPELESS => DXGI_FORMAT.DXGI_FORMAT_X24_TYPELESS_G8_UINT,
                DXGI_FORMAT.DXGI_FORMAT_R32G8X24_TYPELESS => DXGI_FORMAT.DXGI_FORMAT_X32_TYPELESS_G8X24_UINT,
                _ => DXGI_FORMAT.DXGI_FORMAT_UNKNOWN,
            };

            if(stencilFormat == DXGI_FORMAT.DXGI_FORMAT_UNKNOWN || desc.SampleDesc.Count > 1)
            {
                StencilInfo = $"no stencil in depth format {desc.Format}, samples {desc.SampleDesc.Count}";
                Brio.Log.Info($"[FlatBG] Stencil: {StencilInfo}.");
                return null;
            }

            var srvDesc = new D3D11_SHADER_RESOURCE_VIEW_DESC
            {
                Format = stencilFormat,
                ViewDimension = D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_TEXTURE2D,
            };
            srvDesc.Texture2D.MipLevels = 1;

            ID3D11ShaderResourceView* srv;
            if(_device->CreateShaderResourceView(resource, &srvDesc, &srv).FAILED)
            {
                StencilInfo = $"couldn't read stencil (format {desc.Format})";
                Brio.Log.Info($"[FlatBG] Stencil: {StencilInfo}.");
                return null;
            }

            _stencilSrv = srv;
            StencilInfo = $"depth format {desc.Format}";
            Brio.Log.Info($"[FlatBG] Stencil available ({StencilInfo}, {desc.Width}x{desc.Height}).");
            return _stencilSrv;
        }
        finally
        {
            resource->Release();
        }
    }

    private bool EnsureSceneCopy(D3D11_TEXTURE2D_DESC rtDesc)
    {
        if(_sceneCopy != null && _sceneW == rtDesc.Width && _sceneH == rtDesc.Height && _sceneFormat == (int)rtDesc.Format)
            return true;

        ReleaseSceneCopy();

        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = rtDesc.Width,
            Height = rtDesc.Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = rtDesc.Format,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
            Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE,
        };

        ID3D11Texture2D* texture;
        if(_device->CreateTexture2D(&desc, null, &texture).FAILED)
        {
            Status = $"Couldn't copy the screen (format {rtDesc.Format}).";
            return false;
        }

        var srvDesc = new D3D11_SHADER_RESOURCE_VIEW_DESC
        {
            Format = TypedFormat(rtDesc.Format),
            ViewDimension = D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_TEXTURE2D,
        };
        srvDesc.Texture2D.MipLevels = 1;

        ID3D11ShaderResourceView* srv;
        if(_device->CreateShaderResourceView((ID3D11Resource*)texture, &srvDesc, &srv).FAILED)
        {
            texture->Release();
            Status = $"Couldn't read the screen copy (format {rtDesc.Format}).";
            return false;
        }

        _sceneCopy = texture;
        _sceneCopySrv = srv;
        _sceneW = rtDesc.Width;
        _sceneH = rtDesc.Height;
        _sceneFormat = (int)rtDesc.Format;
        return true;
    }

    private static DXGI_FORMAT TypedFormat(DXGI_FORMAT format) => format switch
    {
        DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_TYPELESS => DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM,
        DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_TYPELESS => DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
        DXGI_FORMAT.DXGI_FORMAT_R10G10B10A2_TYPELESS => DXGI_FORMAT.DXGI_FORMAT_R10G10B10A2_UNORM,
        DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_TYPELESS => DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT,
        _ => format,
    };

    private void ReleaseSceneCopy()
    {
        if(_sceneCopySrv != null) { _sceneCopySrv->Release(); _sceneCopySrv = null; }
        if(_sceneCopy != null) { _sceneCopy->Release(); _sceneCopy = null; }
    }

    /// <summary>Lets you try again after changing a troubleshooting option.</summary>
    public void Retry()
    {
        _initFailed = false;
        _hasLoggedDepth = false;
        Status = "Retrying...";
    }

    public void Dispose()
    {
        _pluginInterface.UiBuilder.Draw -= OnDraw;

        EndClip();
        ReleaseClip();
        Clips.ShutterSound.Stop();
        // Turned off or reloaded in the middle of a screenshot: put the HUD, size and freeze back now.
        if(IsCapturing || s_retrySoon)
        {
            try
            {
                s_retrySoon = false;
                CaptureRequested = false;
                CaptureOverrideLinear = null;
                CustomResolutionLink.Restore();
                global::Brio.Game.GPose.GameWindowHider.CaptureHideAll = false;
                UnfreezeAfterCapture();
                global::Brio.Game.Core.PosingQualityService.Instance?.FullQualityForScreenshot(false);
                if(FlatBackgroundService.Instance is { } flat)
                {
                    if(s_restoreEnabled.HasValue) flat.Settings.Enabled = s_restoreEnabled.Value;
                    if(s_restoreExact.HasValue) flat.Settings.ExactColor = s_restoreExact.Value;
                }
                s_restoreEnabled = null;
                s_restoreExact = null;
                s_finished = true;
            }
            catch(Exception ex)
            {
                Brio.Log.Warning(ex, "[BillyBrio] Couldn't tidy up a screenshot on shutdown.");
            }
        }

        ReleaseSceneCopy();
        if(_stencilSrv != null) _stencilSrv->Release();
        _stencilSrv = null;
        if(_rasterizer != null) _rasterizer->Release();
        if(_blend != null) _blend->Release();
        _blend = null;
        if(_psMeasure != null) _psMeasure->Release();
        if(_psMatte != null) _psMatte->Release();
        _psMatte = null;
        if(_psAccum != null) _psAccum->Release();
        _psAccum = null;
        if(_psPhase != null) _psPhase->Release();
        _psPhase = null;
        if(_psFingerprint != null) _psFingerprint->Release();
        _psFingerprint = null;
        if(_psOpaque != null) _psOpaque->Release();
        _psOpaque = null;
        ReleaseGpuTiming();
        if(_psTile != null) _psTile->Release();
        if(_psDilate != null) _psDilate->Release();
        if(_psBlock4 != null) _psBlock4->Release();
        if(_psMeasureCell != null) _psMeasureCell->Release();
        if(_psEdgeCell != null) _psEdgeCell->Release();
        _psEdgeCell = null;
        if(_psProbe != null) _psProbe->Release();
        if(_psClean != null) _psClean->Release();
        _psTile = null; _psDilate = null; _psBlock4 = null; _psMeasureCell = null; _psProbe = null; _psClean = null;
        ReleaseTiles();
        ReleaseFloor();
        ReleaseStudio();
        ReleasePic(ref _measureCells);
        ReleaseFingerprint();
        if(_blendAdd != null) _blendAdd->Release();
        _blendAdd = null;
        ReleaseCaptureTextures();
        if(_measureRtv != null) _measureRtv->Release();
        if(_measureTex != null) _measureTex->Release();
        if(_measureStaging0 != null) _measureStaging0->Release();
        if(_measureStaging1 != null) _measureStaging1->Release();
        _psMeasure = null; _measureRtv = null; _measureTex = null; _measureStaging0 = null; _measureStaging1 = null;
        if(_sampler != null) _sampler->Release();
        if(_cb != null) _cb->Release();
        if(_ps != null) _ps->Release();
        if(_vs != null) _vs->Release();
        if(_context != null) _context->Release();
        if(_device != null) _device->Release();
        _rasterizer = null; _sampler = null; _cb = null; _ps = null; _vs = null; _context = null; _device = null;

        if(Instance == this)
            Instance = null;
    }
}

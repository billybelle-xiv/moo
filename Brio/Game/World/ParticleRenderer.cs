using Brio.Config;
using Brio.Core;
using Brio.Entities;
using Brio.Entities.Core;
using Dalamud.Bindings.ImGui;
using Dalamud.Plugin;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using TerraFX.Interop.DirectX;
using KernelTexture = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Texture;

namespace Brio.Game.World;

/// <summary>
/// BillyBrio particles: snow, petals, sparkles and so on, really placed in the 3D scene. Each one has a
/// spot in the world, so they go behind and in front of characters (checked against the game's depth) and
/// move past properly when the camera does.
///
/// Everything is worked out on the graphics card from each particle's number, so nothing is stored.
/// Each particle lives in a box that's just big enough to cover the picture at its distance and wraps
/// around in it: the picture always has about the same amount, at any zoom.
///
/// Drawn on the finished picture before the game's windows and ReShade (like the background bloom).
/// With BillyDrop on, drawn right after BillyDrop's own pass instead, which would paint over them.
/// </summary>
public unsafe partial class ParticleRenderer : IDisposable
{
    // No double quotes in here (it's inside a C# verbatim string).
    private const string ShaderSource = @"
cbuffer Particles : register(b0)
{
    float4 Cam;      // camera position, clock
    float4 CamRight; // right, projection x
    float4 CamUp;    // up, projection y
    float4 CamFwd;   // forward, fade
    float4 Proj;     // M33, M34, M43, M44: turns depth into metres
    float4 Screen;   // width, height, pixel scale, 1 = character marks available
    float4 DepthUv;  // used part of the depth picture (x, y), its size (x, y)
    float4 Drift;    // how far everything has moved, box size per metre
    float4 Flow;     // which way they move on screen (x, y), streak length, tumbling
    float4 Place;    // distance layout was made for, real distance, depth behind, share in front
    float4 Look;     // size, variety, softness, opacity
    float4 Fx;       // blur, glow, twinkle, spin
    float4 Mode;     // sway (metres), additive, scene light, shape
    float4 Color1;   // rgb, random starting turn (radians)
    float4 Color2;   // rgb, brightness
    float4 Misc;     // seed, number of faces, backdrop distance (0 = none), farthest character
    float4 Upright;  // screen direction that is up (x, y), projection offset (x, y)
    float4 Source;   // spot they come from, seen from the camera (world directions), how they spawn
    float4 Burst;    // strength, spread, how much they come in waves, picture height at your character (metres)
    float4 Body;     // middle of your character seen from the camera, sideways wind
    float4 Extra;    // floor height seen from the camera, show the ones in front, show the ones behind, 1 = characters don't cut them out
    float4 Purse;    // how many kinds of coins, clip loop: how far they've changed over, 1 = these go out, 2 = these come in, size of the groups + how close together (0 = on their own)
    float4 Faces[8]; // x, y, radius (pixels), distance
    float4 Still;    // the distance sizes are meant for, places along a clip's camera move (0 = not a clip, -1 = hung up around Path[0], w = how far)
    float4 RefCam;   // the camera fireworks are placed for: where it was when the clip began. w = 1: a burst with its own spot in the world
    float4 RefRight; // right, projection x
    float4 RefUp;    // up, projection y
    float4 RefFwd;
    float4 Path[32]; // along the camera's move: where it is, which way it looks
    float4 Coat;     // what's on your characters (0 nothing, 1 mud, 2 frost, 3 water, 4 blood, 5 slime, 6 sweat), how much, how far it reaches, pattern size
    float4 Coat1;    // rgb, how wet it is
    float4 Coat2;    // rgb, how much on hair, head and ears
    float4 Ring;     // magic circle: its middle seen from the camera, radius (0 = none)
    float4 RingLook; // rgb, strength
    float4 Wanted;   // draw the coat, the circle in front, the circle behind, ice on the lens
    float4 Bodies;   // how many characters, how soaked the cloth around mud is, shine, 1 = the light of the picture is known
    float4 Goo;      // how runny it is, how many props, how much dirt and grit is in it
    float4 On[2];    // per character: 0 = stays clean, otherwise a number of its own for its splats
    float4 Boxes[24]; // 8 props, 3 each: middle (w = 1: the game marks it like a character), half its size (w = its lowest point), how it's turned the other way
    float4 FaceAt[8]; // per character: the middle of the face, and how big it is (below 0: it can get dirty)
    float4 Bones[576]; // 8 characters x 24 bones, 3 each: from (w = how far out on the body, 100 = hands and feet, plus how high up on it, 0 to 0.9), to (w = the same), how it's turned.
};

Texture2D Tex0 : register(t0);              // vertex: scene light. pixel: depth (or the picture, for the light map)
Texture2D<uint2> StencilTex : register(t1);
Texture2D LightTex : register(t2);          // pixel: scene light
StructuredBuffer<uint> Order : register(t3); // vertex: far ones first
Texture2DArray Surface : register(t4);      // leaves, petals and crystals: color and relief, two layers each
Texture2DArray Coins : register(t6);        // four layers per coin: front, its relief, back, its relief
Texture2D Mirror : register(t5);            // pixel: a small sharp copy of the picture, for water
SamplerState Clamped : register(s0);
SamplerState Fine : register(s1);

struct PIn
{
    float4 pos : SV_Position;
    float2 q : TEXCOORD0;                           // place in the shape: 1 = its radius
    nointerpolation float4 tint : TEXCOORD1;        // rgb, opacity
    nointerpolation float4 info : TEXCOORD2;        // distance, blurriness, smallest edge, quad reach
    nointerpolation float4 rnd : TEXCOORD3;         // random numbers, w = facing (tumbling)
};

uint3 Scramble(uint3 v)
{
    v = v * 1664525u + 1013904223u;
    v.x += v.y * v.z; v.y += v.z * v.x; v.z += v.x * v.y;
    v ^= v >> 16u;
    v.x += v.y * v.z; v.y += v.z * v.x; v.z += v.x * v.y;
    return v;
}

float3 Rand(uint id, uint n)
{
    uint3 r = Scramble(uint3(id, n, (uint)Misc.x));
    return float3(r >> 8u) / 16777216.0;
}

float2 Turn(float2 v, float a)
{
    float s = sin(a), c = cos(a);
    return float2(v.x * c - v.y * s, v.x * s + v.y * c);
}

struct Spot
{
    float3 rel;    // from the camera
    float3 vel;    // metres per second (bursts)
    float2 px;
    float z, alpha, r, R, blurred, age;
    float3 a, b, c, e;
};

float3 ToScreen(float3 rel)
{
    float z = dot(rel, CamFwd.xyz);
    float2 ndc = float2(dot(rel, CamRight.xyz) * CamRight.w, dot(rel, CamUp.xyz) * CamUp.w) / max(z, 0.001) + Upright.zw;
    return float3(float2(ndc.x * 0.5 + 0.5, 0.5 - ndc.y * 0.5) * Screen.xy, z);
}

// Where a particle is, how big, and how see-through. False: not in the picture.
// Which way the wind blows, in the world.
float3 Wind3() { return float3(Still.z, 0, Still.w) * Body.w; }

// A butterfly's lazy, bobbing way around your character.
float3 Flutter(float t, float3 a, float3 b)
{
    float ang = a.x * 6.2831853 + t * (0.22 + 0.22 * a.y) * (b.x > 0.5 ? 1.0 : -1.0) + 0.7 * sin(t * 0.43 + b.y * 6.0);
    float wide = Burst.w * 0.34 * Burst.y * (0.65 + 0.5 * a.z + 0.25 * sin(t * 0.31 + b.z * 6.0));
    float high = Burst.w * (0.55 * (b.z - 0.35) + 0.10 * sin(t * 0.7 + a.x * 9.0) + 0.018 * sin(t * 5.0 + a.y * 9.0));
    return Body.xyz + float3(cos(ang) * wide, high, sin(ang) * wide);
}

// At the end of a looping clip the particles are swapped, one after the other, for the ones it begins with.
float ChangeOver(uint id)
{
    if (Purse.z < 0.5)
        return 1.0;
    float turn = Rand(id, 77u).x * 0.72;
    float g = smoothstep(turn, turn + 0.28, Purse.y);
    return Purse.z < 1.5 ? 1.0 - g : g;
}

// How far the seeds of a dandelion puff reach, in metres.
float PuffSize() { return 3.0 * Look.x * Screen.z * Still.x * 2.0 / (abs(CamUp.w) * Screen.y); }

bool Find(uint id, out Spot o)
{
    o = (Spot)0;
    o.a = Rand(id, 1u); o.b = Rand(id, 2u); o.c = Rand(id, 3u); o.e = Rand(id, 4u);
    float3 a = o.a, b = o.b, c = o.c, e = o.e;
    float t = Cam.w;
    int shape = (int)(Mode.w + 0.5);
    int way = (int)(Source.w + 0.5);
    float3 ph = c * 6.2831853;
    float alpha = 1.0;
    float3 rel;

    if (way == 0) // everywhere
    {
        // How far from the camera it lives.
        // Close together: little groups that share a spot, a depth and a speed.
        float near = frac(Purse.w);
        float3 own = b;
        if (near > 0.0)
        {
            uint group = id / (uint)max(Purse.w, 1.0) + 70000u;
            a = Rand(group, 1u);
            b = Rand(group, 2u);
        }
        bool front = a.x < Place.w;
        float d = front ? Place.x * lerp(0.92, 0.1, pow(a.y, 1.3)) : Place.x + 0.25 + Place.z * pow(a.y, 0.8);
        // Flying around: its box reaches from right behind the camera to twice as far away, so you can go all the way up to it and past it.
        bool free = abs(Still.y) < 0.5, hung = Still.y < -0.5;
        if (free)
            d *= front ? 0.55 : 0.62;

        // Its place in the world, wrapped into its box around that spot.
        float box = d * Drift.w;
        float speed = 0.65 + 0.7 * a.z;
        float3 rate = 0.5 + e * 0.9;
        float3 sway = Mode.x * float3(sin(t * rate.x + ph.x), 0.35 * sin(t * rate.y + ph.y), cos(t * rate.z + ph.z));
        // In a clip each one belongs to a place along the camera's move and stays there: the camera travels past it.
        float3 from = Cam.xyz, ahead0 = CamFwd.xyz;
        if (Still.y > 0.5)
        {
            uint stop = min((uint)(Rand(near > 0.0 ? id / (uint)max(Purse.w, 1.0) + 70000u : id, 31u).x * Still.y), (uint)Still.y - 1u);
            from = Path[stop * 2u].xyz;
            ahead0 = Path[stop * 2u + 1u].xyz;
        }
        float3 local;
        if (hung)
        {
            // Around your character, wherever the camera goes. Only the wind and the fall ever carry one to the other side.
            box = Path[0].w * lerp(0.4, 1.0, a.y);
            float3 room3 = float3(2.0, 1.2, 2.0) * box, middle = Path[0].xyz + float3(0, box * 0.35, 0);
            local = frac((b * room3 + Drift.xyz * speed - middle) / room3 + 0.5) - 0.5;
            float3 away = abs(local) * 2.0;
            alpha = 1.0 - smoothstep(0.985, 1.0, max(away.x, max(away.y, away.z)));
            rel = local * room3 + sway + middle - Cam.xyz;
        }
        else
        {
            local = b * box + Drift.xyz * speed + sway - (from + ahead0 * d);
            local = (frac(local / box + 0.5) - 0.5) * box;
            float3 away = abs(local) / (box * 0.5);
            alpha = 1.0 - smoothstep(0.84, 1.0, max(away.x, max(away.y, away.z)));
            rel = local + ahead0 * d + (from - Cam.xyz);
        }
        if (near > 0.0)
        {
            // Round and fuller in the middle, never the same size twice.
            float3 to = own * 2.0 - 1.0;
            float room = 3.0 * Look.x * Screen.z * Still.x * 2.0 / (abs(CamUp.w) * Screen.y); // big ones need their own space
            rel += to * (0.35 + 0.65 * dot(to, to) / 3.0) * max((free ? d * 1.35 : box) * lerp(0.17, 0.022, sqrt(near)), room * 2.6) * (0.7 + 0.6 * a.z);
        }
        if (shape == 20) // lightning keeps flickering here too
        {
            o.age = frac(t * 5.0 * (0.7 + 0.6 * o.a.x) + o.a.y * 7.0);
            alpha *= step(o.age, 0.62) * (0.55 + 0.45 * step(0.35, frac(o.age * 5.0 + own.x)));
        }
        // New ones come in far away, where they're smallest.
        if (free)
            alpha *= 1.0 - smoothstep(1.7, 2.1, dot(local + ahead0 * d, ahead0) / d);
        // All of them behind, or all in front: then none may be on the other side.
        float side = dot(rel, CamFwd.xyz) / Place.y;
        if (!hung && (Place.w <= 0.0 || Place.w >= 1.0))
            alpha *= front ? 1.0 - smoothstep(0.94, 1.0, side) : smoothstep(0.97, 1.03, side);
        else
            alpha *= hung ? smoothstep(0.02, 0.05, side) : smoothstep(0.05, 0.12, side); // the camera flies through them
    }
    else if (way == 1) // bursting out of a spot, then flying on their own
    {
        float life = shape == 19 ? 0.9 : shape == 21 ? 5.0 : shape == 38 ? 7.0 : 1.7;
        float wave = floor(a.z * 3.0);
        float when = lerp(a.z, (wave + 0.16 * c.x * c.x) / 3.0, saturate(Burst.z));
        float turn = t / life + when;
        float age = frac(turn);
        uint n = (uint)(floor(turn) + 64.0) + 16u;
        float3 k = Rand(id, n), q = Rand(id, n + 4096u);
        float punch = lerp(1.0, 0.55 + 0.75 * Rand((uint)wave + 7u, n).x, saturate(Burst.z)); // every wave is different
        float3 level = float3(1, 0, 0), ahead = float3(0, 0, -1); // the same way in the world, wherever the camera is
        float turnTo = k.x * 6.2831853;
        float open = sqrt(k.y) * Burst.y;
        float3 dir = normalize(float3(0, 1, 0) + (level * cos(turnTo) + ahead * sin(turnTo) * 0.7) * open);
        if (shape == 38) // seeds leave the way the wind goes
            dir = normalize(dir * 0.55 + float3(Still.z, 0, Still.w) * (Body.w < 0.0 ? -1.0 : 1.0));
        float sec = age * life * (shape == 19 ? 0.55 + 0.9 * q.z : 1.0);
        float slow = shape == 19 ? 1.3 : 0.35; // air
        float push = Burst.x * Burst.w * (0.35 + 0.95 * q.x) * punch;
        float gone = (1.0 - exp(-slow * sec)) / slow;
        float3 pull = float3(0, -Flow.w, 0);
        float3 start = (level * (q.y - 0.5) + ahead * (q.z - 0.5) * 0.6) * Burst.w * 0.35 * Burst.y;
        if (shape == 38) // off the edge of the puff
            start = normalize(dir + (q - 0.5) * 1.6) * PuffSize();
        float3 wander = shape == 38 ? Mode.x * 2.0 * float3(sin(sec * 0.9 + ph.x), sin(sec * 1.2 + ph.y), cos(sec * 1.1 + ph.z)) * age : Mode.x * 3.0 * float3(sin(sec * 7.0 + ph.x), sin(sec * 9.0 + ph.y), cos(sec * 8.0 + ph.z)) * age;
        rel = Source.xyz + start + dir * push * gone + pull * 0.5 * sec * sec + Wind3() * sec + wander;
        o.vel = dir * push * exp(-slow * sec) + pull * sec + Wind3()
              + Mode.x * 3.0 * age * float3(7.0 * cos(sec * 7.0 + ph.x), 9.0 * cos(sec * 9.0 + ph.y), -8.0 * sin(sec * 8.0 + ph.z));
        o.age = age;
        alpha = smoothstep(0.0, 0.03, age) * (1.0 - smoothstep(0.6, 1.0, age));
    }
    else if (way == 3) // swirling up around your character in ribbons
    {
        float go = frac(-t * Flow.w / max(Burst.w, 0.01) * 0.30 + a.x);
        float arm = floor(a.y * 3.0);
        float ang = go * 13.0 + arm * 2.0943951 - t * 0.5 * max(Burst.x, 0.0) + (c.x - 0.5) * 0.5;
        float wide = Burst.w * 0.34 * Burst.y * (0.45 + 0.55 * sin(3.14159 * saturate(go * 1.05))) + (c.y - 0.5) * Burst.w * 0.07;
        float3 level = float3(1, 0, 0), ahead = float3(0, 0, -1);
        rel = Body.xyz + (level * cos(ang) + ahead * sin(ang)) * wide + float3(0, (go - 0.5) * Burst.w * 1.25 + (c.z - 0.5) * Burst.w * 0.05, 0);
        rel += Mode.x * float3(sin(t + ph.x), sin(t * 0.8 + ph.y), cos(t + ph.z));
        o.age = go;
        alpha = smoothstep(0.0, 0.12, go) * (1.0 - smoothstep(0.8, 1.0, go));
    }
    else if (way == 4) // lying along the floor
    {
        float box = max(Burst.w * 2.4, 3.0) * max(Burst.y, 0.1);
        float2 flat2 = float2(b.x, b.z) * box + Drift.xz * (0.6 + 0.8 * a.z) - (Cam.xz + Body.xz);
        flat2 = (frac(flat2 / box + 0.5) - 0.5) * box;
        rel = float3(Body.x + flat2.x, Extra.x + Burst.w * 0.16 * max(Burst.x, 0.0) * a.y * a.y, Body.z + flat2.y);
        if (shape == 21 && Flow.w < 0.0) // steam: every puff leaves the floor, climbs, and thins out
        {
            o.age = frac(a.z - t * Flow.w * (0.75 + 0.5 * c.x) * 0.22 / max(Burst.w, 0.01));
            rel.y = Extra.x + Burst.w * 1.05 * max(Burst.x, 0.05) * o.age * (0.6 + 0.4 * c.y);
            rel.xz += float2(sin(o.age * 4.0 + ph.x), cos(o.age * 3.4 + ph.z)) * Burst.w * 0.07 * o.age;
        }
        rel += Mode.x * float3(sin(t * 0.5 + ph.x), 0.2 * sin(t * 0.4 + ph.y), cos(t * 0.5 + ph.z));
        alpha = 1.0 - smoothstep(0.55, 1.0, length(flat2) / (box * 0.5));
        if (shape == 21 && Flow.w < 0.0)
            alpha *= smoothstep(0.0, 0.16, o.age) * pow(1.0 - o.age, 1.1);
    }
    else if (way == 5) // on the camera's lens
    {
        float turn = t / (7.0 + 9.0 * a.z) + a.y;
        uint n = (uint)(floor(turn) + 64.0) + 16u;
        o.age = frac(turn);
        float3 k = Rand(id, n);
        o.e = Rand(id, n + 4096u);
        float2 down = float2(-Upright.x, -Upright.y);
        // Some let go and run down a bit.
        float run = k.z > 0.62 ? smoothstep(0.55, 0.9, o.age) * (0.1 + 0.5 * o.b.z) * saturate(Burst.x) : 0.0;
        float2 ndc = (k.xy * 2.0 - 1.0) * 1.04 + down * run;
        rel = (CamFwd.xyz + CamRight.xyz * ndc.x / CamRight.w + CamUp.xyz * ndc.y / CamUp.w) * Place.y * 0.08;
        alpha = smoothstep(0.0, 0.015, o.age) * (1.0 - smoothstep(0.9, 1.0, o.age));
    }
    else if (way == 6) // fireworks in the sky behind you
    {
        uint shell = id / 150u;
        float3 one = Rand(shell + 90000u, 5u);
        float turn = t / 3.4 + one.x;
        uint n = (uint)(floor(turn) + 64.0) + 16u;
        float sec = frac(turn) * 3.4;
        float3 k = Rand(shell + 90000u, n), q = Rand(shell + 90000u, n + 4096u);
        float away = Place.x + max(Place.z, 1.0) * (0.8 + 0.5 * k.z);
        float view = Burst.w * away / Place.x;       // picture height out there
        float2 ndc = float2((k.x * 2.0 - 1.0) * 0.85, lerp(0.15, 0.88, k.y));
        float3 up3 = RefRight.xyz * Upright.x + RefUp.xyz * Upright.y;
        float3 right3 = RefRight.xyz * Upright.y - RefUp.xyz * Upright.x;
        float2 extent = float2(abs(Upright.y) / abs(RefRight.w) + abs(Upright.x) / abs(RefUp.w), abs(Upright.x) / abs(RefRight.w) + abs(Upright.y) / abs(RefUp.w));
        float ct = b.x * 2.0 - 1.0, st = sqrt(saturate(1.0 - ct * ct)), az = b.y * 6.2831853;
        float3 dir = float3(st * cos(az), ct, st * sin(az)) * (q.x > 0.7 ? 0.86 + 0.14 * b.z : pow(b.z, 0.33));
        float slow = 1.9;
        float big = view * 0.52 * max(Burst.y, 0.05) * (0.6 + 0.6 * q.y);
        float3 pull = float3(0, -view * 0.045, 0);
        rel = RefCam.xyz - Cam.xyz + RefFwd.xyz * away + right3 * ndc.x * extent.x * away + up3 * ndc.y * extent.y * away
            + dir * big * (1.0 - exp(-slow * sec)) + pull * sec * sec;
        o.vel = dir * big * slow * exp(-slow * sec) + pull * 2.0 * sec;
        o.age = saturate(sec / 2.3);
        o.a = float3(q.z, k.x, k.y); // the shell's color
        alpha = step(sec, 2.3) * smoothstep(0.0, 0.03, sec) * (1.0 - smoothstep(0.45, 1.0, o.age * (0.8 + 0.35 * c.y)));
        alpha *= lerp(1.0, 0.35 + 0.65 * step(0.45, frac(t * 9.0 + c.x * 7.0)), smoothstep(0.4, 0.8, o.age));
    }
    else if (shape == 26) // butterflies keep flying around you
    {
        rel = Flutter(t * (0.6 + 0.4 * Fx.w), a, b);
        o.vel = (Flutter(t * (0.6 + 0.4 * Fx.w) + 0.05, a, b) - rel) * 20.0;
    }
    else if (shape == 41) // wisps: a light flying around you, and its tail where it just was
    {
        uint wisp = id / 32u + 50000u;
        float back = float(id % 32u) / 31.0;
        a = Rand(wisp, 1u); b = Rand(wisp, 2u); c = Rand(wisp, 3u); e = Rand(wisp, 4u);
        rel = Flutter((t - back * 0.85) * 2.2, a, b) + float3(0, back * back * 0.05 * Burst.w * sin(t * 3.0 + a.y * 9.0 + back * 5.0), 0);
        rel += (o.b - 0.5) * Burst.w * 0.012 * back;
        o.vel = Flutter((t - back * 0.85 + 0.0274) * 2.2, a, b) - Flutter((t - back * 0.85) * 2.2, a, b);
        o.c = c; o.e = e;
        o.age = back;
        alpha = pow(1.0 - back, 1.6) * (id % 32u == 0u ? 1.0 : 0.55);
    }
    else // around your character
    {
        float rate = shape == 20 ? 5.0 : 0.35;
        float turn = t * rate * (0.7 + 0.6 * a.x) + a.y * 7.0;
        uint n = (uint)(floor(turn) + 64.0) + 16u;
        float3 k = Rand(id, n);
        o.b = Rand(id, n + 4096u);
        o.age = frac(turn);
        float ang = k.x * 6.2831853;
        float wide = Burst.w * 0.30 * Burst.y * (0.55 + 0.6 * k.z);
        rel = Body.xyz + float3(cos(ang), 0, sin(ang)) * wide + float3(0, (k.y - 0.5) * Burst.w * 0.95 * max(Burst.y, 0.4), 0);
        rel += Mode.x * float3(sin(t + ph.x), sin(t * 0.8 + ph.y), cos(t + ph.z)) * (shape == 20 ? 0.0 : 1.0);
        alpha = shape == 20 ? step(o.age, 0.62) * (0.55 + 0.45 * step(0.35, frac(o.age * 5.0 + k.x)))
                            : smoothstep(0.0, 0.2, o.age) * (1.0 - smoothstep(0.75, 1.0, o.age));
    }

    float3 at = ToScreen(rel);
    float z = at.z;
    if (z < Place.y * 0.05 || alpha <= 0)
        return false;

    // Size: closer = bigger, and a few much bigger than the rest.
    float vary = lerp(1.0, 0.35 + 1.9 * pow(e.x, 2.2), Look.y);
    float closer = way == 5 || way == 6 ? 1.0 : Still.x / z;
    // Only the ones in front, or only the ones behind.
    if (z < Place.y ? Extra.y < 0.5 : Extra.z < 0.5)
        return false;
    bool fixed3 = way == 0 && Still.y < -0.5 || way == 1 && RefCam.w > 0.5;
    float r = 3.0 * Look.x * vary * Screen.z * pow(closer, fixed3 ? 1.0 : 0.85);
    if (way == 0) // big ones melt away before they'd fill the picture as you pass them
    {
        float most = max((fixed3 ? 0.36 : 0.13) * min(Screen.x, Screen.y), (fixed3 ? 0.0 : 5.0) * Look.x * vary * Screen.z);
        alpha *= 1.0 - smoothstep(most, most * 1.8, r);
    }
    if (shape == 41 && way == 2) // the tail gets thinner
        r *= lerp(1.0, 0.25, o.age) * (id % 32u == 0u ? 1.0 : 0.66);
    if (shape == 39 && way != 5) // mud: mostly little drops, now and then a real clod
        r *= 0.45 + 1.5 * pow(e.z, 5.0);
    if (shape == 21) // smoke spreads out as it goes
        r *= way == 1 ? 0.22 + 2.4 * pow(o.age, 0.8) : way == 4 && Flow.w < 0.0 ? 0.55 + 0.9 * o.age : 1.0;
    if (shape == 22 && id % 3u == 0u) // specks floating in the water
    {
        r *= 0.22;
        alpha *= 0.55;
    }
    if (shape == 18 && e.z < 0.16) // fine mist between the drops
    {
        r *= 11.0;
        alpha *= 0.17;
    }
    // Out of focus: a lot right by the lens, a little far behind.
    float blur = Fx.x * Screen.z * (9.0 * clamp(closer - 1.6, 0.0, 6.0) + 1.0 * saturate((z - Place.y) / 12.0) * (way == 6 ? 0.0 : 1.0));
    float R = sqrt(r * r + blur * blur);
    o.blurred = blur / max(R, 0.001);
    alpha *= max(0.2, pow(r / max(R, 0.001), 0.9));
    if (R < 0.75)
    {
        alpha *= R / 0.75;
        R = 0.75;
    }
    R = min(R, Screen.y * (shape == 21 || fixed3 ? 0.7 : 0.3));

    alpha *= Look.w * (0.62 + 0.38 * e.y) * CamFwd.w;
    float blink = 0.5 + 0.5 * sin(t * (1.6 + 3.2 * c.x) + ph.y);
    alpha *= lerp(1.0, 0.08 + 1.1 * blink * blink * blink, Fx.z);

    // Faces stay clear of anything in front of them.
    float reach = R * (shape == 20 ? 0.6 : 1.0);
    [loop] for (int f = 0; f < (int)Misc.y; f++)
    {
        float4 face = Faces[f];
        if (z < face.w + 0.12)
            alpha *= smoothstep(0.85, 1.15, length(at.xy - face.xy) / (face.z + reach));
    }
    alpha *= ChangeOver(id);
    if (alpha <= 0.002)
        return false;
    // Well outside the picture.
    float2 out2 = max(-at.xy, at.xy - Screen.xy);
    if (max(out2.x, out2.y) > R * 4.0 + Screen.y * 0.15 && shape != 21)
        return false;

    o.rel = rel;
    o.px = at.xy;
    o.z = z;
    o.alpha = alpha;
    o.r = r;
    o.R = R;
    return true;
}

// The brightness and color of the picture around a spot. Above 1 (w) it only shows where it's lit.
float4 SceneTint(float2 px)
{
    float3 lit = Tex0.SampleLevel(Clamped, px / Screen.xy, 0).rgb;
    float amb = max(lit.r, max(lit.g, lit.b));
    float3 hue = lit / max(amb, 0.03);
    float3 light = clamp(0.74 + 0.5 * amb, 0.0, 1.0) * lerp(float3(1, 1, 1), hue, 0.4 * saturate(amb * 4.0));
    return float4(lerp(float3(1, 1, 1), light, saturate(Mode.z)), lerp(1.0, saturate(amb * 1.6), saturate(Mode.z - 1.0)));
}

PIn VSParticle(uint vid : SV_VertexID, uint nr : SV_InstanceID)
{
    PIn o;
    o.pos = float4(-2, -2, 0, 1);
    o.q = 0;
    o.tint = 0;
    o.info = 0;
    o.rnd = 0;

    static const float2 corners[6] = { float2(-1, -1), float2(1, -1), float2(-1, 1), float2(-1, 1), float2(1, -1), float2(1, 1) };
    float t = Cam.w;
    uint id = Order[nr];
    if ((int)(Mode.w + 0.5) == 22 && id < 16u) // light falling through the water: tall soft beams from the top
    {
        float3 f = Rand(id, 1u), g = Rand(id, 2u);
        float z = Place.y * (f.z < 0.3 ? 0.6 + 0.3 * g.x : 1.15 + 1.6 * g.x);
        if (z < Place.y ? Extra.y < 0.5 : Extra.z < 0.5)
            return o;
        float2 rayUp = Turn(Upright.xy, -0.20 + 0.10 * (g.y - 0.5));
        float2 rayRight = float2(rayUp.y, -rayUp.x);
        float2 halfs = float2(abs(Upright.y) * Screen.x + abs(Upright.x) * Screen.y, abs(Upright.x) * Screen.x + abs(Upright.y) * Screen.y) * 0.5;
        float2 k2 = corners[vid];
        float2 at2 = float2(Screen.x, -Screen.y) * 0.5 + float2(Upright.y, -Upright.x) * (f.x * 2.6 - 1.1 + 0.05 * sin(t * 0.23 + g.z * 6.0)) * halfs.x
            + Upright.xy * halfs.y * 0.25 + rayRight * k2.x * halfs.y * (0.05 + 0.13 * f.y) + rayUp * k2.y * halfs.y * 1.05;
        o.pos = float4(at2.x / Screen.x * 2.0 - 1.0, 1.0 + at2.y / Screen.y * 2.0, 0.5, 1);
        o.q = k2;
        float wax = 0.5 + 0.5 * sin(t * (0.35 + 0.5 * g.z) + f.y * 20.0);
        o.tint = float4(Color1.rgb * Color2.w, Look.w * CamFwd.w * (0.10 + 0.24 * wax) * ChangeOver(id));
        o.info = float4(z, 0, 0.1, 1.0);
        o.rnd = float4(f.xy, g.x, 2.0);
        return o;
    }

    Spot s;
    if (!Find(id, s))
        return o;
    float3 c = s.c, e = s.e;
    float3 ph = c * 6.2831853;
    int shape = (int)(Mode.w + 0.5);
    float R = s.R;

    // Which way it's turned.
    float2 up = Upright.xy;
    float squash = 1.0, facing = 1.0;
    float stretch = 1.0;
    if (Source.w > 0.5 && Source.w < 1.5 && (shape == 18 || shape == 19 || shape == 5 || shape == 6 || shape == 39) || shape == 24)
    {
        // As long as the way it flies while the shutter is open.
        float2 way = ToScreen(s.rel + s.vel * 0.004).xy - s.px;
        float len = length(way);
        up = len > 0.0001 ? float2(way.x, -way.y) / len : up;
        stretch = 1.0 + min(len * Flow.z / R, 60.0) * (1.0 - 0.7 * s.blurred) * (shape == 39 ? 0.5 + 1.6 * Goo.x : 1.0);
        if (shape == 18 && e.z < 0.16)
            stretch = 1.0;
    }
    else if (shape == 20)
    {
        up = Turn(up, (s.b.x - 0.5) * 5.0);
    }
    else if (shape == 21)
    {
        up = Turn(up, c.y * 6.2831853 + (c.z - 0.5) * t * 0.35 * (0.3 + Fx.w));
    }
    else if (shape == 41 && Source.w > 1.5 && Source.w < 2.5)
    {
        float2 way = ToScreen(s.rel + s.vel).xy - s.px;
        float len = length(way);
        up = len > 0.0001 ? float2(way.x, -way.y) / len : up;
        stretch = s.age > 0.0 ? 1.0 + min(len * 1.1 / R, 30.0) : 1.0;
    }
    else if (shape == 23 || (shape == 39 && Source.w > 4.5 && Source.w < 5.5))
    {
        stretch = 1.0 + 0.35 * e.z;
    }
    else if (Flow.z > 0 && dot(Flow.xy, Flow.xy) > 0.01)
    {
        up = -Flow.xy;
        stretch = 1.0 + Flow.z * (shape == 5 ? 0.6 + 0.6 * e.z : e.z) * (1.0 - 0.6 * s.blurred);
    }
    else
    {
        up = shape == 40 ? Turn(up, 0.22 * sin(t * (0.4 + 0.5 * c.y) * max(Fx.w, 0.0) + ph.x)) : Turn(up, (c.y - 0.5) * 2.0 * Color1.w + (c.z - 0.5) * 2.0 * Fx.w * t * 1.4);
        if (shape == 40)
            squash = 0.72 + 0.28 * abs(cos(ph.z + t * Fx.w * 0.8)); // turning a little, always readable
        if (shape == 3 || shape == 4 || shape == 11)
        {
            facing = cos(ph.z + t * Fx.w * (0.9 + 1.4 * e.z));
            squash = max(abs(facing), 0.18);
        }
    }
    float2 right = float2(up.y, -up.x);
    if (stretch > 1.0) // a long streak: no part of it goes over a face
    {
        [loop] for (int f1 = 0; f1 < (int)Misc.y; f1++)
        {
            float4 clear1 = Faces[f1];
            float2 streak = float2(up.x, -up.y), to1 = clear1.xy - s.px;
            float2 off1 = to1 - streak * clamp(dot(to1, streak), -stretch * R, stretch * R);
            if (s.z < clear1.w + 0.12)
                s.alpha *= smoothstep(0.85, 1.15, length(off1) / (clear1.z + R));
        }
    }

    float soft = max(Look.z, 1.1 / R);
    float reach = 1.15 + 3.0 * (shape == 0 ? soft : soft * 0.35) + 0.4 * s.blurred + 2.2 * saturate(Fx.y * 3.0);
    if (shape == 20 || shape == 21)
        reach = 1.0;
    float2 k = corners[vid] * reach;
    float2 at = float2(s.px.x, -s.px.y) + (right * k.x * squash + up * k.y * stretch) * R;
    at.y = -at.y;
    o.pos = float4(at.x / Screen.x * 2.0 - 1.0, 1.0 - at.y / Screen.y * 2.0, 0.5, 1);
    o.q = k;

    // Color, picking up the light of the picture around it.
    float3 col = lerp(Color1.rgb, Color2.rgb, c.x);
    if (shape == 11) // confetti: every color
        col = lerp(col, 0.55 + 0.45 * cos(6.2831853 * (e.z + float3(0.0, 0.33, 0.67))), 0.55);
    float4 light = SceneTint(s.px);
    o.tint = float4(col * light.rgb * Color2.w, saturate(s.alpha * light.a));
    o.info = float4(s.z, s.blurred, soft, reach);
    o.rnd = float4(c, facing);
    if (shape == 18)
        o.rnd.w = e.z < 0.16 ? -1.0 : 1.0;
    else if (shape == 19)
        o.rnd.w = s.age;
    else if (shape == 20)
        o.rnd = float4(s.b, R);
    else if (shape == 21)
        o.rnd = float4(c.x, up, s.age);
    else if (shape == 22)
        o.rnd.w = id % 3u == 0u ? 1.0 : 0.0;
    else if (shape == 23 || shape == 39)
        o.rnd = float4(c.xy, up);
    else if (shape == 40)
        o.rnd.w = floor(e.y * 997.0);
    else if (shape == 41)
        o.rnd.w = Source.w > 1.5 && Source.w < 2.5 ? s.age : 0.0;
    else if (shape == 24)
    {
        // each firework has its own color, some with a second one in the middle
        float3 party = 0.55 + 0.45 * cos(6.2831853 * (s.a.x + float3(0.0, 0.33, 0.67)));
        col = lerp(s.a.y > 0.5 ? party : lerp(Color1.rgb, Color2.rgb, step(0.5, s.a.x)), Color2.rgb, s.a.z > 0.55 && s.b.z < 0.3 ? 1.0 : 0.0);
        o.tint.rgb = col * Color2.w;
        o.rnd.w = s.age;
    }
    return o;
}

float Segment(float2 p, float2 a, float2 b)
{
    float2 pa = p - a, ba = b - a;
    return length(pa - ba * saturate(dot(pa, ba) / dot(ba, ba)));
}

// An invented letter: a post with a few strokes on it.
float Glyph(float2 p, float seed)
{
    float d = Segment(p, float2(0, -0.82), float2(0, 0.82));
    [loop] for (int k = 0; k < 4; k++)
    {
        float3 h = frac(sin(float3(1.0, 2.3, 3.7) * (seed * 1.37 + k * 17.13 + 4.0)) * 43758.5453);
        if (k > 1 && h.x < 0.35)
            continue;
        float side = h.y > 0.5 ? 1.0 : -1.0;
        float from = floor(h.z * 4.999) * 0.41 - 0.82 + (side < 0.0 ? 0.21 : 0.0); // never the same on both sides: these aren't real letters
        float to = clamp(from + (frac(h.x * 7.3) > 0.5 ? 0.41 : -0.41) * (frac(h.y * 9.1) > 0.7 ? 2.0 : 1.0), -0.82, 0.82);
        d = min(d, Segment(p, float2(0, from), float2(side * 0.46, to)));
        if (k == 0)
            d = min(d, Segment(p, float2(side * 0.46, to), float2(side * 0.46, clamp(to + 0.41, -0.82, 0.82))));
    }
    float3 g = frac(sin(float3(5.1, 6.7, 8.9) * (seed + 2.0)) * 24634.63);
    if (g.x > 0.55)
        d = min(d, length(p - float2(g.y > 0.5 ? 0.34 : -0.34, g.z > 0.5 ? 0.62 : -0.62)) - 0.03);
    return d;
}

float Heart(float2 p)
{
    p = float2(abs(p.x), p.y + 0.95) / 1.75;
    if (p.y + p.x > 1.0)
        return (length(p - float2(0.25, 0.75)) - 0.35355) * 1.75;
    float2 m = p - 0.5 * max(p.x + p.y, 0.0);
    float2 n = p - float2(0, 1);
    return sqrt(min(dot(n, n), dot(m, m))) * sign(p.x - p.y) * 1.75;
}

float Star(float2 p)
{
    const float2 k1 = float2(0.809017, -0.587785);
    const float2 k2 = float2(-0.809017, -0.587785);
    p.x = abs(p.x);
    p -= 2.0 * max(dot(k1, p), 0.0) * k1;
    p -= 2.0 * max(dot(k2, p), 0.0) * k2;
    p.x = abs(p.x);
    p.y -= 1.0;
    float2 ba = 0.5 * float2(0.587785, 0.809017) - float2(0, 1);
    ba = float2(0.5 * 0.587785 * 1.05, 0.5 * 0.809017 * 1.05 - 1.0);
    float h = clamp(dot(p, ba) / dot(ba, ba), 0.0, 1.0);
    return length(p - ba * h) * sign(p.y * ba.x - p.x * ba.y);
}

float Crystal(float2 p)
{
    float l = length(p);
    float ang = atan2(p.y, p.x) + 6.2831853;
    float part = 1.0471975512;
    ang = abs(ang - part * floor(ang / part + 0.5));
    float2 q = l * float2(cos(ang), sin(ang));
    float s = Segment(q, float2(0, 0), float2(0.95, 0));
    s = min(s, Segment(q, float2(0.42, 0), float2(0.60, 0.31)));
    s = min(s, Segment(q, float2(0.68, 0), float2(0.80, 0.21)));
    return s - 0.052;
}

// 1 = nothing in front of it, 0 = hidden.
float Seen(float2 pos, float z, float hard)
{
    if (Extra.w > 0.5 && z >= Place.y)
        return 1.0;
    int2 at = int2(pos / Screen.xy * DepthUv.xy * DepthUv.zw);
    float depth = Tex0.Load(int3(at, 0)).r;
    float bottom = depth * Proj.y - Proj.x;
    float dist = abs(bottom) < 1e-9 ? 1e6 : abs((Proj.z - depth * Proj.w) / bottom);
    if (Misc.z > 0 && dist > Misc.z * 0.985)
        dist = 1e6; // BillyDrop's color: nothing is really there
    if (Screen.w > 0.5 && dist > Misc.w && (StencilTex.Load(int3(at, 0)).g & 8u) != 0)
        dist = Misc.w; // fine hair: marked as a character, but the depth only knows what's behind it
    return saturate((dist - z) * hard);
}

float Jag(float x, float seed)
{
    float n = floor(x), f = x - n;
    float2 h = frac(sin(float2(n, n + 1.0) * 127.1 + seed * 311.7) * 43758.5453);
    return lerp(h.x, h.y, f) - 0.5;
}

// How far sideways a lightning arc is at a height.
float Arc(float y, float seed)
{
    return 0.62 * Jag(y * 2.2 + 9.0, seed) + 0.30 * Jag(y * 5.5 + 20.0, seed + 1.7) + 0.15 * Jag(y * 13.0 + 40.0, seed + 3.1) + 0.06 * Jag(y * 31.0 + 70.0, seed + 5.3);
}

float ArcDistance(float2 p, float seed, float bias)
{
    float e = 0.012;
    float x = Arc(p.y, seed) + bias;
    float slope = (Arc(p.y + e, seed) - Arc(p.y - e, seed)) / (2.0 * e);
    return abs(p.x - x) / sqrt(1.0 + slope * slope);
}

// The nearest point of the arc, searched up and down: an even glow without streaks.
float ArcNear(float2 p, float seed)
{
    float best = 9.0;
    [loop] for (int k = -9; k <= 9; k++)
    {
        float y = p.y + k * abs(k) * 0.0055;
        best = min(best, length(float2(p.x - Arc(y, seed), p.y - y)));
    }
    return best;
}

float Bumpy(float2 p)
{
    float2 n = floor(p), f = p - n;
    f = f * f * (3.0 - 2.0 * f);
    float4 h = frac(sin(float4(dot(n, float2(127.1, 311.7)), dot(n + float2(1, 0), float2(127.1, 311.7)), dot(n + float2(0, 1), float2(127.1, 311.7)), dot(n + 1.0, float2(127.1, 311.7)))) * 43758.5453);
    return lerp(lerp(h.x, h.y, f.x), lerp(h.z, h.w, f.x), f.y);
}

float melt0(float blurred) { return smoothstep(0.4, 0.88, blurred); }

float4 PSParticle(PIn i) : SV_Target
{
    int shape = (int)(Mode.w + 0.5);
    float2 qx = ddx(i.q) * 0.5, qy = ddy(i.q) * 0.5;
    float seen = Seen(i.pos.xy, i.info.x, shape == 21 ? 2.2 : shape == 22 && i.rnd.w > 1.5 ? 1.5 : 14.0); // behind something?
    if (seen <= 0)
        discard;
    if (shape == 21) // smoke: real swirls, lit by what's around it, thinning out as it ages
    {
        float3 spot = float3(i.q.x * 0.5 + 0.5, 0.5 - i.q.y * 0.5, (18.0 + floor(i.rnd.x * 3.999)) * 2.0);
        qx.y = -qx.y;
        qy.y = -qy.y;
        float4 puff = Surface.SampleGrad(Fine, spot, qx, qy);
        float2 n = Surface.SampleGrad(Fine, spot + float3(0, 0, 1), qx, qy).xy * 2.0 - 1.0;
        float2 up1 = i.rnd.yz;
        n = float2(up1.y, -up1.x) * n.x + up1 * n.y;
        float old = Source.w > 0.5 && Source.w < 1.5 ? i.rnd.w * 0.45 : 0.0;
        float thick = saturate((puff.a - old) / (1.0 - old));
        // Fog is softer than smoke: mostly the shape without its fine swirls.
        float misty = Surface.SampleLevel(Clamped, spot, 5.0).a;
        thick = lerp(thick, misty * smoothstep(1.0, 0.55, length(i.q)) * 1.5 * (1.0 - old), Source.w > 1.5 ? 0.80 : 0.35);
        float3 around = LightTex.SampleLevel(Clamped, i.pos.xy / Screen.xy + float2(n.x, -n.y) * 0.28, 0).rgb;
        float bright = max(around.r, max(around.g, around.b));
        float3 lit = lerp(float3(0.85, 0.85, 0.85), 0.42 + 0.35 * bright + around * 0.75, saturate(Mode.z));
        float a = thick * i.tint.a * seen;
        return float4(i.tint.rgb * lit * a, a * (1.0 - Mode.y));
    }
    if (shape == 22 && i.rnd.w > 1.5) // a beam of light
    {
        float across = exp(-i.q.x * i.q.x * 3.6) * (0.8 + 0.2 * sin(i.q.x * 9.0 + i.rnd.x * 20.0)) * smoothstep(1.0, 0.75, abs(i.q.x));
        float along = smoothstep(-1.0, 0.7, i.q.y);
        float a = across * along * along * i.tint.a * seen;
        return float4(i.tint.rgb * a, 0);
    }
    if (shape == 22)
        shape = i.rnd.w > 0.5 ? 12 : 8;
    float2 p = i.q;
    float d = length(p);
    float soft = i.info.z;
    float edge = max(soft * 0.5, 0.02);
    float m = 0;
    float3 col = i.tint.rgb;
    float extra = 0; // light added on top

    if (shape == 0) // soft flake, a little uneven
    {
        float t = atan2(p.y, p.x);
        float rr = 1.0 + 0.06 * sin(3.0 * t + i.rnd.x * 6.28) + 0.035 * sin(5.0 * t + i.rnd.y * 6.28);
        m = 1.0 / (1.0 + exp((d - rr) / max(soft, 0.05)));
    }
    else if (shape == 1)
    {
        m = smoothstep(edge, -edge, Crystal(p)) + 0.16 * smoothstep(1.0, 0.1, d);
    }
    else if (shape == 2) // four-pointed glint
    {
        float2 q = abs(p);
        m = exp(-q.x * 24.0 - q.y * 3.4) + exp(-q.y * 24.0 - q.x * 3.4) + exp(-d * d * 42.0) + 0.14 * exp(-d * d * 7.0);
        m = saturate(m * 1.15) * smoothstep(1.15, 0.6, d);
        col = lerp(col, 1.0, exp(-d * d * 40.0));
    }
    else if (shape == 3) // cherry petal with its little notch
    {
        float y = saturate((p.y + 1.0) * 0.5);
        float w = 0.66 * pow(max(sin(pow(y, 0.72) * 3.14159), 0.0), 0.75) + 0.03;
        float s = max(abs(p.x) - w, abs(p.y) - 1.0);
        s = max(s, p.y - (0.70 + abs(p.x) * 0.95));
        m = smoothstep(edge, -edge, s * 0.8);
        col *= lerp(float3(0.90, 0.62, 0.72), float3(1, 1, 1), smoothstep(0.0, 0.55, y));
        col *= (i.rnd.w < 0 ? 0.88 : 1.0) * (0.97 + 0.05 * cos(p.x * 9.0));
    }
    else if (shape == 4) // leaf
    {
        float y = saturate((p.y + 0.8) / 1.8);
        float w = 0.50 * pow(max(sin(pow(y, 0.8) * 3.14159), 0.0), 0.85) * (1.0 + 0.13 * sin(y * 40.0));
        float s = max(abs(p.x) - w, max(p.y - 1.0, -0.8 - p.y));
        s = min(s, Segment(p, float2(0, -0.75), float2(0.05, -1.1)) - 0.03);
        m = smoothstep(edge, -edge, s * 0.8);
        float rib = smoothstep(0.05, 0.015, abs(p.x)) + 0.6 * smoothstep(0.035, 0.0, abs(frac(y * 5.0 - abs(p.x) * 1.6) - 0.5) * 0.35);
        col *= 1.0 - 0.28 * saturate(rib);
        col *= (i.rnd.w < 0 ? 0.80 : 1.0) * (0.85 + 0.30 * y);
    }
    else if (shape == 5) // raindrop streak
    {
        m = exp(-p.x * p.x * 3.5) * smoothstep(1.1, 0.2, abs(p.y));
    }
    else if (shape == 6) // ember
    {
        m = saturate(1.4 * exp(-d * d * 3.2));
        col = lerp(col, float3(1.0, 0.92, 0.65), exp(-d * d * 7.0) * 0.85);
    }
    else if (shape == 7) // firefly, fairy light
    {
        m = saturate(exp(-d * d * 16.0) + 0.38 * exp(-d * d * 3.6));
        col = lerp(col, 1.0, exp(-d * d * 60.0) * 0.7);
    }
    else if (shape == 8) // bubble
    {
        float s = d - 0.95;
        float inside = smoothstep(edge + 0.02, -edge, s);
        float rim = inside * pow(saturate(d / 0.95), 5.0);
        float shine = smoothstep(0.20, 0.05, length((p - float2(-0.38, 0.45)) * float2(1.0, 1.35)));
        float shine2 = 0.5 * smoothstep(0.16, 0.0, abs(d - 0.74)) * smoothstep(0.55, 0.95, dot(p / max(d, 0.01), float2(0.64, -0.77)));
        m = inside * 0.07 + rim * 0.62 + saturate(shine + shine2) * 0.9;
        float3 film = 0.5 + 0.5 * cos(6.2831853 * (d * 0.9 + p.y * 0.35 + i.rnd.x + float3(0.0, 0.33, 0.67)));
        col = lerp(col, col * (0.55 + 0.75 * film), 0.65 * rim);
        col = lerp(col, 1.0, saturate(shine + shine2));
    }
    else if (shape == 9)
    {
        m = smoothstep(edge, -edge, Heart(p));
        col += 0.22 * smoothstep(0.45, 0.0, length(p - float2(-0.42, 0.36))) * m;
    }
    else if (shape == 10)
    {
        m = smoothstep(edge, -edge, Star(p) - 0.06);
        col += 0.12 * smoothstep(0.9, 0.0, d);
    }
    else if (shape == 11)
    {
        float2 q = abs(p) - float2(0.55, 0.85);
        m = smoothstep(edge, -edge, max(q.x, q.y));
        col *= 0.72 + 0.45 * abs(i.rnd.w);
    }
    else if (shape == 12)
    {
        m = exp(-d * d * 2.6);
    }
    else if (shape == 18) // water: a little lens that shows the scene upside down
    {
        if (i.rnd.w < 0)
        {
            m = exp(-d * d * 2.2);
        }
        else
        {
            float2 n = p * min(1.0, 0.98 / max(d, 0.001));
            float up2 = sqrt(saturate(1.0 - dot(n, n)));
            float2 uv = i.pos.xy / Screen.xy + float2(-n.x, n.y) * 0.16;
            float3 through = Mirror.SampleLevel(Clamped, uv, 0).rgb;
            float rim = pow(1.0 - up2, 2.0);
            float shine = smoothstep(0.34, 0.12, length(n - float2(-0.36, 0.46))) + 0.45 * smoothstep(0.5, 0.95, -n.y) * smoothstep(1.0, 0.7, d);
            col = lerp(through * 1.15 + 0.10, i.tint.rgb, 0.42 + 0.42 * rim);
            col = lerp(col, i.tint.rgb * 1.1, saturate(shine));
            m = smoothstep(edge + 0.04, -edge, d - 0.95) * saturate(0.60 + 0.4 * rim + shine);
        }
    }
    else if (shape == 19) // a spark: white hot, then yellow, orange, red
    {
        float across = exp(-p.x * p.x * 5.0);
        float along = smoothstep(-1.05, 0.55, p.y) * smoothstep(1.1, 0.75, p.y);
        m = saturate(across * along * 1.5);
        float heat = saturate(1.15 - i.rnd.w * 1.1) * m;
        col = lerp(col * float3(1.0, 0.62, 0.5), col, saturate(1.3 - i.rnd.w));
        col = lerp(col, float3(1.0, 0.86, 0.52), smoothstep(0.25, 0.7, heat));
        col = lerp(col, float3(1.0, 0.98, 0.92), smoothstep(0.65, 1.0, heat));
    }
    else if (shape == 20) // a lightning arc with side branches
    {
        float seed = i.rnd.x * 57.0 + 1.0;
        float px1 = 1.0 / max(i.rnd.w, 1.0);
        float end = smoothstep(1.0, 0.72, abs(p.y));
        float ends = 1.0 - pow(abs(p.y), 3.0);
        float gap = ArcDistance(p, seed, 0.0);
        float thick = (0.0035 + 0.012 * Look.z) * (0.5 + 0.5 * ends);
        float core = smoothstep(thick + px1 * 1.2, thick * 0.3, gap) * end;
        float halo = (0.024 / (ArcNear(p, seed) + 0.026)) * end;
        [unroll] for (int b = 0; b < 3; b++)
        {
            float from = lerp(-0.65, 0.45, frac(i.rnd.y * (b + 1) * 3.7 + b * 0.31));
            float side = frac(i.rnd.z * (b + 2) * 5.3) > 0.5 ? 1.0 : -1.0;
            float grow = p.y - from;
            float len = 0.28 + 0.3 * frac(i.rnd.x * (b + 3) * 7.9);
            float on = smoothstep(-0.005, 0.02, grow) * smoothstep(len, len * 0.35, grow);
            // starts on the main arc, then leaves it
            float bx = Arc(from, seed) + side * grow * 0.85 + (Arc(p.y + 3.0 + b, seed + 9.0 + b) - Arc(from + 3.0 + b, seed + 9.0 + b)) * 0.7;
            float bd = abs(p.x - bx) * 0.62;
            core = max(core, 0.75 * on * smoothstep(thick * 0.6 + px1 * 1.2, 0.0, bd));
            halo += 0.18 * on * (0.014 / (bd + 0.024)) * end;
        }
        float box = smoothstep(1.0, 0.75, abs(p.x));
        halo = max(halo - 0.045, 0.0) * box;
        m = saturate(core + halo * 0.8);
        col = lerp(col, 1.0, saturate(core * 0.92 + halo * halo * 0.25));
    }
    else if (shape == 23) // a drop on the lens: everything upside down in it, softly out of focus
    {
        float t = atan2(p.y, p.x);
        float rr = 1.0 + 0.10 * sin(2.0 * t + i.rnd.x * 6.28) + 0.06 * sin(3.0 * t + i.rnd.y * 6.28);
        float g = d / rr;
        float2 n = p / max(rr, 0.1);
        float2 up1 = i.rnd.zw;
        float2 way = float2(up1.y, -up1.x) * n.x + up1 * n.y; // on screen, y up
        float2 uv = i.pos.xy / Screen.xy - float2(way.x * Screen.y / Screen.x, -way.y) * (0.10 + 0.16 * g * g);
        float3 through = 0;
        [unroll] for (int k = 0; k < 6; k++)
            through += Mirror.SampleLevel(Clamped, uv + float2(cos(k * 1.05), sin(k * 1.05)) * 0.006, 0).rgb;
        through /= 6.0;
        float ring = smoothstep(0.62, 1.0, g);
        float top = saturate(n.y * 0.5 + 0.5);
        col = through * (1.08 - 0.50 * ring * lerp(1.0, 0.35, 1.0 - top)) * i.tint.rgb;
        float shine = smoothstep(0.30, 0.05, length((n - float2(-0.34, 0.44)) * float2(1.0, 1.4))) * 0.75 + 0.35 * smoothstep(0.55, 0.85, g) * smoothstep(1.0, 0.86, g) * smoothstep(0.35, 0.9, -n.y);
        col += shine * (0.25 + 0.75 * saturate(max(through.r, max(through.g, through.b)) + 0.25));
        m = smoothstep(1.0 + edge * 0.3, 0.90 - edge, g);
    }
    else if (shape == 24) // firework star with a little tail
    {
        float across = exp(-p.x * p.x * 5.0);
        float along = smoothstep(-1.05, 0.6, p.y) * smoothstep(1.1, 0.7, p.y);
        m = saturate(across * along * 1.5);
        col = lerp(col, 1.0, smoothstep(0.55, 1.0, m) * (0.9 - 0.6 * i.rnd.w));
    }
    else if (shape == 39) // mud: a wet, lumpy blob. On the lens it's a splat with little arms.
    {
        bool lens = Source.w > 4.5 && Source.w < 5.5;
        float t = atan2(p.y, p.x);
        float runny = Goo.x; // thin and smooth, or thick and lumpy
        float2 q1 = p * lerp(2.6, 1.1, runny) + i.rnd.xy * 40.0;
        float lump = Bumpy(q1) * 0.65 + Bumpy(q1 * 2.7 + 9.0) * 0.35;
        float rr = 0.80 + 0.16 * sin(2.0 * t + i.rnd.x * 6.28) + 0.10 * sin(3.0 * t + i.rnd.y * 6.28) + 0.20 * (lump - 0.5);
        rr = lerp(rr, 0.90, 0.75 * runny);
        if (lens)
        {
float arms = pow(saturate(0.5 + 0.5 * sin(t * floor(4.0 + 4.0 * i.rnd.x) + i.rnd.y * 6.28 + 1.6 * sin(t * 2.0 + i.rnd.x * 9.0))), 2.2);
            rr = 0.60 + 0.09 * sin(2.0 * t + i.rnd.x * 6.28) + 0.07 * sin(3.0 * t + i.rnd.y * 6.28) + 0.26 * arms * (0.5 + 0.5 * sin(t + i.rnd.y * 9.0)) + 0.10 * (lump - 0.5);
            edge = max(edge, 0.06);
        }
        float g = d / max(rr, 0.15);
        m = smoothstep(1.0 + edge, 1.0 - edge, g);
        // Domed, with the light from above and a wet shine.
        float2 slope = float2(Bumpy(q1 + float2(0.12, 0)) - Bumpy(q1 - float2(0.12, 0)), Bumpy(q1 + float2(0, 0.12)) - Bumpy(q1 - float2(0, 0.12)));
        float2 n2 = p / max(d, 0.001) * pow(saturate(g), 2.5) * 0.85 - slope * 1.3;
        float2 up1 = i.rnd.zw;
        float2 way = float2(up1.y, -up1.x) * n2.x + up1 * n2.y;
        float3 n = normalize(float3(way, 0.75));
        float light1 = saturate(dot(n, normalize(float3(-0.35, 0.65, 0.65))));
        float wet = pow(saturate(dot(n, normalize(float3(-0.28, 0.45, 0.85)))), 26.0) * (1.0 - melt0(i.info.y));
        float3 around = LightTex.SampleLevel(Clamped, i.pos.xy / Screen.xy + float2(n.x, -n.y) * 0.25, 0).rgb;
        col = col * (0.34 + 0.66 * light1) * (0.80 + 0.36 * lump) + wet * Bodies.z * (lens ? 0.10 : 0.34) * (0.3 + around);
        if (Goo.z > 0.0 && !lens)
        {
            float soil = Bumpy(q1 * 1.3 + 31.0), sand = Bumpy(q1 * 9.0 + 5.0) * 0.6 + Bumpy(q1 * 19.0) * 0.4;
            col *= lerp(float3(1, 1, 1), lerp(float3(0.62, 0.64, 0.68), float3(1.45, 1.28, 1.00), smoothstep(0.3, 0.7, soil)) * (0.62 + 0.76 * sand), Goo.z);
            col = lerp(col, float3(0.42, 0.37, 0.30) * i.tint.rgb / max(max(i.tint.r, max(i.tint.g, i.tint.b)), 0.05) * 0.5 * (0.5 + 0.6 * light1), smoothstep(0.64, 0.76, sand) * 0.55 * Goo.z);
        }
        m *= (lens ? 0.97 : 1.0) * lerp(1.0, 0.72 + 0.28 * saturate(g), runny); // thin stuff is see-through in the middle
    }
    else if (shape == 40) // a glowing rune
    {
        float gap = Glyph(p * 1.02, i.rnd.w) * 0.98;
        m = smoothstep(0.075 + edge * 0.4, 0.075 - edge * 0.4, gap) + 0.40 * exp(-max(gap, 0.0) * 7.0) * smoothstep(1.35, 0.7, d);
        col = lerp(col, 1.0, smoothstep(0.045, 0.0, gap) * 0.70);
    }
    else if (shape == 41) // a wisp: a bright heart in a soft light
    {
        m = i.rnd.w < 0.001 ? saturate(exp(-d * d * 14.0) + 0.42 * exp(-d * d * 3.0)) : 0.55 * exp(-d * d * 2.6);
        col = lerp(col, 1.0, exp(-d * d * 26.0) * (i.rnd.w < 0.001 ? 0.9 : 0.25 * (1.0 - i.rnd.w)));
    }
    else // light circle, a bit brighter at its rim
    {
        m = smoothstep(edge, -edge, d - 1.0) * (0.68 + 0.32 * pow(saturate(d), 4.0));
    }

    // Out of focus: every shape melts into a soft circle.
    float melt = smoothstep(0.5, 0.88, i.info.y);
    if (melt > 0 && shape != 5 && shape < 18)
    {
        float disc = shape == 0 || shape == 12
            ? smoothstep(1.25, 0.35, d)
            : smoothstep(1.12, 0.86, d) * (0.78 + 0.22 * pow(saturate(d), 3.0));
        m = lerp(m, disc, melt * (shape == 8 ? 0.5 : 1.0));
        col = lerp(col, i.tint.rgb, melt);
    }

    m = saturate(m) * smoothstep(i.info.w, i.info.w * 0.88, max(abs(p.x), abs(p.y)));
    if (Fx.y > 0 && shape != 20)
        extra = Fx.y * exp(-d * d * 1.1) * smoothstep(i.info.w, i.info.w * 0.55, d);

    float k = i.tint.a * seen;
    float cover = m * k;
    return float4(col * cover + i.tint.rgb * extra * k, cover * (1.0 - Mode.y));
}

// ---------- Real 3D pieces: leaves, petals, ice crystals and confetti ----------
// Each one is a little sheet that's bent into shape, turned in 3D and lit from the brighter side of the picture.

struct SIn
{
    float4 pos : SV_Position;
    float2 q : TEXCOORD0;
    float3 along : TEXCOORD1;   // the sheet's own directions, seen from the camera
    float3 across : TEXCOORD2;
    float z : TEXCOORD3;
    nointerpolation float4 tint : TEXCOORD4;   // light color, opacity
    nointerpolation float4 color1 : TEXCOORD5; // w = layer
    nointerpolation float4 color2 : TEXCOORD6; // w = blur (in sheet sizes)
    nointerpolation float4 lamp : TEXCOORD7;   // where the light comes from, w = brightness around it
    nointerpolation float4 rnd : TEXCOORD8;
};

float3 Bend(float2 p, int kind, float3 a, float3 e)
{
    float3 v = float3(p, 0);
    if (kind == 1) // petal: a shallow cup with a lazy wave
    {
        float cup = 0.24 + 0.34 * a.x;
        v.z = cup * p.x * p.x + (0.10 + 0.30 * e.y) * p.y * p.y + 0.05 * sin(p.y * 3.0 + e.z * 6.0) * p.x;
        v.x *= 1.0 - 0.22 * cup;
        if (Mode.w > 31.5) // rose: a deeper bowl, with the lip rolling back
        {
            float far1 = length(float2(p.x, (p.y + 0.9) * 0.55));
            v.z += 0.22 * p.x * p.x + 0.16 * p.y * p.y - (0.55 + 0.5 * a.y) * pow(saturate(far1 - 0.52), 2.0) * 2.2 + 0.07 * sin(p.x * 7.0 + e.z * 6.28) * saturate(p.y);
        }
    }
    else if (kind == 2) // leaf: folded along the middle, curling, wavy edges
    {
        float fold = 0.10 + 0.38 * a.x;
        float curl = (e.y - 0.35) * 1.5;
        v.z = fold * (sqrt(p.x * p.x + 0.02) - 0.14) + 0.10 * sin(p.y * 5.0 + e.z * 6.28) * p.x * abs(p.x) * 1.4;
        v.x *= 1.0 - 0.30 * fold;
        float w = curl * p.y;
        float2 yz = float2(abs(curl) > 0.02 ? sin(w) / curl : p.y, abs(curl) > 0.02 ? (1.0 - cos(w)) / curl : 0.0);
        v.y = yz.x - v.z * sin(w);
        v.z = yz.y + v.z * cos(w);
        v.z += (a.y - 0.5) * 0.35 * p.x * p.y; // a twist
    }
    else if (kind == 3) // confetti: a curled strip of paper or foil
    {
        float curl = (e.y - 0.5) * 2.6;
        float w = curl * p.y;
        if (abs(curl) > 0.05)
        {
            v.y = sin(w) / curl;
            v.z = (1.0 - cos(w)) / curl;
        }
        v.z += (a.y - 0.5) * 0.5 * p.x * p.y;
    }
    else if (kind == 4) // feather: a gentle arc
    {
        float curl = 0.35 + 0.75 * e.y;
        float w = curl * (p.y + 0.3);
        v.y = sin(w) / curl - 0.3;
        v.z = (1.0 - cos(w)) / curl + 0.45 * p.x * p.x * (0.5 + a.x);
    }
    else if (kind == 5) // butterfly: the wings fold up from the body
    {
        float beat = Cam.w * (7.0 + 5.0 * a.y) * (0.35 + 0.65 * Fx.w) + a.z * 40.0;
        float glide = smoothstep(0.35, 0.8, sin(Cam.w * 0.6 + a.x * 20.0)); // pauses to glide
        float open = lerp(0.62 + 0.72 * sin(beat), 0.22, glide);
        float hind = p.y < 0.05 ? 0.90 : 1.0;
        v.x = p.x * cos(open * hind);
        v.z = abs(p.x) * sin(open * hind) + 0.08 * p.x * p.x;
    }
    else if (kind == 6) // a banknote, bowed along its length
    {
        float curl = (e.y - 0.5) * 1.7;
        float w = curl * p.x;
        if (abs(curl) > 0.05)
        {
            v.x = sin(w) / curl;
            v.z = (1.0 - cos(w)) / curl;
        }
        v.z += (a.y - 0.5) * 0.7 * p.x * p.y + 0.05 * sin(p.x * 5.0 + a.x * 6.0);
    }
    return v;
}

int SheetKind()
{
    int shape = (int)(Mode.w + 0.5);
    if (shape == 38)
        return 9; // dandelion seeds
    if (shape >= 33)
        return 8; // lanterns
    if (shape == 32)
        return 1; // rose petals bend like the others, just more
    if (shape == 31)
        return 7;
    if (shape >= 27)
        return 6;
    return shape >= 25 ? shape - 21 : shape - 14; // 0 crystal, 1 petal, 2 leaf, 3 confetti, 4 feather, 5 butterfly, 6 banknote, 7 coin
}

// The cow note, one dollar, a hundred dollars, or a mix of the last two.
float BillLayer(float pick)
{
    int shape = (int)(Mode.w + 0.5);
    return shape == 27 ? 16.0 : shape == 28 || (shape == 30 && pick < 0.5) ? 22.0 : 24.0;
}

float3 Spin3(float3 v, float3 n, float w)
{
    float s = sin(w), c = cos(w);
    return v * c + cross(n, v) * s + n * dot(n, v) * (1.0 - c);
}

// A dandelion seed, hair by hair: 64 thin strips that always face the camera. The first 150 of a burst
// are the puff they leave from, standing on its stem.
void Seedling(uint vid, uint id, inout SIn o)
{
    static const float2 corners[6] = { float2(0, 0), float2(1, 0), float2(0, 1), float2(0, 1), float2(1, 0), float2(1, 1) };
    uint strip = vid / 6u;
    float2 k = corners[vid % 6u];
    float t = Cam.w;
    bool puff = Source.w > 0.5 && Source.w < 1.5 && id < 150u;
    Spot s = (Spot)0;
    float3 up = float3(0, 1, 0); // from the seed to its hairs
    float3 at = 0;  // where the seed's tip is (puff), in seed sizes
    float3 wind = float3(Still.z, 0, Still.w) * (Body.w < 0.0 ? -1.0 : 1.0);
    if (puff)
    {
        s.c = Rand(id, 3u);
        s.e = Rand(id, 4u);
        s.rel = Source.xyz;
        float3 mid = ToScreen(s.rel);
        if (mid.z < Place.y * 0.05 || (mid.z < Place.y ? Extra.y < 0.5 : Extra.z < 0.5))
            return;
        s.px = mid.xy;
        s.z = mid.z;
        s.r = 3.0 * Look.x * Screen.z * pow(Still.x / mid.z, RefCam.w > 0.5 ? 1.0 : 0.85);
        s.alpha = Look.w * CamFwd.w;
        float ct = 1.0 - (id - 0.5) / 149.0 * 1.93, st = sqrt(saturate(1.0 - ct * ct)), az = id * 2.39996;
        up = normalize(float3(st * cos(az), ct, st * sin(az)) + (s.c - 0.5) * 0.16);
        if (id > 0u && dot(up, wind) + 0.35 * up.y > 0.55 + 0.75 * s.e.x) // these have left already
            return;
        at = up * 0.16;
    }
    else
    {
        if (!Find(id, s))
            return;
        // The seed is the heavy end: it hangs, tips over in the wind, and swings.
        float swing = Fx.w * (0.6 + 0.8 * s.e.z);
        float3 lean = float3(sin(s.c.x * 6.28 + t * swing * 0.9), 0, cos(s.c.y * 6.28 + t * swing * 0.7)) * (0.25 + 0.85 * s.e.y);
        up = normalize(float3(0, 1, 0) + lean + wind * min(abs(Body.w) / max(Burst.w, 0.01) * 5.0, 0.9));
        at = -up * 0.45;
    }

    float3 side1 = normalize(cross(up, abs(up.y) < 0.9 ? float3(0, 1, 0) : float3(1, 0, 0)));
    float3 side2 = cross(up, side1);
    float3 from = 0, to = 0;
    float wide = 0, wide2 = 0, part = 0;
    float gather = puff ? 0.80 : 1.0;
    if (puff && id == 0u) // the stem and the pale button the seeds sit on
    {
        if (strip > 12u)
            return;
        part = strip < 12u ? 3 : 4;
        float a0 = strip / 12.0, a1 = (strip + 1.0) / 12.0;
        from = strip < 12u ? float3(0.35 * a0 * a0, -0.10 - 5.5 * a0, 0) : float3(0, -0.15, 0);
        to = strip < 12u ? float3(0.35 * a1 * a1, -0.10 - 5.5 * a1, 0) : float3(0, 0.15, 0);
        wide = wide2 = strip < 12u ? 0.075 : 0.16;
    }
    else if (strip == 0u) // the brown seed
    {
        part = 0;
        from = at;
        to = at + up * 0.24;
        wide = wide2 = 0.036;
    }
    else if (strip == 1u) // its thin stalk
    {
        part = 1;
        from = at + up * 0.22;
        to = at + up * gather;
        wide = 0.0085;
        wide2 = 0.0065;
    }
    else // the hairs: an umbrella with a ragged edge
    {
        part = 2;
        float3 h = frac(sin(float3(12.9, 78.2, 37.7) * (strip + 1.0) + s.c * 40.0) * 43758.5453);
        float az = (strip - 2.0) * 2.39996 + h.x * 0.5;
        float open = lerp(0.35, 1.62, sqrt((strip - 1.0) / 62.0)) + (h.y - 0.5) * 0.30;
        float3 dir = up * cos(open) + (side1 * cos(az) + side2 * sin(az)) * sin(open);
        from = at + up * gather;
        to = from + dir * (0.50 + 0.12 * h.z);
        wide = 0.0060;
        wide2 = 0.0040;
    }

    // Both ends on screen, and as wide as it is there (never thinner than a pixel: then it gets fainter instead).
    float metres = s.r * s.z * 2.0 / (abs(CamUp.w) * Screen.y);
    float3 p0 = ToScreen(s.rel + from * metres), p1 = ToScreen(s.rel + to * metres);
    if (min(p0.z, p1.z) < 0.02)
        return;
    float2 way = p1.xy - p0.xy;
    float len = length(way);
    way = len > 0.001 ? way / len : float2(0, 1);
    float blur = Fx.x * Screen.z * 9.0 * clamp(Still.x / s.z - 1.6, 0.0, 6.0) + Fx.x * Screen.z * saturate((s.z - Place.y) / 12.0);
    float real = lerp(wide, wide2, k.x) * s.r;
    float drawn = max(real, 0.62) + blur * 0.55;
    float past = blur * 0.8 + (part == 4 ? 0.0 : 0.3);
    float2 px = lerp(p0.xy, p1.xy, k.x) + way * (k.x * 2.0 - 1.0) * past + float2(-way.y, way.x) * (k.y * 2.0 - 1.0) * drawn * 1.35;
    o.pos = float4(px.x / Screen.x * 2.0 - 1.0, 1.0 - px.y / Screen.y * 2.0, 0.5, 1);
    o.q = float2(k.x + (k.x * 2.0 - 1.0) * past / max(len, 1.0), (k.y * 2.0 - 1.0) * 1.35);
    o.z = lerp(p0.z, p1.z, k.x);
    o.along = normalize(to - from);
    o.across = 0;
    float4 light = SceneTint(s.px);
    o.tint = float4(light.rgb * Color2.w, saturate(s.alpha * light.a * 1.7));
    o.color1 = float4(lerp(Color1.rgb, Color2.rgb, s.c.x), part);
    o.color2 = float4(Color2.rgb, saturate(blur * 0.55 / max(drawn, 0.01)));
    o.lamp = float4(saturate(pow(max(real, 0.03) / drawn, part == 2 ? 0.62 : 0.8)), 2.0 * past / max(len + past, 1.0), puff ? 1.0 : 0.0, 0);
    o.rnd = float4(s.c, strip);
}

float4 PSSeedling(SIn i, float seen)
{
    int part = (int)(i.color1.w + 0.5);
    float across = abs(i.q.y), along = i.q.x;
    float shape = part == 0 ? sqrt(saturate(sin(saturate(along * 0.94 + 0.04) * 3.14159))) : part == 4 ? sqrt(saturate(1.0 - pow(along * 2.0 - 1.0, 2.0))) : 1.0;
    float soft = lerp(max(fwidth(i.q.y), 0.02), 0.9, i.color2.w);
    float m = lerp(smoothstep(shape + soft * 0.5, shape - soft * 0.5, across), exp(-across * across * 2.6) * smoothstep(1.35, 0.9, across), i.color2.w);
    // Both ends melt away as it goes out of focus.
    float ends = i.lamp.y;
    m *= smoothstep(-0.5 * ends - 0.001, 0.5 * ends, i.q.x) * smoothstep(1.0 + 0.5 * ends + 0.001, 1.0 - 0.5 * ends, i.q.x);
    float2 here = i.pos.xy / Screen.xy;
    float3 around = LightTex.SampleLevel(Clamped, here, 0).rgb;
    float shine = max(around.r, max(around.g, around.b));
    float round1 = sqrt(saturate(1.0 - across * across));
    float3 col;
    if (part == 0)
        col = float3(0.42, 0.24, 0.10) * (0.45 + 0.65 * round1) * (0.92 + 0.10 * sin(along * 70.0) * (1.0 - i.color2.w));
    else if (part == 1)
        col = lerp(float3(0.62, 0.50, 0.34), i.color1.rgb, smoothstep(0.0, 0.5, along)) * (0.70 + 0.30 * round1);
    else if (part == 3)
        col = lerp(float3(0.46, 0.56, 0.22), float3(0.56, 0.42, 0.30), 0.35 * along) * (0.30 + 0.75 * sqrt(saturate(1.0 - pow(across * 0.9 + (i.q.y > 0 ? 0.0 : 0.1), 2.0))));
    else if (part == 4)
        col = float3(0.86, 0.80, 0.64) * (0.50 + 0.50 * round1) * (0.85 + 0.15 * sin(along * 60.0) * sin(i.q.y * 24.0));
    else // hairs glow when there's light behind them
    {
        col = i.color1.rgb * (0.90 + 0.12 * sin(i.rnd.w * 7.0)) + 0.22 * around;
        m *= smoothstep(1.02, 0.55, along) * 0.35 + 0.65;
        m *= lerp(0.80, 1.0, saturate(shine * 1.3)) * (i.lamp.z > 0.5 ? 0.42 : 1.0);
    }
    float k = m * i.lamp.x * i.tint.a * seen;
    float3 extra = part == 2 ? Fx.y * i.color1.rgb * k * 0.6 : 0;
    return float4(col * i.tint.rgb * k + extra, k * (1.0 - Mode.y));
}

SIn VSSheet(uint vid : SV_VertexID, uint nr : SV_InstanceID)
{
    SIn o = (SIn)0;
    o.pos = float4(-2, -2, 0, 1);
    if ((int)(Mode.w + 0.5) == 38)
    {
        Seedling(vid, Order[nr], o);
        return o;
    }
    Spot s;
    if (!Find(Order[nr], s))
        return o;
    int kind = SheetKind();
    float t = Cam.w;
    float3 ph = s.c * 6.2831853;

    // Which corner of the 8 x 8 sheet this is.
    static const float2 corners[6] = { float2(0, 0), float2(1, 0), float2(0, 1), float2(0, 1), float2(1, 0), float2(1, 1) };
    uint cell = vid / 6u;
    float2 p = (float2(cell % 8u, cell / 8u) + corners[vid % 6u]) / 8.0 * 2.0 - 1.0;
    float margin = 1.0 + s.blurred * 0.8;
    p *= margin;

    float3 v = Bend(p, kind, s.a, s.e);
    float3 vx = Bend(p + float2(0.02, 0), kind, s.a, s.e) - v;
    float3 vy = Bend(p + float2(0, 0.02), kind, s.a, s.e) - v;
    float part = 0; // coins: 0 = front, 1 = back, 2 = the rim
    float coin = floor(s.a.z * 0.99999 * max(Purse.x, 1.0));
    if (kind == 7)
    {
        // Two faces and a rim of 62 pieces. A coin has no hollow parts, so whatever faces the camera is never covered.
        const float thick = 0.075;
        float2 k = corners[vid % 6u];
        if (cell < 2u)
        {
            float top = cell == 0u ? 1.0 : -1.0;
            part = float(cell);
            p = (k * 2.0 - 1.0) * margin;
            v = float3(p, thick * top);
            vx = float3(top, 0, 0);
            vy = float3(0, 1, 0);
            p.x *= top; // the back reads the right way round too
        }
        else
        {
            // The rim follows the coin's own outline (kept in the relief's fourth channel, one step per direction).
            part = 2;
            float w = (float(cell - 2u) + k.x) / 62.0 * 6.2831853;
            float far0 = Coins.Load(int4((int)((float(cell - 2u) + k.x) / 62.0 * 512.0 + 0.5) & 511, 0, (int)coin * 4 + 1, 0)).a;
            v = float3(float2(cos(w), sin(w)) * (far0 - 0.012), thick * (k.y * 2.0 - 1.0));
            float next = (float(cell - 2u) + 1.0) / 62.0, last = float(cell - 2u) / 62.0;
            float ra = Coins.Load(int4((int)(last * 512.0 + 0.5) & 511, 0, (int)coin * 4 + 1, 0)).a;
            float rb = Coins.Load(int4((int)(next * 512.0 + 0.5) & 511, 0, (int)coin * 4 + 1, 0)).a;
            float2 ea = float2(cos(last * 6.2831853), sin(last * 6.2831853)) * ra, eb = float2(cos(next * 6.2831853), sin(next * 6.2831853)) * rb;
            vx = float3(normalize(eb - ea), 0);
            vy = float3(0, 0, 1);
            p = float2(w * 10.0, k.y * 2.0 - 1.0);
        }
    }

    // Turned: around itself, then tumbling. Crystals mostly show their face.
    float rate = Fx.w * (0.5 + 1.1 * s.e.z);
    float own = ph.x + (s.c.y - 0.5) * 1.6 * Fx.w * t;
    float lean = ph.y;
    float3 hinge = float3(cos(lean), sin(lean), 0);
    float tilt = kind == 0 ? 0.95 * sin(ph.z + t * rate) : ph.z + t * rate * (kind == 3 ? 2.6 : kind == 7 ? 3.2 : 1.5);
    if (s.blurred > 0.4 && kind != 0 && kind != 7 && kind != 8)
        tilt = lerp(tilt, 0.5 * sin(tilt), smoothstep(0.4, 0.8, s.blurred)); // big blurry ones aren't seen edge-on
    if (kind == 4) // feathers rock from side to side
    {
        own = ph.x + 0.5 * sin(t * rate * 0.7 + ph.y);
        tilt = 0.25 + 0.75 * sin(ph.z + t * rate);
    }
    else if (kind == 5) // butterflies look where they're going, seen a bit from the side
    {
        float2 go = float2(dot(s.vel, CamRight.xyz), dot(s.vel, CamUp.xyz));
        own = dot(go, go) > 0.000001 ? atan2(-go.x, go.y) * 0.8 : ph.x;
        hinge = normalize(float3(0.75, 0.5 * (s.c.x - 0.5), 0));
        tilt = -0.75 - 0.35 * s.c.z;
    }
    else if (kind == 8) // lanterns hang upright and swing a little
    {
        own = atan2(-Upright.x, Upright.y) + 0.10 * sin(t * (0.5 + 0.5 * s.e.z) * Fx.w * 2.0 + ph.x);
        tilt = 0;
    }
    float3 z1 = float3(0, 0, 1);
    v = Spin3(Spin3(v, z1, own), hinge, tilt);
    vx = normalize(Spin3(Spin3(vx, z1, own), hinge, tilt));
    vy = normalize(Spin3(Spin3(vy, z1, own), hinge, tilt));

    float closer = 1.0 / (1.0 - 0.10 * clamp(v.z, -2.0, 2.0));
    float2 at = s.px + float2(v.x, -v.y) * s.R * closer;
    o.pos = float4(at.x / Screen.x * 2.0 - 1.0, 1.0 - at.y / Screen.y * 2.0, 0.5, 1);
    o.q = p;
    o.along = vx;
    o.across = vy;
    o.z = s.z - v.z * s.R * 2.0 * s.z / (abs(CamUp.w) * Screen.y);

    // The light comes from the brighter side, a bit from above and from behind the camera.
    float2 uv = s.px / Screen.xy;
    float3 w = float3(0.3, 0.5, 0.2);
    float2 step2 = float2(0.16 * Screen.y / Screen.x, 0.16);
    float2 slope = float2(
        dot(Tex0.SampleLevel(Clamped, uv + float2(step2.x, 0), 0).rgb - Tex0.SampleLevel(Clamped, uv - float2(step2.x, 0), 0).rgb, w),
        dot(Tex0.SampleLevel(Clamped, uv - float2(0, step2.y), 0).rgb - Tex0.SampleLevel(Clamped, uv + float2(0, step2.y), 0).rgb, w));
    slope *= 3.0;
    slope /= max(1.0, length(slope) / 1.2);
    float3 here = Tex0.SampleLevel(Clamped, uv, 0).rgb;
    o.lamp = float4(normalize(float3(slope * saturate(Mode.z) + Upright.xy * 0.55, 0.62)), max(here.r, max(here.g, here.b)));

    float4 light = SceneTint(s.px);
    if (kind == 1 || kind == 2 || (kind >= 5 && kind < 8))
        light.rgb = lerp(light.rgb, max(light.r, max(light.g, light.b)).xxx, 0.5); // keeps their own color
    o.tint = float4(light.rgb * Color2.w, saturate(s.alpha * light.a * (kind == 0 ? 1.25 : 1.7))); // solid things aren't see-through
    // Snowflakes: 4 big ones, and 20 more that share a layer four by four.
    float cell2 = 0;
    float layer;
    if (kind == 0)
    {
        float which = floor(s.a.z * 23.999);
        layer = which < 4.0 ? 7.0 + which : 29.0 + floor((which - 4.0) / 4.0);
        cell2 = which < 4.0 ? 0.0 : 1.0 + fmod(which - 4.0, 4.0);
    }
    else if (kind == 1)
        layer = (Mode.w > 31.5 ? 26.0 : 4.0) + floor(s.a.z * 2.999);
    else
        layer = kind == 4 ? 11.0 + floor(s.a.z * 1.999) : kind == 5 ? 13.0 + floor(s.a.z * 2.999) : kind == 6 ? BillLayer(s.a.z) : kind == 7 ? coin : floor(s.a.z * 3.999);
    float shift = s.c.x;
    float3 c1 = lerp(Color1.rgb, Color2.rgb, shift * 0.45), c2 = lerp(Color1.rgb, Color2.rgb, 0.55 + 0.45 * shift);
    if (kind == 3)
    {
        float3 party = 0.5 + 0.5 * cos(6.2831853 * (s.e.z + float3(0.0, 0.33, 0.67)));
        c1 = c2 = lerp(lerp(Color1.rgb, Color2.rgb, step(0.5, shift)), party, step(0.45, s.a.x) * 0.9);
    }
    o.color1 = float4(c1, layer);
    o.color2 = float4(c2, s.blurred * 0.62);
    o.rnd = float4(s.c.x, s.c.y, s.e.x, kind == 0 ? cell2 : part);
    if (kind == 8)
    {
        int shape = (int)(Mode.w + 0.5);
        float style = shape == 36 ? floor(s.a.z * 2.999) : shape == 37 ? 3.0 : float(shape - 33); // round red, tall, plain, sky
        float3 paper = shift < 0.5 ? Color1.rgb : Color2.rgb; // one color or the other, never muddy in between
        o.color1 = float4(paper, style);
        // Which way it's turned, how much we look up at it, its flicker, and which letter it has.
        float3 to = normalize(s.rel);
        float flicker = 0.93 + 0.07 * sin(t * (5.0 + 4.0 * s.c.y) + ph.x) * sin(t * 3.1 + ph.z);
        o.rnd = float4(0.95 * sin(ph.y + t * 0.30 * Fx.w * (0.5 + s.c.z)), clamp(to.y, -0.7, 0.7), flicker, floor(s.e.y * 3.999));
        o.lamp.w = Color2.w;
    }
    return o;
}

float4 ReadSheet(float2 p, float layer, float blur, float2 dx, float2 dy)
{
    float2 uv = float2(p.x, -p.y) * 0.5 + 0.5;
    if (blur < 0.03)
        return Surface.SampleGrad(Fine, float3(uv, layer), dx, dy);
    // Out of focus: an even disc of samples, like a real lens.
    float level = log2(max(blur * 0.5 * 512.0 * 0.42, 1.0));
    float4 sum = 0;
    [loop] for (int k = 0; k < 20; k++)
    {
        float r = sqrt((k + 0.5) / 20.0), a = k * 2.39996;
        float4 one = Surface.SampleLevel(Clamped, float3(uv + float2(cos(a), sin(a)) * r * blur * 0.5, layer), level);
        sum += float4(one.rgb * one.a, one.a);
    }
    return float4(sum.rgb / max(sum.a, 0.001), sum.a / 20.0);
}

// The same for a picture that only fills a quarter of its layer.
float4 ReadQuarter(float2 uv, float2 cell, float layer, float blur, float2 dx, float2 dy)
{
    if (blur < 0.03)
    {
        float4 one = Surface.SampleGrad(Fine, float3((cell + clamp(uv, 0.01, 0.99)) * 0.5, layer), dx * 0.5, dy * 0.5);
        one.a *= step(max(abs(uv.x - 0.5), abs(uv.y - 0.5)), 0.5);
        return one;
    }
    float level = min(log2(max(blur * 0.5 * 256.0 * 0.42, 1.0)), 6.0);
    float4 sum = 0;
    [loop] for (int k = 0; k < 20; k++)
    {
        float r = sqrt((k + 0.5) / 20.0), a = k * 2.39996;
        float2 at = uv + float2(cos(a), sin(a)) * r * blur * 0.5;
        float2 inset = exp2(level) / 512.0;
        float4 one = Surface.SampleLevel(Clamped, float3((cell + clamp(at, inset, 1.0 - inset)) * 0.5, layer), level);
        float2 past = max(abs(at - 0.5) - 0.5, 0.0) * 256.0 / exp2(level);
        one.a *= saturate(1.0 - max(past.x, past.y));
        sum += float4(one.rgb * one.a, one.a);
    }
    return float4(sum.rgb / max(sum.a, 0.001), sum.a / 20.0);
}

float4 ReadCoin(float2 p, float layer, float blur, float2 dx, float2 dy)
{
    float2 uv = float2(p.x, -p.y) * 0.5 + 0.5;
    if (blur < 0.03)
        return Coins.SampleGrad(Fine, float3(uv, layer), dx, dy);
    float level = log2(max(blur * 0.5 * 512.0 * 0.42, 1.0));
    float4 sum = 0;
    [loop] for (int k = 0; k < 20; k++)
    {
        float r = sqrt((k + 0.5) / 20.0), a = k * 2.39996;
        float2 at = uv + float2(cos(a), sin(a)) * r * blur * 0.5;
        float4 one = Coins.SampleLevel(Clamped, float3(at, layer), level);
        float2 past = max(abs(at - 0.5) - 0.5, 0.0) * 512.0 / exp2(level); // outside the picture there is no coin
        one.a *= saturate(1.0 - max(past.x, past.y));
        sum += float4(one.rgb * one.a, one.a);
    }
    return float4(sum.rgb / max(sum.a, 0.001), sum.a / 20.0);
}

// ---------- Paper lanterns ----------
// Worked out per pixel, so they stay smooth at any size: a round paper body with ribs that curve
// the way you look at it, lettering that turns with it, a light inside, caps, and a tassel.
float4 Lantern(SIn i, float blur, float seen)
{
    int style = (int)(i.color1.w + 0.5); // 0 round with a tassel, 1 tall festival one, 2 plain round, 3 sky lantern
    float2 q = i.q / 0.70;               // room around it for the glow
    float px = max(length(ddx(q)), length(ddy(q)));
    float soft = max(px, blur * 1.3);
    float3 paper = i.color1.rgb;
    float tilt = i.rnd.y;                // above 0: seen from below
    bool pale = dot(paper, float3(0.3, 0.6, 0.1)) > 0.45;

    float2 mid = float2(0, style == 0 ? 0.20 : style == 3 ? 0.06 : 0.10);
    float H = style == 0 ? 0.56 : style == 1 ? 0.76 : style == 3 ? 0.84 : 0.68;
    float W = style == 0 ? 0.76 : style == 1 ? 0.52 : style == 3 ? 0.62 : 0.76;
    float2 p = q - mid;
    float h = clamp(p.y / H, -1.0, 1.0);
    float neck = style == 0 ? 0.40 : style == 1 ? 0.56 : 0.34;   // how wide the ends are
    float wide;
    if (style == 3) // a tall paper balloon, open at the bottom
        wide = W * (0.70 + 0.30 * smoothstep(-1.0, 0.35, h)) * sqrt(saturate(1.0 - pow(saturate((h - 0.30) / 0.72), 2.6)));
    else
        wide = W * lerp(neck, 1.0, pow(saturate(1.0 - pow(abs(h), style == 1 ? 3.6 : 2.4)), style == 1 ? 0.62 : 0.60));

    // The bamboo hoops bulge the paper a little.
    float x1 = clamp(p.x / max(wide, 0.01), -1.0, 1.0);
    float front = sqrt(saturate(1.0 - x1 * x1));
    float hoops = style == 1 ? 13.0 : style == 2 ? 11.0 : 0.0;
    float onIt = h + front * tilt * wide / H * 0.9;               // the height on the lantern this pixel shows
    float bulge = hoops > 0.0 ? abs(sin(onIt * hoops * 1.5707963)) : 1.0;
    float fine = saturate(1.0 - soft * hoops * 0.8);              // too small or blurred to see the hoops
    wide *= hoops > 0.0 ? lerp(1.0, 0.972 + 0.028 * abs(sin(h * hoops * 1.5707963)), fine) : 1.0;

    float side = (abs(p.x) - wide) * 0.92;
    float body = max(side, abs(p.y) - H);
    float inBody = smoothstep(soft, -soft, body);

    // ---- the paper, lit from inside ----
    float around = asin(clamp(x1, -0.999, 0.999)) + i.rnd.x;
    float3 N = normalize(float3(x1, -h * 0.45, front + 0.15));
    float heart = exp(-(p.x * p.x / (W * W) + (p.y + (style == 3 ? 0.55 : 0.12) * H) * (p.y + (style == 3 ? 0.55 : 0.12) * H) / (H * H)) * (style == 3 ? 1.5 : 1.9));
    float lit = (0.16 + 0.34 * front + 0.62 * heart) * i.rnd.z;
    float rib = 1.0;
    if (hoops > 0.0)
        rib = lerp(0.93, 0.62 + 0.38 * smoothstep(0.0, 0.42, bulge), fine);
    else
    {
        float ribs = style == 0 ? 9.0 : 2.0;
        float line2 = abs(sin(around * ribs * 0.5));
        float thin = saturate(1.0 - soft * ribs * 0.5 / max(front, 0.15));
        rib = lerp(0.95, 0.66 + 0.34 * smoothstep(0.0, style == 0 ? 0.30 : 0.06, line2), thin);
    }
    float grain = 0.96 + 0.08 * frac(sin(dot(floor(float2(around * 40.0, onIt * 60.0)), float2(12.98, 78.23))) * 43758.5);
    // Light coming through paper gets warmer and richer; near the flame it nearly burns out.
    float3 through = pow(max(paper, 0.004), 1.0 + 0.35 * (1.0 - saturate(lit)));
    float3 hot = lerp(paper, float3(1.0, 0.80, 0.45), pale ? 0.55 : 0.30);
    float3 glow = (through * lit + hot * pow(heart, 2.2) * (style == 3 ? 0.60 : 0.26)) * 1.10 * i.lamp.w;
    float day = 0.30 + 0.30 * saturate(dot(N, i.lamp.xyz));
    float3 col = (glow + paper * i.tint.rgb * day) * rib * lerp(1.0, grain, 0.5);
    col = 1.10 * (1.0 - exp(-col * 1.15)); // bright paper rolls off instead of burning out

    // ---- lettering: twice around, so one side always shows ----
    if (style < 2)
    {
        float turn = frac(around / 3.14159265 + 0.5) - 0.5;
        float big = style == 0 ? 0.46 : 0.42;
        float2 at = float2(turn * 3.14159265 * W, onIt * H) / big;
        float2 tuv = float2(at.x, -at.y) * 0.5 + 0.5;
        if (max(abs(at.x), abs(at.y)) < 0.98)
        {
            float level = log2(max(soft / big * 256.0 / max(front, 0.3), 1.0));
            float4 four = Surface.SampleLevel(Clamped, float3(tuv, style == 0 ? 68.0 : 69.0), level);
            float ink = i.rnd.w < 0.5 ? four.r : i.rnd.w < 1.5 ? four.g : i.rnd.w < 2.5 ? four.b : four.a;
            float3 inkCol = pale ? (style == 0 ? float3(0.62, 0.04, 0.03) : float3(0.05, 0.03, 0.03)) * (0.5 + 0.5 * lit) * i.lamp.w
                                 : float3(1.0, 0.72, 0.26) * (0.55 + 0.65 * lit) * i.lamp.w;
            col = lerp(col, inkCol * lerp(1.0, rib, 0.5), ink * 0.94);
        }
        // a painted band at both ends
        float band = smoothstep(0.70 - soft, 0.70 + soft, abs(onIt)) * (style == 1 ? 1.0 : 0.0);
        float3 bandCol = pale ? float3(0.72, 0.05, 0.04) : float3(0.06, 0.04, 0.04);
        col = lerp(col, (bandCol * lit * 1.1 * i.lamp.w + bandCol * i.tint.rgb * day) * rib, band * 0.92);
    }

    float a = inBody;
    float3 sum = col * inBody;

    // ---- the ends, string and tassel ----
    float3 trim = style == 1 ? float3(0.045, 0.035, 0.035) : float3(0.86, 0.58, 0.20);
    float3 trimLit = trim * (i.tint.rgb * 0.45 + 0.42 * i.lamp.w);
    if (style < 3)
    {
        float capW = W * neck * 1.02, capH = style == 1 ? 0.060 : 0.045;
        float bow = sqrt(saturate(1.0 - pow(p.x / capW, 2.0))) * capW * tilt;
        [loop] for (int e = 0; e < 2; e++)
        {
            float2 c = float2(p.x, p.y + bow * 0.9 - (e == 0 ? 1.0 : -1.0) * (H + capH * 0.55));
            float cap = smoothstep(soft, -soft, max(abs(c.x) - capW, abs(c.y) - capH));
            float shine = 0.55 + 0.9 * pow(saturate(1.0 - abs(p.x / capW + 0.35)), 2.0);
            sum = lerp(sum, trimLit * shine, cap);
            a = max(a, cap);
        }
        float cord = smoothstep(soft, -soft, abs(p.x) - 0.010) * step(H, p.y) * step(p.y, H + 0.24);
        sum = lerp(sum, trimLit * 0.8, cord * (1.0 - a));
        a = max(a, cord);
        if (style == 0)
        {
            // a knot, then silk threads that fan out and sway
            float2 k = float2(p.x, p.y + H + 0.13);
            float knot = smoothstep(soft, -soft, length(k) - 0.055);
            float down = saturate((-p.y - H - 0.17) / 0.46);
            float bend = 0.10 * down * down * sin(i.rnd.x * 3.0 + Cam.w * 1.3 * Fx.w);
            float fan = 0.045 + 0.055 * sqrt(down);
            float silk = smoothstep(soft, -soft, abs(p.x - bend) - fan) * step(0.001, down) * smoothstep(1.0, 0.93, down);
            float strand = lerp(0.8, 0.62 + 0.38 * sin((p.x - bend) / fan * 16.0), saturate(1.0 - soft * 40.0));
            float3 silkCol = float3(0.80, 0.07, 0.05) * (i.tint.rgb * 0.45 + 0.5 * i.lamp.w * (1.1 - 0.7 * down)) * strand;
            sum = lerp(sum, silkCol, silk);
            a = max(a, silk);
            sum = lerp(sum, trimLit * 1.1, knot);
            a = max(a, knot);
        }
    }
    else
    {
        // the open bottom: a dark rim, and the flame's light inside when seen from below
        float rimW = W * 0.70;
        float2 c = float2(p.x / rimW, (p.y + H) / max(rimW * abs(tilt), 0.018));
        float ring = length(c);
        float open = smoothstep(1.0 + soft * 3.0, 1.0 - soft * 3.0, ring);
        float3 inside = tilt > 0.0 ? float3(1.0, 0.62, 0.22) * (0.7 + 1.1 * exp(-ring * ring * 5.0)) * i.lamp.w * i.rnd.z : float3(0.25, 0.10, 0.03);
        sum = lerp(sum, inside, open);
        a = max(a, open);
        float edge = smoothstep(0.12 + soft * 3.0, 0.02, abs(ring - 1.0)) * 0.7;
        sum = lerp(sum, float3(0.16, 0.08, 0.03) * i.lamp.w, edge * a);
    }

    // The air around it catches the light.
    float reach = length(float2(q.x, (q.y - mid.y) * 0.92)) * 0.70;
    float air = pow(saturate(1.0 - reach / 0.98), 2.4) * Fx.y * 1.5 * i.rnd.z * i.lamp.w;
    float3 halo = lerp(paper, float3(1.0, 0.70, 0.35), 0.45) * air * (1.0 - a);
    float k2 = i.tint.a * seen;
    return float4((sum + halo) * k2, a * k2 * (1.0 - Mode.y));
}

float4 PSSheet(SIn i) : SV_Target
{
    float2 uv = float2(i.q.x, -i.q.y) * 0.5 + 0.5;
    float2 dx = ddx(uv), dy = ddy(uv);
    float seen = Seen(i.pos.xy, i.z, 14.0);
    if (seen <= 0)
        discard;
    int kind = SheetKind();
    float blur = i.color2.w;
    if (kind == 8)
        return Lantern(i, blur, seen);
    if (kind == 9)
        return PSSeedling(i, seen);

    float4 skin;
    float4 relief = float4(0.5, 0.5, 0.5, 0.5);
    if (kind == 7)
    {
        // Only what faces the camera.
        float3 face = normalize(cross(normalize(i.along), normalize(i.across)));
        if (face.z < 0)
            discard;
        float base = floor(i.color1.w + 0.5) * 4.0;
        if (i.rnd.w > 1.5)
        {
            // The rim has the color of the coin's edge. Coins from the game's icon get little grooves.
            float w = i.q.x / 10.0;
            float4 row = Coins.Load(int4((int)(w / 6.2831853 * 512.0 + 0.5) & 511, 0, (int)base + 1, 0));
            float grooves = Coins.Load(int4(0, 1, (int)base + 1, 0)).a;
            skin = Coins.SampleLevel(Clamped, float3(float2(cos(w), -sin(w)) * (row.a - 0.06) * 0.5 + 0.5, base), 3.0);
            skin = float4(skin.rgb / max(skin.a, 0.2), 1.0 - smoothstep(0.02, 0.10, blur));
            relief.x = 0.5 + 0.38 * sin(i.q.x * 11.0) * smoothstep(1.0, 0.7, abs(i.q.y)) * grooves;
        }
        else
        {
            float side = base + (i.rnd.w > 0.5 ? 2.0 : 0.0);
            skin = ReadCoin(i.q, side, blur, dx, dy);
            relief = Coins.SampleGrad(Fine, float3(uv, side + 1.0), dx * (1.0 + blur * 40.0), dy * (1.0 + blur * 40.0));
            if (max(abs(uv.x - 0.5), abs(uv.y - 0.5)) > 0.497)
                relief.xy = 0.5; // flat outside the picture
        }
    }
    else if (kind == 3)
    {
        bool dot2 = i.rnd.z > 0.86;
        float2 q = abs(i.q) - float2(0.40 + 0.22 * i.rnd.x, 0.92);
        float s = dot2 ? length(i.q) - 0.75 : max(q.x, q.y);
        float px1 = max(length(dx), length(dy)) * 2.0;
        skin = float4(1, 0, 0, smoothstep(blur + px1, -blur, s));
    }
    else
    {
        float layer = i.color1.w;
        if (kind == 6 && cross(i.along, i.across).z < 0) // the back of the note, the right way round
        {
            layer += 1.0;
            i.q.x = -i.q.x;
            uv.x = 1.0 - uv.x;
            dx.x = -dx.x;
            dy.x = -dy.x;
        }
        if (kind == 0 && i.rnd.w > 0.5) // one of the snowflakes that share a layer
        {
            float2 cell = float2(fmod(i.rnd.w - 1.0, 2.0), floor((i.rnd.w - 1.0) / 2.0));
            skin = ReadQuarter(uv, cell, layer * 2.0, blur, dx, dy);
            relief = Surface.SampleGrad(Fine, float3((cell + clamp(uv, 0.01, 0.99)) * 0.5, layer * 2.0 + 1.0), dx * 0.5 * (1.0 + blur * 40.0), dy * 0.5 * (1.0 + blur * 40.0));
        }
        else
        {
            skin = ReadSheet(i.q, layer * 2.0, blur, dx, dy);
            relief = Surface.SampleGrad(Fine, float3(uv, layer * 2.0 + 1.0), dx * (1.0 + blur * 40.0), dy * (1.0 + blur * 40.0));
        }
    }
    if (skin.a <= 0.004)
        discard;

    float3 T = normalize(i.along), B = normalize(i.across);
    float3 N = normalize(cross(T, B));
    float2 bump = (relief.xy * 2.0 - 1.0) * (kind == 1 ? 0.55 : 0.9) * (1.0 - saturate(blur * 1.5));
    N = normalize(N * sqrt(saturate(1.0 - dot(bump, bump))) + T * bump.x + B * bump.y);
    bool back = N.z < 0;
    if (back)
        N = -N;
    float3 L = i.lamp.xyz;
    float lit = dot(N, L);
    float3 H = normalize(L + float3(0, 0, 1));
    float ndh = saturate(dot(N, H));
    float edgeOn = pow(1.0 - saturate(N.z), 3.0);
    float2 here = i.pos.xy / Screen.xy;
    float3 around = LightTex.SampleLevel(Clamped, here + float2(N.x, -N.y) * 0.34, 0).rgb;

    float3 col;
    float alpha = skin.a;
    if (kind == 0) // ice: clear in the middle, bright where it bends the light
    {
        float3 through = LightTex.SampleLevel(Clamped, here - float2(N.x, -N.y) * 0.22, 0).rgb;
        float facet = pow(ndh, 30.0) * 0.9 + pow(saturate(dot(reflect(float3(0, 0, -1), N), normalize(L + float3(0.5, 0.3, 0)))), 14.0) * 0.6;
        float slope = saturate(length(bump) * 1.5);
        col = lerp(through * 0.9 + 0.12, i.color1.rgb * i.tint.rgb, saturate(0.42 + 0.42 * skin.g + 0.35 * slope));
        col += (facet + 0.25 * edgeOn) * i.tint.rgb + around * 0.18;
        alpha *= saturate(0.40 + 0.45 * skin.g + 0.45 * slope + 0.20 * skin.b + facet * 0.6);
    }
    else if (kind == 3)
    {
        bool foil = i.rnd.y < 0.55;
        float3 base = i.color1.rgb * (back ? 0.86 : 1.0);
        if (foil)
        {
            // Mirrors the picture, and flashes when it catches the light.
            float flash = pow(ndh, 40.0) * 1.6 + pow(ndh, 9.0) * 0.45;
            col = base * (0.28 + 0.55 * saturate(lit) + 0.75 * around) + (0.35 + 0.65 * base) * flash;
        }
        else
        {
            col = base * (0.42 + 0.62 * saturate(lit)) + 0.10 * pow(ndh, 8.0);
        }
        col *= i.tint.rgb;
    }
    else if (kind == 7) // metal: mirrors what's around it and flashes as it turns
    {
        float3 metal = skin.rgb * lerp(float3(1, 1, 1), i.color1.rgb, 0.8);
        float flash = (pow(ndh, 60.0) * 1.5 + pow(ndh, 10.0) * 0.40) * (1.0 - 0.6 * saturate(blur * 3.0));
        col = metal * (0.42 + 0.60 * saturate(lit) + 0.55 * around) + (0.25 + 0.75 * metal) * flash;
        col *= i.tint.rgb;
    }
    else if (kind == 6 && i.color1.w > 20.0) // real notes keep their own colors
    {
        float3 paper = skin.rgb * lerp(i.color1.rgb, i.color2.rgb, 0.5);
        col = paper * (0.66 + 0.50 * saturate(lit * 0.85 + 0.15)) + paper * saturate(-lit) * 0.12 + 0.05 * pow(ndh, 12.0) * (0.4 + around);
        col *= i.tint.rgb;
    }
    else if (kind >= 4)
    {
        float3 albedo = lerp(i.color1.rgb, i.color2.rgb, skin.g) * skin.r;
        float3 ink = kind == 4 ? albedo * float3(0.93, 0.86, 0.76) : kind == 5 ? float3(0.045, 0.035, 0.045) : i.color1.rgb * float3(0.10, 0.27, 0.17);
        albedo = lerp(albedo, ink, skin.b);
        float low = kind == 4 ? 0.74 : 0.62;
        float glow = saturate(-lit) * (1.0 - skin.b);
        col = albedo * (low + (1.18 - low) * saturate(lit * 0.85 + 0.15)) + albedo * glow * (kind == 6 ? 0.15 : 0.45);
        col += (kind == 5 ? (0.30 * pow(ndh, 14.0) + 0.20 * edgeOn) * (0.3 + i.color2.rgb * 0.7) * (1.0 - 0.7 * skin.b) : 0.08 * pow(ndh, 12.0)) * (0.4 + around);
        col *= i.tint.rgb;
    }
    else
    {
        float3 albedo = lerp(i.color1.rgb, i.color2.rgb, skin.g);
        bool rose = kind == 1 && Mode.w > 31.5;
        if (rose)
            albedo = lerp(albedo, float3(0.86, 0.72, 0.42), skin.b * 0.55); // the pale foot of the petal
        else if (kind == 1)
            albedo = lerp(albedo, albedo * float3(0.93, 0.52, 0.62), skin.b * 0.75); // deeper pink at the base
        else
            albedo = lerp(albedo, albedo * 0.35 + float3(0.10, 0.055, 0.02), skin.b * 0.5); // dry, brown edges and spots
        albedo *= skin.r;
        if (back)
            albedo = lerp(albedo, dot(albedo, float3(0.3, 0.6, 0.1)).xxx, 0.10) * (kind == 1 ? 0.98 : 0.94) + 0.01;
        // Thin things glow a little when the light is behind them.
        float glow = saturate(-lit) * (1.0 - 0.6 * relief.z);
        float soft2 = rose ? 0.50 : kind == 1 ? 0.80 : 0.66;
        float3 shade = soft2 + (1.20 - soft2) * saturate(lit * 0.85 + 0.15);
        col = albedo * shade;
        col += albedo * albedo * glow * (kind == 1 ? 0.55 : 0.85);
        if (rose) // velvet: it lights up where it curves away
            col += (albedo * 1.3 + 0.03) * pow(1.0 - saturate(N.z), 1.6) * (0.35 + around) + 0.05 * pow(ndh, 6.0) * around;
        else
            col += (kind == 1 ? 0.06 * pow(ndh, 10.0) + 0.10 * edgeOn : 0.13 * pow(ndh, 26.0) + 0.03 * edgeOn) * (0.4 + around);
        col *= i.tint.rgb;
    }

    float k = saturate(alpha) * i.tint.a * seen;
    float d2 = dot(i.q, i.q);
    float3 extra = Fx.y * i.color1.rgb * exp(-d2 * 1.6) * 0.6 * i.tint.a * seen * skin.a;
    return float4(col * k + extra, k * (1.0 - Mode.y));
}

// ---------- The light of the picture: a tiny, very blurred copy ----------

struct FullOut
{
    float4 pos : SV_Position;
    float2 uv : TEXCOORD0;
};

FullOut VSFull(uint id : SV_VertexID)
{
    FullOut o;
    float2 uv = float2((id << 1) & 2, id & 2);
    o.uv = uv;
    o.pos = float4(uv * float2(2, -2) + float2(-1, 1), 0, 1);
    return o;
}

float4 PSLight(FullOut i) : SV_Target
{
    float3 sum = 0;
    float total = 0;
    float aspect = Screen.y / Screen.x;
    [loop] for (int y = -6; y <= 6; y++)
        [loop] for (int x = -6; x <= 6; x++)
        {
            float w = exp(-(x * x + y * y) / 18.0);
            sum += Tex0.SampleLevel(Clamped, i.uv + float2(x * aspect, y) * 0.014, 0).rgb * w;
            total += w;
        }
    return float4(sum / total, 1);
}

// ---------- On your characters: mud and frost. And a magic circle on the floor, and ice on the lens ----------
// One pass over the whole picture. The depth says where each spot is in the world; on a character, the closest
// bone says where on the body that is, so the pattern stays put on the skin and clothes in every pose.

float3 Hash3(int3 p)
{
    uint3 r = Scramble((uint3)(p + 30000));
    return float3(r >> 8u) / 16777216.0;
}

float Noise3(float3 p)
{
    float3 n = floor(p), f = p - n;
    f = f * f * (3.0 - 2.0 * f);
    int3 c = (int3)n;
    float4 a = float4(Hash3(c).x, Hash3(c + int3(1, 0, 0)).x, Hash3(c + int3(0, 1, 0)).x, Hash3(c + int3(1, 1, 0)).x);
    float4 b = float4(Hash3(c + int3(0, 0, 1)).x, Hash3(c + int3(1, 0, 1)).x, Hash3(c + int3(0, 1, 1)).x, Hash3(c + int3(1, 1, 1)).x);
    float4 z = lerp(a, b, f.z);
    float2 y = lerp(z.xy, z.zw, f.y);
    return lerp(y.x, y.y, f.x);
}

// Splats of one size: how thick the mud is here (0 = none). share = how many of the places have one.
float Splats(float3 p, float cell, float share, float rough, float grow)
{
    float3 q = p / cell;
    float3 n = floor(q - 0.5);
    float best = 0;
    [loop] for (int k = 0; k < 8; k++)
    {
        float3 c = n + float3(k & 1, (k >> 1) & 1, k >> 2);
        float3 h = Hash3((int3)c);
        if (h.z > share)
            continue;
        float3 g = Hash3((int3)c + 517);
        float3 to = q - (c + 0.28 + 0.44 * g);
        float r = (0.15 + 0.40 * h.x * h.x) * smoothstep(0.0, 0.16, share - h.z); // fewer further up: they get smaller, never cut off
        float d = length(to);
        if (d >= max(min(r * (1.0 + rough * 0.95) * grow, 0.76), 0.02))
            continue; // too far away, however its edge turns out
        // Thrown mud: uneven edges, some with fingers.
        float3 dir = to / max(d, 0.001);
        float wave = Noise3(dir * (1.6 + 2.6 * h.y) + g * 50.0);
        r = min(r * (1.0 + rough * (wave - 0.5) * 1.9) * grow, 0.76); // no further than the neighbors we look at
        best = max(best, saturate(1.0 - d / max(r, 0.02)) * (0.4 + r * 1.5));
    }
    return best;
}

// Up to three sizes of splats on top of each other.
float Field(float3 p, int count, float3 cell, float3 share, float3 rough, float3 grow, float3 gain)
{
    float best = 0;
    [loop] for (int n = 0; n < count; n++)
        if (share[n] > 0.0)
            best = max(best, gain[n] * Splats(p + n * 3.1, cell[n], share[n], rough[n], grow[n]));
    return best;
}

// Little stars of ice needles, each growing out of its own spot. x = how close to the needles, y = away from the star's middle.
float2 Needles(float3 q)
{
    float3 n = floor(q);
    float near1 = 9.0, near2 = 9.0;
    float3 from = float3(0, 1, 0), own = 0;
    [loop] for (int x = -1; x <= 1; x++)
        [loop] for (int y = -1; y <= 1; y++)
            [loop] for (int z = -1; z <= 1; z++)
            {
                float3 c = n + float3(x, y, z);
                float3 h = Hash3((int3)c);
                float3 to = q - (c + h);
                float d = length(to) * (0.75 + 0.5 * h.y);
                if (d < near1)
                {
                    near2 = near1;
                    near1 = d;
                    from = to;
                    own = h;
                }
                else
                    near2 = min(near2, d);
            }
    float far0 = length(from);
    float3 dir = from / max(far0, 0.001);
    float ray = 1.0 - abs(Noise3(dir * 6.5 + own * 60.0) * 2.0 - 1.0);
    float ray2 = 1.0 - abs(Noise3(dir * 15.0 + own * 90.0) * 2.0 - 1.0);
    float line2 = max(pow(ray, 5.0), 0.7 * pow(ray2, 5.0) * smoothstep(0.15, 0.5, far0));
    return float2(saturate(line2 * (1.0 - 0.45 * saturate(far0))), smoothstep(0.0, 0.25, near2 - near1));
}

// The same, flat, for ice on glass: straight needles.
float2 Ferns(float2 q, float seed)
{
    float2 n = floor(q);
    float near1 = 9.0, near2 = 9.0;
    float2 from = float2(0, 1);
    float3 own = 0;
    [loop] for (int x = -1; x <= 1; x++)
        [loop] for (int y = -1; y <= 1; y++)
        {
            float2 c = n + float2(x, y);
            float3 h = Hash3(int3((int2)c, (int)seed));
            float2 to = q - (c + h.xy);
            float d = length(to) * (0.7 + 0.6 * h.z);
            if (d < near1)
            {
                near2 = near1;
                near1 = d;
                from = to;
                own = h;
            }
            else
                near2 = min(near2, d);
        }
    float far0 = length(from), ang = atan2(from.y, from.x) + 3.14159265;
    // A handful of long needles, with little ones leaving them at an angle.
    float arms = 9.0 + floor(own.z * 6.0);
    float a1 = ang / 6.2831853 * arms;
    float which1 = floor(a1);
    float off = (a1 - which1 - 0.5 - 0.5 * (Hash3(int3((int)which1, (int)(own.x * 997.0), 5)).x - 0.5)) * 6.2831853 / arms * far0; // sideways from the needle
    float arm = smoothstep(0.022, 0.0, abs(off)) * smoothstep(0.75, 0.35, far0);
    float side = frac((far0 - abs(off) * 0.9) * 11.0);
    float twig = smoothstep(0.30, 0.05, abs(side - 0.5)) * smoothstep(0.16, 0.02, abs(off)) * 0.7;
    return float2(saturate(max(arm, twig)), smoothstep(0.0, 0.2, near2 - near1));
}

// Frost: x = how much there is, y = its relief (needles and rime).
float2 FrostAt(float3 p, float much, float size)
{
    float broad = Noise3(p * 8.0 / size) * 0.55 + Noise3(p * 21.0 / size) * 0.30 + Noise3(p * 60.0 / size) * 0.15;
    float2 a = Needles(p / (0.052 * size)), b = Needles(p / (0.019 * size) + 4.0);
    float rime = Noise3(p * 420.0 / size) * 0.6 + Noise3(p * 900.0 / size) * 0.4; // fine white grains
    float relief = saturate(max(a.x, b.x * 0.75) * 0.95 + 0.30 * rime);
    float have = much * 1.60 - broad - 0.12 + 0.20 * (relief - 0.45);
    return float2(smoothstep(0.0, 0.34, have), relief);
}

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

float3 TurnBy(float4 q, float3 v) { return v + 2.0 * cross(q.xyz, cross(q.xyz, v) + q.w * v); }

// A straight line of the circle's star.
float Line2(float2 p, float2 a, float2 b, float wide, float px) { return smoothstep(wide + px, wide - px, Segment(p, a, b)); }

float4 PSCover(FullOut i) : SV_Target
{
    float2 full = DepthUv.xy * DepthUv.zw;
    float2 spot = i.uv * full - 0.5;
    int2 at = (int2)floor(spot);
    float2 f = spot - floor(spot);
    // Smooth between the depth's own pixels, except across an edge.
    float d00 = DepthAt(at), d10 = DepthAt(at + int2(1, 0)), d01 = DepthAt(at + int2(0, 1)), d11 = DepthAt(at + int2(1, 1));
    int2 closest = int2(i.uv * full);
    float exact = DepthAt(closest);
    float lo = min(min(d00, d10), min(d01, d11)), hi = max(max(d00, d10), max(d01, d11));
    float z = hi - lo < exact * 0.02 ? lerp(lerp(d00, d10, f.x), lerp(d01, d11, f.x), f.y) : exact;
    float3 P = RayAt(i.uv) * z;
    bool someone = Screen.w > 0.5 ? (StencilTex.Load(int3(closest, 0)).g & 8u) != 0 : true;

    // Which way the surface looks: from the neighbors that are on the same surface.
    float2 texel = 1.0 / full;
    float2 uv0 = (closest + 0.5) * texel;
    float l = DepthAt(closest - int2(2, 0)), r = DepthAt(closest + int2(2, 0)), u = DepthAt(closest - int2(0, 2)), b = DepthAt(closest + int2(0, 2));
    float3 P0 = RayAt(uv0) * exact;
    float3 dx = abs(r - exact) < abs(l - exact) ? RayAt(uv0 + float2(texel.x * 2.0, 0)) * r - P0 : P0 - RayAt(uv0 - float2(texel.x * 2.0, 0)) * l;
    float3 dy = abs(u - exact) < abs(b - exact) ? RayAt(uv0 - float2(0, texel.y * 2.0)) * u - P0 : P0 - RayAt(uv0 + float2(0, texel.y * 2.0)) * b;
    float3 N = normalize(cross(dx, dy) + 1e-9);
    if (dot(N, P) > 0)
        N = -N;

    bool painted = Misc.z > 0 && z > Misc.z * 0.985;
    if (painted)
    {
        // BillyDrop painted over the floor: the circle lies where the floor was.
        float3 ray = RayAt(i.uv);
        float down = ray.y < -0.001 ? Ring.y / ray.y : 1e6;
        if (down > 0.0 && down < 200.0)
        {
            z = down;
            P = ray * z;
            N = float3(0, P.y > 0 ? -1 : 1, 0);
            someone = false;
        }
    }
    float3 wide = Bodies.w > 0.5 ? LightTex.SampleLevel(Clamped, i.uv, 0).rgb : float3(0.55, 0.55, 0.55);
    float amb = max(wide.r, max(wide.g, wide.b));
    float3 light = lerp(float3(1, 1, 1), clamp(0.30 + 0.95 * amb, 0.0, 1.05) * lerp(float3(1, 1, 1), wide / max(amb, 0.03), 0.5 * saturate(amb * 4.0)), saturate(max(Mode.z, 0.6)));
    float3 g3 = float3(0.3, 0.5, 0.2);
    float2 slope = float2(dot(LightTex.SampleLevel(Clamped, i.uv + float2(0.09, 0), 0).rgb - LightTex.SampleLevel(Clamped, i.uv - float2(0.09, 0), 0).rgb, g3),
                          dot(LightTex.SampleLevel(Clamped, i.uv - float2(0, 0.16), 0).rgb - LightTex.SampleLevel(Clamped, i.uv + float2(0, 0.16), 0).rgb, g3)) * 3.0;
    slope /= max(1.0, length(slope) / 1.2);
    float3 L = normalize(CamRight.xyz * slope.x + CamUp.xyz * slope.y + float3(0, 0.55, 0) - CamFwd.xyz * 0.62);
    float3 V = -normalize(P);

    float3 sum = 0;
    float cover = 0;

    // ---- on the body ----
    float best = 1e6, second = 1e6, third = 1e6;
    int which = -1, which2 = -1, which3 = -1;
    if (someone && Wanted.x > 0.5 && Coat.x > 0.5)
    {
        [loop] for (int body = 0; body < (int)Bodies.x; body++)
        {
            float3 hip = P - Bones[body * 72].xyz;
            if (dot(hip, hip) > 4.0)
                continue;
            [loop] for (int n = 0; n < 24; n++)
            {
                int row = (body * 24 + n) * 3;
                float3 A = Bones[row].xyz, ab = Bones[row + 1].xyz - A, ap = P - A;
                float d = length(ap - ab * saturate(dot(ap, ab) / max(dot(ab, ab), 1e-6)));
                if (n == 5)
                    d = max(d - 0.05, 0.0); // the head is round
                if (d < best)
                {
                    third = second; which3 = which2;
                    second = best; which2 = which;
                    best = d; which = row;
                }
                else if (d < second)
                {
                    third = second; which3 = which2;
                    second = d; which2 = row;
                }
                else if (d < third)
                {
                    third = d; which3 = row;
                }
            }
        }
    }
    int stuff = (int)(Coat.x + 0.5);
    bool blood = stuff == 4, slime = stuff == 5, sweat = stuff == 6; // the first two are thick like mud, sweat is clear like water
    bool mud = stuff == 1 || blood || slime, water = stuff == 3 || sweat, frost = stuff == 2;
    float2 h = 0, soak = 0;
    float3 dirt = 0; // patches of other soil, grains, little stones
    float moist = 0; // sweat: how much the skin glows
    // Props: only what's inside their box. A hand that holds one stays a hand.
    int box = -1;
    float3 inBox = 0;
    if (Wanted.x > 0.5 && Coat.x > 0.5 && !painted)
    {
        [loop] for (int b1 = 0; b1 < (int)Goo.y; b1++)
        {
            float4 mid4 = Boxes[b1 * 3], extent4 = Boxes[b1 * 3 + 1];
            float3 at3 = TurnBy(Boxes[b1 * 3 + 2], P - mid4.xyz);
            float3 out3 = abs(at3) - extent4.xyz - 0.008;
            bool ground = P.y < extent4.w + 0.025 && N.y > 0.7; // the floor it stands on
            bool body = Screen.w > 0.5 && someone && (mid4.w < 0.5 || best < 0.055);
            if (max(out3.x, max(out3.y, out3.z)) < 0.0 && !ground && !body)
            {
                box = b1;
                inBox = at3;
            }
        }
    }
    if (box >= 0)
    {
        which = box * 3;
        best = second = third = 0;
        which2 = which3 = -1;
    }
    else if (which >= 0 && On[which / 288][(which / 72) & 3] < 0.5)
        which = -1; // this one stays clean
    if (which >= 0 && best < (Screen.w > 0.5 ? 0.55 : 0.17)) // without the game's marks it could also be a wall
    {
        // Soft where one bone's part goes over into the next one's: everything about as close has a say.
        float3 parts = float3(1.0, which2 >= 0 ? saturate(1.0 - (second - best) / 0.022) : 0.0, which3 >= 0 ? saturate(1.0 - (third - best) / 0.022) : 0.0);
        parts *= parts;
        parts /= parts.x + parts.y + parts.z;
        float body0 = floor((float)which / 72.0) * 72.0;
        bool face = box < 0 && which == (int)body0 + 15;
        // Hair and ears have their own amount; the face in front of them hasn't.
        float4 faceAt = FaceAt[(which / 72) & 7];
        float aroundFace = box < 0 ? smoothstep(0.85, 1.20, length(P - faceAt.xyz) / max(abs(faceAt.w), 0.001)) : 0.0;
        [loop] for (int turn = 0; turn < 3; turn++)
        {
float part = parts[turn];
            if (part <= 0.001)
                continue;
            int row = turn == 0 ? which : turn == 1 ? which2 : which3;
            float hair = box < 0 && (row / 3) % 24 == 5 ? lerp(faceAt.w > 0.0 ? Coat2.w : 1.0, Coat2.w, aroundFace) : 1.0;
            if (hair < 0.01)
                continue;
            // Where on the body this is, not how high it is right now: a boot keeps its mud when you lift it.
            float3 bone1 = Bones[row + 1].xyz - Bones[row].xyz;
            float along = saturate(dot(P - Bones[row].xyz, bone1) / max(dot(bone1, bone1), 1e-6));
            float up = lerp(frac(Bones[row].w), frac(Bones[row + 1].w), along) / 0.9;
            float outer = lerp(floor(Bones[row].w), floor(Bones[row + 1].w), along) / 100.0;
            float4 turned = Bones[row + 2];
            float3 own = TurnBy(turned, P - Bones[row].xyz);
            float shift = (float)((row / 3) % 24) * 1.37 + On[row / 288][(row / 72) & 3] * 2.71; // other splats on every part
            float3 downhill = TurnBy(turned, normalize(bone1 + float3(0, 1e-5, 0)));
            if (box >= 0) // a prop: its own up and down, and its corners count as far out
            {
                float3 size3 = max(Boxes[box * 3 + 1].xyz, 0.01);
                turned = Boxes[box * 3 + 2];
                own = inBox;
                shift = 40.0 + box * 3.3;
                up = saturate(inBox.y / size3.y * 0.5 + 0.5);
                float3 far3 = abs(inBox) / size3;
                outer = saturate(max(far3.x, max(far3.y, far3.z)) * 1.4 - 0.4);
                downhill = float3(0, 1, 0);
            }
            else if ((row / 3) % 24 == 5) // the head turns on its neck, but the drips stay: along its own nearest axis
            {
                float3 most = abs(downhill);
                downhill = most.x > most.y && most.x > most.z ? float3(1, 0, 0) : most.y > most.z ? float3(0, 1, 0) : float3(0, 0, 1);
            }
            // The runnier it is, the longer the drips, down the arms and legs. This comes before the shift:
            // that's far away, so the smallest turn of a wrist would make everything slide.
            if (mud)
                own -= downhill * dot(own, downhill) * 0.80 * Goo.x;
            own += shift + frac(Misc.x * 0.61803) * 20.0; // Shuffle: other splats
            if (!frost)
            {
                // Mud, thrown up from the wheels: caked at the bottom, less and less further up.
                // Water, a wave: soaked at the bottom, splashes further up, and drops that stay on the skin.
                float reach = max(Coat.z, 0.05), size = Coat.w;
                float much = Coat.y * (blood ? 0.80 : slime ? 0.55 + 1.15 * up * up : sweat ? 0.45 + 0.65 * up : water ? 0.62 + 1.45 * exp(-up * up * 5.0 / (reach * reach)) : 0.42 + 1.75 * exp(-up * up * 7.0 / (reach * reach))) * (slime || sweat ? smoothstep(1.02 - 0.55 * reach, 1.22 - 0.55 * reach, up + 0.1) : smoothstep(1.35, 0.75, up / reach * 0.62)); // slime and sweat come from the top
                much *= hair;
                float share = saturate(much);
                float3 warped = own + (float3(Noise3(own * 55.0), Noise3(own * 55.0 + 9.0), Noise3(own * 55.0 + 21.0)) - 0.5) * 0.012;
                float crust = Noise3(warped * 13.0 / size) * 0.60 + Noise3(warped * 34.0 / size) * 0.40;
                float thick = Field(water ? own : warped, water ? 2 : 3, (sweat ? float3(0.015, 0.0075, 1.0) : water ? float3(0.022, 0.011, 1.0) : slime ? float3(0.130, 0.058, 0.030) : float3(0.150, 0.062, 0.026)) * size,
                    share * (water ? float3(0.45, 0.55, 0.0) : float3(0.95, 0.85, 0.75)), water ? float3(0.12, 0.10, 0.0) : lerp(float3(0.85, 0.40, 0.32), float3(0.22, 0.12, 0.08), Goo.x),
                    water ? 0.85 : 1.0, water ? float3(1.0, 0.7, 0.0) : float3(1.0, 0.75, 0.50));
                if (mud && !blood) // where it's thickest it runs together into a crust
                    thick = max(thick, saturate((much - 1.70 + crust * 1.30) * 1.6));
                h.x += part * thick;
                if (Goo.z > 0.0 && stuff == 1)
                    dirt += part * float3(Noise3(own * 21.0) * 0.55 + Noise3(own * 62.0) * 0.45, Noise3(own * 430.0) * 0.6 + Noise3(own * 950.0) * 0.4,
                        max(Splats(own + 5.0, 0.021, 0.34 * Goo.z, 0.35, 0.62), 0.8 * Splats(own + 11.0, 0.010, 0.42 * Goo.z, 0.35, 0.70)));
                moist += sweat ? part * share : 0.0;
                float soaked = Bodies.y;
                if (soaked > 0.0)
                {
                    // The water soaks out of the same splats into the cloth around them, and runs down a bit.
                    float3 low = warped + TurnBy(turned, float3(0, water ? 0.014 : 0.008, 0));
                    float wide1 = water ? 1.5 : 1.0, far1 = 1.35 + 0.95 * soaked;
                    float w = Field(low, 2, float3(0.150, 0.062, 1.0) * size * wide1, share * float3(0.95, 0.85, 0.0), float3(0.45, 0.25, 0.0), float3(far1, far1 * 1.25, 1.0), 1.0);
                    // Fuzzy, uneven edges, the way water creeps along threads.
                    w = smoothstep(0.0, 0.50, w - 0.16 * (Noise3(own * 40.0) * 0.6 + Noise3(own * 130.0) * 0.4));
                    if (!blood)
                        w = max(w, smoothstep(0.0, 0.55, much - 1.25 - 0.35 * soaked + crust * 1.10));
                    float folds = 1.0 - abs(Noise3(own * float3(34.0, 17.0, 34.0) + 3.0) * 2.0 - 1.0); // cloth that clings
                    soak += part * float2(w, folds * folds);
                }
            }
            else
            {
                // Fingers, toes and the nose freeze first.
                float much = hair * Coat.y * saturate(0.24 + 0.76 * outer + (Coat.z - 1.0) * 0.8);
                h += part * FrostAt(own, much, Coat.w);
            }
        }
        // Keep faces clear: not on the skin either. A hand on the cheek keeps its own.
        int near1 = (which / 3) % 24;
        if (box < 0 && faceAt.w > 0.0 && (near1 == 4 || near1 == 5))
        {
            float open = aroundFace;
            h *= open;
            soak *= open;
            moist *= open;
        }
        if (face)
            soak.x *= water ? 0.40 : 0.25; // skin and hair get shiny, but hardly darker
    }
    float wetCloth = mud ? soak.x * saturate(Bodies.y * 1.7) : water ? soak.x * saturate(Bodies.y * 1.3) : 0.0;
    // The relief, from how it changes on screen. (Out here: that can't be asked for inside a branch.)
    float3 px = ddx(P), py = ddy(P);
    float height = mud ? sqrt(saturate(h.x)) * (blood ? 0.004 : slime ? 0.018 : 0.0105) * lerp(1.1, 0.35, Goo.x) * Coat.w + wetCloth * soak.y * 0.0035 : water ? sqrt(saturate(h.x)) * 0.0045 * Coat.w + wetCloth * soak.y * 0.0035 : h.x * (0.3 + 0.7 * h.y) * 0.0020 * Coat.w;
    // Too far away to see single grains: they'd only flicker.
    float metre = Screen.y * abs(CamUp.w) * 0.5 / max(z, 0.05); // pixels per metre
    float grit = stuff == 1 ? Goo.z : 0.0, near2 = saturate(metre * 0.0022 - 0.35);
    float stone = smoothstep(0.04, 0.22, dirt.z) * grit * smoothstep(0.10, 0.25, h.x);
    if (grit > 0.0)
        height += smoothstep(0.02, 0.12, h.x) * (dirt.y * 0.0016 * near2 + dirt.x * 0.0030 + stone * 0.0032) * grit;
    float2 climb = float2(ddx(height), ddy(height));
    float3 fromRing = P - Ring.xyz;
    float rr = length(fromRing.xz) / max(Ring.w, 0.01);
    float px1 = z * 2.0 / (abs(CamUp.w) * Screen.y) / max(Ring.w, 0.01) / max(-dot(N, normalize(P)), 0.15) * 0.8;
    if (h.x > 0.0 || wetCloth > 0.0 || moist > 0.0)
    {
        float3 r1 = cross(py, N), r2 = cross(N, px);
        float det = dot(px, r1);
        float3 grad = (climb.x * r1 + climb.y * r2) * (det < 0 ? -1.0 : 1.0);
        float edgeOk = step(max(abs(px.x) + abs(px.y) + abs(px.z), abs(py.x) + abs(py.y) + abs(py.z)), z * 0.02);
        float3 Nb = normalize(N * abs(det) - grad * edgeOk + N * 1e-9);
        if (dot(Nb, N) < 0.1)
            Nb = N;
        float lit = saturate(dot(Nb, L) * 0.6 + 0.4);
        float ndh = saturate(dot(Nb, normalize(L + V)));
        if (water)
        {
            // Wet cloth and skin, with clear drops: a bright spot, and a darker edge where they bend the light.
            float drop = smoothstep(0.02, 0.16, h.x), damp = saturate(wetCloth);
            float gleam = (pow(ndh, 26.0) * 0.46 + pow(ndh, 7.0) * 0.08 + pow(1.0 - saturate(dot(Nb, V)), 4.0) * 0.10) * (0.35 + 0.65 * amb);
            float glint = pow(ndh, 48.0) * 1.5 + 0.22 * saturate(-dot(Nb, L) * 0.5 + 0.5) * saturate(dot(Nb, V));
            // Sweat: skin glows all over, not just where it's wet.
            if (sweat)
                gleam = (pow(ndh, 12.0) * 0.40 + pow(ndh, 40.0) * 0.35 + pow(1.0 - saturate(dot(Nb, V)), 3.0) * 0.14) * (0.35 + 0.65 * amb);
            float glowing = max(damp, moist);
            sum = (gleam * glowing * (1.0 - drop) + glint * drop) * light * Bodies.z;
            cover = saturate(damp * 0.44 * (1.0 - drop) + drop * (0.05 + 0.26 * (1.0 - saturate(dot(Nb, V)))));
        }
        else if (mud)
        {
            float m = smoothstep(0.02, 0.12, h.x);
            float dry = saturate(1.0 - Coat1.w);
            float3 c = lerp(Coat1.rgb, Coat2.rgb, saturate(h.x * 1.1));
            c *= lerp(0.78, 1.0, dry) * (0.45 + 0.85 * lit);
            if (grit > 0.0)
            {
                // Real dirt: other soil in patches, sand, little stones, and it dries pale and crusty from the edges in.
                float3 ochre = float3(1.30, 1.12, 0.80), clay = float3(0.80, 0.84, 0.92);
                c *= lerp(float3(1, 1, 1), lerp(clay * 0.72, ochre * 1.18, smoothstep(0.28, 0.72, dirt.x)), grit);
                c = lerp(c, dot(c, float3(0.35, 0.55, 0.10)) * float3(1.12, 1.0, 0.84), 0.38 * grit); // less orange
                float crumb = (1.0 - smoothstep(0.08, 0.55, h.x + 0.35 * (dirt.x - 0.5))) * grit;
                c = lerp(c, (dot(c, float3(0.3, 0.6, 0.1)) * 0.5 + c * 0.5) * 1.75 + 0.015, crumb * 0.65);
                float grain = (dirt.y - 0.5) * near2 * grit;
                c *= 1.0 + grain * 1.5;
                c = lerp(c, float3(0.50, 0.43, 0.33) * (0.45 + 0.70 * lit), smoothstep(0.66, 0.78, dirt.y) * 0.55 * near2 * grit);
                float3 rock = lerp(float3(0.27, 0.26, 0.25), float3(0.44, 0.38, 0.31), smoothstep(0.35, 0.65, dirt.x)) * (0.40 + 0.80 * lit) * (0.85 + 0.3 * dirt.y);
                c = lerp(c, rock, stone * 0.85);
            }
            float wet = pow(ndh, lerp(14.0, 70.0, Coat1.w)) * Coat1.w * 0.85 * Bodies.z * lerp(1.0, 0.15 + 0.85 * smoothstep(0.45, 0.75, dirt.x) * (0.4 + 0.8 * dirt.y), grit); // only the wet patches glisten
            c = c * light + wet * light * (0.35 + 0.65 * wide);
            m *= 0.97 * lerp(1.0, 0.58 + 0.42 * saturate(h.x * 2.2), Goo.x); // thin where it runs
            if (slime) // clear goo: you see through where it's thin, light gets stuck in it, and its rim is brighter
            {
                float rim2 = pow(1.0 - saturate(dot(Nb, V)), 2.0);
                c = lerp(Coat1.rgb, Coat2.rgb, saturate(h.x * 1.1)) * (0.55 + 0.55 * lit + 0.55 * rim2) * light + wet * light * (0.45 + 0.55 * wide) + pow(ndh, 90.0) * 0.9 * light * Bodies.z;
                m *= saturate(0.50 + 0.42 * saturate(h.x * 1.6) + 0.30 * rim2);
            }
            // Wet cloth: darker, with a soft shine on the folds that cling.
            float damp = saturate(wetCloth) * (1.0 - m);
            float gleam = (pow(ndh, 26.0) * 0.42 + pow(1.0 - saturate(dot(Nb, V)), 4.0) * 0.10) * (0.35 + 0.65 * amb);
            sum = c * m + (gleam * Bodies.z + (blood ? Coat2.rgb * (0.30 + 0.45 * lit) * 0.50 : 0)) * light * damp; // blood leaves a stain
            cover = m + damp * 0.50;
        }
        else
        {
            float m = h.x * (0.34 + 0.56 * smoothstep(0.15, 0.75, h.y));
            float rim = pow(1.0 - saturate(dot(N, V)), 2.5);
            float3 c = lerp(Coat2.rgb, Coat1.rgb, saturate(0.30 + 0.70 * h.y)) * (0.55 + 0.60 * lit) * light;
            c += (pow(ndh, 40.0) * 0.8 + rim * 0.25) * light;
            float3 bit = Hash3((int3)floor((P + Cam.xyz) * 900.0));
            c += step(0.988, bit.x) * h.x * pow(saturate(dot(normalize(Nb + (bit - 0.5) * 0.9), normalize(L + V))), 8.0) * 1.6 * light;
            m = saturate(m + rim * h.x * 0.25);
            // The skin goes cold and blue just before the ice.
            float chill = saturate(h.x * 2.0) * 0.20 * (1.0 - m);
            sum = c * m + Coat2.rgb * float3(0.45, 0.62, 0.95) * light * chill;
            cover = m + chill;
        }
    }

    // ---- the magic circle ----
    if (Ring.w > 0.0 && RingLook.w > 0.0)
    {
        float3 to = fromRing;
        bool front = z < Place.y;
        float want = front ? Wanted.y : Wanted.z;
        bool person = Screen.w > 0.5 && someone;
        if (want > 0.5 && rr < 1.6)
        {
            float t = Cam.w;
            float breathe = 0.88 + 0.12 * sin(t * 1.4);
            float3 glow = 0;
            if (person)
            {
                // Its light on you, from below.
                float high = max(to.y, 0.0) / Ring.w;
                glow = RingLook.rgb * exp(-high * 2.6) * saturate(0.45 - N.y * 0.55) * 0.42 * smoothstep(1.3, 0.8, rr);
            }
            else
            {
                float flat1 = smoothstep(0.30, 0.10, abs(to.y)) * smoothstep(0.35, 0.75, N.y);
                float ang = atan2(to.z, to.x);
                float2 p = to.xz / Ring.w;
                float w = 0.0055;
                float lines = smoothstep(w + px1, w - px1, abs(rr - 0.985)) + smoothstep(w * 0.6 + px1, w * 0.6 - px1, abs(rr - 0.955))
                            + smoothstep(w * 0.7 + px1, w * 0.7 - px1, abs(rr - 0.765));
                // letters all the way round, slowly turning
                float a1 = (ang + t * 0.10) / 6.2831853 * 30.0;
                float2 g = float2((frac(a1) - 0.5) * 6.2831853 * rr / 30.0, rr - 0.860) / 0.082;
                float gap = Glyph(g, floor(a1) - 30.0 * floor(floor(a1) / 30.0) + 3.0) * 0.082;
                lines += smoothstep(w * 0.9 + px1, w * 0.9 - px1, gap) * smoothstep(0.10, 0.08, abs(rr - 0.860));
                // a seven-pointed star turning the other way, with a small ring on every point
                float2 q = Turn(p, t * 0.16);
                [loop] for (int k = 0; k < 7; k++)
                {
                    float2 e1 = float2(cos(k * 0.8975979), sin(k * 0.8975979)) * 0.755;
                    float2 e2 = float2(cos((k + 3) * 0.8975979), sin((k + 3) * 0.8975979)) * 0.755;
                    lines += Line2(q, e1, e2, w * 0.55, px1) * 0.85;
                    float o1 = length(q - e1 * 0.62);
                    lines += smoothstep(w * 0.6 + px1, w * 0.6 - px1, abs(o1 - 0.055));
                }
                lines += smoothstep(w * 0.7 + px1, w * 0.7 - px1, abs(rr - 0.235)) + smoothstep(w * 0.5 + px1, w * 0.5 - px1, abs(rr - 0.205));
                lines = min(lines, 1.3);
                float air = exp(-abs(rr - 0.86) * 9.0) * 0.20 + exp(-rr * rr * 2.0) * 0.10 * smoothstep(1.6, 0.6, rr);
                glow = (lerp(RingLook.rgb, float3(1, 1, 1), 0.45 * saturate(lines)) * lines + RingLook.rgb * air) * flat1;
                float ground2 = 0.5 * saturate(lines) * flat1 * saturate(RingLook.w) * CamFwd.w; // still shows on a bright floor
                sum *= 1.0 - ground2;
                cover = cover + (1.0 - cover) * ground2;
            }
            sum += glow * breathe * RingLook.w * CamFwd.w;
        }
    }

    // ---- ice growing in from the edges of the lens ----
    if (Wanted.w > 0.0)
    {
        float2 spread2 = Screen.xy / min(Screen.x, Screen.y);
        float2 p = (i.uv * 2.0 - 1.0) * spread2;
        float2 in2 = spread2 - abs(p);
        float edge2 = min(in2.x, in2.y);
        float corner = length(max(0.55 - in2, 0.0));
        // Ferns of ice, bent a little, finer towards their tips.
        float2 q = p + 0.10 * (float2(Noise3(float3(p * 2.5, 1.0)), Noise3(float3(p * 2.5, 7.0))) - 0.5);
        float2 big = Ferns(q * 2.4, 3.0 + Misc.x), mid2 = Ferns(q * 5.5, 11.0 + Misc.x), fine2 = Ferns(q * 14.0, 23.0 + Misc.x);
        float needles = saturate(max(big.x, max(mid2.x * 0.80, fine2.x * 0.55)) + 0.22 * Noise3(float3(p * 170.0, 0.0)));
        float broad = Noise3(float3(p * 1.7, Misc.x)) * 0.6 + Noise3(float3(p * 5.0, 3.0)) * 0.4;
        float deep = Wanted.w * 0.62 * (0.45 + 1.0 * broad) + corner * 0.30 * Wanted.w - edge2;
        float ice = smoothstep(0.0, 0.30, deep - 0.20 * (1.0 - needles) + 0.05);
        float3 look = Mirror.SampleLevel(Clamped, i.uv + (needles - 0.5) * 0.02, 2.0).rgb;
        float3 c = lerp(float3(0.62, 0.80, 0.96), float3(0.97, 0.99, 1.0), needles) * (0.40 + 0.75 * amb) + 0.12 * look;
        float m = ice * (0.26 + 0.70 * needles);
        sum = sum * (1.0 - m) + c * m;
        cover = cover + (1.0 - cover) * m;
    }
    return float4(sum * CamFwd.w, saturate(cover) * CamFwd.w);
}

float4 PSMirror(FullOut i) : SV_Target
{
    float3 sum = 0;
    [loop] for (int y = 0; y < 4; y++)
        [loop] for (int x = 0; x < 4; x++)
            sum += Tex0.SampleLevel(Clamped, i.uv + (float2(x, y) - 1.5) * 0.25 / float2(640, 360), 0).rgb;
    return float4(sum / 16.0, 1);
}
";

    private const string ShaderName = "BillyBrioParticles";
    private static readonly (string Entry, string Target)[] Shaders =
        [("VSParticle", "vs_5_0"), ("PSParticle", "ps_5_0"), ("VSSheet", "vs_5_0"), ("PSSheet", "ps_5_0"), ("VSFull", "vs_5_0"), ("PSLight", "ps_5_0"), ("PSMirror", "ps_5_0"), ("PSCover", "ps_5_0")];

    private const int MaxFaces = 8;
    private const int MaxBodies = 8, BodyBones = 24, MaxProps = 8;
    private const int MaxDrawn = 160000;     // most of them are outside the picture and cost next to nothing
    private const int MaxPlaced = 24000;     // solid ones get sorted out here first, only what's in the picture is drawn
    private const int MaxSheets = 6000;      // real 3D pieces have 128 triangles each
    private const uint SheetVertices = 8 * 8 * 6;
    private const int PathStops = 16;
    private const int SurfaceSize = 512, SurfaceLayers = 70;
    private const uint LightW = 48, LightH = 27, MirrorW = 640, MirrorH = 360;

    [StructLayout(LayoutKind.Sequential)]
    private struct Values
    {
        public Vector4 Cam, CamRight, CamUp, CamFwd, Proj, Screen, DepthUv, Drift, Flow, Place, Look, Fx, Mode, Color1, Color2, Misc, Upright, Source, Burst, Body, Extra, Purse;
        public fixed float Faces[MaxFaces * 4];
        public Vector4 Still, RefCam, RefRight, RefUp, RefFwd;
        public fixed float Path[PathStops * 8];
        public Vector4 Coat, Coat1, Coat2, Ring, RingLook, Wanted, Bodies, Goo;
        public fixed float On[8];
        public fixed float Boxes[MaxProps * 12];
        public fixed float FaceAt[MaxBodies * 4];
        public fixed float Bones[MaxBodies * BodyBones * 12];
    }

    public static ParticleRenderer? Instance { get; private set; }
    public string Status { get; private set; } = "";

    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly ConfigurationService _config;
    private readonly EntityManager _entityManager;
    private readonly CoinPurse _coins;

    private ID3D11Device* _device;
    private ID3D11DeviceContext* _context;
    private ID3D11VertexShader* _vs, _vsFull;
    private ID3D11VertexShader* _vsSheet;
    private ID3D11PixelShader* _ps, _psLight, _psSheet, _psMirror, _psCover;
    private ID3D11SamplerState* _fine;
    private ID3D11Buffer* _cb;
    private ID3D11SamplerState* _clamped;
    private ID3D11RasterizerState* _raster, _rasterCut; // the second one only draws inside a box
    private ID3D11Buffer* _corners;    // which corners the shapes are made of, so one that's shared is only worked out once
    private ID3D11DepthStencilState* _noDepth;
    private ID3D11BlendState* _over;   // color only (the picture's alpha is left alone)
    private ID3D11BlendState* _overAll; // with its own opacity, for separate layers
    private ID3D11BlendState* _write;
    private bool _failed;

    // The picture's light
    private ID3D11Texture2D* _copy;
    private ID3D11ShaderResourceView* _copySrv;
    private uint _copyW, _copyH;
    private DXGI_FORMAT _copyFormat;
    private ID3D11Texture2D* _light;
    private ID3D11RenderTargetView* _lightRtv;
    private ID3D11ShaderResourceView* _lightSrv;
    private ID3D11Texture2D* _mirror;       // small but sharp, for water
    private ID3D11RenderTargetView* _mirrorRtv;
    private ID3D11ShaderResourceView* _mirrorSrv;
    private bool _lightReady;

    // Leaves, petals and crystals (color and relief): unpacked in the background the first time they're needed
    private ID3D11Texture2D* _surface;
    private ID3D11ShaderResourceView* _surfaceSrv;
    private System.Threading.Tasks.Task<byte[]>? _surfaceData;

    // Far ones are drawn first, so close ones end up on top
    private ID3D11Buffer* _order;
    private ID3D11ShaderResourceView* _orderSrv;
    private (uint Count, int Seed, float Front, int Source, int GroupSize) _orderFor;

    private nint _stencilResource;
    private ID3D11ShaderResourceView* _stencil;

    // Movement
    private long _lastTick;
    private float _clock;
    private Vector3 _drift;
    private int _clipRun;
    private float _clipFrame, _clipAmount;
    private Vector3 _clipLevel;
    private uint _clipCount;
    private Vector3 _clipBody, _clipSpot;
    private float _clipFloor;
    private (Vector3 Camera, Vector3 Right, Vector3 Up, Vector3 Forward, float X, float Y) _clipView;

    // Moving the camera leaves them alone: sizes, wind and layout only follow once it holds still.
    private float _layoutFrame, _layoutZoom = 1f;
    private ParticleSettings? _hungOf;   // the look that's hung up around _hungAt
    private Vector3 _hungAt;
    private float _hungShare;            // how many of them the camera sees
    private Vector3 _wind = Vector3.UnitX;

    // Bursts have their own spot in the world, and everything holds still while time does, wherever the camera goes.
    private ParticleSettings? _rootOf;   // the look this was worked out for
    private int _rootSource;
    private Vector3 _rootSpot, _rootBody, _rootLevel, _rootAsked;
    private float _rootFrame, _rootFloor;
    private (Vector3 Camera, Vector3 Right, Vector3 Up, Vector3 Forward, float X, float Y) _rootView;
    private bool _placeAgain, _restoreSpot;
    private (Vector3 Camera, Vector3 Forward, float Tan) _lastView;
    private float _stillFor;
    private Vector3 _velocity;                 // how fast they're drifting right now
    private ParticleSettings? _timeOf;         // whose paused moment we're at
    private float _layoutDistance, _layoutView; // what the boxes are sized for (changed in steps, so they don't reshuffle all the time)
    private float _fade;

    // Your characters (looked up once per frame from our own drawing)
    private readonly List<Vector3> _heads = [];
    private readonly List<float> _floors = []; // where each one stands
    private readonly List<Vector3> _middles = []; // the floor right under each one
    private readonly (Vector3 From, float Out, Vector3 To, float OutTo, Quaternion Back)[] _bones = new (Vector3, float, Vector3, float, Quaternion)[MaxBodies * BodyBones];
    private int _bodies;
    private readonly float[] _bodyOn = new float[MaxBodies];
    private readonly (Vector3 Middle, float Round, bool Real)[] _faceAt = new (Vector3, float, bool)[MaxBodies];
    private readonly (Vector3 Middle, Vector3 Half, Quaternion Back, float Lowest, bool Marked)[] _boxes = new (Vector3, Vector3, Quaternion, float, bool)[MaxProps];
    private int _props;
    private readonly global::Brio.Game.WorldObjects.WorldObjectService _worldObjects;

    // Where mud, frost and water hold on: from one bone to the next, how far out on the body that is (hands and feet: 100),
    // and how high up it is on someone standing straight (0 = soles, 1 = top of the head). The sixth is the head (the shader counts on it).
    private static readonly (string From, string To, int Out, int OutTo, float High, float HighTo)[] s_body =
    [
        ("j_kosi", "j_sebo_a", 0, 0, 0.55f, 0.6f),
        ("j_sebo_a", "j_sebo_b", 0, 0, 0.6f, 0.67f),
        ("j_sebo_b", "j_sebo_c", 0, 0, 0.67f, 0.76f),
        ("j_sebo_c", "j_kubi", 0, 0, 0.76f, 0.85f),
        ("j_kubi", "j_kao", 0, 10, 0.85f, 0.9f),
        ("j_kao", "", 10, 45, 0.9f, 1f),
        ("j_ude_a_l", "j_ude_b_l", 10, 45, 0.82f, 0.66f),
        ("j_ude_b_l", "j_te_l", 45, 90, 0.66f, 0.5f),
        ("j_te_l", "", 90, 100, 0.5f, 0.44f),
        ("j_ude_a_r", "j_ude_b_r", 10, 45, 0.82f, 0.66f),
        ("j_ude_b_r", "j_te_r", 45, 90, 0.66f, 0.5f),
        ("j_te_r", "", 90, 100, 0.5f, 0.44f),
        ("j_asi_a_l", "j_asi_b_l", 0, 35, 0.52f, 0.28f),
        ("j_asi_b_l", "j_asi_c_l", 35, 60, 0.28f, 0.16f),
        ("j_asi_c_l", "j_asi_d_l", 60, 90, 0.16f, 0.05f),
        ("j_asi_d_l", "j_asi_e_l", 90, 100, 0.05f, 0.01f),
        ("j_asi_a_r", "j_asi_b_r", 0, 35, 0.52f, 0.28f),
        ("j_asi_b_r", "j_asi_c_r", 35, 60, 0.28f, 0.16f),
        ("j_asi_c_r", "j_asi_d_r", 60, 90, 0.16f, 0.05f),
        ("j_asi_d_r", "j_asi_e_r", 90, 100, 0.05f, 0.01f),
        ("n_sippo_a", "n_sippo_b", 0, 30, 0.52f, 0.45f),
        ("n_sippo_b", "n_sippo_c", 30, 60, 0.45f, 0.38f),
        ("n_sippo_c", "n_sippo_d", 60, 85, 0.38f, 0.3f),
        ("n_sippo_d", "n_sippo_e", 85, 100, 0.3f, 0.24f),
    ];

    public ParticleRenderer(IDalamudPluginInterface pluginInterface, ConfigurationService config, EntityManager entityManager, CoinPurse coins, global::Brio.Game.WorldObjects.WorldObjectService worldObjects)
    {
        Instance = this;
        _worldObjects = worldObjects;
        _pluginInterface = pluginInterface;
        _config = config;
        _entityManager = entityManager;
        _coins = coins;
        ShaderCache.Init(pluginInterface);
        // Compiled the first time it's turned on.
    }

    public ParticleSettings Settings
    {
        get => _config.Configuration.Interface.Particles;
        set => _config.Configuration.Interface.Particles = value;
    }

    private bool ShouldRun => !_failed && (Settings.Enabled || HasDecor) && FilmLook.InGPose;

    public CoinPurse Coins => _coins;

    /// <summary>Puts the burst down again, where the sliders say it is in the picture right now.</summary>
    public void PlaceAgain() => _placeAgain = true;

    /// <summary>A scene was loaded: its burst goes back to where it was, not to where the camera happens to look.</summary>
    public void RestoreSpot() => _restoreSpot = true;

    /// <summary>Holds all of them still, or lets them go on from there.</summary>
    public void TogglePause()
    {
        Settings.Frozen = !Settings.Frozen;
        KeepMoment();
        _config.ApplyChange();
    }

    // ---------- The scrubber ----------
    /// <summary>How many seconds the scrubber covers. Playing on past the end starts it over from the left.</summary>
    public const float ScrubLength = 60f;

    /// <summary>Where the scrubber is, in seconds.</summary>
    public float ScrubTime => _clock % ScrubLength;

    /// <summary>Holds them still and moves them to another moment on the scrubber.</summary>
    public void ScrubTo(float time) => ScrubBy(Math.Clamp(time, 0f, ScrubLength - 0.01f) - ScrubTime);

    /// <summary>Holds them still and moves them a bit back or forward in time.</summary>
    public void ScrubBy(float seconds)
    {
        Settings.Frozen = true;
        float to = Math.Clamp(_clock + seconds, 0f, 3600f);
        _drift += _velocity * (to - _clock); // the wind and the fall go back and forth with it
        _clock = to;
        KeepMoment();
    }

    private void KeepMoment()
    {
        Settings.HeldTime = Settings.Frozen ? MathF.Max(_clock, 0.001f) : 0f;
        Settings.HeldDrift = _drift;
        _timeOf = Settings;
    }

    /// <summary>BillyDrop paints over the background after the scene is done, so the particles go on after it.</summary>
    private static bool AfterBillyDrop => FlatBackgroundService.Instance is { IsActive: true } flat && flat.Settings.ExactColor
        && FlatBackgroundRenderer.Instance is { Failed: false };

    // ---------- Once per frame, from our own drawing ----------

    /// <summary>Gets things ready for the game's next frame.</summary>
    public void Prepare()
    {
        var injector = BackgroundInjector.Instance;
        try
        {
            if(!ShouldRun)
            {
                if(injector is not null)
                    injector.WantParticles = false;
                ReleasePictures();
                _lastTick = 0;
                if(!FilmLook.InGPose)
                {
                    _rootOf = null; // a new GPose, a new picture
                    if(Decor.Window || Decor.Webs.Count > 0)
                        Decor = new DecorSettings();
                }
                return;
            }
            if(_device == null && !Initialize())
            {
                if(injector is not null)
                    injector.WantParticles = false;
                return;
            }
            if(NeedsSurface && !EnsureSurface())
            {
                if(injector is not null)
                    injector.WantParticles = false;
                return;
            }
            if(NeedsCoins && !_coins.EnsureReady(_device, _context, Settings.Coins, out var waiting))
            {
                Status = waiting;
                if(injector is not null)
                    injector.WantParticles = false;
                return;
            }
            FindHeads();
            if(injector is not null)
                injector.WantParticles = !AfterBillyDrop && injector.EnsureReady();
        }
        catch(Exception ex)
        {
            if(injector is not null)
                injector.WantParticles = false;
            Stop(ex);
        }
    }

    /// <summary>With BillyDrop on: drawn right after BillyDrop's own pass. (Screenshots add them on their own.)</summary>
    public void QueueAfterBillyDrop()
    {
        if(!ShouldRun || _device == null || !AfterBillyDrop || FlatBackgroundRenderer.IsCapturing || (NeedsSurface && _surfaceSrv == null) || (NeedsCoins && _coins.Count == 0))
            return;
        var dlist = ImGui.GetBackgroundDrawList();
        delegate* unmanaged<nint, nint, void> cbk = &DrawCallback;
        ImGui.AddCallback(dlist, (delegate*<ImDrawListPtr, ImDrawCmdPtr, void>)(nint)cbk, null);
        ImGui.AddCallback(dlist, ImDrawCallbackEnum.ResetRenderState);
    }

    [UnmanagedCallersOnly]
    private static void DrawCallback(nint drawList, nint cmd)
    {
        try
        {
            Instance?.DrawIntoCurrentTarget();
        }
        catch(Exception ex)
        {
            Instance?.Stop(ex);
        }
    }

    private void DrawIntoCurrentTarget()
    {
        if(_context == null)
            return;
        ID3D11RenderTargetView* rtv = null;
        _context->OMGetRenderTargets(1, &rtv, null);
        if(rtv == null)
            return;
        try
        {
            Draw(_context, rtv);
        }
        finally
        {
            rtv->Release();
        }
    }

    // ---------- Drawing ----------

    /// <summary>On the game's finished picture (called by BackgroundInjector, inside the game's frame).</summary>
    public void Apply(ID3D11DeviceContext* c, nint screenPicture)
    {
        if(c == null || screenPicture == 0 || _device == null || !ShouldRun || AfterBillyDrop || (FlatBackgroundRenderer.IsCapturing && LayersWanted))
            return;
        var res = (ID3D11Resource*)screenPicture;
        D3D11_TEXTURE2D_DESC desc;
        ((ID3D11Texture2D*)res)->GetDesc(&desc);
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
        try
        {
            Draw(c, screen);
        }
        finally
        {
            screen->Release();
        }
    }

    /// <summary>A normal screenshot with BillyDrop on: put them on the averaged shot, like they are on screen.</summary>
    public void ApplyToScreenshot(ID3D11RenderTargetView* shot)
    {
        if(_context == null || shot == null || !ShouldRun || !AfterBillyDrop || LayersWanted)
            return;
        try
        {
            Draw(_context, shot);
        }
        catch(Exception ex)
        {
            Stop(ex);
        }
    }

    // ---------- Separate layers for Photoshop ----------

    /// <summary>One transparent picture of just the particles, still to be turned into a normal PNG.</summary>
    public sealed record Layer(string Name, ushort[] Pixels);

    /// <summary>Screenshots leave the particles out and save them as their own transparent pictures.</summary>
    public bool LayersWanted => ShouldRun && _device != null && !Clips.ClipClock.Recording && _config.Configuration.Interface.ParticleLayers;

    /// <summary>
    /// Draws the particles in front and the ones behind on their own, the same size as the screenshot, so they
    /// line up exactly. Next to a normal shot the ones behind are cut out around your characters (so they can go
    /// right on top); next to a transparent one they aren't (they go underneath your character).
    /// </summary>
    public LayersComing? StartLayers(int width, int height, bool uncut)
    {
        if(!LayersWanted || _context == null || (NeedsSurface && _surfaceSrv == null) || (NeedsCoins && _coins.Count == 0))
            return null;
        var coming = new LayersComing(width, height);
        ID3D11Texture2D* tex = null;
        ID3D11ShaderResourceView* srv = null;
        ID3D11RenderTargetView* rtv = null;
        try
        {
            const DXGI_FORMAT format = DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT;
            if(!MakeTexture((uint)width, (uint)height, format, true, &tex, &srv, &rtv))
                throw new InvalidOperationException("not enough video memory");
            var desc = new D3D11_TEXTURE2D_DESC
            {
                Width = (uint)width, Height = (uint)height, MipLevels = 1, ArraySize = 1, Format = format,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
                Usage = D3D11_USAGE.D3D11_USAGE_STAGING,
                CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ,
            };
            float* clear = stackalloc float[4] { 0, 0, 0, 0 };
            foreach(var (name, part, on) in new[]
            {
                ("particles_front", Part.OnlyFront, HasDecor || (Settings.Enabled && (Settings.ShowFront || Settings.Extras()))),
                ("particles_behind", uncut ? Part.OnlyBehindUncut : Part.OnlyBehind, HasDecor || (Settings.Enabled && (Settings.ShowBehind || Settings.Circle))),
            })
            {
                if(!on)
                    continue;
                _context->ClearRenderTargetView(rtv, clear);
                Draw(_context, rtv, part);
                ID3D11Texture2D* staging;
                if(_device->CreateTexture2D(&desc, null, &staging).FAILED)
                    throw new InvalidOperationException("not enough memory");
                coming.Pictures.Add((name, (nint)staging));
                _context->CopyResource((ID3D11Resource*)staging, (ID3D11Resource*)tex);
            }
        }
        catch(Exception ex)
        {
            NoLayers(ex);
        }
        finally
        {
            Free(srv); Free(rtv); Free(tex);
        }
        return coming;
    }

    /// <summary>Layers on their way from the graphics card.</summary>
    public sealed class LayersComing(int width, int height) : IDisposable
    {
        public int Width => width;
        public int Height => height;
        public readonly List<(string Name, nint Staging)> Pictures = [];

        public void Dispose()
        {
            foreach(var (_, staging) in Pictures)
                ((ID3D11Texture2D*)staging)->Release();
            Pictures.Clear();
        }
    }

    private static void NoLayers(Exception ex)
    {
        Brio.Log.Error(ex, "[Particles] Couldn't make the separate layers.");
        Brio.PopToast($"The PixieDot layers couldn't be saved ({ex.Message}). Your screenshot is fine.");
    }

    /// <summary>They were sent before the shot itself, so once that one is here this doesn't have to wait.</summary>
    public static List<Layer> ReadLayers(ID3D11DeviceContext* context, LayersComing coming)
    {
        var layers = new List<Layer>();
        try
        {
            int width = coming.Width, height = coming.Height;
            foreach(var (name, staging) in coming.Pictures)
            {
                D3D11_MAPPED_SUBRESOURCE m;
                if(context->Map((ID3D11Resource*)staging, 0, D3D11_MAP.D3D11_MAP_READ, 0, &m).FAILED)
                    throw new InvalidOperationException("couldn't read it back");
                var pixels = new ushort[width * height * 4];
                for(int y = 0; y < height; y++)
                    new Span<ushort>((byte*)m.pData + (y * m.RowPitch), width * 4).CopyTo(pixels.AsSpan(y * width * 4));
                context->Unmap((ID3D11Resource*)staging, 0);
                layers.Add(new Layer(name, pixels));
            }
        }
        catch(Exception ex)
        {
            NoLayers(ex);
        }
        return layers;
    }

    /// <summary>
    /// Turns a layer into normal (straight) color and opacity. Light-like particles have no opacity of their own:
    /// they get as much as they're bright, so they also work as a plain layer (Linear Dodge (Add) is exact for them).
    /// Null when there's nothing in it. Slow: call it off the game's thread.
    /// </summary>
    public static byte[]? ToPicture(Layer layer)
    {
        var src = layer.Pixels;
        var result = new byte[src.Length];
        int used = 0;
        System.Threading.Tasks.Parallel.For(0, (src.Length + 65535) / 65536, block =>
        {
            int any = 0;
            for(int i = block * 65536; i < Math.Min(src.Length, (block + 1) * 65536); i += 4)
            {
                float r = (float)BitConverter.UInt16BitsToHalf(src[i]), g = (float)BitConverter.UInt16BitsToHalf(src[i + 1]);
                float b = (float)BitConverter.UInt16BitsToHalf(src[i + 2]), a = (float)BitConverter.UInt16BitsToHalf(src[i + 3]);
                float alpha = Math.Clamp(MathF.Max(a, MathF.Max(r, MathF.Max(g, b))), 0f, 1f);
                if(!(alpha > 0.0015f))
                    continue;
                result[i] = (byte)((Math.Clamp(r / alpha, 0f, 1f) * 255f) + 0.5f);
                result[i + 1] = (byte)((Math.Clamp(g / alpha, 0f, 1f) * 255f) + 0.5f);
                result[i + 2] = (byte)((Math.Clamp(b / alpha, 0f, 1f) * 255f) + 0.5f);
                result[i + 3] = (byte)((alpha * 255f) + 0.5f);
                any++;
            }
            System.Threading.Interlocked.Add(ref used, any);
        });
        return used > 0 ? result : null;
    }

    private enum Part { Everything, OnlyFront, OnlyBehind, OnlyBehindUncut, Together }

    /// <summary>Only the particles, on an empty picture, for a clip.</summary>
    public void DrawForClip(ID3D11RenderTargetView* target, Clips.ClipRecorder.Part part)
    {
        if(_context != null && ShouldRun)
            Draw(_context, target, part switch { Clips.ClipRecorder.Part.Front => Part.OnlyFront, Clips.ClipRecorder.Part.Behind => Part.OnlyBehind, _ => Part.Together });
    }

    private void Draw(ID3D11DeviceContext* c, ID3D11RenderTargetView* target, Part part = Part.Everything)
    {
        ID3D11Resource* res = null;
        target->GetResource(&res);
        if(res == null)
            return;
        try
        {
            D3D11_TEXTURE2D_DESC desc;
            ((ID3D11Texture2D*)res)->GetDesc(&desc);
            if(desc.SampleDesc.Count != 1 || desc.Width < 64 || desc.Height < 64)
                return;
            if(!FindDepth(out var depth, out var depthUv))
            {
                Status = "The game's depth isn't available right now, so PixieDot is paused.";
                return;
            }
            if((NeedsSurface && _surfaceSrv == null) || (NeedsCoins && _coins.Count == 0))
                return;
            if(!MakeValues(desc, depthUv, out var v, out uint count))
                return;
            bool on = Settings.Enabled, decor = HasDecor;
            bool front = on && Settings.ShowFront && (part is Part.Everything or Part.Together or Part.OnlyFront), behind = on && Settings.ShowBehind && part != Part.OnlyFront;
            v.Extra = new Vector4(v.Extra.X, front ? 1f : 0f, behind ? 1f : 0f, part == Part.OnlyBehindUncut ? 1f : 0f);
            // On your characters belongs to what's in front; the circle on the floor is split like the rest.
            bool coat = on && Settings.OnYou != 0 && (_bodies > 0 || _props > 0) && part is (Part.Everything or Part.Together or Part.OnlyFront);
            bool circle = on && Settings.Circle && v.Ring.W > 0f, inFront = part is Part.Everything or Part.Together or Part.OnlyFront, inBack = part != Part.OnlyFront;
            float ice = on && inFront ? Math.Clamp(Settings.LensIce, 0f, 1f) : 0f;
            if(!front && !behind && !coat && !circle && ice <= 0f && !decor)
                return;
            if(!front && !behind)
                count = 0;

            var saved = new BackgroundBloom.SavedState();
            saved.Save(c);
            ID3D11Buffer* oldCb; c->VSGetConstantBuffers(0, 1, &oldCb);
            ID3D11ShaderResourceView* oldSrv; c->VSGetShaderResources(0, 1, &oldSrv);
            ID3D11ShaderResourceView* oldOrder; c->VSGetShaderResources(3, 1, &oldOrder);
            var oldSurface = stackalloc ID3D11ShaderResourceView*[3]; c->PSGetShaderResources(4, 3, oldSurface);
            ID3D11ShaderResourceView* oldCoins; c->VSGetShaderResources(6, 1, &oldCoins);
            ID3D11SamplerState* oldSampler; c->VSGetSamplers(0, 1, &oldSampler);
            ID3D11Buffer* oldCorners; DXGI_FORMAT oldFormat; uint oldOffset; c->IAGetIndexBuffer(&oldCorners, &oldFormat, &oldOffset);
            ID3D11ShaderResourceView* none = null;
            try
            {
                c->OMSetRenderTargets(0, null, null);
                c->IASetInputLayout(null);
                c->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
                c->GSSetShader(null, null, 0);
                c->HSSetShader(null, null, 0);
                c->DSSetShader(null, null, 0);
                c->RSSetState(_raster);
                c->OMSetDepthStencilState(_noDepth, 0);
                var smp = _clamped;
                c->PSSetSamplers(0, 1, &smp);
                c->VSSetSamplers(0, 1, &smp);
                var fine = _fine;
                c->PSSetSamplers(1, 1, &fine);
                var cb = _cb;
                c->VSSetConstantBuffers(0, 1, &cb);
                c->PSSetConstantBuffers(0, 1, &cb);

                // On an empty picture there's no light to look at: the last one is kept.
                if(part == Part.Everything || !Clips.ClipClock.Recording)
                    UpdateLight(c, res, desc, ref v);
                else if(!_lightReady)
                    v.Mode.Z = 0f;
                v.Bodies.W = _lightReady ? 1f : 0f;
                if(coat || circle)
                    DrawCover(c, target, desc, v, new Vector4(coat ? 1f : 0f, circle && inFront ? 1f : 0f, circle && inBack ? 1f : 0f, 0f), depth, part);
                if(decor)
                    DrawDecor(c, target, desc, v, depth, part);
                float* factor = stackalloc float[4] { 0, 0, 0, 0 };
                var srvs = stackalloc ID3D11ShaderResourceView*[7];
                for(int pass = 0; pass < (v.Purse.Y > 0f ? 2 : 1); pass++)
                {
                if(pass == 1)
                {
                    // The ones the clip begins with, on their way in.
                    float back = Clips.ClipClock.Length * Math.Clamp(Settings.Speed, 0.05f, 4f);
                    v.Cam.W -= back;
                    v.Drift -= new Vector4(_velocity * back, 0f);
                    v.Purse.Z = 2f;
                }
                if(count == 0)
                    break;
                uint drawn = count;
                bool placed = Settings.Source == 0 && IsSheet(Settings.Shape);
                if(!Upload(c, v) || !(placed ? PlaceSolid(c, ref drawn, v) : SortFarFirst(c, count)))
                    return;
                if(drawn == 0)
                    continue;

                var viewport = new D3D11_VIEWPORT(0, 0, desc.Width, desc.Height, 0, 1);
                c->RSSetViewports(1, &viewport);
                c->OMSetRenderTargets(1, &target, null);
                c->OMSetBlendState(part == Part.Everything ? _over : _overAll, factor, 0xffffffff);
                bool sheets = IsSheet(Settings.Shape);
                c->VSSetShader(sheets ? _vsSheet : _vs, null, 0);
                c->PSSetShader(sheets ? _psSheet : _ps, null, 0);
                var light = _lightSrv;
                c->VSSetShaderResources(0, 1, &light);
                var order = _orderSrv;
                c->VSSetShaderResources(3, 1, &order);
                srvs[0] = depth;
                srvs[1] = _stencil;
                srvs[2] = _lightSrv;
                srvs[3] = null;
                srvs[4] = _surfaceSrv;
                srvs[5] = _mirrorSrv;
                srvs[6] = _coins.Srv;
                var coins = _coins.Srv;
                c->VSSetShaderResources(6, 1, &coins);
                c->PSSetShaderResources(0, 7, srvs);
                var (first, corners) = CornersFor(Settings.Shape);
                c->IASetIndexBuffer(_corners, DXGI_FORMAT.DXGI_FORMAT_R16_UINT, 0);
                c->DrawIndexedInstanced(corners, drawn, first, 0, 0);
                }
                if(ice > 0f)
                    DrawCover(c, target, desc, v, new Vector4(0f, 0f, 0f, ice), depth, part);
                Status = "";
            }
            finally
            {
                c->VSSetShaderResources(0, 1, &none);
                c->PSSetShaderResources(4, 1, &none);
                c->PSSetShaderResources(5, 1, &none);
                c->PSSetShaderResources(6, 1, &none);
                c->VSSetShaderResources(6, 1, &none);
                saved.Restore(c);
                c->VSSetConstantBuffers(0, 1, &oldCb);
                c->VSSetShaderResources(0, 1, &oldSrv);
                c->VSSetSamplers(0, 1, &oldSampler);
                c->VSSetShaderResources(3, 1, &oldOrder);
                c->PSSetShaderResources(4, 3, oldSurface);
                c->VSSetShaderResources(6, 1, &oldCoins);
                c->IASetIndexBuffer(oldCorners, oldFormat, oldOffset);
                Free(oldCorners); Free(oldCb); Free(oldSrv); Free(oldSampler); Free(oldOrder); Free(oldSurface[0]); Free(oldSurface[1]); Free(oldSurface[2]); Free(oldCoins);
            }
        }
        finally
        {
            res->Release();
        }
    }

    /// <summary>Mud or frost on your characters, the circle on the floor, or ice on the lens: one pass over the picture.</summary>
    private void DrawCover(ID3D11DeviceContext* c, ID3D11RenderTargetView* target, in D3D11_TEXTURE2D_DESC desc, Values v, Vector4 wanted, ID3D11ShaderResourceView* depth, Part part)
    {
        v.Wanted = wanted;
        if(!Upload(c, v))
            return;
        var viewport = new D3D11_VIEWPORT(0, 0, desc.Width, desc.Height, 0, 1);
        c->RSSetViewports(1, &viewport);
        c->OMSetRenderTargets(1, &target, null);
        float* factor = stackalloc float[4] { 0, 0, 0, 0 };
        c->OMSetBlendState(part == Part.Everything ? _over : _overAll, factor, 0xffffffff);
        c->VSSetShader(_vsFull, null, 0);
        c->PSSetShader(_psCover, null, 0);
        var srvs = stackalloc ID3D11ShaderResourceView*[6];
        srvs[0] = depth;
        srvs[1] = _stencil;
        srvs[2] = _lightSrv;
        srvs[3] = null;
        srvs[4] = null;
        srvs[5] = _mirrorSrv;
        c->PSSetShaderResources(0, 6, srvs);
        // On the characters and props: nothing changes further away from them, so only that part of the picture is gone through.
        if(wanted.X > 0f && wanted.Y <= 0f && wanted.Z <= 0f && wanted.W <= 0f && CoatBox(v, desc, out var box))
        {
            if(box.right <= box.left || box.bottom <= box.top)
                return;
            uint many = 16;
            var old = stackalloc TerraFX.Interop.Windows.RECT[16];
            c->RSGetScissorRects(&many, old);
            c->RSSetScissorRects(1, &box);
            c->RSSetState(_rasterCut);
            c->Draw(3, 0);
            c->RSSetState(_raster);
            c->RSSetScissorRects(many, many > 0 ? old : null);
            return;
        }
        c->Draw(3, 0);
    }

    // The part of the picture everyone and everything with something on them is in. False when that can't be said (right by the camera).
    private bool CoatBox(in Values v, in D3D11_TEXTURE2D_DESC desc, out TerraFX.Interop.Windows.RECT box)
    {
        Vector2 low = new(float.MaxValue), high = new(float.MinValue);
        Vector3 right = new(v.CamRight.X, v.CamRight.Y, v.CamRight.Z), up = new(v.CamUp.X, v.CamUp.Y, v.CamUp.Z), forward = new(v.CamFwd.X, v.CamFwd.Y, v.CamFwd.Z);
        var zoom = new Vector2(v.CamRight.W, v.CamUp.W);
        var middle = new Vector2(v.Upright.Z, v.Upright.W);
        var camera = new Vector3(v.Cam.X, v.Cam.Y, v.Cam.Z);
        box = default;

        bool Around(Vector3 spot, float radius)
        {
            var to = spot - camera;
            float z = Vector3.Dot(to, forward);
            if(z + radius < 0f)
                return true; // behind the camera
            if(z - radius < 0.05f)
                return false;
            var at = new Vector2(Vector3.Dot(to, right), Vector3.Dot(to, up)) * zoom;
            var wide = Vector2.Abs(zoom) * radius;
            low = Vector2.Min(low, Vector2.Min((at - wide) / (z - radius), (at - wide) / (z + radius)));
            high = Vector2.Max(high, Vector2.Max((at + wide) / (z - radius), (at + wide) / (z + radius)));
            return true;
        }

        for(int i = 0; i < _bodies * BodyBones; i++)
        {
            if(_bodyOn[i / BodyBones] < 0.5f || _bones[i].From.X > 9e4f)
                continue;
            // (the shader looks up to 0.55 metres away from a bone, and a bit further from the round head)
            if(!Around(_bones[i].From, 0.62f) || !Around(_bones[i].To, 0.62f))
                return false;
        }
        for(int i = 0; i < _props; i++)
            if(!Around(_boxes[i].Middle, _boxes[i].Half.Length() + 0.03f))
                return false;
        if(low.X > high.X)
            return true; // nobody in sight
        low += middle;
        high += middle;
        box.left = (int)Math.Clamp((((low.X * 0.5f) + 0.5f) * desc.Width) - 3f, 0f, desc.Width);
        box.right = (int)Math.Clamp((((high.X * 0.5f) + 0.5f) * desc.Width) + 3f, 0f, desc.Width);
        box.top = (int)Math.Clamp(((0.5f - (high.Y * 0.5f)) * desc.Height) - 3f, 0f, desc.Height);
        box.bottom = (int)Math.Clamp(((0.5f - (low.Y * 0.5f)) * desc.Height) + 3f, 0f, desc.Height);
        return true;
    }

    private bool Upload(ID3D11DeviceContext* c, in Values v)
    {
        D3D11_MAPPED_SUBRESOURCE mapped;
        if(c->Map((ID3D11Resource*)_cb, 0, D3D11_MAP.D3D11_MAP_WRITE_DISCARD, 0, &mapped).FAILED)
            return false;
        *(Values*)mapped.pData = v;
        c->Unmap((ID3D11Resource*)_cb, 0);
        return true;
    }

    // ---------- Working out this frame ----------

    private bool MakeValues(in D3D11_TEXTURE2D_DESC desc, Vector4 depthUv, out Values v, out uint count)
    {
        v = default;
        count = 0;
        var cams = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CameraManager.Instance();
        if(cams == null || cams->CurrentCamera == null || cams->CurrentCamera->RenderCamera == null)
            return false;
        Matrix4x4 view = cams->CurrentCamera->ViewMatrix;
        view.M44 = 1f;
        Matrix4x4 proj = cams->CurrentCamera->RenderCamera->ProjectionMatrix;
        if(!Matrix4x4.Invert(view, out var inverse) || MathF.Abs(proj.M11) < 1e-5f || MathF.Abs(proj.M22) < 1e-5f)
            return false;

        var s = Settings;
        bool capturing = FlatBackgroundRenderer.IsCapturing;
        var camera = inverse.Translation;
        var right = new Vector3(view.M11, view.M21, view.M31);
        var up = new Vector3(view.M12, view.M22, view.M32);
        float sign = proj.M34 < 0 ? -1f : 1f;
        var forward = new Vector3(view.M13, view.M23, view.M33) * sign;

        // Your closest character in view decides what's in front and what's behind.
        float focus = float.MaxValue, farthest = 0f;
        var closest = camera;
        var ringAt = _middles.Count > 0 ? _middles[0] : new Vector3(float.NaN);
        int faces = 0;
        float facePixels = MathF.Abs(proj.M22) * 0.5f * desc.Height;
        float floor = float.NaN;
        // The closest ones first: there's room for 8 faces.
        _closest.Clear();
        for(int i = 0; i < _heads.Count; i++)
            _closest.Add((Vector3.DistanceSquared(_heads[i], camera), i));
        _closest.Sort();
        foreach(var (_, h) in _closest)
        {
            var head = _heads[h];
            var to = head - camera;
            float z = Vector3.Dot(to, forward);
            if(z < 0.15f)
                continue;
            float x = (Vector3.Dot(to, right) * proj.M11 / z) + (proj.M31 * sign);
            float y = (Vector3.Dot(to, up) * proj.M22 / z) + (proj.M32 * sign);
            if(MathF.Abs(x) > 1.6f || MathF.Abs(y) > 1.6f)
                continue;
            if(z < focus)
            {
                focus = z;
                closest = head;
                floor = _floors[h];
                ringAt = _middles[h];
            }
            farthest = MathF.Max(farthest, z);
            if(s.KeepFacesClear && faces < MaxFaces)
            {
                v.Faces[faces * 4] = ((x * 0.5f) + 0.5f) * desc.Width;
                v.Faces[(faces * 4) + 1] = (0.5f - (y * 0.5f)) * desc.Height;
                v.Faces[(faces * 4) + 2] = 0.15f * Math.Clamp(s.FaceSize, 0.3f, 3f) * facePixels / z;
                v.Faces[(faces * 4) + 3] = z;
                faces++;
            }
        }
        if(focus == float.MaxValue)
        {
            focus = farthest = 4f;
            closest = camera + (forward * 4f);
        }

        // The boxes cover the picture's diagonal. Their size changes in steps: every change reshuffles
        // everything, so only when zoom or distance really changed, and then they fade back in.
        float tanX = 1f / MathF.Abs(proj.M11), tanY = 1f / MathF.Abs(proj.M22);
        float diagonal = MathF.Sqrt((tanX * tanX) + (tanY * tanY));
        // During a clip nothing may reshuffle: the layout stays, and only grows to fit the widest view of the camera's move.
        bool clip = Clips.ClipClock.Active;
        bool newClip = clip && _clipRun != Clips.ClipClock.Run;
        long now = Stopwatch.GetTimestamp();
        float dt = _lastTick == 0 ? 0f : Math.Clamp((float)Stopwatch.GetElapsedTime(_lastTick, now).TotalSeconds, 0f, 0.1f);
        _lastTick = now;
        bool moved = Vector3.DistanceSquared(camera, _lastView.Camera) > 1e-6f || Vector3.DistanceSquared(forward, _lastView.Forward) > 1e-7f || MathF.Abs(tanY - _lastView.Tan) > 1e-4f;
        _lastView = (camera, forward, tanY);
        _stillFor = moved ? 0f : _stillFor + dt;
        bool still = _stillFor > 0.4f;
        bool hung = s.Stays();
        float reach = MathF.Max(4f, s.Depth + 1.5f);
        if(hung)
        {
            // Hung up once, and then they stay: until another look or scene comes in, or everyone moved away from there.
            bool leave = _heads.Count > 0;
            foreach(var head in _heads)
                leave &= Vector3.Distance(head, _hungAt) > reach * 0.7f;
            if(!ReferenceEquals(_hungOf, s) || (leave && still && !clip))
            {
                _hungOf = s;
                _hungAt = _heads.Count > 0 ? _heads[0] : closest;
                foreach(var head in _heads)
                    if(Vector3.DistanceSquared(head, camera) < Vector3.DistanceSquared(_hungAt, camera))
                        _hungAt = head;
                if(!(s.StayDistance > 0f))
                    s.StayDistance = Math.Clamp(focus, 1.5f, 5f);
                _layoutDistance = s.StayDistance;
                _layoutView = diagonal;
                const float usual = 0.41f; // the game's normal zoom, so their size doesn't depend on yours
                _layoutZoom = 1f / usual;
                _layoutFrame = 2f * usual * _layoutDistance;
                _hungShare = ShareInView(reach, _layoutDistance, usual);
                _fade = 0f;
            }
        }
        else if(_hungOf is not null)
        {
            _hungOf = null;
            _layoutDistance = 0f;
        }
        // Bursts have their own spot. While time stands still (or they're paused), the rest keeps its place too.
        int fromWay = Math.Clamp(s.Source, 0, ParticleLooks.SourceNames.Length - 1);
        bool stopped = s.Frozen || WorldStop.IsOn, rooted = s.Rooted(), anchored = !hung && (rooted || stopped), place = false, waiting = false;
        float fadeBefore = _fade;
        bool nudged = false;
        if(!anchored)
        {
            _restoreSpot = false; // this scene has nothing to put back
            if(_rootOf is not null && fromWay == 6)
                _fade = 0f; // fireworks go back to the picture's sky
            _rootOf = null;
        }
        else
        {
            var asked = new Vector3(s.SourceX, s.SourceY, s.SourceZ);
            bool other = !ReferenceEquals(_rootOf, s) || _rootSource != fromWay;
            if(other && rooted && _restoreSpot && s.SpotKnown && s.SpotLayout.X > 0f)
            {
                // Until everyone from the scene is there, it's only put down for now.
                waiting = _middles.Count == 0 || (Brio.TryGetService<global::Brio.Services.SceneService>(out var scenes) && scenes.IsLoading);
                if(!waiting)
                {
                    other = false;
                    _restoreSpot = false;
                    _rootOf = s;
                    _rootSource = fromWay;
                    _rootAsked = asked;
                    _rootSpot = _middles[0] + s.SpotOff;
                    _rootLevel = s.SpotWind.LengthSquared() > 0.01f ? Vector3.Normalize(s.SpotWind) : Vector3.UnitX;
                    _rootBody = closest;
                    _rootFloor = floor;
                    _rootView = (camera, right, up, forward, proj.M11, proj.M22);
                    _layoutDistance = s.SpotLayout.X;
                    _layoutFrame = _rootFrame = s.SpotLayout.Y;
                    _layoutZoom = s.SpotLayout.Z;
                    _layoutView = diagonal;
                }
            }
            nudged = !other && fromWay == 1 && asked != _rootAsked; // its sliders were moved
            bool gone = false;
            if(!other && _heads.Count > 0 && fromWay is >= 1 and <= 4)
            {
                // Everyone went somewhere else.
                gone = fromWay != 1 || still;
                foreach(var head in _heads)
                    gone &= Vector3.Distance(head, fromWay == 1 ? _rootSpot : _rootBody) > (fromWay == 1 ? 9f : 1f);
            }
            if(!waiting)
                _restoreSpot = false;
            place = other || ((nudged || gone || _placeAgain) && !(clip && !newClip));
            _placeAgain = false;
            if(place && rooted)
                _layoutDistance = 0f; // sized for this picture
        }
        if(hung)
        {
        }
        else if(anchored && !(clip && fromWay == 0) && _layoutDistance > 0 && (fromWay != 0 || diagonal <= _layoutView * 1.3f))
        {
        }
        else if(clip && !newClip && _layoutDistance > 0)
        {
            if(Clips.ClipClock.Rehearsing)
                _layoutView = MathF.Max(_layoutView, diagonal);
        }
        else if(_layoutDistance <= 0 || diagonal > _layoutView * 1.3f || (still && (focus > _layoutDistance * 1.35f || focus < _layoutDistance / 1.35f
            || diagonal > _layoutView * 1.12f || diagonal < _layoutView / 1.6f)))
        {
            _layoutDistance = focus;
            _layoutView = diagonal;
            _layoutFrame = 2f * MathF.Min(tanX, tanY) * focus;
            _layoutZoom = 1f / tanY;
            _fade = 0f;
        }
        if(nudged)
            _fade = fadeBefore; // no blinking while you drag the sliders
        float cover = _layoutView * 2f * 1.35f;

        // Time stands still while frozen, and during a screenshot (many frames are averaged into one).
        _fade = capturing || clip ? 1f : MathF.Min(1f, _fade + (dt * 3f));

        // Speeds are in picture heights, so they look the same in a close-up and a wide shot.
        float frame = _layoutFrame;
        var level = Vector3.Cross(forward, Vector3.UnitY);
        level = level.LengthSquared() < 1e-3f ? right : Vector3.Normalize(level);
        // Left and right are the picture's, but the wind only turns with it once the camera holds still.
        if(still || Vector3.Dot(_wind, level) < -0.999f)
        {
            var turned = Vector3.Lerp(_wind, level, Math.Clamp(dt * 2.5f, 0f, 1f));
            _wind = turned.LengthSquared() > 1e-4f ? Vector3.Normalize(turned) : level;
        }
        if(_velocity == Vector3.Zero)
            _wind = level;
        if(place)
        {
            _rootLevel = rooted ? level : _wind;
            _rootFrame = frame;
            _rootBody = closest;
            _rootFloor = floor;
            _rootView = (camera, right, up, forward, proj.M11, proj.M22);
        }
        level = _wind;
        if(anchored)
        {
            level = _rootLevel;
            frame = _rootFrame;
            closest = _rootBody;
            floor = _rootFloor;
        }
        float speed = Math.Clamp(s.Speed, 0.05f, 4f); // slow motion or fast forward
        if(newClip)
        {
            // Everything is worked out from how it was at the start, however the camera moves.
            _clipRun = Clips.ClipClock.Run;
            _clipFrame = frame;
            _clipLevel = level;
            _clipBody = closest;
            _clipFloor = floor;
            _clipView = anchored ? _rootView : (camera, right, up, forward, proj.M11, proj.M22);
            _clipCount = 0;
        }
        if(clip)
        {
            frame = _clipFrame;
            closest = _clipBody;
            floor = _clipFloor;
            level = _clipLevel;
        }
        var velocity = ((Vector3.UnitY * -s.Fall) + (level * s.Wind)) * frame;
        _velocity = velocity;
        if(!ReferenceEquals(_timeOf, s))
        {
            // A scene or another look was loaded: go to its paused moment, or stay at this one.
            _timeOf = s;
            if(s.Frozen && s.HeldTime > 0f)
            {
                _clock = Math.Clamp(s.HeldTime, 0f, 3600f);
                _drift = s.HeldDrift;
            }
            else if(s.Frozen)
                KeepMoment();
        }
        if(newClip && !s.Frozen && !WorldStop.IsOn && _clock < Clips.ClipClock.Length * speed)
        {
            // A loop also shows the moments before its beginning: leave room for them.
            float more = Clips.ClipClock.Length * speed;
            _clock += more;
            _drift += velocity * more;
        }
        // In a clip they move from the moment they're at, also when that one is paused. Only with time stopped they don't: that's the frozen moment you fly through.
        float clock = _clock;
        var drift = _drift;
        if(clip && WorldStop.IsOn)
        {
        }
        else if(clip)
        {
            float into = Clips.ClipClock.Time * speed;
            clock += into;
            drift += velocity * into;
        }
        else if(!s.Frozen && !capturing && !WorldStop.IsOn && !WorldStop.HeldForShot)
        {
            float passed = dt * speed;
            _clock += passed;
            if(_clock > 3600f)
                _clock = 0f; // stays exact however long GPose is open
            _drift += velocity * passed;
        }

        var flow = new Vector2(Vector3.Dot(velocity, right), Vector3.Dot(velocity, up));
        flow = flow.LengthSquared() > 1e-8f ? Vector2.Normalize(flow) : Vector2.Zero;
        var upright = new Vector2(right.Y, up.Y);
        upright = upright.LengthSquared() > 1e-4f ? Vector2.Normalize(upright) : Vector2.UnitY;

        // Only part of each box is in the picture: draw more, so the amount on screen is what was asked for.
        int source = fromWay;
        float inView = source == 0 ? 4f * tanX * tanY / (cover * cover) : 1f;
        count = (uint)Math.Clamp(s.Amount / MathF.Max(inView, 0.02f), 1f, IsSheet(s.Shape) ? MaxSheets : MaxDrawn);
        if(s.Amount <= 0f)
            count = 0;
        else if(source == 1 && s.Shape == 38)
            count += 150; // the puff itself
        else if(source == 2 && s.Shape == 41)
            count = (uint)Math.Clamp(s.Amount, 1f, 500f) * 32; // each one with its tail
        // A clip with a camera move: they're spread along all of it, and there are more, so every moment has enough.
        int stops = 0;
        if(clip && source == 0 && !hung && global::Brio.Game.Camera.DollyService.Instance is { } dolly)
        {
            Span<global::Brio.Game.Camera.DollyView> path = stackalloc global::Brio.Game.Camera.DollyView[PathStops];
            if(dolly.TryPath(path))
            {
                stops = PathStops;
                for(int i = 0; i < stops; i++)
                {
                    var ahead = Vector3.Transform(-Vector3.UnitZ, path[i].Turn);
                    v.Path[i * 8] = path[i].Position.X;
                    v.Path[(i * 8) + 1] = path[i].Position.Y;
                    v.Path[(i * 8) + 2] = path[i].Position.Z;
                    v.Path[(i * 8) + 4] = ahead.X;
                    v.Path[(i * 8) + 5] = ahead.Y;
                    v.Path[(i * 8) + 6] = ahead.Z;
                }
                count = (uint)Math.Clamp(count * MoreForPath(path, s, cover, tanX / tanY), 1f, IsSheet(s.Shape) ? MaxPlaced : MaxDrawn);
            }
        }
        if(hung)
        {
            stops = -1;
            v.Path[0] = _hungAt.X;
            v.Path[1] = _hungAt.Y;
            v.Path[2] = _hungAt.Z;
            v.Path[3] = reach;
            count = (uint)Math.Clamp(s.Amount / _hungShare, 1f, IsSheet(s.Shape) ? MaxPlaced : MaxDrawn);
        }
        if(source == 0 && stops == 0)
        {
            // Deep boxes (see the shader): wide enough for the picture at their far end.
            cover = MathF.Max(2.2f, 5f * _layoutView);
            inView = 4f * tanX * tanY * 2.05f / (cover * cover * cover);
            count = (uint)Math.Clamp(s.Amount / MathF.Max(inView, 0.001f), 1f, IsSheet(s.Shape) ? MaxPlaced : MaxDrawn);
        }
        if(clip && !Clips.ClipClock.Rehearsing)
        {
            if(_clipCount == 0 || _clipAmount != s.Amount)
                (_clipCount, _clipAmount) = (count, s.Amount);
            count = _clipCount;
        }

        // The spot they burst from: a place in the picture (upright, also in Portrait Mode), at a distance.
        var pictureUp = (right * upright.X) + (up * upright.Y);
        var pictureRight = (right * upright.Y) - (up * upright.X);
        float spotAt = MathF.Max(0.3f, focus + s.SourceZ);
        bool sideways = MathF.Abs(upright.X) > MathF.Abs(upright.Y);
        var spot = (forward * spotAt)
            + (pictureRight * (s.SourceX * (sideways ? tanY : tanX) * spotAt))
            + (pictureUp * (s.SourceY * (sideways ? tanX : tanY) * spotAt));
        if(place)
        {
            _rootSpot = camera + spot;
            _rootAsked = new Vector3(s.SourceX, s.SourceY, s.SourceZ);
            _rootSource = fromWay;
            _rootOf = waiting ? null : s;
        }
        if(anchored)
            spot = _rootSpot - camera;
        if(rooted && !waiting && _middles.Count > 0)
        {
            // For the next time this scene is loaded.
            s.SpotKnown = true;
            s.SpotOff = _rootSpot - _middles[0];
            s.SpotWind = _rootLevel;
            s.SpotLayout = new Vector3(_layoutDistance, _rootFrame, _layoutZoom);
        }
        if(newClip)
            _clipSpot = camera + spot;
        if(clip)
            spot = _clipSpot - camera; // stays where it was in the world

        bool turns = s.Shape is 1 or 3 or 4 or 11;
        var flat = FlatBackgroundService.Instance;
        float backdrop = AfterBillyDrop ? flat!.CurrentDistance : 0f;

        v.Cam = new Vector4(camera, clock);
        v.CamRight = new Vector4(right, proj.M11);
        v.CamUp = new Vector4(up, proj.M22);
        v.CamFwd = new Vector4(forward, _fade * _fade * (3f - (2f * _fade)));
        v.Proj = new Vector4(proj.M33, proj.M34, proj.M43, proj.M44);
        v.Screen = new Vector4(desc.Width, desc.Height, MathF.Sqrt((float)desc.Width * desc.Height) / 1915f, _stencil != null ? 1f : 0f);
        v.DepthUv = depthUv;
        v.Drift = new Vector4(drift, cover);
        v.Flow = new Vector4(flow, turns ? 0f : MathF.Max(0f, s.Streak), s.Fall * frame * 3f);
        v.Place = new Vector4(_layoutDistance, focus, MathF.Max(0.1f, s.Depth), Math.Clamp(s.Front, 0f, 1f));
        v.Look = new Vector4(MathF.Max(0.05f, s.Size), Math.Clamp(s.Variety, 0f, 1f), Math.Clamp(s.Softness, 0.02f, 1f), Math.Clamp(s.Opacity, 0f, 1f));
        v.Fx = new Vector4(Math.Clamp(s.Blur, 0f, 2f), Math.Clamp(s.Glow, 0f, 1f), Math.Clamp(s.Twinkle, 0f, 1f), s.Spin);
        v.Mode = new Vector4(MathF.Max(0f, s.Sway) * frame * 0.05f, Math.Clamp(s.Additive, 0f, 1f), Math.Clamp(s.SceneLight, 0f, 2f), Math.Clamp(s.Shape, 0, ParticleLooks.ShapeNames.Length - 1));
        v.Color1 = new Vector4(s.Color, turns ? MathF.PI : s.Shape == 2 ? 0f : 0.35f);
        v.Color2 = new Vector4(s.Color2, Math.Clamp(s.Brightness, 0f, 3f));
        v.Misc = new Vector4(s.Seed & 0xffff, faces, backdrop, farthest + 0.4f);
        v.Upright = new Vector4(upright, proj.M31 * sign, proj.M32 * sign);
        v.Source = new Vector4(spot, source);
        v.Burst = new Vector4(Math.Clamp(s.Power, 0f, 5f), Math.Clamp(s.Spread, 0f, 3f), Math.Clamp(s.Waves, 0f, 1f), frame);
        v.Body = new Vector4(closest - camera - (Vector3.UnitY * MathF.Min(0.45f, frame * 0.25f)), s.Wind * frame);
        float change = WorldStop.IsOn ? 0f : Clips.ClipClock.ChangeOver;
        v.Purse = new Vector4(_coins.Count, change, change > 0f ? 1f : 0f, GroupSize(s) is var size and > 0 ? size + Math.Clamp(s.Together, 0.001f, 0.995f) : 0f);
        // Zooming in makes them bigger, like everything else.
        v.Still = new Vector4(_layoutDistance / (tanY * _layoutZoom), stops, level.X, level.Z);
        var seen = clip ? _clipView : anchored ? _rootView : (camera, right, up, forward, proj.M11, proj.M22);
        v.RefCam = new Vector4(seen.Item1, rooted ? 1f : 0f);
        v.RefRight = new Vector4(seen.Item2, seen.Item5);
        v.RefUp = new Vector4(seen.Item3, seen.Item6);
        v.RefFwd = new Vector4(seen.Item4, 0f);
        v.Coat = new Vector4(s.OnYou, Math.Clamp(s.OnYouAmount, 0f, 1f), Math.Clamp(s.OnYouReach, 0.1f, 2f), Math.Clamp(s.OnYouSize, 0.3f, 3f));
        bool same = s.OnYouFollows();
        v.Coat1 = new Vector4(same ? s.Color : s.OnYouColor, Math.Clamp(s.OnYouWet, 0f, 1f));
        v.Coat2 = new Vector4(same ? s.Color2 : s.OnYouColor2, s.OnYouFace ? Math.Clamp(s.OnYouHair, 0f, 1.5f) : 0f);
        v.Ring = float.IsNaN(ringAt.X) || !s.Circle ? default : new Vector4(ringAt - camera, Math.Clamp(s.CircleSize, 0.2f, 8f));
        v.RingLook = new Vector4(s.CircleColor, Math.Clamp(s.CircleGlow, 0f, 3f));
        v.Bodies = new Vector4(_bodies, Math.Clamp(s.OnYouSoak, 0f, 1f), Math.Clamp(s.Shine, 0f, 2f), 1f);
        v.Goo = new Vector4(Math.Clamp(s.Runny ?? ParticleLooks.UsualRunny(s.OnYou), 0f, 1f), _props, s.OnYou is 0 or 1 ? Math.Clamp(s.Grit, 0f, 1f) : 0f, 0f);
        for(int i = 0; i < _bodies; i++)
            v.On[i] = _bodyOn[i];
        {
            bool clean = s.KeepFacesClear || !s.OnYouFace;
            for(int i = 0; i < _bodies; i++)
            {
                var (middle, round, real) = _faceAt[i];
                v.FaceAt[i * 4] = middle.X - camera.X;
                v.FaceAt[(i * 4) + 1] = middle.Y - camera.Y;
                v.FaceAt[(i * 4) + 2] = middle.Z - camera.Z;
                v.FaceAt[(i * 4) + 3] = clean ? round * (s.KeepFacesClear ? Math.Clamp(s.FaceSize, 0.3f, 3f) : 1f) : real ? -round : -0.001f;
            }
        }
        for(int i = 0; i < _props; i++)
        {
            var (middle, half, back, lowest, marked) = _boxes[i];
            v.Boxes[i * 12] = middle.X - camera.X;
            v.Boxes[(i * 12) + 1] = middle.Y - camera.Y;
            v.Boxes[(i * 12) + 2] = middle.Z - camera.Z;
            v.Boxes[(i * 12) + 3] = marked ? 1f : 0f;
            v.Boxes[(i * 12) + 4] = half.X;
            v.Boxes[(i * 12) + 5] = half.Y;
            v.Boxes[(i * 12) + 6] = half.Z;
            v.Boxes[(i * 12) + 7] = lowest - camera.Y;
            v.Boxes[(i * 12) + 8] = back.X;
            v.Boxes[(i * 12) + 9] = back.Y;
            v.Boxes[(i * 12) + 10] = back.Z;
            v.Boxes[(i * 12) + 11] = back.W;
        }
        fixed(float* bones = v.Bones)
        for(int i = 0; i < _bodies * BodyBones; i++)
        {
            float* at = bones + (i * 12);
            var bone = _bones[i];
            var from = bone.From - camera;
            var to = bone.To - camera;
            at[0] = from.X; at[1] = from.Y; at[2] = from.Z;
            at[3] = bone.Out;
            at[4] = to.X; at[5] = to.Y; at[6] = to.Z;
            at[7] = bone.OutTo;
            at[8] = bone.Back.X; at[9] = bone.Back.Y; at[10] = bone.Back.Z; at[11] = bone.Back.W;
        }
        v.Extra.X = (float.IsNaN(floor) ? closest.Y - 1.4f : floor) - camera.Y;
        return true;
    }

    // ---------- Order, and the 3D surfaces ----------

    // The shapes are made of 64 pieces of two triangles. The shaders count their corners one after another (6 per piece), but
    // most of them are in the same place as another one: with this list the graphics card works out each place once.
    private const uint QuadCorners = 0, LanternCorners = 6, GridCorners = 12, PieceCorners = GridCorners + SheetVertices, LineCorners = PieceCorners + SheetVertices, AllCorners = LineCorners + 6;

    internal static ushort[] MakeCorners()
    {
        var list = new ushort[AllCorners];
        ReadOnlySpan<int> quad = [0, 1, 2, 2, 1, 5]; // 3 is where 2 is, 4 is where 1 is
        for(int i = 0; i < 6; i++)
            list[QuadCorners + i] = (ushort)quad[i];
        for(int i = 0; i < 6; i++)
        {
            int x = quad[i] is 1 or 5 ? 8 : 0, y = quad[i] is 2 or 5 ? 8 : 0;
            list[LanternCorners + i] = Place(x, y); // flat: two big triangles are enough
        }
        new ushort[] { 0, 1, 2, 0, 2, 5 }.CopyTo(list, LineCorners); // (strings and webs go around the other way)
        for(int piece = 0; piece < 64; piece++)
            for(int i = 0; i < 6; i++)
            {
                int at = (piece * 6) + i;
                list[GridCorners + at] = Place((piece % 8) + (quad[i] is 1 or 5 ? 1 : 0), (piece / 8) + (quad[i] is 2 or 5 ? 1 : 0));
                list[PieceCorners + at] = (ushort)((piece * 6) + quad[i]);
            }
        return list;

        // The first corner that's at this place of the 8 x 8 sheet.
        static ushort Place(int x, int y) => (ushort)((((Math.Min(y, 7) * 8) + Math.Min(x, 7)) * 6) + (x == 8 && y == 8 ? 5 : x == 8 ? 1 : y == 8 ? 2 : 0));
    }

    private static (uint First, uint Count) CornersFor(int shape) => shape switch
    {
        31 or 38 => (PieceCorners, SheetVertices),    // coins and seeds: every piece is somewhere else
        >= 33 and <= 37 => (LanternCorners, 6u),
        _ => IsSheet(shape) ? (GridCorners, SheetVertices) : (QuadCorners, 6u),
    };

    private static bool IsSheet(int shape) => shape is (>= 14 and <= 17) or (>= 25 and <= 38);
    private bool NeedsSurface => Settings.Enabled && (Settings.Shape is (>= 14 and <= 16) or 21 or (>= 25 and <= 30) or (>= 32 and <= 37));
    private bool NeedsCoins => Settings.Enabled && Settings.Shape == 31;

    // The same random numbers as the shader's Rand(id, 1).
    private static (float X, float Y) FirstRandom(uint id, uint seed)
    {
        unchecked
        {
            uint x = (id * 1664525u) + 1013904223u, y = (1u * 1664525u) + 1013904223u, z = (seed * 1664525u) + 1013904223u;
            x += y * z; y += z * x; z += x * y;
            x ^= x >> 16; y ^= y >> 16; z ^= z >> 16;
            x += y * z; y += z * x;
            return ((x >> 8) / 16777216f, (y >> 8) / 16777216f);
        }
    }

    /// <summary>
    /// How many times more it takes so the picture stays as full along a camera's move as it is standing still.
    /// Tried out with a few hundred test spots, the same ones every time.
    /// </summary>
    private float MoreForPath(ReadOnlySpan<global::Brio.Game.Camera.DollyView> path, ParticleSettings s, float cover, float aspect)
    {
        const int tests = 384;
        int alone = 0, along = 0;
        Span<(Vector3 Right, Vector3 Up, Vector3 Ahead, float X, float Y)> views = stackalloc (Vector3, Vector3, Vector3, float, float)[path.Length];
        for(int i = 0; i < path.Length; i++)
        {
            float y = MathF.Tan(path[i].Fov * 0.5f);
            views[i] = (Vector3.Transform(Vector3.UnitX, path[i].Turn), Vector3.Transform(Vector3.UnitY, path[i].Turn), Vector3.Transform(-Vector3.UnitZ, path[i].Turn), y * aspect, y);
        }
        for(uint n = 0; n < tests; n++)
        {
            var a = RandomOf(n, 1, 7);
            var b = RandomOf(n, 2, 7);
            float d = a.X < Math.Clamp(s.Front, 0f, 1f) ? _layoutDistance * (0.92f + ((0.1f - 0.92f) * MathF.Pow(a.Y, 1.3f)))
                : _layoutDistance + 0.25f + (MathF.Max(0.1f, s.Depth) * MathF.Pow(a.Y, 0.8f));
            var off = (b - new Vector3(0.5f)) * (d * cover);
            int own = (int)(n % (uint)path.Length);
            var spot = path[own].Position + (views[own].Ahead * d) + off;
            if(Seen(path[0].Position + (views[0].Ahead * d) + off, path[0].Position, views[0]))
                alone += path.Length;
            for(int q = 0; q < path.Length; q++)
                if(Seen(spot, path[q].Position, views[q]))
                    along++;
        }
        return along == 0 ? 1f : Math.Clamp(alone / (float)along, 1f, 14f);

        static bool Seen(Vector3 spot, Vector3 from, in (Vector3 Right, Vector3 Up, Vector3 Ahead, float X, float Y) view)
        {
            var to = spot - from;
            float z = Vector3.Dot(to, view.Ahead);
            return z > 0.1f && MathF.Abs(Vector3.Dot(to, view.Right)) < z * view.X && MathF.Abs(Vector3.Dot(to, view.Up)) < z * view.Y;
        }
    }

    // Of everything hung up around someone, how much a normal camera at this distance has in the picture.
    private static float ShareInView(float reach, float distance, float tan)
    {
        const int tests = 3000;
        int seen = 0;
        for(uint i = 0; i < tests; i++)
        {
            var b = RandomOf(i, 2, 11) - new Vector3(0.5f);
            float box = reach * (0.4f + (0.6f * RandomOf(i, 1, 11).Y));
            float z = distance + (b.Z * 2f * box), y = (b.Y * 1.2f * box) + (box * 0.35f);
            if(z > 0.2f && MathF.Abs(b.X * 2f * box) < z * tan * 1.78f && MathF.Abs(y) < z * tan)
                seen++;
        }
        return Math.Clamp(seen / (float)tests, 0.03f, 1f);
    }

    // The same random numbers the shader uses.
    private static Vector3 RandomOf(uint id, uint n, uint seed)
    {
        unchecked
        {
            uint x = (id * 1664525u) + 1013904223u, y = (n * 1664525u) + 1013904223u, z = (seed * 1664525u) + 1013904223u;
            x += y * z; y += z * x; z += x * y;
            x ^= x >> 16; y ^= y >> 16; z ^= z >> 16;
            x += y * z; y += z * x; z += x * y;
            return new Vector3((x >> 8) / 16777216f, (y >> 8) / 16777216f, (z >> 8) / 16777216f);
        }
    }

    // Solid ones have a lot of triangles: only the ones in the picture are drawn, the far ones first.
    private (Vector3 Spot, float Speed, float Deep, int Stop)[] _solid = [];
    private uint[] _solidIds = [];
    private float[] _solidKeys = [];
    private (uint, uint, float, float, float, int, float) _solidFor;

    // Everything that decides which ones are in the picture. The same again: the list is still right.
    private readonly record struct Placing((uint, uint, float, float, float, int, float) Of, Vector4 Cam, Vector4 Right, Vector4 Up, Vector4 Forward, Vector4 Drift, float Size, Vector4 Screen, float Sway, float Still, Vector4 Hung, bool Clip);
    private Placing _placed;
    private uint _placedCount;

    private bool PlaceSolid(ID3D11DeviceContext* c, ref uint count, in Values v)
    {
        var s = Settings;
        uint seed = (uint)(s.Seed & 0xffff);
        int size = GroupSize(s);
        bool path = v.Still.Y > 0f, hung = v.Still.Y < 0f;
        var made = (count, seed, v.Place.X, v.Place.Z, v.Place.W, size, v.Still.Y);
        if(_solidFor != made)
        {
            if(_solid.Length < count)
            {
                _solid = new (Vector3, float, float, int)[count];
                _solidIds = new uint[count];
                _solidKeys = new float[count];
                _solidRows = new float[count * 5];
            }
            int rows = _solid.Length;
            for(uint i = 0; i < count; i++)
            {
                uint of = size > 0 ? (i / (uint)size) + 70000 : i;
                var a = RandomOf(of, 1, seed);
                bool front = a.X < v.Place.W;
                float deep = front ? v.Place.X * (0.92f + ((0.1f - 0.92f) * MathF.Pow(a.Y, 1.3f))) : v.Place.X + 0.25f + (v.Place.Z * MathF.Pow(a.Y, 0.8f));
                if(hung)
                    deep = 0.4f + (0.6f * a.Y);
                else if(!path)
                    deep *= front ? 0.55f : 0.62f;
                _solid[i] = (RandomOf(of, 2, seed), 0.65f + (0.7f * a.Z), deep, path ? Math.Min((int)(RandomOf(of, 31, seed).X * PathStops), PathStops - 1) * 8 : 0);
                (_solidRows[i], _solidRows[rows + i], _solidRows[(rows * 2) + i]) = (_solid[i].Spot.X, _solid[i].Spot.Y, _solid[i].Spot.Z);
                (_solidRows[(rows * 3) + i], _solidRows[(rows * 4) + i]) = (_solid[i].Speed, deep);
            }
            _solidFor = made;
        }
        var now = new Placing(made, v.Cam with { W = 0f }, v.CamRight, v.CamUp, v.CamFwd with { W = 0f }, v.Drift, v.Look.X, v.Screen, v.Mode.X, v.Still.X,
            hung ? new Vector4(v.Path[0], v.Path[1], v.Path[2], v.Path[3]) : default, path);
        if(!path && _placed == now)
        {
            count = _placedCount;
            return true;
        }
        _placed = default;

        var camera = new Vector3(v.Cam.X, v.Cam.Y, v.Cam.Z);
        var forward = new Vector3(v.CamFwd.X, v.CamFwd.Y, v.CamFwd.Z);
        var right = new Vector3(v.CamRight.X, v.CamRight.Y, v.CamRight.Z);
        var up = new Vector3(v.CamUp.X, v.CamUp.Y, v.CamUp.Z);
        var drift = new Vector3(v.Drift.X, v.Drift.Y, v.Drift.Z);
        float zoomX = MathF.Abs(v.CamRight.W), zoomY = MathF.Abs(v.CamUp.W);
        float big = 3f * v.Look.X * v.Screen.Z * 2.3f * 1.7f * 2f / MathF.Min(v.Screen.X, v.Screen.Y); // the biggest one, in halves of the picture
        uint seen = 0, begin = 0;
        if(!path)
            begin = PlaceMany(count, hung, camera, forward, right, up, drift, zoomX, zoomY, big, size > 0, v, ref seen);
        for(uint i = begin; i < count; i++)
        {
            var (spot, speed, deep, stop) = _solid[i];
            float box = hung ? deep * v.Path[3] : deep * v.Drift.W;
            var room = hung ? new Vector3(2f, 1.2f, 2f) * box : new Vector3(box);
            var center = hung ? new Vector3(v.Path[0], v.Path[1] + (box * 0.35f), v.Path[2]) : path
                ? new Vector3(v.Path[stop], v.Path[stop + 1], v.Path[stop + 2]) + (new Vector3(v.Path[stop + 4], v.Path[stop + 5], v.Path[stop + 6]) * deep)
                : camera + (forward * deep);
            var at = (((spot * room) + (drift * speed) - center) / room) + new Vector3(0.5f);
            at = (at - new Vector3(MathF.Floor(at.X), MathF.Floor(at.Y), MathF.Floor(at.Z)) - new Vector3(0.5f)) * room;
            var to = at + center - camera;
            float z = Vector3.Dot(to, forward);
            float loose = (MathF.Abs(v.Mode.X) * 1.6f) + (size > 0 ? (hung ? box * 0.3f : deep * 0.7f) : 0f); // swaying, and its place in a group
            if(z < -loose)
                continue;
            float near = MathF.Max(z, 0.05f), edge = 1.15f + MathF.Min(1.5f, big * MathF.Max(1f, v.Still.X / near));
            if(MathF.Abs(Vector3.Dot(to, right)) * zoomX > (near * edge) + (loose * zoomX) || MathF.Abs(Vector3.Dot(to, up)) * zoomY > (near * edge) + (loose * zoomY))
                continue;
            _solidIds[seen] = i;
            _solidKeys[seen++] = -z;
        }
        Array.Sort(_solidKeys, _solidIds, 0, (int)seen);
        _orderFor = default;
        count = Math.Min(seen, MaxSheets);
        if(!SendOrder(c, _solidIds.AsSpan((int)(seen - count)), count)) // too many: the farthest go
            return false;
        (_placed, _placedCount) = (now, count);
        return true;
    }

    private float[] _solidRows = []; // the same as _solid, one kind of number after the other

    // The loop in PlaceSolid, 8 at a time. Gives back how many are done; the last few are left over.
    private uint PlaceMany(uint count, bool hung, Vector3 camera, Vector3 forward, Vector3 right, Vector3 up, Vector3 drift, float zoomX, float zoomY, float big, bool groups, in Values v, ref uint seen)
    {
        int n = Vector<float>.Count, rows = _solid.Length;
        uint last = count - (count % (uint)n);
        var half = new Vector<float>(0.5f);
        var one = Vector<float>.One;
        Vector<float> forwardX = new(forward.X), forwardY = new(forward.Y), forwardZ = new(forward.Z), rightX = new(right.X), rightY = new(right.Y), rightZ = new(right.Z);
        Vector<float> upX = new(up.X), upY = new(up.Y), upZ = new(up.Z), driftX = new(drift.X), driftY = new(drift.Y), driftZ = new(drift.Z);
        Vector<float> cameraX = new(camera.X), cameraY = new(camera.Y), cameraZ = new(camera.Z);
        Span<float> depths = stackalloc float[n];
        for(uint i = 0; i < last; i += (uint)n)
        {
            var deep = new Vector<float>(_solidRows, (rows * 4) + (int)i);
            var speed = new Vector<float>(_solidRows, (rows * 3) + (int)i);
            var box = deep * (hung ? v.Path[3] : v.Drift.W);
            Vector<float> wide = hung ? box * 2f : box, high = hung ? box * 1.2f : box;
            Vector<float> centerX = hung ? new(v.Path[0]) : cameraX + (forwardX * deep), centerY = hung ? new Vector<float>(v.Path[1]) + (box * 0.35f) : cameraY + (forwardY * deep), centerZ = hung ? new(v.Path[2]) : cameraZ + (forwardZ * deep);

            Vector<float> At(int row, Vector<float> room, Vector<float> moved, Vector<float> center, Vector<float> from)
            {
                var at = (((new Vector<float>(_solidRows, (rows * row) + (int)i) * room) + (moved * speed) - center) / room) + half;
                return ((at - Vector.Floor(at) - half) * room) + center - from;
            }
            var toX = At(0, wide, driftX, centerX, cameraX);
            var toY = At(1, high, driftY, centerY, cameraY);
            var toZ = At(2, wide, driftZ, centerZ, cameraZ);

            var z = (toX * forwardX) + (toY * forwardY) + (toZ * forwardZ);
            var loose = new Vector<float>(MathF.Abs(v.Mode.X) * 1.6f);
            if(groups)
                loose += hung ? box * 0.3f : deep * 0.7f;
            var near = Vector.Max(z, new Vector<float>(0.05f));
            var edge = new Vector<float>(1.15f) + Vector.Min(new Vector<float>(1.5f), big * Vector.Max(one, new Vector<float>(v.Still.X) / near));
            var across = Vector.Abs((toX * rightX) + (toY * rightY) + (toZ * rightZ)) * zoomX;
            var along = Vector.Abs((toX * upX) + (toY * upY) + (toZ * upZ)) * zoomY;
            var room2 = near * edge;
            var inside = Vector.GreaterThanOrEqual(z, -loose) & Vector.LessThanOrEqual(across, room2 + (loose * zoomX)) & Vector.LessThanOrEqual(along, room2 + (loose * zoomY));
            if(Vector.EqualsAll(inside, Vector<int>.Zero))
                continue;
            z.CopyTo(depths);
            for(int k = 0; k < n; k++)
            {
                if(inside[k] == 0)
                    continue;
                _solidIds[seen] = i + (uint)k;
                _solidKeys[seen++] = -depths[k];
            }
        }
        return last;
    }

    private bool SendOrder(ID3D11DeviceContext* c, ReadOnlySpan<uint> ids, uint count)
    {
        D3D11_MAPPED_SUBRESOURCE mapped;
        if(c->Map((ID3D11Resource*)_order, 0, D3D11_MAP.D3D11_MAP_WRITE_DISCARD, 0, &mapped).FAILED)
            return false;
        ids[..(int)count].CopyTo(new Span<uint>(mapped.pData, (int)count));
        c->Unmap((ID3D11Resource*)_order, 0);
        return true;
    }

    // Close together: a few of them only make small groups, so there's always one in the picture.
    private static int GroupSize(ParticleSettings s) => s.Source == 0 && s.Together > 0f ? (int)Math.Clamp(s.Amount / 8f, 3f, 14f) : 0;

    private bool SortFarFirst(ID3D11DeviceContext* c, uint count)
    {
        var s = Settings;
        var now = (count, s.Seed & 0xffff, s.Front, s.Source, GroupSize(s));
        if(_orderFor == now)
            return true;
        var ids = new uint[count];
        var keys = new float[count];
        for(uint i = 0; i < count; i++)
        {
            ids[i] = i;
            var (x, y) = FirstRandom(now.Item5 > 0 ? (i / (uint)now.Item5) + 70000 : i, (uint)now.Item2);
            keys[i] = s.Source != 0 ? i : x < Math.Clamp(s.Front, 0f, 1f) ? 1f + y : -y;
        }
        Array.Sort(keys, ids);
        _placed = default;
        if(!SendOrder(c, ids, count))
            return false;
        _orderFor = now;
        return true;
    }

    private bool EnsureSurface()
    {
        if(_surfaceSrv != null)
            return true;
        _surfaceData ??= System.Threading.Tasks.Task.Run(UnpackSurface);
        if(!_surfaceData.IsCompleted)
        {
            Status = "Getting the 3D shapes ready...";
            return false;
        }
        if(_surfaceData.IsFaulted)
        {
            Brio.Log.Error(_surfaceData.Exception!, "[Particles] Couldn't read the 3D shapes.");
            return Fail("Couldn't read the 3D shapes (see log).");
        }

        var data = _surfaceData.Result;
        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = SurfaceSize, Height = SurfaceSize, MipLevels = 0, ArraySize = SurfaceLayers,
            Format = DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
            Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
            BindFlags = (uint)(D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET),
            MiscFlags = (uint)D3D11_RESOURCE_MISC_FLAG.D3D11_RESOURCE_MISC_GENERATE_MIPS,
        };
        ID3D11Texture2D* tex;
        if(_device->CreateTexture2D(&desc, null, &tex).FAILED)
            return Fail("Not enough video memory for the 3D shapes.");
        ID3D11ShaderResourceView* srv;
        if(_device->CreateShaderResourceView((ID3D11Resource*)tex, null, &srv).FAILED)
        {
            tex->Release();
            return Fail("Couldn't create the 3D shapes.");
        }
        const uint levels = 10; // 512 down to 1
        fixed(byte* p = data)
            for(uint layer = 0; layer < SurfaceLayers; layer++)
                _context->UpdateSubresource((ID3D11Resource*)tex, layer * levels, null, p + (layer * SurfaceSize * SurfaceSize * 4), SurfaceSize * 4, 0);
        _context->GenerateMips(srv);
        _surface = tex;
        _surfaceSrv = srv;
        _surfaceData = null; // the memory can go
        Status = "";
        return true;
    }

    // particles.bin: every layer's four channels one after the other, each pixel stored as the difference
    // from the one to its left (or above, for the first in a row), then packed with Brotli.
    private static byte[] UnpackSurface()
    {
        var assembly = typeof(ParticleRenderer).Assembly;
        string? name = null;
        foreach(var n in assembly.GetManifestResourceNames())
            if(n.EndsWith("BillyBrio.particles.bin", StringComparison.OrdinalIgnoreCase))
                name = n;
        if(name is null)
            throw new System.IO.FileNotFoundException("particles.bin isn't in the plugin.");
        using var stream = assembly.GetManifestResourceStream(name)!;
        using var unpack = new System.IO.Compression.BrotliStream(stream, System.IO.Compression.CompressionMode.Decompress);
        const int plane = SurfaceSize * SurfaceSize;
        var result = new byte[plane * 4 * SurfaceLayers];
        var part = new byte[plane];
        for(int layer = 0; layer < SurfaceLayers; layer++)
            for(int channel = 0; channel < 4; channel++)
            {
                unpack.ReadExactly(part);
                int at = (layer * plane * 4) + channel;
                byte above = 0;
                for(int y = 0; y < SurfaceSize; y++)
                {
                    byte value = above;
                    for(int x = 0; x < SurfaceSize; x++)
                    {
                        value = unchecked((byte)(value + part[(y * SurfaceSize) + x]));
                        if(x == 0)
                            above = value;
                        result[at + (((y * SurfaceSize) + x) * 4)] = value;
                    }
                }
            }
        return result;
    }

    private readonly List<(float Away, int Head)> _closest = []; // (kept, not made again in every frame)

    /// <summary>Where your actors' faces are.</summary>
    private void FindHeads()
    {
        _heads.Clear();
        _floors.Clear();
        _middles.Clear();
        _bodies = 0;
        FindProps();
        // The ones that get it come first: there's room for 8. The others only matter next to them.
        var keys = Settings.OnYou != 0 ? CoatTargets(props: false).ToDictionary(x => x.Id, x => (x.Key, x.On)) : [];
        var actors = _entityManager.TryGetAllActors().ToList();
        if(keys.Count > MaxBodies)
            actors = [.. actors.OrderBy(a => keys.TryGetValue(a.Id, out var k) && !k.On)];
        foreach(var actor in actors)
        {
            try
            {
                if(_heads.Count >= 32)
                    break;
                if(!actor.TryGetCapability<global::Brio.Capabilities.Posing.SkeletonPosingCapability>(out var posing) || posing.CharacterSkeleton is not { IsValid: true } skeleton)
                    continue;
                var body = skeleton.CharacterBase;
                if(body == null || !body->CharacterBase.DrawObject.IsVisible)
                    continue;
                var model = new global::Brio.Core.Transform
                {
                    Position = (Vector3)body->CharacterBase.DrawObject.Object.Position,
                    Rotation = (Quaternion)body->CharacterBase.DrawObject.Object.Rotation,
                    Scale = (Vector3)body->CharacterBase.DrawObject.Object.Scale * body->ScaleFactor,
                }.ToMatrix();
                var head = skeleton.GetFirstVisibleBone("j_kao");
                if(head is not null)
                {
                    _heads.Add(Vector3.Transform(head.LastTransform.Position, model) + new Vector3(0, 0.06f, 0));
                    _floors.Add(body->CharacterBase.DrawObject.Object.Position.Y);
                    var hips = skeleton.GetFirstVisibleBone("j_kosi");
                    var middle = hips is not null ? Vector3.Transform(hips.LastTransform.Position, model) : _heads[^1];
                    _middles.Add(middle with { Y = _floors[^1] });
                    if(hips is not null && Settings.OnYou != 0 && _bodies < MaxBodies)
                    {
                        _bodyOn[_bodies] = !keys.TryGetValue(actor.Id, out var mine) ? 1f : mine.On ? NumberOf(mine.Key) : 0f;
                        FindBones(skeleton, model, (Quaternion)body->CharacterBase.DrawObject.Object.Rotation, _heads[^1].Y);
                    }
                }
            }
            catch(Exception ex)
            {
                Brio.Log.Debug(ex, "[Particles] Skipped an actor.");
            }
        }
    }

    // ---------- Who gets it: characters unless you untick them, props once you tick them ----------

    public readonly record struct CoatTarget(EntityId Id, string Key, string Name, bool Prop, bool On);

    /// <summary>Everyone and everything that mud, frost and so on can be on.</summary>
    public List<CoatTarget> CoatTargets(bool props = true)
    {
        var s = Settings;
        var list = new List<CoatTarget>();
        var taken = new Dictionary<string, int>();
        string KeyOf(string name)
        {
            // Two can have the same name.
            int n = taken[name] = taken.GetValueOrDefault(name) + 1;
            return n == 1 ? name : $"{name} #{n}";
        }
        foreach(var actor in _entityManager.TryGetAllActors())
        {
            var key = KeyOf(actor.FriendlyName);
            list.Add(new(actor.Id, key, key, false, s.CoatNot?.Contains(key) != true));
        }
        foreach(var thing in props ? _worldObjects.SpawnedEntities : [])
        {
            if(thing.GameBgObject is not { IsValid: true } obj || obj.ObjectType == global::Brio.Game.WorldObjects.WorldObjectType.StaticVfx)
                continue;
            var key = KeyOf(thing.FriendlyName);
            list.Add(new(thing.Id, key, key, true, s.CoatAlso?.Contains(key) == true));
        }
        return list;
    }

    // Its own splats, the same ones every time.
    private static float NumberOf(string key)
    {
        uint n = 17;
        foreach(var c in key)
            n = unchecked((n * 31) + c);
        return 1f + (n % 29);
    }

    private List<global::Brio.Entities.WorldObjects.WorldObjectEntity> _coated = [];
    private List<string>? _coatedFor;
    private long _coatedAt;

    private void FindProps()
    {
        _props = 0;
        if(Settings.OnYou == 0 || Settings.CoatAlso is not { Count: > 0 })
            return;
        // Who they are is looked up a few times a second: with a garland around, that's hundreds of names to go through.
        if(!ReferenceEquals(_coatedFor, Settings.CoatAlso) || Environment.TickCount64 - _coatedAt > 250)
        {
            (_coatedFor, _coatedAt) = (Settings.CoatAlso, Environment.TickCount64);
            var on = CoatTargets().Where(t => t.Prop && t.On).Select(t => t.Id).ToHashSet();
            _coated = [.. _worldObjects.SpawnedEntities.Where(t => on.Contains(t.Id))];
        }
        foreach(var target in _coated)
        {
            if(_props >= MaxProps)
                break;
            try
            {
                if(target.GameBgObject is { IsValid: true, IsVisible: true } obj && Measure(obj, out var found))
                    _boxes[_props++] = found;
            }
            catch(Exception ex)
            {
                Brio.Log.Debug(ex, "[Particles] Skipped a prop.");
            }
        }
    }

    // The box around a prop, turned along with it.
    private static bool Measure(global::Brio.Game.WorldObjects.IWorldObject obj, out (Vector3 Middle, Vector3 Half, Quaternion Back, float Lowest, bool Marked) box)
    {
        var place = obj is global::Brio.Game.WorldObjects.WorldObject own ? own.GetTransform() : obj.Transform;
        var turn = place.Rotation.LengthSquared() > 0.01f ? Quaternion.Normalize(place.Rotation) : Quaternion.Identity;
        var back = Quaternion.Conjugate(turn);
        Vector3 min = new(float.MaxValue), max = new(float.MinValue);
        float lowest = float.MaxValue;
        if(obj is global::Brio.Game.WorldObjects.Objects.FurnitureObject furniture)
            AddPieces(&furniture.SGL->Instances, 0, place.Position, back, ref min, ref max, ref lowest);
        else
            Add((FFXIVClientStructs.FFXIV.Client.Graphics.Scene.DrawObject*)obj.Address, place.Position, back, ref min, ref max, ref lowest);
        box = default;
        if(!(max.X >= min.X) || Vector3.Distance(min, max) > 60f)
            return false;
        box = (place.Position + Vector3.Transform((min + max) * 0.5f, turn), Vector3.Max((max - min) * 0.5f, new Vector3(0.01f)), back, lowest, obj.ObjectType == global::Brio.Game.WorldObjects.WorldObjectType.Prop);
        return true;
    }

    private static void AddPieces(FFXIVClientStructs.FFXIV.Client.LayoutEngine.Node.ChildNodeContainer* container, int deep, Vector3 origin, Quaternion back, ref Vector3 min, ref Vector3 max, ref float lowest)
    {
        if(deep > 4)
            return;
        foreach(var child in container->Instances)
        {
            var node = child.Value;
            if(node == null || node->Instance == null)
                continue;
            if(node->Instance->Id.Type == FFXIVClientStructs.FFXIV.Client.LayoutEngine.InstanceType.SharedGroup)
                AddPieces(&((FFXIVClientStructs.FFXIV.Client.LayoutEngine.Group.SharedGroupLayoutInstance*)node->Instance)->Instances, deep + 1, origin, back, ref min, ref max, ref lowest);
            else if(node->Instance->Id.Type == FFXIVClientStructs.FFXIV.Client.LayoutEngine.InstanceType.BgPart)
                Add((FFXIVClientStructs.FFXIV.Client.Graphics.Scene.DrawObject*)node->Instance->GetGraphics(), origin, back, ref min, ref max, ref lowest);
        }
    }

    private static void Add(FFXIVClientStructs.FFXIV.Client.Graphics.Scene.DrawObject* draw, Vector3 origin, Quaternion back, ref Vector3 min, ref Vector3 max, ref float lowest)
    {
        if(draw == null)
            return;
        if(draw->GetObjectType() == FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType.BgObject)
        {
            var bg = (global::Brio.Game.WorldObjects.Interop.BgObjectEx*)draw;
            if(bg->ModelResourceHandle == null || bg->ModelResourceHandle->LoadState != 7)
                return; // not loaded yet: asking for its box would crash
        }
        FFXIVClientStructs.FFXIV.Common.Math.AxisAlignedBounds straight;
        draw->ComputeAxisAlignedBounds(&straight);
        Vector3 low = Vector3.Min((Vector3)straight.Min, (Vector3)straight.Max), high = Vector3.Max((Vector3)straight.Min, (Vector3)straight.Max);
        if(float.IsNaN(low.X) || float.IsNaN(high.X) || Vector3.Distance(low, high) > 200f)
            return;
        lowest = MathF.Min(lowest, low.Y);
        FFXIVClientStructs.FFXIV.Common.Math.OrientedBounds tilted;
        draw->ComputeOrientedBounds(&tilted);
        Matrix4x4 to = tilted.Transform;
        Vector3 half = tilted.HalfExtents, slack = ((high - low) * 0.15f) + new Vector3(0.05f);
        Span<Vector3> corners = stackalloc Vector3[8];
        bool fits = true;
        for(int i = 0; i < 8; i++)
        {
            corners[i] = Vector3.Transform(new Vector3((i & 1) == 0 ? -half.X : half.X, (i & 2) == 0 ? -half.Y : half.Y, (i & 4) == 0 ? -half.Z : half.Z), to);
            fits &= Vector3.Clamp(corners[i], low - slack, high + slack) == corners[i];
        }
        for(int i = 0; i < 8; i++)
        {
            // If the tilted box makes no sense, the straight one does.
            var corner = fits ? corners[i] : new Vector3((i & 1) == 0 ? low.X : high.X, (i & 2) == 0 ? low.Y : high.Y, (i & 4) == 0 ? low.Z : high.Z);
            corner = Vector3.Transform(corner - origin, back);
            min = Vector3.Min(min, corner);
            max = Vector3.Max(max, corner);
        }
    }

    // Where every part of a body is, and how it's turned: the mud and the frost turn along with it.
    private void FindBones(global::Brio.Game.Posing.Skeletons.Skeleton skeleton, Matrix4x4 model, Quaternion turned, float headAt)
    {
        int first = _bodies * BodyBones;
        float floor = _floors[^1];
        for(int i = 0; i < BodyBones; i++)
        {
            var (fromName, toName, outer, outerTo, high, highTo) = s_body[i];
            var bone = skeleton.GetFirstVisibleBone(fromName);
            if(bone is null)
            {
                _bones[first + i] = (new Vector3(1e5f), 0f, new Vector3(1e5f), 0f, Quaternion.Identity); // no tail, for example: never the closest
                continue;
            }
            var from = Vector3.Transform(bone.LastTransform.Position, model);
            Vector3 to;
            if(toName.Length > 0)
                to = skeleton.GetFirstVisibleBone(toName) is { } next ? Vector3.Transform(next.LastTransform.Position, model) : from;
            else
            {
                // The top of the head, or the fingers: on in the same direction.
                var before = _bones[first + i - 1].From;
                var way = from - before;
                float length = way.Length();
                // A hand points at its knuckles, not where the arm points: that way nothing on it moves when the wrist bends.
                if(i != 5 && skeleton.GetFirstVisibleBone(fromName.EndsWith('l') ? "j_naka_a_l" : "j_naka_a_r") is { } knuckle)
                {
                    var hand = Vector3.Transform(knuckle.LastTransform.Position, model) - from;
                    if(hand.Length() is > 1e-3f and < 10f)
                        way = hand * (length / hand.Length());
                }
                to = length > 1e-4f && length < 10f ? from + (way * (i == 5 ? 0.11f * MathF.Max(headAt - floor, 0.4f) / 1.5f / length : 0.32f)) : from;
            }
            var back = Quaternion.Conjugate(Quaternion.Normalize(turned * bone.LastTransform.Rotation));
            _bones[first + i] = (from, outer + (high * 0.9f), to, outerTo + (highTo * 0.9f), back); // two numbers in one
        }
        // The middle of the face: between the eyes and the mouth.
        Vector3? Spot(string name) => skeleton.GetFirstVisibleBone(name) is { } b ? Vector3.Transform(b.LastTransform.Position, model) : null;
        var head = _bones[first + 5].From;
        float tall = MathF.Max(headAt - floor, 0.4f) / 1.5f;
        if(Spot("j_f_eye_l") is { } left && Spot("j_f_eye_r") is { } right && Vector3.Distance(left, head) is > 0.005f and < 3f)
        {
            var eyes = (left + right) * 0.5f;
            var mouth = Spot("j_f_ulip_01_l") is { } a && Spot("j_f_ulip_01_r") is { } b ? (a + b) * 0.5f : eyes;
            _faceAt[_bodies] = (Vector3.Lerp(eyes, mouth, 0.45f), MathF.Max(Vector3.Distance(eyes, head), 0.06f * tall), true);
        }
        else
            _faceAt[_bodies] = (Vector3.Lerp(head, _bones[first + 5].To, 0.5f), 0.13f * tall, false); // no face bones: the whole head
        _bodies++;
    }

    // ---------- The picture's light ----------

    private void UpdateLight(ID3D11DeviceContext* c, ID3D11Resource* picture, in D3D11_TEXTURE2D_DESC desc, ref Values v)
    {
        // During a screenshot the last one is kept: no big copies while memory is tight.
        if((FlatBackgroundRenderer.IsCapturing && !Clips.ClipClock.Recording) || (Settings.SceneLight <= 0f && Settings.Shape < 14 && !Settings.Extras() && !HasDecor))
        {
            ReleaseCopy();
            if(!_lightReady)
                v.Mode.Z = 0f;
            return;
        }
        _lightReady = false;
        // Read right from the picture if it allows that (it isn't being drawn into at this moment), otherwise from a copy of all of it.
        ID3D11ShaderResourceView* direct = null;
        if((desc.BindFlags & (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE) != 0 && desc.ArraySize == 1)
        {
            var viewDesc = new D3D11_SHADER_RESOURCE_VIEW_DESC { Format = TypedFormat(desc.Format), ViewDimension = D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_TEXTURE2D };
            viewDesc.Texture2D.MipLevels = 1;
            if(_device->CreateShaderResourceView(picture, &viewDesc, &direct).FAILED)
                direct = null;
        }
        if(direct != null)
            ReleaseCopy();
        if((direct == null && !EnsureCopy(desc)) || !Upload(c, v))
        {
            Free(direct);
            v.Mode.Z = 0f;
            return;
        }
        if(direct == null)
            c->CopyResource((ID3D11Resource*)_copy, picture);
        var viewport = new D3D11_VIEWPORT(0, 0, LightW, LightH, 0, 1);
        c->RSSetViewports(1, &viewport);
        var rtv = _lightRtv;
        ID3D11ShaderResourceView* none = null;
        c->VSSetShaderResources(0, 1, &none);
        c->OMSetRenderTargets(1, &rtv, null);
        float* factor = stackalloc float[4] { 0, 0, 0, 0 };
        c->OMSetBlendState(_write, factor, 0xffffffff);
        c->VSSetShader(_vsFull, null, 0);
        c->PSSetShader(_psLight, null, 0);
        var srv = direct != null ? direct : _copySrv;
        c->PSSetShaderResources(0, 1, &srv);
        c->Draw(3, 0);
        if(Settings.Shape is 18 or 23 || Settings.LensIce > 0f)
        {
            viewport = new D3D11_VIEWPORT(0, 0, MirrorW, MirrorH, 0, 1);
            c->RSSetViewports(1, &viewport);
            rtv = _mirrorRtv;
            c->OMSetRenderTargets(1, &rtv, null);
            c->PSSetShader(_psMirror, null, 0);
            c->Draw(3, 0);
        }
        c->PSSetShaderResources(0, 1, &none);
        c->OMSetRenderTargets(0, null, null);
        Free(direct);
        _lightReady = true;
    }

    private bool EnsureCopy(in D3D11_TEXTURE2D_DESC screen)
    {
        if(_copy != null && _copyW == screen.Width && _copyH == screen.Height && _copyFormat == screen.Format)
            return true;
        ReleaseCopy();
        ID3D11Texture2D* tex;
        ID3D11ShaderResourceView* srv;
        if(!MakeTexture(screen.Width, screen.Height, screen.Format, false, &tex, &srv, null))
            return false;
        _copy = tex;
        _copySrv = srv;
        _copyW = screen.Width;
        _copyH = screen.Height;
        _copyFormat = screen.Format;
        return true;
    }

    private bool MakeTexture(uint w, uint h, DXGI_FORMAT format, bool target, ID3D11Texture2D** tex, ID3D11ShaderResourceView** srv, ID3D11RenderTargetView** rtv)
    {
        *tex = null;
        *srv = null;
        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = w, Height = h, MipLevels = 1, ArraySize = 1, Format = format,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
            Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE | (target ? (uint)D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET : 0u),
        };
        if(_device->CreateTexture2D(&desc, null, tex).FAILED)
            return false;
        var srvDesc = new D3D11_SHADER_RESOURCE_VIEW_DESC { Format = TypedFormat(format), ViewDimension = D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_TEXTURE2D };
        srvDesc.Texture2D.MipLevels = 1;
        bool ok = _device->CreateShaderResourceView((ID3D11Resource*)*tex, &srvDesc, srv).SUCCEEDED;
        if(ok && target)
            ok = _device->CreateRenderTargetView((ID3D11Resource*)*tex, null, rtv).SUCCEEDED;
        if(!ok)
        {
            Free(*srv);
            Free(*tex);
            *srv = null;
            *tex = null;
        }
        return ok;
    }

    private void ReleaseCopy()
    {
        Free(_copySrv);
        Free(_copy);
        _copySrv = null;
        _copy = null;
    }

    private void ReleasePictures()
    {
        ReleaseCopy();
        Free(_stencil);
        _stencil = null;
        _stencilResource = 0;
        _lightReady = false;
    }

    // ---------- The game's depth and character marks ----------

    private bool FindDepth(out ID3D11ShaderResourceView* depth, out Vector4 uv)
    {
        depth = null;
        uv = default;
        var rtm = RenderTargetManager.Instance();
        if(rtm == null)
            return false;
        var tex = *(KernelTexture**)((byte*)rtm + FlatBackgroundRenderer.DepthSources[0].Offset);
        if(tex == null || tex->D3D11ShaderResourceView == null || tex->AllocatedWidth == 0 || tex->AllocatedHeight == 0)
            return false;
        depth = (ID3D11ShaderResourceView*)tex->D3D11ShaderResourceView;
        uv = new Vector4((float)tex->ActualWidth / tex->AllocatedWidth, (float)tex->ActualHeight / tex->AllocatedHeight, tex->AllocatedWidth, tex->AllocatedHeight);

        ID3D11Resource* res = null;
        depth->GetResource(&res);
        if(res == null)
            return false;
        try
        {
            if((nint)res == _stencilResource)
                return true;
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
                return true; // works without the marks too, just less exact around fine hair
            var srvDesc = new D3D11_SHADER_RESOURCE_VIEW_DESC { Format = format, ViewDimension = D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_TEXTURE2D };
            srvDesc.Texture2D.MipLevels = 1;
            ID3D11ShaderResourceView* srv;
            if(_device->CreateShaderResourceView(res, &srvDesc, &srv).SUCCEEDED)
                _stencil = srv;
            return true;
        }
        finally
        {
            res->Release();
        }
    }

    private static DXGI_FORMAT TypedFormat(DXGI_FORMAT format) => format switch
    {
        DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_TYPELESS => DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM,
        DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_TYPELESS => DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
        DXGI_FORMAT.DXGI_FORMAT_R10G10B10A2_TYPELESS => DXGI_FORMAT.DXGI_FORMAT_R10G10B10A2_UNORM,
        DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_TYPELESS => DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT,
        _ => format,
    };

    // ---------- Setup ----------

    private bool Initialize()
    {
        if(!ShaderCache.EnsureReady(ShaderSource, ShaderName, Shaders))
        {
            Status = "Getting PixieDot ready...";
            return false;
        }
        var handle = _pluginInterface.UiBuilder.DeviceHandle;
        if(handle == 0)
            return false;
        var device = (ID3D11Device*)handle;

        if((_vs = MakeVs(device, "VSParticle")) == null || (_vsFull = MakeVs(device, "VSFull")) == null
            || (_ps = MakePs(device, "PSParticle")) == null || (_psLight = MakePs(device, "PSLight")) == null
            || (_vsSheet = MakeVs(device, "VSSheet")) == null || (_psSheet = MakePs(device, "PSSheet")) == null || (_psMirror = MakePs(device, "PSMirror")) == null || (_psCover = MakePs(device, "PSCover")) == null)
            return Fail("Couldn't get PixieDot ready (see log).");

        var cbDesc = new D3D11_BUFFER_DESC
        {
            ByteWidth = (uint)((sizeof(Values) + 15) & ~15),
            Usage = D3D11_USAGE.D3D11_USAGE_DYNAMIC,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER,
            CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_WRITE,
        };
        ID3D11Buffer* cb;
        if(device->CreateBuffer(&cbDesc, null, &cb).SUCCEEDED)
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
        if(device->CreateSamplerState(&samplerDesc, &sampler).SUCCEEDED)
            _clamped = sampler;
        samplerDesc.Filter = D3D11_FILTER.D3D11_FILTER_ANISOTROPIC; // stays sharp when seen from the side
        samplerDesc.MaxAnisotropy = 8;
        if(device->CreateSamplerState(&samplerDesc, &sampler).SUCCEEDED)
            _fine = sampler;

        var orderDesc = new D3D11_BUFFER_DESC
        {
            ByteWidth = MaxDrawn * sizeof(uint),
            Usage = D3D11_USAGE.D3D11_USAGE_DYNAMIC,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE,
            CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_WRITE,
            MiscFlags = (uint)D3D11_RESOURCE_MISC_FLAG.D3D11_RESOURCE_MISC_BUFFER_STRUCTURED,
            StructureByteStride = sizeof(uint),
        };
        ID3D11Buffer* order;
        if(device->CreateBuffer(&orderDesc, null, &order).SUCCEEDED)
        {
            _order = order;
            ID3D11ShaderResourceView* orderSrv;
            if(device->CreateShaderResourceView((ID3D11Resource*)order, null, &orderSrv).SUCCEEDED)
                _orderSrv = orderSrv;
        }

        var rasterDesc = new D3D11_RASTERIZER_DESC
        {
            FillMode = D3D11_FILL_MODE.D3D11_FILL_SOLID,
            CullMode = D3D11_CULL_MODE.D3D11_CULL_NONE,
            DepthClipEnable = true,
        };
        ID3D11RasterizerState* raster;
        if(device->CreateRasterizerState(&rasterDesc, &raster).SUCCEEDED)
            _raster = raster;
        rasterDesc.ScissorEnable = true;
        if(device->CreateRasterizerState(&rasterDesc, &raster).SUCCEEDED)
            _rasterCut = raster;

        var corners = MakeCorners();
        fixed(ushort* list = corners)
        {
            var cornerDesc = new D3D11_BUFFER_DESC
            {
                ByteWidth = (uint)(corners.Length * sizeof(ushort)),
                Usage = D3D11_USAGE.D3D11_USAGE_IMMUTABLE,
                BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_INDEX_BUFFER,
            };
            var data = new D3D11_SUBRESOURCE_DATA { pSysMem = list };
            ID3D11Buffer* made;
            if(device->CreateBuffer(&cornerDesc, &data, &made).SUCCEEDED)
                _corners = made;
        }

        var depthDesc = new D3D11_DEPTH_STENCIL_DESC
        {
            DepthEnable = false,
            DepthWriteMask = D3D11_DEPTH_WRITE_MASK.D3D11_DEPTH_WRITE_MASK_ZERO,
            DepthFunc = D3D11_COMPARISON_FUNC.D3D11_COMPARISON_ALWAYS,
        };
        ID3D11DepthStencilState* noDepth;
        if(device->CreateDepthStencilState(&depthDesc, &noDepth).SUCCEEDED)
            _noDepth = noDepth;

        const byte all = (byte)D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_ALL;
        const byte color = (byte)(D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_RED | D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_GREEN | D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_BLUE);
        _over = MakeBlend(device, true, color);
        _overAll = MakeBlend(device, true, all);
        _write = MakeBlend(device, false, all);

        _device = device; // MakeTexture needs it
        ID3D11Texture2D* light;
        ID3D11ShaderResourceView* lightSrv;
        ID3D11RenderTargetView* lightRtv = null;
        if(MakeTexture(LightW, LightH, DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT, true, &light, &lightSrv, &lightRtv))
        {
            _light = light;
            _lightSrv = lightSrv;
            _lightRtv = lightRtv;
        }
        if(MakeTexture(MirrorW, MirrorH, DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM, true, &light, &lightSrv, &lightRtv))
        {
            _mirror = light;
            _mirrorSrv = lightSrv;
            _mirrorRtv = lightRtv;
        }
        _device = null;

        if(_cb == null || _clamped == null || _raster == null || _rasterCut == null || _corners == null || _noDepth == null || _over == null || _write == null || _light == null || _fine == null || _orderSrv == null || _mirror == null || _overAll == null)
            return Fail("Couldn't get PixieDot's drawing ready.");

        ID3D11DeviceContext* context;
        device->GetImmediateContext(&context);
        _context = context;
        _device = device;
        _device->AddRef();
        Status = "";
        Brio.Log.Info("[Particles] Ready.");
        return true;
    }

    private static ID3D11VertexShader* MakeVs(ID3D11Device* device, string entry)
    {
        var code = ShaderCache.Get(ShaderSource, entry, "vs_5_0", ShaderName);
        if(code == null)
            return null;
        ID3D11VertexShader* vs;
        bool ok = device->CreateVertexShader(code->GetBufferPointer(), code->GetBufferSize(), null, &vs).SUCCEEDED;
        code->Release();
        return ok ? vs : null;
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

    // Color is already multiplied by its opacity, so one draw can mix paint-like and light-like parts.
    private static ID3D11BlendState* MakeBlend(ID3D11Device* device, bool on, byte mask)
    {
        var desc = new D3D11_BLEND_DESC();
        desc.RenderTarget[0].BlendEnable = on;
        desc.RenderTarget[0].SrcBlend = D3D11_BLEND.D3D11_BLEND_ONE;
        desc.RenderTarget[0].DestBlend = on ? D3D11_BLEND.D3D11_BLEND_INV_SRC_ALPHA : D3D11_BLEND.D3D11_BLEND_ZERO;
        desc.RenderTarget[0].BlendOp = D3D11_BLEND_OP.D3D11_BLEND_OP_ADD;
        desc.RenderTarget[0].SrcBlendAlpha = D3D11_BLEND.D3D11_BLEND_ONE;
        desc.RenderTarget[0].DestBlendAlpha = on ? D3D11_BLEND.D3D11_BLEND_INV_SRC_ALPHA : D3D11_BLEND.D3D11_BLEND_ZERO;
        desc.RenderTarget[0].BlendOpAlpha = D3D11_BLEND_OP.D3D11_BLEND_OP_ADD;
        desc.RenderTarget[0].RenderTargetWriteMask = mask;
        ID3D11BlendState* b;
        return device->CreateBlendState(&desc, &b).SUCCEEDED ? b : null;
    }

    private static void Free(void* o)
    {
        if(o != null)
            ((TerraFX.Interop.Windows.IUnknown*)o)->Release();
    }

    private bool Fail(string message)
    {
        _failed = true;
        Status = message;
        Brio.Log.Warning($"[Particles] {message}");
        return false;
    }

    /// <summary>Drawing them failed: off until the plugin is reloaded (the game keeps running normally).</summary>
    public void Stop(Exception ex)
    {
        Fail($"Stopped after an error: {ex.Message}");
        Brio.Log.Error(ex, "[Particles] Drawing failed; turning them off.");
    }

    public void Dispose()
    {
        if(BackgroundInjector.Instance is { } injector)
            injector.WantParticles = false;
        _failed = true;
        Instance = null;
        ReleasePictures();
        ReleaseDecor();
        Free(_lightSrv); Free(_lightRtv); Free(_light); Free(_surfaceSrv); Free(_surface); Free(_orderSrv); Free(_order);
        Free(_corners); Free(_rasterCut); _corners = null; _rasterCut = null;
        Free(_vsSheet); Free(_psSheet); Free(_fine); Free(_psMirror); Free(_psCover); Free(_mirrorSrv); Free(_mirrorRtv); Free(_mirror); Free(_overAll);
        _psMirror = null; _psCover = null; _mirrorSrv = null; _mirrorRtv = null; _mirror = null; _overAll = null;
        _surfaceSrv = null; _surface = null; _orderSrv = null; _order = null; _vsSheet = null; _psSheet = null; _fine = null;
        Free(_vs); Free(_vsFull); Free(_ps); Free(_psLight); Free(_cb); Free(_clamped); Free(_raster); Free(_noDepth); Free(_over); Free(_write);
        _lightSrv = null; _lightRtv = null; _light = null;
        _vs = null; _vsFull = null; _ps = null; _psLight = null; _cb = null;
        Free(_context);
        Free(_device);
        _context = null;
        _device = null;
        GC.SuppressFinalize(this);
    }
}

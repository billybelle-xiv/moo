using Brio.Resources;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin.Services;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using TerraFX.Interop.DirectX;

namespace Brio.Game.World;

/// <summary>The studio on BillyDrop: your own picture, a wall the floor bends into, soft shadows, and a light on the backdrop.</summary>
public unsafe partial class FlatBackgroundRenderer
{
    private const int MostBalls = 160, MostShadowBoxes = 16;

    [StructLayout(LayoutKind.Sequential)]
    private struct StudioParams
    {
        public Vector4 Cam, Ray0, RayX, RayY, Spot, Wall, Glow, GlowAt, Pic, PicLook, Shadow;
        public fixed float Balls[MostBalls * 4];
        public fixed float BoxMin[MostShadowBoxes * 4];
        public fixed float BoxMax[MostShadowBoxes * 4];
    }

    private StudioParams _studio;
    private bool _studioOn;
    private ID3D11Buffer* _studioCb;
    private ID3D11SamplerState* _smooth;
    private bool _studioBroken;
    private readonly List<Vector4> _balls = [];
    private readonly List<(Vector3 Min, Vector3 Max)> _shadowBoxes = [];

    /// <summary>Before each frame is drawn: what's switched on, and where everything is.</summary>
    private void CollectStudio(FlatBackgroundService flat)
    {
        _studioOn = false;
        var s = flat.Settings;
        LookAtPicture(s.ExactColor && s.PictureEnabled ? s.PicturePath : "");
        if(!s.ExactColor || _studioBroken)
            return;
        var v = new StudioParams();
        bool any = false;

        if(_picture.Srv != null && s.PictureEnabled && _pictureShown == s.PicturePath && _pictureH > 0 && _uiDisplay.X > 0 && _uiDisplay.Y > 0)
        {
            // It always covers the whole screen; what sticks out is what you can slide to.
            float picture = _pictureW / (float)_pictureH, screen = _uiDisplay.X / _uiDisplay.Y, zoom = Math.Clamp(s.PictureZoom, 1f, 8f);
            var scale = (picture > screen ? new Vector2(screen / picture, 1f) : new Vector2(1f, picture / screen)) / zoom;
            var slide = (Vector2.One - scale) * 0.5f * Vector2.Clamp(new Vector2(s.PictureX, s.PictureY), -Vector2.One, Vector2.One);
            v.Pic = new(s.PictureFlip ? -scale.X : scale.X, scale.Y, slide.X, slide.Y);
            v.PicLook = new(1f, _pictureH * scale.Y, Math.Clamp(s.PictureBlur, 0f, 1f) * 0.1f, Math.Clamp(s.PictureBrightness, 0f, 2f));
            any = true;
        }

        bool ground = flat.FloorSpot(out var spot, out float spread);
        if(s.GlowEnabled && s.GlowStrength > 0f)
        {
            var at = GlowSpot(flat);
            v.Glow = new(Vector3.Clamp(s.GlowColor, Vector3.Zero, Vector3.One), Math.Clamp(s.GlowStrength, 0f, 1f));
            v.GlowAt = new(at.X, at.Y, Math.Clamp(s.GlowSize, 0.02f, 4f), 0f);
            any = true;
        }

        bool shadow = s.ShadowEnabled && s.ShadowStrength > 0f, wall = s.StudioEnabled && s.StudioStrength > 0f;
        if(ground && (shadow || wall) && CameraRays(out v.Cam, out v.Ray0, out v.RayX, out v.RayY))
        {
            v.Cam.W = spot.Y + Math.Clamp(s.FloorOffset, -3f, 3f);
            var way = v.Ray0 + (v.RayX * 0.5f) + (v.RayY * 0.5f);
            var along = new Vector2(way.X, way.Z);
            // (looking straight down there's only floor)
            if(wall && along.Length() > 0.05f * new Vector3(way.X, way.Y, way.Z).Length())
            {
                along = Vector2.Normalize(along);
                float curve = Math.Clamp(s.StudioCurve, 0.1f, 6f);
                v.Wall = new(Math.Clamp(s.StudioStrength, 0f, 1f), spread + Math.Clamp(s.StudioDistance, 0.5f, 20f) + (curve * 0.5f), curve, Math.Clamp(s.StudioFloor, -1f, 1f));
                any = true;
            }
            v.Spot = new(spot.X, spot.Z, along.X, along.Y);
            if(shadow)
            {
                flat.ShadowShapes(_balls, MostBalls, _shadowBoxes);
                int balls = Math.Min(_balls.Count, MostBalls), boxes = Math.Min(_shadowBoxes.Count, MostShadowBoxes);
                for(int i = 0; i < balls; i++)
                    *(Vector4*)(v.Balls + (i * 4)) = _balls[i];
                for(int i = 0; i < boxes; i++)
                {
                    *(Vector4*)(v.BoxMin + (i * 4)) = new Vector4(_shadowBoxes[i].Min, 0f);
                    *(Vector4*)(v.BoxMax + (i * 4)) = new Vector4(_shadowBoxes[i].Max, 0f);
                }
                if(balls + boxes > 0)
                {
                    v.Shadow = new(Math.Clamp(s.ShadowStrength, 0f, 1f), 0.12f + (Math.Clamp(s.ShadowReach, 0f, 1f) * 1.7f), balls, boxes);
                    any = true;
                }
            }
        }
        _studio = v;
        _studioOn = any;
    }

    /// <summary>Where the light is on the screen, from 0 to 1.</summary>
    public Vector2 GlowSpot(FlatBackgroundService flat)
    {
        var s = flat.Settings;
        var screen = Dalamud.Bindings.ImGui.ImGui.GetIO().DisplaySize;
        var at = new Vector2(0.5f, 0.42f);
        if(s.GlowFollow && screen.X > 0 && screen.Y > 0)
        {
            Vector3 low = new(float.MaxValue), high = new(float.MinValue);
            foreach(var (min, max) in flat.MyActorBounds())
                (low, high) = (Vector3.Min(low, min), Vector3.Max(high, max));
            if(low.X <= high.X && _gameGui.WorldToScreen(Vector3.Lerp(low, high, 0.5f) with { Y = low.Y + ((high.Y - low.Y) * 0.65f) }, out var p, out _))
                at = p / screen;
        }
        return at + new Vector2(s.GlowX * (screen.X > 0 ? screen.Y / screen.X : 1f), s.GlowY);
    }

    private bool EnsureStudio()
    {
        if(_studioCb != null && _smooth != null)
            return true;
        if(_studioBroken)
            return false;
        var desc = new D3D11_BUFFER_DESC
        {
            ByteWidth = (uint)((sizeof(StudioParams) + 15) & ~15),
            Usage = D3D11_USAGE.D3D11_USAGE_DYNAMIC,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER,
            CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_WRITE,
        };
        var look = new D3D11_SAMPLER_DESC
        {
            Filter = D3D11_FILTER.D3D11_FILTER_MIN_MAG_MIP_LINEAR,
            AddressU = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_MIRROR,
            AddressV = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_MIRROR,
            AddressW = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
            ComparisonFunc = D3D11_COMPARISON_FUNC.D3D11_COMPARISON_NEVER,
            MaxLOD = float.MaxValue,
        };
        ID3D11Buffer* cb;
        ID3D11SamplerState* sampler;
        if(_device->CreateBuffer(&desc, null, &cb).SUCCEEDED)
            _studioCb = cb;
        if(_device->CreateSamplerState(&look, &sampler).SUCCEEDED)
            _smooth = sampler;
        if(_studioCb != null && _smooth != null)
            return true;
        ReleaseStudio();
        _studioBroken = true;
        Brio.Log.Warning("[FlatBG] The studio (picture, wall, shadows, light) couldn't be set up on this graphics card.");
        return false;
    }

    /// <summary>Hands it to the main pass. Without it that pass draws the plain backdrop.</summary>
    private void BindStudio(bool on)
    {
        if(!on || !EnsureStudio())
            return;
        D3D11_MAPPED_SUBRESOURCE mapped;
        if(_context->Map((ID3D11Resource*)_studioCb, 0, D3D11_MAP.D3D11_MAP_WRITE_DISCARD, 0, &mapped).FAILED)
            return;
        *(StudioParams*)mapped.pData = _studio;
        _context->Unmap((ID3D11Resource*)_studioCb, 0);
        var cb = _studioCb;
        _context->PSSetConstantBuffers(2, 1, &cb);
        var smooth = _smooth;
        _context->PSSetSamplers(1, 1, &smooth);
        var srv = _picture.Srv;
        _context->PSSetShaderResources(15, 1, &srv);
    }

    private void UnbindStudio()
    {
        ID3D11Buffer* noCb = null;
        _context->PSSetConstantBuffers(2, 1, &noCb);
        ID3D11SamplerState* noSampler = null;
        _context->PSSetSamplers(1, 1, &noSampler);
        ID3D11ShaderResourceView* none = null;
        _context->PSSetShaderResources(15, 1, &none);
    }

    // ---------- The picture ----------

    /// <summary>Its average color, once it's loaded.</summary>
    public static Vector3? PictureColor { get; private set; }
    /// <summary>Why it isn't showing, if there's something wrong with it.</summary>
    public static string PictureTrouble { get; private set; } = "";

    private CapPic _picture; // our own copy, with smaller versions of itself in it
    private uint _pictureW, _pictureH;
    private string _pictureShown = "", _pictureWanted = "";
    private Task<IDalamudTextureWrap>? _pictureLoading;

    private void LookAtPicture(string path)
    {
        if(path != _pictureWanted)
        {
            _pictureWanted = path;
            PictureTrouble = "";
            PictureColor = null;
            DropLoading();
            if(path.Length > 0)
            {
                if(!System.IO.File.Exists(path))
                    PictureTrouble = "That picture isn't there anymore. Pick it again.";
                else if(Brio.TryGetService<ITextureProvider>(out var textures))
                    _pictureLoading = textures.GetFromFile(path).RentAsync();
            }
        }
        if(_pictureLoading is not { IsFaulted: true } and not { IsCanceled: true })
            return;
        Brio.Log.Warning(_pictureLoading.Exception, "[FlatBG] Couldn't open the backdrop picture.");
        PictureTrouble = "This picture couldn't be opened. Try saving it as a PNG or JPG.";
        _pictureLoading = null;
    }

    private void DropLoading()
    {
        _pictureLoading?.ContinueWith(static t => t.Result.Dispose(), TaskContinuationOptions.OnlyOnRanToCompletion);
        _pictureLoading = null;
    }

    /// <summary>While drawing: once it's loaded, makes our own copy.</summary>
    private void TakePicture()
    {
        if(_pictureWanted.Length == 0)
        {
            if(_picture.Tex != null)
                ReleasePic(ref _picture);
            _pictureShown = "";
            return;
        }
        if(_pictureLoading is not { IsCompletedSuccessfully: true } done)
            return;
        _pictureLoading = null;
        using var wrap = done.Result;
        ID3D11Resource* from = null;
        ID3D11Texture2D* tiny = null;
        try
        {
            ReleasePic(ref _picture);
            ((ID3D11ShaderResourceView*)(nint)wrap.Handle.Handle)->GetResource(&from);
            if(from == null)
                throw new InvalidOperationException("no picture in it");
            D3D11_TEXTURE2D_DESC desc;
            ((ID3D11Texture2D*)from)->GetDesc(&desc);
            uint levels = 1 + (uint)BitOperations.Log2(Math.Max(desc.Width, desc.Height));
            (_pictureW, _pictureH) = (desc.Width, desc.Height);

            desc.MipLevels = levels;
            desc.ArraySize = 1;
            desc.Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT;
            desc.CPUAccessFlags = 0;
            desc.BindFlags = (uint)(D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET);
            desc.MiscFlags = (uint)D3D11_RESOURCE_MISC_FLAG.D3D11_RESOURCE_MISC_GENERATE_MIPS;
            ID3D11Texture2D* t;
            ID3D11ShaderResourceView* view;
            if(_device->CreateTexture2D(&desc, null, &t).FAILED)
                throw new InvalidOperationException($"no room for {desc.Width}x{desc.Height} ({desc.Format})");
            _picture.Tex = t;
            if(_device->CreateShaderResourceView((ID3D11Resource*)t, null, &view).FAILED)
                throw new InvalidOperationException("couldn't look at it");
            _picture.Srv = view;
            _context->CopySubresourceRegion((ID3D11Resource*)t, 0, 0, 0, 0, from, 0, null);
            _context->GenerateMips(view);

            // The smallest version is one pixel: the average.
            desc.Width = desc.Height = desc.MipLevels = 1;
            desc.BindFlags = desc.MiscFlags = 0;
            desc.Usage = D3D11_USAGE.D3D11_USAGE_STAGING;
            desc.CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ;
            D3D11_MAPPED_SUBRESOURCE mapped;
            if(_device->CreateTexture2D(&desc, null, &tiny).SUCCEEDED)
            {
                _context->CopySubresourceRegion((ID3D11Resource*)tiny, 0, 0, 0, 0, (ID3D11Resource*)t, levels - 1, null);
                if(_context->Map((ID3D11Resource*)tiny, 0, D3D11_MAP.D3D11_MAP_READ, 0, &mapped).SUCCEEDED)
                {
                    var p = (byte*)mapped.pData;
                    bool blueFirst = desc.Format is DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM or DXGI_FORMAT.DXGI_FORMAT_B8G8R8X8_UNORM or DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM_SRGB;
                    var c = new Vector3(p[blueFirst ? 2 : 0], p[1], p[blueFirst ? 0 : 2]) / 255f;
                    _context->Unmap((ID3D11Resource*)tiny, 0);
                    PictureColor = c;
                }
            }
            _pictureShown = _pictureWanted;
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "[FlatBG] Couldn't use the backdrop picture.");
            PictureTrouble = "This picture couldn't be used. A smaller one may work.";
            ReleasePic(ref _picture);
            _pictureShown = "";
        }
        finally
        {
            if(from != null) from->Release();
            if(tiny != null) tiny->Release();
        }
    }

    private void ReleaseStudio()
    {
        DropLoading();
        _pictureWanted = _pictureShown = "";
        PictureColor = null;
        ReleasePic(ref _picture);
        if(_studioCb != null) _studioCb->Release();
        if(_smooth != null) _smooth->Release();
        _studioCb = null;
        _smooth = null;
    }

    private const string StudioShader = @"
// ---------- The studio: a picture, a curved wall, soft shadows and a light on the backdrop ----------
cbuffer StudioParams : register(b2)
{
    float4 StCam;      // camera, and the floor's height
    float4 StRay0;     // the way into the picture at the top left corner (1 metre deep), and what's added right and down
    float4 StRayX;
    float4 StRayY;
    float4 StSpot;     // middle of your characters (x, z), and which way the wall is (x, z)
    float4 StWall;     // strength (0 = off), how far behind them, how round the curve is, lighter or darker floor
    float4 StGlow;     // the light: color, strength
    float4 StGlowAt;   // where on the screen (0..1), how big (1 = screen height)
    float4 StPic;      // the picture: scale and offset on the screen
    float4 StPicLook;  // 1 = on, its height in pixels over the whole screen, blur (1 = screen height), brightness
    float4 StShadow;   // strength, how high up something still casts one, balls, boxes
    float4 StBalls[160];
    float4 StBoxMin[16];
    float4 StBoxMax[16];
};

Texture2D StPicTex : register(t15);
SamplerState StSmooth : register(s1);

// Worked out once per pixel, like g_Wall.
static float4 g_Pic = float4(0, 0, 0, 0);
static float g_Shade = 1.0;
static float g_Lift = 0.0;
static float g_Glow = 0.0;

// How much of the light from above doesn't reach this spot on the floor.
float StudioShadow(float3 p)
{
    float lit = 1.0;
    int balls = (int)StShadow.z, boxes = (int)StShadow.w;
    [loop] for (int i = 0; i < balls; i++)
    {
        float3 v = StBalls[i].xyz - p;
        float r = StBalls[i].w;
        float up = max(v.y, r * 0.5);
        float d2 = max(v.x * v.x + v.z * v.z + up * up, r * r);
        float high = max(v.y - r, 0.0);
        // (a ball over an open floor, light coming evenly from the whole sky)
        lit *= 1.0 - min(2.4 * up * r * r / (d2 * sqrt(d2)) * exp(-high / StShadow.y), 0.96);
    }
    [loop] for (int b = 0; b < boxes; b++)
    {
        float2 out2 = max(max(StBoxMin[b].xz - p.xz, p.xz - StBoxMax[b].xz), float2(0, 0));
        float tall = StBoxMax[b].y - StBoxMin[b].y;
        float gap = max(StBoxMin[b].y - p.y, 0.0);
        float wide = 0.05 + min(tall, 1.5) * 0.3 * min(StShadow.y, 1.5);
        lit *= 1.0 - 0.8 * saturate(tall / 0.5) * exp(-gap * 3.0 / StShadow.y) * exp(-length(out2) / wide);
    }
    return 1.0 - lit;
}

void StudioAt(float2 at)
{
    if (StPicLook.x > 0.5)
    {
        float2 uv = 0.5 + StPic.zw + (at - 0.5) * StPic.xy;
        float lod = max(log2(StPicLook.y / ScreenSize.y), 0.0);
        if (StPicLook.z < 0.0005)
            g_Pic = float4(StPicTex.SampleLevel(StSmooth, uv, lod).rgb * StPicLook.w, 1);
        else
        {
            float3 sum = float3(0, 0, 0);
            float2 ring = float2(ScreenSize.y / ScreenSize.x, 1.0) * StPic.xy * StPicLook.z;
            lod = max(lod, log2(max(StPicLook.y * StPicLook.z * 0.35, 1.0)));
            [loop] for (int t = 0; t < 32; t++)
            {
                float turn = t * 2.39996;
                sum += StPicTex.SampleLevel(StSmooth, uv + float2(cos(turn), sin(turn)) * ring * sqrt((t + 0.5) / 32.0), lod).rgb;
            }
            g_Pic = float4(sum / 32.0 * StPicLook.w, 1);
        }
    }

    if (StGlow.w > 0.0)
    {
        float2 g = (at - StGlowAt.xy) * float2(ScreenSize.x / ScreenSize.y, 1);
        float gone = dot(g, g) / max(StGlowAt.z * StGlowAt.z, 0.0001);
        g_Glow = StGlow.w * (exp(-gone * 2.2) * 0.75 + 0.25 / (1.0 + gone * 3.0));
    }

    if (StWall.x <= 0.0 && StShadow.x <= 0.0)
        return;
    float3 dir = StRay0.xyz + StRayX.xyz * at.x + StRayY.xyz * at.y;
    float high = StCam.y - StCam.w;
    float level = 0.0;       // 1 = floor, 0 = wall
    float t = -1.0;
    if (dir.y < -0.0001 && high > 0.0)
    {
        t = high / -dir.y;
        level = 1.0;
    }
    if (StWall.x > 0.0)
    {
        // From the side: the floor, a quarter of a circle, and the wall.
        float s0 = dot(StCam.xz - StSpot.xy, StSpot.zw);
        float ds = dot(dir.xz, StSpot.zw);
        float r = StWall.z;
        float tw = ds > 0.0001 ? (StWall.y - s0) / ds : 1e6;
        if (tw > 0.0 && (t < 0.0 || s0 + ds * t > StWall.y - r))
        {
            float y = high + dir.y * tw;
            if (y >= r)
            {
                t = tw;
                level = 0.0;
            }
            else
            {
                float2 c = float2(StWall.y - r, r);
                float2 o = float2(s0, high) - c;
                float2 d = float2(ds, dir.y);
                float A = dot(d, d), B = dot(o, d), C = dot(o, o) - r * r;
                float root = B * B - A * C;
                t = root > 0.0 ? (-B + sqrt(root)) / A : tw;
                level = saturate((r - (high + dir.y * t)) / r);
            }
        }
        float3 q = StCam.xyz + dir * max(t, 0.0);
        float2 around = q.xz - StSpot.xy;
        float pool = 0.35 + 0.65 * exp(-dot(around, around) / 12.0);
        float upTheWall = 1.0 - exp(-max(q.y - StCam.w, 0.0) / 3.5);
        float bend = level * (1.0 - level) * 4.0;
        g_Shade = 1.0 + StWall.x * (level * StWall.w * 0.4 * pool - (1.0 - level) * 0.3 * upTheWall - bend * 0.05);
        g_Lift = StWall.x * level * max(StWall.w, 0.0) * 0.05 * pool;
    }
    if (StShadow.x > 0.0 && level > 0.01 && t > 0.0)
    {
        float dark = 1.0 - StShadow.x * StudioShadow(StCam.xyz + dir * t) * level;
        g_Shade *= dark;
        g_Lift *= dark;
    }
}

float3 StudioColor(float3 c, int2 px)
{
    if (g_Pic.a > 0.5)
        c = g_Pic.rgb;
    c = saturate(c * g_Shade + g_Lift);
    c = 1.0 - (1.0 - c) * (1.0 - saturate(StGlow.rgb * g_Glow));
    // (a little noise: soft fades would show steps otherwise)
    float noise = frac(sin(dot(float2(px), float2(12.9898, 78.233))) * 43758.5453) - 0.5;
    return StPicLook.x > 0.5 || g_Glow > 0.0 || g_Shade != 1.0 ? saturate(c + noise / 255.0) : c;
}

";
}

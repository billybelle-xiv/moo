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

/// <summary>The studio on BillyDrop: your own picture, a paper roll or a white room that stands in the world, shadows, and a light on the backdrop.</summary>
public unsafe partial class FlatBackgroundRenderer
{
    private const int MostBalls = 160, MostShadowBoxes = 16, MostPictureLights = 8;

    [StructLayout(LayoutKind.Sequential)]
    private struct StudioParams
    {
        public Vector4 Cam, Ray0, RayX, RayY, SetAt, SetWay, SetSize, SetLook, SetRig, Key, Glow, GlowAt, PicU, PicV, PicW, PicLook, PicBack, Shadow, ShadowCol;
        public fixed float Balls[MostBalls * 4];
        public fixed float BoxMin[MostShadowBoxes * 4];
        public fixed float BoxMax[MostShadowBoxes * 4];
        public Vector4 PicDeep, PicWall, PicWallWay;
        public fixed float LitAt[MostPictureLights * 4];
        public fixed float LitColor[MostPictureLights * 4];
        public fixed float LitWay[MostPictureLights * 4];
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

        bool ground = flat.FloorSpot(out var spot, out float spread);
        CalmDown(flat, ground, ref spot, ref spread);
        if(PictureReady(s) && PlacePicture(s, ground ? spot : null, spread, out v.PicU, out v.PicV, out v.PicW))
        {
            v.PicLook = new(1f, 0f, Math.Clamp(s.PictureBlur, 0f, 1f) * 0.1f, Math.Clamp(s.PictureBrightness, 0f, 2f));
            v.PicBack = new(s.Color, s.GradientEnabled ? 0f : 1f);
            DeepPicture(s, ground ? spot : null, spread, ref v);
            any = true;
        }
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
            var way = v.Ray0 + (v.RayX * 0.5f) + (v.RayY * 0.5f);
            var along = new Vector2(way.X, way.Z);
            // (looking straight down you can't tell where "behind them" is)
            float? facing = along.Length() > 0.05f * new Vector3(way.X, way.Y, way.Z).Length() ? MathF.Atan2(along.X, along.Y) : null;

            // Like a real one it's put down once, behind them, and then it stays: you walk around it with the camera.
            if(wall && (!s.StudioPlaced || Vector3.DistanceSquared(s.StudioSpot, spot) > 20f * 20f))
            {
                s.StudioPlaced = facing is not null;
                if(facing is { } turn)
                    (s.StudioSpot, s.StudioTurn, s.StudioSpread) = (spot, turn, spread);
            }
            wall &= s.StudioPlaced;
            if(shadow && !s.ShadowPlaced && facing is { } from)
                (s.ShadowTurn, s.ShadowPlaced) = (from, true);
            v.Cam.W = (wall ? s.StudioSpot.Y : spot.Y) + Math.Clamp(s.FloorOffset, -3f, 3f);

            float toWall = wall ? s.StudioTurn + (s.StudioTwist * MathF.PI / 180f) : s.ShadowTurn;
            Vector2 forward = new(MathF.Sin(toWall), MathF.Cos(toWall)), side = new(MathF.Cos(toWall), -MathF.Sin(toWall));
            if(wall)
            {
                bool room = s.StudioShape == 1;
                float half = Math.Clamp(s.StudioWidth, 0.5f, 40f) * 0.5f, behind = s.StudioSpread + Math.Clamp(s.StudioDistance, 0.3f, 20f), tall = Math.Clamp(s.StudioHeight, 0.5f, 20f);
                float curve = Math.Clamp(s.StudioCurve, 0.02f, MathF.Min(behind, room ? half : tall) * 0.95f);
                v.SetAt = new(s.StudioSpot with { Y = v.Cam.W }, Math.Clamp(s.StudioStrength, 0f, 1f));
                v.SetWay = new(forward.X, forward.Y, side.X, side.Y);
                v.SetSize = new(half, behind, s.StudioSpread + Math.Clamp(s.StudioFront, 0f, 20f), tall);
                v.SetLook = new(curve, Math.Clamp(s.StudioFloor, -1f, 1f), Math.Clamp(s.StudioAround, 0f, 1f), room ? 2f : 1f);
                v.SetRig = new(s.StudioStand ? 1f : 0f, 0f, 0f, 0f);
                any = true;
            }
            float low = Math.Clamp(s.ShadowHeight, 10f, 90f) * MathF.PI / 180f, around = s.ShadowAngle * MathF.PI / 180f;
            var level = (side * MathF.Sin(around)) - (forward * MathF.Cos(around));
            v.Key = new(level.X * MathF.Cos(low), MathF.Sin(low), level.Y * MathF.Cos(low), 0.02f + (Math.Clamp(s.ShadowReach, 0f, 1f) * 0.22f));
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
                    v.ShadowCol = new(Vector3.Clamp(s.ShadowColor, Vector3.Zero, Vector3.One), Math.Clamp(s.ShadowSide, 0f, 1f));
                    v.Shadow = new(Math.Clamp(s.ShadowStrength, 0f, 1f), 0.12f + (Math.Clamp(s.ShadowReach, 0f, 1f) * 1.7f), balls, boxes);
                    any = true;
                }
            }
        }
        _studio = v;
        _studioOn = any;
    }

    private Vector3? _calmSpot, _calmChest;
    private float _calmSpread;
    private long _calmAt;

    // Someone who dances throws their arms around, and that moves the middle of them: the wall and the light would shake along.
    private void CalmDown(FlatBackgroundService flat, bool ground, ref Vector3 spot, ref float spread)
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        float follow = 1f - MathF.Exp(-Math.Clamp((float)System.Diagnostics.Stopwatch.GetElapsedTime(_calmAt, now).TotalSeconds, 0f, 1f) * 2.5f);
        _calmAt = now;

        Vector3 low = new(float.MaxValue), high = new(float.MinValue);
        foreach(var (min, max) in flat.MyActorBounds())
            (low, high) = (Vector3.Min(low, min), Vector3.Max(high, max));
        _calmChest = low.X > high.X ? null : Ease(_calmChest, Vector3.Lerp(low, high, 0.5f) with { Y = low.Y + ((high.Y - low.Y) * 0.65f) });

        if(!ground)
        {
            _calmSpot = null;
            return;
        }
        _calmSpread = _calmSpot is null ? spread : _calmSpread + ((spread - _calmSpread) * follow);
        _calmSpot = Ease(_calmSpot, spot);
        spot = _calmSpot.Value with { Y = spot.Y };
        spread = _calmSpread;

        // (someone who's moved somewhere else: right there)
        Vector3 Ease(Vector3? kept, Vector3 to) => kept is { } from && Vector3.DistanceSquared(from, to) < 4f ? Vector3.Lerp(from, to, follow) : to;
    }

    /// <summary>Where the light is on the screen, from 0 to 1.</summary>
    public Vector2 GlowSpot(FlatBackgroundService flat)
    {
        var s = flat.Settings;
        var screen = Dalamud.Bindings.ImGui.ImGui.GetIO().DisplaySize;
        var at = new Vector2(0.5f, 0.42f);
        if(s.GlowFollow && screen.X > 0 && screen.Y > 0)
        {
            if(_calmChest is { } chest && _gameGui.WorldToScreen(chest, out var p, out _))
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
        _context->PSSetShaderResources(17, 1, &none);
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

    /// <summary>BillyDrop is off: a big picture would only fill up your video memory.</summary>
    private void LetGoOfPicture()
    {
        if(_pictureWanted.Length == 0 && _picture.Tex == null)
            return;
        DropLoading();
        _pictureWanted = _pictureShown = "";
        PictureColor = null;
        ReleasePic(ref _picture);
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

    // ---------- Things worked out ahead, so the main pass has less to do ----------

    private ID3D11PixelShader* _psShade, _psWall;
    private bool _shadeBroken, _wallBroken;
    private CapPic _shadePic, _wallPic;
    private uint _shadeW, _shadeH;
    private StudioParams _shadeOf;            // what they were made for
    private (uint W, uint H) _shadeScreen;
    private bool _shadeWhole;                 // nothing moved since: they cover the whole screen, and are kept

    private ID3D11PixelShader* _psBlur;
    private bool _blurBroken, _blurDue;
    private CapPic _blurPic;
    private (Vector4 PlaceU, Vector4 PlaceV, Vector4 PlaceW, float Blur, Vector4 Deep, string File, nint Picture, uint W, uint H) _blurIs, _blurAsked;
    private (int Kind, float Look, uint W, uint H) _wallIs, _wallAsked;

    /// <summary>The soft shadows at half the size. Not for a screenshot, and not when there are only a few shapes to go through.</summary>
    private bool EnsureShade(uint width, uint height)
    {
        if(_studio.Shadow.X <= 0f || _studio.Shadow.Z + _studio.Shadow.W < 6f)
        {
            ReleasePic(ref _shadePic);
            _shadeWhole = false;
            return false;
        }
        if(IsCapturing || _shadeBroken || _studioCb == null && !EnsureStudio())
            return false;
        if(_psShade == null && (_psShade = FloorShader("PSShade")) == null)
        {
            _shadeBroken = true;
            return false;
        }
        uint w = (width + 1) / 2, h = (height + 1) / 2;
        if(_shadePic.Tex != null && _shadeW == w && _shadeH == h)
            return true;
        ReleasePic(ref _shadePic);
        _shadeWhole = false;
        _shadeScreen = default;
        if(!CreatePic(w, h, DXGI_FORMAT.DXGI_FORMAT_R16_FLOAT, out _shadePic))
            return false;
        (_shadeW, _shadeH) = (w, h);
        return true;
    }

    // Nobody moves while you're setting up a pose, and often the camera doesn't either: then the last ones are still right.
    private bool ShadeIsReady(uint width, uint height)
    {
        _studio.SetRig.Y = 1f;
        _studio.SetRig.Z = 0f;
        bool same = _shadeScreen == (width, height) && MemoryMarshal.AsBytes(new ReadOnlySpan<StudioParams>(in _studio)).SequenceEqual(MemoryMarshal.AsBytes(new ReadOnlySpan<StudioParams>(in _shadeOf)));
        if(same && _shadeWhole)
            return true;
        (_shadeOf, _shadeScreen, _shadeWhole) = (_studio, (width, height), same);
        _studio.SetRig.Z = same ? 1f : 0f; // (this once also behind your characters: they could still move in front of it)
        return false;
    }

    private void DrawShade(bool ready, ID3D11RenderTargetView* rtv, D3D11_VIEWPORT screen)
    {
        if(!ready)
            DrawAhead(_psShade, _shadePic.Rtv, _shadeW, _shadeH, rtv, screen);
        var srv = _shadePic.Srv;
        _context->PSSetShaderResources(4, 1, &srv);
    }

    /// <summary>Is the wall's finish drawn already, just like this?</summary>
    private bool WallReady(FlatBackgroundSettings s, in D3D11_TEXTURE2D_DESC screen)
    {
        var now = (s.WallTexture, Math.Clamp(s.WallTextureScale, 0.1f, 8f) + (16f * Math.Clamp(s.WallTextureSeed, 0, 999)), screen.Width, screen.Height);
        bool same = _wallAsked == now; // (while a slider moves it's not worth it)
        _wallAsked = now;
        _wallDue = same && _wallIs != now && !IsCapturing && !_wallBroken;
        return _wallPic.Srv != null && _wallIs == now;
    }

    private bool _wallDue;

    /// <summary>A picture out of focus takes 32 looks per pixel, and it hardly ever changes. (A small blur stays exact: at half the size it would look a little different.)</summary>
    private void BlurReady(in D3D11_TEXTURE2D_DESC screen)
    {
        _blurDue = false;
        if(IsCapturing || _blurBroken)
            return;
        if(_studio.PicLook.X < 0.5f || (_studio.PicLook.Z + _studio.PicDeep.Z) * screen.Height < 20f || _studio.PicLook.W < 0.02f) // (too dark to see: made then, it would stay black)
        {
            ReleasePic(ref _blurPic);
            _blurIs = _blurAsked = default;
            return;
        }
        var now = (_studio.PicU, _studio.PicV, _studio.PicW, _studio.PicLook.Z, _studio.PicDeep, _pictureShown, (nint)_picture.Tex, screen.Width, screen.Height);
        if(_blurPic.Srv != null && _blurIs == now)
            _studio.PicLook.X = 2f;
        else
            _blurDue = _blurAsked == now;
        _blurAsked = now;
    }

    /// <summary>BillyDrop is off: these are only in the way then.</summary>
    private void LetGoOfAhead()
    {
        if(_shadePic.Tex == null && _wallPic.Tex == null && _blurPic.Tex == null)
            return;
        ReleasePic(ref _shadePic);
        ReleasePic(ref _wallPic);
        ReleasePic(ref _blurPic);
        _wallIs = _wallAsked = default;
        _blurIs = _blurAsked = default;
        _shadeScreen = default;
        _shadeWhole = false;
    }

    private void DrawBlur(ID3D11RenderTargetView* rtv, D3D11_VIEWPORT screen)
    {
        if(!_blurDue)
            return;
        _blurDue = false;
        if(_psBlur == null && (_psBlur = FloorShader("PSBlurPic")) == null)
        {
            _blurBroken = true;
            return;
        }
        ReleasePic(ref _blurPic);
        _blurIs = default;
        uint w = (_blurAsked.W + 1) / 2, h = (_blurAsked.H + 1) / 2;
        if(!CreatePic(w, h, DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT, out _blurPic))
        {
            _blurBroken = true;
            return;
        }
        DrawAhead(_psBlur, _blurPic.Rtv, w, h, rtv, screen);
        _blurIs = _blurAsked;
    }

    private void DrawWall(ID3D11RenderTargetView* rtv, D3D11_VIEWPORT screen)
    {
        if(!_wallDue)
        {
            if(_wallPic.Tex != null && Gradient is not { WallTexture: > 0, WallTextureStrength: > 0f })
            {
                ReleasePic(ref _wallPic);
                _wallIs = _wallAsked = default;
            }
            return;
        }
        _wallDue = false;
        if(_psWall == null && (_psWall = FloorShader("PSWall")) == null)
        {
            _wallBroken = true;
            return;
        }
        ReleasePic(ref _wallPic);
        _wallIs = default;
        if(!CreatePic(_wallAsked.W, _wallAsked.H, DXGI_FORMAT.DXGI_FORMAT_R16_FLOAT, out _wallPic))
        {
            _wallBroken = true; // no room for it: worked out every frame, like before
            return;
        }
        DrawAhead(_psWall, _wallPic.Rtv, _wallAsked.W, _wallAsked.H, rtv, screen);
        _wallIs = _wallAsked;
    }

    // Everything the main pass uses is still bound, and is again afterwards.
    private void DrawAhead(ID3D11PixelShader* ps, ID3D11RenderTargetView* target, uint width, uint height, ID3D11RenderTargetView* rtv, D3D11_VIEWPORT screen)
    {
        var small = new D3D11_VIEWPORT(0, 0, width, height, 0, 1);
        _context->RSSetViewports(1, &small);
        _context->OMSetBlendState(null, null, 0xffffffff);
        _context->OMSetRenderTargets(1, &target, null);
        _context->PSSetShader(ps, null, 0);
        _context->Draw(3, 0);
        _context->OMSetRenderTargets(1, &rtv, null);
        _context->RSSetViewports(1, &screen);
        _context->OMSetBlendState(_blend, null, 0xffffffff);
        _context->PSSetShader(_ps, null, 0);
    }

    private void ReleaseStudio()
    {
        ReleasePic(ref _shadePic);
        ReleasePic(ref _wallPic);
        ReleasePic(ref _blurPic);
        _wallIs = _wallAsked = default;
        _blurIs = _blurAsked = default;
        _shadeWhole = false;
        if(_psShade != null) _psShade->Release();
        if(_psWall != null) _psWall->Release();
        if(_psBlur != null) _psBlur->Release();
        _psShade = _psWall = _psBlur = null;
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
// ---------- The studio: a picture, a paper roll or a white room, soft shadows and a light on the backdrop ----------
cbuffer StudioParams : register(b2)
{
    float4 StCam;      // camera, and the floor's height
    float4 StRay0;     // the way into the picture at the top left corner (1 metre deep), and what's added right and down
    float4 StRayX;
    float4 StRayY;
    float4 StSetAt;    // the set: the spot on its floor in front of the wall, and how much you see of it (0 = off)
    float4 StSetWay;   // to the wall (x, z), to its right side (x, z)
    float4 StSetSize;  // half as wide, how far the wall is, how far the paper comes to the front, how high it goes
    float4 StSetLook;  // how round the bend is, lighter or darker floor, how bright it is around it, 1 = paper roll 2 = room
    float4 StSetRig;   // 1 = with its stand, 1 = the shadows are in StShadeTex already, 1 = make those for the whole screen
    float4 StKey;      // to the light, how soft its shadows get
    float4 StGlow;     // the light on the backdrop: color, strength
    float4 StGlowAt;   // where on the screen (0..1), how big (1 = screen height)
    float4 StPicU;     // the picture: where a place on the screen is in it, and how many pixels wide it is
    float4 StPicV;     // (the same downwards, and its height)
    float4 StPicW;     // how deep in it that is: this is what makes the far side smaller
    float4 StPicLook;  // 1 = on, 2 = and it's in StBlurTex already, how many of your lights shine on it, blur (1 = screen height), brightness
    float4 StPicBack;  // the color where the picture ends, 1 = that's all there is (no gradient)
    float4 StShadow;   // strength, how high up something still casts one, balls, boxes
    float4 StShadowCol; // its color, how much of a light from one side it has
    float4 StBalls[160];
    float4 StBoxMin[16];
    float4 StBoxMax[16];
    float4 StPicDeep;    // where the ground in it ends (0 = top, 1 = bottom), up to where it's sharp, blur far away, glowing lights
    float4 StPicWall;    // where it is in the world: a spot on it
    float4 StPicWallWay; // the way it faces
    float4 StLitAt[8];   // your lights: where, how far they reach
    float4 StLitColor[8]; // color, how fast it gets darker
    float4 StLitWay[8];  // where a spot light points, how wide (cosine; -2 = all around)
};

Texture2D StPicTex : register(t15);
SamplerState StSmooth : register(s1);
Texture2D<float> StShadeTex : register(t4); // how dark the shadows are, at half the size
Texture2D StBlurTex : register(t17);        // the picture out of focus, at half the size

// Worked out once per pixel, like g_Wall.
static float3 g_Lit = float3(0, 0, 0); // what your lights add on the picture
static float4 g_Pic = float4(0, 0, 0, 0); // already times how much of the pixel it covers (a)
static float g_Shade = 1.0;
static float g_Lift = 0.0;
static float g_Glow = 0.0;
static float g_Dark = 0.0;
static float g_Level = 1.0;  // 1 = this is the flat floor
static float4 g_Rig = float4(0, 0, 0, 0);
static bool g_NoShadow = false;
static float g_Ready = -1.0; // how dark it is here, when that's known already
static float g_Plain = 0.0;  // the same before anything is put in front of it

// How much of the light doesn't reach this spot, which faces n.
float StudioShadow(float3 p, float3 n)
{
    float lit = 1.0, sun = 1.0;
    float3 l = StKey.xyz;
    int balls = (int)StShadow.z, boxes = (int)StShadow.w;
    [loop] for (int i = 0; i < balls; i++)
    {
        float3 v = StBalls[i].xyz - p;
        float r = StBalls[i].w;
        float up = max(dot(v, n), r * 0.5);
        float3 flatWay = v - n * dot(v, n);
        float d2 = max(dot(flatWay, flatWay) + up * up, r * r);
        float high = max(up - r, 0.0);
        // (a ball over an open floor, light coming evenly from the whole sky)
        lit *= 1.0 - min(2.8 * up * r * r / (d2 * sqrt(d2)) * exp(-high / StShadow.y), 0.96);
        // (and the one light that comes from a side: a soft edge that gets softer with the distance)
        float along = dot(v, l);
        if (along > 0.0)
        {
            float soft = 0.02 + along * StKey.w;
            float reach = r * 1.12 + soft;
            float k = saturate((reach - length(v - l * along)) / (2.0 * soft));
            sun *= 1.0 - 0.97 * k * k * (3.0 - 2.0 * k) * saturate(r * 1.6 / (r * 0.6 + soft));
        }
    }
    [loop] for (int b = 0; b < boxes; b++)
    {
        // Most things aren't boxes: the rounded shape that fits in.
        float3 h = max((StBoxMax[b].xyz - StBoxMin[b].xyz) * 0.5, float3(0.02, 0.02, 0.02));
        float3 c = (StBoxMax[b].xyz + StBoxMin[b].xyz) * 0.5;
        float tall = h.y * 2.0;
        float gap = max(StBoxMin[b].y - p.y, 0.0);
        float wide = 0.08 + min(tall, 1.5) * 0.25 * min(StShadow.y, 1.5);
        float2 e = (p.xz - c.xz) / h.xz;
        float beside = max(length(e) - 1.0, 0.0) * min(h.x, h.z);
        lit *= 1.0 - 0.75 * saturate(tall / 0.4) * exp(-gap * 3.0 / StShadow.y) * exp(-beside / wide) * max(n.y, 0.0);
        float3 v2 = (c - p) / h;
        float3 l2 = l / h;
        float stretch = length(l2);
        l2 /= stretch;
        float along2 = dot(v2, l2);
        if (along2 > 0.0)
        {
            float soft2 = 0.06 + along2 * StKey.w;
            float k2 = saturate((1.05 + soft2 - length(v2 - l2 * along2)) / (2.0 * soft2));
            sun *= 1.0 - 0.9 * k2 * k2 * (3.0 - 2.0 * k2) * saturate(tall / 0.2);
        }
    }
    sun = lerp(1.0, sun, StShadowCol.w * saturate(dot(n, l) * 4.0));
    return 1.0 - pow(max(lit, 0.0001), 1.25) * sun;
}

// How bright a spot of the set is: one big soft light in front of it and above, and light from everywhere. 1 = on the floor in the middle.
float StudioLit(float3 q, float3 n, float bend)
{
    float3 lamp = float3(1.4, 4.6, -3.2) - q;
    float d2 = dot(lamp, lamp);
    float straight = saturate(dot(n, lamp / sqrt(d2)) * 0.85 + 0.15);
    float fall = 33.4 / (d2 + 6.0);
    float wide = 0.62 + 0.38 * n.y;
    return (0.42 * wide + 0.62 * straight * fall * 1.18) * (1.0 - 0.10 * bend) * 0.985;
}

// Outside of a pipe: how much of the pixel it covers and where it's hit.
float StudioPipe(float2 o, float2 d, float2 mid, float r, float pixel, out float t)
{
    float2 m = o - mid;
    float a = max(dot(d, d), 1e-8);
    t = -dot(m, d) / a;
    float miss = length(m + d * t);
    float cover = saturate((r - miss) / max(pixel * t, 1e-5) + 0.5);
    t -= sqrt(max(r * r - miss * miss, 0.0) / a);
    return t > 0.0 ? cover : 0.0;
}

float2 PicAt(float2 at, out float deep)
{
    float3 p = float3(at, 1.0);
    deep = dot(StPicW.xyz, p);
    return float2(dot(StPicU.xyz, p), dot(StPicV.xyz, p)) / max(deep, 0.00001);
}

// Back onto the screen from outside of it, like in a mirror at its edge.
float2 PicFold(float2 at)
{
    return 1.0 - abs(1.0 - frac(at * 0.5) * 2.0);
}

// How blurry it is at this height of the picture. The ground goes from your feet to the horizon, so like with a real lens
// the blur grows evenly up to there, and everything above is far away.
float PicSoft(float v)
{
    float gone = saturate((StPicDeep.y - v) / max(StPicDeep.y - StPicDeep.x, 0.001));
    return StPicLook.z + StPicDeep.z * gone;
}

// The picture at a place on the screen, times how much of it is there.
float4 PicColor(float2 at)
{
    bool on = all(at >= 0.0) && all(at <= 1.0);
    // (half the size is only good enough where it's really blurry)
    float there;
    if (StPicLook.x > 1.5 && on && PicSoft(PicAt(at, there).y) * ScreenSize.y > 14.0)
        return StBlurTex.SampleLevel(StSmooth, at * ScreenSize * 0.5 / floor((ScreenSize + 1.0) * 0.5), 0);
    float deep;
    float2 uv = PicAt(at, deep);
    // (water shows what's next to the screen too)
    if (!on && (deep <= 0.0001 || any(uv < 0.0) || any(uv > 1.0)))
    {
        at = PicFold(at);
        uv = PicAt(at, deep);
        on = true;
    }
    float2 size = float2(StPicU.w, StPicV.w);
    float2 dx = (float2(StPicU.x, StPicV.x) - uv * StPicW.x) / max(deep, 0.00001) / ScreenSize.x;
    float2 dy = (float2(StPicU.y, StPicV.y) - uv * StPicW.y) / max(deep, 0.00001) / ScreenSize.y;
    float a = length(dx * size), b = length(dy * size);
    float lod = log2(max(min(max(a, b), min(a, b) * 2.0), 1.0));
    float soft = PicSoft(uv.y);
    if (soft < 0.0005)
    {
        if (deep <= 0.0001)
            return float4(0, 0, 0, 0);
        float2 into = saturate(min(uv, 1.0 - uv) / max(abs(dx) + abs(dy), 0.0000001) + 0.5);
        float cover = into.x * into.y;
        return cover > 0.0 ? float4(StPicTex.SampleLevel(StSmooth, saturate(uv), lod).rgb, 1) * cover : float4(0, 0, 0, 0);
    }
    float2 ring = float2(ScreenSize.y / ScreenSize.x, 1.0) * soft;
    lod = deep > 0.0001 ? max(lod, log2(max(max(a, b) * ScreenSize.y * soft * 0.35, 1.0))) : 0.0;
    lod = min(lod, 8.0);
    float4 sum = float4(0, 0, 0, 0);
    float all_ = 0.0;
    [loop] for (int t = 0; t < 32; t++)
    {
        float turn = t * 2.39996;
        float2 to = at + float2(cos(turn), sin(turn)) * ring * sqrt((t + 0.5) / 32.0);
        float far;
        float2 look = PicAt(on ? PicFold(to) : to, far);
        if (far > 0.0001 && all(look >= -0.0001) && all(look <= 1.0001))
        {
            // Lamps and the sky between leaves count for more, so they grow into soft discs.
            float3 c = StPicTex.SampleLevel(StSmooth, saturate(look), lod).rgb;
            float glow = 1.0 + StPicDeep.w * 14.0 * pow(saturate(dot(c, float3(0.299, 0.587, 0.114))), 6.0);
            sum += float4(c * glow, glow);
            all_ += 1.0;
        }
    }
    return sum.a > 0.0 ? float4(sum.rgb / sum.a, 1) * (all_ / 32.0) : float4(0, 0, 0, 0);
}

// Your lights on it, as if it was a painted wall standing there.
float3 PicLights(float3 from, float3 dir)
{
    float3 n = StPicWallWay.xyz;
    float down = dot(dir, n);
    float t = abs(down) > 0.00001 ? dot(StPicWall.xyz - from, n) / down : -1.0;
    if (t <= 0.0)
        return float3(0, 0, 0);
    float3 p = from + dir * t;
    float side = down < 0.0 ? 1.0 : -1.0; // the side you're looking at
    float3 sum = float3(0, 0, 0);
    int many = (int)StPicLook.y;
    [loop] for (int i = 0; i < many; i++)
    {
        float3 to = StLitAt[i].xyz - p;
        float far = length(to);
        float reach = StLitAt[i].w;
        if (far >= reach)
            continue;
        to /= max(far, 0.001);
        float straight = saturate(dot(to, n) * side * 0.8 + 0.2);
        float fall = pow(1.0 - far / reach, StLitColor[i].w);
        float cone = StLitWay[i].w < -1.5 ? 1.0 : smoothstep(StLitWay[i].w, lerp(StLitWay[i].w, 1.0, 0.45), dot(-to, StLitWay[i].xyz));
        sum += StLitColor[i].rgb * straight * fall * cone;
    }
    return sum;
}

// What's at this place on the screen, or (in the water) where this ray goes.
void StudioRay(float2 at, float3 from, float3 dir)
{
    g_Shade = 1.0;
    g_Lift = 0.0;
    g_Glow = 0.0;
    g_Dark = 0.0;
    g_Level = 1.0;
    g_Rig = float4(0, 0, 0, 0);
    if (StPicLook.x > 0.5)
    {
        g_Pic = PicColor(at);
        g_Pic.rgb *= StPicLook.w;
        g_Lit = StPicLook.y > 0.5 && g_Pic.a > 0.0 ? PicLights(from, dir) : float3(0, 0, 0);
    }

    if (StGlow.w > 0.0)
    {
        float2 g = (at - StGlowAt.xy) * float2(ScreenSize.x / ScreenSize.y, 1);
        float gone = dot(g, g) / max(StGlowAt.z * StGlowAt.z, 0.0001);
        g_Glow = StGlow.w * (exp(-gone * 2.2) * 0.75 + 0.25 / (1.0 + gone * 3.0));
    }

    bool set = StSetAt.w > 0.0;
    bool shadows = StShadow.x > 0.0 && !g_NoShadow;
    if (!set && !shadows)
        return;
    float pixel = length(StRayY.xyz) / ScreenSize.y; // how wide a pixel is, 1 metre away

    // The open floor.
    float high = from.y - StCam.w;
    float tFloor = dir.y < -0.0001 && high > 0.0 ? high / -dir.y : -1.0;
    if (!set)
    {
        if (g_Ready >= 0.0)
            g_Dark = g_Ready;
        else if (tFloor > 0.0)
            g_Dark = StShadow.x * StudioShadow(from + dir * tFloor, float3(0, 1, 0));
        g_Plain = g_Dark;
        return;
    }

    // Seen from the set: x = to its side, y = up, z = to the wall.
    float2 fw = StSetWay.xy, sd = StSetWay.zw;
    float3 o = float3(dot(from.xz - StSetAt.xz, sd), high, dot(from.xz - StSetAt.xz, fw));
    float3 d = float3(dot(dir.xz, sd), dir.y, dot(dir.xz, fw));
    float W = StSetSize.x, D = StSetSize.y, F = StSetSize.z, H = StSetSize.w, r = StSetLook.x;
    bool room = StSetLook.w > 1.5;

    // What's around it.
    float bright = StSetLook.z;
    g_Level = 0.0;
    float shade = room ? 1.0 : bright * 0.8;
    float dark = 0.0;
    if (tFloor > 0.0)
    {
        float3 q0 = o + d * tFloor;
        float2 e0 = max(float2(abs(q0.x) - W, max(-F - q0.z, q0.z - D)), float2(0, 0));
        shade = bright * lerp(StudioLit(q0, float3(0, 1, 0), 0.0), 0.8, saturate(length(q0.xz) / 14.0)) * (1.0 - 0.3 * exp(-length(e0) / 0.06));
        g_Level = 1.0;
    }

    // The set is a floor, a wall (and side walls), with everything between them round. From inside you always see where the ray leaves it:
    // from beyond the sharp corner back to the round one.
    float t1 = 1e9;
    if (-d.y > 1e-6) t1 = min(t1, o.y / -d.y);
    if (d.z > 1e-6) t1 = min(t1, (D - o.z) / d.z);
    if (room && abs(d.x) > 1e-6) t1 = min(t1, (d.x > 0.0 ? W - o.x : W + o.x) / abs(d.x));
    float3 n = float3(0, 1, 0);
    float3 bendy = float3(0, 0, 0);
    bool hit = t1 < 1e8 && t1 > 0.0;
    if (hit)
    {
        [loop] for (int s = 0; s < 10; s++)
        {
            float3 q = o + d * t1;
            float3 v = max(float3(room ? abs(q.x) - W + r : 0.0, r - q.y, q.z - D + r), float3(0, 0, 0));
            float len = length(v);
            if (len < 1e-5)
                break;
            bendy = v / len;
            n = -float3(bendy.x * (q.x < 0.0 ? -1.0 : 1.0), -bendy.y, bendy.z);
            float slope = -dot(n, d);
            if (slope < 1e-5)
            {
                hit = false;
                break;
            }
            float by = (len - r) / slope;
            t1 -= by;
            if (abs(by) < 0.0002 * t1)
                break;
        }
        hit = hit && t1 > 0.0;
    }
    float covered = 0.0, dark1 = 0.0;
    bool work = shadows && g_Ready < 0.0;
    if (hit)
    {
        float3 q1 = o + d * t1;
        float cover = 1.0;
        if (!room)
        {
            float edge = min(min(W - abs(q1.x), H - q1.y), q1.z + F);
            cover = saturate(edge / max(pixel * t1, 1e-5) + 0.5);
        }
        if (cover > 0.0)
        {
            float level = saturate(n.y);
            float bend = 4.0 * bendy.y * bendy.y * max(bendy.x * bendy.x, bendy.z * bendy.z);
            float lit = StudioLit(q1, n, bend) * (1.0 + StSetLook.y * 0.35 * (level - 0.5));
            if (work)
                dark1 = StShadow.x * StudioShadow(from + dir * t1, float3(n.x * sd.x + n.z * fw.x, n.y, n.x * sd.y + n.z * fw.y));
            covered = cover;
            shade = lerp(shade, lit, cover);
            g_Level = lerp(g_Level, smoothstep(0.93, 1.0, level), cover);
        }
    }

    // (the shadow on the ground around it only where you see that)
    if (work)
    {
        if (covered < 1.0 && tFloor > 0.0)
            dark = StShadow.x * StudioShadow(from + dir * tFloor, float3(0, 1, 0));
        dark = lerp(dark, dark1, covered);
    }
    else if (shadows)
        dark = g_Ready;
    g_Plain = dark;

    // The roll the paper hangs from, and the stand.
    if (!room && StSetRig.x > 0.5)
    {
        float front = hit ? t1 : 1e9;
        float tp;
        [loop] for (int side = -1; side <= 1; side += 2)
        {
            float c1 = StudioPipe(o.xz, d.xz, float2(side * (W + 0.17), D + 0.02), 0.022, pixel, tp);
            float y1 = o.y + d.y * tp;
            if (y1 > 0.0 && y1 < H + 0.16)
            {
                float across = saturate(0.5 + 0.5 * sin((o.x + d.x * tp - side * (W + 0.17)) / 0.022));
                g_Rig = lerp(g_Rig, float4(lerp(float3(0.07, 0.07, 0.08), float3(0.42, 0.42, 0.45), across * across), 1), c1);
            }
        }
        float c2 = StudioPipe(o.yz, d.yz, float2(H + 0.05, D + 0.02), 0.075, pixel, tp);
        float x2 = o.x + d.x * tp;
        float ends = saturate((W + 0.03 - abs(x2)) / max(pixel * tp, 1e-5) + 0.5);
        if (c2 * ends > 0.0)
        {
            float up = (o.y + d.y * tp - H - 0.05) / 0.075;
            shade = lerp(shade, 0.62 + 0.36 * up, c2 * ends);
            dark = lerp(dark, 0.0, c2 * ends);
            g_Rig.a *= 1.0 - c2 * ends;
            g_Level *= 1.0 - c2 * ends;
        }
        float c3 = StudioPipe(o.yz, d.yz, float2(H + 0.05, D + 0.02), 0.018, pixel, tp);
        float x3 = abs(o.x + d.x * tp);
        if (x3 > W + 0.03 && x3 < W + 0.22)
            g_Rig = lerp(g_Rig, float4(0.2, 0.2, 0.22, 1), c3);
    }

    float much = StSetAt.w;
    g_Shade = lerp(1.0, shade, much);
    g_Lift = much * 0.045 * shade;
    g_Dark = dark;
}

// From the half size picture, where that's smooth. At edges (the end of the paper, right under a foot) it's worked out for real: -1.
float StudioReady(int2 px)
{
    if (StSetRig.y < 0.5)
        return -1.0;
    float2 at = (float2(px) - 0.5) * 0.5;
    int2 n = int2(floor(at)), last = (int2(ScreenSize) + 1) / 2 - 1;
    float2 f = at - floor(at);
    float a = StShadeTex.Load(int3(clamp(n, int2(0, 0), last), 0)), b = StShadeTex.Load(int3(clamp(n + int2(1, 0), int2(0, 0), last), 0));
    float c = StShadeTex.Load(int3(clamp(n + int2(0, 1), int2(0, 0), last), 0)), d = StShadeTex.Load(int3(clamp(n + int2(1, 1), int2(0, 0), last), 0));
    if (max(max(a, b), max(c, d)) - min(min(a, b), min(c, d)) > 0.02)
        return -1.0;
    return lerp(lerp(a, b, f.x), lerp(c, d, f.x), f.y);
}

void StudioAt(float2 at)
{
    StudioRay(at, StCam.xyz, StRay0.xyz + StRayX.xyz * at.x + StRayY.xyz * at.y);
}

float3 StudioColor(float3 c, int2 px)
{
    float3 pic = g_Pic.rgb;
    if (StPicLook.y > 0.5 && g_Pic.a > 0.0)
    {
        // Light can only bring out what's there: dark things stay dark, and nothing burns out.
        float3 paint = pic / (g_Pic.a * max(StPicLook.w, 0.05));
        pic = (1.0 - (1.0 - saturate(pic / g_Pic.a)) * exp(-paint * g_Lit)) * g_Pic.a;
    }
    c = c * (1.0 - g_Pic.a) + pic;
    c = saturate(c * g_Shade + g_Lift * (1.0 - c));
    c = 1.0 - (1.0 - c) * (1.0 - saturate(StGlow.rgb * g_Glow));
    c = lerp(c, StShadowCol.rgb, saturate(g_Dark));
    c = lerp(c, g_Rig.rgb, g_Rig.a);
    // (a little noise: soft fades would show steps otherwise)
    float noise = frac(sin(dot(float2(px), float2(12.9898, 78.233))) * 43758.5453) - 0.5;
    return StPicLook.x > 0.5 || g_Glow > 0.0 || g_Shade != 1.0 || g_Dark > 0.0 ? saturate(c + noise / 255.0) : c;
}

";
}

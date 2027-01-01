using Brio.Entities;
using Brio.Entities.Actor;
using Brio.Game.Camera;
using Dalamud.Plugin;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using MessagePack;
using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using KernelTexture = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Texture;

namespace Brio.Game.World;

/// <summary>BillyBrio: a camera's own depth of field. Saved with the camera (and so with scenes and camera presets).</summary>
[MessagePackObject(keyAsPropertyName: true)]
public class CameraLensSettings
{
    public bool On { get; set; }
    public int FocusOn { get; set; }               // 0 = everyone of yours, 1 = one of them, 2 = a distance
    public string FocusName { get; set; } = "";
    public float Distance { get; set; } = 3f;      // metres from the camera
    public float Amount { get; set; } = 0.4f;
    public float Depth { get; set; } = 0.35f;      // this far in front of and behind the focus it's still sharp (metres)
    public float Front { get; set; } = 0.6f;       // how much of it things in front get
    public float Lights { get; set; } = 0.45f;     // how much bright spots glow into the shape
    public int Shape { get; set; }                 // see LensBlur.ShapeNames
    public bool KeepSharp { get; set; } = true;    // your characters stay sharp wherever they stand
    public float Hair { get; set; } = 0.6f;

    public CameraLensSettings Clone() => (CameraLensSettings)MemberwiseClone();
}

/// <summary>
/// BillyBrio: our own depth of field, for every BillyBrio camera. Drawn on the finished picture, before the game's windows and ReShade.
///  - It works with light instead of screen colors, so lamps turn into bright discs (or hexagons, hearts, stars) like with a real lens.
///  - What's in front and what's behind are blurred apart from each other: no halo of your character's colors in the background.
///  - It focuses on your characters by itself, and fine hair is looked after.
/// </summary>
public unsafe partial class LensBlur : IDisposable
{
    public static readonly string[] ShapeNames = ["Round", "Hexagon", "Hearts", "Stars"];
    private const int TapCount = 64;
    private const float MostBlur = 0.06f; // of the screen's height
    private const uint TallestWork = 1440;

    [StructLayout(LayoutKind.Sequential)]
    private struct Values
    {
        public Vector4 Size, DepthUv, Project, Focus, Look, Hair, Small;
        public fixed float Taps[TapCount * 4];
    }

    private struct Pic
    {
        public ID3D11Texture2D* Tex;
        public ID3D11RenderTargetView* Rtv;
        public ID3D11ShaderResourceView* Srv;
        public uint W, H;
    }

    public static LensBlur? Instance { get; private set; }
    public string Status { get; private set; } = "";
    /// <summary>Colors everything that's out of focus. Only to look at, never in a screenshot.</summary>
    public bool ShowFocus { get; set; }
    /// <summary>Where it's sharp right now, in metres from the camera.</summary>
    public float FocusNow { get; private set; }

    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly VirtualCameraManager _cameras;
    private readonly EntityManager _entities;

    private ID3D11Device* _device;
    private ID3D11VertexShader* _vs;
    private ID3D11PixelShader* _psCoc, _psSetup, _psReach, _psSpread, _psLens, _psSmooth, _psOut;
    private ID3D11Buffer* _cb;
    private ID3D11SamplerState* _smooth, _point;
    private ID3D11RasterizerState* _raster;
    private ID3D11DepthStencilState* _noDepth;
    private ID3D11BlendState* _opaque, _write; // color only, everything
    private bool _failed;

    private Pic _copy, _coc, _setup, _reach, _spread, _far, _near, _far2, _near2;
    private DXGI_FORMAT _copyFormat;
    private nint _stencilResource;
    private ID3D11ShaderResourceView* _stencil;

    private Vector4 _project;
    private VirtualCamera? _focusOf;
    private long _focusAt;
    private readonly Vector4[] _taps = new Vector4[TapCount];
    private int _tapsOf = -1;

    public LensBlur(IDalamudPluginInterface pluginInterface, VirtualCameraManager cameras, EntityManager entities)
    {
        Instance = this;
        (_pluginInterface, _cameras, _entities) = (pluginInterface, cameras, entities);
        ShaderCache.Init(pluginInterface);
    }

    public CameraLensSettings? Current => FilmLook.InGPose && _cameras.CurrentCamera?.Lens is { On: true, Amount: > 0f } lens ? lens : null;

    /// <summary>BillyDrop replaces what's behind your characters. A picture there gets this blur on its own (see PictureBlur).</summary>
    public static bool BlockedByBillyDrop => FlatBackgroundService.Instance is { IsActive: true };

    private bool ShouldRun => !_failed && Current is not null && !BlockedByBillyDrop && !CameraFilter.Comparing;

    private static float FarBlur(CameraLensSettings s) => Math.Clamp(s.Amount, 0f, 1f) * 0.055f;

    /// <summary>How blurry a BillyDrop picture this far from the camera is, in screen heights.</summary>
    public float PictureBlur(float away)
        => Current is { } s ? MathF.Min(FarBlur(s) * MathF.Max(MathF.Abs(away - FocusNow) - Math.Clamp(s.Depth, 0f, 50f), 0f) / MathF.Max(away, 0.05f), MostBlur) : 0f;

    /// <summary>About how much video memory it needs for a picture of this size.</summary>
    public long BytesFor(int w, int h)
    {
        if(!ShouldRun)
            return 0;
        var (sw, sh) = WorkSize((uint)Math.Max(w, 2), (uint)Math.Max(h, 2));
        return ((long)w * h * 6) + ((long)sw * sh * 40);
    }

    private static (uint W, uint H) WorkSize(uint w, uint h)
    {
        uint tall = Math.Min((h + 1) / 2, TallestWork);
        return (Math.Max(1, (uint)MathF.Round(w * (tall / (float)h))), tall);
    }

    // ---------- Once per frame, from our own drawing ----------

    public void Prepare()
    {
        if(Current is { } lens)
            FindFocus(lens);
        else
            _focusOf = null;
        if(BackgroundInjector.Instance is not { } injector)
            return;
        try
        {
            if(!ShouldRun || (_device == null && !Initialize()))
            {
                injector.WantLens = false;
                if(!ShouldRun && _copy.Tex != null)
                    ReleasePictures(); // give the video memory back
                return;
            }
            injector.WantLens = injector.EnsureReady();
        }
        catch(Exception ex)
        {
            injector.WantLens = false;
            Stop(ex);
        }
    }

    // ---------- What's sharp ----------

    private static bool Camera(out Matrix4x4 view, out Matrix4x4 project)
    {
        view = project = default;
        var cams = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CameraManager.Instance();
        if(cams == null || cams->CurrentCamera == null || cams->CurrentCamera->RenderCamera == null)
            return false;
        view = cams->CurrentCamera->ViewMatrix;
        view.M44 = 1f;
        project = cams->CurrentCamera->RenderCamera->ProjectionMatrix;
        return true;
    }

    private void FindFocus(CameraLensSettings s)
    {
        if(!Camera(out var view, out _))
            return;
        bool still = FlatBackgroundRenderer.IsCapturing && !Clips.ClipClock.Recording;
        if(still && _focusOf == _cameras.CurrentCamera && FocusNow > 0f)
            return; // not while the pictures for a screenshot are taken

        float want = Math.Clamp(s.Distance, 0.05f, 500f);
        if(s.FocusOn != 2)
        {
            float sum = 0f;
            int count = 0;
            foreach(var actor in _entities.TryGetAllActors())
            {
                if(global::Brio.Game.Actor.OverworldHideService.IsClearedActor(actor.GameObject) || (s.FocusOn == 1 && actor.FriendlyName != s.FocusName))
                    continue;
                if(!LightFxService.TryBone(actor, "j_kao", out var at, out _))
                    continue;
                float away = MathF.Abs(Vector3.Transform(at, view).Z);
                if(away is < 0.05f or > 500f)
                    continue;
                sum += away;
                count++;
            }
            if(count > 0)
                want = sum / count;
        }

        long now = Stopwatch.GetTimestamp();
        float passed = (float)Stopwatch.GetElapsedTime(_focusAt, now).TotalSeconds;
        _focusAt = now;
        // Another camera, or one that was off: right there. Otherwise it slides, like someone turning the ring.
        FocusNow = _focusOf != _cameras.CurrentCamera || FocusNow <= 0f || passed > 1f ? want : FocusNow + ((want - FocusNow) * (1f - MathF.Exp(-passed * 10f)));
        _focusOf = _cameras.CurrentCamera;
    }

    // ---------- The shape ----------

    /// <summary>How far the edge of a shape is in this direction (up is up).</summary>
    public static float ShapeEdge(int shape, float turn)
    {
        switch(shape)
        {
            case 1:
            {
                float part = MathF.PI / 3f, a = turn - (MathF.Floor(turn / part) * part) - (part / 2f);
                return MathF.Cos(part / 2f) / MathF.Cos(a) * 1.06f;
            }
            case 2:
            {
                // (the well-known heart: (x2 + y2 - 1)3 = x2 y3)
                float x = MathF.Cos(turn), y = MathF.Sin(turn), low = 0f, high = 2f;
                for(int i = 0; i < 20; i++)
                {
                    float r = (low + high) * 0.5f, px = x * r, py = (y * r) + 0.1f, k = (px * px) + (py * py) - 1f;
                    if((k * k * k) - (px * px * py * py * py) <= 0f)
                        low = r;
                    else
                        high = r;
                }
                return low * 0.95f;
            }
            case 3:
            {
                float part = MathF.PI * 2f / 5f, a = turn - (MathF.PI / 2f);
                a = MathF.Abs(a - (MathF.Round(a / part) * part)); // 0 = at a tip, half a part = between two
                const float inner = 0.5f, outer = 1.3f;
                float half = part / 2f;
                // the straight line from the tip to the corner between two tips
                var tip = new Vector2(outer, 0f);
                var notch = new Vector2(MathF.Cos(half), MathF.Sin(half)) * inner * outer;
                var along = notch - tip;
                var way = new Vector2(MathF.Cos(a), MathF.Sin(a));
                return ((tip.X * along.Y) - (tip.Y * along.X)) / ((way.X * along.Y) - (way.Y * along.X));
            }
            default:
                return 1f;
        }
    }

    /// <summary>Evenly spread places in the shape: x and y on the screen, how far out (1 = the edge), and how much it counts.</summary>
    public static void FillTaps(int shape, Span<Vector4> taps)
    {
        // Round ones, pulled out to the edge of the shape: that way the outline stays crisp, also at the tips. Where they're further
        // apart each one counts for more.
        float all = 0f;
        for(int i = 0; i < taps.Length; i++)
        {
            float turn = i * 2.39996323f, out_ = MathF.Sqrt((i + 0.5f) / taps.Length);
            turn -= MathF.Floor(turn / (MathF.PI * 2f)) * MathF.PI * 2f;
            float edge = ShapeEdge(shape, turn), r = out_ * edge;
            // A lamp shows the shape the other way around from how it's looked up, and down is more on the screen.
            taps[i] = new(-MathF.Cos(turn) * r, MathF.Sin(turn) * r, out_, edge * edge);
            all += edge * edge;
        }
        for(int i = 0; i < taps.Length; i++)
            taps[i].W *= taps.Length / all;
    }

    // ---------- Drawing (called by BackgroundInjector, inside the game's frame) ----------

    public void Apply(ID3D11DeviceContext* c, nint screenPicture)
    {
        if(c == null || screenPicture == 0 || _device == null || !ShouldRun || Current is not { } s || FocusNow <= 0f)
            return;
        var res = (ID3D11Resource*)screenPicture;
        D3D11_TEXTURE2D_DESC desc;
        ((ID3D11Texture2D*)res)->GetDesc(&desc);
        if(desc.SampleDesc.Count != 1 || desc.Width < 64 || desc.Height < 64)
            return;
        var stencil = FindDepth(out var depth, out var depthUv);
        if(stencil == null || depth == null || !Camera(out _, out var p))
        {
            Status = "Can't see how far away things are right now, so the blur is paused.";
            return;
        }
        if(!EnsurePictures(desc))
        {
            Status = "Not enough video memory for the depth of field.";
            return;
        }
        _project = new(p.M33, p.M34, p.M43, p.M44);

        var viewDesc = new D3D11_RENDER_TARGET_VIEW_DESC { Format = TypedFormat(desc.Format), ViewDimension = D3D11_RTV_DIMENSION.D3D11_RTV_DIMENSION_TEXTURE2D };
        ID3D11RenderTargetView* screen;
        if(_device->CreateRenderTargetView(res, &viewDesc, &screen).FAILED)
        {
            Status = "Couldn't draw into the game's picture.";
            return;
        }

        int shape = Math.Clamp(s.Shape, 0, ShapeNames.Length - 1);
        if(_tapsOf != shape)
        {
            FillTaps(shape, _taps);
            _tapsOf = shape;
        }
        var v = new Values
        {
            Size = new(desc.Width, desc.Height, desc.Height / (float)desc.Width, 0f),
            DepthUv = depthUv,
            Project = _project,
            Focus = new(FocusNow, Math.Clamp(s.Depth, 0f, 50f), FarBlur(s), Math.Clamp(s.Front, 0f, 1f)),
            Look = new(Math.Clamp(s.Lights, 0f, 1f) * 0.96f, MostBlur, s.KeepSharp ? 1f : 0f, ShowFocus && !FlatBackgroundRenderer.IsCapturing ? 1f : 0f),
            Hair = new(Math.Clamp(s.Hair, 0f, 1f), 0.0045f, 0f, 0f),
            Small = new(_setup.W, _setup.H, 0f, 0f),
        };
        for(int i = 0; i < TapCount; i++)
            *(Vector4*)(v.Taps + (i * 4)) = _taps[i];

        var saved = new BackgroundBloom.SavedState();
        saved.Save(c);
        try
        {
            c->OMSetRenderTargets(0, null, null);
            c->CopyResource((ID3D11Resource*)_copy.Tex, res);

            D3D11_MAPPED_SUBRESOURCE mapped;
            if(c->Map((ID3D11Resource*)_cb, 0, D3D11_MAP.D3D11_MAP_WRITE_DISCARD, 0, &mapped).FAILED)
                return;
            *(Values*)mapped.pData = v;
            c->Unmap((ID3D11Resource*)_cb, 0);

            c->IASetInputLayout(null);
            c->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            c->VSSetShader(_vs, null, 0);
            c->GSSetShader(null, null, 0);
            c->HSSetShader(null, null, 0);
            c->DSSetShader(null, null, 0);
            c->RSSetState(_raster);
            c->OMSetDepthStencilState(_noDepth, 0);
            var samplers = stackalloc ID3D11SamplerState*[2] { _smooth, _point };
            c->PSSetSamplers(0, 2, samplers);
            var cb = _cb;
            c->PSSetConstantBuffers(0, 1, &cb);

            Pass(c, _psCoc, _coc.Rtv, null, _coc.W, _coc.H, _write, depth, stencil);
            Pass(c, _psSetup, _setup.Rtv, null, _setup.W, _setup.H, _write, _copy.Srv, _coc.Srv);
            Pass(c, _psReach, _reach.Rtv, null, _reach.W, _reach.H, _write, _setup.Srv);
            Pass(c, _psSpread, _spread.Rtv, null, _spread.W, _spread.H, _write, _reach.Srv);
            Pass(c, _psLens, _far.Rtv, _near.Rtv, _far.W, _far.H, _write, _setup.Srv, _spread.Srv);
            Pass(c, _psSmooth, _far2.Rtv, _near2.Rtv, _far2.W, _far2.H, _write, _far.Srv, _near.Srv, _setup.Srv, _spread.Srv);
            Pass(c, _psOut, screen, null, desc.Width, desc.Height, _opaque, _copy.Srv, _coc.Srv, _far2.Srv, _near2.Srv);
            Status = "";
        }
        finally
        {
            saved.Restore(c);
            screen->Release();
        }
    }

    private static void Pass(ID3D11DeviceContext* c, ID3D11PixelShader* ps, ID3D11RenderTargetView* target, ID3D11RenderTargetView* second, uint w, uint h, ID3D11BlendState* blend,
        ID3D11ShaderResourceView* t0, ID3D11ShaderResourceView* t1 = null, ID3D11ShaderResourceView* t2 = null, ID3D11ShaderResourceView* t3 = null)
    {
        // Let go of the last pass first (a picture can't be read and drawn into at once).
        c->OMSetRenderTargets(0, null, null);
        var srvs = stackalloc ID3D11ShaderResourceView*[4] { t0, t1, t2, t3 };
        c->PSSetShaderResources(0, 4, srvs);
        var targets = stackalloc ID3D11RenderTargetView*[2] { target, second };
        c->OMSetRenderTargets(second == null ? 1u : 2u, targets, null);
        var viewport = new D3D11_VIEWPORT(0, 0, w, h, 0, 1);
        c->RSSetViewports(1, &viewport);
        var f = stackalloc float[4] { 1f, 1f, 1f, 1f };
        c->OMSetBlendState(blend, f, 0xffffffff);
        c->PSSetShader(ps, null, 0);
        c->Draw(3, 0);
    }

    // The game's depth, and its marks for what's a character (they're in the same place).
    private ID3D11ShaderResourceView* FindDepth(out ID3D11ShaderResourceView* depth, out Vector4 uv)
    {
        depth = null;
        uv = default;
        var rtm = RenderTargetManager.Instance();
        if(rtm == null)
            return null;
        var tex = *(KernelTexture**)((byte*)rtm + FlatBackgroundRenderer.DepthSources[0].Offset);
        if(tex == null || tex->D3D11ShaderResourceView == null || tex->AllocatedWidth == 0 || tex->AllocatedHeight == 0)
            return null;
        depth = (ID3D11ShaderResourceView*)tex->D3D11ShaderResourceView;
        uv = new((float)tex->ActualWidth / tex->AllocatedWidth, (float)tex->ActualHeight / tex->AllocatedHeight, tex->AllocatedWidth, tex->AllocatedHeight);

        ID3D11Resource* res = null;
        depth->GetResource(&res);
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
            var look = new D3D11_SHADER_RESOURCE_VIEW_DESC { Format = format, ViewDimension = D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_TEXTURE2D };
            look.Texture2D.MipLevels = 1;
            ID3D11ShaderResourceView* srv;
            if(_device->CreateShaderResourceView(res, &look, &srv).FAILED)
                return null;
            return _stencil = srv;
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

    private bool EnsurePictures(in D3D11_TEXTURE2D_DESC screen)
    {
        if(_copyFormat != screen.Format)
        {
            Release(ref _copy);
            _copyFormat = screen.Format;
        }
        var (w, h) = WorkSize(screen.Width, screen.Height);
        const DXGI_FORMAT one = DXGI_FORMAT.DXGI_FORMAT_R16_FLOAT, four = DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT;
        return Ensure(ref _copy, screen.Width, screen.Height, screen.Format, target: false) && Ensure(ref _coc, screen.Width, screen.Height, one)
            && Ensure(ref _reach, 160, 90, one) && Ensure(ref _spread, 160, 90, one) && Ensure(ref _setup, w, h, four)
            && Ensure(ref _far, w, h, four) && Ensure(ref _near, w, h, four) && Ensure(ref _far2, w, h, four) && Ensure(ref _near2, w, h, four);
    }

    private bool Ensure(ref Pic pic, uint w, uint h, DXGI_FORMAT format, bool target = true)
    {
        if(pic.Tex != null && pic.W == w && pic.H == h)
            return true;
        Release(ref pic);
        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = w, Height = h, MipLevels = 1, ArraySize = 1, Format = format,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
            Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE | (target ? (uint)D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET : 0u),
        };
        ID3D11Texture2D* tex;
        if(_device->CreateTexture2D(&desc, null, &tex).FAILED)
            return false;
        pic.Tex = tex;
        (pic.W, pic.H) = (w, h);
        var look = new D3D11_SHADER_RESOURCE_VIEW_DESC { Format = TypedFormat(format), ViewDimension = D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_TEXTURE2D };
        look.Texture2D.MipLevels = 1;
        ID3D11ShaderResourceView* srv;
        ID3D11RenderTargetView* rtv = null;
        if(_device->CreateShaderResourceView((ID3D11Resource*)tex, &look, &srv).FAILED)
        {
            Release(ref pic);
            return false;
        }
        pic.Srv = srv;
        if(target && _device->CreateRenderTargetView((ID3D11Resource*)tex, null, &rtv).FAILED)
        {
            Release(ref pic);
            return false;
        }
        pic.Rtv = rtv;
        return true;
    }

    private static void Free(void* o)
    {
        if(o != null)
            ((TerraFX.Interop.Windows.IUnknown*)o)->Release();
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
        Release(ref _copy); Release(ref _coc); Release(ref _setup); Release(ref _reach); Release(ref _spread);
        Release(ref _far); Release(ref _near); Release(ref _far2); Release(ref _near2);
        Free(_stencil);
        _stencil = null;
        _stencilResource = 0;
    }

    // ---------- Setup ----------

    private bool Initialize()
    {
        if(!ShaderCache.EnsureReady(ShaderSource, ShaderName, Shaders))
        {
            Status = "Getting the blur ready...";
            return false;
        }
        var device = (ID3D11Device*)(nint)_pluginInterface.UiBuilder.DeviceHandle;
        if(device == null)
            return false;

        var code = ShaderCache.Get(ShaderSource, "VSMain", "vs_5_0", ShaderName);
        if(code == null)
            return Fail("Couldn't compile the depth of field shader (see log).");
        ID3D11VertexShader* vs;
        bool ok = device->CreateVertexShader(code->GetBufferPointer(), code->GetBufferSize(), null, &vs).SUCCEEDED;
        code->Release();
        if(!ok)
            return Fail("Couldn't create the depth of field shaders.");
        _vs = vs;
        if((_psCoc = MakePs(device, "PSCoc")) == null || (_psSetup = MakePs(device, "PSSetup")) == null || (_psReach = MakePs(device, "PSReach")) == null
            || (_psSpread = MakePs(device, "PSSpread")) == null || (_psLens = MakePs(device, "PSLens")) == null || (_psSmooth = MakePs(device, "PSSmooth")) == null
            || (_psOut = MakePs(device, "PSOut")) == null)
            return Fail("Couldn't create the depth of field shaders (see log).");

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
        _smooth = MakeSampler(device, D3D11_FILTER.D3D11_FILTER_MIN_MAG_MIP_LINEAR);
        _point = MakeSampler(device, D3D11_FILTER.D3D11_FILTER_MIN_MAG_MIP_POINT);
        _write = MakeBlend(device, (byte)D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_ALL);
        _opaque = MakeBlend(device, (byte)(D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_RED | D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_GREEN | D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_BLUE));
        var rasterDesc = new D3D11_RASTERIZER_DESC { FillMode = D3D11_FILL_MODE.D3D11_FILL_SOLID, CullMode = D3D11_CULL_MODE.D3D11_CULL_NONE, DepthClipEnable = true };
        ID3D11RasterizerState* raster;
        if(device->CreateRasterizerState(&rasterDesc, &raster).SUCCEEDED)
            _raster = raster;
        var depthDesc = new D3D11_DEPTH_STENCIL_DESC { DepthEnable = false, DepthWriteMask = D3D11_DEPTH_WRITE_MASK.D3D11_DEPTH_WRITE_MASK_ZERO, DepthFunc = D3D11_COMPARISON_FUNC.D3D11_COMPARISON_ALWAYS };
        ID3D11DepthStencilState* noDepth;
        if(device->CreateDepthStencilState(&depthDesc, &noDepth).SUCCEEDED)
            _noDepth = noDepth;
        if(_cb == null || _smooth == null || _point == null || _write == null || _opaque == null || _raster == null || _noDepth == null)
            return Fail("Couldn't create the depth of field's drawing objects.");

        _device = device;
        _device->AddRef();
        Status = "";
        Brio.Log.Info("[Lens] BillyBrio's depth of field is ready.");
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

    private static ID3D11SamplerState* MakeSampler(ID3D11Device* device, D3D11_FILTER filter)
    {
        const D3D11_TEXTURE_ADDRESS_MODE edge = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP;
        var desc = new D3D11_SAMPLER_DESC { Filter = filter, AddressU = edge, AddressV = edge, AddressW = edge, ComparisonFunc = D3D11_COMPARISON_FUNC.D3D11_COMPARISON_NEVER, MaxLOD = float.MaxValue };
        ID3D11SamplerState* s;
        return device->CreateSamplerState(&desc, &s).SUCCEEDED ? s : null;
    }

    private static ID3D11BlendState* MakeBlend(ID3D11Device* device, byte mask)
    {
        var desc = new D3D11_BLEND_DESC { IndependentBlendEnable = false };
        desc.RenderTarget[0].RenderTargetWriteMask = mask;
        desc.RenderTarget[0].SrcBlend = desc.RenderTarget[0].SrcBlendAlpha = D3D11_BLEND.D3D11_BLEND_ONE;
        desc.RenderTarget[0].DestBlend = desc.RenderTarget[0].DestBlendAlpha = D3D11_BLEND.D3D11_BLEND_ZERO;
        desc.RenderTarget[0].BlendOp = desc.RenderTarget[0].BlendOpAlpha = D3D11_BLEND_OP.D3D11_BLEND_OP_ADD;
        ID3D11BlendState* b;
        return device->CreateBlendState(&desc, &b).SUCCEEDED ? b : null;
    }

    private bool Fail(string message)
    {
        _failed = true;
        Status = message;
        Brio.Log.Warning($"[Lens] {message}");
        return false;
    }

    /// <summary>Drawing it failed: off until the plugin is reloaded (the game keeps running normally).</summary>
    public void Stop(Exception ex)
    {
        Fail($"Stopped after an error: {ex.Message}");
        Brio.Log.Error(ex, "[Lens] The depth of field failed; turning it off.");
    }

    public void Dispose()
    {
        if(BackgroundInjector.Instance is { } injector)
            injector.WantLens = false;
        _failed = true;
        Instance = null;
        ReleasePictures();
        Free(_vs); Free(_psCoc); Free(_psSetup); Free(_psReach); Free(_psSpread); Free(_psLens); Free(_psSmooth); Free(_psOut);
        Free(_cb); Free(_smooth); Free(_point); Free(_raster); Free(_noDepth); Free(_opaque); Free(_write);
        _vs = null;
        _cb = null;
        Free(_device);
        _device = null;
        GC.SuppressFinalize(this);
    }
}

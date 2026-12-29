using System;
using System.Numerics;
using System.Runtime.InteropServices;
using TerraFX.Interop.DirectX;

namespace Brio.Game.World;

/// <summary>The glossy floor: your characters mirrored softly in the ground they stand on, on BillyDrop.</summary>
public unsafe partial class FlatBackgroundRenderer
{
    [StructLayout(LayoutKind.Sequential)]
    private struct FloorParams
    {
        public Vector4 Cam;   // camera, and the floor's height
        public Vector4 Ray0;  // the way into the picture at the top left corner (1 metre deep), and what's added right and down
        public Vector4 RayX;
        public Vector4 RayY;
        public Vector4 Col0;  // world -> picture
        public Vector4 Col1;
        public Vector4 Col3;
        public Vector4 Look;  // strength, how high it reaches, blur (pixels per metre up at 1 metre away)
        public Vector4 Spot;  // middle of your characters (x, z), how far they spread, how far the floor goes on around them
        public Vector4 Water; // 1 = water, how strong the ripples are, the time, how big they are
        public Vector4 Tint;  // the water's color, how much of it
        public Vector4 Size;  // how many pixels of the screen one of the first pass is
    }

    private ID3D11PixelShader* _psFloorTrace;
    private ID3D11PixelShader* _psFloorOver;
    private ID3D11Buffer* _floorCb;
    private CapPic _floorPic;
    private uint _floorW, _floorH;
    private bool _floorBroken;

    private static bool FloorWanted => Gradient is { FloorEnabled: true, FloorStrength: > 0f };

    /// <summary>Where the camera and the floor are this frame. False when there's nothing to mirror.</summary>
    private static bool FloorValues(uint height, out FloorParams v)
    {
        v = default;
        if(!FloorWanted || Gradient is not { } s || FlatBackgroundService.Instance is not { } flat || !flat.FloorSpot(out var spot, out float spread))
            return false;
        var cams = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CameraManager.Instance();
        if(cams == null || cams->CurrentCamera == null || cams->CurrentCamera->RenderCamera == null)
            return false;
        Matrix4x4 view = cams->CurrentCamera->ViewMatrix;
        view.M44 = 1f;
        Matrix4x4 proj = cams->CurrentCamera->RenderCamera->ProjectionMatrix;
        if(MathF.Abs(proj.M34) < 0.5f || MathF.Abs(proj.M11) < 1e-5f || MathF.Abs(proj.M22) < 1e-5f || !Matrix4x4.Invert(view, out var inverse))
            return false;

        var cam = inverse.Translation;
        float sign = proj.M34 < 0 ? -1f : 1f;
        var right = new Vector3(view.M11, view.M21, view.M31);
        var up = new Vector3(view.M12, view.M22, view.M32);
        var forward = new Vector3(view.M13, view.M23, view.M33) * sign;
        float midX = proj.M31 * sign, midY = proj.M32 * sign;
        Vector3 Way(float x, float y) => forward + (right * ((x - midX) / proj.M11)) + (up * ((y - midY) / proj.M22));

        var corner = Way(-1f, 1f);
        var across = (right * proj.M11) + (forward * midX);
        var along = (up * proj.M22) + (forward * midY);
        v.Cam = new Vector4(cam, spot.Y + Math.Clamp(s.FloorOffset, -3f, 3f));
        v.Ray0 = new Vector4(corner, 0f);
        v.RayX = new Vector4(Way(1f, 1f) - corner, 0f);
        v.RayY = new Vector4(Way(-1f, -1f) - corner, 0f);
        v.Col0 = new Vector4(across, -Vector3.Dot(cam, across));
        v.Col1 = new Vector4(along, -Vector3.Dot(cam, along));
        v.Col3 = new Vector4(forward, -Vector3.Dot(cam, forward));
        // How far from the middle there's something to mirror.
        float reach = 0.3f;
        var middle = new Vector2(spot.X, spot.Z);
        void Around(Vector3 min, Vector3 max) => reach = MathF.Max(reach, Vector2.Max(Vector2.Abs(new Vector2(min.X, min.Z) - middle), Vector2.Abs(new Vector2(max.X, max.Z) - middle)).Length());
        foreach(var (min, max) in flat.MyActorBounds())
            Around(min, max);
        foreach(var box in flat.SolidBoxes)
            if(box.Size.Length() < 25f)
                Around(box.Min, box.Max);

        bool water = s.FloorWater;
        v.Look = new Vector4(Math.Clamp(s.FloorStrength, 0f, 1f), water ? 2.5f : Math.Clamp(s.FloorReach, 0.1f, 3f),
            (water ? 0.02f : Math.Clamp(s.FloorBlur, 0f, 1f)) * 0.06f * MathF.Abs(proj.M22) * 0.5f * height, MathF.Min(reach, 25f));
        v.Spot = new Vector4(spot.X, spot.Z, spread, water ? 60f : 4f);
        v.Water = new Vector4(water ? 1f : 0f, Math.Clamp(s.FloorRipples, 0f, 1f), WaterTime(s), Math.Clamp(s.FloorRippleSize, 0.1f, 5f));
        v.Tint = new Vector4(Vector3.Clamp(s.FloorTint, Vector3.Zero, Vector3.One), Math.Clamp(s.FloorTintAmount, 0f, 1f));
        v.Size = new Vector4(water ? 1f : 2f, 0f, 0f, 0f);
        return true;
    }

    /// <summary>What turns the game's depth into a place in the world.</summary>
    internal static bool LensNow(out Vector4 lens, out Vector4 from, out Vector4 ray0, out Vector4 rayX, out Vector4 rayY)
    {
        lens = default;
        if(!CameraRays(out from, out ray0, out rayX, out rayY))
            return false;
        var p = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CameraManager.Instance()->CurrentCamera->RenderCamera->ProjectionMatrix;
        lens = new(p.M33, p.M34, p.M43, p.M44);
        return true;
    }

    /// <summary>The camera, and the way from it into the picture (1 metre deep): at the top left corner, and what's added going right and down.</summary>
    private static bool CameraRays(out Vector4 from, out Vector4 ray0, out Vector4 rayX, out Vector4 rayY)
    {
        from = ray0 = rayX = rayY = default;
        var cams = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CameraManager.Instance();
        if(cams == null || cams->CurrentCamera == null || cams->CurrentCamera->RenderCamera == null)
            return false;
        Matrix4x4 view = cams->CurrentCamera->ViewMatrix;
        view.M44 = 1f;
        Matrix4x4 proj = cams->CurrentCamera->RenderCamera->ProjectionMatrix;
        if(MathF.Abs(proj.M34) < 0.5f || MathF.Abs(proj.M11) < 1e-5f || MathF.Abs(proj.M22) < 1e-5f || !Matrix4x4.Invert(view, out var inverse))
            return false;
        float sign = proj.M34 < 0 ? -1f : 1f;
        var right = new Vector3(view.M11, view.M21, view.M31);
        var up = new Vector3(view.M12, view.M22, view.M32);
        var forward = new Vector3(view.M13, view.M23, view.M33) * sign;
        Vector3 Way(float x, float y) => forward + (right * ((x - (proj.M31 * sign)) / proj.M11)) + (up * ((y - (proj.M32 * sign)) / proj.M22));
        var corner = Way(-1f, 1f);
        from = new(inverse.Translation, 0f);
        ray0 = new(corner, 0f);
        rayX = new(Way(1f, 1f) - corner, 0f);
        rayY = new(Way(-1f, -1f) - corner, 0f);
        return true;
    }

    private static float s_waterTime;
    private static long s_waterAt;

    // The waves hold still for a screenshot, and go with the clip's own clock while one is being made.
    private static float WaterTime(FlatBackgroundSettings s)
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        float passed = Math.Clamp((float)System.Diagnostics.Stopwatch.GetElapsedTime(s_waterAt, now).TotalSeconds, 0f, 0.1f), speed = Math.Clamp(s.FloorRippleSpeed, 0f, 3f);
        s_waterAt = now;
        if(s_clip)
            return s_waterTime + (global::Brio.Game.World.Clips.ClipClock.Time * speed);
        if(!IsCapturing && !WorldStop.HeldForShot)
            s_waterTime = (s_waterTime + (passed * speed)) % 3600f;
        return s_waterTime;
    }

    private bool EnsureFloor(uint width, uint height, bool whole)
    {
        if(_floorBroken)
            return false;
        if(_psFloorTrace == null || _psFloorOver == null || _floorCb == null)
        {
            _psFloorTrace = FloorShader("PSFloorTrace");
            _psFloorOver = FloorShader("PSFloorOver");
            var desc = new D3D11_BUFFER_DESC
            {
                ByteWidth = (uint)((sizeof(FloorParams) + 15) & ~15),
                Usage = D3D11_USAGE.D3D11_USAGE_DYNAMIC,
                BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER,
                CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_WRITE,
            };
            ID3D11Buffer* cb;
            if(_device->CreateBuffer(&desc, null, &cb).SUCCEEDED)
                _floorCb = cb;
            if(_psFloorTrace == null || _psFloorOver == null || _floorCb == null)
            {
                // Only the floor is missing then; the rest of BillyDrop doesn't need it.
                ReleaseFloor();
                _floorBroken = true;
                Brio.Log.Warning("[FlatBG] The glossy floor couldn't be set up on this graphics card.");
                return false;
            }
        }

        uint w = whole ? width : Math.Max(1, width / 2), h = whole ? height : Math.Max(1, height / 2); // (water is a sharper mirror)
        if(_floorPic.Tex != null && _floorW == w && _floorH == h)
            return true;
        ReleasePic(ref _floorPic);
        if(!CreatePic(w, h, DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_FLOAT, out _floorPic))
            return false; // out of video memory: tried again next time
        _floorW = w;
        _floorH = h;
        return true;
    }

    private ID3D11PixelShader* FloorShader(string entry)
    {
        var code = Compile(entry, "ps_5_0");
        if(code == null)
            return null;
        ID3D11PixelShader* ps;
        bool made = _device->CreatePixelShader(code->GetBufferPointer(), code->GetBufferSize(), null, &ps).SUCCEEDED;
        code->Release();
        return made ? ps : null;
    }

    /// <summary>Lays the reflection over the backdrop. Everything the main pass uses is still bound.</summary>
    private void DrawFloor(FloorParams values, ID3D11RenderTargetView* rtv, D3D11_VIEWPORT screen)
    {
        D3D11_MAPPED_SUBRESOURCE mapped;
        if(_context->Map((ID3D11Resource*)_floorCb, 0, D3D11_MAP.D3D11_MAP_WRITE_DISCARD, 0, &mapped).FAILED)
            return;
        *(FloorParams*)mapped.pData = values;
        _context->Unmap((ID3D11Resource*)_floorCb, 0);
        var cb = _floorCb;
        _context->PSSetConstantBuffers(1, 1, &cb);

        var half = new D3D11_VIEWPORT(0, 0, _floorW, _floorH);
        _context->RSSetViewports(1, &half);
        _context->OMSetBlendState(null, null, 0xffffffff);
        var target = _floorPic.Rtv;
        _context->OMSetRenderTargets(1, &target, null);
        _context->PSSetShader(_psFloorTrace, null, 0);
        _context->Draw(3, 0);

        _context->OMSetRenderTargets(1, &rtv, null);
        _context->RSSetViewports(1, &screen);
        _context->OMSetBlendState(_blend, null, 0xffffffff);
        var srv = _floorPic.Srv;
        _context->PSSetShaderResources(14, 1, &srv);
        _context->PSSetShader(_psFloorOver, null, 0);
        _context->Draw(3, 0);

        ID3D11ShaderResourceView* none = null;
        _context->PSSetShaderResources(14, 1, &none);
        ID3D11Buffer* noCb = null;
        _context->PSSetConstantBuffers(1, 1, &noCb);
    }

    private void ReleaseFloor()
    {
        if(_psFloorTrace != null) _psFloorTrace->Release();
        if(_psFloorOver != null) _psFloorOver->Release();
        if(_floorCb != null) _floorCb->Release();
        _psFloorTrace = _psFloorOver = null;
        _floorCb = null;
        ReleasePic(ref _floorPic);
    }
}

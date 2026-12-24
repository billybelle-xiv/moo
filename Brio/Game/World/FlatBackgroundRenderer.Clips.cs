using Brio.Game.World.Clips;
using Dalamud.Bindings.ImGui;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using TerraFX.Interop.DirectX;

namespace Brio.Game.World;

// Taking the pictures for clips, with the same steps as normal screenshots.
public unsafe partial class FlatBackgroundRenderer
{
    private static bool s_clip;
    private static int s_clipAverage = 1;

    /// <summary>Pictures on their way back from the graphics card (a few at a time, so nothing has to wait).</summary>
    private sealed class ClipOutput
    {
        public required ClipRecorder.Track Track;
        public CapPic Pic;                        // the particles are drawn here
        public ID3D11Texture2D* Source;
        public readonly nint[] Staging = new nint[3];
        public readonly Queue<(int Slot, int Times)> Coming = new();
        public int Next;
        public int W, H;
        public bool Wide;                         // 16 bits per color
    }

    private readonly List<ClipOutput> _clipOutputs = [];
    private bool _clipReady;
    private uint _clipSrcW, _clipSrcH;
    private int _clipWait, _clipHeld, _clipSummed, _clipTaken;
    private readonly Stopwatch _clipTimer = new();

    /// <summary>Hides the HUD, holds everyone still (unless it's live) and starts taking pictures.</summary>
    public static bool BeginClip()
    {
        var recorder = ClipRecorder.Instance;
        if(Instance is not { } r || recorder is null || r._initFailed || (r._device == null && !r.Initialize()))
            return false;
        r.ReleaseClip();
        r._clipWait = r._clipHeld = r._clipSummed = r._clipTaken = 0;
        r._capScale = 1;
        s_normalShot = true;
        s_clipAverage = recorder.Live ? 1 : recorder.Average;
        s_clip = true;
        s_lastStep.Restart();
        s_wholeCapture.Restart();
        s_baseDisplayH = ImGui.GetIO().DisplaySize.Y;
        CaptureProgress = 0f;
        CaptureStage = "Getting ready";
        if(!recorder.Live)
            FreezeForCapture();
        global::Brio.Game.Core.PosingQualityService.Instance?.FullQualityForScreenshot(true);
        global::Brio.Game.GPose.GameWindowHider.CaptureHideAll = true;
        return true;
    }

    /// <summary>Puts everything back the way it was.</summary>
    public static void EndClip()
    {
        if(!s_clip)
            return;
        s_clip = false;
        s_lastStep.Reset();
        global::Brio.Game.GPose.GameWindowHider.CaptureHideAll = false;
        UnfreezeAfterCapture();
        global::Brio.Game.Core.PosingQualityService.Instance?.FullQualityForScreenshot(false);
        Instance?.ReleaseClip();
    }

    private void StepClip(D3D11_TEXTURE2D_DESC screen)
    {
        var recorder = ClipRecorder.Instance;
        if(recorder is not { Recording: true })
        {
            EndClip();
            return;
        }
        if(!_clipReady)
        {
            if(_psAccum == null || _psOpaque == null || _blendAdd == null || !MakeClipPictures(recorder, screen))
            {
                recorder.Stop("there isn't enough video memory. Try a smaller size.");
                return;
            }
            _clipReady = true;
        }
        if(screen.Width != _clipSrcW || screen.Height != _clipSrcH)
        {
            recorder.Stop("the game changed size.");
            return;
        }

        // First a quick look along the whole camera move, then a moment for the HUD to go and everything to settle.
        const int tries = 24;
        int first = recorder.Rehearse ? tries : 0;
        if(_clipWait < first)
        {
            ClipClock.Time = ClipClock.Length * (_clipWait / 3) / (tries / 3f);
            _clipWait++;
            return;
        }
        if(_clipWait == first)
        {
            ClipClock.Rehearsing = false;
            ClipClock.Time = 0f;
            _clipTimer.Restart();
        }
        if(_clipWait < first + 20 || (_clipWait == first + 20 && _clipTimer.Elapsed.TotalSeconds < 0.7))
        {
            _clipWait = Math.Min(_clipWait + 1, first + 20);
            return;
        }
        if(_clipWait == first + 20)
        {
            _clipWait++;
            _clipTimer.Restart();
        }

        if(recorder.Live)
        {
            double now = _clipTimer.Elapsed.TotalSeconds;
            int due = Math.Min(recorder.Total, (int)(now * recorder.Fps) + 1);
            // Too slow for this many pictures a second: the last one simply stays a little longer.
            if(due > _clipTaken && recorder.HasRoom)
            {
                if(!recorder.OnlyParticles)
                    AddToClipPicture();
                TakeClipPicture(recorder, due - _clipTaken);
                _clipTaken = due;
            }
            ClipClock.Time = (float)Math.Min(now, ClipClock.Length * 0.9999);
        }
        else
        {
            // Hold every moment until the game has really drawn it.
            if(_clipHeld < recorder.Settle)
            {
                _clipHeld++;
                return;
            }
            if(!recorder.HasRoom)
                return;
            if(!recorder.OnlyParticles)
            {
                AddToClipPicture();
                if(_clipSummed < recorder.Average)
                    return;
            }
            TakeClipPicture(recorder, 1);
            _clipTaken++;
            _clipHeld = 0;
            ClipClock.Time = _clipTaken < recorder.Total ? _clipTaken / (float)recorder.Fps : 0f;
        }

        CaptureProgress = _clipTaken / (float)recorder.Total;
        CaptureStage = recorder.Live ? "Recording" : $"Picture {Math.Min(_clipTaken + 1, recorder.Total)} of {recorder.Total}";
        if(_clipTaken < recorder.Total)
            return;
        foreach(var output in _clipOutputs)
            while(output.Coming.Count > 0)
                FetchClipPicture(recorder, output);
        EndClip();
        recorder.Done();
    }

    private void AddToClipPicture()
    {
        if(_clipSummed == 0)
        {
            float* zero = stackalloc float[4] { 0, 0, 0, 0 };
            _context->ClearRenderTargetView(_capAvg.Rtv, zero);
        }
        DrawCapturePass(_psAccum, _capAvg.Rtv, null, null, 0, 1, matte: false, sceneInput: true);
        _clipSummed++;
    }

    private void TakeClipPicture(ClipRecorder recorder, int times)
    {
        foreach(var output in _clipOutputs)
        {
            if(output.Track.Part == ClipRecorder.Part.Whole)
            {
                // With BillyDrop on they aren't in the game's own picture yet.
                ParticleRenderer.Instance?.ApplyToScreenshot(_capAvg.Rtv);
                DrawCapturePass(_psOpaque, _capOutRtv, null, null, 0, 1, matte: true, avgInput: true);
            }
            else
            {
                float* zero = stackalloc float[4] { 0, 0, 0, 0 };
                _context->ClearRenderTargetView(output.Pic.Rtv, zero);
                ParticleRenderer.Instance?.DrawForClip(output.Pic.Rtv, output.Track.Part);
            }
            if(output.Coming.Count == output.Staging.Length)
                FetchClipPicture(recorder, output);
            _context->CopyResource((ID3D11Resource*)output.Staging[output.Next], (ID3D11Resource*)output.Source);
            output.Coming.Enqueue((output.Next, times));
            output.Next = (output.Next + 1) % output.Staging.Length;
        }
        _clipSummed = 0;
    }

    private void FetchClipPicture(ClipRecorder recorder, ClipOutput output)
    {
        var (slot, times) = output.Coming.Dequeue();
        var staging = (ID3D11Resource*)output.Staging[slot];
        D3D11_MAPPED_SUBRESOURCE m;
        if(_context->Map(staging, 0, D3D11_MAP.D3D11_MAP_READ, 0, &m).FAILED)
            throw new InvalidOperationException("couldn't read a picture back");
        int row = output.W * 4;
        if(output.Wide)
        {
            var raw = new ushort[row * output.H];
            for(int y = 0; y < output.H; y++)
                new Span<ushort>((byte*)m.pData + (y * m.RowPitch), row).CopyTo(raw.AsSpan(y * row));
            _context->Unmap(staging, 0);
            recorder.Add(output.Track, null, raw, output.W, output.H, times);
        }
        else
        {
            var rgba = new byte[row * output.H];
            for(int y = 0; y < output.H; y++)
                new Span<byte>((byte*)m.pData + (y * m.RowPitch), row).CopyTo(rgba.AsSpan(y * row));
            _context->Unmap(staging, 0);
            recorder.Add(output.Track, rgba, null, output.W, output.H, times);
        }
    }

    private bool MakeClipPictures(ClipRecorder recorder, in D3D11_TEXTURE2D_DESC screen)
    {
        ReleaseClip();
        _clipSrcW = screen.Width;
        _clipSrcH = screen.Height;
        int w = (int)screen.Width, h = (int)screen.Height;
        if(recorder.OnlyParticles)
            (w, h) = recorder.ParticleSize(w, h);
        else
        {
            recorder.PrepareWhole(w, h);
            _capScale = 1;
            _capW = screen.Width;
            _capH = screen.Height;
            if(!CreatePic(_capW, _capH, DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT, out _capAvg))
                return false;
        }

        foreach(var track in recorder.Tracks)
        {
            bool whole = track.Part == ClipRecorder.Part.Whole;
            var output = new ClipOutput { Track = track, W = w, H = h, Wide = !whole };
            _clipOutputs.Add(output); // first, so it's tidied up when something below fails
            var format = whole ? DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM : DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT;
            if(!CreatePic((uint)w, (uint)h, format, out output.Pic))
                return false;
            output.Source = output.Pic.Tex;
            if(whole)
            {
                output.Pic.Rtv->AddRef();
                _capOutRtv = output.Pic.Rtv;
            }
            var desc = new D3D11_TEXTURE2D_DESC
            {
                Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1, Format = format,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
                Usage = D3D11_USAGE.D3D11_USAGE_STAGING,
                CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ,
            };
            for(int i = 0; i < output.Staging.Length; i++)
            {
                ID3D11Texture2D* staging;
                if(_device->CreateTexture2D(&desc, null, &staging).FAILED)
                    return false;
                output.Staging[i] = (nint)staging;
            }
        }
        return true;
    }

    private void ReleaseClip()
    {
        foreach(var output in _clipOutputs)
        {
            ReleasePic(ref output.Pic);
            foreach(var staging in output.Staging)
                if(staging != 0)
                    ((ID3D11Texture2D*)staging)->Release();
        }
        _clipOutputs.Clear();
        _clipReady = false;
        ReleaseCaptureTextures();
    }
}

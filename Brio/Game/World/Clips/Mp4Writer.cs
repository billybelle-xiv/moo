using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace Brio.Game.World.Clips;

/// <summary>
/// Writes an MP4 (H.264) with Windows' own video encoder, so nothing extra has to be installed.
/// Everything here has to be called from the same background thread.
/// </summary>
public sealed unsafe class Mp4Writer : IClipWriter
{
    private readonly string _path;
    private readonly int _fps;
    private readonly float _quality;
    private IMFSinkWriter* _writer;
    private uint _stream;
    private int _w, _h;
    private long _count;
    private bool _started;

    /// <param name="quality">Bits per pixel per frame: 0.1 is fine for sharing, 0.25 is close to flawless.</param>
    public Mp4Writer(string path, int fps, float quality)
    {
        _path = path;
        _fps = fps;
        _quality = quality;
        Check(MFStartup(0x00020070, 0), "start Windows' video encoder"); // MF_VERSION, everything
        _started = true;
    }

    public void Add(byte[] rgba, int width, int height)
    {
        if(_writer == null)
            Open(width & ~1, height & ~1);
        else if((width & ~1) != _w || (height & ~1) != _h)
            throw new InvalidOperationException("the pictures aren't all the same size");

        uint size = (uint)(_w * _h * 3 / 2);
        IMFMediaBuffer* buffer = null;
        IMFSample* sample = null;
        try
        {
            Check(MFCreateMemoryBuffer(size, &buffer), "make room for a picture");
            byte* p;
            Check(buffer->Lock(&p, null, null), "make room for a picture");
            ToNv12(rgba, width, _w, _h, new Span<byte>(p, (int)size), p);
            buffer->Unlock();
            Check(buffer->SetCurrentLength(size), "fill in a picture");
            Check(MFCreateSample(&sample), "make a picture");
            Check(sample->AddBuffer(buffer), "make a picture");
            long from = _count * 10_000_000L / _fps, to = (_count + 1) * 10_000_000L / _fps;
            Check(sample->SetSampleTime(from), "time a picture");
            Check(sample->SetSampleDuration(to - from), "time a picture");
            Check(_writer->WriteSample(_stream, sample), "add a picture");
            _count++;
        }
        finally
        {
            if(sample != null) sample->Release();
            if(buffer != null) buffer->Release();
        }
    }

    private void Open(int width, int height)
    {
        _w = width;
        _h = height;
        IMFAttributes* options = null;
        IMFMediaType* output = null, input = null;
        try
        {
            Check(MFCreateAttributes(&options, 1), "set up the encoder");
            var noWaiting = MF.MF_SINK_WRITER_DISABLE_THROTTLING;
            Check(options->SetUINT32(&noWaiting, 1), "set up the encoder");

            IMFSinkWriter* writer;
            fixed(char* path = _path)
                Check(MFCreateSinkWriterFromURL(path, null, options, &writer), "create the video file");
            _writer = writer;

            Check(MFCreateMediaType(&output), "set up the encoder");
            var h264 = MFVideoFormat.MFVideoFormat_H264;
            Describe(output, &h264);
            uint bitrate = (uint)Math.Clamp((double)width * height * _fps * _quality, 2_000_000, 90_000_000);
            var key = MF.MF_MT_AVG_BITRATE;
            Check(output->SetUINT32(&key, bitrate), "set the quality");
            key = MF.MF_MT_MPEG2_PROFILE;
            Check(output->SetUINT32(&key, 100), "set the quality"); // High
            uint stream;
            Check(_writer->AddStream(output, &stream), "use Windows' H.264 encoder at this size");
            _stream = stream;

            Check(MFCreateMediaType(&input), "set up the encoder");
            var nv12 = MFVideoFormat.MFVideoFormat_NV12;
            Describe(input, &nv12);
            Check(_writer->SetInputMediaType(_stream, input, null), "use Windows' H.264 encoder at this size");
            Check(_writer->BeginWriting(), "start the video");
        }
        finally
        {
            if(options != null) options->Release();
            if(output != null) output->Release();
            if(input != null) input->Release();
        }
    }

    private void Describe(IMFMediaType* type, Guid* format)
    {
        void Number(Guid key, uint value) => Check(type->SetUINT32(&key, value), "describe the video");
        void Pair(Guid key, uint a, uint b) => Check(type->SetUINT64(&key, ((ulong)a << 32) | b), "describe the video");

        var major = MF.MF_MT_MAJOR_TYPE;
        var video = new Guid("73646976-0000-0010-8000-00AA00389B71"); // video
        Check(type->SetGUID(&major, &video), "describe the video");
        var sub = MF.MF_MT_SUBTYPE;
        Check(type->SetGUID(&sub, format), "describe the video");
        Number(MF.MF_MT_INTERLACE_MODE, 2); // progressive
        Pair(MF.MF_MT_FRAME_SIZE, (uint)_w, (uint)_h);
        Pair(MF.MF_MT_FRAME_RATE, (uint)_fps, 1);
        Pair(MF.MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
        // Normal HD colors, so every player shows them the same.
        Number(MF.MF_MT_VIDEO_PRIMARIES, 2);
        Number(MF.MF_MT_TRANSFER_FUNCTION, 5);
        Number(MF.MF_MT_YUV_MATRIX, 1);
        Number(MF.MF_MT_VIDEO_NOMINAL_RANGE, 2);
    }

    /// <summary>RGBA to the layout video encoders want: brightness for every pixel, color for every 2x2.</summary>
    internal static void ToNv12(byte[] rgba, int sourceWidth, int w, int h, Span<byte> check, byte* target)
    {
        if(check.Length < w * h * 3 / 2 || rgba.Length < sourceWidth * h * 4)
            throw new ArgumentException("the picture doesn't fit");
        var t = (nint)target;
        Parallel.For(0, h / 2, row =>
        {
            byte* luma = (byte*)t + (row * 2 * w), chroma = (byte*)t + (w * h) + (row * w);
            for(int x = 0; x < w; x += 2)
            {
                int r = 0, g = 0, b = 0;
                for(int dy = 0; dy < 2; dy++)
                    for(int dx = 0; dx < 2; dx++)
                    {
                        int i = ((((row * 2) + dy) * sourceWidth) + x + dx) * 4;
                        int cr = rgba[i], cg = rgba[i + 1], cb = rgba[i + 2];
                        luma[(dy * w) + x + dx] = (byte)(16 + (((11966 * cr) + (40254 * cg) + (4064 * cb) + 32768) >> 16));
                        r += cr; g += cg; b += cb;
                    }
                chroma[x] = (byte)(128 + (((-6596 * r) - (22189 * g) + (28784 * b) + 131072) >> 18));
                chroma[x + 1] = (byte)(128 + (((28784 * r) - (26145 * g) - (2639 * b) + 131072) >> 18));
            }
        });
    }

    public string Finish()
    {
        if(_writer == null)
            throw new InvalidOperationException("there's nothing in it");
        Check(_writer->Finalize(), "finish the video");
        return _path;
    }

    private static void Check(HRESULT result, string what)
    {
        if(result.FAILED)
            throw new InvalidOperationException($"couldn't {what} (0x{(uint)(int)result:X8})");
    }

    public void Dispose()
    {
        if(_writer != null)
            _writer->Release();
        _writer = null;
        if(_started)
            MFShutdown();
        _started = false;
    }
}

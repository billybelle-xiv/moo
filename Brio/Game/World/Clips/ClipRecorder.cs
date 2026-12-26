using Brio.Config;
using Brio.Game.Camera;
using Brio.Game.GPose;
using Dalamud.Plugin.Services;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Threading;

namespace Brio.Game.World.Clips;

/// <summary>
/// Records short clips: a video or a GIF of the whole picture, or just the moving particles on nothing.
/// Normally your characters hold still and the clip is made picture by picture (however slow the game runs, it
/// comes out smooth). Live recording takes it as it happens, for dances and emotes.
/// FlatBackgroundRenderer hands over the pictures; a thread of its own finishes and writes them.
/// </summary>
public sealed class ClipRecorder : IDisposable
{
    public static ClipRecorder? Instance { get; private set; }

    public enum Part { Whole, Everything, Front, Behind }

    /// <summary>One file being written.</summary>
    public sealed class Track(Part part, IClipWriter writer, string path)
    {
        public Part Part => part;
        public IClipWriter Writer => writer;
        public string Path => path; // the file or folder, to tidy up when it's stopped
    }

    private sealed record Picture(Track Track, byte[]? Rgba, ushort[]? Raw, int W, int H, int Times);

    private readonly IFramework _framework;
    private readonly GPoseService _gPose;
    private readonly ConfigurationService _config;
    private readonly Stopwatch _previewClock = new();

    private BlockingCollection<Picture>? _queue;
    private Thread? _thread;
    private long _waiting;          // bytes on their way to the file
    private volatile string? _error;
    private volatile bool _cancelled;
    private CameraFilter.Values? _filter;
    private (bool On, Vector2 Min, Vector2 Max, float Turn) _frame;
    private int _shortSide;
    private bool _onBlack;

    public ClipRecorder(IFramework framework, GPoseService gPose, ConfigurationService config)
    {
        Instance = this;
        _framework = framework;
        _gPose = gPose;
        _config = config;
        _framework.Update += OnUpdate;
        _gPose.OnGPoseStateChange += OnGPose;
    }

    public ClipSettings S => _config.Configuration.Interface.Clips;

    public bool Recording { get; private set; }
    /// <summary>The pictures are all taken, the file is being finished.</summary>
    public bool Finishing { get; private set; }
    public bool Busy => Recording || Finishing;

    public List<Track> Tracks { get; } = [];
    public bool Live { get; private set; }
    public int Fps { get; private set; }
    public int Total { get; private set; }
    public int Settle { get; private set; }
    public int Average { get; private set; }
    public bool OnlyParticles { get; private set; }
    public bool Rehearse { get; private set; }

    // ---------- Preview ----------

    public bool Previewing => ClipClock.Active && !ClipClock.Recording;
    public bool PreviewPaused { get; private set; }

    public void TogglePreview()
    {
        if(Busy)
            return;
        if(Previewing && !PreviewPaused)
        {
            StopPreview();
            return;
        }
        if(!Previewing)
            ClipClock.Begin(S.Length, WillLoop);
        PreviewPaused = false;
        _previewClock.Restart();
    }

    public void StopPreview()
    {
        if(Previewing)
            ClipClock.End();
        PreviewPaused = false;
    }

    /// <summary>Holds the preview at a moment (0..1).</summary>
    public void ShowMoment(float part)
    {
        if(Busy)
            return;
        if(!Previewing)
            ClipClock.Begin(S.Length, WillLoop);
        PreviewPaused = true;
        ClipClock.Time = Math.Clamp(part, 0f, 0.9999f) * ClipClock.Length;
    }

    public bool WillLoop => S.Loop;

    /// <summary>How many pictures, and roughly how long it takes at a frame rate.</summary>
    public (int Pictures, float Seconds) Estimate(float gameFps)
    {
        int fps = FpsFor(S);
        int total = Math.Max(1, (int)MathF.Round(S.Length * fps));
        if(S.Live)
            return (total, S.Length);
        var (settle, average) = Steps(S);
        return (total, total * (settle + average) / MathF.Max(5f, gameFps));
    }

    private static int FpsFor(ClipSettings s) => s is { OnlyParticles: false, Format: 1 } ? Math.Min(s.Fps, 25) : s.Fps;
    private static (int Settle, int Average) Steps(ClipSettings s) => s.OnlyParticles ? (3, 1) : Math.Clamp(s.Clean, 0, 2) switch { 0 => (2, 1), 1 => (3, 3), _ => (6, 8) };

    // ---------- Recording ----------

    public void Toggle()
    {
        if(Recording)
            Stop("you stopped it.");
        else if(!Finishing)
            Start();
    }

    public void Start()
    {
        if(Busy || FlatBackgroundRenderer.IsCapturing)
            return;
        if(FlatBackgroundRenderer.IsSaving)
        {
            // It still has to give everyone their movement back.
            Brio.PopToast("Your screenshot is still being saved. Try again in a moment.", "BillyBrio");
            return;
        }
        if(!_gPose.IsGPosing)
        {
            Brio.PopToast("Clips can only be recorded in GPose.", "BillyBrio");
            return;
        }
        var s = S;
        if(s.OnlyParticles && ParticleRenderer.Instance is not { Settings.Enabled: true })
        {
            Brio.PopToast("Turn on PixieDot first: this clip is made of nothing else.", "BillyBrio");
            return;
        }
        StopPreview();
        try
        {
            Fps = FpsFor(s);
            Total = Math.Max(2, (int)MathF.Round(s.Length * Fps));
            Live = s.Live;
            OnlyParticles = s.OnlyParticles;
            (Settle, Average) = Steps(s);
            Rehearse = DollyService.Instance?.HasMove == true;
            // A GIF bigger than this gets enormous.
            _shortSide = s is { OnlyParticles: false, Format: 1 } ? Math.Min(s.ShortSide <= 0 ? 720 : s.ShortSide, 720) : s.ShortSide;
            _onBlack = s is { OnlyParticles: true, ParticleFormat: 2 };
            _error = null;
            _cancelled = false;
            _waiting = 0;

            OpenFiles(s);
            _queue = [];
            var queue = _queue;
            _thread = new Thread(() => WriteAll(queue)) { IsBackground = true, Name = "BillyBrio clip", Priority = ThreadPriority.BelowNormal };
            Recording = true;
            ClipClock.Begin(Total / (float)Fps, s.Loop);
            ClipClock.Recording = true;
            ClipClock.Rehearsing = Rehearse;
            if(!FlatBackgroundRenderer.BeginClip())
                throw new InvalidOperationException("the drawing part of BillyBrio isn't ready");
            _thread.Start();
        }
        catch(Exception ex)
        {
            Brio.Log.Error(ex, "[Clip] Couldn't start.");
            FlatBackgroundRenderer.EndClip();
            CloseFiles(delete: true);
            _queue = null;
            Recording = false;
            ClipClock.End();
            Brio.PopToast($"Couldn't record the clip: {ex.Message}.", "BillyBrio");
        }
    }

    private void OpenFiles(ClipSettings s)
    {
        Tracks.Clear();
        var folder = Path.Combine(FlatBackgroundRenderer.TransparentPngFolder, "Clips");
        Directory.CreateDirectory(folder);
        var stamp = $"{DateTime.Now:yyyy-MM-dd_HH-mm-ss}";
        if(!s.OnlyParticles)
        {
            var file = Path.Combine(folder, $"BillyBrio_{FlatBackgroundRenderer.NameForFiles()}Clip_{stamp}.{(s.Format == 1 ? "gif" : "mp4")}");
            Tracks.Add(new Track(Part.Whole, s.Format == 1 ? new GifWriter(file, Fps) : new Mp4Writer(file, Fps, s.Clean == 0 ? 0.12f : 0.22f), file));
            return;
        }
        var p = ParticleRenderer.Instance!.Settings;
        List<(Part Part, string Name)> parts = [];
        if(s.SplitLayers && p.ShowFront && p.ShowBehind)
            parts.AddRange([(Part.Front, "particles_front"), (Part.Behind, "particles_behind")]);
        else
            parts.Add((Part.Everything, "particles"));
        foreach(var (part, name) in parts)
        {
            var path = Path.Combine(folder, $"BillyBrio_{FlatBackgroundRenderer.NameForFiles()}{stamp}_{name}{s.ParticleFormat switch { 0 => ".mov", 2 => ".mp4", _ => "" }}");
            IClipWriter writer = s.ParticleFormat switch
            {
                0 => new MovWriter(path, Fps),
                2 => new Mp4Writer(path, Fps, 0.22f),
                _ => new PngFolderWriter(path, name),
            };
            Tracks.Add(new Track(part, writer, path));
        }
    }

    /// <summary>Called once the first picture's size is known: how big the particles are drawn.</summary>
    public (int W, int H) ParticleSize(int screenW, int screenH)
    {
        _frame.On = AethergramFrame.TryGetCrop(true, out _frame.Min, out _frame.Max, out _frame.Turn);
        bool sideways = _frame.On && MathF.Abs(MathF.Sin(_frame.Turn)) > 0.5f;
        float w = _frame.On ? (sideways ? screenH : screenW) * (_frame.Max.X - _frame.Min.X) : screenW;
        float h = _frame.On ? (sideways ? screenW : screenH) * (_frame.Max.Y - _frame.Min.Y) : screenH;
        double k = _shortSide > 0 ? _shortSide / Math.Max(16.0, Math.Min(w, h)) : 1.0;
        k = Math.Min(k, 3840.0 / Math.Max(screenW, screenH));
        return (Math.Max(64, (int)Math.Round(screenW * k)), Math.Max(64, (int)Math.Round(screenH * k)));
    }

    /// <summary>The camera filter is drawn after the picture is taken, so it's put on here.</summary>
    public void PrepareWhole(int w, int h)
    {
        _frame.On = AethergramFrame.TryGetCrop(true, out _frame.Min, out _frame.Max, out _frame.Turn);
        _filter = CameraFilter.IsActive ? CameraFilter.Snapshot(w, h) : null;
    }

    /// <summary>False: the file can't keep up, so wait (or skip, when live).</summary>
    public bool HasRoom => Interlocked.Read(ref _waiting) < 700L * 1024 * 1024;

    public string? Error => _error;

    public void Add(Track track, byte[]? rgba, ushort[]? raw, int w, int h, int times)
    {
        if(_queue is not { IsAddingCompleted: false } queue)
            return;
        Interlocked.Add(ref _waiting, (rgba?.Length ?? 0) + ((raw?.Length ?? 0) * 2L));
        queue.Add(new Picture(track, rgba, raw, w, h, times));
    }

    /// <summary>Every picture is in: finish the file.</summary>
    public void Done()
    {
        if(!Recording)
            return;
        Recording = false;
        Finishing = true;
        ClipClock.End();
        _queue?.CompleteAdding();
    }

    /// <summary>Stops half-way and throws the unfinished file away.</summary>
    public void Stop(string reason)
    {
        if(!Recording)
            return;
        Brio.Log.Info($"[Clip] Stopped: {reason}");
        _cancelled = true;
        Recording = false;
        Finishing = true;
        ClipClock.End();
        FlatBackgroundRenderer.EndClip();
        _queue?.CompleteAdding();
        Brio.PopToast($"The clip was stopped: {reason}", "BillyBrio");
    }

    private void WriteAll(BlockingCollection<Picture> queue)
    {
        string? show = null;
        try
        {
            foreach(var picture in queue.GetConsumingEnumerable())
            {
                try
                {
                    if(!_cancelled && _error is null)
                        Write(picture);
                }
                catch(Exception ex)
                {
                    Brio.Log.Error(ex, "[Clip] Couldn't write a picture.");
                    _error = ex.Message;
                }
                finally
                {
                    Interlocked.Add(ref _waiting, -((picture.Rgba?.Length ?? 0) + ((picture.Raw?.Length ?? 0) * 2L)));
                }
            }
            if(!_cancelled && _error is null)
                foreach(var track in Tracks)
                {
                    var made = track.Writer.Finish();
                    show ??= made;
                }
        }
        catch(Exception ex)
        {
            Brio.Log.Error(ex, "[Clip] Couldn't finish the file.");
            _error ??= ex.Message;
        }
        bool ok = !_cancelled && _error is null;
        CloseFiles(delete: !ok);
        var error = _error;
        _framework.RunOnFrameworkThread(() =>
        {
            if(Recording) // it broke while still taking pictures
            {
                FlatBackgroundRenderer.EndClip();
                Recording = false;
                ClipClock.End();
            }
            Finishing = false;
            _queue = null;
            if(ok && show is not null)
                FlatBackgroundRenderer.SavedPopup($"Clip saved: {Path.GetFileName(show)}", show);
            else if(!_cancelled)
                Brio.PopToast($"Couldn't save the clip: {error}.", "BillyBrio", Dalamud.Interface.ImGuiNotification.NotificationType.Warning);
        });
    }

    private void CloseFiles(bool delete)
    {
        foreach(var track in Tracks)
        {
            try
            {
                track.Writer.Dispose();
                if(!delete)
                    continue;
                if(File.Exists(track.Path))
                    File.Delete(track.Path);
                else if(track.Writer is PngFolderWriter && Directory.Exists(track.Path))
                    Directory.Delete(track.Path, true); // made for this clip alone
            }
            catch(Exception ex)
            {
                Brio.Log.Warning(ex, "[Clip] Couldn't tidy up an unfinished file.");
            }
        }
    }

    // On the clip's own thread: filter, turn, crop, size, file.
    private void Write(Picture picture)
    {
        int w = picture.W, h = picture.H;
        byte[] pixels;
        if(picture.Raw is not null)
            pixels = _onBlack ? OnBlack(picture.Raw) : ParticleRenderer.ToPicture(new ParticleRenderer.Layer("", picture.Raw)) ?? new byte[w * h * 4];
        else
        {
            pixels = picture.Rgba!;
            if(_filter is { } filter)
                CameraFilter.GradeImage(pixels, w, h, filter);
        }
        if(_frame.On)
        {
            if(_frame.Turn != 0)
            {
                pixels = FlatBackgroundRenderer.TurnUpright(pixels, w, h, _frame.Turn, out int tw, out int th);
                (w, h) = (tw, th);
            }
            if(FlatBackgroundRenderer.CropToFrame(pixels, w, h, _frame.Min, _frame.Max, out var cut, out int cw, out int ch))
                (pixels, w, h) = (cut, cw, ch);
        }
        var (nw, nh) = PictureTools.Fit(w, h, _shortSide);
        if(nw <= w && nh <= h)
        {
            pixels = PictureTools.Shrink(pixels, w, h, nw, nh);
            (w, h) = (nw, nh);
        }
        for(int i = 0; i < picture.Times; i++)
            picture.Track.Writer.Add(pixels, w, h);
    }

    private static byte[] OnBlack(ushort[] raw)
    {
        var result = new byte[raw.Length];
        System.Threading.Tasks.Parallel.For(0, (raw.Length + 65535) / 65536, block =>
        {
            for(int i = block * 65536; i < Math.Min(raw.Length, (block + 1) * 65536); i++)
                result[i] = (i & 3) == 3 ? (byte)255 : (byte)((Math.Clamp((float)BitConverter.UInt16BitsToHalf(raw[i]), 0f, 1f) * 255f) + 0.5f);
        });
        return result;
    }

    // ---------- Every frame ----------

    private void OnUpdate(IFramework framework)
    {
        if(Recording && _error is { } error)
        {
            FlatBackgroundRenderer.EndClip();
            Done(); // the thread tells what went wrong
            Brio.Log.Warning($"[Clip] Stopped early: {error}");
        }
        if(!Previewing || PreviewPaused)
            return;
        float passed = (float)_previewClock.Elapsed.TotalSeconds;
        _previewClock.Restart();
        if(FlatBackgroundRenderer.IsCapturing)
            return; // a screenshot during the preview: hold this moment, or it comes out smeared
        float time = ClipClock.Time + Math.Min(passed, 0.25f);
        ClipClock.Time = time >= ClipClock.Length ? time % ClipClock.Length : time;
    }

    private void OnGPose(bool inGPose)
    {
        if(inGPose)
        {
            // Your last look is remembered, but it waits until you switch it on.
            var particles = _config.Configuration.Interface.Particles;
            if(particles.Enabled)
            {
                particles.Enabled = false;
                _config.ApplyChange();
            }
            return;
        }
        StopPreview();
        if(Recording)
            Stop("you left GPose.");
    }

    public void Dispose()
    {
        _framework.Update -= OnUpdate;
        _gPose.OnGPoseStateChange -= OnGPose;
        if(Recording)
        {
            _cancelled = true;
            FlatBackgroundRenderer.EndClip();
            Recording = false;
            _queue?.CompleteAdding();
        }
        ClipClock.End();
        if(_thread is { IsAlive: true })
            _thread.Join(3000); // let a finished clip land
        if(Instance == this)
            Instance = null;
    }
}

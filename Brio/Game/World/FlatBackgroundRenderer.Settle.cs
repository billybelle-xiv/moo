using System;
using System.IO;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace Brio.Game.World;

/// <summary>
/// BillyBrio: is ReShade really done? When the game changes size for a shot, ReShade loads all its effects again. Until they're there
/// the picture stands perfectly still, only without them, and that used to count as settled. So a small picture from before the shot is
/// kept to compare with, and ReShade's own log tells whether it's still busy.
/// </summary>
public unsafe partial class FlatBackgroundRenderer
{
    private const float SameLook = 0.012f;                  // half of the picture is at most this far off: it looks like before
    private const double NeverTheSameSeconds = 10, NothingToCompareSeconds = 3, LogQuietSeconds = 3;

    private static int s_startW, s_startH;
    private static bool s_sizeChanges, s_canCompare;
    private static long s_shotEndedAt;

    private ID3D11Texture2D* _beforeStaging;
    private float[]? _before;
    private bool _beforeAsked;
    private float[]? _fpAnchor; // where it stood when it stopped moving: a slow fade isn't standing still
    private readonly float[] _offs = new float[FpW * FpH];

    /// <summary>The very first step of a shot, before the game changes size.</summary>
    private void RememberLook(in D3D11_TEXTURE2D_DESC screen)
    {
        _before = null;
        _beforeAsked = false;
        // (Right after another shot ReShade may still be loading for the normal size: that's no picture to go by.)
        if(!s_canCompare || (s_sizeChanges && s_shotEndedAt != 0 && Environment.TickCount64 - s_shotEndedAt < 15000) || (s_sizeChanges && (screen.Width != s_startW || screen.Height != s_startH)) || _psFingerprint == null || !EnsureFingerprint())
            return;
        if(_beforeStaging == null)
        {
            D3D11_TEXTURE2D_DESC like;
            _fpStaging1->GetDesc(&like);
            ID3D11Texture2D* made;
            if(_device->CreateTexture2D(&like, null, &made).FAILED)
                return;
            _beforeStaging = made;
        }
        DrawFingerprint();
        _context->CopyResource((ID3D11Resource*)_beforeStaging, (ID3D11Resource*)_fpPic.Tex);
        _beforeAsked = true;
    }

    private void ReadLook()
    {
        D3D11_MAPPED_SUBRESOURCE m;
        if(!_beforeAsked || _context->Map((ID3D11Resource*)_beforeStaging, 0, D3D11_MAP.D3D11_MAP_READ, 0x100000 /* don't wait */, &m).FAILED)
            return;
        _beforeAsked = false;
        _before = new float[FpW * FpH * 3];
        CopyFingerprint(m, _before);
        _context->Unmap((ID3D11Resource*)_beforeStaging, 0);
    }

    private static void CopyFingerprint(in D3D11_MAPPED_SUBRESOURCE m, float[] to)
    {
        for(int y = 0; y < FpH; y++)
        {
            var row = (Half*)((byte*)m.pData + (y * m.RowPitch));
            for(int x = 0; x < FpW; x++)
            {
                to[((y * FpW) + x) * 3] = (float)row[x * 4];
                to[(((y * FpW) + x) * 3) + 1] = (float)row[(x * 4) + 1];
                to[(((y * FpW) + x) * 3) + 2] = (float)row[(x * 4) + 2];
            }
        }
    }

    /// <summary>How far off the middle one of all spots is. (Windows that are hidden now, or a few that moved, don't count that way.)</summary>
    private static float LooksOff(float[] before, float[] now, float[] offs)
    {
        for(int i = 0; i < offs.Length; i++)
            offs[i] = MathF.Max(MathF.Abs(now[i * 3] - before[i * 3]), MathF.Max(MathF.Abs(now[(i * 3) + 1] - before[(i * 3) + 1]), MathF.Abs(now[(i * 3) + 2] - before[(i * 3) + 2])));
        Array.Sort(offs);
        return offs[offs.Length / 2];
    }

    /// <summary>The picture stands still. But is it also finished?</summary>
    private bool EffectsAreBack()
    {
        ReadLook();
        bool compare = _before is not null && _fpLast is not null;
        if(compare && LooksOff(_before!, _fpLast!, _offs) < SameLook)
            return true;
        if(!s_sizeChanges && !compare)
            return true; // nothing was loaded again
        if(!ReShadeLog.Here)
            return true;
        double still = (Environment.TickCount64 - (_fpWasStill ? _fpStillSince : _fpCalmSince)) / 1000.0; // (moving film grain is never quite still)
        return still >= (compare && s_sizeChanges ? NeverTheSameSeconds : NothingToCompareSeconds) && ReShadeLog.QuietSeconds >= LogQuietSeconds;
    }

    private void ReleaseLook()
    {
        if(_beforeStaging != null) _beforeStaging->Release();
        _beforeStaging = null;
        _before = null;
        _beforeAsked = false;
    }
}

/// <summary>BillyBrio: ReShade writes a line for every effect it loads. As long as its log grows, it's busy.</summary>
internal static class ReShadeLog
{
    private static string? s_path;
    private static long s_size = -1, s_grewAt, s_lookedAt;

    public static bool Here => Find().Length > 0;

    /// <summary>A new shot: what was written before doesn't count.</summary>
    public static void Start()
    {
        s_size = -1;
        s_lookedAt = 0;
        s_grewAt = Environment.TickCount64;
        Look();
    }

    /// <summary>How long it hasn't written anything.</summary>
    public static double QuietSeconds
    {
        get
        {
            Look();
            return (Environment.TickCount64 - s_grewAt) / 1000.0;
        }
    }

    private static void Look()
    {
        long now = Environment.TickCount64;
        if(now - s_lookedAt < 200 || Find().Length == 0)
            return;
        s_lookedAt = now;
        try
        {
            // (Opened for real: for a file someone is writing to, Windows only tells the right size that way.)
            using var file = new FileStream(s_path!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
            if(file.Length != s_size && s_size >= 0)
                s_grewAt = now;
            s_size = file.Length;
        }
        catch(IOException) { }
        catch(UnauthorizedAccessException) { }
    }

    private static string Find()
    {
        if(s_path is not null)
            return s_path;
        s_path = "";
        try
        {
            var folder = Path.GetDirectoryName(Environment.ProcessPath);
            if(folder is null)
                return s_path;
            var started = System.Diagnostics.Process.GetCurrentProcess().StartTime;
            foreach(var name in new[] { "ReShade.log", "dxgi.log", "d3d11.log" })
            {
                // One from long ago is from a ReShade that isn't there any more.
                var path = Path.Combine(folder, name);
                if(File.Exists(path) && File.GetLastWriteTime(path) >= started.AddMinutes(-1))
                    return s_path = path;
            }
        }
        catch(Exception ex)
        {
            Brio.Log?.Debug(ex, "[BillyBrio] Couldn't look for ReShade's log.");
        }
        return s_path;
    }
}

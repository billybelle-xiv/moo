using Brio.Entities;
using Brio.Game.World;
using Brio.Game.World.Clips;
using System;
using System.Numerics;
using BrioSceneCamera = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Camera;

namespace Brio.Game.Camera;

/// <summary>
/// Moves the picture's camera while a clip plays or records. Your own camera is never touched:
/// the move is added to the view it gives, and gone the moment the clip stops.
/// </summary>
public unsafe class DollyService
{
    public static DollyService? Instance { get; private set; }

    private readonly VirtualCameraManager _cameras;
    private readonly EntityManager _entities;
    private int _run = -1;
    private DollyView _start;
    private Vector3 _target;
    private float _fovNow = 0.78f;   // what the game asks for
    private float _zoom = 1f;        // how much a move changes it
    private DollyView? _base;        // your own view, this frame

    public DollyService(VirtualCameraManager cameras, EntityManager entities)
    {
        Instance = this;
        _cameras = cameras;
        _entities = entities;
    }

    /// <summary>The move of the camera you're looking through (made when it has none yet).</summary>
    public DollySettings? Settings => _cameras.CurrentCamera is { } camera ? camera.Dolly ??= new DollySettings() : null;

    public bool HasMove => CameraDolly.Active(_cameras.CurrentCamera?.Dolly);
    private bool Moving => ClipClock.Active && HasMove;

    /// <summary>Whether a clip with this camera ends where it began.</summary>
    public bool Loops => _cameras.CurrentCamera?.Dolly is not { } d || !CameraDolly.Active(d) || CameraDolly.Loops(d);

    /// <summary>Saves the view you have right now (not the one a playing move shows).</summary>
    public DollyPoint? CurrentView()
    {
        if(_base is not { } v)
            return null;
        return new DollyPoint
        {
            Position = v.Position,
            Turn = v.Turn,
            Fov = v.Fov,
            Roll = _cameras.CurrentCamera?.PivotRotation ?? 0f,
            Zoom = _cameras.CurrentCamera?.FoV,
        };
    }

    /// <summary>Puts a free cam back at a saved view.</summary>
    public bool GoTo(DollyPoint point)
    {
        if(_cameras.CurrentCamera is not { IsFreeCamera: true } camera || _cameras.IsCurrentCameraLocked)
            return false;
        var back = Vector3.Transform(Vector3.UnitZ, point.Turn);
        camera.Position = point.Position;
        camera.Rotation = new Vector3(MathF.Atan2(back.X, back.Z), MathF.Asin(Math.Clamp(back.Y, -1f, 1f)), camera.Rotation.Z);
        camera.PivotRotation = point.Roll;
        if(point.Zoom is { } zoom)
            camera.FoV = zoom;
        return true;
    }

    /// <summary>The whole move as a handful of views, evenly spread over the clip. False when the camera stays put.</summary>
    public bool TryPath(Span<DollyView> views)
    {
        if(!Moving || _run != ClipClock.Run || _cameras.CurrentCamera?.Dolly is not { } dolly)
            return false;
        for(int i = 0; i < views.Length; i++)
            views[i] = CameraDolly.At(dolly, _start, _target, i / (float)views.Length, ClipClock.Length);
        return true;
    }

    /// <summary>The game's field of view goes through here.</summary>
    public float Fov(float fov)
    {
        if(!(fov > 0.01f && fov < 3f))
            return fov;
        _fovNow = fov;
        return Moving && _zoom != 1f ? 2f * MathF.Atan(MathF.Tan(fov * 0.5f) * _zoom) : fov;
    }

    /// <summary>The view for this frame. True when it was changed and has to be handed back to the game.</summary>
    public bool Apply(BrioSceneCamera* camera)
    {
        Matrix4x4 view = camera->ViewMatrix;
        if(!CameraDolly.TryRead(view, _fovNow, out var now))
        {
            _base = null;
            return false;
        }
        _base = now;
        if(!Moving || _cameras.CurrentCamera?.Dolly is not { } dolly)
        {
            _zoom = 1f;
            _run = -1;
            return false;
        }
        // The move goes from the view you have when it starts. While only previewing, it follows along when you move.
        if(_run != ClipClock.Run)
        {
            _run = ClipClock.Run;
            _target = FindTarget(now);
            _start = now;
        }
        if(!ClipClock.Recording || ClipClock.Time <= 0f || _start.Fov == 0f)
            _start = now;

        var moved = CameraDolly.At(dolly, _start, _target, ClipClock.Time / ClipClock.Length, ClipClock.Length);
        _zoom = MathF.Tan(moved.Fov * 0.5f) / MathF.Max(0.01f, MathF.Tan(now.Fov * 0.5f));
        camera->ViewMatrix = CameraDolly.ToMatrix(moved);
        return true;
    }

    // Whoever is closest to the middle of the picture.
    private Vector3 FindTarget(DollyView view)
    {
        var ahead = Vector3.Transform(-Vector3.UnitZ, view.Turn);
        var best = view.Position + (ahead * 3f);
        float most = 0.5f;
        foreach(var actor in _entities.TryGetAllActors())
        {
            if(!LightFxService.TryBone(actor, "j_sebo_c", out var chest, out _))
                continue;
            var to = chest - view.Position;
            float far = to.Length();
            if(far < 0.05f || far > 60f)
                continue;
            float centered = Vector3.Dot(to / far, ahead) - (far * 0.002f);
            if(centered > most)
                (most, best) = (centered, chest);
        }
        return best;
    }
}

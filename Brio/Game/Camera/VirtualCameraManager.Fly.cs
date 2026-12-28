using Brio.Entities.Camera;
using Brio.Entities.Core;
using Dalamud.Plugin.Services;
using System;
using System.Diagnostics;
using System.Numerics;

namespace Brio.Game.Camera;

/// <summary>BillyBrio: click something in the list, and the camera flies there and looks at it.</summary>
public partial class VirtualCameraManager
{
    private sealed class Flight
    {
        public required VirtualCamera Camera;
        public long Start = Stopwatch.GetTimestamp();
        public float Seconds;
        // a free camera
        public Vector3 From, To;
        public Vector2 TurnFrom, TurnTo;
        // the game's camera, which circles around a spot
        public Vector3 OffsetFrom, OffsetTo, TargetFrom, TargetTo;
        public Vector2 PanFrom;
        public float ZoomFrom, ZoomTo;
    }

    private Flight? _flight;

    /// <summary>False when it can't: it says why itself.</summary>
    public bool FlyTo(Entity entity)
    {
        if(CurrentCamera is not { } camera || !_gPoseService.IsGPosing)
            return false;
        if(camera.IsCutsceneCamera || IsCurrentCameraLocked)
        {
            Brio.PopToast(camera.IsCutsceneCamera ? "A camera animation can't fly somewhere else." : "This camera is locked. Unlock it to fly somewhere.", "BillyBrio");
            return false;
        }

        // Another camera: go stand where it is, and look where it looks.
        if(entity is CameraEntity other)
        {
            var there = other.VirtualCamera;
            if(!there.IsFreeCamera || there == camera)
                return false;
            if(!camera.IsFreeCamera)
            {
                Brio.PopToast("Only a free cam can fly to another camera.", "BillyBrio");
                return false;
            }
            Begin(camera, there.Position, new Vector2(there.Rotation.X, there.Rotation.Y));
            return true;
        }

        if(!CameraView.TryGetSize(entity, out var middle, out var radius) || !CameraView.TryGet(out var eye, out var forward, out var narrow))
        {
            Brio.PopToast($"Couldn't find where {entity.FriendlyName} is.", "BillyBrio");
            return false;
        }
        float distance = Math.Clamp(radius / MathF.Max(narrow, 0.02f) * 1.1f, 0.8f, 300f);

        if(camera.IsFreeCamera)
        {
            // From the side you're coming from, not too far from above or below.
            var way = middle - eye;
            if(way.LengthSquared() < 0.01f)
                way = forward;
            way = Vector3.Normalize(way);
            var level = new Vector3(way.X, 0f, way.Z);
            if(level.LengthSquared() < 0.0025f)
                level = new Vector3(forward.X, 0f, forward.Z);
            level = level.LengthSquared() > 1e-6f ? Vector3.Normalize(level) : Vector3.UnitZ;
            float slope = Math.Clamp(MathF.Asin(Math.Clamp(way.Y, -1f, 1f)), -0.45f, 0.2f);
            way = (level * MathF.Cos(slope)) + new Vector3(0f, MathF.Sin(slope), 0f);
            Begin(camera, middle - (way * distance), new Vector2(MathF.Atan2(-way.X, -way.Z), -slope));
            return true;
        }

        unsafe
        {
            var game = camera.BrioCamera;
            if(game == null)
                return false;
            Vector3 lookAt = game->Camera.CameraBase.SceneCamera.LookAtVector;
            var center = lookAt - (camera.PositionOffset + camera.TargetOffset);
            _flight = new Flight
            {
                Camera = camera,
                Seconds = Duration(Vector3.Distance(lookAt, middle)),
                OffsetFrom = camera.PositionOffset,
                TargetFrom = camera.TargetOffset,
                TargetTo = middle - center,
                PanFrom = camera.Pan,
                ZoomFrom = camera.Zoom,
                ZoomTo = Math.Clamp(distance, 0.5f, MathF.Max(game->Camera.MaxDistance, 1f)),
            };
        }
        camera.SelectedActorName = $"Selected: [ {entity.FriendlyName} ]";
        return true;
    }

    private void Begin(VirtualCamera camera, Vector3 to, Vector2 turn)
    {
        var now = new Vector2(camera.Rotation.X, camera.Rotation.Y);
        // The short way around.
        turn.X = now.X + MathF.IEEERemainder(turn.X - now.X, MathF.Tau);
        _flight = new Flight { Camera = camera, Seconds = Duration(Vector3.Distance(camera.Position, to)), From = camera.Position, To = to, TurnFrom = now, TurnTo = turn };
    }

    private static float Duration(float metres) => Math.Clamp(0.45f + (MathF.Sqrt(metres) * 0.09f), 0.45f, 1.4f);

    // You took over: no fighting for the camera.
    private void StopFlying() => _flight = null;

    private void OnFlightUpdate(IFramework framework)
    {
        if(_flight is not { } f)
            return;
        if(!_gPoseService.IsGPosing || CurrentCamera != f.Camera || IsCurrentCameraLocked)
        {
            _flight = null;
            return;
        }
        float t = Math.Clamp((float)Stopwatch.GetElapsedTime(f.Start).TotalSeconds / f.Seconds, 0f, 1f);
        float move = Soft(t), turn = Soft(MathF.Min(1f, t * 1.35f)); // it looks there before it arrives
        if(f.Camera.IsFreeCamera)
        {
            f.Camera.Position = Vector3.Lerp(f.From, f.To, move);
            var rotation = Vector2.Lerp(f.TurnFrom, f.TurnTo, turn);
            f.Camera.Rotation = new Vector3(rotation.X, rotation.Y, f.Camera.Rotation.Z);
        }
        else
        {
            f.Camera.PositionOffset = Vector3.Lerp(f.OffsetFrom, f.OffsetTo, move);
            f.Camera.TargetOffset = Vector3.Lerp(f.TargetFrom, f.TargetTo, move);
            f.Camera.Pan = Vector2.Lerp(f.PanFrom, Vector2.Zero, move);
            f.Camera.Zoom = f.ZoomFrom + ((f.ZoomTo - f.ZoomFrom) * move);
        }
        if(t >= 1f)
            _flight = null;
    }

    private static float Soft(float t) => t * t * t * ((t * ((t * 6f) - 15f)) + 10f);
}

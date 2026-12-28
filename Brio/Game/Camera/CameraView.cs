using Brio.Capabilities.Posing;
using Brio.Entities.Actor;
using Brio.Entities.Camera;
using Brio.Entities.Core;
using Brio.Entities.World;
using Brio.Entities.WorldObjects;
using Brio.Game.WorldObjects;
using Brio.Game.WorldObjects.Objects;
using Brio.Resources.Extra;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision;
using System;
using System.Numerics;

namespace Brio.Game.Camera;

/// <summary>BillyBrio: what you're really looking at. (A free camera, a clip's camera move... the game's own camera stays behind and knows nothing about those.)</summary>
public static unsafe class CameraView
{
    /// <summary>Where the picture is taken from, which way, and how wide (the narrower side: half of it, 1 metre deep).</summary>
    public static bool TryGet(out Vector3 position, out Vector3 forward, out float narrow)
    {
        position = default;
        forward = default;
        narrow = 0.4f;
        var cams = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CameraManager.Instance();
        if(cams == null || cams->CurrentCamera == null || cams->CurrentCamera->RenderCamera == null)
            return false;
        Matrix4x4 view = cams->CurrentCamera->ViewMatrix;
        view.M44 = 1f;
        Matrix4x4 proj = cams->CurrentCamera->RenderCamera->ProjectionMatrix;
        if(!Matrix4x4.Invert(view, out var inverse))
            return false;
        position = inverse.Translation;
        forward = Vector3.Normalize(new Vector3(view.M13, view.M23, view.M33) * (proj.M34 < 0 ? -1f : 1f));
        float most = MathF.Max(MathF.Abs(proj.M11), MathF.Abs(proj.M22));
        if(most > 0.05f)
            narrow = 1f / most;
        return float.IsFinite(position.X + position.Y + position.Z) && float.IsFinite(forward.X + forward.Y + forward.Z);
    }

    /// <summary>A place to stand right in front of the camera, in the picture, and which way to turn to face it.</summary>
    public static bool TryStandInFront(out Vector3 spot, out float facing)
    {
        spot = default;
        facing = 0f;
        if(!TryGet(out var eye, out var forward, out _))
            return false;
        var level = new Vector3(forward.X, 0f, forward.Z);
        if(level.LengthSquared() > 1e-6f)
            facing = MathF.Atan2(-level.X, -level.Z);

        // About 3 metres away; closer when there's a wall in between.
        float away = 3f;
        if(Hit(eye, forward) is { } wall && wall < away + 0.5f && forward.Y > -0.3f)
            away = MathF.Max(1.2f, wall - 0.5f);
        var middle = eye + (forward * away);

        // The usual: the floor is somewhere below the middle of the picture.
        if(Posing.GroundSnap.FloorBelow(middle, 1f, 3f) is { } floor && floor > middle.Y - 2.2f)
        {
            spot = middle with { Y = floor };
            return true;
        }
        // High up and looking down: where you look at.
        if(forward.Y < -0.1f && Hit(eye, forward) is { } ground && ground < 40f)
        {
            var at = eye + (forward * (ground - 0.2f));
            spot = at with { Y = Posing.GroundSnap.FloorBelow(at, 0.5f, 3f) ?? (eye + (forward * ground)).Y };
            return true;
        }
        // Up in the air: floating, with the middle of a person in the middle of the picture.
        spot = middle - new Vector3(0f, 0.95f, 0f);
        return true;
    }

    private static float? Hit(Vector3 from, Vector3 way)
        => BGCollisionModule.RaycastMaterialFilter(from, way, out var hit) ? Vector3.Distance(from, hit.Point) : null;

    // ---------- Flying to things ----------

    public static bool CanFlyTo(Entity entity) => entity switch
    {
        ActorEntity or LightEntity or WorldObjectEntity => true,
        CameraEntity camera => camera.VirtualCamera.IsFreeCamera && !camera.VirtualCamera.IsActiveCamera,
        FolderEntity folder => folder.Children.Count > 0,
        _ => false,
    };

    /// <summary>The middle of something and how far it reaches around that.</summary>
    public static bool TryGetSize(Entity entity, out Vector3 middle, out float radius)
    {
        Vector3 min = new(float.MaxValue), max = new(float.MinValue);
        Add(entity, ref min, ref max, 0);
        middle = (min + max) * 0.5f;
        radius = Vector3.Distance(min, max) * 0.5f;
        return min.X <= max.X && float.IsFinite(radius);
    }

    private static void Add(Entity entity, ref Vector3 min, ref Vector3 max, int depth)
    {
        void Room(Vector3 at, float around, ref Vector3 low, ref Vector3 high)
        {
            if(!float.IsFinite(at.X + at.Y + at.Z))
                return;
            low = Vector3.Min(low, at - new Vector3(around));
            high = Vector3.Max(high, at + new Vector3(around));
        }

        switch(entity)
        {
            case ActorEntity actor:
                int bones = 0;
                if(actor.TryGetCapability<SkeletonPosingCapability>(out var posing) && posing.CharacterSkeleton is { IsValid: true } skeleton && skeleton.CharacterBase != null)
                {
                    var draw = &skeleton.CharacterBase->CharacterBase.DrawObject.Object;
                    var model = global::Brio.Core.NumericsExtensions.ToMatrix(new global::Brio.Core.Transform
                    {
                        Position = (Vector3)draw->Position,
                        Rotation = (Quaternion)draw->Rotation,
                        Scale = (Vector3)draw->Scale * skeleton.CharacterBase->ScaleFactor,
                    });
                    foreach(var bone in skeleton.Bones)
                    {
                        Room(Vector3.Transform(bone.LastTransform.Position, model), 0.08f, ref min, ref max);
                        bones++;
                    }
                }
                if(bones < 2 && actor.GameObject is { } who && who.Address != 0)
                {
                    var native = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)who.Address;
                    Room((native->DrawObject != null ? (Vector3)native->DrawObject->Object.Position : who.Position) + new Vector3(0f, 0.9f, 0f), 0.7f, ref min, ref max);
                }
                break;
            case WorldObjectEntity { GameBgObject: WorldObject { IsValid: true } thing }:
                var at = thing.GetTransform();
                if(thing is not (StaticVfxObject or BrioPropObject) && PieceBounds.Known(thing.Path) is { } size)
                {
                    var box = size.Placed(at.Position, at.Rotation, at.Scale);
                    min = Vector3.Min(min, box.Min);
                    max = Vector3.Max(max, box.Max);
                }
                else
                    Room(at.Position, thing is StaticVfxObject ? 1.2f : 0.5f, ref min, ref max);
                break;
            case LightEntity { GameLight: { } light } when light.GameLight != null:
                Room(light.GameLight->DrawObject.Object.Position, 0.6f, ref min, ref max);
                break;
            case FolderEntity folder when depth < 8:
                foreach(var child in folder.Children)
                    if(!Entities.EntityManager.IsClearedAway(child))
                        Add(child, ref min, ref max, depth + 1);
                break;
        }
    }
}

using Brio.Core;
using System;
using System.Numerics;

namespace Brio.Game.Posing;

/// <summary>BillyBrio: drop actors and props onto the floor under them (the game's own collision).</summary>
public static unsafe class GroundSnap
{
    /// <summary>
    /// The floor height under a spot: looks down from a little above it (so something sunk
    /// slightly into the floor still finds it). Null if there's no floor within reach.
    /// </summary>
    public static float? FloorBelow(Vector3 at, float lookFromAbove = 0.6f, float maxDrop = 60f)
    {
        try
        {
            var origin = at + new Vector3(0, lookFromAbove, 0);
            if(!FFXIVClientStructs.FFXIV.Common.Component.BGCollision.BGCollisionModule.RaycastMaterialFilter(origin, new Vector3(0, -1, 0), out var hit))
                return null;
            Vector3 point = hit.Point;
            if(point.Y > origin.Y + 0.01f || origin.Y - point.Y > maxDrop + lookFromAbove)
                return null;
            return point.Y;
        }
        catch(Exception ex)
        {
            Brio.Log.Debug(ex, "[BillyBrio] Couldn't look for the floor.");
            return null;
        }
    }

    /// <summary>Moves the thing straight down (or up a little) onto the floor. True if it found one.</summary>
    public static bool Snap(ITransformable target)
    {
        if(target.IsTransformFrozen)
            return false;
        var t = target.Transform;
        var floor = FloorBelow(t.Position);
        if(floor is null)
            return false;
        t.Position = new Vector3(t.Position.X, floor.Value, t.Position.Z);
        target.Transform = t;
        return true;
    }
}

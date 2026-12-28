using Brio.Capabilities.Posing;
using Brio.Core;
using Brio.Entities;
using Brio.Entities.Actor;
using Brio.Game.World;
using Brio.Services.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Brio.Game.WorldObjects;

/// <summary>BillyBrio: objects in a hand. They go wherever the hand goes; move one by hand and it keeps its new place in the hand.</summary>
public static class HeldObjects
{
    public sealed class Hold
    {
        public ActorEntity? Target;
        public string? TargetName;
        public bool Right = true;
        public Vector3 Offset;                       // from the hand, in the hand's own directions
        public Quaternion Turn = Quaternion.Identity;
        public Vector3? Grip;                        // the sliders: along, turn, upside down (1)
        public Transform? Last;
        public long Missing;
    }

    private static readonly Dictionary<IWorldObject, Hold> s_held = [];

    public static Hold? Get(IWorldObject? thing) => thing is not null && s_held.TryGetValue(thing, out var hold) ? hold : null;
    public static void Set(IWorldObject thing, Hold hold) => s_held[thing] = hold;
    public static void LetGo(IWorldObject thing) => s_held.Remove(thing);
    public static void Clear() => s_held.Clear();

    public static bool TryHand(ActorEntity actor, bool right, out Vector3 at, out Quaternion turn)
    {
        turn = Quaternion.Identity;
        string name = right ? "j_te_r" : "j_te_l";
        if(!LightFxService.TryBone(actor, name, out at, out var body)
            || !actor.TryGetCapability<SkeletonPosingCapability>(out var posing) || posing.CharacterSkeleton?.GetFirstVisibleBone(name) is not { } hand)
            return false;
        turn = Quaternion.Normalize(body * hand.LastTransform.Rotation);
        return float.IsFinite(at.X) && float.IsFinite(turn.X);
    }

    // (Slow turns by hand are tiny from one frame to the next: a plain dot product misses them.)
    private static bool Turned(Quaternion a, Quaternion b) => MathF.Min((a - b).LengthSquared(), (a + b).LengthSquared()) > 1e-11f;

    /// <summary>Every frame, together with the lights that follow someone.</summary>
    public static void Update(EntityManager entities)
    {
        if(s_held.Count == 0)
            return;
        List<IWorldObject>? gone = null;
        foreach(var (thing, hold) in s_held)
        {
            if(!thing.IsValid)
            {
                // (a prop is built again when you change it: only let go when it stays away)
                if(hold.Missing == 0)
                    hold.Missing = Environment.TickCount64;
                else if(Environment.TickCount64 - hold.Missing > 3000)
                    (gone ??= []).Add(thing);
                continue;
            }
            hold.Missing = 0;
            if(hold.Target is not { IsAttached: true } || hold.Target.GameObject.Address == 0)
                hold.Target = hold.TargetName is null ? null : entities.TryGetAllActors().FirstOrDefault(a => a.FriendlyName == hold.TargetName);
            if(hold.Target is null || !TryHand(hold.Target, hold.Right, out var at, out var turn))
                continue;

            var now = thing.Transform;
            var back = Quaternion.Conjugate(turn);
            if(hold.Last is { } last && (Vector3.DistanceSquared(now.Position, last.Position) > 1e-9f || Turned(now.Rotation, last.Rotation)))
            {
                hold.Offset = Vector3.Transform(now.Position - at, back);
                hold.Turn = Quaternion.Normalize(back * now.Rotation);
            }
            var next = now;
            next.Position = at + Vector3.Transform(hold.Offset, turn);
            next.Rotation = Quaternion.Normalize(turn * hold.Turn);
            if(Vector3.DistanceSquared(now.Position, next.Position) > 1e-10f || Turned(now.Rotation, next.Rotation))
                thing.SetTransform(next);
            hold.Last = thing.Transform;
        }
        if(gone is not null)
            foreach(var thing in gone)
                s_held.Remove(thing);
    }

    // ---------- Saved with scenes ----------

    public static void Take(WorldObjectDTO dto, IWorldObject thing)
    {
        if(Get(thing) is not { } hold || (hold.Target?.FriendlyName ?? hold.TargetName) is not { } name)
            return;
        (dto.HeldBy, dto.HeldRight, dto.HeldOffset, dto.HeldTurn) = (name, hold.Right, hold.Offset, hold.Turn);
        dto.HeldGrip = hold.Grip;
    }

    public static void Give(IWorldObject? thing, WorldObjectDTO dto)
    {
        if(thing is not null && dto.HeldBy is not null)
            Set(thing, new Hold { TargetName = dto.HeldBy, Right = dto.HeldRight, Offset = dto.HeldOffset, Turn = dto.HeldTurn, Grip = dto.HeldGrip });
    }
}

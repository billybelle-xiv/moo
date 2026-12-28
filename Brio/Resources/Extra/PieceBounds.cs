using Dalamud.Plugin.Services;
using Lumina.Data.Files;
using Lumina.Data.Parsing.Layer;
using System;
using System.Collections.Concurrent;
using System.Numerics;
using System.Threading.Tasks;

namespace Brio.Resources.Extra;

/// <summary>
/// BillyBrio: how big a model or a group is and where it sits around its own middle, from the game's files. Some pieces of
/// dungeons and towns are nowhere near their own middle: spawned as they are, they'd stand far away.
/// </summary>
public static class PieceBounds
{
    public readonly record struct Box(Vector3 Min, Vector3 Max)
    {
        public Vector3 Size => Max - Min;
        public Vector3 Middle => (Min + Max) * 0.5f;

        /// <summary>The box around this one once it's put somewhere.</summary>
        public Box Placed(Vector3 position, Quaternion rotation, Vector3 scale)
        {
            Vector3 low = new(float.MaxValue), high = new(float.MinValue);
            for(int i = 0; i < 8; i++)
            {
                var corner = new Vector3((i & 1) == 0 ? Min.X : Max.X, (i & 2) == 0 ? Min.Y : Max.Y, (i & 4) == 0 ? Min.Z : Max.Z);
                corner = position + Vector3.Transform(corner * scale, rotation);
                low = Vector3.Min(low, corner);
                high = Vector3.Max(high, corner);
            }
            return new(low, high);
        }
    }

    private static readonly ConcurrentDictionary<string, Task<Box?>> s_known = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Null when the game has no such file, or nothing in it can be seen.</summary>
    public static Task<Box?> Read(string path) => s_known.GetOrAdd(path, static p => Task.Run(() => Look(p)));

    /// <summary>What's known right now. The first time it's being read, so it's null for a moment.</summary>
    public static Box? Known(string path) => Read(path) is { IsCompletedSuccessfully: true } done ? done.Result : null;

    private static Box? Look(string path)
    {
        try
        {
            if(!Brio.TryGetService<IDataManager>(out var data))
                return null;
            Vector3 low = new(float.MaxValue), high = new(float.MinValue);
            Add(data, path, Matrix4x4.Identity, ref low, ref high, 0);
            return low.X <= high.X ? new Box(low, high) : null;
        }
        catch(Exception ex)
        {
            Brio.Log.Debug(ex, $"[Places] Couldn't read how big {path} is.");
            return null;
        }
    }

    private static void Add(IDataManager data, string path, Matrix4x4 place, ref Vector3 low, ref Vector3 high, int depth)
    {
        if(depth > 4 || string.IsNullOrEmpty(path) || !data.FileExists(path))
            return;
        if(path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase))
        {
            if(data.GetFile<MdlFile>(path) is not { } model)
                return;
            Vector3 min = Point(model.ModelBoundingBoxes.Min), max = Point(model.ModelBoundingBoxes.Max);
            if(!(Vector3.DistanceSquared(min, max) > 1e-6f)) // empty: the other one covers water and glass too
                (min, max) = (Point(model.BoundingBoxes.Min), Point(model.BoundingBoxes.Max));
            if(!(Vector3.DistanceSquared(min, max) > 1e-6f) || !float.IsFinite(min.X + max.X))
                return;
            for(int i = 0; i < 8; i++)
            {
                var corner = Vector3.Transform(new Vector3((i & 1) == 0 ? min.X : max.X, (i & 2) == 0 ? min.Y : max.Y, (i & 4) == 0 ? min.Z : max.Z), place);
                low = Vector3.Min(low, corner);
                high = Vector3.Max(high, corner);
            }
            return;
        }
        if(!path.EndsWith(".sgb", StringComparison.OrdinalIgnoreCase) || data.GetFile<SgbFile>(path) is not { LayerGroups: { } groups })
            return;
        foreach(var group in groups)
            foreach(var layer in group.Layers ?? [])
                foreach(var thing in layer.InstanceObjects ?? [])
                {
                    var inside = thing.Object switch
                    {
                        LayerCommon.BGInstanceObject piece => piece.AssetPath,
                        LayerCommon.SharedGroupInstanceObject inner => inner.AssetPath,
                        _ => null
                    };
                    if(inside is not null)
                        Add(data, inside, ModelReader.Spot(thing.Transform) * place, ref low, ref high, depth + 1);
                }
    }

    private static Vector3 Point(float[] p) => new(p[0], p[1], p[2]);
}

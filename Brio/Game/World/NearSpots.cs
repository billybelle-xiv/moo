using System;
using System.Collections.Generic;
using System.Numerics;

namespace Brio.Game.World;

/// <summary>
/// BillyBrio: is anything on this list closer than so many metres? The list is sorted into boxes first, so asking for thousands of
/// spots (every piece of a town) stays quick with hundreds of things on it, like a long garland.
/// </summary>
public sealed class NearSpots
{
    private readonly Dictionary<(int, int, int), int> _first = []; // the first spot in each box
    private readonly List<(Vector3 At, int Next)> _spots = [];      // and the next one in the same box, -1 = that was it
    private float _radius = 1f, _box = 2f;
    private Vector3 _low, _high;

    public int Count => _spots.Count;

    public void Start(float radius)
    {
        _first.Clear();
        _spots.Clear();
        _radius = radius;
        _box = radius * 2f;
        (_low, _high) = (new(float.MaxValue), new(float.MinValue));
    }

    public void Add(Vector3 at)
    {
        if(!Fits(at))
            return;
        var box = BoxOf(at);
        _spots.Add((at, _first.GetValueOrDefault(box, -1)));
        _first[box] = _spots.Count - 1;
        _low = Vector3.Min(_low, at - new Vector3(_radius));
        _high = Vector3.Max(_high, at + new Vector3(_radius));
    }

    public bool Any(Vector3 at)
    {
        // Most of a zone is nowhere near anything you put down. (Not a number: never.)
        if(!(at.X >= _low.X && at.Y >= _low.Y && at.Z >= _low.Z && at.X <= _high.X && at.Y <= _high.Y && at.Z <= _high.Z))
            return false;
        // The boxes are twice as wide as it reaches, so it's never more than two each way.
        var (x0, y0, z0) = BoxOf(at - new Vector3(_radius));
        var (x1, y1, z1) = BoxOf(at + new Vector3(_radius));
        for(int x = x0; x <= x1; x++)
            for(int y = y0; y <= y1; y++)
                for(int z = z0; z <= z1; z++)
                    for(int i = _first.GetValueOrDefault((x, y, z), -1); i >= 0; i = _spots[i].Next)
                        if(Vector3.DistanceSquared(at, _spots[i].At) < _radius * _radius)
                            return true;
        return false;
    }

    // (far outside of any zone the boxes would run out of numbers)
    private static bool Fits(Vector3 at) => MathF.Abs(at.X) < 1e6f && MathF.Abs(at.Y) < 1e6f && MathF.Abs(at.Z) < 1e6f;
    private (int, int, int) BoxOf(Vector3 at) => ((int)MathF.Floor(at.X / _box), (int)MathF.Floor(at.Y / _box), (int)MathF.Floor(at.Z / _box));
}

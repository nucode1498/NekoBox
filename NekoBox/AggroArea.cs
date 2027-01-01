using System;
using System.Collections.Generic;
using System.Numerics;

namespace NekoBox;

/// <summary>
/// Where a mob notices players, seen from above (X and Z): a circle, or with a facing, the quarter of it in front of the mob.
/// Free of Dalamud types, because the tests compile it.
/// </summary>
public readonly record struct AggroArea(Vector2 Centre, float Radius, float? Facing = null)
{
    /// <summary>Half of the angle a mob sees.</summary>
    private const float HalfAngle = MathF.PI / 4;

    private const float SmallestStep = 0.05f;

    public static Vector2 Flat(Vector3 position) => new(position.X, position.Z);

    /// <summary>How far a point is from the edge. Negative inside.</summary>
    public float Distance(Vector2 point)
    {
        var offset = point - Centre;
        if (Facing is not { } facing)
        {
            return offset.Length() - Radius;
        }

        // Both sides are alike, so measure from the middle line.
        var forward = new Vector2(MathF.Sin(facing), MathF.Cos(facing));
        var local = new Vector2(MathF.Abs((offset.X * forward.Y) - (offset.Y * forward.X)), Vector2.Dot(offset, forward));
        var side = new Vector2(MathF.Sin(HalfAngle), MathF.Cos(HalfAngle));
        var toSide = Vector2.Distance(local, side * Math.Clamp(Vector2.Dot(local, side), 0, Radius));
        var outside = (side.Y * local.X) - (side.X * local.Y) > 0;
        return Math.Max(local.Length() - Radius, outside ? toSide : -toSide);
    }

    /// <summary>Whether the straight line between two points comes closer to the edge than the margin.</summary>
    public bool Crosses(Vector2 from, Vector2 to, float margin)
    {
        var length = Vector2.Distance(from, to);
        for (var travelled = 0f; ;)
        {
            var gap = Distance(length > 0 ? Vector2.Lerp(from, to, travelled / length) : from) - margin;
            if (gap < 0)
            {
                return true;
            }

            if (travelled >= length)
            {
                return false;
            }

            // Nothing can be crossed within the gap, so skip it.
            travelled = Math.Min(length, travelled + Math.Max(gap, SmallestStep));
        }
    }

    /// <summary>Whether walking the path from here would come closer to any area than the margin.</summary>
    public static bool AnyCrossed(IReadOnlyList<AggroArea> areas, Vector3 from, IEnumerable<Vector3> path, float margin)
    {
        var start = Flat(from);
        foreach (var point in path)
        {
            var end = Flat(point);
            foreach (var area in areas)
            {
                if (area.Crosses(start, end, margin))
                {
                    return true;
                }
            }

            start = end;
        }

        return false;
    }
}

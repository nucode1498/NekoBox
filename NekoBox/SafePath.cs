using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace NekoBox;

/// <summary>The floor heights around a place, row by row along Z. NaN where nobody can walk.</summary>
public sealed record WalkGrid(Vector2 Origin, int Size, float CellSize, float[] Heights);

/// <summary>A path, and whether it gets there or only steps out of the areas the character is in.</summary>
public sealed record SafeRoute(List<Vector3> Path, bool ReachesGoal);

/// <summary>
/// Finds paths that never enter a mob's aggro area. MappingTheRealm can plan around areas too, but only four per path, and
/// not from inside one. Free of Dalamud types, because the tests compile it.
/// </summary>
public sealed class SafePath
{
    /// <summary>How far to stay from the edge of an aggro area.</summary>
    public const float Margin = 0.5f;

    /// <summary>Planned on top of the margin, because the character does not follow a path exactly.</summary>
    private const float Slack = 0.2f;

    /// <summary>How far the start or goal may be from the nearest place to walk.</summary>
    private const float SnapDistance = 2f;

    /// <summary>The steepest climb between neighbouring cells, as a multiple of the distance.</summary>
    private const float MaxSlope = 2f;

    private const float TrapRadius = 2f;

    /// <summary>What a yalm inside a possible trap costs, in yalms. Crossing one is worth a detour of about 100.</summary>
    private const float TrapCost = 25f;

    private static readonly (int X, int Z)[] Steps = [(1, 0), (-1, 0), (0, 1), (0, -1), (1, 1), (1, -1), (-1, 1), (-1, -1)];

    private readonly WalkGrid grid;
    private readonly IReadOnlyList<AggroArea> mobs;
    private readonly IReadOnlyList<Vector2> traps;

    /// <summary>Zero until looked at, then 1 if clear of mobs and 2 if not.</summary>
    private readonly byte[] clear;

    private SafePath(WalkGrid grid, IReadOnlyList<AggroArea> mobs, IReadOnlyList<Vector3> traps)
    {
        this.grid = grid;
        this.mobs = mobs;
        this.traps = traps.Select(AggroArea.Flat).ToList();
        clear = new byte[grid.Heights.Length];
    }

    /// <summary>
    /// Null when the way is blocked and the character is best off staying where it is. Without a goal this only leaves the
    /// areas the character is in.
    /// </summary>
    public static SafeRoute? Find(
        WalkGrid grid, Vector3 from, Vector3? to, IReadOnlyList<AggroArea> mobs, IReadOnlyList<Vector3> traps) =>
        new SafePath(grid, mobs, traps).Find(from, to);

    private SafeRoute? Find(Vector3 from, Vector3? to)
    {
        if (Nearest(from, _ => true) is not { } start)
        {
            return null;
        }

        // Starting in an area, leave it the shortest way before anything else.
        var exit = new List<Vector3>();
        if (!IsClear(start))
        {
            if (Search(start, null, IsClear, _ => true) is not { } way)
            {
                return null;
            }

            start = way[^1];
            exit = Shorten(from, way.Select(Centre).ToList(), leaving: true);
        }

        if (to is { } destination
            && !mobs.Any(mob => mob.Distance(AggroArea.Flat(destination)) < Margin + Slack)
            && Nearest(destination, IsClear) is { } goal
            && Search(start, goal, cell => cell == goal, IsClear) is { } cells)
        {
            var points = cells.Select(Centre).Append(destination).ToList();
            return new SafeRoute([.. exit, .. Shorten(exit.Count > 0 ? exit[^1] : from, points, leaving: false)], true);
        }

        return exit.Count > 0 ? new SafeRoute(exit, false) : null;
    }

    private bool IsWalkable(int cell) => !float.IsNaN(grid.Heights[cell]);

    /// <summary>Clear at the centre by enough for everywhere in the cell, and between it and the next, to be clear.</summary>
    private bool IsClear(int cell)
    {
        if (clear[cell] == 0)
        {
            var centre = AggroArea.Flat(Centre(cell));
            var distance = Margin + Slack + (grid.CellSize * 0.71f);
            clear[cell] = mobs.Any(mob => mob.Distance(centre) < distance) ? (byte)2 : (byte)1;
        }

        return clear[cell] == 1;
    }

    private Vector3 Centre(int cell) => new(
        grid.Origin.X + (((cell % grid.Size) + 0.5f) * grid.CellSize),
        grid.Heights[cell],
        grid.Origin.Y + (((cell / grid.Size) + 0.5f) * grid.CellSize));

    private int? CellAt(Vector2 point)
    {
        var x = (int)MathF.Floor((point.X - grid.Origin.X) / grid.CellSize);
        var z = (int)MathF.Floor((point.Y - grid.Origin.Y) / grid.CellSize);
        return x >= 0 && z >= 0 && x < grid.Size && z < grid.Size ? (z * grid.Size) + x : null;
    }

    private int? Nearest(Vector3 point, Func<int, bool> allowed)
    {
        int? best = null;
        var bestDistance = SnapDistance;
        var reach = (int)MathF.Ceiling(SnapDistance / grid.CellSize);
        for (var z = -reach; z <= reach; z++)
        {
            for (var x = -reach; x <= reach; x++)
            {
                if (CellAt(AggroArea.Flat(point) + (new Vector2(x, z) * grid.CellSize)) is not { } cell
                    || !IsWalkable(cell) || !allowed(cell))
                {
                    continue;
                }

                var distance = Vector3.Distance(point, Centre(cell));
                if (distance < bestDistance)
                {
                    best = cell;
                    bestDistance = distance;
                }
            }
        }

        return best;
    }

    /// <summary>A* to a known goal, or outwards in every direction without one.</summary>
    private List<int>? Search(int start, int? goal, Func<int, bool> done, Func<int, bool> allowed)
    {
        var costs = new Dictionary<int, float> { [start] = 0 };
        var previous = new Dictionary<int, int>();
        var visited = new HashSet<int>();
        var open = new PriorityQueue<int, float>();
        open.Enqueue(start, 0);
        while (open.TryDequeue(out var cell, out _))
        {
            if (!visited.Add(cell))
            {
                continue;
            }

            if (done(cell))
            {
                var path = new List<int> { cell };
                while (previous.TryGetValue(path[^1], out var before))
                {
                    path.Add(before);
                }

                path.Reverse();
                return path;
            }

            foreach (var step in Steps)
            {
                if (Step(cell, step.X, step.Z) is not { } next || visited.Contains(next) || !allowed(next))
                {
                    continue;
                }

                if (step.X != 0 && step.Z != 0
                    && (Step(cell, step.X, 0) is not { } beside || Step(cell, 0, step.Z) is not { } ahead
                        || !allowed(beside) || !allowed(ahead)))
                {
                    // Diagonally past a corner.
                    continue;
                }

                var centre = Centre(next);
                var length = Vector3.Distance(Centre(cell), centre);
                var cost = costs[cell] + (InTrap(AggroArea.Flat(centre)) ? length * TrapCost : length);
                if (costs.TryGetValue(next, out var known) && known <= cost)
                {
                    continue;
                }

                costs[next] = cost;
                previous[next] = cell;
                open.Enqueue(next, goal is { } end ? cost + Vector3.Distance(centre, Centre(end)) : cost);
            }
        }

        return null;
    }

    /// <summary>The neighbouring cell, or null if it cannot be walked to from this one.</summary>
    private int? Step(int cell, int x, int z)
    {
        var column = (cell % grid.Size) + x;
        var row = (cell / grid.Size) + z;
        if (column < 0 || row < 0 || column >= grid.Size || row >= grid.Size)
        {
            return null;
        }

        var next = (row * grid.Size) + column;
        return IsWalkable(next) && MathF.Abs(grid.Heights[next] - grid.Heights[cell]) <= grid.CellSize * MaxSlope ? next : null;
    }

    private bool InTrap(Vector2 point) => traps.Any(trap => Vector2.DistanceSquared(trap, point) < TrapRadius * TrapRadius);

    /// <summary>Leaves out the points that can be skipped by walking straight.</summary>
    private List<Vector3> Shorten(Vector3 from, List<Vector3> points, bool leaving)
    {
        var path = new List<Vector3>();
        var next = 0;
        while (next < points.Count)
        {
            // Each point can be reached from the one before it, so the first never needs checking.
            var last = next;
            while (last + 1 < points.Count && IsStraight(from, points[last + 1], leaving))
            {
                last++;
            }

            from = points[last];
            path.Add(from);
            next = last + 1;
        }

        return path;
    }

    private bool IsStraight(Vector3 from, Vector3 to, bool leaving)
    {
        var start = AggroArea.Flat(from);
        var end = AggroArea.Flat(to);
        if (!leaving && mobs.Any(mob => mob.Crosses(start, end, Margin + Slack)))
        {
            return false;
        }

        // Keep half a cell either side walkable too, so as not to clip corners.
        var length = Vector2.Distance(start, end);
        var steps = (int)MathF.Ceiling(length / (grid.CellSize / 2));
        var side = length > 0 ? new Vector2(start.Y - end.Y, end.X - start.X) / length * (grid.CellSize / 2) : Vector2.Zero;
        var height = from.Y;
        for (var i = 1; i <= steps; i++)
        {
            var point = Vector2.Lerp(start, end, (float)i / steps);
            if (CellAt(point) is not { } cell || !IsWalkable(cell)
                || CellAt(point + side) is not { } left || !IsWalkable(left)
                || CellAt(point - side) is not { } right || !IsWalkable(right)
                || MathF.Abs(grid.Heights[cell] - height) > grid.CellSize * MaxSlope
                || InTrap(point))
            {
                return false;
            }

            height = grid.Heights[cell];
        }

        return true;
    }
}

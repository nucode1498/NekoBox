using System.Numerics;
using Xunit;

namespace NekoBox.Server.Tests;

public class SafePathTests
{
    private const float Cell = 0.5f;

    /// <summary>A flat floor from 0 to the size on both axes, except where there is a wall.</summary>
    private static WalkGrid Floor(int size, Func<float, float, bool>? wall = null)
    {
        var cells = (int)(size / Cell);
        var heights = new float[cells * cells];
        for (var i = 0; i < heights.Length; i++)
        {
            var x = ((i % cells) + 0.5f) * Cell;
            var z = ((i / cells) + 0.5f) * Cell;
            heights[i] = wall?.Invoke(x, z) == true ? float.NaN : 0;
        }

        return new WalkGrid(Vector2.Zero, cells, Cell, heights);
    }

    private static Vector3 At(float x, float z) => new(x, 0, z);

    /// <summary>The closest the path comes to the area, measured every 5 cm.</summary>
    private static float Closest(AggroArea area, Vector3 from, IEnumerable<Vector3> path)
    {
        var closest = float.MaxValue;
        foreach (var to in path)
        {
            var steps = Math.Max(1, (int)(Vector3.Distance(from, to) / 0.05f));
            for (var i = 0; i <= steps; i++)
            {
                closest = Math.Min(closest, area.Distance(AggroArea.Flat(Vector3.Lerp(from, to, (float)i / steps))));
            }

            from = to;
        }

        return closest;
    }

    [Fact]
    public void MeasuresACircleFromItsEdge()
    {
        var area = new AggroArea(new Vector2(10, 10), 5);

        Assert.Equal(3, area.Distance(new Vector2(18, 10)), 3);
        Assert.Equal(-5, area.Distance(new Vector2(10, 10)), 3);
    }

    [Theory]
    [InlineData(0, 0, 12, 2)] // Ahead, past the end.
    [InlineData(0, 0, 9, -1)] // Ahead, inside.
    [InlineData(0, 0, -3, 3)] // Behind.
    [InlineData(0, 4, 0, 2.828f)] // Beside.
    [InlineData(MathF.PI / 2, 12, 0, 2)] // Turned towards +X.
    [InlineData(MathF.PI, 0, -12, 2)] // Turned towards -Z.
    public void MeasuresASightConeFromItsEdge(float facing, float x, float z, float expected)
    {
        Assert.Equal(expected, new AggroArea(Vector2.Zero, 10, facing).Distance(new Vector2(x, z)), 2);
    }

    [Fact]
    public void NoticesALineThatPassesTooClose()
    {
        var area = new AggroArea(new Vector2(0, 0), 5);

        Assert.True(area.Crosses(new Vector2(-50, 6.4f), new Vector2(50, 6.4f), 1.5f));
        Assert.False(area.Crosses(new Vector2(-50, 6.6f), new Vector2(50, 6.6f), 1.5f));
    }

    [Fact]
    public void GoesAroundMoreMobsThanMappingTheRealmWould()
    {
        var mobs = Enumerable.Range(0, 6).Select(i => new AggroArea(new Vector2(20 + (i * 18), i % 2 == 0 ? 18 : 30), 10)).ToArray();

        var route = SafePath.Find(Floor(140), At(2, 24), At(130, 24), mobs, []);

        Assert.True(route!.ReachesGoal);
        Assert.Equal(At(130, 24), route.Path[^1]);
        Assert.All(mobs, mob => Assert.True(Closest(mob, At(2, 24), route.Path) >= SafePath.Margin));
    }

    [Fact]
    public void PassesBehindAMobThatLooksAway()
    {
        // In a corridor 8 wide, so there is no going around the circle the mob stands in.
        var grid = Floor(40, (_, z) => z is < 16 or > 24);
        var mob = new Vector2(20, 24);

        Assert.Null(SafePath.Find(grid, At(2, 20), At(38, 20), [new AggroArea(mob, 10)], []));
        Assert.Null(SafePath.Find(grid, At(2, 20), At(38, 20), [new AggroArea(mob, 10, MathF.PI)], []));
        Assert.True(SafePath.Find(grid, At(2, 20), At(38, 20), [new AggroArea(mob, 10, 0)], [])!.ReachesGoal);
    }

    [Fact]
    public void DoesNotGoToAGoalInsideAnArea()
    {
        Assert.Null(SafePath.Find(Floor(60), At(5, 30), At(40, 30), [new AggroArea(new Vector2(40, 30), 10)], []));
    }

    [Fact]
    public void LeavesAnAreaTheShortestWayFirst()
    {
        var area = new AggroArea(new Vector2(30, 30), 10);

        var route = SafePath.Find(Floor(60), At(22, 30), At(55, 30), [area], []);

        Assert.True(route!.ReachesGoal);
        // Straight out on the near side, and never back in.
        Assert.Equal(30, route.Path[0].Z, 0);
        Assert.InRange(route.Path[0].X, 18, 19.5f);
        Assert.True(Closest(area, route.Path[0], route.Path.Skip(1)) >= SafePath.Margin);
    }

    [Fact]
    public void OnlyLeavesTheAreaWhenTheWayOnIsBlocked()
    {
        var grid = Floor(60, (_, z) => z is < 26 or > 34);

        var route = SafePath.Find(grid, At(22, 30), At(55, 30), [new AggroArea(new Vector2(30, 30), 10)], []);

        Assert.False(route!.ReachesGoal);
        Assert.InRange(route.Path[^1].X, 18, 19.5f);
    }

    [Fact]
    public void OnlyLeavesTheAreaWithoutAGoal()
    {
        AggroArea[] mobs = [new(new Vector2(30, 30), 10)];

        var route = SafePath.Find(Floor(60), At(22, 30), null, mobs, []);

        Assert.False(route!.ReachesGoal);
        Assert.InRange(route.Path[^1].X, 18, 19.5f);
        Assert.Null(SafePath.Find(Floor(60), At(5, 30), null, mobs, []));
    }

    [Fact]
    public void GoesThroughTheDoorway()
    {
        var grid = Floor(40, (x, z) => x is > 19 and < 21 && z is < 30 or > 34);

        var path = SafePath.Find(grid, At(5, 5), At(35, 5), [], [])!.Path;

        Assert.Contains(path, point => point.Z > 29);
    }

    [Fact]
    public void GoesAroundATrapUnlessItIsTheOnlyWay()
    {
        var trap = new AggroArea(new Vector2(20, 20), 2);
        var around = SafePath.Find(Floor(40), At(5, 20), At(35, 20), [], [At(20, 20)])!.Path;
        var through = SafePath.Find(Floor(40, (_, z) => z is < 19 or > 21), At(5, 20), At(35, 20), [], [At(20, 20)]);

        Assert.True(Closest(trap, At(5, 20), around) > -0.5f);
        Assert.True(through!.ReachesGoal);
    }

    [Fact]
    public void DoesNotClimbALedge()
    {
        var grid = Floor(40);
        for (var i = 0; i < grid.Heights.Length; i++)
        {
            grid.Heights[i] = i % grid.Size < grid.Size / 2 ? 0 : 3;
        }

        Assert.Null(SafePath.Find(grid, At(5, 20), new Vector3(35, 3, 20), [], []));
    }
}

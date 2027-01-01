using System.Numerics;
using Xunit;

namespace NekoBox.Server.Tests;

public class TrapRoomsTests
{
    private static Vector3 At(float x, float z = 0) => new(x, 0, z);

    [Fact]
    public void ChainsThroughARoomAndStopsAtTheGap()
    {
        Vector3[] traps = [At(0), At(12), At(24), At(24, 10), At(50), At(60)];

        var room = TrapRooms.RoomAt(traps, At(1));

        Assert.Equal([At(0), At(12), At(24), At(24, 10)], room.OrderBy(t => t.X).ThenBy(t => t.Z));
    }

    [Fact]
    public void SplitsRoomsJoinedByTrapsBetweenThem()
    {
        Vector3[] traps = [At(0), At(10), At(20), At(33), At(46), At(56), At(66)];

        Assert.Equal([At(0), At(10), At(20)], TrapRooms.RoomAt(traps, At(1)).OrderBy(t => t.X));
        Assert.Equal([At(33)], TrapRooms.RoomAt(traps, At(33)));
        Assert.Equal([At(46), At(56), At(66)], TrapRooms.RoomAt(traps, At(65)).OrderBy(t => t.X));
    }

    [Fact]
    public void FallsBackToTheNearestAloneWhenNothingSeparatesTheRooms()
    {
        var traps = Enumerable.Range(0, 30).Select(i => At(i * 5)).ToArray();

        Assert.Equal([At(50)], TrapRooms.RoomAt(traps, At(51)));
    }

    [Fact]
    public void FindsNothingAwayFromAnyTrap()
    {
        Assert.Empty(TrapRooms.RoomAt([At(0)], At(16)));
        Assert.Empty(TrapRooms.RoomAt([], At(0)));
    }

    [Fact]
    public void IgnoresHeight()
    {
        Vector3[] traps = [new(0, 0, 0), new(5, 40, 0)];

        Assert.Equal(2, TrapRooms.RoomAt(traps, new Vector3(0, -40, 0)).Count);
    }
}

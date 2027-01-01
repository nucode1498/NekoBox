using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace NekoBox;

/// <summary>
/// Works out which possible trap positions share a room. Nothing says so directly, but positions within a room are close
/// together and rooms are apart. Free of Dalamud types, because the tests compile it.
/// </summary>
public static class TrapRooms
{
    /// <summary>How far apart neighbouring positions in a room can be.</summary>
    private const float LinkDistance = 15f;

    /// <summary>How much to shorten that by at a time when it joins several rooms.</summary>
    private const float LinkStep = 1f;

    /// <summary>No room is wider than this. The widest groups in recorded trap data are about 34 yalms.</summary>
    private const float MaxRoomSize = 36f;

    /// <summary>
    /// Every position in the same room as the one nearest to <paramref name="point"/>. Empty when none is close by.
    /// Heaven-on-High also has traps between its rooms, which can join them into one group. Such a group is split at its widest gaps.
    /// </summary>
    public static List<Vector3> RoomAt(IReadOnlyList<Vector3> traps, Vector3 point)
    {
        if (traps.Count == 0)
        {
            return [];
        }

        var nearest = traps.MinBy(trap => Distance(trap, point));
        if (Distance(nearest, point) > LinkDistance)
        {
            return [];
        }

        for (var link = LinkDistance; link > 0; link -= LinkStep)
        {
            var room = Chain(traps, nearest, link);
            if (Size(room) <= MaxRoomSize)
            {
                return room;
            }
        }

        return [nearest];
    }

    /// <summary>Ignores height, as the circles do.</summary>
    public static float Distance(Vector3 a, Vector3 b) => Vector2.Distance(new Vector2(a.X, a.Z), new Vector2(b.X, b.Z));

    private static List<Vector3> Chain(IReadOnlyList<Vector3> traps, Vector3 start, float link)
    {
        var room = new List<Vector3> { start };
        var left = traps.Where(trap => trap != start).ToList();
        for (var i = 0; i < room.Count; i++)
        {
            var from = room[i];
            room.AddRange(left.Where(trap => Distance(trap, from) <= link));
            left.RemoveAll(trap => Distance(trap, from) <= link);
        }

        return room;
    }

    private static float Size(List<Vector3> room) =>
        Math.Max(room.Max(trap => trap.X) - room.Min(trap => trap.X), room.Max(trap => trap.Z) - room.Min(trap => trap.Z));
}

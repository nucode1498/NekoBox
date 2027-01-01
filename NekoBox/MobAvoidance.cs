using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Control;

namespace NekoBox;

/// <summary>
/// In a deep dungeon, keeps MappingTheRealm's movement out of the sight and proximity areas Palantir draws around mobs that
/// are not fighting, and walks instead of running near sound-aggro mobs. It watches whatever route is being followed, whoever
/// started it. One that would enter an area is replaced with a path around it, or stopped until there is one.
/// </summary>
public sealed class MobAvoidance : IDisposable
{
    private const int TickMs = 100;

    /// <summary>How long to wait before looking again for a way through.</summary>
    private const int BlockedRetryMs = 500;
    private const int FailureRetryMs = 3000;
    private const int StopRetryMs = 1000;

    /// <summary>How far mobs notice players, from the edge of their hitbox. The same as Palantir draws.</summary>
    private const float AggroRange = 10f;

    /// <summary>Slow down this far before the sound area, since it takes a moment.</summary>
    private const float WalkMargin = 1f;

    private const float CellSize = 0.5f;

    /// <summary>MappingTheRealm allows this many cells from the centre of a grid to its edge.</summary>
    private const int MaxCells = 512;

    /// <summary>How far past the start and goal a detour may go.</summary>
    private const float DetourRoom = 40f;

    /// <summary>A grid this old is replaced, in case a door has closed unannounced.</summary>
    private const int GridLifeMs = 5000;

    private const float SamePlace = 0.3f;
    private const float ArrivedDistance = 1f;

    /// <summary>Moving further than this while waiting means the player has taken over.</summary>
    private const float TakeoverDistance = 1.5f;

    private readonly Configuration configuration;
    private readonly TrapAvoidance traps;
    private readonly ICallGateSubscriber<List<Vector3>, bool, object> moveAlong;
    private readonly ICallGateSubscriber<List<Vector3>> waypoints;
    private readonly ICallGateSubscriber<bool> isMoving;
    private readonly ICallGateSubscriber<object> stop;
    private readonly ICallGateSubscriber<bool> isTravelling;
    private readonly ICallGateSubscriber<Vector3, float, float, float, CancellationToken, Task<(Vector2, int, float[])?>> getGrid;
    private readonly ICallGateSubscriber<uint, Vector2, Vector2, object> groundChanged;

    private Dictionary<uint, MobAggro> known = [];
    private long knownRetryAt;
    private bool warned;

    /// <summary>The areas never to enter, and those to walk in.</summary>
    private readonly List<AggroArea> avoided = [];
    private readonly List<AggroArea> heard = [];

    /// <summary>Where the route we took over was going. Null while routes are left alone.</summary>
    private Vector3? goal;

    /// <summary>There is nowhere to go, only an area to get out of.</summary>
    private bool steppingAway;

    /// <summary>The path we sent: where it ends, and the goal it was for.</summary>
    private Vector3? sentEnd;
    private Vector3? sentGoal;
    private bool wasMoving;

    /// <summary>Where the character stands while there is no way through.</summary>
    private Vector3? waitingAt;
    private bool announced;

    private Task<Plan>? planning;
    private Grid? grid;
    private volatile bool gridOutdated;
    private uint territory;
    private byte? walkedBefore;
    private long nextTickAt;
    private long nextPlanAt;
    private long travelStopAt;

    private sealed record Grid(WalkGrid Cells, long TakenAt);

    private sealed record Plan(Vector3 Goal, Grid? Grid, SafeRoute? Route);

    public MobAvoidance(Configuration configuration, TrapAvoidance traps)
    {
        this.configuration = configuration;
        this.traps = traps;
        var plugin = Plugin.PluginInterface;
        moveAlong = plugin.GetIpcSubscriber<List<Vector3>, bool, object>("vnavmesh.Path.MoveTo");
        waypoints = plugin.GetIpcSubscriber<List<Vector3>>("vnavmesh.Path.ListWaypoints");
        isMoving = plugin.GetIpcSubscriber<bool>("vnavmesh.Path.IsRunning");
        stop = plugin.GetIpcSubscriber<object>("vnavmesh.Path.Stop");
        isTravelling = plugin.GetIpcSubscriber<bool>("MappingTheRealm.IsPathing");
        getGrid = plugin.GetIpcSubscriber<Vector3, float, float, float, CancellationToken, Task<(Vector2, int, float[])?>>("MappingTheRealm.GetWalkableGrid");
        groundChanged = plugin.GetIpcSubscriber<uint, Vector2, Vector2, object>("MappingTheRealm.GroundChanged");
        groundChanged.Subscribe(OnGroundChanged);
        Plugin.Framework.Update += OnUpdate;
    }

    public void Dispose()
    {
        Plugin.Framework.Update -= OnUpdate;
        groundChanged.Unsubscribe(OnGroundChanged);
        if (goal is not null)
        {
            try
            {
                StopMoving();
            }
            catch (Exception ex)
            {
                Plugin.Log.Warning(ex, "Could not stop moving.");
            }
        }

        RestoreWalking();
    }

    /// <summary>Follows a path if it is safe. If not, this finds another way there, without first setting off on it.</summary>
    public void Follow(List<Vector3> path, bool flying)
    {
        if (flying || path.Count == 0 || avoided.Count == 0 || Plugin.ObjectTable.LocalPlayer is not { } player
            || IsSafe(player.Position, path))
        {
            Forget();
            moveAlong.InvokeAction(path, flying);
            return;
        }

        TakeOver(path[^1]);
        if (IsMoving && !IsOurs(waypoints.InvokeFunc()))
        {
            StopMoving();
        }
    }

    /// <summary>
    /// Gets a character that is standing still out of an area that has reached it. True while that takes. Call it every tick.
    /// </summary>
    public bool StepAway(Vector3 position)
    {
        if (steppingAway)
        {
            return true;
        }

        // In a fight or a cast, moving could do more harm than good.
        if (!IsInside(position) || IsMoving || Plugin.Condition[ConditionFlag.InCombat] || Plugin.Condition[ConditionFlag.Casting])
        {
            return false;
        }

        TakeOver(position);
        steppingAway = true;
        return true;
    }

    /// <summary>Gives up on a route that was taken over. The caller stops the movement itself.</summary>
    public void Forget()
    {
        goal = null;
        steppingAway = false;
        sentEnd = null;
        sentGoal = null;
        waitingAt = null;
        wasMoving = false;
        announced = false;
    }

    private void OnGroundChanged(uint changed, Vector2 min, Vector2 max) => gridOutdated = true;

    private void OnUpdate(IFramework framework)
    {
        var now = Environment.TickCount64;
        if (now < nextTickAt)
        {
            return;
        }

        nextTickAt = now + TickMs;
        try
        {
            Update(now);
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "Could not keep away from mobs.");
            nextTickAt = now + FailureRetryMs;
            RestoreWalking();
        }
    }

    private void Update(long now)
    {
        if (!configuration.AvoidMobs || !Plugin.Condition[ConditionFlag.InDeepDungeon]
            || Plugin.Condition[ConditionFlag.BetweenAreas] || Plugin.ObjectTable.LocalPlayer is not { } player
            || player.IsDead || !LoadMobs(now))
        {
            avoided.Clear();
            heard.Clear();
            RestoreWalking();
            Forget();
            grid = null;
            return;
        }

        if (territory != Plugin.ClientState.TerritoryType)
        {
            territory = Plugin.ClientState.TerritoryType;
            grid = null;
        }

        FindMobs();
        // Also in a fight, where running would bring these mobs into it.
        SetWalking(heard.Any(area => area.Distance(AggroArea.Flat(player.Position)) < WalkMargin));

        if (moveAlong.HasAction && waypoints.HasFunction && getGrid.HasFunction)
        {
            Supervise(player.Position, now);
        }
        else
        {
            Forget();
        }
    }

    private bool LoadMobs(long now)
    {
        if (known.Count > 0)
        {
            return true;
        }

        if (now < knownRetryAt)
        {
            return false;
        }

        knownRetryAt = now + FailureRetryMs;
        if (!Plugin.PluginInterface.InstalledPlugins.Any(plugin => plugin is { InternalName: "Palantir", IsLoaded: true }))
        {
            return false;
        }

        try
        {
            known = PalantirMobs.Read();
        }
        catch (Exception ex)
        {
            if (!warned)
            {
                warned = true;
                Plugin.Log.Warning(ex, "Could not read Palantir's mobs.");
                Plugin.PrintEcho("Cannot avoid mobs: this version of Palantir keeps its list of mobs differently.");
            }
        }

        return known.Count > 0;
    }

    private unsafe void FindMobs()
    {
        avoided.Clear();
        heard.Clear();
        foreach (var mob in Plugin.ObjectTable.OfType<IBattleNpc>())
        {
            if (!mob.IsTargetable || mob.IsDead || !known.TryGetValue(mob.NameId, out var aggro)
                || ((Character*)mob.Address)->InCombat)
            {
                continue;
            }

            var type = aggro.In(territory);
            var area = new AggroArea(
                AggroArea.Flat(mob.Position), mob.HitboxRadius + AggroRange, type == AggroType.Sight ? mob.Rotation : null);
            (type == AggroType.Sound ? heard : avoided).Add(area);
        }
    }

    private bool IsMoving => isMoving.InvokeFunc();

    private bool IsSafe(Vector3 position, IEnumerable<Vector3> path) =>
        !AggroArea.AnyCrossed(avoided, position, path, SafePath.Margin);

    private bool IsInside(Vector3 position) =>
        avoided.Any(area => area.Distance(AggroArea.Flat(position)) < SafePath.Margin);

    private bool IsOurs(List<Vector3> path) =>
        sentEnd is { } end && path.Count > 0 && Vector3.Distance(path[^1], end) < SamePlace;

    private void TakeOver(Vector3 destination)
    {
        goal = destination;
        steppingAway = false;
        nextPlanAt = 0;
        waitingAt = null;
    }

    private void Supervise(Vector3 position, long now)
    {
        var moving = IsMoving;
        var path = moving ? waypoints.InvokeFunc() : [];
        var ours = IsOurs(path);
        var safe = IsSafe(position, path);
        if (moving && !ours && path.Count > 0)
        {
            if (safe)
            {
                // Somebody else's route replaces the one we were dealing with.
                Forget();
                return;
            }

            TakeOver(path[^1]);
            sentEnd = null;
            StopMoving();
            moving = false;
        }

        if (goal is not { } destination)
        {
            return;
        }

        if (!moving && HasEnded(position, destination))
        {
            Forget();
            return;
        }

        var inside = IsInside(position);
        if (moving && !safe && !inside)
        {
            // Something has turned or moved into the way.
            StopMoving();
            moving = false;
        }

        wasMoving = moving;
        UsePlan(position, destination, now);
        var onTheWay = wasMoving && !inside && sentGoal is { } target && Vector3.Distance(target, destination) < SamePlace;
        if (!onTheWay && planning is null && now >= nextPlanAt)
        {
            StartPlan(position, destination, now);
        }
    }

    /// <summary>Whether the route we took over is done with, either by arriving or because somebody stopped it.</summary>
    private bool HasEnded(Vector3 position, Vector3 destination)
    {
        if (steppingAway)
        {
            return !IsInside(position);
        }

        if (Vector3.Distance(position, destination) <= ArrivedDistance)
        {
            return true;
        }

        if (wasMoving && sentEnd is { } end && Vector3.Distance(position, end) > ArrivedDistance)
        {
            // We did not stop it, so it was the player or another plugin.
            return true;
        }

        if (waitingAt is not { } place)
        {
            waitingAt = position;
            return false;
        }

        return Vector3.Distance(position, place) > TakeoverDistance;
    }

    private void UsePlan(Vector3 position, Vector3 destination, long now)
    {
        if (planning is not { IsCompleted: true } done)
        {
            return;
        }

        planning = null;
        if (!done.IsCompletedSuccessfully)
        {
            Plugin.Log.Warning(done.Exception, "Could not plan a way around the mobs.");
            nextPlanAt = now + FailureRetryMs;
            return;
        }

        var plan = done.Result;
        grid = plan.Grid;
        if (Vector3.Distance(plan.Goal, destination) >= SamePlace)
        {
            return;
        }

        if (plan.Route is not { } route)
        {
            Wait(now);
            return;
        }

        if (isTravelling.HasFunction && isTravelling.InvokeFunc())
        {
            // It takes no other movement until its own has ended.
            StopMoving();
            return;
        }

        // The mobs have moved on since. Only the way out of an area may be unsafe, and that is short.
        if (!IsInside(position) && !IsSafe(position, route.Path))
        {
            return;
        }

        moveAlong.InvokeAction(route.Path, false);
        sentEnd = route.Path[^1];
        sentGoal = destination;
        waitingAt = null;
        wasMoving = true;
        if (route.ReachesGoal)
        {
            announced = false;
        }
        else
        {
            Announce();
        }
    }

    private void Wait(long now)
    {
        if (wasMoving)
        {
            StopMoving();
            wasMoving = false;
        }

        nextPlanAt = now + BlockedRetryMs;
        Announce();
    }

    private void Announce()
    {
        if (!announced && !steppingAway)
        {
            announced = true;
            Plugin.PrintEcho("Waiting for mobs to clear the way. Move your character to cancel.");
        }
    }

    private void StartPlan(Vector3 position, Vector3 destination, long now)
    {
        var usable = grid is { } current && !gridOutdated && now - current.TakenAt < GridLifeMs
            && Covers(current.Cells, position) && Covers(current.Cells, destination) ? grid : null;
        gridOutdated = false;
        Task<(Vector2, int, float[])?>? sampling = null;
        var radius = Vector3.Distance(position, destination) + DetourRoom;
        var cellSize = Math.Max(CellSize, radius / (MaxCells - 1));
        if (usable is null)
        {
            sampling = getGrid.InvokeFunc(position, radius, cellSize, 0f, CancellationToken.None);
        }

        var mobs = avoided.ToArray();
        var possibleTraps = traps.Avoided.ToArray();
        Vector3? target = steppingAway ? null : destination;
        planning = Task.Run(async () =>
        {
            if (sampling is not null && await sampling is var (origin, size, heights))
            {
                usable = new Grid(new WalkGrid(origin, size, cellSize, heights), now);
            }

            return new Plan(destination, usable,
                usable is null ? null : SafePath.Find(usable.Cells, position, target, mobs, possibleTraps));
        });
    }

    /// <summary>Whether a place is in the grid, with some room around it.</summary>
    private static bool Covers(WalkGrid cells, Vector3 place)
    {
        var local = AggroArea.Flat(place) - cells.Origin;
        var width = cells.Size * cells.CellSize;
        const float Room = DetourRoom / 2;
        return local.X > Room && local.Y > Room && local.X < width - Room && local.Y < width - Room;
    }

    private void StopMoving()
    {
        if (isTravelling.HasFunction && isTravelling.InvokeFunc())
        {
            var now = Environment.TickCount64;
            if (now >= travelStopAt)
            {
                travelStopAt = now + StopRetryMs;
                Plugin.CommandManager.ProcessCommand("/mtr stop");
            }
        }
        else if (IsMoving)
        {
            stop.InvokeAction();
        }

        wasMoving = false;
    }

    private unsafe void SetWalking(bool walk)
    {
        if (!walk)
        {
            RestoreWalking();
            return;
        }

        var control = Control.Instance();
        if (control != null)
        {
            walkedBefore ??= control->IsWalking ? (byte)1 : (byte)0;
            control->IsWalking = true;
        }
    }

    private unsafe void RestoreWalking()
    {
        if (walkedBefore is not { } before)
        {
            return;
        }

        walkedBefore = null;
        var control = Control.Instance();
        if (control != null)
        {
            control->IsWalking = before == 1;
        }
    }
}

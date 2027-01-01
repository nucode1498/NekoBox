using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Game.Chat;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Hooking;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.Game.InstanceContent;
using FFXIVClientStructs.FFXIV.Client.Game.Object;

namespace NekoBox;

/// <summary>
/// In a deep dungeon, has MappingTheRealm route around the possible traps Palantir knows of. This affects every route it plans,
/// not only auto-follow's. Only nearby traps are given to it, because it gives up on a detour that has to round more than four.
/// </summary>
public sealed unsafe class TrapAvoidance : IDisposable
{
    public const float MinRange = 15f;
    public const float MaxRange = 100f;

    private const int TickMs = 500;
    private const int RetryMs = 10000;

    /// <summary>How far to walk before the circles are moved along.</summary>
    private const float RefreshDistance = 10f;

    /// <summary>A little more than the circles Palantir draws.</summary>
    private const float TrapRadius = 2f;

    /// <summary>
    /// The detour, in yalms, that avoiding one trap is worth. Zero would forbid crossing any, which leaves the character
    /// stuck when it stands in a circle or a doorway is covered.
    /// </summary>
    private const float TrapCost = 100f;

    private const byte GroundOnly = 1;

    /// <summary>How long after a floor starts the character may still be on its way to the first room.</summary>
    private const int ArrivalMs = 10000;

    /// <summary>Moving further than this between two ticks is a teleport.</summary>
    private const float TeleportDistance = 30f;

    // Log messages.
    private const uint SafetyUsed = 7255;
    private const uint SightUsed = 7256;
    private const uint IncenseUsed = 11251;
    private const uint MazerootIncense = 4;

    /// <summary>The actions traps use when stepped on.</summary>
    private static readonly HashSet<uint> TrapActions = [6275, 6276, 6277, 6278, 6279, 11287, 32375, 44038];

    /// <summary>The objects that show where a trap is, once revealed.</summary>
    private static readonly HashSet<uint> TrapObjects =
        [2007182, 2007183, 2007184, 2007185, 2007186, 2009504, 2013284, 2014939];

    private readonly Configuration configuration;
    private readonly ICallGateSubscriber<ushort, List<Vector3>> getTraps;
    private readonly ICallGateSubscriber<List<Vector3>, object> trapsUpdated;
    private readonly ICallGateSubscriber<uint, Vector2[], float, byte, float, Task<string>> addArea;
    private readonly ICallGateSubscriber<string, Task<bool>> removeArea;
    private readonly Hook<ActionEffectHandler.Delegates.Receive>? actionHook;

    /// <summary>What MappingTheRealm has been given, and the id it is giving each.</summary>
    private readonly Dictionary<Vector3, Task<string>> circles = [];

    /// <summary>Possible traps ruled out on this floor.</summary>
    private readonly HashSet<Vector3> cleared = [];
    private readonly List<Vector3> triggered = [];

    private List<Vector3> traps = [];
    private Task<List<Vector3>>? loading;
    private uint loadedTerritory;

    /// <summary>Set from Palantir's own thread when it has learned of more traps.</summary>
    private volatile bool outdated;
    private long nextTickAt;
    private long retryAt;
    private byte floor;

    /// <summary>Sight or Safety was used, so the only traps left are the ones in view.</summary>
    private bool revealed;
    private bool changed;
    private Vector3 centre;
    private Vector3 lastPosition;

    private bool awaitingStart;
    private long startUntil;
    private List<Vector3> startRoom = [];

    /// <summary>Goes up when the circles change, which existing paths take no notice of.</summary>
    public int Version { get; private set; }

    /// <summary>The possible traps being avoided.</summary>
    public IReadOnlyCollection<Vector3> Avoided => circles.Keys;

    public TrapAvoidance(Configuration configuration)
    {
        this.configuration = configuration;
        var plugin = Plugin.PluginInterface;
        getTraps = plugin.GetIpcSubscriber<ushort, List<Vector3>>("Palantir.GetTraps");
        trapsUpdated = plugin.GetIpcSubscriber<List<Vector3>, object>("Palantir.WatchTraps");
        addArea = plugin.GetIpcSubscriber<uint, Vector2[], float, byte, float, Task<string>>("MappingTheRealm.AddAvoidanceArea");
        removeArea = plugin.GetIpcSubscriber<string, Task<bool>>("MappingTheRealm.RemoveAvoidanceArea");
        trapsUpdated.Subscribe(OnTrapsUpdated);

        try
        {
            // Nothing else says where a trap was triggered.
            actionHook = Plugin.GameInterop.HookFromAddress<ActionEffectHandler.Delegates.Receive>(
                ActionEffectHandler.Addresses.Receive.Value, OnAction);
            actionHook.Enable();
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "Triggered traps will not be noticed.");
        }

        Plugin.ChatGui.LogMessage += OnLogMessage;
        Plugin.Framework.Update += OnUpdate;
    }

    public void Dispose()
    {
        Plugin.Framework.Update -= OnUpdate;
        Plugin.ChatGui.LogMessage -= OnLogMessage;
        actionHook?.Dispose();
        trapsUpdated.Unsubscribe(OnTrapsUpdated);
        RemoveCircles();
    }

    private void OnTrapsUpdated(List<Vector3> positions) => outdated = true;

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
            Plugin.Log.Warning(ex, "Could not update the traps to avoid.");
            nextTickAt = now + RetryMs;
        }
    }

    private void Update(long now)
    {
        if (!addArea.HasFunction)
        {
            // It forgets the circles when it unloads.
            circles.Clear();
        }

        var dungeon = Plugin.Condition[ConditionFlag.InDeepDungeon]
            ? EventFramework.Instance()->GetInstanceContentDeepDungeon()
            : null;
        if (!configuration.AvoidTraps || dungeon == null || !addArea.HasFunction || !getTraps.HasFunction)
        {
            RemoveCircles();
            floor = 0;
            return;
        }

        if (dungeon->Floor != floor)
        {
            floor = dungeon->Floor;
            StartFloor(now);
        }

        if (Plugin.Condition[ConditionFlag.BetweenAreas] || Plugin.ObjectTable.LocalPlayer is not { } player)
        {
            startUntil = now + ArrivalMs;
            return;
        }

        LoadTraps(now);
        ClearStartRoom(dungeon, player.Position, player.EntityId, now);

        // Revealed traps only appear once close enough, so look for more each time.
        if (changed || revealed || TrapRooms.Distance(centre, player.Position) >= RefreshDistance)
        {
            changed = false;
            centre = player.Position;
            SetCircles(TrapsAround(centre));
        }
    }

    private void StartFloor(long now)
    {
        cleared.Clear();
        triggered.Clear();
        startRoom = [];
        revealed = false;
        awaitingStart = true;
        startUntil = now + ArrivalMs;
        changed = true;
    }

    private void LoadTraps(long now)
    {
        var territory = Plugin.ClientState.TerritoryType;
        if (loading is { IsCompleted: true } done)
        {
            loading = null;
            if (done.IsCompletedSuccessfully)
            {
                traps = done.Result.Distinct().ToList();
                foreach (var position in triggered)
                {
                    cleared.UnionWith(TrapRooms.RoomAt(traps, position));
                }

                changed = true;
            }
            else
            {
                Plugin.Log.Warning(done.Exception, "Palantir did not give its traps.");
                loadedTerritory = 0;
                retryAt = now + RetryMs;
            }
        }

        if (loading is not null || now < retryAt || (loadedTerritory == territory && !outdated))
        {
            return;
        }

        if (loadedTerritory != territory)
        {
            traps = [];
            changed = true;
        }

        outdated = false;
        loadedTerritory = territory;
        // Palantir reads its database during the call, so keep that off the framework thread.
        loading = Task.Run(() => getTraps.InvokeFunc((ushort)territory));
    }

    /// <summary>The room a floor starts in never has a trap.</summary>
    private void ClearStartRoom(InstanceContentDeepDungeon* dungeon, Vector3 position, uint entityId, long now)
    {
        var teleported = TrapRooms.Distance(lastPosition, position) > TeleportDistance;
        lastPosition = position;
        if (now >= startUntil)
        {
            return;
        }

        if (teleported && !awaitingStart)
        {
            // The floor changed before the character was moved, so that was a room of the last floor.
            cleared.ExceptWith(startRoom);
            startRoom = [];
            awaitingStart = true;
            changed = true;
        }

        if (!awaitingStart || traps.Count == 0 || !IsInStartRoom(dungeon, entityId))
        {
            return;
        }

        awaitingStart = false;
        startRoom = TrapRooms.RoomAt(traps, position);
        cleared.UnionWith(startRoom);
        changed = true;
    }

    private static bool IsInStartRoom(InstanceContentDeepDungeon* dungeon, uint entityId)
    {
        foreach (var member in dungeon->Party)
        {
            if (member.EntityId == entityId)
            {
                return member.RoomIndex >= 0 && member.RoomIndex < dungeon->MapData.Length
                    && dungeon->MapData[member.RoomIndex].HasFlag(InstanceContentDeepDungeon.RoomFlags.Home);
            }
        }

        return false;
    }

    private HashSet<Vector3> TrapsAround(Vector3 position)
    {
        var known = revealed
            ? Plugin.ObjectTable.Where(o => TrapObjects.Contains(o.BaseId)).Select(o => o.Position)
                .Where(trap => !triggered.Any(old => TrapRooms.Distance(old, trap) < TrapRadius))
            : traps.Where(trap => !cleared.Contains(trap));
        return known.Where(trap => TrapRooms.Distance(trap, position) <= configuration.TrapRange).ToHashSet();
    }

    private void SetCircles(HashSet<Vector3> wanted)
    {
        var unwanted = circles.Keys.Where(trap => !wanted.Contains(trap)).ToList();
        var missing = wanted.Where(trap => !circles.ContainsKey(trap)).ToList();
        if (unwanted.Count == 0 && missing.Count == 0)
        {
            return;
        }

        Version++;
        foreach (var trap in unwanted)
        {
            circles.Remove(trap, out var id);
            Remove(id!);
        }

        foreach (var trap in missing)
        {
            circles[trap] = addArea.InvokeFunc(
                Plugin.ClientState.TerritoryType, [new Vector2(trap.X, trap.Z)], TrapRadius, GroundOnly, TrapCost);
        }
    }

    private void RemoveCircles()
    {
        if (circles.Count > 0)
        {
            SetCircles([]);
        }
    }

    private void Remove(Task<string> id)
    {
        // Normally the id is there already, as MappingTheRealm answers at once on the framework thread.
        if (id.IsCompletedSuccessfully)
        {
            RemoveNow(id.Result);
        }
        else
        {
            id.ContinueWith(added => RemoveNow(added.Result), TaskContinuationOptions.OnlyOnRanToCompletion);
        }
    }

    private void RemoveNow(string id)
    {
        try
        {
            removeArea.InvokeFunc(id);
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "Could not remove a trap circle.");
        }
    }

    private void OnLogMessage(ILogMessage message)
    {
        if (!Plugin.Condition[ConditionFlag.InDeepDungeon])
        {
            return;
        }

        if (message.LogMessageId is SafetyUsed or SightUsed
            || (message.LogMessageId == IncenseUsed && message.ParameterCount > 1 && message.Parameters[1].UIntValue == MazerootIncense))
        {
            revealed = true;
        }
    }

    private void OnAction(
        uint casterId, Character* caster, Vector3* position,
        ActionEffectHandler.Header* header, ActionEffectHandler.TargetEffects* effects, GameObjectId* targets)
    {
        try
        {
            if (header != null && TrapActions.Contains(header->ActionId) && Plugin.Condition[ConditionFlag.InDeepDungeon])
            {
                OnTriggered(caster, position);
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "Could not handle a triggered trap.");
        }

        actionHook!.Original(casterId, caster, position, header, effects, targets);
    }

    /// <summary>A room has one trap at most, so once it is triggered the rest of the room is safe.</summary>
    private void OnTriggered(Character* caster, Vector3* position)
    {
        var trap = caster != null ? (Vector3)caster->GameObject.Position : Vector3.Zero;
        if (trap == Vector3.Zero && position != null)
        {
            trap = *position;
        }

        if (trap == Vector3.Zero)
        {
            return;
        }

        triggered.Add(trap);
        var room = TrapRooms.RoomAt(traps, trap);
        cleared.UnionWith(room);
        changed = true;
        Plugin.Log.Debug($"Trap triggered. {room.Count} possible traps in that room ruled out.");
    }
}

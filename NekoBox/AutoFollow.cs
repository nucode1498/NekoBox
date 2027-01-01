using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Party;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Control.MoveControl;
using FFXIVClientStructs.FFXIV.Client.UI.Info;
using NekoBox.Lobby;

namespace NekoBox;

/// <summary>
/// Follows a party member using MappingTheRealm. Its paths are walked through the vnavmesh-named calls
/// it still answers, because those take a new path without stopping and its own routes stop first.
/// An enabled vnavmesh plugin answers them instead.
/// </summary>
public sealed partial class AutoFollow : IDisposable
{
    /// <summary>Paths cannot reliably end any closer than this.</summary>
    public const float MinDistance = 0.3f;
    public const float MaxDistance = 15f;

    /// <summary>Outside instances, following never gets closer than this.</summary>
    public const float OverworldMinDistance = 2f;

    private const int TickMs = 100;
    private const int FailureRetryMs = 3000;

    /// <summary>How far this character may drift from where a path left it before another is found.</summary>
    private const float DriftDistance = 0.5f;

    // General actions.
    private const uint Sprint = 4;
    private const uint MountRoulette = 9;
    private const uint Dismount = 23;

    /// <summary>Further behind than this, sprint to catch up.</summary>
    private const float SprintDistance = 15f;

    private const uint SprintStatus = 50;

    /// <summary>Further than this between two ticks counts as the target moving.</summary>
    private const float MovingDistance = 0.05f;

    /// <summary>How close to get before dismounting to join a player on foot.</summary>
    private const float DismountDistance = 3f;

    /// <summary>A target this far above a mounted follower is taken to be flying.</summary>
    private const float AirborneHeight = 3f;

    private const int MountRetryMs = 4000;
    private const int DismountRetryMs = 1000;

    /// <summary>The party list can be empty for a moment, such as while changing area.</summary>
    private const int PartyGraceMs = 5000;

    private readonly Configuration configuration;
    private readonly LobbyClient lobby;
    private readonly TrapAvoidance traps;
    private readonly MobAvoidance mobs;
    private readonly ICallGateSubscriber<Vector3, Vector3, float, CancellationToken, Task<Vector3[]>> findWalkingPath;
    private readonly ICallGateSubscriber<Vector3, Vector3, bool, CancellationToken, Task<Vector3[]>> findPath;
    private readonly ICallGateSubscriber<List<Vector3>, bool, object> moveAlong;
    private readonly ICallGateSubscriber<bool> isMoving;
    private readonly ICallGateSubscriber<object> stop;
    private readonly ICallGateSubscriber<bool> canFly;
    private readonly ICallGateSubscriber<bool> isTravelling;

    private string? targetName;
    private string? targetWorld;
    private Task<Vector3[]>? search;
    private Vector3 searchFrom;
    private bool searchFlying;
    private Vector3? goal;
    private Vector3? restingAt;
    private Vector3? lastSeenAt;
    private bool walking;
    private int trapVersion;
    private long nextTickAt;
    private long retryAt;
    private long mountRetryAt;
    private long dismountRetryAt;
    private string? lastFailure;
    private long missingSince;

    public AutoFollow(Configuration configuration, LobbyClient lobby, TrapAvoidance traps, MobAvoidance mobs)
    {
        this.configuration = configuration;
        this.lobby = lobby;
        this.traps = traps;
        this.mobs = mobs;
        var plugin = Plugin.PluginInterface;
        findWalkingPath = plugin.GetIpcSubscriber<Vector3, Vector3, float, CancellationToken, Task<Vector3[]>>("MappingTheRealm.CalculateWalkingPath");
        findPath = plugin.GetIpcSubscriber<Vector3, Vector3, bool, CancellationToken, Task<Vector3[]>>("MappingTheRealm.CalculatePath");
        moveAlong = plugin.GetIpcSubscriber<List<Vector3>, bool, object>("vnavmesh.Path.MoveTo");
        isMoving = plugin.GetIpcSubscriber<bool>("vnavmesh.Path.IsRunning");
        stop = plugin.GetIpcSubscriber<object>("vnavmesh.Path.Stop");
        canFly = plugin.GetIpcSubscriber<bool>("MappingTheRealm.CanFly");
        isTravelling = plugin.GetIpcSubscriber<bool>("MappingTheRealm.IsPathing");
        lobby.OnLocation += OnLocation;
        Plugin.Framework.Update += OnUpdate;
        Plugin.AddonLifecycle.RegisterListener(AddonEvent.PostSetup, "SelectYesno", OnYesNo);
    }

    public void Dispose()
    {
        lobby.OnLocation -= OnLocation;
        Plugin.Framework.Update -= OnUpdate;
        Plugin.AddonLifecycle.UnregisterListener(OnYesNo);
        Stop();
    }

    /// <summary>Takes "First Last" or "First Last@World". Call on the framework thread.</summary>
    public void Start(string target)
    {
        if (!findWalkingPath.HasFunction)
        {
            Plugin.ChatGui.PrintError("Auto-follow needs the MappingTheRealm plugin. Install and enable it first.", "NekoBox");
            return;
        }

        if (!moveAlong.HasAction)
        {
            Plugin.ChatGui.PrintError("MappingTheRealm is not accepting movement paths. Type /mtr vnavipc on, then try again.", "NekoBox");
            return;
        }

        if (InfoProxyCrossRealm.IsCrossRealmParty())
        {
            Plugin.ChatGui.PrintError("Auto-follow does not work in a cross-world party.", "NekoBox");
            return;
        }

        var parts = target.Split('@', 2);
        var name = parts[0].Trim();
        var world = parts.Length > 1 ? parts[1].Trim() : null;
        if (FindMember(name, world) is not { } member)
        {
            Plugin.ChatGui.PrintError($"{target} is not in your party. Auto-follow only follows party members.", "NekoBox");
            return;
        }

        Stop();
        targetName = member.Name.TextValue;
        targetWorld = member.World.Value.Name.ToString();
        Plugin.PrintEcho($"Following {targetName}.");
    }

    /// <summary>Returns false if nobody was being followed.</summary>
    public bool Stop()
    {
        if (targetName is null)
        {
            return false;
        }

        targetName = null;
        targetWorld = null;
        lastFailure = null;
        retryAt = 0;
        mountRetryAt = 0;
        dismountRetryAt = 0;
        lastSeenAt = null;
        missingSince = 0;
        ResetTravel();
        StopMoving();
        return true;
    }

    private void StopMoving()
    {
        // Leave alone any movement that following did not start.
        if (walking)
        {
            mobs.Forget();
            try
            {
                if (isMoving.InvokeFunc())
                {
                    stop.InvokeAction();
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.Warning(ex, "Could not stop moving.");
            }
        }

        walking = false;
        search = null;
        goal = null;
        restingAt = null;
    }

    internal static IPartyMember? FindMember(string name, string? world) =>
        Plugin.PartyList.FirstOrDefault(member =>
            member.EntityId != Plugin.ObjectTable.LocalPlayer?.EntityId
            && member.Name.TextValue.Equals(name, StringComparison.OrdinalIgnoreCase)
            && (world is null || (member.World.IsValid
                && member.World.Value.Name.ToString().Equals(world, StringComparison.OrdinalIgnoreCase))));

    /// <summary>Null when the member is not in sight.</summary>
    private static IPlayerCharacter? FindTarget(IPartyMember member) =>
        Plugin.ObjectTable.PlayerObjects
            .OfType<IPlayerCharacter>()
            .FirstOrDefault(player => player.EntityId == member.EntityId);

    private void OnUpdate(IFramework framework)
    {
        var now = Environment.TickCount64;
        if (targetName is null || now < nextTickAt)
        {
            return;
        }

        nextTickAt = now + TickMs;

        if (Plugin.ObjectTable.LocalPlayer is not { } player || Plugin.Condition[ConditionFlag.BetweenAreas])
        {
            StopMoving();
            OnZoning(now);
            missingSince = 0;
            return;
        }

        if (InfoProxyCrossRealm.IsCrossRealmParty() || FindMember(targetName, targetWorld) is not { } member)
        {
            StopMoving();
            missingSince = missingSince == 0 ? now : missingSince;
            if (now - missingSince >= PartyGraceMs)
            {
                Plugin.PrintEcho($"Stopped following: {targetName} is no longer in your party.");
                Stop();
            }

            return;
        }

        missingSince = 0;
        var target = FindTarget(member);
        if (AwaitingTeleportOffer(target, now))
        {
            EndJourney(now);
            StopMoving();
            return;
        }

        // The game can list party members from right across a zone, so being listed is not enough to follow on foot.
        if (target is null || ShouldTravelTo(player, target))
        {
            lastSeenAt = null;
            try
            {
                Travel(player, now);
            }
            catch (Exception ex)
            {
                Report(ex.GetBaseException());
                search = null;
            }

            return;
        }

        if (StillTravelling(now))
        {
            return;
        }

        // Close enough to follow as usual. A short wait before travelling rides out a flicker.
        ForgetLocation();
        nextTravelAt = now + 1000;

        var targetMoving = lastSeenAt is { } before && Vector3.Distance(before, target.Position) > MovingDistance;
        lastSeenAt = target.Position;

        var distance = Vector3.Distance(player.Position, target.Position);
        if (MatchMount(target, distance, now))
        {
            return;
        }

        if (distance <= FollowDistance)
        {
            if (mobs.StepAway(player.Position))
            {
                // So that stopping auto-follow stops this too.
                walking = true;
                search = null;
                goal = null;
                return;
            }

            StopMoving();
            lastFailure = null;
            return;
        }

        if (now < retryAt)
        {
            return;
        }

        try
        {
            var fallingBehind = distance > SprintDistance || (targetMoving && IsSprinting(target));
            if (walking && fallingBehind && now >= mountRetryAt && !Plugin.Condition[ConditionFlag.Mounted] && CanUse(Sprint))
            {
                Use(Sprint);
            }

            Follow(player.Position, target);
        }
        catch (Exception ex)
        {
            Report(ex.GetBaseException());
            search = null;
            retryAt = now + FailureRetryMs;
        }
    }

    internal static bool InInstance =>
        Plugin.Condition[ConditionFlag.BoundByDuty]
        || Plugin.Condition[ConditionFlag.BoundByDuty56]
        || Plugin.Condition[ConditionFlag.BoundByDuty95];

    /// <summary>The distance set, raised to the overworld minimum outside instances.</summary>
    private float FollowDistance =>
        InInstance ? configuration.AutoFollowDistance : Math.Max(configuration.AutoFollowDistance, OverworldMinDistance);

    /// <summary>Mounts or dismounts to match the target. True means it dismounted, so do not move yet.</summary>
    private bool MatchMount(IPlayerCharacter target, float distance, long now)
    {
        // Starting along with their cast, not after it, keeps the two together.
        var targetMounted = IsMounted(target) || IsCastingMount(target);
        var mounted = Plugin.Condition[ConditionFlag.Mounted];
        if (targetMounted && !mounted && now >= mountRetryAt && CanMount())
        {
            // Mounting works on the move, so carry on following. The wait is for the mount to appear.
            Mount();
            mountRetryAt = now + MountRetryMs;
        }

        if (!targetMounted && mounted && now >= dismountRetryAt
            && distance <= Math.Max(DismountDistance, FollowDistance) && CanUse(Dismount))
        {
            StopMoving();
            Use(Dismount);
            dismountRetryAt = now + DismountRetryMs;
            return true;
        }

        return false;
    }

    private static bool IsSprinting(IPlayerCharacter player) =>
        player.StatusList.Any(status => status.StatusId == SprintStatus);

    private static unsafe bool IsMounted(IPlayerCharacter player) => ((Character*)player.Address)->IsMounted();

    private static bool IsCastingMount(IPlayerCharacter player) =>
        player.IsCasting && player.CastActionType == (byte)ActionType.Mount;

    private static unsafe bool IsFlying(IPlayerCharacter player) =>
        ((Character*)player.Address)->MoveController.MovementState == MovementStateOptions.Flying;

    private static unsafe bool CanUse(uint action) =>
        ActionManager.Instance()->GetActionStatus(ActionType.GeneralAction, action) == 0;

    private static unsafe void Use(uint action) =>
        ActionManager.Instance()->UseAction(ActionType.GeneralAction, action);

    /// <summary>False if none is chosen, or this character cannot use the chosen one now.</summary>
    private unsafe bool CanUseChosenMount() =>
        configuration.AutoFollowMountId != 0
        && ActionManager.Instance()->GetActionStatus(ActionType.Mount, configuration.AutoFollowMountId) == 0;

    private bool CanMount() => CanUseChosenMount() || CanUse(MountRoulette);

    private unsafe void Mount()
    {
        // The settings are shared by every character on this PC, and not all of them may have the chosen mount.
        if (CanUseChosenMount())
        {
            ActionManager.Instance()->UseAction(ActionType.Mount, configuration.AutoFollowMountId);
        }
        else
        {
            Use(MountRoulette);
        }
    }

    /// <summary>Whether the path to the target should go through the air.</summary>
    private bool ShouldFly(Vector3 position, IPlayerCharacter target)
    {
        if (Plugin.Condition[ConditionFlag.InFlight])
        {
            return true;
        }

        // MappingTheRealm's movement takes off by itself when a flying path leads upwards.
        return Plugin.Condition[ConditionFlag.Mounted]
            && (IsFlying(target) || (IsMounted(target) && target.Position.Y - position.Y > AirborneHeight))
            && canFly.InvokeFunc();
    }

    private void Follow(Vector3 position, IPlayerCharacter target)
    {
        var targetPosition = target.Position;
        if (search is { IsCompleted: true } found)
        {
            search = null;
            Walk(found.GetAwaiter().GetResult());
            if (unreachable)
            {
                return;
            }
        }

        if (search is not null)
        {
            return;
        }

        if (trapVersion != traps.Version)
        {
            trapVersion = traps.Version;
            if (walking && isMoving.InvokeFunc())
            {
                // The current path was found with other traps in mind.
                goal = null;
            }
        }

        if (goal is { } previous)
        {
            var targetStill = Vector3.Distance(previous, targetPosition) < MinDistance;
            if (walking && isMoving.InvokeFunc())
            {
                if (targetStill)
                {
                    return;
                }
            }
            else
            {
                // The last path took us as close as it can, which may be short of a small distance.
                // Looking again while neither of us has moved would only repeat it.
                restingAt ??= position;
                if (targetStill && Vector3.Distance(position, restingAt.Value) < DriftDistance)
                {
                    return;
                }
            }
        }

        goal = targetPosition;
        searchFrom = position;
        searchFlying = ShouldFly(position, target);
        // Searching does not move the character, so the current path carries on meanwhile.
        search = searchFlying
            ? findPath.InvokeFunc(position, targetPosition, true, CancellationToken.None)
            : findWalkingPath.InvokeFunc(position, targetPosition, 0f, CancellationToken.None);
    }

    private void Walk(Vector3[] path)
    {
        if (path.Length == 0)
        {
            if (CanTravelWithinZone())
            {
                unreachable = true;
                return;
            }

            throw new InvalidOperationException("No path reaches them.");
        }

        // A path starts where the search did. Going back there would be a step backwards by now.
        var skip = path.Length > 1 && Vector3.Distance(path[0], searchFrom) < DriftDistance ? 1 : 0;
        mobs.Follow(path.Skip(skip).ToList(), searchFlying);
        walking = true;
        restingAt = null;
    }

    /// <summary>Says why following is failing, once until the reason changes.</summary>
    private void Report(Exception ex)
    {
        if (ex.Message == lastFailure)
        {
            return;
        }

        lastFailure = ex.Message;
        Plugin.Log.Warning(ex, "Auto-follow could not move.");
        Plugin.PrintEcho($"Cannot follow yet: {ex.Message}");
    }
}

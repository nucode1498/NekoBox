using System;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;

namespace NekoBox;

/// <summary>Follows a nearby player, using MappingTheRealm to find the way.</summary>
public sealed class AutoFollow : IDisposable
{
    public const float MinDistance = 0.1f;
    public const float MaxDistance = 30f;

    private const int TickMs = 200;
    private const int SameGoalRetryMs = 1000;
    private const int FailureRetryMs = 3000;

    /// <summary>How far the player may move from where the current path ends before a new one is found.</summary>
    private const float ReplanDistance = 2f;

    /// <summary>The parts of MappingTheRealm's options that are used here. Dalamud converts it by property name.</summary>
    private sealed record MovementOptions(bool ReplaceOwnRoute);

    private readonly Configuration configuration;
    private readonly ICallGateSubscriber<Vector3, bool, MovementOptions, Task> moveTo;
    private readonly ICallGateSubscriber<object> stop;

    private string? targetName;
    private string? targetWorld;
    private Task? route;
    private Vector3 goal;
    private long nextTickAt;
    private long sentAt;
    private long retryAt;
    private string? lastFailure;

    public AutoFollow(Configuration configuration)
    {
        this.configuration = configuration;
        moveTo = Plugin.PluginInterface.GetIpcSubscriber<Vector3, bool, MovementOptions, Task>("MappingTheRealm.MoveToWithOptions");
        stop = Plugin.PluginInterface.GetIpcSubscriber<object>("MappingTheRealm.Stop");
        Plugin.Framework.Update += OnUpdate;
    }

    public void Dispose()
    {
        Plugin.Framework.Update -= OnUpdate;
        Stop();
    }

    /// <summary>Takes "First Last" or "First Last@World". Call on the framework thread.</summary>
    public void Start(string target)
    {
        if (!moveTo.HasFunction)
        {
            Plugin.ChatGui.PrintError("Auto-follow needs the MappingTheRealm plugin. Install and enable it first.", "NekoBox");
            return;
        }

        Stop();
        var parts = target.Split('@', 2);
        targetName = parts[0].Trim();
        targetWorld = parts.Length > 1 ? parts[1].Trim() : null;
        Plugin.PrintEcho(FindTarget() is null
            ? $"Following {target} once they are nearby."
            : $"Following {target}.");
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
        StopMoving();
        return true;
    }

    private void StopMoving()
    {
        // Only a route that is still running needs stopping.
        if (route is { IsCompleted: false })
        {
            try
            {
                stop.InvokeAction();
            }
            catch (Exception ex)
            {
                Plugin.Log.Warning(ex, "Could not stop MappingTheRealm.");
            }
        }

        route = null;
    }

    private IPlayerCharacter? FindTarget() =>
        Plugin.ObjectTable.PlayerObjects
            .OfType<IPlayerCharacter>()
            .FirstOrDefault(player =>
                player.GameObjectId != Plugin.ObjectTable.LocalPlayer?.GameObjectId
                && player.Name.TextValue.Equals(targetName, StringComparison.OrdinalIgnoreCase)
                && (targetWorld is null || (player.HomeWorld.IsValid
                    && player.HomeWorld.Value.Name.ToString().Equals(targetWorld, StringComparison.OrdinalIgnoreCase))));

    private void OnUpdate(IFramework framework)
    {
        var now = Environment.TickCount64;
        if (targetName is null || now < nextTickAt)
        {
            return;
        }

        nextTickAt = now + TickMs;

        if (route is { IsFaulted: true })
        {
            Report(route.Exception!.GetBaseException());
            route = null;
            retryAt = now + FailureRetryMs;
        }

        if (Plugin.ObjectTable.LocalPlayer is not { } player
            || Plugin.Condition[ConditionFlag.BetweenAreas]
            || FindTarget() is not { } target)
        {
            StopMoving();
            return;
        }

        var position = target.Position;
        if (Vector3.Distance(player.Position, position) <= configuration.AutoFollowDistance)
        {
            StopMoving();
            lastFailure = null;
            return;
        }

        if (now < retryAt)
        {
            return;
        }

        var moved = Vector3.Distance(goal, position);
        if (route is { IsCompleted: false })
        {
            // A new path interrupts movement, so keep this one until it is well out of date.
            if (moved < ReplanDistance)
            {
                return;
            }
        }
        else if (route is not null && moved < MinDistance && now - sentAt < SameGoalRetryMs)
        {
            // The last path ended short of a player who has not moved. Do not ask again right away.
            return;
        }

        try
        {
            goal = position;
            sentAt = now;
            route = moveTo.InvokeFunc(position, Plugin.Condition[ConditionFlag.InFlight], new MovementOptions(true));
        }
        catch (Exception ex)
        {
            Report(ex);
            route = null;
            retryAt = now + FailureRetryMs;
        }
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

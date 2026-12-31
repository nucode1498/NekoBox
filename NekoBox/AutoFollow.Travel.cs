using System;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.SubKinds;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using NekoBox.Common;

namespace NekoBox;

/// <summary>
/// Catching up with a party member who is out of sight or too far to walk to, and going along with their teleports. The member's own
/// NekoBox says where they are, over the lobby, and MappingTheRealm's travel command finds the way there.
/// </summary>
public sealed partial class AutoFollow
{
    private const uint TeleportAction = 5;

    /// <summary>How long after a failed attempt, or a change of area, to ask where they are again.</summary>
    private const int TravelTickMs = 5000;

    /// <summary>How long a journey is left alone once started.</summary>
    private const int CommitMs = 10000;

    private const int AnswerTimeoutMs = 5000;
    private const int StopRetryMs = 1000;
    private const int OfferWindowMs = 3000;

    /// <summary>Time for players nearby to appear after a teleport, before one is taken to be out of sight.</summary>
    private const int ArrivalGraceMs = 1000;

    /// <summary>Closer than this and still out of sight, there is nothing more to travel.</summary>
    private const float ArrivedDistance = 10f;

    /// <summary>Further than this, travel to them even while the game still lists them as nearby.</summary>
    private const float FollowRange = 100f;

    private long nextTravelAt;
    private string? askedId;
    private long askedAt;
    private Task<string?>? asking;
    private MemberLocation? answer;

    /// <summary>Where the journey we started goes. Null when there is none.</summary>
    private MemberLocation? journey;
    private long journeyStopAt;

    /// <summary>Set when no path led to them, until a journey has been tried.</summary>
    private bool unreachable;
    private bool targetTeleporting;
    private long acceptOfferUntil;

    /// <summary>While an accepted teleport has yet to happen, when to give up on it. Otherwise zero.</summary>
    private long acceptedUntil;
    private bool acceptedZoning;

    private void ResetTravel()
    {
        EndJourney(Environment.TickCount64);
        journey = null;
        journeyStopAt = 0;
        unreachable = false;
        nextTravelAt = 0;
        ForgetLocation();
        targetTeleporting = false;
        acceptOfferUntil = 0;
        acceptedUntil = 0;
        acceptedZoning = false;
    }

    private void ForgetLocation()
    {
        askedId = null;
        asking = null;
        answer = null;
    }

    /// <summary>MappingTheRealm carries on by itself after a change of area, so only our own next step waits.</summary>
    private void OnZoning(long now)
    {
        ForgetLocation();
        unreachable = false;
        if (acceptedUntil != 0)
        {
            // Their teleport brought us along, so there is no journey to leave alone.
            acceptedZoning = true;
            nextTravelAt = now + ArrivalGraceMs;
            return;
        }

        nextTravelAt = Math.Max(nextTravelAt, now + TravelTickMs);
    }

    /// <summary>True while the target casts Teleport, just after, when their offer may arrive, and until an accepted one happens.</summary>
    private bool AwaitingTeleportOffer(IPlayerCharacter? target, long now)
    {
        if (acceptedUntil != 0)
        {
            if (!acceptedZoning && now < acceptedUntil)
            {
                return true;
            }

            acceptedUntil = 0;
            acceptedZoning = false;
            targetTeleporting = false;
        }

        if (target is { IsCasting: true, CastActionId: TeleportAction } && target.CastActionType == (byte)ActionType.Action)
        {
            targetTeleporting = true;
            return true;
        }

        if (targetTeleporting)
        {
            targetTeleporting = false;
            acceptOfferUntil = now + OfferWindowMs;
        }

        return now < acceptOfferUntil;
    }

    private unsafe void OnYesNo(AddonEvent type, AddonArgs args)
    {
        var now = Environment.TickCount64;
        // A dead character is asked about returning or being raised, which is not ours to answer.
        if (targetName is null || now >= acceptOfferUntil || Plugin.Condition[ConditionFlag.Unconscious])
        {
            return;
        }

        var addon = (AddonSelectYesno*)args.Addon.Address;
        if (!addon->PromptText->NodeText.ToString().Contains("teleport", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        acceptOfferUntil = 0;
        acceptedUntil = now + CommitMs;
        acceptedZoning = false;
        Plugin.PrintEcho("Accepting the teleport offer.");
        addon->AtkUnitBase.FireCallbackInt(0);
    }

    /// <summary>Raised off the framework thread.</summary>
    private void OnLocation(string memberId, MemberLocation location) => _ = Plugin.Framework.RunOnFrameworkThread(() =>
    {
        if (askedId == memberId)
        {
            ForgetLocation();
            answer = location;
        }
    });

    /// <summary>Whether MappingTheRealm is running any travel route, ours or not.</summary>
    private bool RouteRunning => isTravelling.HasFunction && isTravelling.InvokeFunc();

    /// <summary>
    /// True while a journey we started should be left to run, or is still being stopped. MappingTheRealm
    /// takes no other movement until its travel has ended.
    /// </summary>
    private bool StillTravelling(long now)
    {
        if (journey is null)
        {
            return false;
        }

        return (now < nextTravelAt && RouteRunning) || !EndJourney(now);
    }

    /// <summary>Stops the journey we started, if it is still going. True once there is none.</summary>
    private bool EndJourney(long now)
    {
        if (journey is null)
        {
            return true;
        }

        if (!RouteRunning)
        {
            journey = null;
            return true;
        }

        if (now >= journeyStopAt)
        {
            journeyStopAt = now + StopRetryMs;
            Plugin.CommandManager.ProcessCommand("/mtr stop");
        }

        return false;
    }

    private bool ShouldTravelTo(IPlayerCharacter player, IPlayerCharacter target) =>
        (unreachable || Vector3.Distance(player.Position, target.Position) > FollowRange) && CanTravelWithinZone();

    private bool CanTravelWithinZone() =>
        !InInstance && configuration.AutoFollowLongDistance && FindInLobby() is not null;

    /// <summary>The followed player as a lobby member who can be asked where they are, or null.</summary>
    private LobbyMember? FindInLobby() =>
        lobby.State is { IsApproved: true } state
            ? state.Members.FirstOrDefault(member =>
                member.Id != state.SelfId
                && member.IsOnline
                && member.Name.Equals(targetName, StringComparison.OrdinalIgnoreCase)
                && member.World.Equals(targetWorld, StringComparison.OrdinalIgnoreCase))
            : null;

    /// <summary>Gets closer to a party member who is too far away to follow as usual.</summary>
    private void Travel(IPlayerCharacter player, long now)
    {
        // A path still being looked for was to where they were last seen.
        search = null;
        if (InInstance || (!configuration.AutoFollowCrossZone && !configuration.AutoFollowLongDistance))
        {
            return;
        }

        if (answer is { } location)
        {
            GoTo(location, player.Position, now);
        }
        else if (askedId is not null)
        {
            AwaitAnswer(now);
        }
        else if (now >= nextTravelAt)
        {
            AskLocation(now);
        }
    }

    private void AskLocation(long now)
    {
        nextTravelAt = now + TravelTickMs;
        if (FindInLobby() is not { } member)
        {
            throw new InvalidOperationException($"{targetName} is out of sight, and not in your NekoBox lobby to ask where they are.");
        }

        askedId = member.Id;
        askedAt = now;
        asking = lobby.RequestLocation(member.Id);
    }

    private void AwaitAnswer(long now)
    {
        var failure = asking is { IsCompletedSuccessfully: true, Result: { } error } ? $"could not ask where {targetName} is. {error}"
            : now - askedAt >= AnswerTimeoutMs ? $"{targetName} did not say where they are. They may be in a duty or changing area, or need to update NekoBox."
            : null;
        if (failure is null)
        {
            return;
        }

        ForgetLocation();
        nextTravelAt = now + TravelTickMs;
        throw new InvalidOperationException(failure);
    }

    private void GoTo(MemberLocation location, Vector3 position, long now)
    {
        var sameZone = location.TerritoryId == Plugin.ClientState.TerritoryType;
        if (!(sameZone ? configuration.AutoFollowLongDistance : configuration.AutoFollowCrossZone)
            || (sameZone && Vector3.Distance(position, PositionOf(location)) <= ArrivedDistance))
        {
            if (EndJourney(now))
            {
                answer = null;
                if (unreachable)
                {
                    // Travel cannot get any closer, so give them time to move before looking for a path again.
                    unreachable = false;
                    retryAt = now + FailureRetryMs;
                }

                nextTravelAt = now + TravelTickMs;
            }

            return;
        }

        if (RouteRunning)
        {
            // Starting again for the same place would only lose time, and a journey we did not start is not ours to end.
            if (journey is null || (journey.TerritoryId == location.TerritoryId
                && Vector3.Distance(PositionOf(journey), PositionOf(location)) <= ArrivedDistance))
            {
                answer = null;
                nextTravelAt = now + CommitMs;
            }
            else if (!Plugin.Condition[ConditionFlag.Casting])
            {
                // The answer is kept, and used once the old journey has stopped.
                EndJourney(now);
            }

            return;
        }

        answer = null;
        nextTravelAt = now + CommitMs;
        StopMoving();
        // Always a decimal point, whatever the PC's language, as the command expects.
        var command = string.Create(CultureInfo.InvariantCulture,
            $"/mtr travel {location.TerritoryId} {location.X:F2} {location.Y:F2} {location.Z:F2}");
        if (!Plugin.CommandManager.ProcessCommand(command))
        {
            throw new InvalidOperationException("MappingTheRealm did not take the /mtr travel command.");
        }

        journey = location;
        unreachable = false;
        journeyStopAt = 0;
        lastFailure = null;
        Plugin.PrintEcho($"Travelling to {targetName}.");
    }

    private static Vector3 PositionOf(MemberLocation location) => new(location.X, location.Y, location.Z);
}

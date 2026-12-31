using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Game.ClientState.Conditions;
using NekoBox.Common;

namespace NekoBox.Lobby;

/// <summary>Tells lobby members who are also in this player's party where this player is, when they ask.</summary>
public sealed class LocationSharing : IDisposable
{
    private const int MinIntervalMs = 1000;

    private readonly LobbyClient lobby;
    private readonly Dictionary<string, long> answeredAt = [];

    public LocationSharing(LobbyClient lobby)
    {
        this.lobby = lobby;
        lobby.OnLocationRequested += OnRequested;
    }

    public void Dispose() => lobby.OnLocationRequested -= OnRequested;

    private void OnRequested(string memberId) => _ = Plugin.Framework.RunOnFrameworkThread(() => Answer(memberId));

    private void Answer(string memberId)
    {
        // A duty cannot be travelled to, so there is nothing useful to answer from inside one.
        if (Plugin.ObjectTable.LocalPlayer is not { } player
            || Plugin.Condition[ConditionFlag.BetweenAreas]
            || AutoFollow.InInstance
            || lobby.State?.Members.FirstOrDefault(member => member.Id == memberId) is not { } asker
            || AutoFollow.FindMember(asker.Name, asker.World) is null)
        {
            return;
        }

        var now = Environment.TickCount64;
        if (answeredAt.TryGetValue(memberId, out var last) && now - last < MinIntervalMs)
        {
            return;
        }

        answeredAt[memberId] = now;
        var position = player.Position;
        _ = lobby.SendLocation(memberId, new MemberLocation(Plugin.ClientState.TerritoryType, position.X, position.Y, position.Z));
    }
}

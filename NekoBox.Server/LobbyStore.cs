using NekoBox.Common;

namespace NekoBox.Server;

/// <summary>What to send after a change. The store itself never touches the network.</summary>
public sealed record Outbox(
    IReadOnlyList<(string ConnectionId, LobbyState State)> Changed,
    IReadOnlyList<(string ConnectionId, string Reason)> Closed);

/// <summary>
/// All lobbies, in memory. Sessions are keyed by a secret each client generates, which lets a client keep its place
/// across reconnects. Other members only ever see the separate public id.
/// </summary>
public sealed class LobbyStore(TimeProvider time)
{
    private const int MaxLobbies = 200;
    private const int MaxNameLength = 32;

    private sealed class Session(string key, string connectionId, MemberInfo info, Lobby lobby)
    {
        public string Key { get; } = key;
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public MemberInfo Info { get; } = info;
        public Lobby Lobby { get; } = lobby;
        public string? ConnectionId { get; set; } = connectionId;
        public DateTimeOffset OfflineSince { get; set; }
        public bool Approved { get; set; }
        public bool IsHost => Lobby.Host == this;

        public LobbyMember ToMember() => new(Id, Info.Name, Info.World, IsHost, ConnectionId is not null);
    }

    private sealed class Lobby(string code)
    {
        public string Code { get; } = code;
        public Session? Host { get; set; }
        public List<Session> Sessions { get; } = [];
        public long Revision { get; set; }
    }

    private sealed class Changes
    {
        public HashSet<Lobby> Lobbies { get; } = [];
        public List<(string, string)> Closed { get; } = [];
    }

    private readonly Lock sync = new();
    private readonly Dictionary<string, Lobby> lobbies = [];
    private readonly Dictionary<string, Session> sessions = [];

    public Outbox Create(string key, string connectionId, MemberInfo info)
    {
        info = Validate(info);
        lock (sync)
        {
            if (lobbies.Count >= MaxLobbies)
            {
                throw new LobbyException("The server is full. Try again later.");
            }

            var changes = new Changes();
            RemoveExisting(key, changes);

            var lobby = new Lobby(JoinCode.Create());
            lobbies.Add(lobby.Code, lobby);
            lobby.Host = Add(key, connectionId, info, lobby);
            lobby.Host.Approved = true;
            changes.Lobbies.Add(lobby);
            return Finish(changes);
        }
    }

    public Outbox Join(string key, string connectionId, string code, MemberInfo info)
    {
        info = Validate(info);
        lock (sync)
        {
            if (JoinCode.Normalize(code) is not { } normalized || !lobbies.TryGetValue(normalized, out var lobby))
            {
                throw new LobbyException("No lobby has that code.");
            }

            if (sessions.TryGetValue(key, out var existing) && existing.Lobby == lobby)
            {
                throw new LobbyException("You are already in that lobby.");
            }

            if (lobby.Sessions.Count(s => !s.Approved) >= Protocol.MaxPending)
            {
                throw new LobbyException("Too many people are waiting to join that lobby.");
            }

            var changes = new Changes();
            RemoveExisting(key, changes);
            Add(key, connectionId, info, lobby);
            changes.Lobbies.Add(lobby);
            return Finish(changes);
        }
    }

    /// <summary>Returns null if the session is gone.</summary>
    public Outbox? Resume(string key, string connectionId)
    {
        lock (sync)
        {
            if (!sessions.TryGetValue(key, out var session))
            {
                return null;
            }

            session.ConnectionId = connectionId;
            return Finish(session.Lobby);
        }
    }

    public Outbox Leave(string key)
    {
        lock (sync)
        {
            var changes = new Changes();
            RemoveExisting(key, changes);
            return Finish(changes);
        }
    }

    public Outbox Approve(string key, string memberId)
    {
        lock (sync)
        {
            var target = FindTarget(key, memberId);
            if (!target.Approved && target.Lobby.Sessions.Count(s => s.Approved) >= Protocol.MaxMembers)
            {
                throw new LobbyException("The lobby is full.");
            }

            target.Approved = true;
            return Finish(target.Lobby);
        }
    }

    public Outbox Remove(string key, string memberId)
    {
        lock (sync)
        {
            var target = FindTarget(key, memberId);
            if (target.IsHost)
            {
                throw new LobbyException("The host cannot be removed.");
            }

            var changes = new Changes();
            RemoveSession(target, target.Approved ? "The host removed you." : "The host declined your request.", changes);
            return Finish(changes);
        }
    }

    /// <summary>Connections that should run a command from this session, which must be the host.</summary>
    public IReadOnlyList<string> CommandTargets(string key)
    {
        lock (sync)
        {
            var host = RequireHost(key);
            return [.. host.Lobby.Sessions.Where(s => s != host && s.Approved).Select(s => s.ConnectionId).OfType<string>()];
        }
    }

    /// <summary>The connection of another member of the same lobby, and the caller's id to show them. Both must be approved.</summary>
    public (string ConnectionId, string CallerId) Peer(string key, string memberId)
    {
        lock (sync)
        {
            if (!sessions.TryGetValue(key, out var caller) || !caller.Approved)
            {
                throw new LobbyException("Only approved members can do that.");
            }

            var peer = caller.Lobby.Sessions.Find(s => s.Id == memberId && s != caller && s.Approved);
            return peer?.ConnectionId is { } connectionId
                ? (connectionId, caller.Id)
                : throw new LobbyException("That member is not in the lobby right now.");
        }
    }

    public Outbox Disconnected(string key, string connectionId)
    {
        lock (sync)
        {
            // A resumed session already has a newer connection; the old one closing means nothing.
            if (!sessions.TryGetValue(key, out var session) || session.ConnectionId != connectionId)
            {
                return Finish(new Changes());
            }

            session.ConnectionId = null;
            session.OfflineSince = time.GetUtcNow();
            return Finish(session.Lobby);
        }
    }

    /// <summary>Drops members who did not come back in time.</summary>
    public Outbox RemoveExpired()
    {
        lock (sync)
        {
            var cutoff = time.GetUtcNow() - Protocol.ReconnectGrace;
            var changes = new Changes();
            foreach (var session in sessions.Values.Where(s => s.ConnectionId is null && s.OfflineSince <= cutoff).ToList())
            {
                RemoveSession(session, null, changes);
            }

            return Finish(changes);
        }
    }

    private Session Add(string key, string connectionId, MemberInfo info, Lobby lobby)
    {
        var session = new Session(key, connectionId, info, lobby);
        sessions.Add(key, session);
        lobby.Sessions.Add(session);
        return session;
    }

    private Session RequireHost(string key) =>
        sessions.TryGetValue(key, out var session) && session.IsHost
            ? session
            : throw new LobbyException("Only the host can do that.");

    private Session FindTarget(string key, string memberId) =>
        RequireHost(key).Lobby.Sessions.Find(s => s.Id == memberId)
        ?? throw new LobbyException("That member is no longer in the lobby.");

    private void RemoveExisting(string key, Changes changes)
    {
        if (sessions.TryGetValue(key, out var session))
        {
            RemoveSession(session, null, changes);
        }
    }

    private void RemoveSession(Session session, string? reason, Changes changes)
    {
        // Expiry can remove a host and then reach a member that went with the lobby.
        if (!sessions.Remove(session.Key))
        {
            return;
        }

        var lobby = session.Lobby;
        lobby.Sessions.Remove(session);
        if (reason is not null && session.ConnectionId is { } connectionId)
        {
            changes.Closed.Add((connectionId, reason));
        }

        if (!session.IsHost)
        {
            changes.Lobbies.Add(lobby);
            return;
        }

        lobbies.Remove(lobby.Code);
        changes.Lobbies.Remove(lobby);
        foreach (var member in lobby.Sessions)
        {
            sessions.Remove(member.Key);
            if (member.ConnectionId is { } memberConnection)
            {
                changes.Closed.Add((memberConnection, "The host closed the lobby."));
            }
        }

        lobby.Sessions.Clear();
    }

    private static Outbox Finish(Lobby lobby)
    {
        var changes = new Changes();
        changes.Lobbies.Add(lobby);
        return Finish(changes);
    }

    private static Outbox Finish(Changes changes)
    {
        var changed = new List<(string, LobbyState)>();
        foreach (var lobby in changes.Lobbies)
        {
            lobby.Revision++;
            LobbyMember[] members = [.. lobby.Sessions.Where(s => s.Approved).Select(s => s.ToMember())];
            LobbyMember[] pending = [.. lobby.Sessions.Where(s => !s.Approved).Select(s => s.ToMember())];
            foreach (var session in lobby.Sessions)
            {
                if (session.ConnectionId is { } connectionId)
                {
                    changed.Add((connectionId, new LobbyState(
                        lobby.Code, lobby.Revision, session.Id, session.IsHost, session.Approved,
                        session.Approved ? members : [],
                        session.IsHost ? pending : [])));
                }
            }
        }

        return new Outbox(changed, changes.Closed);
    }

    private static MemberInfo Validate(MemberInfo? info)
    {
        return new MemberInfo(Clean(info?.Name), Clean(info?.World));

        static string Clean(string? text)
        {
            text = text?.Trim();
            return string.IsNullOrEmpty(text) || text.Length > MaxNameLength || text.Any(char.IsControl)
                ? throw new LobbyException("That character name or world is not valid.")
                : text;
        }
    }
}

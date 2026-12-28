namespace NekoBox.Common;

/// <summary>What a client tells the lobby about itself. Self-reported, so never treat it as proof of identity.</summary>
public sealed record MemberInfo(string Name, string World);

public sealed record LobbyMember(string Id, string Name, string World, bool IsHost, bool IsOnline);

/// <summary>
/// The lobby as one recipient may see it. Members waiting for approval get empty lists, and only the host sees
/// <see cref="Pending"/>. <see cref="Revision"/> increases with every change, so older snapshots can be dropped.
/// </summary>
public sealed record LobbyState(
    string Code,
    long Revision,
    string SelfId,
    bool IsHost,
    bool IsApproved,
    IReadOnlyList<LobbyMember> Members,
    IReadOnlyList<LobbyMember> Pending);

/// <summary>Calls a client makes to the server.</summary>
public interface ILobbyHub
{
    Task CreateLobby(MemberInfo info);
    Task JoinLobby(string code, MemberInfo info);

    /// <summary>Reattaches after a dropped connection. False if the server no longer knows this session.</summary>
    Task<bool> ResumeLobby();

    Task LeaveLobby();
    Task ApproveMember(string memberId);
    Task RemoveMember(string memberId);
    Task SendCommand(string command);
}

/// <summary>Calls the server makes to a client.</summary>
public interface ILobbyClient
{
    Task LobbyChanged(LobbyState state);
    Task LobbyClosed(string reason);
    Task CommandReceived(string command);
}

public static class Protocol
{
    public const string HubPath = "/hub";
    public const int MaxMembers = 24;
    public const int MaxPending = 16;

    /// <summary>How long a dropped member keeps their place.</summary>
    public static readonly TimeSpan ReconnectGrace = TimeSpan.FromMinutes(2);
}

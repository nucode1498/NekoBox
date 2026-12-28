using Microsoft.AspNetCore.SignalR;

namespace NekoBox.Server;

/// <summary>A refusal whose message is safe to show to the caller.</summary>
public sealed class LobbyException(string message) : HubException(message);

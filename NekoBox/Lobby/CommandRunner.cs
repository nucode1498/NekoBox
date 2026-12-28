using System;
using System.Collections.Concurrent;
using System.Linq;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.System.String;
using FFXIVClientStructs.FFXIV.Client.UI;
using NekoBox.Common;

namespace NekoBox.Lobby;

/// <summary>Runs commands from the host in the chat box, if this player's settings allow them.</summary>
public sealed class CommandRunner : IDisposable
{
    private const int MaxQueued = 10;
    private const int IntervalMs = 500;

    private const AllowedEntities ChatCharacters =
        AllowedEntities.UppercaseLetters | AllowedEntities.LowercaseLetters | AllowedEntities.Numbers |
        AllowedEntities.SpecialCharacters | AllowedEntities.OtherCharacters | AllowedEntities.CJK;

    private readonly Configuration configuration;
    private readonly LobbyClient lobby;
    private readonly ConcurrentQueue<string> queue = new();
    private long nextRunAt;

    public CommandRunner(Configuration configuration, LobbyClient lobby)
    {
        this.configuration = configuration;
        this.lobby = lobby;
        lobby.OnCommand += Enqueue;
        Plugin.Framework.Update += OnUpdate;
    }

    public void Dispose()
    {
        lobby.OnCommand -= Enqueue;
        Plugin.Framework.Update -= OnUpdate;
    }

    private void Enqueue(string command)
    {
        if (queue.Count >= MaxQueued)
        {
            Plugin.Log.Warning("Dropped a command from the host: too many are waiting.");
            return;
        }

        queue.Enqueue(command);
    }

    private void OnUpdate(IFramework framework)
    {
        // Leaving the lobby, or switching this off, cancels whatever is still waiting.
        if (lobby.State is null || !configuration.RunHostCommands || !Plugin.ClientState.IsLoggedIn)
        {
            queue.Clear();
            return;
        }

        if (Environment.TickCount64 < nextRunAt || !queue.TryDequeue(out var received))
        {
            return;
        }

        nextRunAt = Environment.TickCount64 + IntervalMs;

        // The server checks this too, but the command runs as this player, so do not rely on it.
        if (CommandText.Normalize(received) is not { } command)
        {
            Plugin.Log.Warning("Refused text from the host that is not a valid command.");
        }
        else if (!IsAllowed(command))
        {
            Plugin.Log.Warning($"Refused a command from the host that is not on the allowed list: {command}");
            Plugin.PrintEcho($"Blocked, not on your allowed list: {command}");
        }
        else
        {
            Execute(command);
        }
    }

    private bool IsAllowed(string command) =>
        configuration.AllowAnyCommand
        || configuration.AllowedCommands.Contains(CommandText.Name(command), StringComparer.OrdinalIgnoreCase);

    private static unsafe void Execute(string command)
    {
        var text = Utf8String.FromString(command);
        try
        {
            text->SanitizeString(ChatCharacters);
            if (text->ToString() != command)
            {
                Plugin.Log.Warning("Refused a command from the host: it has characters the chat box does not allow.");
                return;
            }

            Plugin.Log.Information($"Running a command from the host: {command}");
            Plugin.PrintEcho($"From the host: {command}");
            UIModule.Instance()->ProcessChatBoxEntry(text);
        }
        finally
        {
            text->Dtor(true);
        }
    }
}

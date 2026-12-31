using System;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using NekoBox.Common;

namespace NekoBox.Lobby;

public enum LobbyStatus
{
    Disconnected,
    Connecting,
    Connected,
    Reconnecting,
}

/// <summary>
/// The connection to the lobby server. Methods return at once and work in the background; read the properties for
/// the outcome. Has no Dalamud dependencies, so the server tests can use it.
/// </summary>
public sealed class LobbyClient : IDisposable
{
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(15);

    // A free host may put an idle server to sleep and take about a minute to wake it.
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(100);

    private sealed class RetryPolicy : IRetryPolicy
    {
        // Give up once the server will have dropped us anyway.
        public TimeSpan? NextRetryDelay(RetryContext context) =>
            context.ElapsedTime > Protocol.ReconnectGrace
                ? null
                : TimeSpan.FromSeconds(Math.Min(15, Math.Pow(2, context.PreviousRetryCount)) * (0.5 + Random.Shared.NextDouble()));
    }

    // Identifies this session to the server, so treat it as a password. New each time the plugin loads.
    private readonly string sessionKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private readonly Action<Exception, string> logError;
    private readonly Lock sync = new();

    private HubConnection? hub;
    private volatile LobbyState? state;
    private volatile string? error;
    private volatile LobbyStatus status;
    private int busy;
    private Task<string?> lastSend = Task.FromResult<string?>(null);
    private CancellationTokenSource sendCancel = new();

    public LobbyClient(Action<Exception, string> logError)
    {
        this.logError = logError;
    }

    /// <summary>Raised on a background thread when the host sends a command.</summary>
    public event Action<string>? OnCommand;

    /// <summary>Raised on a background thread once the server has accepted a command from <see cref="SendCommand"/>.</summary>
    public event Action<string>? OnSent;

    /// <summary>Raised on a background thread with the id of a member who asks where this player is.</summary>
    public event Action<string>? OnLocationRequested;

    /// <summary>Raised on a background thread with the id of a member and where they say they are.</summary>
    public event Action<string, MemberLocation>? OnLocation;

    public LobbyState? State => state;
    public string? Error => error;
    public LobbyStatus Status => status;
    public bool IsBusy => Volatile.Read(ref busy) != 0;

    /// <summary>HTTPS is required, except for a server on this PC.</summary>
    public static Uri? ParseServerUrl(string? text) =>
        Uri.TryCreate(text?.Trim(), UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
            ? uri
            : null;

    public void Create(string serverUrl, MemberInfo info) =>
        Run(() => Connect(serverUrl, (connection, token) =>
            connection.InvokeAsync(nameof(ILobbyHub.CreateLobby), info, token)));

    public void Join(string serverUrl, string code, MemberInfo info) =>
        Run(() => Connect(serverUrl, (connection, token) =>
            connection.InvokeAsync(nameof(ILobbyHub.JoinLobby), code, info, token)));

    public void Approve(string memberId) => Call(nameof(ILobbyHub.ApproveMember), memberId);

    public void Remove(string memberId) => Call(nameof(ILobbyHub.RemoveMember), memberId);

    /// <summary>
    /// Sends a command to every member. Unlike the other calls it is never skipped for being busy: sends wait for each
    /// other, so a macro's lines arrive in order. Returns the reason if it failed, otherwise null.
    /// </summary>
    public Task<string?> SendCommand(string command)
    {
        error = null;
        lock (sync)
        {
            var connection = hub;
            return Enqueue(async _ =>
            {
                await Invoke(connection, nameof(ILobbyHub.SendCommand), command);
                OnSent?.Invoke(command);
            });
        }
    }

    /// <summary>Asks a member where they are. An answer raises <see cref="OnLocation"/>. Returns the reason if asking failed.</summary>
    public Task<string?> RequestLocation(string memberId) => Relay(nameof(ILobbyHub.RequestLocation), memberId);

    /// <summary>Tells one member where this player is. Returns the reason if it failed, otherwise null.</summary>
    public Task<string?> SendLocation(string memberId, MemberLocation location) =>
        Relay(nameof(ILobbyHub.SendLocation), memberId, location);

    /// <summary>For background traffic: never skipped, does not wait behind commands, and leaves <see cref="Error"/> alone.</summary>
    private Task<string?> Relay(string method, params object?[] arguments)
    {
        HubConnection? connection;
        lock (sync)
        {
            connection = hub;
        }

        return Task.Run(async () =>
        {
            try
            {
                await Invoke(connection, method, arguments);
                return null;
            }
            catch (Exception ex)
            {
                logError(ex, $"{method} failed.");
                return Describe(ex);
            }
        });
    }

    /// <summary>Holds back every command sent after this one.</summary>
    public void Wait(TimeSpan delay)
    {
        lock (sync)
        {
            _ = Enqueue(token => Task.Delay(delay, token));
        }
    }

    /// <summary>Call with the lock held. Whatever is still waiting when the lobby ends is dropped without an error.</summary>
    private Task<string?> Enqueue(Func<CancellationToken, Task> work)
    {
        var previous = lastSend;
        var token = sendCancel.Token;
        return lastSend = Task.Run(async () =>
        {
            await previous;
            try
            {
                token.ThrowIfCancellationRequested();
                await work(token);
                return null;
            }
            catch (Exception) when (token.IsCancellationRequested)
            {
                return null;
            }
            catch (Exception ex)
            {
                logError(ex, "Could not send a command.");
                return error = Describe(ex);
            }
        });
    }

    /// <summary>Unlike the other calls this is never skipped for being busy.</summary>
    public void Leave() => _ = Task.Run(LeaveAsync);

    public void Dispose()
    {
        try
        {
            Task.Run(LeaveAsync).Wait(TimeSpan.FromSeconds(2));
        }
        catch (Exception ex)
        {
            logError(ex, "Could not leave the lobby cleanly.");
        }
    }

    private async Task Connect(string serverUrl, Func<HubConnection, CancellationToken, Task> enter)
    {
        var url = ParseServerUrl(serverUrl) ?? throw new InvalidOperationException("Set an https:// server address first.");
        await CloseAsync(Detach(null));

        var connection = new HubConnectionBuilder()
            .WithUrl(new Uri(url, Protocol.HubPath), options =>
            {
                options.Transports = HttpTransportType.WebSockets;
                options.SkipNegotiation = true;
                options.AccessTokenProvider = () => Task.FromResult<string?>(sessionKey);
            })
            .WithAutomaticReconnect(new RetryPolicy())
            .Build();

        connection.On<LobbyState>(nameof(ILobbyClient.LobbyChanged), next => StateReceived(connection, next));
        connection.On<string>(nameof(ILobbyClient.LobbyClosed), reason => End(connection, reason));
        connection.On<string>(nameof(ILobbyClient.CommandReceived), command => CommandReceived(connection, command));
        connection.On<string>(nameof(ILobbyClient.LocationRequested), memberId =>
        {
            if (IsApproved(connection))
            {
                OnLocationRequested?.Invoke(memberId);
            }
        });
        connection.On<string, MemberLocation>(nameof(ILobbyClient.LocationReceived), (memberId, location) =>
        {
            if (IsApproved(connection) && location?.IsValid() == true)
            {
                OnLocation?.Invoke(memberId, location);
            }
        });
        connection.Reconnecting += _ => SetStatus(connection, LobbyStatus.Reconnecting);
        connection.Reconnected += _ => Resume(connection);
        connection.Closed += _ =>
        {
            End(connection, "Lost the connection to the server.");
            return Task.CompletedTask;
        };

        lock (sync)
        {
            hub = connection;
            status = LobbyStatus.Connecting;
        }

        try
        {
            using (var connectTimeout = new CancellationTokenSource(ConnectTimeout))
            {
                await connection.StartAsync(connectTimeout.Token);
            }

            using var timeout = new CancellationTokenSource(CallTimeout);
            await SetStatus(connection, LobbyStatus.Connected);
            await enter(connection, timeout.Token);
        }
        catch
        {
            await CloseAsync(Detach(connection));
            throw;
        }
    }

    private void Call(string method, string argument) => Run(() =>
    {
        HubConnection? connection;
        lock (sync)
        {
            connection = hub;
        }

        return Invoke(connection, method, argument);
    });

    private static async Task Invoke(HubConnection? connection, string method, params object?[] arguments)
    {
        if (connection?.State != HubConnectionState.Connected)
        {
            throw new InvalidOperationException("Not connected.");
        }

        using var timeout = new CancellationTokenSource(CallTimeout);
        await connection.InvokeCoreAsync(method, arguments, timeout.Token);
    }

    private void Run(Func<Task> work)
    {
        if (Interlocked.CompareExchange(ref busy, 1, 0) != 0)
        {
            return;
        }

        error = null;
        _ = Task.Run(async () =>
        {
            try
            {
                await work();
            }
            catch (Exception ex)
            {
                logError(ex, "Lobby request failed.");
                error = Describe(ex);
            }
            finally
            {
                Volatile.Write(ref busy, 0);
            }
        });
    }

    private async Task LeaveAsync()
    {
        var connection = Detach(null);
        try
        {
            if (connection?.State == HubConnectionState.Connected)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await connection.InvokeAsync(nameof(ILobbyHub.LeaveLobby), timeout.Token);
            }
        }
        catch (Exception ex)
        {
            logError(ex, "Could not tell the server we left.");
        }

        await CloseAsync(connection);
    }

    private async Task Resume(HubConnection connection)
    {
        try
        {
            using var timeout = new CancellationTokenSource(CallTimeout);
            if (await connection.InvokeAsync<bool>(nameof(ILobbyHub.ResumeLobby), timeout.Token))
            {
                await SetStatus(connection, LobbyStatus.Connected);
            }
            else
            {
                End(connection, "The lobby no longer exists.");
            }
        }
        catch (Exception ex)
        {
            logError(ex, "Could not rejoin the lobby.");
            End(connection, "Could not rejoin the lobby.");
        }
    }

    // Every callback checks that its connection is still the current one, so late messages from an old one are ignored.
    private void StateReceived(HubConnection connection, LobbyState next)
    {
        lock (sync)
        {
            if (hub == connection && (state is not { } current || next.Revision > current.Revision))
            {
                state = next;
            }
        }
    }

    private void CommandReceived(HubConnection connection, string command)
    {
        lock (sync)
        {
            if (hub != connection || state is not { IsApproved: true, IsHost: false })
            {
                return;
            }
        }

        OnCommand?.Invoke(command);
    }

    private bool IsApproved(HubConnection connection)
    {
        lock (sync)
        {
            return hub == connection && state is { IsApproved: true };
        }
    }

    private Task SetStatus(HubConnection connection, LobbyStatus next)
    {
        lock (sync)
        {
            if (hub == connection)
            {
                status = next;
            }
        }

        return Task.CompletedTask;
    }

    private void End(HubConnection connection, string reason)
    {
        if (Detach(connection) is { } detached)
        {
            error = reason;

            // Not awaited: disposing waits for the handler that called us.
            _ = Task.Run(() => CloseAsync(detached));
        }
    }

    /// <summary>Forgets the current connection, or does nothing if <paramref name="expected"/> is no longer it.</summary>
    private HubConnection? Detach(HubConnection? expected)
    {
        lock (sync)
        {
            if (expected is not null && hub != expected)
            {
                return null;
            }

            var connection = hub;
            hub = null;
            state = null;
            status = LobbyStatus.Disconnected;

            // Commands and waits queued for the old lobby must not leak into the next one.
            sendCancel.Cancel();
            sendCancel = new CancellationTokenSource();
            lastSend = Task.FromResult<string?>(null);
            return connection;
        }
    }

    private async Task CloseAsync(HubConnection? connection)
    {
        if (connection is null)
        {
            return;
        }

        try
        {
            await connection.DisposeAsync();
        }
        catch (Exception ex)
        {
            logError(ex, "Error while closing the connection.");
        }
    }

    private static string Describe(Exception ex)
    {
        // SignalR prefixes the server's message with the method and exception type.
        const string marker = "LobbyException: ";
        var index = ex.Message.IndexOf(marker, StringComparison.Ordinal);
        return index >= 0 ? ex.Message[(index + marker.Length)..]
            : ex is OperationCanceledException ? "The server did not respond in time."
            : ex.Message;
    }
}

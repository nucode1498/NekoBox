using System.Threading.RateLimiting;
using Microsoft.AspNetCore.SignalR;
using NekoBox.Common;

namespace NekoBox.Server;

public sealed class LobbyHub(LobbyStore store, LobbyNotifier notifier) : Hub<ILobbyClient>, ILobbyHub
{
    private const string KeyItem = "key";
    private const int MinKeyLength = 32;
    private const int MaxKeyLength = 128;

    private string Key => Context.Items[KeyItem] as string ?? throw new LobbyException("Not signed in.");

    public override async Task OnConnectedAsync()
    {
        const string scheme = "Bearer ";
        var header = Context.GetHttpContext()?.Request.Headers.Authorization.ToString() ?? "";
        var key = header.StartsWith(scheme, StringComparison.Ordinal) ? header[scheme.Length..] : "";
        if (key.Length is < MinKeyLength or > MaxKeyLength)
        {
            Context.Abort();
            return;
        }

        Context.Items[KeyItem] = key;
        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        if (Context.Items[KeyItem] is string key)
        {
            notifier.Send(store.Disconnected(key, Context.ConnectionId));
        }

        await base.OnDisconnectedAsync(exception);
    }

    public Task CreateLobby(MemberInfo info) => Send(store.Create(Key, Context.ConnectionId, info));

    public Task JoinLobby(string code, MemberInfo info) => Send(store.Join(Key, Context.ConnectionId, code, info));

    public Task<bool> ResumeLobby()
    {
        var outbox = store.Resume(Key, Context.ConnectionId);
        if (outbox is not null)
        {
            notifier.Send(outbox);
        }

        return Task.FromResult(outbox is not null);
    }

    public Task LeaveLobby() => Send(store.Leave(Key));

    public Task ApproveMember(string memberId) => Send(store.Approve(Key, memberId));

    public Task RemoveMember(string memberId) => Send(store.Remove(Key, memberId));

    public Task SendCommand(string command)
    {
        var targets = store.CommandTargets(Key);
        var clean = CommandText.Normalize(command) ?? throw new LobbyException("Commands must be one line starting with /.");
        notifier.SendCommand(targets, clean);
        return Task.CompletedTask;
    }

    public Task RequestLocation(string memberId)
    {
        var (connectionId, callerId) = store.Peer(Key, memberId);
        notifier.RequestLocation(connectionId, callerId);
        return Task.CompletedTask;
    }

    public Task SendLocation(string memberId, MemberLocation location)
    {
        var (connectionId, callerId) = store.Peer(Key, memberId);
        if (location?.IsValid() != true)
        {
            throw new LobbyException("That location is not valid.");
        }

        notifier.SendLocation(connectionId, callerId, location);
        return Task.CompletedTask;
    }

    private Task Send(Outbox outbox)
    {
        notifier.Send(outbox);
        return Task.CompletedTask;
    }
}

/// <summary>Delivers messages without waiting for them, so one slow client cannot hold up the caller.</summary>
public sealed class LobbyNotifier(IHubContext<LobbyHub, ILobbyClient> hub)
{
    public void Send(Outbox outbox)
    {
        foreach (var (connectionId, state) in outbox.Changed)
        {
            _ = hub.Clients.Client(connectionId).LobbyChanged(state);
        }

        foreach (var (connectionId, reason) in outbox.Closed)
        {
            _ = hub.Clients.Client(connectionId).LobbyClosed(reason);
        }
    }

    public void SendCommand(IReadOnlyList<string> connectionIds, string command) =>
        _ = hub.Clients.Clients(connectionIds).CommandReceived(command);

    public void RequestLocation(string connectionId, string fromId) =>
        _ = hub.Clients.Client(connectionId).LocationRequested(fromId);

    public void SendLocation(string connectionId, string fromId, MemberLocation location) =>
        _ = hub.Clients.Client(connectionId).LocationReceived(fromId, location);
}

/// <summary>Caps how fast one connection can call the hub.</summary>
public sealed class CallRateFilter : IHubFilter
{
    private const string LimiterItem = "limiter";

    public ValueTask<object?> InvokeMethodAsync(
        HubInvocationContext context, Func<HubInvocationContext, ValueTask<object?>> next)
    {
        // Calls on one connection run one at a time, so this needs no lock.
        if (context.Context.Items[LimiterItem] is not RateLimiter limiter)
        {
            context.Context.Items[LimiterItem] = limiter = new TokenBucketRateLimiter(new TokenBucketRateLimiterOptions
            {
                TokenLimit = 20,
                TokensPerPeriod = 5,
                ReplenishmentPeriod = TimeSpan.FromSeconds(1),
            });
        }

        using var lease = limiter.AttemptAcquire();
        return lease.IsAcquired ? next(context) : throw new LobbyException("Too many requests. Slow down.");
    }

    public Task OnDisconnectedAsync(
        HubLifetimeContext context, Exception? exception, Func<HubLifetimeContext, Exception?, Task> next)
    {
        (context.Context.Items[LimiterItem] as RateLimiter)?.Dispose();
        return next(context, exception);
    }
}

public sealed class ExpiryService(LobbyStore store, LobbyNotifier notifier) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            notifier.Send(store.RemoveExpired());
        }
    }
}

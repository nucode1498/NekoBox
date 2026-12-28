using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using NekoBox.Common;
using NekoBox.Lobby;
using Xunit;

namespace NekoBox.Server.Tests;

/// <summary>The plugin's real network client against the real server, over a real socket.</summary>
public sealed class EndToEndTests : IDisposable
{
    private readonly WebApplicationFactory<Program> factory;
    private readonly string url;
    private readonly List<LobbyClient> clients = [];

    public EndToEndTests()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        url = $"http://localhost:{port}";
        factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.UseSetting("Port", port.ToString()));
        factory.UseKestrel();
        factory.StartServer();
    }

    public void Dispose()
    {
        clients.ForEach(c => c.Dispose());
        factory.Dispose();
    }

    private LobbyClient NewClient()
    {
        var client = new LobbyClient((_, _) => { });
        clients.Add(client);
        return client;
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        for (var i = 0; i < 250; i++)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        Assert.Fail("Timed out waiting for: " + what);
    }

    [Fact]
    public async Task JoinApproveCommandRemove()
    {
        var host = NewClient();
        host.Create(url, new MemberInfo("Host Cat", "Gilgamesh"));
        await Until(() => host.State is not null && !host.IsBusy, "lobby created");

        var member = NewClient();
        var received = new ConcurrentQueue<string>();
        member.OnCommand += received.Enqueue;
        member.Join(url, host.State!.Code, new MemberInfo("Member Cat", "Tonberry"));
        await Until(() => member.State is not null && !member.IsBusy && host.State!.Pending.Count == 1, "join request");
        Assert.False(member.State!.IsApproved);

        host.SendCommand("/p too early");
        await Until(() => !host.IsBusy, "first command sent");
        host.Approve(host.State!.Pending[0].Id);
        await Until(() => !host.IsBusy && member.State is { IsApproved: true }, "approval");

        host.SendCommand("/p hello");
        await Until(() => !host.IsBusy && !received.IsEmpty, "command received");
        Assert.Equal(["/p hello"], received);

        member.SendCommand("/p not the host");
        await Until(() => member.Error is not null, "refusal");
        Assert.Equal("Only the host can do that.", member.Error);

        host.Remove(host.State!.Members.Single(m => !m.IsHost).Id);
        await Until(() => member.State is null, "removal");
        Assert.Equal("The host removed you.", member.Error);
    }

    [Fact]
    public async Task HostLeavingClosesLobby()
    {
        var host = NewClient();
        host.Create(url, new MemberInfo("Host Cat", "Gilgamesh"));
        await Until(() => host.State is not null, "lobby created");
        var member = NewClient();
        member.Join(url, host.State!.Code, new MemberInfo("Member Cat", "Tonberry"));
        await Until(() => member.State is not null, "join request");

        host.Leave();
        await Until(() => member.State is null && member.Error is not null, "lobby closed");
        Assert.Equal("The host closed the lobby.", member.Error);
        Assert.Null(host.State);
    }

    [Fact]
    public async Task MemberRejoinsAfterDroppedConnection()
    {
        using var proxy = new DroppableProxy(new Uri(url).Port);
        var host = NewClient();
        host.Create(url, new MemberInfo("Host Cat", "Gilgamesh"));
        await Until(() => host.State is not null, "lobby created");
        var member = NewClient();
        var received = new ConcurrentQueue<string>();
        member.OnCommand += received.Enqueue;
        member.Join(proxy.Url, host.State!.Code, new MemberInfo("Member Cat", "Tonberry"));
        await Until(() => !host.IsBusy && host.State!.Pending.Count == 1, "join request");
        host.Approve(host.State!.Pending[0].Id);
        await Until(() => !host.IsBusy && member.State is { IsApproved: true }, "approval");

        proxy.DropAll();
        await Until(() => host.State!.Members.Any(m => !m.IsOnline), "member shown offline");
        await Until(() => member.Status == LobbyStatus.Connected && host.State!.Members.All(m => m.IsOnline), "rejoin");

        host.SendCommand("/p welcome back");
        await Until(() => !received.IsEmpty, "command after rejoin");
    }

    [Fact]
    public async Task UnknownCodeIsRefused()
    {
        var client = NewClient();
        client.Join(url, JoinCode.Create(), new MemberInfo("Lost Cat", "Gilgamesh"));
        await Until(() => client.Error is not null && !client.IsBusy, "refusal");
        Assert.Equal("No lobby has that code.", client.Error);
        Assert.Equal(LobbyStatus.Disconnected, client.Status);
    }

    [Fact]
    public async Task IpShowsTheAddressUsedForRateLimiting()
    {
        using var http = new HttpClient();
        Assert.Equal("unknown", await http.GetStringAsync(url + "/ip", TestContext.Current.CancellationToken));
        http.DefaultRequestHeaders.Add("CF-Connecting-IP", "203.0.113.9");
        Assert.Equal("203.0.113.9", await http.GetStringAsync(url + "/ip", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task HealthCheckIsNotRateLimited()
    {
        using var http = new HttpClient();
        for (var i = 0; i < 80; i++)
        {
            using var response = await http.GetAsync(url, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
    }

    [Fact]
    public async Task ConnectionAttemptsAreRateLimited()
    {
        using var http = new HttpClient();
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 61; i++)
        {
            using var response = await http.GetAsync(url + Protocol.HubPath, TestContext.Current.CancellationToken);
            statuses.Add(response.StatusCode);
        }

        Assert.DoesNotContain(HttpStatusCode.TooManyRequests, statuses.Take(60));
        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[60]);
    }

    [Theory]
    [InlineData("https://example.com", true)]
    [InlineData("http://localhost:5210", true)]
    [InlineData("http://example.com", false)]
    [InlineData("example.com", false)]
    public void RequiresHttpsExceptOnThisPc(string text, bool valid) =>
        Assert.Equal(valid, LobbyClient.ParseServerUrl(text) is not null);
}

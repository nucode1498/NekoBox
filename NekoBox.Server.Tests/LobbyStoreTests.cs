using NekoBox.Common;
using Xunit;

namespace NekoBox.Server.Tests;

public class LobbyStoreTests
{
    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static readonly MemberInfo Info = new("Test Cat", "Gilgamesh");
    private readonly ManualTime time = new();
    private readonly LobbyStore store;
    private readonly string code;

    public LobbyStoreTests()
    {
        store = new LobbyStore(time);
        code = store.Create("host", "host-1", Info).Changed.Single().State.Code;
    }

    private string JoinPending(string key) =>
        store.Join(key, key + "-1", code, Info).Changed.Single(c => c.ConnectionId == key + "-1").State.SelfId;

    [Fact]
    public void PendingMemberSeesNobodyAndGetsNoCommands()
    {
        var state = store.Join("a", "a-1", code, Info).Changed.Single(c => c.ConnectionId == "a-1").State;
        Assert.False(state.IsApproved);
        Assert.Empty(state.Members);
        Assert.Empty(state.Pending);
        Assert.Empty(store.CommandTargets("host"));
    }

    [Fact]
    public void ApprovedMemberGetsCommandsButCannotActAsHost()
    {
        var id = JoinPending("a");
        store.Approve("host", id);
        Assert.Equal(["a-1"], store.CommandTargets("host"));
        Assert.Throws<LobbyException>(() => store.CommandTargets("a"));
        Assert.Throws<LobbyException>(() => store.Approve("a", id));
        Assert.Throws<LobbyException>(() => store.Remove("a", id));
    }

    [Fact]
    public void OnlyApprovedMembersOfOneLobbyReachEachOther()
    {
        var hostId = store.Resume("host", "host-1")!.Changed.Single().State.SelfId;
        var a = JoinPending("a");
        Assert.Throws<LobbyException>(() => store.Peer("a", hostId));
        Assert.Throws<LobbyException>(() => store.Peer("host", a));

        store.Approve("host", a);
        Assert.Equal(("host-1", a), store.Peer("a", hostId));
        Assert.Equal(("a-1", hostId), store.Peer("host", a));
        Assert.Throws<LobbyException>(() => store.Peer("a", a));

        store.Create("other", "other-1", Info);
        Assert.Throws<LobbyException>(() => store.Peer("other", a));

        store.Disconnected("a", "a-1");
        Assert.Throws<LobbyException>(() => store.Peer("host", a));
    }

    [Theory]
    [InlineData(815u, 120.5f, true)]
    [InlineData(0u, 120.5f, false)]
    [InlineData(815u, float.NaN, false)]
    [InlineData(815u, float.PositiveInfinity, false)]
    public void ChecksLocations(uint territory, float x, bool valid) =>
        Assert.Equal(valid, new MemberLocation(territory, x, 0, 0).IsValid());

    [Fact]
    public void HostCannotTouchAnotherLobby()
    {
        store.Create("other", "other-1", Info);
        Assert.Throws<LobbyException>(() => store.Approve("other", JoinPending("a")));
    }

    [Fact]
    public void MemberKeepsPlaceIfBackInTime()
    {
        store.Approve("host", JoinPending("a"));
        store.Disconnected("a", "a-1");
        Assert.Empty(store.CommandTargets("host"));

        time.Now += Protocol.ReconnectGrace / 2;
        Assert.NotNull(store.Resume("a", "a-2"));
        store.Disconnected("a", "a-1"); // The old connection's close arrives late.
        time.Now += Protocol.ReconnectGrace * 2;
        store.RemoveExpired();
        Assert.Equal(["a-2"], store.CommandTargets("host"));
    }

    [Fact]
    public void ExpiredHostClosesLobby()
    {
        store.Approve("host", JoinPending("a"));
        store.Disconnected("host", "host-1");
        time.Now += Protocol.ReconnectGrace;
        Assert.Equal("a-1", store.RemoveExpired().Closed.Single().ConnectionId);
        Assert.Null(store.Resume("host", "host-2"));
        Assert.Throws<LobbyException>(() => JoinPending("b"));
    }

    [Theory]
    [InlineData("/p hello", "/p hello")]
    [InlineData("  /echo hi ", "/echo hi")]
    [InlineData("hello", null)]
    [InlineData("/", null)]
    [InlineData("/ p", null)]
    [InlineData("/p hi\n/shout hi", null)]
    [InlineData(null, null)]
    public void NormalizesCommands(string? input, string? expected) => Assert.Equal(expected, CommandText.Normalize(input));

    [Fact]
    public void JoinCodeSurvivesFormatting()
    {
        var created = JoinCode.Create();
        Assert.Equal(created, JoinCode.Normalize(" " + JoinCode.Format(created).ToLowerInvariant()));
    }
}

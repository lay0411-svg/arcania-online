using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using Server.Security;
using Xunit;

namespace Server.Tests;

/// <summary>
/// The 20-second reconnect grace must not hand a live session to whoever knows its network id: a reattach is only
/// accepted from the network address the session authenticated from, and a refused attempt leaves the grace window
/// intact so the real client can still come back.
/// </summary>
public sealed class ReconnectHijackTests {
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 9, 0, 0, TimeSpan.Zero);
    private static readonly IPAddress PlayerAddress = IPAddress.Parse("203.0.113.10");
    private static readonly IPAddress AttackerAddress = IPAddress.Parse("198.51.100.77");
    private readonly ConcurrentDictionary<string, PlayerSession> byNetworkId = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<Guid, PlayerSession> byServerId = new();

    [Fact]
    public void SameAddress_CanReattach() {
        var session = OpenSessionInGrace(PlayerAddress);

        var reconnect = Authenticate("user-1", "Hyeon", PlayerAddress, Now.AddSeconds(3));

        Assert.True(reconnect.Succeeded);
        Assert.True(reconnect.IsReconnect);
        Assert.Same(session, reconnect.Session);
        Assert.Same(session, byNetworkId["user-1"]);
    }

    [Fact]
    public void DifferentAddress_CannotReattach() {
        var session = OpenSessionInGrace(PlayerAddress);

        var hijack = Authenticate("user-1", "Hyeon", AttackerAddress, Now.AddSeconds(3));

        Assert.False(hijack.Succeeded);
        Assert.Equal("Reconnect came from a different network address.", hijack.ErrorMessage);
        lock (session.SyncRoot) {
            Assert.Null(session.WebSocket);
            Assert.NotNull(session.DisconnectDeadlineUtc);
            Assert.False(session.CleanupStarted);
        }
    }

    [Fact]
    public void RefusedHijack_LeavesTheRealPlayerAbleToReconnect() {
        var session = OpenSessionInGrace(PlayerAddress);

        Assert.False(Authenticate("user-1", "Hyeon", AttackerAddress, Now.AddSeconds(2)).Succeeded);

        var reconnect = Authenticate("user-1", "Hyeon", PlayerAddress, Now.AddSeconds(4));

        Assert.True(reconnect.Succeeded);
        Assert.Same(session, reconnect.Session);
    }

    [Fact]
    public void Ipv4MappedIpv6Address_CountsAsTheSameAddress() {
        var session = OpenSessionInGrace(PlayerAddress);

        var reconnect = Authenticate("user-1", "Hyeon", PlayerAddress.MapToIPv6(), Now.AddSeconds(3));

        Assert.True(reconnect.Succeeded);
        Assert.Same(session, reconnect.Session);
    }

    [Fact]
    public void Ipv6_SamePrefix64_CanReattach_RotatedInterfaceId() {
        var recorded = IPAddress.Parse("2001:db8:1234:5678:aaaa:bbbb:cccc:dddd");
        var rotated = IPAddress.Parse("2001:db8:1234:5678:1111:2222:3333:4444");
        var session = OpenSessionInGrace(recorded);

        var reconnect = Authenticate("user-1", "Hyeon", rotated, Now.AddSeconds(3));

        Assert.True(reconnect.Succeeded);
        Assert.Same(session, reconnect.Session);
    }

    [Fact]
    public void Ipv6_DifferentPrefix64_IsRefused() {
        OpenSessionInGrace(IPAddress.Parse("2001:db8:1234:5678::1"));

        var hijack = Authenticate("user-1", "Hyeon", IPAddress.Parse("2001:db8:9999:0001::2"), Now.AddSeconds(3));

        Assert.False(hijack.Succeeded);
        Assert.Equal("Reconnect came from a different network address.", hijack.ErrorMessage);
    }

    [Fact]
    public void UnknownRecordedAddress_CannotBeCompared_AndIsAllowed() {
        // Documented limit: without a recorded address (e.g. a transport with no remote endpoint) the check abstains.
        var session = OpenSessionInGrace(null);

        var reconnect = Authenticate("user-1", "Hyeon", AttackerAddress, Now.AddSeconds(3));

        Assert.True(reconnect.Succeeded);
        Assert.Same(session, reconnect.Session);
    }

    [Fact]
    public void FirstConnection_RecordsTheAuthenticatingAddress() {
        var result = Authenticate("user-1", "Hyeon", PlayerAddress, Now);

        Assert.True(result.Succeeded);
        Assert.Equal(PlayerAddress, result.Session!.RemoteAddress);
        Assert.Equal("203.0.113.10", ReconnectAddressPolicy.Describe(result.Session.RemoteAddress));
    }

    private PlayerSession OpenSessionInGrace(IPAddress? address) {
        var opened = Authenticate("user-1", "Hyeon", address, Now);
        Assert.True(opened.Succeeded);
        var session = opened.Session!;
        lock (session.SyncRoot) {
            session.WebSocket = null;
            session.DisconnectDeadlineUtc = Now.AddSeconds(20);
        }

        return session;
    }

    private SessionOpenResult Authenticate(string networkId, string characterName, IPAddress? address, DateTimeOffset now) {
        return SessionAuthenticator.TryOpenSession(
            networkId,
            characterName,
            "aresden",
            new ClientWebSocket(),
            isGm: false,
            byNetworkId,
            byServerId,
            now,
            address);
    }
}

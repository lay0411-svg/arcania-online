using System.Collections.Concurrent;
using System.Net.WebSockets;
using Xunit;

namespace Server.Tests;

/// <summary>
/// Session creation and reconnect rules moved into <see cref="SessionAuthenticator"/>: one live connection per
/// network id, a grace window for reconnects, and the admin flag resolved at authenticate time.
/// </summary>
public sealed class SessionAuthenticatorTests {
    private readonly ConcurrentDictionary<string, PlayerSession> byNetworkId = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, PlayerSession> byServerId = new();
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void FirstAttempt_CreatesSession() {
        var result = Authenticate("user-1", "Hyeon", isGm: false, Now);

        Assert.True(result.Succeeded);
        Assert.False(result.IsReconnect);
        Assert.Null(result.ErrorMessage);
        var session = Assert.IsType<PlayerSession>(result.Session);
        Assert.Equal("user-1", session.NetworkId);
        Assert.Equal("Hyeon", session.CharacterName);
        Assert.Equal("aresden", session.CurrentGameWorldId);
        Assert.False(session.IsGm);
        Assert.Same(session, byNetworkId["user-1"]);
        Assert.Same(session, byServerId[session.SessionId]);
    }

    [Fact]
    public void GmNetworkId_MarksSessionAsGm() {
        var result = Authenticate("gm-1", "Operator", isGm: true, Now);

        Assert.True(result.Succeeded);
        Assert.True(result.Session!.IsGm);
    }

    [Fact]
    public void MissingNetworkId_IsRejected() {
        var result = Authenticate("   ", "Hyeon", isGm: false, Now);

        Assert.False(result.Succeeded);
        Assert.Equal("Authentication id is required.", result.ErrorMessage);
        Assert.Empty(byNetworkId);
    }

    [Fact]
    public void MissingCharacterName_IsRejected() {
        var result = Authenticate("user-1", "   ", isGm: false, Now);

        Assert.False(result.Succeeded);
        Assert.Equal("Character name is required.", result.ErrorMessage);
        Assert.Empty(byNetworkId);
    }

    [Fact]
    public void CharacterName_IsTrimmed() {
        var result = Authenticate("user-1", "  Hyeon  ", isGm: false, Now);

        Assert.True(result.Succeeded);
        Assert.Equal("Hyeon", result.Session!.CharacterName);
    }

    [Fact]
    public void SecondLiveConnection_IsRejected() {
        var first = Authenticate("user-1", "Hyeon", isGm: false, Now);
        Assert.True(first.Succeeded);

        var second = Authenticate("user-1", "Hyeon", isGm: false, Now);

        Assert.False(second.Succeeded);
        Assert.Equal("This player is already connected.", second.ErrorMessage);
    }

    [Fact]
    public void InsideGraceWindow_ReconnectReusesSession() {
        var first = Authenticate("user-1", "Hyeon", isGm: false, Now);
        var session = first.Session!;
        var newSocket = new ClientWebSocket();
        lock (session.SyncRoot) {
            session.WebSocket = null;
            session.DisconnectDeadlineUtc = Now.AddSeconds(20);
        }

        // A reattach continues the same character, so the name must match; a different name is rejected
        // (ReconnectHijackTests / CharacterNameSecurityTests cover that attempt).
        var reconnect = Authenticate("user-1", "Hyeon", isGm: true, Now.AddSeconds(5), newSocket);

        Assert.True(reconnect.Succeeded);
        Assert.True(reconnect.IsReconnect);
        Assert.Same(session, reconnect.Session);
        Assert.Same(newSocket, session.WebSocket);
        Assert.Null(session.DisconnectDeadlineUtc);
        Assert.False(session.CleanupStarted);
        Assert.Equal("Hyeon", session.CharacterName);
        Assert.True(session.IsGm, "GM authority is resolved again from the allowlist on every authenticate");
        Assert.Single(byServerId);
    }

    [Fact]
    public void ExpiredGraceWindow_IsRejectedAndMarkedForCleanup() {
        var first = Authenticate("user-1", "Hyeon", isGm: false, Now);
        var session = first.Session!;
        lock (session.SyncRoot) {
            session.WebSocket = null;
            session.DisconnectDeadlineUtc = Now.AddSeconds(-1);
        }

        var reconnect = Authenticate("user-1", "Hyeon", isGm: false, Now);

        Assert.False(reconnect.Succeeded);
        Assert.Equal("Reconnect window has expired.", reconnect.ErrorMessage);
        Assert.True(session.CleanupStarted);
    }

    [Fact]
    public void CleanupAlreadyStarted_IsRejected() {
        var first = Authenticate("user-1", "Hyeon", isGm: false, Now);
        var session = first.Session!;
        lock (session.SyncRoot) {
            session.WebSocket = null;
            session.DisconnectDeadlineUtc = Now.AddSeconds(20);
            session.CleanupStarted = true;
        }

        var reconnect = Authenticate("user-1", "Hyeon", isGm: false, Now.AddSeconds(2));

        Assert.False(reconnect.Succeeded);
        Assert.Equal("Reconnect window has expired.", reconnect.ErrorMessage);
    }

    [Fact]
    public void SessionWithoutDeadline_IsTreatedAsConnected() {
        var first = Authenticate("user-1", "Hyeon", isGm: false, Now);
        var session = first.Session!;
        lock (session.SyncRoot) {
            session.WebSocket = null;
            session.DisconnectDeadlineUtc = null;
        }

        var reconnect = Authenticate("user-1", "Hyeon", isGm: false, Now.AddSeconds(1));

        Assert.False(reconnect.Succeeded);
        Assert.Equal("This player is already connected.", reconnect.ErrorMessage);
    }

    private SessionOpenResult Authenticate(
        string networkId,
        string characterName,
        bool isGm,
        DateTimeOffset now,
        WebSocket? socket = null) {
        return SessionAuthenticator.TryOpenSession(
            networkId,
            characterName,
            "aresden",
            socket ?? new ClientWebSocket(),
            isGm,
            byNetworkId,
            byServerId,
            now);
    }
}

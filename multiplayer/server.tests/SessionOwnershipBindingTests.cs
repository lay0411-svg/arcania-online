using System.Collections.Concurrent;
using System.Net.WebSockets;
using Xunit;

namespace Server.Tests;

/// <summary>
/// Phase 1-3 session binding: a session carries the account and character a ticket proved, one character is one session,
/// a reattach must come from the same account, and closing a socket clears the connection's authentication binding.
/// </summary>
public sealed class SessionOwnershipBindingTests {
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 9, 30, 0, TimeSpan.Zero);
    private const string CharacterId = "0123456789abcdef0123456789abcdef";
    private readonly ConcurrentDictionary<string, PlayerSession> byNetworkId = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<Guid, PlayerSession> byServerId = new();

    [Fact]
    public void FirstConnection_StoresTheAccountAndCharacterTheTicketProved() {
        var result = Authenticate(CharacterId, "Aragorn", accountId: 7, characterId: CharacterId, isGm: false, Now);

        Assert.True(result.Succeeded);
        var session = result.Session!;
        Assert.Equal(CharacterId, session.NetworkId);
        Assert.Equal(7, session.AccountId);
        Assert.Equal(CharacterId, session.CharacterId);
        Assert.True(session.IsAuthenticated);
        Assert.False(session.IsGm);
    }

    [Fact]
    public void DirectSessionWithoutAccountBinding_IsNotAuthenticated() {
        var result = Authenticate("legacy-key", "Aragorn", accountId: 0, characterId: null, isGm: false, Now);

        Assert.True(result.Succeeded);
        Assert.False(result.Session!.IsAuthenticated);
        Assert.Equal(0, result.Session.AccountId);
        Assert.Equal(string.Empty, result.Session.CharacterId);
    }

    [Fact]
    public void ClearAuthentication_DropsTheBinding_AndAFreshTicketRebindsTheSameSessionOnReconnect() {
        var opened = Authenticate(CharacterId, "Aragorn", accountId: 7, characterId: CharacterId, isGm: false, Now);
        var session = opened.Session!;
        lock (session.SyncRoot) {
            session.WebSocket = null;
            session.DisconnectDeadlineUtc = Now.AddSeconds(20);
            session.ClearAuthentication(); // what the WebSocket teardown does after saving
        }

        Assert.False(session.IsAuthenticated);

        var reconnect = Authenticate(CharacterId, "Aragorn", accountId: 7, characterId: CharacterId, isGm: true, Now.AddSeconds(3));

        Assert.True(reconnect.Succeeded);
        Assert.True(reconnect.IsReconnect);
        Assert.Same(session, reconnect.Session);
        Assert.Equal(7, session.AccountId);
        Assert.Equal(CharacterId, session.CharacterId);
        Assert.True(session.IsAuthenticated);
        Assert.True(session.IsGm, "GM authority is resolved again on every handshake");
        Assert.Single(byServerId);
    }

    [Fact]
    public void ReconnectFromAnotherAccount_IsRefused_AndLeavesTheGraceWindowIntact() {
        var opened = Authenticate(CharacterId, "Aragorn", accountId: 7, characterId: CharacterId, isGm: false, Now);
        var session = opened.Session!;
        lock (session.SyncRoot) {
            session.WebSocket = null;
            session.DisconnectDeadlineUtc = Now.AddSeconds(20);
        }

        var hijack = Authenticate(CharacterId, "Aragorn", accountId: 8, characterId: CharacterId, isGm: false, Now.AddSeconds(2));

        Assert.False(hijack.Succeeded);
        Assert.Equal("Reconnect does not match this session.", hijack.ErrorMessage);
        lock (session.SyncRoot) {
            Assert.Null(session.WebSocket);
            Assert.Equal(7, session.AccountId);
            Assert.False(session.CleanupStarted);
        }

        var legitimate = Authenticate(CharacterId, "Aragorn", accountId: 7, characterId: CharacterId, isGm: false, Now.AddSeconds(4));
        Assert.True(legitimate.Succeeded);
        Assert.Same(session, legitimate.Session);
    }

    [Fact]
    public void ReconnectWithADifferentCharacterForTheSameAccount_IsRefused() {
        var otherCharacter = "fedcba9876543210fedcba9876543210";
        var opened = Authenticate(CharacterId, "Aragorn", accountId: 7, characterId: CharacterId, isGm: false, Now);
        var session = opened.Session!;
        lock (session.SyncRoot) {
            session.WebSocket = null;
            session.DisconnectDeadlineUtc = Now.AddSeconds(20);
        }

        var mismatch = Authenticate(CharacterId, "Aragorn", accountId: 7, characterId: otherCharacter, isGm: false, Now.AddSeconds(2));

        Assert.False(mismatch.Succeeded);
        Assert.Equal("Reconnect does not match this session.", mismatch.ErrorMessage);
    }

    [Fact]
    public void SecondLiveConnectionForTheSameCharacter_IsRefused() {
        Assert.True(Authenticate(CharacterId, "Aragorn", accountId: 7, characterId: CharacterId, isGm: false, Now).Succeeded);

        var second = Authenticate(CharacterId, "Aragorn", accountId: 7, characterId: CharacterId, isGm: false, Now);

        Assert.False(second.Succeeded);
        Assert.Equal("This player is already connected.", second.ErrorMessage);
        Assert.Single(byNetworkId);
    }

    private SessionOpenResult Authenticate(
        string networkId,
        string characterName,
        long accountId,
        string? characterId,
        bool isGm,
        DateTimeOffset now) {
        return SessionAuthenticator.TryOpenSession(
            networkId,
            characterName,
            "aresden",
            new ClientWebSocket(),
            isGm,
            byNetworkId,
            byServerId,
            now,
            accountId: accountId,
            characterId: characterId);
    }
}

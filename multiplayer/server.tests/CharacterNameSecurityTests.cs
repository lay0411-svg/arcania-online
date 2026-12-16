using System.Collections.Concurrent;
using System.Net.WebSockets;
using Mmorpg.Network;
using Server.Security;
using Server.Tests.Infrastructure;
using Server.World;
using Server.World.Global;
using Xunit;

namespace Server.Tests;

/// <summary>
/// A character name is server-held identity: it is validated at authenticate, a saved character keeps the name it was
/// created with, another live session cannot use the same name, and chat shows the name the server assigned rather than
/// anything a client can send later.
/// </summary>
public sealed class CharacterNameSecurityTests {
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 9, 0, 0, TimeSpan.Zero);
    private readonly ConcurrentDictionary<string, PlayerSession> byNetworkId = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<Guid, PlayerSession> byServerId = new();

    [Theory]
    [InlineData("Hyeon\r\nGM")]
    [InlineData("Hyeon\u0007")]
    [InlineData("\u0000")]
    public void ControlCharacters_AreRejected(string name) {
        var result = Authenticate("user-1", name);

        Assert.False(result.Succeeded);
        Assert.Equal("Character name contains invalid characters.", result.ErrorMessage);
    }

    [Fact]
    public void OverlongName_IsRejected_AndLimitIsAccepted() {
        var atLimit = new string('가', PlayerIdentity.MaxCharacterNameLength);
        var overLimit = new string('가', PlayerIdentity.MaxCharacterNameLength + 1);

        Assert.True(Authenticate("user-1", atLimit).Succeeded);
        var rejected = Authenticate("user-2", overLimit);
        Assert.False(rejected.Succeeded);
        Assert.Contains("cannot exceed", rejected.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void WhitespaceIsCollapsed() {
        var result = Authenticate("user-1", "  Hyeon    Kim ");

        Assert.True(result.Succeeded);
        Assert.Equal("Hyeon Kim", result.Session!.CharacterName);
    }

    [Fact]
    public void SameNameOnAnotherLiveSession_IsRejected() {
        Assert.True(Authenticate("user-1", "Hyeon").Succeeded);

        var duplicate = Authenticate("user-2", "  hyeon ");

        Assert.False(duplicate.Succeeded);
        Assert.Equal("That character name is already in use.", duplicate.ErrorMessage);
    }

    [Fact]
    public void NameIsReleasedWhenTheOtherSessionIsBeingCleanedUp() {
        var first = Authenticate("user-1", "Hyeon");
        lock (first.Session!.SyncRoot) {
            first.Session.WebSocket = null;
            first.Session.DisconnectDeadlineUtc = Now.AddSeconds(-1);
            first.Session.CleanupStarted = true;
        }

        var second = Authenticate("user-2", "Hyeon");

        Assert.True(second.Succeeded);
        Assert.Equal("Hyeon", second.Session!.CharacterName);
    }

    [Fact]
    public void ReconnectWithAnotherName_IsRejected() {
        var first = Authenticate("user-1", "Hyeon");
        var session = first.Session!;
        lock (session.SyncRoot) {
            session.WebSocket = null;
            session.DisconnectDeadlineUtc = Now.AddSeconds(20);
        }

        var impostor = Authenticate("user-1", "GmOperator", Now.AddSeconds(2));

        Assert.False(impostor.Succeeded);
        Assert.Equal("Reconnect name does not match this character.", impostor.ErrorMessage);
        Assert.Equal("Hyeon", session.CharacterName);
        lock (session.SyncRoot) {
            Assert.Null(session.WebSocket);
        }
    }

    [Fact]
    public void StoredCharacterName_WinsOverAClientSuppliedName() {
        Assert.Equal("Hyeon", PlayerIdentity.ResolveStoredCharacterName("Hyeon", "GmOperator"));
        Assert.Equal("Hyeon", PlayerIdentity.ResolveStoredCharacterName("  Hyeon  ", "Hyeon2"));
        Assert.Equal("Fresh", PlayerIdentity.ResolveStoredCharacterName(null, "Fresh"));
        Assert.Equal("Fresh", PlayerIdentity.ResolveStoredCharacterName("   ", "Fresh"));
    }

    [Fact]
    public async Task Chat_ShowsTheServerAssignedName_NotALaterClientName() {
        using var worker = new WorldWorker("global-test", TimeSpan.FromMilliseconds(20));
        var global = new GlobalWorld("global", ServerTestData.Instance.Settings);
        global.AttachToWorker(worker);
        var sender = new TestSession(Guid.NewGuid(), "Hyeon", isGm: false);
        var listener = new TestSession(Guid.NewGuid(), "Watcher", isGm: false);
        await ConnectAsync(global, sender, "Hyeon");
        await ConnectAsync(global, listener, "Watcher");

        await SendChatAsync(global, sender, "hello");
        Assert.Equal("Hyeon", ChatFrom(listener, "hello").SenderCharacterName);

        // A reconnecting client claims another name; the global world keeps the name the server assigned.
        await global.EnqueueAsync(new GlobalPlayerReconnectedMessage(sender.SessionId, sender.Capture, "GmOperator"));
        global.ProcessPendingMessages();

        await SendChatAsync(global, sender, "second");
        Assert.Equal("Hyeon", ChatFrom(listener, "second").SenderCharacterName);
    }

    private static async Task ConnectAsync(GlobalWorld global, TestSession session, string name) {
        await global.EnqueueAsync(new GlobalPlayerConnectedMessage(session.SessionId, session.Capture, name));
        global.ProcessPendingMessages();
    }

    private static async Task SendChatAsync(GlobalWorld global, TestSession session, string text) {
        await global.EnqueueAsync(new GlobalClientPacketMessage(
            session.SessionId,
            new ClientMessage { ChatMessageSendRequest = new ChatMessageSendRequest { Message = text } }));
        global.ProcessPendingMessages();
    }

    private static ChatMessageReceived ChatFrom(TestSession session, string text) {
        return session.All<ChatMessageReceived>().Last(message => message.Message == text);
    }

    private SessionOpenResult Authenticate(string networkId, string characterName, DateTimeOffset? now = null) {
        return SessionAuthenticator.TryOpenSession(
            networkId,
            characterName,
            "aresden",
            new ClientWebSocket(),
            isGm: false,
            byNetworkId,
            byServerId,
            now ?? Now);
    }
}

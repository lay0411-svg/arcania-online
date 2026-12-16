using System.Collections.Concurrent;
using System.Net.WebSockets;
using Mmorpg.Network;
using Server.Admin;
using Server.Security;
using Server.Tests.Infrastructure;
using Xunit;

namespace Server.Tests;

/// <summary>
/// GM identity must be one player, one session, one save file: spelling variants of a network id (case, surrounding
/// whitespace) used to open a second live session and a second <c>Chars/*.json</c>. The same tests pin the other half of
/// the GM story: the in-world flag follows the server-resolved session authority across a reconnect and a world transfer.
/// </summary>
public sealed class GmSessionAuthorityTests {
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 9, 0, 0, TimeSpan.Zero);
    private readonly ConcurrentDictionary<string, PlayerSession> byNetworkId = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, PlayerSession> byServerId = new();

    [Fact]
    public void SpellingVariantsOfOneId_ShareOneSession() {
        var first = Authenticate("GM-1", "Operator", isGm: true, Now);
        Assert.True(first.Succeeded);
        Assert.Equal("gm-1", first.Session!.NetworkId);

        var second = Authenticate("  gm-1  ", "Operator", isGm: true, Now);

        Assert.False(second.Succeeded);
        Assert.Equal("This player is already connected.", second.ErrorMessage);
        Assert.Single(byNetworkId);
        Assert.Single(byServerId);
    }

    [Fact]
    public void SpellingVariant_ReattachesTheSameSessionInsideGrace() {
        var first = Authenticate("GM-1", "Operator", isGm: true, Now);
        var session = first.Session!;
        lock (session.SyncRoot) {
            session.WebSocket = null;
            session.DisconnectDeadlineUtc = Now.AddSeconds(20);
        }

        var reconnect = Authenticate(" gm-1 ", "Operator", isGm: true, Now.AddSeconds(4));

        Assert.True(reconnect.Succeeded);
        Assert.True(reconnect.IsReconnect);
        Assert.Same(session, reconnect.Session);
        Assert.Single(byServerId);
    }

    [Fact]
    public void GmAllowlistMatchesVariants() {
        var admin = new AdminConfig(new[] { " GM-1 " });

        Assert.True(GmAccess.IsGm(admin, "gm-1"));
        Assert.True(GmAccess.IsGm(admin, "GM-1"));
        Assert.True(GmAccess.IsGm(admin, "  Gm-1 "));
        Assert.False(GmAccess.IsGm(admin, "gm-2"));
    }

    [Fact]
    public void SavePath_IsOneFilePerPlayerRegardlessOfSpelling() {
        var canonical = PlayerIdentity.CreatePlayerSavePath("Chars.dev", "gm-1");
        var variant = PlayerIdentity.CreatePlayerSavePath("Chars.dev", "  GM-1  ");
        var padded = PlayerIdentity.CreatePlayerSavePath("Chars.dev", "gm-1 ");

        Assert.NotNull(canonical);
        Assert.Equal(canonical, variant);
        Assert.Equal(canonical, padded);
        Assert.EndsWith("gm-1.json", canonical, StringComparison.Ordinal);
    }

    [Fact]
    public void SavePath_RejectsIdsThatCannotBeFileNames() {
        Assert.Null(PlayerIdentity.CreatePlayerSavePath("Chars.dev", "  "));
        Assert.Null(PlayerIdentity.CreatePlayerSavePath("Chars.dev", "../escape"));
        Assert.Null(PlayerIdentity.CreatePlayerSavePath("Chars.dev", "a/b"));
        Assert.Null(PlayerIdentity.CreatePlayerSavePath("Chars.dev", null));
    }

    [Fact]
    public void NetworkIdWithControlCharacters_IsRejected() {
        Assert.False(PlayerIdentity.TryNormalizeNetworkId("gm\n1", out _, out var error));
        Assert.Equal("Authentication id contains invalid characters.", error);
        Assert.False(PlayerIdentity.TryNormalizeNetworkId("gm\u00001", out _, out _));
    }

    [Fact]
    public void OverlongNetworkId_IsRejected() {
        var tooLong = new string('a', PlayerIdentity.MaxNetworkIdLength + 1);

        Assert.False(PlayerIdentity.TryNormalizeNetworkId(tooLong, out _, out var error));
        Assert.Contains("cannot exceed", error, StringComparison.Ordinal);
    }

    [Fact]
    public void Reconnect_AppliesNewlyGrantedGmAuthority() {
        using var world = new TestWorld();
        var session = world.JoinPlayer("Operator", isGm: false);
        Assert.False(world.Player(session).IsGm);

        world.Disconnect(session);
        world.Reconnect(session, isGm: true);

        Assert.True(world.Player(session).IsGm);
        world.Send(session, CreateItem(world.Data.PlainItemId));
        Assert.True(session.Has<ItemAddedToBag>(), "a reconnect that the server resolves as GM must be able to use admin packets");
    }

    [Fact]
    public void Reconnect_DropsRevokedGmAuthority() {
        using var world = new TestWorld();
        var session = world.JoinPlayer("Operator", isGm: true);
        Assert.True(world.Player(session).IsGm);

        world.Disconnect(session);
        world.Reconnect(session, isGm: false);

        Assert.False(world.Player(session).IsGm);
        world.Send(session, CreateItem(world.Data.PlainItemId));
        Assert.False(session.Has<ItemAddedToBag>());
    }

    [Fact]
    public void TransferIn_KeepsGmAuthority() {
        using var world = new TestWorld();
        var session = world.TransferIn("Operator", isGm: true);

        Assert.True(world.Player(session).IsGm);
        world.Send(session, CreateItem(world.Data.PlainItemId));
        Assert.True(session.Has<ItemAddedToBag>(), "GM authority must survive a portal transfer into another world");
    }

    [Fact]
    public void TransferIn_WithoutGmAuthority_IsRejectedForAdminPackets() {
        using var world = new TestWorld();
        var session = world.TransferIn("Tester", isGm: false);

        Assert.False(world.Player(session).IsGm);
        world.Send(session, CreateItem(world.Data.PlainItemId));
        Assert.False(session.Has<ItemAddedToBag>());
    }

    private static ClientMessage CreateItem(int itemId) {
        return new ClientMessage {
            CreateItemRequest = new CreateItemRequest { ItemId = itemId },
        };
    }

    private SessionOpenResult Authenticate(string networkId, string characterName, bool isGm, DateTimeOffset now) {
        return SessionAuthenticator.TryOpenSession(
            networkId,
            characterName,
            "aresden",
            new ClientWebSocket(),
            isGm,
            byNetworkId,
            byServerId,
            now);
    }
}

using Mmorpg.Network;
using Server;
using Server.Helpers;
using Server.Tests.Infrastructure;
using Xunit;

namespace Server.Tests;

/// <summary>
/// Portal travel must be validated by the server, never by the client's <c>validate_teleport</c> flag: a modified
/// client that sends <c>false</c> (or a world id it never stood on) must not be able to move its character to an
/// arbitrary world. The only free transfer is the server-side GM exception, keyed off
/// <see cref="Server.World.Game.GameWorldPlayer.IsGm"/>.
/// </summary>
public sealed class PortalValidationTests {
    private const string RemoteWorldId = "promiseland";
    private static readonly WorldLocationConfig RemoteSpawn = new(141, 227);

    [Fact]
    public void NonGm_FlagFalse_WithoutPortal_IsRejected() {
        using var world = CreateWorldWithPortalAwayFromSpawn(out var portalCell);
        var session = world.JoinPlayer("Tester");
        var player = world.Player(session);
        Assert.True(
            Location.GetDistance(player.PosX, player.PosY, portalCell.X, portalCell.Y) > 3,
            $"fixture expected the player to spawn away from the portal cell ({portalCell.X},{portalCell.Y}).");

        world.Send(session, WorldChange(RemoteWorldId, world.Arena.Id, validateTeleport: false));

        Assert.Empty(session.WorldChangeRequests);
        Assert.Contains(
            session.All<SendMessage>(),
            notice => notice.Message.Contains("not standing on a portal", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void NonGm_FlagTrue_WithoutPortal_IsRejected() {
        using var world = CreateWorldWithPortalAwayFromSpawn(out _);
        var session = world.JoinPlayer("Tester");

        world.Send(session, WorldChange(RemoteWorldId, world.Arena.Id, validateTeleport: true));

        Assert.Empty(session.WorldChangeRequests);
    }

    [Fact]
    public void NearbyPortal_FlagFalse_StillRoutesToConfiguredPortalTarget() {
        using var world = CreateWorldWithPortalAtSpawn(out var portalCell);
        var session = world.JoinPlayer("Tester");
        var player = world.Player(session);
        Assert.True(
            Location.GetDistance(player.PosX, player.PosY, portalCell.X, portalCell.Y) <= 3,
            $"fixture expected the player to spawn within portal reach of ({portalCell.X},{portalCell.Y}).");

        world.Send(session, WorldChange(RemoteWorldId, world.Arena.Id, validateTeleport: false));

        var destination = Assert.Single(session.WorldChangeRequests);
        Assert.Equal(RemoteWorldId, destination.WorldId);
        Assert.Equal(RemoteSpawn.X, destination.SpawnX);
        Assert.Equal(RemoteSpawn.Y, destination.SpawnY);
    }

    [Fact]
    public void AtPortal_FlagTrue_RoutesToConfiguredPortalTarget() {
        using var world = CreateWorldWithPortalAtSpawn(out _);
        var session = world.JoinPlayer("Tester");

        world.Send(session, WorldChange(RemoteWorldId, world.Arena.Id, validateTeleport: true));

        var destination = Assert.Single(session.WorldChangeRequests);
        Assert.Equal(RemoteWorldId, destination.WorldId);
        Assert.Equal(RemoteSpawn.X, destination.SpawnX);
        Assert.Equal(RemoteSpawn.Y, destination.SpawnY);
        Assert.Empty(session.All<SendMessage>());
    }

    [Fact]
    public void AtPortal_FlagFalse_ToWorldWithNoPortalHere_IsRejected() {
        using var world = CreateWorldWithPortalAtSpawn(out _);
        var session = world.JoinPlayer("Tester");

        // The player stands on the aresden→promiseland portal but asks for a different world without validation.
        world.Send(session, WorldChange("elvine", world.Arena.Id, validateTeleport: false));

        Assert.Empty(session.WorldChangeRequests);
    }

    [Fact]
    public void Gm_FlagFalse_WithoutPortal_CanTransferFreely() {
        using var world = CreateWorldWithPortalAwayFromSpawn(out _);
        var session = world.JoinPlayer("Operator", isGm: true);

        world.Send(session, WorldChange("elvine", world.Arena.Id, validateTeleport: false));

        var destination = Assert.Single(session.WorldChangeRequests);
        Assert.Equal("elvine", destination.WorldId);
        Assert.Null(destination.SpawnX);
        Assert.Null(destination.SpawnY);
    }

    [Fact]
    public void Gm_FlagTrue_WithoutPortal_IsStillRejected() {
        using var world = CreateWorldWithPortalAwayFromSpawn(out _);
        var session = world.JoinPlayer("Operator", isGm: true);

        // The GM exception is limited to the unvalidated (dev tool) path; a validated request still needs a portal.
        world.Send(session, WorldChange("elvine", world.Arena.Id, validateTeleport: true));

        Assert.Empty(session.WorldChangeRequests);
    }

    private static ClientMessage WorldChange(string worldId, string gameWorldId, bool validateTeleport) {
        return new ClientMessage {
            WorldChangeRequest = new WorldChangeRequest {
                WorldId = worldId,
                GameWorldId = gameWorldId,
                ValidateTeleport = validateTeleport,
            },
        };
    }

    /// <summary>Portal source cell placed on the player's spawn cell, so the joining player stands next to it.</summary>
    private static TestWorld CreateWorldWithPortalAtSpawn(out (int X, int Y) portalCell) {
        portalCell = SpawnCellForAresden();
        return new TestWorld(teleportLocs: new[] { PortalAt(portalCell) });
    }

    /// <summary>Portal source cell placed far from the spawn so the joining player is nowhere near a portal.</summary>
    private static TestWorld CreateWorldWithPortalAwayFromSpawn(out (int X, int Y) portalCell) {
        var spawn = SpawnCellForAresden();
        portalCell = (spawn.X + 40, spawn.Y + 40);
        return new TestWorld(teleportLocs: new[] { PortalAt(portalCell) });
    }

    private static GameWorldTeleportSet PortalAt((int X, int Y) cell) {
        return new GameWorldTeleportSet(
            new[] { new WorldLocationConfig(cell.X, cell.Y) },
            new GameWorldTeleportTarget(RemoteWorldId, "2ndmiddle", RemoteSpawn));
    }

    private static (int X, int Y) SpawnCellForAresden() {
        var data = ServerTestData.Instance;
        var occupancy = data.CreateOccupancy("aresden");
        var maxRadius = Math.Max(occupancy.SizeX, occupancy.SizeY);
        return Location.FindNearestFreeLocation(occupancy.IsFree, occupancy.SizeX / 2, occupancy.SizeY / 2, maxRadius)
            ?? throw new InvalidOperationException("aresden has no free cell near its center.");
    }
}

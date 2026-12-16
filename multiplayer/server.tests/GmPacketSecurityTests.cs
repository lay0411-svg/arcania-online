using Mmorpg.Network;
using Server.Tests.Infrastructure;
using Server.World.Game;
using Xunit;

namespace Server.Tests;

/// <summary>
/// Server-authority proof for every admin-only packet: a normal player (<c>IsGm == false</c>) that sends the packet
/// directly — exactly what a modified client does — changes nothing, while an authenticated GM can still use it.
/// </summary>
public sealed class GmPacketSecurityTests {
    private const int DefaultDamage = 100;
    private const int DefaultAttackRange = 3;
    private const int DefaultAttackSpeedMs = 600;
    private const int DefaultCastSpeedMs = 1200;
    private const int DefaultStunDurationMs = 500;
    private const int DefaultMovementSpeedMs = 220;

    private static ClientMessage StatPacket(string kind, int value) => kind switch {
        "damage" => new ClientMessage { ChangePlayerAttackDamageRequest = new ChangePlayerAttackDamageRequest { AttackDamage = value } },
        "range" => new ClientMessage { ChangePlayerAttackRangeRequest = new ChangePlayerAttackRangeRequest { AttackRangeCells = value } },
        "attackSpeed" => new ClientMessage { ChangePlayerAttackSpeedRequest = new ChangePlayerAttackSpeedRequest { AttackSpeedMs = value } },
        "castSpeed" => new ClientMessage { ChangePlayerCastSpeedRequest = new ChangePlayerCastSpeedRequest { CastSpeedMs = value } },
        "stun" => new ClientMessage { ChangePlayerAttackStunDurationRequest = new ChangePlayerAttackStunDurationRequest { AttackStunDurationMs = value } },
        "movementSpeed" => new ClientMessage { ChangePlayerMovementSpeedRequest = new ChangePlayerMovementSpeedRequest { MovementSpeedMs = value } },
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    private static ClientMessage SummonMonsterPacket(ServerTestData data, int count = 1) => new() {
        SummonMonsterRequested = new SummonMonsterRequested {
            Sprite = data.FirstMonsterSprite,
            MovementSpeedMs = 800,
            Direction = 4,
            AttackType = 0,
            StunDurationMs = 200,
            MaxHp = 100,
            AttackDamage = 1,
            AttackSpeedMs = 600,
            Allegiance = 0,
            SummonCount = count,
        },
    };

    private static ClientMessage SummonNpcPacket(ServerTestData data) => new() {
        SummonNpcRequest = new SummonNpcRequest { CatalogNpcId = data.FirstNpcId, Direction = 4 },
    };

    [Fact]
    public void NonGm_StatPackets_DoNotChangeServerState_AndNoticeIsSentOnce() {
        using var world = new TestWorld();
        var player = world.JoinPlayer("normal-player");
        var entity = world.Player(player);
        Assert.Equal(DefaultDamage, entity.Damage);
        Assert.False(entity.IsGm);

        foreach (var packet in new[] {
                     StatPacket("damage", 999),
                     StatPacket("range", 19),
                     StatPacket("attackSpeed", 200),
                     StatPacket("castSpeed", 200),
                     StatPacket("stun", 2000),
                     StatPacket("movementSpeed", 100),
                 }) {
            world.Send(player, packet);
        }

        Assert.Equal(DefaultDamage, entity.Damage);
        Assert.Equal(DefaultAttackRange, entity.AttackRange);
        Assert.Equal(DefaultAttackSpeedMs, entity.AttackSpeedMs);
        Assert.Equal(DefaultCastSpeedMs, entity.BaseCastSpeedMs);
        Assert.Equal(DefaultStunDurationMs, entity.AttackStunDurationMs);
        Assert.Equal(DefaultMovementSpeedMs, entity.BaseMovementSpeedMs);

        // The refusal is explicit: one client-visible notice, not one per packet.
        var notices = player.All<SendMessage>().Where(message => message.Message.Contains("GM")).ToArray();
        Assert.Single(notices);
    }

    [Fact]
    public void Gm_StatPackets_ChangeServerState() {
        using var world = new TestWorld();
        var gm = world.JoinPlayer("gm-player", isGm: true);
        var entity = world.Player(gm);
        Assert.True(entity.IsGm);

        world.Send(gm, StatPacket("damage", 999));
        world.Send(gm, StatPacket("range", 19));
        world.Send(gm, StatPacket("attackSpeed", 250));
        world.Send(gm, StatPacket("castSpeed", 300));
        world.Send(gm, StatPacket("stun", 1800));
        world.Send(gm, StatPacket("movementSpeed", 120));

        Assert.Equal(999, entity.Damage);
        Assert.Equal(19, entity.AttackRange);
        Assert.Equal(250, entity.AttackSpeedMs);
        Assert.Equal(300, entity.BaseCastSpeedMs);
        Assert.Equal(1800, entity.AttackStunDurationMs);
        Assert.Equal(120, entity.BaseMovementSpeedMs);
    }

    [Fact]
    public void NonGm_TeleportRequest_IsIgnored() {
        using var world = new TestWorld();
        var player = world.JoinPlayer();
        var entity = world.Player(player);
        var start = (X: entity.PosX, Y: entity.PosY);
        var destination = world.FindFreeCellNear(start.X, start.Y, maxRadius: 25, skipDistance: 6);

        world.Send(player, new ClientMessage {
            PlayerTeleportRequested = new PlayerTeleportRequested { X = destination.X, Y = destination.Y },
        });

        Assert.Equal(start.X, entity.PosX);
        Assert.Equal(start.Y, entity.PosY);
        Assert.False(player.Has<PlayerTeleported>());
        Assert.True(world.Occupancy.IsFree(destination.X, destination.Y), "rejected teleport must not reserve the target cell");
    }

    [Fact]
    public void Gm_TeleportRequest_MovesPlayer() {
        using var world = new TestWorld();
        var gm = world.JoinPlayer(isGm: true);
        var entity = world.Player(gm);
        var destination = world.FindFreeCellNear(entity.PosX, entity.PosY, maxRadius: 25, skipDistance: 6);

        world.Send(gm, new ClientMessage {
            PlayerTeleportRequested = new PlayerTeleportRequested { X = destination.X, Y = destination.Y },
        });

        Assert.Equal(destination.X, entity.PosX);
        Assert.Equal(destination.Y, entity.PosY);
        var teleported = Assert.IsType<PlayerTeleported>(gm.Single<PlayerTeleported>());
        Assert.Equal(destination.X, teleported.X);
        Assert.Equal(destination.Y, teleported.Y);
    }

    [Fact]
    public void NonGm_CreateItem_IsIgnored() {
        using var world = new TestWorld();
        var player = world.JoinPlayer();
        var entity = world.Player(player);
        Assert.Empty(entity.InventoryManager.BagItems);

        world.Send(player, new ClientMessage {
            CreateItemRequest = new CreateItemRequest { ItemId = world.Data.PlainItemId },
        });

        Assert.Empty(entity.InventoryManager.BagItems);
        Assert.False(player.Has<ItemAddedToBag>());
    }

    [Fact]
    public void Gm_CreateItem_AddsItemToBag() {
        using var world = new TestWorld();
        var gm = world.JoinPlayer(isGm: true);
        var entity = world.Player(gm);

        world.Send(gm, new ClientMessage {
            CreateItemRequest = new CreateItemRequest { ItemId = world.Data.PlainItemId },
        });

        var item = Assert.Single(entity.InventoryManager.BagItems);
        Assert.Equal(world.Data.PlainItemId, item.ItemId);
        var added = Assert.IsType<ItemAddedToBag>(gm.Single<ItemAddedToBag>());
        Assert.Equal(world.Data.PlainItemId, added.Item.ItemId);
    }

    [Fact]
    public void NonGm_SummonAndKillAll_AreIgnored() {
        using var world = new TestWorld();
        var gm = world.JoinPlayer("gm-player", isGm: true);
        var player = world.JoinPlayer("normal-player");

        // A GM populates the map first so the non-GM "kill all" has something it must fail to remove.
        world.Send(gm, SummonMonsterPacket(world.Data, count: 2));
        world.Send(gm, SummonNpcPacket(world.Data));
        Assert.Equal(2, world.Arena.ConnectedMonsterCount);
        Assert.Equal(1, world.Arena.ConnectedNpcCount);

        // A modified non-GM client tries the same packets.
        world.Send(player, SummonMonsterPacket(world.Data, count: 3));
        world.Send(player, new ClientMessage { SummonNpcRequest = SummonNpcPacket(world.Data).SummonNpcRequest });
        world.Send(player, new ClientMessage { KillAllMonstersRequested = new KillAllMonstersRequested() });
        world.Send(player, new ClientMessage { KillAllNpcsRequest = new KillAllNpcsRequest() });

        Assert.Equal(2, world.Arena.ConnectedMonsterCount);
        Assert.Equal(1, world.Arena.ConnectedNpcCount);
        Assert.All(world.Arena.EnumerateMonsters(), monster => Assert.False(monster.Dead));
    }

    [Fact]
    public void Gm_SummonMonster_BringsMonstersIntoView() {
        using var world = new TestWorld();
        var gm = world.JoinPlayer(isGm: true);

        world.Send(gm, SummonMonsterPacket(world.Data, count: 2));

        Assert.Equal(2, world.Arena.ConnectedMonsterCount);
        Assert.NotEmpty(world.Arena.EnumerateMonsters());
        // The summon is visible to the summoner: monster snapshots arrive for both.
        var entered = gm.All<MonstersEnteredRange>().SelectMany(message => message.Monsters).ToArray();
        Assert.Equal(2, entered.Length);
    }

    [Fact]
    public void Gm_KillAllMonsters_RemovesEveryMonster() {
        using var world = new TestWorld();
        var gm = world.JoinPlayer(isGm: true);
        world.Send(gm, SummonMonsterPacket(world.Data, count: 3));
        Assert.Equal(3, world.Arena.ConnectedMonsterCount);

        world.Send(gm, new ClientMessage { KillAllMonstersRequested = new KillAllMonstersRequested() });

        Assert.All(world.Arena.EnumerateMonsters(), monster => Assert.True(monster.Dead));
    }

    [Fact]
    public void Gm_SummonAndKillAllNpcs_Work() {
        using var world = new TestWorld();
        var gm = world.JoinPlayer(isGm: true);
        Assert.Equal(0, world.Arena.ConnectedNpcCount);

        world.Send(gm, SummonNpcPacket(world.Data));
        Assert.Equal(1, world.Arena.ConnectedNpcCount);

        world.Send(gm, new ClientMessage { KillAllNpcsRequest = new KillAllNpcsRequest() });
        Assert.Equal(0, world.Arena.ConnectedNpcCount);
    }

    [Fact]
    public void NonGm_MarkCellOccupied_IsIgnored() {
        using var world = new TestWorld();
        var player = world.JoinPlayer();
        var entity = world.Player(player);
        var cell = world.FindFreeCellNear(entity.PosX, entity.PosY, maxRadius: 20, skipDistance: 3);
        Assert.True(world.Occupancy.IsFree(cell.X, cell.Y));

        world.Send(player, new ClientMessage {
            MakeServerCellOccupiedRequest = new MakeServerCellOccupiedRequest { X = cell.X, Y = cell.Y },
        });

        Assert.True(world.Occupancy.IsFree(cell.X, cell.Y));
    }

    [Fact]
    public void Gm_MarkCellOccupied_BlocksCell() {
        using var world = new TestWorld();
        var gm = world.JoinPlayer(isGm: true);
        var entity = world.Player(gm);
        var cell = world.FindFreeCellNear(entity.PosX, entity.PosY, maxRadius: 20, skipDistance: 3);

        world.Send(gm, new ClientMessage {
            MakeServerCellOccupiedRequest = new MakeServerCellOccupiedRequest { X = cell.X, Y = cell.Y },
        });

        Assert.False(world.Occupancy.IsFree(cell.X, cell.Y));
    }

    [Fact]
    public void NonGm_WeatherChange_IsIgnored() {
        using var world = new TestWorld();
        var player = world.JoinPlayer();
        Assert.Equal(WeatherMode.Dry, world.Arena.CurrentWeather);

        world.Send(player, new ClientMessage {
            WeatherChangeRequest = new WeatherChangeRequest { Weather = WeatherMode.RainMedium },
        });

        Assert.Equal(WeatherMode.Dry, world.Arena.CurrentWeather);
        Assert.False(player.Has<WeatherChanged>());
    }

    [Fact]
    public void Gm_WeatherChange_UpdatesWorldAndBroadcasts() {
        using var world = new TestWorld();
        var gm = world.JoinPlayer("gm-player", isGm: true);
        var other = world.JoinPlayer("normal-player");

        world.Send(gm, new ClientMessage {
            WeatherChangeRequest = new WeatherChangeRequest { Weather = WeatherMode.RainMedium },
        });

        Assert.Equal(WeatherMode.RainMedium, world.Arena.CurrentWeather);
        Assert.True(gm.Has<WeatherChanged>());
        Assert.True(other.Has<WeatherChanged>(), "every connected player must hear the authoritative weather change");
    }
}

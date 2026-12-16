using System.Net.WebSockets;
using System.Text.Json;
using Mmorpg.Network;
using Server.Tests.Infrastructure;
using Server.World.Game;
using Xunit;

namespace Server.Tests;

/// <summary>
/// Behaviour that must not regress when admin authority is enforced: joining a character, walking with collision,
/// fighting monsters, handling items, chatting, and reconnecting with a persisted character.
/// </summary>
public sealed class GameplayRegressionTests {
    // 1) Session / character join -------------------------------------------------

    [Fact]
    public void JoiningPlayer_CreatesCharacterAndSendsInitialState() {
        using var world = new TestWorld();
        var session = world.JoinPlayer("Hyeon");

        Assert.Equal(1, world.Arena.ConnectedPlayerCount);
        var player = world.Player(session);
        Assert.Equal("Hyeon", player.CharacterName);
        Assert.False(player.IsDead);
        Assert.Equal(player.MaxHp, player.Hp);

        var initial = Assert.IsType<InitialState>(session.Single<InitialState>());
        Assert.Equal(player.PlayerId, initial.PlayerId);
        Assert.Equal(player.Hp, initial.Hp);
        Assert.Equal(player.MaxHp, initial.MaxHp);
        Assert.NotEmpty(initial.ItemsDirectory);
        Assert.NotEmpty(initial.Spells);

        var worldState = Assert.IsType<InitialGameWorldState>(session.Single<InitialGameWorldState>());
        Assert.Equal(world.Arena.Id, worldState.GameWorldId);
        Assert.Equal(world.Arena.MapName, worldState.MapName);
        Assert.Equal(player.PosX, worldState.PlayerX);
        Assert.Equal(player.PosY, worldState.PlayerY);
        Assert.True(session.Has<SpawnProtectionEnabled>());
    }

    // 2) Movement and collision ---------------------------------------------------

    [Fact]
    public void MovingToFreeNeighbourCell_UpdatesServerPosition() {
        using var world = new TestWorld();
        var session = world.JoinPlayer();
        var player = world.Player(session);
        var start = (X: player.PosX, Y: player.PosY);
        var destination = world.FindFreeCellNear(start.X, start.Y, maxRadius: 1, skipDistance: 1);

        world.Send(session, MoveRequest(world, start.X, start.Y, destination.X, destination.Y));

        Assert.Equal(destination.X, player.PosX);
        Assert.Equal(destination.Y, player.PosY);
        Assert.True(world.Occupancy.IsFree(start.X, start.Y), "the cell the player left must be released");
        Assert.False(world.Occupancy.IsFree(destination.X, destination.Y));
    }

    [Fact]
    public void MovingIntoBlockedCell_NeverPlacesPlayerOnBlockedCell() {
        using var world = new TestWorld();
        var gm = world.JoinPlayer("gm-player", isGm: true);
        var player = world.Player(gm);

        // Stand on a free cell that touches map geometry, then try to walk into the blocked neighbour.
        var (standX, standY, blockedX, blockedY) = FindFreeCellWithBlockedNeighbour(world);
        world.Send(gm, new ClientMessage {
            PlayerTeleportRequested = new PlayerTeleportRequested { X = standX, Y = standY },
        });
        Assert.Equal(standX, player.PosX);
        Assert.Equal(standY, player.PosY);

        gm.ClearMessages();
        world.Send(gm, MoveRequest(world, standX, standY, blockedX, blockedY));

        Assert.NotEqual((blockedX, blockedY), (player.PosX, player.PosY));
        Assert.False(world.Occupancy.IsFree(blockedX, blockedY) && world.Occupancy.OccupiedCount == 0);
        // The server either refuses (ResetPosition) or slides along the wall (PositionCorrected); never walks through it.
        Assert.True(
            gm.Has<ResetPosition>() || gm.Messages.Any(message => message.PayloadCase == ServerMessage.PayloadOneofCase.PositionCorrected),
            "a blocked step must be answered with a correction instead of moving into the wall");
    }

    [Fact]
    public void MovingMoreThanOneCell_IsRejected() {
        using var world = new TestWorld();
        var session = world.JoinPlayer();
        var player = world.Player(session);
        var start = (X: player.PosX, Y: player.PosY);
        var far = world.FindFreeCellNear(start.X, start.Y, maxRadius: 12, skipDistance: 4);

        world.Send(session, MoveRequest(world, start.X, start.Y, far.X, far.Y));

        Assert.Equal(start.X, player.PosX);
        Assert.Equal(start.Y, player.PosY);
        Assert.True(session.Has<ResetPosition>());
    }

    // 3) Monster combat and death -------------------------------------------------

    [Fact]
    public void PlayerAttack_KillsSummonedMonster() {
        using var world = new TestWorld();
        var gm = world.JoinPlayer("gm-player", isGm: true);
        var fighter = world.JoinPlayer("fighter");
        var fighterEntity = world.Player(fighter);

        world.Send(gm, new ClientMessage {
            SummonMonsterRequested = new SummonMonsterRequested {
                Sprite = world.Data.FirstMonsterSprite,
                MovementSpeedMs = 800,
                Direction = 4,
                AttackType = 0,
                StunDurationMs = 200,
                MaxHp = 100,
                AttackDamage = 1,
                AttackSpeedMs = 2000,
                Allegiance = (int)MonsterAllegiance.Neutral,
                SummonCount = 1,
            },
        });

        var monster = Assert.Single(world.Arena.EnumerateMonsters());
        Assert.True(world.AdvanceUntil(() => fighter.Messages.Any(message => message.PayloadCase == ServerMessage.PayloadOneofCase.MonstersEnteredRange)),
            "the summoned monster must become visible to the nearby player");

        world.Send(fighter, new ClientMessage {
            PlayerAttackedMonsterRequest = new PlayerAttackedMonsterRequest {
                MonsterId = monster.MonsterId,
                RangedAttack = false,
                AttackType = (int)AttackType.Stun,
            },
        });

        Assert.True(fighterEntity.AttackMode, "players join in attack mode by default");
        Assert.True(
            world.AdvanceUntil(() => monster.Dead),
            "an unmodified player attack must still damage and kill a monster");
        Assert.Contains(fighter.Messages, message => message.PayloadCase == ServerMessage.PayloadOneofCase.MonsterDied);
    }

    [Fact]
    public void PlayerSpellCast_IsResolvedForNonGmPlayer() {
        using var world = new TestWorld();
        var caster = world.JoinPlayer("caster");
        var observer = world.JoinPlayer("observer");
        var spellId = ServerTestData.Instance.SpellsById.Keys.OrderBy(id => id).First();
        var casterEntity = world.Player(caster);

        world.Send(caster, new ClientMessage { SpellCastStartRequest = new SpellCastStartRequest { SpellId = spellId } });
        Assert.True(observer.Has<SpellCastStarted>(), "neighbours see the cast bar start");

        // The server enforces the cast bar duration before accepting the release.
        world.Advance((int)(casterEntity.CastSpeedMs + 250));
        observer.ClearMessages();
        world.Send(caster, new ClientMessage {
            SpellCastRequest = new SpellCastRequest { X = casterEntity.PosX, Y = casterEntity.PosY },
        });

        Assert.DoesNotContain(observer.Messages, message => message.PayloadCase == ServerMessage.PayloadOneofCase.SpellCastFailed);
        Assert.Contains(observer.Messages, message => message.PayloadCase is
            ServerMessage.PayloadOneofCase.CastAoeSpell or
            ServerMessage.PayloadOneofCase.CastDirectionalAoeSpell or
            ServerMessage.PayloadOneofCase.TemporaryEffectApplied);
    }

    // 4) Items and inventory ------------------------------------------------------

    [Fact]
    public void ItemFlow_CreateEquipUnequipDropAndPickup() {
        using var world = new TestWorld();
        var gm = world.JoinPlayer("gm-player", isGm: true);
        var player = world.Player(gm);
        var itemId = world.Data.PlainItemId;
        var baggedBefore = player.InventoryManager.BagItems.Count;

        world.Send(gm, new ClientMessage { CreateItemRequest = new CreateItemRequest { ItemId = itemId } });
        var created = Assert.Single(player.InventoryManager.BagItems);
        Assert.Equal(itemId, created.ItemId);
        Assert.True(gm.Has<ItemAddedToBag>());

        // Equipping swaps out whatever already sits in the weapon slot (the starter loadout has one).
        world.Send(gm, new ClientMessage { EquipItemRequest = new EquipItemRequest { ItemUid = created.ItemUid } });
        Assert.Equal(itemId, player.InventoryManager.EquippedItems["weapon"].ItemId);
        Assert.DoesNotContain(player.InventoryManager.BagItems, item => item.ItemUid == created.ItemUid);
        Assert.Equal(baggedBefore + 1, player.InventoryManager.BagItems.Count);
        Assert.True(gm.Has<ItemEquipped>());

        world.Send(gm, new ClientMessage {
            UnequipItemRequest = new UnequipItemRequest { Slot = "weapon", ItemUid = created.ItemUid },
        });
        Assert.Contains(player.InventoryManager.BagItems, item => item.ItemUid == created.ItemUid);
        Assert.Equal(baggedBefore + 2, player.InventoryManager.BagItems.Count);
        Assert.True(gm.Has<ItemUnequipped>());

        gm.ClearMessages();
        world.Send(gm, new ClientMessage { PlayerItemDropRequested = new PlayerItemDropRequested { ItemUid = created.ItemUid } });
        Assert.DoesNotContain(player.InventoryManager.BagItems, item => item.ItemUid == created.ItemUid);
        Assert.Equal(baggedBefore + 1, player.InventoryManager.BagItems.Count);
        Assert.True(gm.Has<ItemRemovedFromBag>());

        world.Send(gm, new ClientMessage { PlayerPickupRequested = new PlayerPickupRequested { Direction = 4 } });
        world.Send(gm, new ClientMessage { PlayerItemPickupRequested = new PlayerItemPickupRequested() });

        var pickedUp = Assert.Single(player.InventoryManager.BagItems, item => item.ItemId == itemId);
        Assert.Equal(created.ItemUid, pickedUp.ItemUid);
        Assert.True(gm.Has<ItemAddedToBag>());
    }

    [Fact]
    public void MovingItemInsideBag_KeepsItemAndUpdatesPosition() {
        using var world = new TestWorld();
        var gm = world.JoinPlayer(isGm: true);
        var player = world.Player(gm);
        world.Send(gm, new ClientMessage { CreateItemRequest = new CreateItemRequest { ItemId = world.Data.PlainItemId } });
        var item = Assert.Single(player.InventoryManager.BagItems);

        world.Send(gm, new ClientMessage {
            MoveItemInBagRequest = new MoveItemInBagRequest { ItemUid = item.ItemUid, BagX = 2, BagY = 3 },
        });

        var moved = Assert.Single(player.InventoryManager.BagItems);
        Assert.Equal(2, moved.BagX);
        Assert.Equal(3, moved.BagY);
        Assert.True(gm.Has<ItemMovedInBag>());
    }

    // 5) Chat ---------------------------------------------------------------------

    [Fact]
    public void ChatMessage_IsBroadcastToEveryConnectedPlayer() {
        using var global = new GlobalWorldHarness();
        var sender = global.Join("Hyeon");
        var listener = global.Join("MinGyu");

        global.Send(sender, new ChatMessageSendRequest { Message = "  hello world  " });

        var delivered = Assert.IsType<ChatMessageReceived>(listener.Single<ChatMessageReceived>());
        Assert.Equal("Hyeon", delivered.SenderCharacterName);
        Assert.Equal("hello world", delivered.Message);
        Assert.True(sender.Has<ChatMessageReceived>(), "the sender also receives the echo");
    }

    [Fact]
    public void EmptyChatMessage_IsRejectedWithNotice() {
        using var global = new GlobalWorldHarness();
        var sender = global.Join("Hyeon");
        var listener = global.Join("MinGyu");

        global.Send(sender, new ChatMessageSendRequest { Message = "   " });

        Assert.True(sender.Has<SendMessage>());
        Assert.False(listener.Has<ChatMessageReceived>());
    }

    [Fact]
    public void OverlongChatMessage_IsRejectedWithNotice() {
        using var global = new GlobalWorldHarness();
        var sender = global.Join("Hyeon");
        var settings = ServerTestData.Instance.Settings;
        var tooLong = new string('x', settings.ChatMessageMaxLength + 1);

        global.Send(sender, new ChatMessageSendRequest { Message = tooLong });

        Assert.True(sender.Has<SendMessage>());
    }

    // 6) Reconnect and character persistence --------------------------------------

    [Fact]
    public async Task SaveThenLoad_PersistenceStateRoundTrips() {
        using var world = new TestWorld();
        var gm = world.JoinPlayer("gm-player", isGm: true);
        var player = world.Player(gm);
        world.Send(gm, new ClientMessage { CreateItemRequest = new CreateItemRequest { ItemId = world.Data.PlainItemId } });
        world.Send(gm, new ClientMessage { ChangePlayerAttackTypeRequest = new ChangePlayerAttackTypeRequest { AttackType = (int)AttackType.NoInterrupt } });

        var completion = world.RequestSave(gm);
        var state = Assert.IsType<PlayerPersistenceState>(await completion.Task);

        Assert.Equal("gm-player", state.CharacterName);
        Assert.Equal(player.PosX, state.X);
        Assert.Equal(player.PosY, state.Y);
        Assert.Single(state.BagItems!);

        // The on-disk format is plain JSON written by Server.cs; it must survive a serialize/deserialize round trip.
        var json = JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true });
        var reloaded = JsonSerializer.Deserialize<PlayerPersistenceState>(json)!;
        Assert.Equivalent(state, reloaded, strict: true);
    }

    [Fact]
    public void Reconnect_KeepsCharacterPositionAndInventory() {
        using var world = new TestWorld();
        var session = world.JoinPlayer("Hyeon");
        var player = world.Player(session);
        var position = (X: player.PosX, Y: player.PosY);
        var next = world.FindFreeCellNear(position.X, position.Y, maxRadius: 1, skipDistance: 1);
        world.Send(session, MoveRequest(world, position.X, position.Y, next.X, next.Y));
        var movedTo = (X: player.PosX, Y: player.PosY);
        Assert.Equal(next, movedTo);

        world.Disconnect(session);
        Assert.True(player.Disconnected);

        session.ClearMessages();
        world.Reconnect(session);

        Assert.False(player.Disconnected);
        Assert.Equal(movedTo.X, player.PosX);
        Assert.Equal(movedTo.Y, player.PosY);
        Assert.Equal(1, world.Arena.ConnectedPlayerCount);
        Assert.True(session.Has<InitialState>(), "reconnect resends the authoritative self state");
        Assert.True(session.Has<InitialGameWorldState>());
    }

    [Fact]
    public void DisconnectCleanup_RemovesCharacterAndFreesCell() {
        using var world = new TestWorld();
        var session = world.JoinPlayer();
        var player = world.Player(session);
        var cell = (X: player.PosX, Y: player.PosY);

        world.Disconnect(session);
        world.RemoveDisconnected(session);

        Assert.Equal(0, world.Arena.ConnectedPlayerCount);
        Assert.True(world.Occupancy.IsFree(cell.X, cell.Y));
    }

    // helpers --------------------------------------------------------------------

    private static ClientMessage MoveRequest(TestWorld world, int curX, int curY, int destX, int destY) => new() {
        RequestMovement = new RequestMovement {
            CurX = curX,
            CurY = curY,
            DestX = destX,
            DestY = destY,
            GameWorldId = world.Arena.Id,
        },
    };

    private static (int StandX, int StandY, int BlockedX, int BlockedY) FindFreeCellWithBlockedNeighbour(TestWorld world) {
        var occupancy = world.Occupancy;
        for (var y = 1; y < occupancy.SizeY - 1; y++) {
            for (var x = 1; x < occupancy.SizeX - 1; x++) {
                if (!occupancy.IsFreeAndNotTeleportCell(x, y)) {
                    continue;
                }

                foreach (var (dx, dy) in new[] { (1, 0), (-1, 0), (0, 1), (0, -1) }) {
                    var neighbourX = x + dx;
                    var neighbourY = y + dy;
                    if (!occupancy.IsFree(neighbourX, neighbourY)) {
                        return (x, y, neighbourX, neighbourY);
                    }
                }
            }
        }

        throw new InvalidOperationException("Map has no free cell adjacent to a blocked cell.");
    }
}

/// <summary>Minimal <see cref="Server.World.Global.GlobalWorld"/> harness for chat routing.</summary>
internal sealed class GlobalWorldHarness : IDisposable {
    private readonly Server.World.WorldWorker worker;
    private readonly Server.World.Global.GlobalWorld world;
    private readonly List<(Guid SessionId, TestSession Session)> sessions = new();

    public GlobalWorldHarness() {
        worker = new Server.World.WorldWorker("global-test-worker", TimeSpan.FromMilliseconds(20));
        world = new Server.World.Global.GlobalWorld("global", ServerTestData.Instance.Settings);
        world.AttachToWorker(worker);
    }

    public TestSession Join(string characterName) {
        var session = new TestSession(Guid.NewGuid(), characterName, isGm: false);
        world.EnqueueAsync(new Server.World.Global.GlobalPlayerConnectedMessage(session.SessionId, session.Capture, characterName))
            .AsTask().GetAwaiter().GetResult();
        world.ProcessPendingMessages();
        sessions.Add((session.SessionId, session));
        return session;
    }

    public void Send(TestSession session, ChatMessageSendRequest request) {
        world.EnqueueAsync(new Server.World.Global.GlobalClientPacketMessage(
                session.SessionId,
                new ClientMessage { ChatMessageSendRequest = request }))
            .AsTask().GetAwaiter().GetResult();
        world.ProcessPendingMessages();
    }

    public void Dispose() => worker.Dispose();
}

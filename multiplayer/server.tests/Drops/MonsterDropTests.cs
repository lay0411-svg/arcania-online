using Mmorpg.Network;
using Server;
using Server.Helpers;
using Server.Tests.Infrastructure;
using Server.Utils;
using Server.World.Game;
using Xunit;

namespace Server.Tests.Drops;

/// <summary>
/// Phase 2-3 monster loot: the drop tables in <c>DropTables.json</c> and their catalog validation, the
/// server-authoritative roll (injectable randomness), one roll per death, the no-abnormal-reward policy for GM summons
/// and GM wipes, and the pickup path (distance, liveness, bag capacity, one winner, replay, save/reload, potion
/// regression).
/// </summary>
public sealed class MonsterDropTests {
    // Item ids from Config/Items.json used by the drop tables.
    private const int RedPotionId = 36;
    private const int BluePotionId = 165;
    private const int BigRedPotionId = 164;
    private const int SuperRedPotionId = 307;
    private const int SuperBluePotionId = 308;

    // 1) Configuration -----------------------------------------------------------

    [Fact]
    public void PackagedDropTables_ResolveForEveryConfiguredMonster() {
        var data = ServerTestData.Instance;

        Assert.Equal(4, data.DropTablesById.Count);
        Assert.All(data.DropTablesById.Keys, id => Assert.False(string.IsNullOrWhiteSpace(id)));

        // Every monster that names a table resolves to usable rows; a monster without one never drops.
        foreach (var monster in data.MonstersById.Values) {
            if (monster.DropTable is null) {
                Assert.False(data.MonsterDropsByMonsterId.ContainsKey(monster.Id));
                continue;
            }

            var rows = Assert.Contains(monster.Id, data.MonsterDropsByMonsterId);
            Assert.NotEmpty(rows);
            Assert.All(rows, row => Assert.InRange(row.Chance, 0, Config.MaxDropChance));
            Assert.All(rows, row => Assert.Contains(row.ItemId, data.ItemsById.Keys));
        }

        // The six potion kinds the phase asks for are all reachable from some tier.
        var droppedItemIds = data.MonsterDropsByMonsterId.Values.SelectMany(rows => rows).Select(row => row.ItemId).ToHashSet();
        foreach (var potionId in new[] { RedPotionId, BigRedPotionId, SuperRedPotionId, BluePotionId, 166, SuperBluePotionId }) {
            Assert.Contains(potionId, droppedItemIds);
        }

        // Tier ordering: minions hand out the cheap potions, elites and bosses the big ones.
        Assert.Contains(data.DropTablesById["minion"].Entries, row => row.ItemId == RedPotionId);
        Assert.DoesNotContain(data.DropTablesById["minion"].Entries, row => row.ItemId == SuperRedPotionId);
        Assert.Contains(data.DropTablesById["elite"].Entries, row => row.ItemId == SuperRedPotionId);
        Assert.Contains(data.DropTablesById["boss"].Entries, row => row.ItemId == SuperBluePotionId);

        // The monsters actually spawned on the live maps carry tables.
        Assert.Equal("minion", data.MonstersById[1].DropTable);
        Assert.Equal("veteran", data.MonstersById[0].DropTable);
        Assert.Equal("elite", data.MonstersById[28].DropTable);
        Assert.Null(data.MonstersById[42].DropTable);
    }

    [Fact]
    public void DropTable_RejectsAChanceOutsideZeroToOne() {
        var tooHigh = Assert.Throws<InvalidOperationException>(() => Config.BuildDropTableCatalog(new[] {
            new MonsterDropTableConfig("bad", new[] { new MonsterDropEntryConfig(RedPotionId, 1.5) }),
        }));
        Assert.Contains("chance", tooHigh.Message);

        var negative = Assert.Throws<InvalidOperationException>(() => Config.BuildDropTableCatalog(new[] {
            new MonsterDropTableConfig("bad", new[] { new MonsterDropEntryConfig(RedPotionId, -0.1) }),
        }));
        Assert.Contains("chance", negative.Message);
    }

    [Fact]
    public void DropTable_RejectsABrokenQuantityRange() {
        var inverted = Assert.Throws<InvalidOperationException>(() => Config.BuildDropTableCatalog(new[] {
            new MonsterDropTableConfig("bad", new[] { new MonsterDropEntryConfig(RedPotionId, 0.5, MinQuantity: 3, MaxQuantity: 2) }),
        }));
        Assert.Contains("maxQuantity", inverted.Message);

        var absurd = Assert.Throws<InvalidOperationException>(() => Config.BuildDropTableCatalog(new[] {
            new MonsterDropTableConfig("bad", new[] { new MonsterDropEntryConfig(RedPotionId, 0.5, MinQuantity: 1, MaxQuantity: Config.MaxDropQuantity + 1) }),
        }));
        Assert.Contains("maxQuantity", absurd.Message);

        var duplicate = Assert.Throws<InvalidOperationException>(() => Config.BuildDropTableCatalog(new[] {
            new MonsterDropTableConfig("same", new[] { new MonsterDropEntryConfig(RedPotionId, 0.5) }),
            new MonsterDropTableConfig("same", new[] { new MonsterDropEntryConfig(BluePotionId, 0.5) }),
        }));
        Assert.Contains("Duplicate drop table id", duplicate.Message);
    }

    [Fact]
    public void MonsterDropReferences_RejectUnknownItemsTablesAndDoubleConfiguration() {
        var items = ServerTestData.Instance.ItemsById;
        var knownTable = Config.BuildDropTableCatalog(new[] {
            new MonsterDropTableConfig("known", new[] { new MonsterDropEntryConfig(RedPotionId, 0.5) }),
        });

        var unknownItemTable = Config.BuildDropTableCatalog(new[] {
            new MonsterDropTableConfig("unknown-item", new[] { new MonsterDropEntryConfig(999_999, 0.5) }),
        });
        var unknownItemMonster = new Dictionary<int, MonsterConfig> {
            [0] = new MonsterConfig(0, "Broken", "broken", 100, DropTable: "unknown-item"),
        };
        var unknownItem = Assert.Throws<InvalidOperationException>(() =>
            Config.ValidateMonsterDropReferences(unknownItemMonster, unknownItemTable, items));
        Assert.Contains("unknown itemId", unknownItem.Message);

        var unknownTableMonster = new Dictionary<int, MonsterConfig> {
            [0] = new MonsterConfig(0, "Broken", "broken", 100, DropTable: "nope"),
        };
        var unknownTable = Assert.Throws<InvalidOperationException>(() =>
            Config.ValidateMonsterDropReferences(unknownTableMonster, knownTable, items));
        Assert.Contains("unknown dropTable", unknownTable.Message);

        var bothMonster = new Dictionary<int, MonsterConfig> {
            [0] = new MonsterConfig(
                0,
                "Broken",
                "broken",
                100,
                Drops: new[] { new MonsterDropEntryConfig(RedPotionId, 0.5) },
                DropTable: "known"),
        };
        var both = Assert.Throws<InvalidOperationException>(() =>
            Config.ValidateMonsterDropReferences(bothMonster, knownTable, items));
        Assert.Contains("both drops and dropTable", both.Message);
    }

    // 2) The roll itself ---------------------------------------------------------

    [Fact]
    public void Roll_IsIndependentPerRowAndUsesTheConfiguredRange() {
        var rows = new[] {
            new MonsterDropEntryConfig(RedPotionId, 0.50, MinQuantity: 1, MaxQuantity: 3),
            new MonsterDropEntryConfig(BluePotionId, 0.50),
        };

        // First row hits with quantity 3, second row misses.
        var mixed = MonsterDrops.Roll(rows, new ScriptedDropRandom(new[] { 0.10, 0.90 }, new[] { 3 }), 1.0, 9_999);
        var single = Assert.Single(mixed);
        Assert.Equal(RedPotionId, single.ItemId);
        Assert.Equal(3, single.Quantity);

        // Both rows hit; the quantity defaults to one when the row declares no range.
        var all = MonsterDrops.Roll(rows, new ScriptedDropRandom(0.0, 1), 1.0, 9_999);
        Assert.Collection(
            all,
            roll => Assert.Equal(new MonsterDropRoll(RedPotionId, 1), roll),
            roll => Assert.Equal(new MonsterDropRoll(BluePotionId, 1), roll));

        // A roll equal to the chance does not drop (the roll must be below it), so 0.50 never wins a 0.50 row.
        Assert.Empty(MonsterDrops.Roll(rows, new ScriptedDropRandom(0.50, 1), 1.0, 9_999));
    }

    [Fact]
    public void Roll_AppliesTheGlobalRateMultiplier() {
        var rows = new[] { new MonsterDropEntryConfig(RedPotionId, 0.50) };

        Assert.Empty(MonsterDrops.Roll(rows, new ScriptedDropRandom(0.10, 1), 0.0, 9_999));
        Assert.Single(MonsterDrops.Roll(rows, new ScriptedDropRandom(0.99, 1), 2.0, 9_999));
        Assert.Single(MonsterDrops.Roll(rows, new ScriptedDropRandom(0.49, 1), 1.0, 9_999));
    }

    [Fact]
    public void Roll_ClampsQuantityToTheStackLimit() {
        var rows = new[] { new MonsterDropEntryConfig(RedPotionId, 1.0, MinQuantity: 4, MaxQuantity: 6) };
        var roll = Assert.Single(MonsterDrops.Roll(rows, new ScriptedDropRandom(0.0, 6), 1.0, maxStackQuantity: 2));
        Assert.Equal(new MonsterDropRoll(RedPotionId, 2), roll);
    }

    // 3) One death, one roll -----------------------------------------------------

    [Fact]
    public void KillingAMonster_PlacesItsTableOnTheDeathCell() {
        using var world = NewWorldWithOneSlime(alwaysDropQuantity: 2);
        var session = world.JoinPlayer("hunter");
        var slime = SingleSlime(world);

        var deathCell = Kill(world, session, slime);

        Assert.True(
            world.Arena.TryGetGroundItemAtCell(deathCell.X, deathCell.Y, out var top),
            "the killed monster must leave its drop on the cell it died on");

        // Both minion rows dropped; the newest entry is the visible top. Red allows 1–2 units, blue exactly one.
        Assert.Equal(BluePotionId, top.ItemId);
        Assert.Equal(1, top.Quantity);

        var entered = session.All<GroundStatesEnteredRange>()
            .SelectMany(payload => payload.States)
            .Where(cell => cell.GroundItem is not null && cell.Loc.X == deathCell.X && cell.Loc.Y == deathCell.Y)
            .ToList();
        Assert.Equal(2, entered.Count);
        Assert.Contains(entered, cell => cell.GroundItem!.ItemId == RedPotionId && GroundQuantity(cell.GroundItem) == 2);
        Assert.Contains(entered, cell => cell.GroundItem!.ItemId == BluePotionId && GroundQuantity(cell.GroundItem) == 1);
    }

    [Fact]
    public void KillingAMonster_RollsOnlyOncePerDeath() {
        using var world = NewWorldWithOneSlime(alwaysDropQuantity: 1);
        var session = world.JoinPlayer("hunter");
        var slime = SingleSlime(world);

        var deathCell = Kill(world, session, slime);
        Assert.True(world.Arena.TryGetGroundItemAtCell(deathCell.X, deathCell.Y, out var firstTop));

        // Extra attacks on the corpse, and the corpse decay/respawn window, must not roll the table again.
        world.Send(session, AttackPacket(slime.MonsterId));
        world.Advance(1_500);

        Assert.True(world.Arena.TryGetGroundItemAtCell(deathCell.X, deathCell.Y, out var stillTop));
        Assert.Equal(firstTop.ItemUid, stillTop.ItemUid);
        Assert.Equal(firstTop.Quantity, stillTop.Quantity);
    }

    [Fact]
    public void GmSummonedMonster_DropsNothing() {
        using var world = new TestWorld(dropRandom: new ScriptedDropRandom(0.0, 1));
        var gm = world.JoinPlayer("gm-player", isGm: true);
        var fighter = world.JoinPlayer("fighter");

        world.Send(gm, new ClientMessage {
            SummonMonsterRequested = new SummonMonsterRequested {
                Sprite = "slm",
                MovementSpeedMs = 0,
                Direction = 4,
                AttackType = 0,
                StunDurationMs = 200,
                MaxHp = 60,
                AttackDamage = 1,
                AttackSpeedMs = 2000,
                Allegiance = (int)MonsterAllegiance.Neutral,
                SummonCount = 1,
            },
        });

        var summoned = Assert.Single(world.Arena.EnumerateMonsters());
        Assert.False(summoned.AllowsDrops);
        var deathCell = Kill(world, fighter, summoned);

        Assert.False(
            world.Arena.TryGetGroundItemAtCell(deathCell.X, deathCell.Y, out _),
            "a GM summon pays neither experience nor loot, even when a player lands the kill");
        Assert.DoesNotContain(world.Player(fighter).InventoryManager.BagItems, item => item.ItemId == RedPotionId);
    }

    [Fact]
    public void GmKillAll_DropsNothingEvenAfterAPlayerHit() {
        (int cx, int cy) = (0, 0);
        using (var probe = new TestWorld()) {
            (cx, cy) = probe.CenterSpawnCell;
        }

        // An ogre (680 HP) survives one level-1 hit, so the monster carries player kill credit when the GM wipes it.
        using var world = new TestWorld(
            dwellAreas: new[] {
                new GameWorldDwellAreaConfig(
                    MonsterId: 47,
                    Count: 1,
                    Area: new GameWorldDwellAreaBoundsConfig(cx - 2, cy - 2, cx + 2, cy + 2)),
            },
            dropRandom: new ScriptedDropRandom(0.0, 1));
        var gm = world.JoinPlayer("gm-player", isGm: true);
        var fighter = world.JoinPlayer("fighter");
        var ogre = Assert.Single(world.Arena.EnumerateMonsters().Where(monster => monster.CatalogMonsterId == 47 && !monster.Dead));
        var fighterEntity = world.Player(fighter);

        // The ogre is hostile and chases, so wait until it is inside melee reach before the hit is accepted.
        Assert.True(
            world.AdvanceUntil(
                () => Math.Max(Math.Abs(fighterEntity.PosX - ogre.PosX), Math.Abs(fighterEntity.PosY - ogre.PosY)) <= fighterEntity.AttackRange + 1,
                timeoutMilliseconds: 6_000),
            "the ogre must come into melee reach for the credit hit");
        world.Send(fighter, AttackPacket(ogre.MonsterId));
        Assert.True(
            world.AdvanceUntil(() => ogre.KillingBlowPlayerId == fighterEntity.PlayerId, timeoutMilliseconds: 3_000),
            "the player hit must be recorded as the kill credit");
        Assert.False(ogre.Dead, "the ogre must still be alive so the wipe, not the player, lands the killing blow");

        var deathCell = (ogre.PosX, ogre.PosY);
        fighter.ClearMessages();
        world.Send(gm, new ClientMessage { KillAllMonstersRequested = new KillAllMonstersRequested() });
        Assert.True(world.AdvanceUntil(() => ogre.Dead), "the GM wipe must kill the monster");

        Assert.False(world.Arena.TryGetGroundItemAtCell(deathCell.PosX, deathCell.PosY, out _), "a GM wipe must not feed loot");
        Assert.Empty(fighter.All<ExpGained>());
        Assert.Empty(fighterEntity.InventoryManager.BagItems);
    }

    // 4) Pickup ------------------------------------------------------------------

    [Fact]
    public void Pickup_TakesTheExactInstanceAndClearsTheGround() {
        using var world = new TestWorld();
        var session = world.JoinPlayer("rainer");
        var player = world.Player(session);
        var itemUid = DropOneItemAtOwnCell(world, session, player, RedPotionId, quantity: 2);

        session.ClearMessages();
        PickUp(world, session, player.PosX, player.PosY, itemUid);

        var carried = Assert.Single(player.InventoryManager.BagItems.Where(item => item.ItemUid == itemUid));
        Assert.Equal(RedPotionId, carried.ItemId);
        Assert.Equal(2, carried.Quantity);
        var added = Assert.Single(session.All<ItemAddedToBag>());
        Assert.Equal(itemUid, added.Item.ItemUid);
        Assert.False(world.Arena.TryGetGroundItemAtCell(player.PosX, player.PosY, out _));
    }

    [Fact]
    public void Pickup_FromBeyondRange_IsRefusedAndLeavesTheItem() {
        using var world = new TestWorld();
        var owner = world.JoinPlayer("owner");
        var ownerPlayer = world.Player(owner);
        var itemUid = DropOneItemAtOwnCell(world, owner, ownerPlayer, RedPotionId);

        var farCell = world.FindFreeCellNear(ownerPlayer.PosX, ownerPlayer.PosY, maxRadius: 6, skipDistance: 3);
        var stranger = world.JoinPlayer("stranger", persistedState: StateAt(farCell.X, farCell.Y));
        var strangerPlayer = world.Player(stranger);

        PickUp(world, stranger, ownerPlayer.PosX, ownerPlayer.PosY, itemUid);

        Assert.DoesNotContain(strangerPlayer.InventoryManager.BagItems, item => item.ItemUid == itemUid);
        Assert.DoesNotContain(stranger.Messages, message => message.PayloadCase == ServerMessage.PayloadOneofCase.ItemAddedToBag);
        Assert.True(
            world.Arena.TryGetGroundItemAtCell(ownerPlayer.PosX, ownerPlayer.PosY, out _),
            "a refused pickup must leave the item on the ground");
        Assert.Contains(stranger.Messages, message =>
            message.PayloadCase == ServerMessage.PayloadOneofCase.SendMessage &&
            message.SendMessage.Message.Contains("too far"));
    }

    [Fact]
    public void Pickup_WhileDead_IsIgnored() {
        using var world = new TestWorld();
        var owner = world.JoinPlayer("owner");
        var ownerPlayer = world.Player(owner);
        var itemUid = DropOneItemAtOwnCell(world, owner, ownerPlayer, RedPotionId);

        var next = world.FindFreeCellNear(ownerPlayer.PosX, ownerPlayer.PosY, maxRadius: 2, skipDistance: 1);
        var dead = world.JoinPlayer("dead-one", persistedState: StateAt(next.X, next.Y, hp: 0));
        var deadPlayer = world.Player(dead);
        Assert.True(deadPlayer.IsDead);

        PickUp(world, dead, ownerPlayer.PosX, ownerPlayer.PosY, itemUid);

        Assert.DoesNotContain(deadPlayer.InventoryManager.BagItems, item => item.ItemUid == itemUid);
        Assert.True(world.Arena.TryGetGroundItemAtCell(ownerPlayer.PosX, ownerPlayer.PosY, out _));
    }

    [Fact]
    public void Pickup_WithAFullBag_IsRefusedWithANoticeAndLeavesTheItem() {
        var capacity = ServerTestData.Instance.Settings.ResolveInventory();
        using var world = new TestWorld();
        var owner = world.JoinPlayer("owner");
        var ownerPlayer = world.Player(owner);
        var itemUid = DropOneItemAtOwnCell(world, owner, ownerPlayer, RedPotionId);

        var next = world.FindFreeCellNear(ownerPlayer.PosX, ownerPlayer.PosY, maxRadius: 2, skipDistance: 1);
        var full = world.JoinPlayer("full-bag", persistedState: StateAt(next.X, next.Y, bag: FullBag(capacity.MaxBagSlots)));
        var fullPlayer = world.Player(full);
        Assert.Equal(capacity.MaxBagSlots, fullPlayer.InventoryManager.BagEntryCount);

        PickUp(world, full, ownerPlayer.PosX, ownerPlayer.PosY, itemUid);

        Assert.Equal(capacity.MaxBagSlots, fullPlayer.InventoryManager.BagEntryCount);
        Assert.DoesNotContain(fullPlayer.InventoryManager.BagItems, item => item.ItemUid == itemUid);
        Assert.DoesNotContain(full.Messages, message => message.PayloadCase == ServerMessage.PayloadOneofCase.ItemAddedToBag);
        Assert.Contains(full.Messages, message =>
            message.PayloadCase == ServerMessage.PayloadOneofCase.SendMessage &&
            message.SendMessage.Message.Contains("bag is full"));
        Assert.True(
            world.Arena.TryGetGroundItemAtCell(ownerPlayer.PosX, ownerPlayer.PosY, out var stillThere),
            "a full bag must not consume the ground item");
        Assert.Equal(itemUid, stillThere.ItemUid);
    }

    [Fact]
    public void Pickup_MergesIntoAnExistingStack() {
        using var world = new TestWorld();
        var owner = world.JoinPlayer("owner");
        var ownerPlayer = world.Player(owner);
        var droppedUid = DropOneItemAtOwnCell(world, owner, ownerPlayer, RedPotionId, quantity: 2);

        var next = world.FindFreeCellNear(ownerPlayer.PosX, ownerPlayer.PosY, maxRadius: 2, skipDistance: 1);
        var carrierUid = 7_000_001;
        var carrier = world.JoinPlayer(
            "carrier",
            persistedState: StateAt(next.X, next.Y, bag: new[] {
                new PersistedInventoryItem(RedPotionId, carrierUid, null, null, 1, 0, null),
            }));
        var carrierPlayer = world.Player(carrier);

        PickUp(world, carrier, ownerPlayer.PosX, ownerPlayer.PosY, droppedUid);

        var stack = Assert.Single(carrierPlayer.InventoryManager.BagItems.Where(item => item.ItemId == RedPotionId));
        Assert.Equal(carrierUid, stack.ItemUid);
        Assert.Equal(3, stack.Quantity);
        Assert.Equal(1, carrierPlayer.InventoryManager.BagEntryCount);
    }

    [Fact]
    public void ConcurrentPickup_ExactlyOnePlayerGetsTheItem() {
        using var world = new TestWorld();
        var owner = world.JoinPlayer("owner");
        var ownerPlayer = world.Player(owner);
        var itemUid = DropOneItemAtOwnCell(world, owner, ownerPlayer, RedPotionId);

        var next = world.FindFreeCellNear(ownerPlayer.PosX, ownerPlayer.PosY, maxRadius: 2, skipDistance: 1);
        var rival = world.JoinPlayer("rival", persistedState: StateAt(next.X, next.Y));
        var rivalPlayer = world.Player(rival);

        owner.ClearMessages();
        rival.ClearMessages();

        // Both requests land in the same dispatch: the world worker resolves them one after the other.
        world.SendQueued(owner, PickUpPacket(ownerPlayer.PosX, ownerPlayer.PosY, itemUid));
        world.SendQueued(rival, PickUpPacket(ownerPlayer.PosX, ownerPlayer.PosY, itemUid));
        world.Flush();

        var ownerWon = ownerPlayer.InventoryManager.BagItems.Any(item => item.ItemUid == itemUid);
        var rivalWon = rivalPlayer.InventoryManager.BagItems.Any(item => item.ItemUid == itemUid);
        Assert.True(ownerWon ^ rivalWon, "exactly one player may take the same ground item");
        Assert.Equal(1, owner.CountArtefacts<ItemAddedToBag>() + rival.CountArtefacts<ItemAddedToBag>());
        Assert.False(world.Arena.TryGetGroundItemAtCell(ownerPlayer.PosX, ownerPlayer.PosY, out _));
    }

    [Fact]
    public void ReplayedPickupPacket_PaysOnlyOnce() {
        using var world = new TestWorld();
        var session = world.JoinPlayer("rainer");
        var player = world.Player(session);
        var itemUid = DropOneItemAtOwnCell(world, session, player, RedPotionId, quantity: 2);

        session.ClearMessages();
        var packet = PickUpPacket(player.PosX, player.PosY, itemUid);
        world.Send(session, packet);
        world.Send(session, packet);

        var carried = Assert.Single(player.InventoryManager.BagItems.Where(item => item.ItemUid == itemUid));
        Assert.Equal(2, carried.Quantity);
        Assert.Equal(1, session.CountArtefacts<ItemAddedToBag>());
    }

    [Fact]
    public void Pickup_RejectsAPacketThatNamesAnotherInstance() {
        using var world = new TestWorld();
        var session = world.JoinPlayer("rainer");
        var player = world.Player(session);
        var itemUid = DropOneItemAtOwnCell(world, session, player, RedPotionId, quantity: 1);

        session.ClearMessages();
        PickUp(world, session, player.PosX, player.PosY, itemUid + 1);

        Assert.DoesNotContain(player.InventoryManager.BagItems, item => item.ItemUid == itemUid);
        Assert.True(world.Arena.TryGetGroundItemAtCell(player.PosX, player.PosY, out var stillThere));
        Assert.Equal(itemUid, stillThere.ItemUid);
    }

    // 5) Persistence and regressions ---------------------------------------------

    [Fact]
    public async Task PickedUpItem_SurvivesSaveAndReloadWithoutDuplication() {
        using var world = new TestWorld();
        var session = world.JoinPlayer("rainer");
        var player = world.Player(session);
        var itemUid = DropOneItemAtOwnCell(world, session, player, RedPotionId, quantity: 3);
        PickUp(world, session, player.PosX, player.PosY, itemUid);

        var saved = await world.RequestSave(session).Task;
        Assert.NotNull(saved);
        var savedPotion = Assert.Single(saved!.BagItems!.Where(item => item.ItemId == RedPotionId));
        Assert.Equal(itemUid, savedPotion.ItemUid);
        Assert.Equal(3, savedPotion.Quantity);

        // A different world (server restart / reconnect) loads the same save: the item is there once, not twice.
        using var reloaded = new TestWorld();
        var rejoin = reloaded.JoinPlayer("rainer", persistedState: saved);
        var reloadedPlayer = reloaded.Player(rejoin);

        var reloadedPotion = Assert.Single(reloadedPlayer.InventoryManager.BagItems.Where(item => item.ItemId == RedPotionId));
        Assert.Equal(itemUid, reloadedPotion.ItemUid);
        Assert.Equal(3, reloadedPotion.Quantity);
        Assert.True(
            reloadedPlayer.InventoryManager.BagItems.Count(item => item.ItemId == RedPotionId) == 1,
            "reloading a save must not duplicate the stack");
    }

    [Fact]
    public void PickedUpPotion_StillHealsWhenConsumed() {
        using var world = new TestWorld();
        var owner = world.JoinPlayer("owner");
        var ownerPlayer = world.Player(owner);
        var itemUid = DropOneItemAtOwnCell(world, owner, ownerPlayer, RedPotionId);

        var next = world.FindFreeCellNear(ownerPlayer.PosX, ownerPlayer.PosY, maxRadius: 2, skipDistance: 1);
        var hero = world.JoinPlayer("hero", persistedState: StateAt(next.X, next.Y, hp: 500));
        var heroPlayer = world.Player(hero);

        PickUp(world, hero, ownerPlayer.PosX, ownerPlayer.PosY, itemUid);
        Assert.Contains(heroPlayer.InventoryManager.BagItems, item => item.ItemUid == itemUid);

        hero.ClearMessages();
        world.Send(hero, new ClientMessage { ConsumeItemRequest = new ConsumeItemRequest { ItemUid = itemUid } });

        Assert.Equal(650, heroPlayer.Hp);
        Assert.Equal(150, Assert.Single(hero.All<HpUpdated>()).Hp - 500);
        Assert.True(
            heroPlayer.InventoryManager.BagItems.Count == 0,
            "the last unit of the stack is consumed");
    }

    // helpers --------------------------------------------------------------------

    private static TestWorld NewWorldWithOneSlime(double alwaysDropQuantity) {
        (int cx, int cy) = (0, 0);
        using (var probe = new TestWorld()) {
            (cx, cy) = probe.CenterSpawnCell;
        }

        return new TestWorld(
            dwellAreas: new[] {
                new GameWorldDwellAreaConfig(
                    MonsterId: 1,
                    Count: 1,
                    Area: new GameWorldDwellAreaBoundsConfig(cx - 2, cy - 2, cx + 2, cy + 2)),
            },
            dropRandom: new ScriptedDropRandom(new[] { 0.0 }, new[] { (int)alwaysDropQuantity }));
    }

    private static GameWorldMonster SingleSlime(TestWorld world) =>
        Assert.Single(world.Arena.EnumerateMonsters().Where(monster => monster.CatalogMonsterId == 1 && !monster.Dead));

    /// <summary>Attacks the monster until it dies and returns the cell it died on.</summary>
    private static (int X, int Y) Kill(TestWorld world, TestSession session, GameWorldMonster monster) {
        var player = world.Player(session);
        world.AdvanceUntil(() => player.IsMonsterInRange(monster.MonsterId));
        for (var attempt = 0; attempt < 20 && !monster.Dead; attempt++) {
            world.Send(session, AttackPacket(monster.MonsterId));
            world.Advance(220);
        }

        Assert.True(monster.Dead, $"a level-1 attack must kill the {monster.Name} (hp {monster.Hp})");
        return (monster.PosX, monster.PosY);
    }

    /// <summary>The wire omits <c>quantity</c> when it is 1, so an absent field means one unit.</summary>
    private static int GroundQuantity(GroundItemEntry entry) => entry.HasQuantity ? entry.Quantity : 1;

    private static ClientMessage AttackPacket(long monsterId) => new() {
        PlayerAttackedMonsterRequest = new PlayerAttackedMonsterRequest {
            MonsterId = monsterId,
            RangedAttack = false,
            AttackType = (int)AttackType.NoInterrupt,
        },
    };

    private static void PickUp(TestWorld world, TestSession session, int x, int y, long itemUid) =>
        world.Send(session, PickUpPacket(x, y, itemUid));

    private static ClientMessage PickUpPacket(int x, int y, long itemUid) => new() {
        PlayerItemPickupRequested = new PlayerItemPickupRequested {
            X = x,
            Y = y,
            ItemUid = itemUid,
        },
    };

    /// <summary>
    /// Seeds one item stack in the player's bag through the authoritative inventory manager (<c>CreateItemRequest</c> is
    /// GM-only, and this phase's pickup rules must hold for ordinary players) and then drops it on the player's own cell
    /// with the normal drop packet. Returns the ground instance id.
    /// </summary>
    private static long DropOneItemAtOwnCell(
        TestWorld world,
        TestSession session,
        GameWorldPlayer player,
        int itemId,
        int quantity = 1) {
        var uid = 8_100_000 + (Interlocked.Increment(ref dropSeedCounter) * 100) + itemId;
        Assert.True(
            player.InventoryManager.TryAddGroundItemToBag(
                new GroundItemState(itemId, uid, quantity, null, player.PosX, player.PosY),
                new InventoryCapacity(1_000, 9_999),
                out _),
            $"test setup could not seed item {itemId} for the drop");

        session.ClearMessages();
        world.Send(session, new ClientMessage { PlayerItemDropRequested = new PlayerItemDropRequested { ItemUid = uid } });

        Assert.True(world.Arena.TryGetGroundItemAtCell(player.PosX, player.PosY, out var groundItem));
        return groundItem.ItemUid;
    }

    private static int dropSeedCounter;

    private static PersistedInventoryItem[] FullBag(int slots) {
        var rows = new PersistedInventoryItem[slots];
        for (var i = 0; i < slots; i++) {
            rows[i] = new PersistedInventoryItem(
                ItemId: 1,
                ItemUid: 5_000_000 + i,
                BagX: null,
                BagY: null,
                Quantity: 1,
                BagZIndex: i,
                EffectOverrides: null);
        }

        return rows;
    }

    private static PlayerPersistenceState StateAt(
        int x,
        int y,
        int? hp = null,
        PersistedInventoryItem[]? bag = null) =>
        new(
            GameWorldId: "aresden",
            X: x,
            Y: y,
            MovementSpeedMs: 220,
            CastSpeedMs: 1_200,
            AttackSpeedMs: 600,
            AttackRange: 3,
            Damage: 100,
            StunDuration: 500,
            AttackType: (int)AttackType.NoInterrupt,
            AttackMode: true,
            RunMode: true,
            AllowDashAttack: true,
            BagItems: bag,
            CharacterName: "Tester",
            Level: 1,
            Exp: 0,
            Hp: hp,
            Mp: null);
}

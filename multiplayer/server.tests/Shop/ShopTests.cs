using Mmorpg.Network;
using Server;
using Server.Economy;
using Server.Helpers;
using Server.Tests.Infrastructure;
using Server.Utils;
using Server.World;
using Server.World.Game;
using Xunit;

namespace Server.Tests.Shops;

/// <summary>
/// Phase 3-1 NPC shop: the packaged price file, the world placements, opening the window, buying and selling, the
/// server-side checks (balance, bag room, ownership, equipped items, distance), idempotent request ids, and adena
/// persistence across a save and a reload.
/// </summary>
public sealed class ShopTests {
    // Item ids from Config/Items.json.
    private const int RedPotionId = 36;
    private const int BigRedPotionId = 164;
    private const int SuperRedPotionId = 307;
    private const int BluePotionId = 165;
    private const int BigBluePotionId = 166;
    private const int SuperBluePotionId = 308;
    private const int WeaponId = 1;

    // 1) Configuration and placement -------------------------------------------------

    [Fact]
    public void PackagedShops_SellThreeHpAndThreeMpPotionsWithPrices() {
        var data = ServerTestData.Instance;
        var rowIds = data.ShopItemIds;

        Assert.Equal(new[] { RedPotionId, BigRedPotionId, SuperRedPotionId, BluePotionId, BigBluePotionId, SuperBluePotionId }.OrderBy(id => id), rowIds);
        foreach (var itemId in rowIds) {
            var row = data.ShopRow(itemId);
            var def = data.ItemsById[itemId];
            Assert.Contains("Potion", def.Name, StringComparison.Ordinal);
            Assert.True(row.BuyPrice > 0, $"{def.Name} must have a buy price.");
            Assert.True(row.SellPrice > 0, $"{def.Name} must have a sell price.");
            Assert.True(row.SellPrice < row.BuyPrice, $"{def.Name} must not be a money pump (sell < buy).");
        }

        // The three tiers stay ordered by restore strength, so a bigger potion costs more.
        Assert.True(data.ShopRow(RedPotionId).BuyPrice < data.ShopRow(BigRedPotionId).BuyPrice);
        Assert.True(data.ShopRow(BigRedPotionId).BuyPrice < data.ShopRow(SuperRedPotionId).BuyPrice);
        Assert.True(data.ShopRow(BluePotionId).BuyPrice < data.ShopRow(BigBluePotionId).BuyPrice);
        Assert.True(data.ShopRow(BigBluePotionId).BuyPrice < data.ShopRow(SuperBluePotionId).BuyPrice);
    }

    [Fact]
    public void PackagedShops_BindTheShopKeeperNpc() {
        var data = ServerTestData.Instance;
        var shop = data.GeneralStore;

        Assert.Equal(0, data.ShopNpcCatalogId);
        Assert.Equal("shop keeper", data.NpcsById[0].Name, ignoreCase: true);
        Assert.Same(shop, data.Shops.ShopsByNpcCatalogId[0]);
    }

    [Theory]
    [InlineData("aresden")]
    [InlineData("elvine")]
    public void TownConfig_PlacesTheShopKeeperOnAWalkableCell(string worldId) {
        var data = ServerTestData.Instance;
        var worlds = TestRepository.LoadConfig<GameWorldConfig[]>("GameWorlds.json");
        var world = worlds.Single(w => w.Id == worldId);

        Assert.NotNull(world.Npcs);
        var placement = Assert.Single(world.Npcs!, npc => npc.NpcId == data.ShopNpcCatalogId);

        // The configured cell must be inside the map, walkable and not a portal cell: the NPC has to be reachable.
        var tracker = data.CreateOccupancy(world.Map);
        Assert.InRange(placement.X, 0, tracker.SizeX - 1);
        Assert.InRange(placement.Y, 0, tracker.SizeY - 1);
        Assert.True(tracker.IsFree(placement.X, placement.Y), $"{worldId} shop NPC cell ({placement.X},{placement.Y}) is blocked.");
        Assert.InRange(placement.Direction, 0, 7);

        // Placing it near the town centre is what makes a freshly spawned character able to trade.
        var spawn = Location.FindNearestFreeLocation(
            tracker.IsFreeAndNotTeleportCell,
            tracker.SizeX / 2,
            tracker.SizeY / 2,
            Math.Max(tracker.SizeX, tracker.SizeY));
        Assert.NotNull(spawn);
        var distance = Location.GetDistance(spawn!.Value.X, spawn.Value.Y, placement.X, placement.Y);
        Assert.True(distance <= Shop.InteractionRangeCells, $"{worldId} shop NPC is {distance} cells from the spawn cell.");
    }

    [Fact]
    public void ShopCatalog_RejectsAnItemThatIsNotInItemsJson() {
        var data = ServerTestData.Instance;
        var broken = new[] {
            new ShopConfig("bad", "Bad", new[] { 0 }, new[] { new ShopItemConfig(999_999, 10, 5) }),
        };

        var error = Assert.Throws<InvalidOperationException>(() => Config.BuildShopCatalog(broken, data.ItemsById, data.NpcsById));
        Assert.Contains("Items.json", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ShopCatalog_RejectsTwoShopsBehindOneNpc() {
        var data = ServerTestData.Instance;
        var broken = new[] {
            new ShopConfig("a", "A", new[] { 0 }, new[] { new ShopItemConfig(RedPotionId, 10, 5) }),
            new ShopConfig("b", "B", new[] { 0 }, new[] { new ShopItemConfig(RedPotionId, 10, 5) }),
        };

        var error = Assert.Throws<InvalidOperationException>(() => Config.BuildShopCatalog(broken, data.ItemsById, data.NpcsById));
        Assert.Contains("more than one shop", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ShopCatalog_RejectsARowWithoutAnyPrice() {
        var data = ServerTestData.Instance;
        var broken = new[] {
            new ShopConfig("free", "Free", new[] { 0 }, new[] { new ShopItemConfig(RedPotionId, 0, 0) }),
        };

        var error = Assert.Throws<InvalidOperationException>(() => Config.BuildShopCatalog(broken, data.ItemsById, data.NpcsById));
        Assert.Contains("neither a buyPrice nor a sellPrice", error.Message, StringComparison.Ordinal);
    }

    // 2) Opening the window ----------------------------------------------------------

    [Fact]
    public void Open_ListsEveryPricedRowWithItsPriceAndOwnedQuantity() {
        using var fixture = new ShopFixture(bag: new[] { BagRow(RedPotionId, 9_001, 2) });
        var opened = fixture.OpenShop();

        var data = ServerTestData.Instance;
        Assert.Equal(6, opened.Items.Count);
        Assert.Equal(fixture.NpcId, opened.NpcId);
        Assert.Equal(0, opened.CatalogNpcId);
        Assert.Equal(data.GeneralStore.Id, opened.ShopId);
        Assert.Equal(fixture.Player.Adena, opened.Adena);

        var red = opened.Items.Single(row => row.ItemId == RedPotionId);
        Assert.Equal(data.ShopRow(RedPotionId).BuyPrice, red.BuyPrice);
        Assert.Equal(data.ShopRow(RedPotionId).SellPrice, red.SellPrice);
        Assert.Equal(2, red.OwnedQuantity);
        Assert.Contains("Red Potion", red.Name, StringComparison.Ordinal);

        // A row the player carries none of reports zero rather than being omitted.
        Assert.Equal(0, opened.Items.Single(row => row.ItemId == SuperBluePotionId).OwnedQuantity);
    }

    [Fact]
    public void Open_FromTooFarAway_IsRefusedWithoutOpeningTheWindow() {
        using var fixture = new ShopFixture(placeNpcFarAway: true);
        fixture.Session.ClearMessages();

        fixture.Send(new ClientMessage { ShopOpenRequest = new ShopOpenRequest { NpcId = fixture.NpcId } });

        Assert.False(fixture.Session.Has<ShopOpened>());
        var notice = Assert.Single(fixture.Session.All<SendMessage>());
        Assert.Contains("closer", notice.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Null(fixture.Player.OpenShopNpcId);
    }

    // 3) Buying ----------------------------------------------------------------------

    [Fact]
    public void Buy_DeductsAdenaAndAddsTheItemsInOneTrade() {
        using var fixture = new ShopFixture(adena: 1_000);
        fixture.OpenShop();
        var price = ServerTestData.Instance.ShopRow(BigRedPotionId).BuyPrice;
        fixture.Session.ClearMessages();

        var result = fixture.Buy(BigRedPotionId, 3, "buy-1");

        Assert.Equal(ShopTransactionOutcome.Success, result.Outcome);
        Assert.Equal(3, result.Quantity);
        Assert.Equal(price, result.UnitPrice);
        Assert.Equal(price * 3, result.TotalPrice);
        Assert.Equal(1_000 - price * 3, result.Adena);
        Assert.Equal(1_000 - price * 3, fixture.Player.Adena);

        var stack = Assert.Single(fixture.Player.InventoryManager.BagItems, item => item.ItemId == BigRedPotionId);
        Assert.Equal(3, stack.Quantity);

        // The client is told about the new stack and the new balance.
        Assert.Single(fixture.Session.All<ItemAddedToBag>());
        var adena = fixture.Session.All<AdenaUpdated>().Last();
        Assert.Equal(fixture.Player.Adena, adena.Adena);
    }

    [Fact]
    public void Buy_TopsUpAnExistingStackBeforeUsingANewBagEntry() {
        using var fixture = new ShopFixture(adena: 1_000, bag: new[] { BagRow(RedPotionId, 9_001, 4) });
        fixture.OpenShop();

        fixture.Buy(RedPotionId, 3, "buy-stack");

        var stack = Assert.Single(fixture.Player.InventoryManager.BagItems, item => item.ItemId == RedPotionId);
        Assert.Equal(9_001, stack.ItemUid);
        Assert.Equal(7, stack.Quantity);
        Assert.Equal(1, fixture.Player.InventoryManager.BagEntryCount);
    }

    [Fact]
    public void Buy_ReplayedRequestId_IsChargedOnlyOnce() {
        using var fixture = new ShopFixture(adena: 1_000);
        fixture.OpenShop();
        var price = ServerTestData.Instance.ShopRow(RedPotionId).BuyPrice;

        var first = fixture.Buy(RedPotionId, 2, "same-key");
        var second = fixture.Buy(RedPotionId, 2, "same-key");

        Assert.Equal(ShopTransactionOutcome.Success, first.Outcome);
        Assert.Equal(ShopTransactionOutcome.DuplicateReplayed, second.Outcome);
        Assert.Equal(first.TotalPrice, second.TotalPrice);
        Assert.Equal(1_000 - price * 2, fixture.Player.Adena);
        Assert.Equal(2, Assert.Single(fixture.Player.InventoryManager.BagItems, item => item.ItemId == RedPotionId).Quantity);
        Assert.Single(fixture.Session.All<ItemAddedToBag>());
    }

    [Fact]
    public void Buy_FiveDuplicatePacketsInOneDispatch_AreChargedOnce() {
        using var fixture = new ShopFixture(adena: 1_000);
        fixture.OpenShop();
        var price = ServerTestData.Instance.ShopRow(RedPotionId).BuyPrice;
        fixture.Session.ClearMessages();

        var packet = new ClientMessage {
            ShopBuyRequest = new ShopBuyRequest { NpcId = fixture.NpcId, ItemId = RedPotionId, Quantity = 4, RequestId = "burst" },
        };
        for (var i = 0; i < 5; i++) {
            fixture.World.SendQueued(fixture.Session, packet);
        }

        fixture.World.Flush();

        Assert.Equal(1_000 - price * 4, fixture.Player.Adena);
        Assert.Equal(4, Assert.Single(fixture.Player.InventoryManager.BagItems, item => item.ItemId == RedPotionId).Quantity);
        var results = fixture.Session.All<ShopTransactionResult>().ToArray();
        Assert.Equal(5, results.Count(result => result.RequestId == "burst"));
        Assert.Single(results, result => result.Outcome == ShopTransactionOutcome.Success);
        Assert.Equal(4, results.Count(result => result.Outcome == ShopTransactionOutcome.DuplicateReplayed));
    }

    [Fact]
    public void Buy_WithoutEnoughAdena_RefusesAndChangesNothing() {
        using var fixture = new ShopFixture(adena: 10);
        fixture.OpenShop();
        fixture.Session.ClearMessages();

        var result = fixture.Buy(SuperRedPotionId, 1, "poor");

        Assert.Equal(ShopTransactionOutcome.InsufficientAdena, result.Outcome);
        Assert.Equal(10, fixture.Player.Adena);
        Assert.DoesNotContain(fixture.Player.InventoryManager.BagItems, item => item.ItemId == SuperRedPotionId);
        Assert.Empty(fixture.Session.All<ItemAddedToBag>());
        Assert.Empty(fixture.Session.All<AdenaUpdated>());
    }

    [Fact]
    public void Buy_WithAFullBag_RefusesAndKeepsTheAdena() {
        var fullBag = new PersistedInventoryItem[ServerTestData.Instance.Settings.ResolveInventory().MaxBagSlots];
        for (var i = 0; i < fullBag.Length; i++) {
            fullBag[i] = new PersistedInventoryItem(WeaponId, 8_000_000 + i, null, null, 1, i, null);
        }

        using var fixture = new ShopFixture(adena: 1_000, bag: fullBag);
        fixture.OpenShop();
        fixture.Session.ClearMessages();

        var result = fixture.Buy(RedPotionId, 1, "full-bag");

        Assert.Equal(ShopTransactionOutcome.BagFull, result.Outcome);
        Assert.Equal(1_000, fixture.Player.Adena);
        Assert.Equal(fullBag.Length, fixture.Player.InventoryManager.BagEntryCount);
        Assert.DoesNotContain(fixture.Player.InventoryManager.BagItems, item => item.ItemId == RedPotionId);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    [InlineData(Config.MaxShopTransactionQuantity + 1)]
    public void Buy_WithAnImpossibleQuantity_IsRejectedBeforeAnyCheck(int quantity) {
        using var fixture = new ShopFixture(adena: 1_000);
        fixture.OpenShop();

        var result = fixture.Buy(RedPotionId, quantity, $"qty-{quantity}");

        Assert.Equal(ShopTransactionOutcome.InvalidQuantity, result.Outcome);
        Assert.Equal(1_000, fixture.Player.Adena);
        Assert.Empty(fixture.Player.InventoryManager.BagItems);
    }

    [Fact]
    public void Buy_ASecondAffordableOnlyPurchase_StopsAtTheBalance() {
        using var fixture = new ShopFixture(adena: 100);
        fixture.OpenShop();
        var price = ServerTestData.Instance.ShopRow(RedPotionId).BuyPrice;
        var affordable = (int)(100 / price);

        var first = fixture.Buy(RedPotionId, affordable, "first");
        var second = fixture.Buy(RedPotionId, 1, "second");

        Assert.Equal(ShopTransactionOutcome.Success, first.Outcome);
        Assert.Equal(ShopTransactionOutcome.InsufficientAdena, second.Outcome);
        Assert.Equal(100 - price * affordable, fixture.Player.Adena);
        Assert.Equal(affordable, Assert.Single(fixture.Player.InventoryManager.BagItems, item => item.ItemId == RedPotionId).Quantity);
    }

    [Fact]
    public void Buy_AnItemTheShopDoesNotSell_IsRefused() {
        using var fixture = new ShopFixture(adena: 10_000);
        fixture.OpenShop();

        var result = fixture.Buy(WeaponId, 1, "not-sold");

        Assert.Equal(ShopTransactionOutcome.UnknownItem, result.Outcome);
        Assert.Equal(10_000, fixture.Player.Adena);
        Assert.Empty(fixture.Player.InventoryManager.BagItems);
    }

    [Fact]
    public void Buy_WithoutOpeningTheWindow_IsRefused() {
        using var fixture = new ShopFixture(adena: 1_000);

        var result = fixture.Buy(RedPotionId, 1, "no-window");

        Assert.Equal(ShopTransactionOutcome.InvalidRequest, result.Outcome);
        Assert.Equal(1_000, fixture.Player.Adena);
    }

    [Fact]
    public void Buy_RecordsDirtyStateSoTheAutoSaveSeesIt() {
        using var fixture = new ShopFixture(adena: 1_000);
        fixture.OpenShop();
        var revisionBefore = fixture.Player.SaveRevision;

        fixture.Buy(RedPotionId, 1, "dirty");

        Assert.True(fixture.Player.SaveRevision > revisionBefore);
    }

    // 4) Selling ---------------------------------------------------------------------

    [Fact]
    public void Sell_CreditsAdenaAndRemovesExactlyTheSoldUnits() {
        using var fixture = new ShopFixture(bag: new[] { BagRow(RedPotionId, 9_100, 5) });
        fixture.OpenShop();
        var price = ServerTestData.Instance.ShopRow(RedPotionId).SellPrice;
        fixture.Session.ClearMessages();

        var result = fixture.Sell(9_100, 3, "sell-1");

        Assert.Equal(ShopTransactionOutcome.Success, result.Outcome);
        Assert.Equal(price * 3, result.TotalPrice);
        Assert.Equal(price * 3, fixture.Player.Adena);
        var stack = Assert.Single(fixture.Player.InventoryManager.BagItems, item => item.ItemId == RedPotionId);
        Assert.Equal(2, stack.Quantity);
        Assert.Equal(fixture.Player.Adena, fixture.Session.All<AdenaUpdated>().Last().Adena);
    }

    [Fact]
    public void Sell_TheWholeStack_RemovesItsBagEntry() {
        using var fixture = new ShopFixture(bag: new[] { BagRow(BluePotionId, 9_200, 2) });
        fixture.OpenShop();
        fixture.Session.ClearMessages();

        var result = fixture.Sell(9_200, 2, "sell-all");

        Assert.Equal(ShopTransactionOutcome.Success, result.Outcome);
        Assert.Empty(fixture.Player.InventoryManager.BagItems);
        Assert.Single(fixture.Session.All<ItemRemovedFromBag>());
    }

    [Fact]
    public void Sell_ReplayedRequestId_CreditsOnlyOnce() {
        using var fixture = new ShopFixture(bag: new[] { BagRow(RedPotionId, 9_300, 5) });
        fixture.OpenShop();
        var price = ServerTestData.Instance.ShopRow(RedPotionId).SellPrice;

        var first = fixture.Sell(9_300, 2, "sell-dup");
        var second = fixture.Sell(9_300, 2, "sell-dup");

        Assert.Equal(ShopTransactionOutcome.Success, first.Outcome);
        Assert.Equal(ShopTransactionOutcome.DuplicateReplayed, second.Outcome);
        Assert.Equal(price * 2, fixture.Player.Adena);
        Assert.Equal(3, Assert.Single(fixture.Player.InventoryManager.BagItems, item => item.ItemId == RedPotionId).Quantity);
    }

    [Fact]
    public void Sell_AnEquippedItem_IsRefused() {
        using var fixture = new ShopFixture();
        fixture.OpenShop();
        var equipped = fixture.Player.InventoryManager.EquippedItems["weapon"];

        var result = fixture.Sell(equipped.ItemUid, 1, "equipped");

        Assert.Equal(ShopTransactionOutcome.ItemEquipped, result.Outcome);
        Assert.Equal(0, fixture.Player.Adena);
        Assert.Contains("weapon", fixture.Player.InventoryManager.EquippedItems.Keys);
    }

    [Fact]
    public void Sell_AnItemTheShopDoesNotBuy_IsRefused() {
        using var fixture = new ShopFixture(bag: new[] { BagRow(WeaponId, 9_400, 1) });
        fixture.OpenShop();

        var result = fixture.Sell(9_400, 1, "junk");

        Assert.Equal(ShopTransactionOutcome.ItemNotSellable, result.Outcome);
        Assert.Equal(0, fixture.Player.Adena);
        Assert.Single(fixture.Player.InventoryManager.BagItems);
    }

    [Fact]
    public void Sell_MoreThanTheStackHolds_IsRefused() {
        using var fixture = new ShopFixture(bag: new[] { BagRow(RedPotionId, 9_500, 2) });
        fixture.OpenShop();

        var result = fixture.Sell(9_500, 3, "too-many");

        Assert.Equal(ShopTransactionOutcome.ItemNotOwned, result.Outcome);
        Assert.Equal(0, fixture.Player.Adena);
        Assert.Equal(2, Assert.Single(fixture.Player.InventoryManager.BagItems).Quantity);
    }

    [Fact]
    public void Sell_AnUnknownItemUid_IsRefused() {
        using var fixture = new ShopFixture(bag: new[] { BagRow(RedPotionId, 9_600, 2) });
        fixture.OpenShop();

        var result = fixture.Sell(123_456, 1, "ghost");

        Assert.Equal(ShopTransactionOutcome.ItemNotOwned, result.Outcome);
        Assert.Equal(0, fixture.Player.Adena);
    }

    [Fact]
    public void Sell_WhenTheBalanceIsAtTheCap_RefusesAndKeepsTheItems() {
        using var fixture = new ShopFixture(adena: Adena.MaxBalance, bag: new[] { BagRow(RedPotionId, 9_700, 3) });
        fixture.OpenShop();

        var result = fixture.Sell(9_700, 1, "capped");

        Assert.Equal(ShopTransactionOutcome.InternalError, result.Outcome);
        Assert.Equal(Adena.MaxBalance, fixture.Player.Adena);
        Assert.Equal(3, Assert.Single(fixture.Player.InventoryManager.BagItems).Quantity);
    }

    [Fact]
    public void Sell_WithoutOpeningTheWindow_IsRefused() {
        using var fixture = new ShopFixture(bag: new[] { BagRow(RedPotionId, 9_800, 1) });

        var result = fixture.Sell(9_800, 1, "no-window-sell");

        Assert.Equal(ShopTransactionOutcome.InvalidRequest, result.Outcome);
        Assert.Equal(0, fixture.Player.Adena);
    }

    // 5) Persistence -----------------------------------------------------------------

    [Fact]
    public async Task Adena_IsSavedWithTheCharacterAndRestoredOnReload() {
        using var fixture = new ShopFixture(adena: 1_000);
        fixture.OpenShop();
        var price = ServerTestData.Instance.ShopRow(RedPotionId).BuyPrice;
        fixture.Buy(RedPotionId, 2, "persist-buy");
        var expected = 1_000 - price * 2;

        var snapshot = await fixture.World.RequestSave(fixture.Session).Task;

        Assert.NotNull(snapshot);
        Assert.Equal(expected, snapshot!.Adena);
        Assert.Equal(2, Assert.Single(snapshot.BagItems!, item => item.ItemId == RedPotionId).Quantity);

        using var reloaded = new ShopFixture(adena: expected, bag: new[] { BagRow(RedPotionId, 9_900, 2) }, persistedState: snapshot);
        Assert.Equal(expected, reloaded.Player.Adena);
        Assert.Equal(fixture.NpcId == 0 ? 0 : 0, reloaded.Player.OpenShopNpcId ?? 0);
    }

    [Fact]
    public void ALegacySaveWithoutAdena_LoadsAsZeroAndKeepsItsItems() {
        var state = StateAt(Adena: null, bag: new[] { BagRow(RedPotionId, 1_111, 4) });

        using var fixture = new ShopFixture(persistedState: state);

        Assert.Equal(0, fixture.Player.Adena);
        Assert.Equal(4, Assert.Single(fixture.Player.InventoryManager.BagItems).Quantity);
    }

    [Theory]
    [InlineData(-5_000, 0)]
    [InlineData(long.MaxValue, Adena.MaxBalance)]
    public void AStoredAdenaOutsideTheRange_IsClamped(long stored, long expected) {
        using var fixture = new ShopFixture(persistedState: StateAt(Adena: stored));

        Assert.Equal(expected, fixture.Player.Adena);
    }

    [Fact]
    public void AdenaSitsAtZero_NotAtAFreeBalance_WhenTheShopIsEmptyOfBuyers() {
        // A brand-new character has no adena: the shop must not invent a starting grant.
        using var fixture = new ShopFixture(persistedState: StateAt(Adena: null));

        Assert.Equal(0, fixture.Player.Adena);
    }

    // 6) Currency arithmetic ---------------------------------------------------------

    [Fact]
    public void AdenaArithmetic_SaturatesAtTheCapAndNeverGoesNegative() {
        Assert.True(Adena.TryAdd(Adena.MaxBalance - 10, 5, out var almost));
        Assert.Equal(Adena.MaxBalance - 5, almost);

        Assert.False(Adena.TryAdd(Adena.MaxBalance, 1, out var capped));
        Assert.Equal(Adena.MaxBalance, capped);

        Assert.True(Adena.TryAdd(Adena.MaxBalance - 10, long.MaxValue, out var saturated));
        Assert.Equal(Adena.MaxBalance, saturated);

        Assert.False(Adena.TryAdd(100, 0, out _));
        Assert.False(Adena.TryAdd(100, -50, out _));

        Assert.False(Adena.TrySpend(100, 101, out var poor));
        Assert.Equal(100, poor);

        Assert.True(Adena.TrySpend(100, 100, out var empty));
        Assert.Equal(0, empty);

        Assert.False(Adena.TrySpend(-10, 1, out var negativeBalance));
        Assert.Equal(0, negativeBalance);

        Assert.Equal(0, Adena.Clamp(-1));
        Assert.Equal(Adena.MaxBalance, Adena.Clamp(long.MaxValue));
    }

    // Helpers ------------------------------------------------------------------------

    private static PersistedInventoryItem BagRow(int itemId, long itemUid, int quantity) {
        return new PersistedInventoryItem(itemId, itemUid, BagX: null, BagY: null, quantity, BagZIndex: 0, EffectOverrides: null);
    }

    private static PlayerPersistenceState StateAt(
        long? Adena = null,
        int x = -1,
        int y = -1,
        PersistedInventoryItem[]? bag = null) {
        return new PlayerPersistenceState(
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
            Hp: null,
            Mp: null,
            DamageOverride: 0,
            Adena: Adena);
    }

    /// <summary>
    /// One world with the packaged shop, one Shop Keeper placed near the spawn cell, and one player who already opened
    /// the window when a test needs it.
    /// </summary>
    private sealed class ShopFixture : IDisposable {
        public ShopFixture(
            long adena = 0,
            PersistedInventoryItem[]? bag = null,
            bool placeNpcFarAway = false,
            PlayerPersistenceState? persistedState = null) {
            var data = ServerTestData.Instance;
            var npcCell = ResolveNpcCell(data, placeNpcFarAway);
            World = new TestWorld(
                data,
                shops: data.Shops,
                initialNpcs: new[] { new GameWorldNpcPlacementConfig(data.ShopNpcCatalogId, npcCell.X, npcCell.Y, 4) });
            Npc = Assert.Single(World.Arena.EnumerateNpcs());

            var state = persistedState ?? StateAt(Adena: adena, x: SpawnCell(data).X, y: SpawnCell(data).Y, bag: bag);
            Session = World.JoinPlayer("Tester", persistedState: state);
            Player = World.Player(Session);
        }

        public TestWorld World { get; }
        public TestSession Session { get; }
        public GameWorldPlayer Player { get; }
        public GameWorldNPC Npc { get; }
        public long NpcId => Npc.NpcId;

        public ShopOpened OpenShop() {
            Send(new ClientMessage { ShopOpenRequest = new ShopOpenRequest { NpcId = NpcId } });
            return Session.All<ShopOpened>().Last();
        }

        public ShopTransactionResult Buy(int itemId, int quantity, string requestId) {
            Send(new ClientMessage {
                ShopBuyRequest = new ShopBuyRequest {
                    NpcId = NpcId,
                    ItemId = itemId,
                    Quantity = quantity,
                    RequestId = requestId,
                },
            });
            return Session.All<ShopTransactionResult>().Last(result => result.RequestId == requestId);
        }

        public ShopTransactionResult Sell(long itemUid, int quantity, string requestId) {
            Send(new ClientMessage {
                ShopSellRequest = new ShopSellRequest {
                    NpcId = NpcId,
                    ItemUid = itemUid,
                    Quantity = quantity,
                    RequestId = requestId,
                },
            });
            return Session.All<ShopTransactionResult>().Last(result => result.RequestId == requestId);
        }

        public void Send(ClientMessage message) => World.Send(Session, message);

        public void Dispose() => World.Dispose();

        private static (int X, int Y) SpawnCell(ServerTestData data) {
            var tracker = data.CreateOccupancy("aresden");
            return Location.FindNearestFreeLocation(
                tracker.IsFreeAndNotTeleportCell,
                tracker.SizeX / 2,
                tracker.SizeY / 2,
                Math.Max(tracker.SizeX, tracker.SizeY))!.Value;
        }

        private static (int X, int Y) ResolveNpcCell(ServerTestData data, bool farAway) {
            var tracker = data.CreateOccupancy("aresden");
            var spawn = SpawnCell(data);
            if (farAway) {
                // A cell outside the interaction range but still on the map: the shop window must not open from there.
                for (var radius = Shop.InteractionRangeCells + 2; radius < 40; radius++) {
                    for (var dy = -radius; dy <= radius; dy++) {
                        for (var dx = -radius; dx <= radius; dx++) {
                            if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != radius) {
                                continue;
                            }

                            var x = spawn.X + dx;
                            var y = spawn.Y + dy;
                            if (tracker.IsFreeAndNotTeleportCell(x, y) && Location.GetDistance(spawn.X, spawn.Y, x, y) > Shop.InteractionRangeCells) {
                                return (x, y);
                            }
                        }
                    }
                }

                throw new InvalidOperationException("No far free cell for the shop NPC.");
            }

            var near = Location.FindNearestFreeLocation(
                tracker.IsFreeAndNotTeleportCell,
                spawn.X + 2,
                spawn.Y + 2,
                Shop.InteractionRangeCells);
            if (near is null) {
                throw new InvalidOperationException("No near free cell for the shop NPC.");
            }

            return near.Value;
        }
    }
}

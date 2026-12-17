using Mmorpg.Network;
using Server.Characters;
using Server.Tests.Infrastructure;
using Server.Utils;
using Server.World.Game;
using Xunit;

namespace Server.Tests.Drops;

/// <summary>
/// Phase 2-4 item safety investigation: ground items are in-memory state owned by one <see cref="GameWorld"/> and are
/// not part of a character save. These tests pin the resulting restart policy and verify that an item can never exist
/// in both the bag and the ground at the same time across a save/reload.
/// </summary>
public sealed class GroundItemRestartPolicyTests {
    private const int RedPotionId = 36;
    private const int BluePotionId = 165;

    private static void SeedBagStack(GameWorldPlayer player, int itemId, long uid, int quantity) {
        Assert.True(
            player.InventoryManager.TryAddGroundItemToBag(
                new GroundItemState(itemId, uid, quantity, null, player.PosX, player.PosY),
                new InventoryCapacity(1_000, 9_999),
                out _));
    }

    private static void Drop(TestWorld world, TestSession session, long uid) =>
        world.Send(session, new ClientMessage { PlayerItemDropRequested = new PlayerItemDropRequested { ItemUid = uid } });

    private static void PickUp(TestWorld world, TestSession session, GameWorldPlayer player, long uid) =>
        world.Send(session, new ClientMessage {
            PlayerItemPickupRequested = new PlayerItemPickupRequested { X = player.PosX, Y = player.PosY, ItemUid = uid },
        });

    private static async Task<(TempCharacterStore Store, CharacterService Service, long AccountId, string CharacterId, ManualTimeProvider Clock)> StoreAsync() {
        var store = await new TempCharacterStore().InitializeAsync();
        var account = await store.AddAccountAsync("Hero");
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 17, 6, 0, 0, TimeSpan.Zero));
        var service = new CharacterService(store.Characters, clock);
        var created = await service.CreateAsync(account.AccountId, "Aragorn");
        Assert.True(created.Succeeded);
        return (store, service, account.AccountId, created.Character!.CharacterId, clock);
    }

    [Fact]
    public async Task GroundItems_AreVolatile_OnlyWhatWasSavedIsRestored_AndNothingIsDuplicated() {
        var (store, service, accountId, characterId, clock) = await StoreAsync();
        using var storeGuard = store;
        const long savedUid = 8_300_001;
        const long volatileUid = 8_300_002;
        PlayerPersistenceState? saved = null;

        using (var world = new TestWorld()) {
            var session = world.JoinPlayer("rainer");
            var player = world.Player(session);

            // Item A is picked up and saved; item B is dropped on the ground and never picked up before the restart.
            SeedBagStack(player, RedPotionId, savedUid, 2);
            Drop(world, session, savedUid);
            PickUp(world, session, player, savedUid);
            Assert.Single(player.InventoryManager.BagItems, item => item.ItemUid == savedUid && item.Quantity == 2);

            SeedBagStack(player, BluePotionId, volatileUid, 1);
            Drop(world, session, volatileUid);
            Assert.True(world.Arena.TryGetGroundItemAtCell(player.PosX, player.PosY, out var ground));
            Assert.Equal(volatileUid, ground.ItemUid);

            saved = await world.RequestSave(session).Task;
            Assert.NotNull(saved);

            // The save carries the bag only: ground items have no field in the character state.
            Assert.Contains(savedUid.ToString(), System.Text.Json.JsonSerializer.Serialize(saved));
            Assert.DoesNotContain(volatileUid.ToString(), System.Text.Json.JsonSerializer.Serialize(saved));
        }

        var outcome = await new CharacterSaveCoordinator(service, clock).SaveAuthoritativeAsync(accountId, characterId, _ => Task.FromResult<PlayerPersistenceState?>(saved));
        Assert.True(outcome.Succeeded);

        // "Server restart": a brand new world over the saved state.
        using var restarted = new TestWorld();
        var rejoin = restarted.JoinPlayer("rainer", persistedState: saved);
        var reloadedPlayer = restarted.Player(rejoin);

        // Saved inventory survives exactly once.
        var stack = Assert.Single(reloadedPlayer.InventoryManager.BagItems, item => item.ItemUid == savedUid);
        Assert.Equal(2, stack.Quantity);
        Assert.Equal(1, reloadedPlayer.InventoryManager.BagItems.Count(item => item.ItemUid == savedUid));
        Assert.DoesNotContain(reloadedPlayer.InventoryManager.BagItems, item => item.ItemUid == volatileUid);

        // No ground item comes back with the character: the unsaved drop was in-memory and is gone.
        Assert.False(restarted.Arena.TryGetGroundItemAtCell(reloadedPlayer.PosX, reloadedPlayer.PosY, out _));

        // Replaying the pickup for the old ground uid finds no ground item and never adds a second copy.
        var beforeReplay = reloadedPlayer.InventoryManager.BagItems.Count;
        PickUp(restarted, rejoin, reloadedPlayer, volatileUid);
        PickUp(restarted, rejoin, reloadedPlayer, savedUid);
        Assert.Equal(beforeReplay, reloadedPlayer.InventoryManager.BagItems.Count);
        Assert.Equal(1, reloadedPlayer.InventoryManager.BagItems.Count(item => item.ItemUid == savedUid));
    }

    [Fact]
    public async Task UnsavedPickup_IsLostOnRestart_WhileTheLastSavedStateIsUnchanged() {
        var (store, service, accountId, characterId, clock) = await StoreAsync();
        using var storeGuard = store;
        const long uid = 8_300_010;

        PlayerPersistenceState? lastSaved;
        PlayerPersistenceState? afterPickup;
        using (var world = new TestWorld()) {
            var session = world.JoinPlayer("rainer");
            var player = world.Player(session);
            lastSaved = await world.RequestSave(session).Task;

            SeedBagStack(player, RedPotionId, uid, 1);
            Drop(world, session, uid);
            PickUp(world, session, player, uid);
            Assert.Single(player.InventoryManager.BagItems, item => item.ItemUid == uid);
            afterPickup = await world.RequestSave(session).Task;
            Assert.Contains(uid.ToString(), System.Text.Json.JsonSerializer.Serialize(afterPickup));
        }

        // Only the pre-pickup state reached the store (the equivalent of an OS-level SIGKILL before any save).
        var coordinator = new CharacterSaveCoordinator(service, clock);
        Assert.True((await coordinator.SaveAuthoritativeAsync(accountId, characterId, _ => Task.FromResult<PlayerPersistenceState?>(lastSaved))).Succeeded);

        var loaded = await service.LoadAsync(accountId, characterId);
        Assert.NotNull(loaded);
        Assert.DoesNotContain(loaded!.State.BagItems ?? Array.Empty<PersistedInventoryItem>(), item => item.ItemUid == uid);

        // And the freshly restarted world has no ground item either: the item between last save and the kill is gone.
        using var restarted = new TestWorld();
        var rejoin = restarted.JoinPlayer("rainer", persistedState: loaded.State);
        var reloadedPlayer = restarted.Player(rejoin);
        Assert.DoesNotContain(reloadedPlayer.InventoryManager.BagItems, item => item.ItemUid == uid);
        Assert.False(restarted.Arena.TryGetGroundItemAtCell(reloadedPlayer.PosX, reloadedPlayer.PosY, out _));
    }

    [Fact]
    public async Task DroppedItem_IsRemovedFromTheBag_WhenThatStateIsSaved_AndTheGroundCopyIsNotPersisted() {
        var (store, service, accountId, characterId, clock) = await StoreAsync();
        using var storeGuard = store;
        const long uid = 8_300_020;

        PlayerPersistenceState? afterDrop;
        using (var world = new TestWorld()) {
            var session = world.JoinPlayer("rainer");
            var player = world.Player(session);
            SeedBagStack(player, RedPotionId, uid, 3);
            Drop(world, session, uid);
            Assert.DoesNotContain(player.InventoryManager.BagItems, item => item.ItemUid == uid);
            Assert.True(world.Arena.TryGetGroundItemAtCell(player.PosX, player.PosY, out _));
            afterDrop = await world.RequestSave(session).Task;
            Assert.DoesNotContain(uid.ToString(), System.Text.Json.JsonSerializer.Serialize(afterDrop));
        }

        var coordinator = new CharacterSaveCoordinator(service, clock);
        Assert.True((await coordinator.SaveAuthoritativeAsync(accountId, characterId, _ => Task.FromResult<PlayerPersistenceState?>(afterDrop))).Succeeded);
        var loaded = await service.LoadAsync(accountId, characterId);
        Assert.DoesNotContain(loaded!.State.BagItems ?? Array.Empty<PersistedInventoryItem>(), item => item.ItemUid == uid);

        using var restarted = new TestWorld();
        var rejoin = restarted.JoinPlayer("rainer", persistedState: loaded.State);
        Assert.DoesNotContain(restarted.Player(rejoin).InventoryManager.BagItems, item => item.ItemUid == uid);
        Assert.False(restarted.Arena.TryGetGroundItemAtCell(restarted.Player(rejoin).PosX, restarted.Player(rejoin).PosY, out _));
    }
}

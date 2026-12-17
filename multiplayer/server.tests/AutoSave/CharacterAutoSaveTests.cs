using System.Collections.Concurrent;
using Mmorpg.Network;
using Server;
using Server.Characters;
using Server.Persistence;
using Server.Tests.Infrastructure;
using Server.Utils;
using Server.World.Game;
using Xunit;

namespace Server.Tests.AutoSave;

/// <summary>
/// Phase 2-4 automatic save system against the real SQLite character store: periodic and event-triggered saves through
/// the shared per-character gate, serialization against manual client saves, stale-snapshot protection, failure retry
/// backoff, and the six required verification scenarios (experience then disconnect, loot then forced stop,
/// potion then disconnect, auto-save during logout, auto-save across a restart, continuous save requests).
/// </summary>
public sealed class CharacterAutoSaveTests {
    private const int RedPotionId = 36;
    private const long PotionUid = 9_100_001;

    private static readonly DateTimeOffset T0 = new(2026, 12, 17, 6, 0, 0, TimeSpan.Zero);

    private static PlayerPersistenceState State(
        int x = 141,
        int y = 227,
        int? hp = null,
        int? mp = null,
        int? exp = null,
        int? level = null,
        PersistedInventoryItem[]? bag = null,
        string name = "Aragorn") =>
        new(
            GameWorldId: "aresden",
            X: x,
            Y: y,
            MovementSpeedMs: 180,
            CastSpeedMs: 900,
            AttackSpeedMs: 450,
            AttackRange: 2,
            Damage: 120,
            StunDuration: 700,
            AttackType: 1,
            AttackMode: true,
            RunMode: false,
            AllowDashAttack: false,
            BagItems: bag,
            CharacterName: name,
            Level: level,
            Exp: exp,
            Hp: hp,
            Mp: mp);

    private static SaveCharacterRequest Request(string id, long sequence = 1, long expectedVersion = 0) =>
        new() { RequestId = id, ClientSequence = sequence, ExpectedVersion = expectedVersion };

    private static AutoSavePolicy ShortPolicy(
        int intervalSeconds = 30,
        int debounceMs = 1000,
        int maxDelayMs = 3000,
        int retryBaseMs = 100,
        int retryMaxMs = 400,
        int maxRetries = 3) =>
        AutoSavePolicy.FromConfig(new AutoSaveConfig(
            true,
            intervalSeconds,
            debounceMs,
            maxDelayMs,
            TickIntervalMs: 50,
            maxRetries,
            retryBaseMs,
            retryMaxMs));

    private sealed class Fixture : IDisposable {
        private Fixture(TempCharacterStore store, CharacterService service, ManualTimeProvider clock, long accountId, string characterId) {
            Store = store;
            Service = service;
            Clock = clock;
            AccountId = accountId;
            CharacterId = characterId;
        }

        public TempCharacterStore Store { get; }
        public CharacterService Service { get; }
        public ManualTimeProvider Clock { get; }
        public long AccountId { get; }
        public string CharacterId { get; }

        public static async Task<Fixture> CreateAsync(string username = "Hero", string characterName = "Aragorn") {
            var store = await new TempCharacterStore().InitializeAsync();
            var account = await store.AddAccountAsync(username);
            var clock = new ManualTimeProvider(T0);
            var service = new CharacterService(store.Characters, clock);
            var created = await service.CreateAsync(account.AccountId, characterName);
            Assert.True(created.Succeeded, created.Message);
            return new Fixture(store, service, clock, account.AccountId, created.Character!.CharacterId);
        }

        public async Task<Character?> StoredAsync() => await Store.Characters.FindOwnedAsync(AccountId, CharacterId);

        public void Dispose() => Store.Dispose();
    }

    private static AutoSaveCandidate Candidate(Func<CancellationToken, Task<PlayerPersistenceState?>> capture, long accountId, string characterId) =>
        new(accountId, characterId, capture, "test session");

    // 1) Periodic interval ---------------------------------------------------------

    [Fact]
    public async Task PeriodicAutoSave_WritesOncePerInterval_AndBumpsTheSaveVersion() {
        using var f = await Fixture.CreateAsync();
        var coordinator = new CharacterSaveCoordinator(f.Service, f.Clock);
        var autoSave = new CharacterAutoSaveService(coordinator, ShortPolicy(intervalSeconds: 30), f.Clock);
        var x = 150;
        var candidate = Candidate(_ => Task.FromResult<PlayerPersistenceState?>(State(x: x)), f.AccountId, f.CharacterId);

        // Right after join nothing is due (the periodic baseline starts on first observation).
        Assert.Equal(0, (await autoSave.ProcessDueAsync(new[] { candidate })).Attempted);
        Assert.Equal(0, (await f.StoredAsync())!.SaveVersion);

        f.Clock.Advance(TimeSpan.FromSeconds(30));
        x = 160;
        var pass = await autoSave.ProcessDueAsync(new[] { candidate });
        Assert.Equal(1, pass.Attempted);
        Assert.Equal(1, pass.Succeeded);
        Assert.Equal(0, pass.Failed);

        var stored = await f.StoredAsync();
        Assert.Equal(1, stored!.SaveVersion);
        Assert.Contains("\"X\": 160", stored.StateJson);

        // Immediately afterwards nothing is due: the interval restarts from the save time.
        Assert.Equal(0, (await autoSave.ProcessDueAsync(new[] { candidate })).Attempted);

        f.Clock.Advance(TimeSpan.FromSeconds(30));
        x = 170;
        var second = await autoSave.ProcessDueAsync(new[] { candidate });
        Assert.Equal(1, second.Succeeded);
        Assert.Equal(2, (await f.StoredAsync())!.SaveVersion);
    }

    // 2) Event triggers -------------------------------------------------------------

    [Fact]
    public async Task EventDirty_CoalescesBurst_AndSavesAfterTheDebounce() {
        using var f = await Fixture.CreateAsync();
        var coordinator = new CharacterSaveCoordinator(f.Service, f.Clock);
        var autoSave = new CharacterAutoSaveService(coordinator, ShortPolicy(intervalSeconds: 60, debounceMs: 1000, maxDelayMs: 3000), f.Clock);
        var x = 200;
        var candidate = Candidate(_ => Task.FromResult<PlayerPersistenceState?>(State(x: x)), f.AccountId, f.CharacterId);

        // Establish the periodic baseline at T0 and drain anything.
        Assert.Equal(0, (await autoSave.ProcessDueAsync(new[] { candidate })).Attempted);

        // A burst of three events within 600 ms (e.g. kill exp + loot + potion).
        f.Clock.Advance(TimeSpan.FromMilliseconds(700));
        autoSave.MarkDirty(f.CharacterId);
        f.Clock.Advance(TimeSpan.FromMilliseconds(200));
        autoSave.MarkDirty(f.CharacterId);
        f.Clock.Advance(TimeSpan.FromMilliseconds(200));
        autoSave.MarkDirty(f.CharacterId);

        // Still inside the debounce window: no save yet, store untouched.
        Assert.Equal(0, (await autoSave.ProcessDueAsync(new[] { candidate })).Attempted);
        Assert.Equal(0, (await f.StoredAsync())!.SaveVersion);

        // 1 s after the last event: one save covers the whole burst.
        f.Clock.Advance(TimeSpan.FromMilliseconds(1000));
        var pass = await autoSave.ProcessDueAsync(new[] { candidate });
        Assert.Equal(1, pass.Attempted);
        Assert.Equal(1, pass.Succeeded);
        Assert.Equal(1, (await f.StoredAsync())!.SaveVersion);
        Assert.False(autoSave.Tracker.IsDirty(f.CharacterId));

        // No duplicate follow-up save.
        Assert.Equal(0, (await autoSave.ProcessDueAsync(new[] { candidate })).Attempted);
        Assert.Equal(1, (await f.StoredAsync())!.SaveVersion);
    }

    [Fact]
    public async Task EventAutoSave_SavesTheLatestCapturedState_NotTheFirstDirtySnapshot() {
        using var f = await Fixture.CreateAsync();
        var coordinator = new CharacterSaveCoordinator(f.Service, f.Clock);
        var autoSave = new CharacterAutoSaveService(coordinator, ShortPolicy(debounceMs: 1000, maxDelayMs: 3000), f.Clock);
        var state = State(x: 300, exp: 10);
        var candidate = Candidate(_ => Task.FromResult<PlayerPersistenceState?>(state), f.AccountId, f.CharacterId);
        await autoSave.ProcessDueAsync(new[] { candidate });

        autoSave.MarkDirty(f.CharacterId);
        f.Clock.Advance(TimeSpan.FromSeconds(1.1));
        state = State(x: 301, exp: 25, hp: 480, bag: new[] { new PersistedInventoryItem(RedPotionId, PotionUid, null, null, 2, 0, null) });
        autoSave.MarkDirty(f.CharacterId);
        f.Clock.Advance(TimeSpan.FromSeconds(1.1));

        var pass = await autoSave.ProcessDueAsync(new[] { candidate });
        Assert.Equal(1, pass.Succeeded);
        var stored = await f.StoredAsync();
        Assert.Equal(1, stored!.SaveVersion);
        Assert.Contains("\"Exp\": 25", stored.StateJson);
        Assert.Contains("\"X\": 301", stored.StateJson);
        Assert.Contains(PotionUid.ToString(), stored.StateJson);
    }

    // 3) Failure, retry, backoff -----------------------------------------------------

    [Fact]
    public async Task FailedAutoSave_IsNotMarkedSaved_AndRetriesWithBackoffUntilItSucceeds() {
        using var f = await Fixture.CreateAsync();
        var coordinator = new CharacterSaveCoordinator(f.Service, f.Clock);
        var autoSave = new CharacterAutoSaveService(coordinator, ShortPolicy(intervalSeconds: 60, debounceMs: 1000, maxDelayMs: 3000, retryBaseMs: 100, retryMaxMs: 400, maxRetries: 3), f.Clock);
        var attempts = 0;
        var candidate = Candidate(_ => {
            attempts++;
            // Two failures (state unavailable) then a real snapshot; the store itself is fine.
            return Task.FromResult<PlayerPersistenceState?>(attempts <= 2 ? null : State(x: 333));
        }, f.AccountId, f.CharacterId);
        await autoSave.ProcessDueAsync(new[] { candidate });

        autoSave.MarkDirty(f.CharacterId);
        f.Clock.Advance(TimeSpan.FromSeconds(1.1));

        // First attempt fails: not saved, version unchanged, dirty stays, retry scheduled at +100 ms.
        var first = await autoSave.ProcessDueAsync(new[] { candidate });
        Assert.Equal(1, first.Attempted);
        Assert.Equal(1, first.Failed);
        Assert.Equal(0, (await f.StoredAsync())!.SaveVersion);
        Assert.True(autoSave.Tracker.IsDirty(f.CharacterId));
        Assert.Equal(1, autoSave.Tracker.ConsecutiveFailures(f.CharacterId));
        Assert.Equal(f.Clock.GetUtcNow().AddMilliseconds(100), autoSave.Tracker.NextRetryAt(f.CharacterId));
        Assert.Contains("Failed", autoSave.Tracker.LastError(f.CharacterId));

        // Before the backoff elapses nothing is attempted.
        f.Clock.Advance(TimeSpan.FromMilliseconds(50));
        Assert.Equal(0, (await autoSave.ProcessDueAsync(new[] { candidate })).Attempted);

        // Retry after 100 ms fails again: 2nd failure, backoff doubles to 200 ms.
        f.Clock.Advance(TimeSpan.FromMilliseconds(50));
        var second = await autoSave.ProcessDueAsync(new[] { candidate });
        Assert.Equal(1, second.Failed);
        Assert.Equal(2, autoSave.Tracker.ConsecutiveFailures(f.CharacterId));
        Assert.Equal(0, (await f.StoredAsync())!.SaveVersion);

        // Third attempt (200 ms later) succeeds: version 1, dirty cleared, failures reset.
        f.Clock.Advance(TimeSpan.FromMilliseconds(200));
        var third = await autoSave.ProcessDueAsync(new[] { candidate });
        Assert.Equal(1, third.Succeeded);
        var stored = await f.StoredAsync();
        Assert.Equal(1, stored!.SaveVersion);
        Assert.Contains("\"X\": 333", stored.StateJson);
        Assert.False(autoSave.Tracker.IsDirty(f.CharacterId));
        Assert.Equal(0, autoSave.Tracker.ConsecutiveFailures(f.CharacterId));
        Assert.Null(autoSave.Tracker.NextRetryAt(f.CharacterId));
    }

    [Fact]
    public async Task ThrowingStore_LeavesTheCharacterDirty_AndNeverReportsSuccess() {
        using var f = await Fixture.CreateAsync();
        // A coordinator over a character service whose repository throws makes the save fail like a locked database.
        var throwingService = new CharacterService(new ThrowingCharacterRepository(), f.Clock);
        var coordinator = new CharacterSaveCoordinator(throwingService, f.Clock);
        var autoSave = new CharacterAutoSaveService(coordinator, ShortPolicy(debounceMs: 1000, retryBaseMs: 100, maxRetries: 3), f.Clock);
        await autoSave.ProcessDueAsync(new[] { Candidate(_ => Task.FromResult<PlayerPersistenceState?>(State()), f.AccountId, f.CharacterId) });

        autoSave.MarkDirty(f.CharacterId);
        f.Clock.Advance(TimeSpan.FromSeconds(1.1));
        var pass = await autoSave.ProcessDueAsync(new[] { Candidate(_ => Task.FromResult<PlayerPersistenceState?>(State()), f.AccountId, f.CharacterId) });

        Assert.Equal(1, pass.Failed);
        Assert.Equal(0, pass.Succeeded);
        Assert.True(autoSave.Tracker.IsDirty(f.CharacterId));
        Assert.Equal(1, autoSave.Tracker.ConsecutiveFailures(f.CharacterId));
        Assert.Equal(0, (await f.StoredAsync())!.SaveVersion);
    }

    // 4) Serialization and stale-snapshot protection ---------------------------------

    [Fact]
    public async Task ConcurrentManualAndAutoSaves_AreSerialized_WithMonotonicVersionsAndTheLatestStateWins() {
        using var f = await Fixture.CreateAsync();
        var coordinator = new CharacterSaveCoordinator(f.Service, f.Clock);
        var autoSave = new CharacterAutoSaveService(coordinator, ShortPolicy(intervalSeconds: 60, debounceMs: 1000, maxDelayMs: 3000), f.Clock);
        await autoSave.ProcessDueAsync(new[] { Candidate(_ => Task.FromResult<PlayerPersistenceState?>(State(x: 0)), f.AccountId, f.CharacterId) });

        // Manual client save starts first and holds the per-character gate while its capture is slow.
        var manualCaptureGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var manualTask = coordinator.HandleAsync(
            f.AccountId,
            f.CharacterId,
            Request("req-1", sequence: 1, expectedVersion: 0),
            async _ => {
                await manualCaptureGate.Task;
                return State(x: 10, exp: 5);
            });

        // While the manual save is in flight, a game event marks the character dirty and its debounce elapses, so the
        // auto-save becomes due and queues behind the same gate.
        autoSave.MarkDirty(f.CharacterId);
        f.Clock.Advance(TimeSpan.FromSeconds(1.1));
        var autoTask = autoSave.ProcessDueAsync(new[] {
            Candidate(_ => Task.FromResult<PlayerPersistenceState?>(State(x: 20, exp: 9)), f.AccountId, f.CharacterId),
        });

        // Give the auto-save a moment to block on the gate, then let the manual save finish.
        await Task.Delay(50);
        Assert.False(autoTask.IsCompleted);
        manualCaptureGate.SetResult();

        var manualAck = await manualTask;
        var autoPass = await autoTask;

        Assert.True(manualAck.Success);
        Assert.Equal(1, manualAck.SaveVersion);
        Assert.Equal(1, autoPass.Succeeded);

        var stored = await f.StoredAsync();
        Assert.Equal(2, stored!.SaveVersion);
        Assert.Contains("\"X\": 20", stored.StateJson);
        Assert.Contains("\"Exp\": 9", stored.StateJson);

        // A stale client save based on version 1 cannot overwrite version 2.
        var stale = await coordinator.HandleAsync(
            f.AccountId,
            f.CharacterId,
            Request("req-stale", sequence: 2, expectedVersion: 1),
            _ => Task.FromResult<PlayerPersistenceState?>(State(x: 99)));
        Assert.False(stale.Success);
        Assert.Equal(SaveCharacterResult.StaleVersion, stale.Result);
        Assert.Equal(2, stale.SaveVersion);
        Assert.Contains("\"X\": 20", (await f.StoredAsync())!.StateJson);
    }

    [Fact]
    public async Task ServerSave_StaleVersionConflict_RecapturesAgainstTheNewVersion_InsteadOfOverwriting() {
        using var f = await Fixture.CreateAsync();
        var coordinator = new CharacterSaveCoordinator(f.Service, f.Clock);
        var captures = 0;

        var outcome = await coordinator.SaveAuthoritativeAsync(
            f.AccountId,
            f.CharacterId,
            async _ => {
                captures++;
                if (captures == 1) {
                    // Another writer saves while this attempt is between its version read and its write.
                    var external = await f.Service.SaveAsync(f.AccountId, f.CharacterId, State(x: 777, exp: 50));
                    Assert.True(external.Succeeded);
                    return State(x: 1, exp: 1);
                }

                return State(x: 2, exp: 2);
            });

        Assert.True(outcome.Succeeded);
        Assert.Equal(2, outcome.Attempts);
        Assert.Equal(2, captures);
        Assert.Equal(2, outcome.SaveVersion);

        var stored = await f.StoredAsync();
        Assert.Equal(2, stored!.SaveVersion);
        Assert.Contains("\"X\": 2", stored.StateJson);
        Assert.DoesNotContain("\"X\": 1,", stored.StateJson);
    }

    [Fact]
    public async Task ManualSave_AndAutoSave_UseOneSharedGate_NoLostUpdateUnderLoad() {
        using var f = await Fixture.CreateAsync();
        var coordinator = new CharacterSaveCoordinator(f.Service, f.Clock);
        var autoSave = new CharacterAutoSaveService(coordinator, ShortPolicy(intervalSeconds: 60, debounceMs: 1000, maxDelayMs: 3000), f.Clock);
        await autoSave.ProcessDueAsync(new[] { Candidate(_ => Task.FromResult<PlayerPersistenceState?>(State(x: 0)), f.AccountId, f.CharacterId) });

        var sequence = 0L;
        for (var round = 1; round <= 5; round++) {
            sequence++;
            var stateX = 100 + round;
            var manualTask = coordinator.HandleAsync(
                f.AccountId,
                f.CharacterId,
                Request($"req-{round}", sequence, expectedVersion: 0),
                _ => Task.FromResult<PlayerPersistenceState?>(State(x: stateX)));

            autoSave.MarkDirty(f.CharacterId);
            f.Clock.Advance(TimeSpan.FromSeconds(1.1));
            var autoTask = autoSave.ProcessDueAsync(new[] {
                Candidate(_ => Task.FromResult<PlayerPersistenceState?>(State(x: stateX)), f.AccountId, f.CharacterId),
            });

            var ack = await manualTask;
            var pass = await autoTask;
            Assert.True(ack.Success, $"round {round}: {ack.Result} {ack.Message}");
            Assert.Equal(1, pass.Succeeded);
            Assert.Equal(2 * round, (await f.StoredAsync())!.SaveVersion);
        }

        var stored = await f.StoredAsync();
        Assert.Equal(10, stored!.SaveVersion);
        Assert.Contains($"\"X\": {100 + 5}", stored.StateJson);
    }

    // 5) The six required scenarios (unit level) ------------------------------------

    /// <summary>Scenario 1: experience is gained from a kill and the player disconnects immediately after.</summary>
    [Fact]
    public async Task Scenario1_KillExperienceGained_ThenDisconnectFlush_PersistsTheExperience() {
        var (cx, cy) = (0, 0);
        using (var probe = new TestWorld()) {
            (cx, cy) = probe.CenterSpawnCell;
        }

        using var world = new TestWorld(
            dwellAreas: new[] {
                new GameWorldDwellAreaConfig(
                    MonsterId: 1,
                    Count: 1,
                    Area: new GameWorldDwellAreaBoundsConfig(cx - 2, cy - 2, cx + 2, cy + 2)),
            },
            dropRandom: new ScriptedDropRandom(0.0, 1));
        var session = world.JoinPlayer("hero");
        var player = world.Player(session);
        Assert.Equal(0, player.Experience);

        var slime = Assert.Single(world.Arena.EnumerateMonsters(), monster => monster.CatalogMonsterId == 1 && !monster.Dead);
        world.AdvanceUntil(() => player.IsMonsterInRange(slime.MonsterId));
        for (var attempt = 0; attempt < 20 && !slime.Dead; attempt++) {
            world.Send(session, AttackPacket(slime.MonsterId));
            world.Advance(220);
        }

        Assert.True(slime.Dead, "the level-1 attack must kill the slime");
        Assert.True(player.Experience > 0, "the kill must award experience before the disconnect");
        Assert.True(player.SaveRevision > 0, "the experience gain must mark the durable state dirty");

        using var f = await Fixture.CreateAsync("Hero", session.CharacterName);
        var coordinator = new CharacterSaveCoordinator(f.Service, f.Clock);
        var autoSave = new CharacterAutoSaveService(coordinator, ShortPolicy(), f.Clock);

        // Disconnect flush runs through the shared gate with the world snapshot (no auto-save timer involved).
        var outcome = await coordinator.SaveAuthoritativeAsync(f.AccountId, f.CharacterId, _ => world.RequestSave(session).Task);
        Assert.True(outcome.Succeeded);
        autoSave.NoteExternalSave(f.CharacterId, autoSave.CurrentGeneration(f.CharacterId));

        var stored = await f.StoredAsync();
        var reloaded = await f.Service.LoadAsync(f.AccountId, f.CharacterId);
        Assert.NotNull(reloaded);
        Assert.Equal(player.Experience, reloaded!.State.Exp);
        Assert.Equal(player.Level, reloaded.State.Level);
        Assert.Equal(1, stored!.SaveVersion);
    }

    /// <summary>
    /// Scenario 2: an item is picked up and the server is stopped. A graceful stop (SIGTERM) flushes the snapshot; an
    /// OS kill (SIGKILL) cannot run anything, so the item survives only if a save already landed (the E2E measures both).
    /// </summary>
    [Fact]
    public async Task Scenario2_ItemPickup_ThenForcedStop_FlushPersistsInventory_AndUnflushedStateIsLost() {
        using var world = new TestWorld();
        var session = world.JoinPlayer("rainer");
        var player = world.Player(session);

        // Seed a stack, drop it on the player's cell and pick it up through the authoritative pickup packet.
        const long itemUid = 8_200_001;
        Assert.True(player.InventoryManager.TryAddGroundItemToBag(
            new GroundItemState(RedPotionId, itemUid, 2, null, player.PosX, player.PosY),
            new InventoryCapacity(1_000, 9_999),
            out _));
        world.Send(session, new ClientMessage { PlayerItemDropRequested = new PlayerItemDropRequested { ItemUid = itemUid } });
        Assert.True(world.Arena.TryGetGroundItemAtCell(player.PosX, player.PosY, out _));
        world.Send(session, new ClientMessage {
            PlayerItemPickupRequested = new PlayerItemPickupRequested { X = player.PosX, Y = player.PosY, ItemUid = itemUid },
        });
        Assert.Single(player.InventoryManager.BagItems, item => item.ItemUid == itemUid && item.Quantity == 2);
        Assert.False(world.Arena.TryGetGroundItemAtCell(player.PosX, player.PosY, out _));

        using var f = await Fixture.CreateAsync("Hero", session.CharacterName);
        var coordinator = new CharacterSaveCoordinator(f.Service, f.Clock);

        // SIGKILL equivalent: nothing runs, so the store still holds the pre-pickup row (no item, no ground duplication).
        var beforeFlush = await f.StoredAsync();
        Assert.Equal(0, beforeFlush!.SaveVersion);
        Assert.DoesNotContain(itemUid.ToString(), beforeFlush.StateJson);

        // SIGTERM equivalent: graceful shutdown flush persists the picked-up stack exactly once.
        var flush = await coordinator.SaveAuthoritativeAsync(f.AccountId, f.CharacterId, _ => world.RequestSave(session).Task);
        Assert.True(flush.Succeeded);
        var afterFlush = await f.StoredAsync();
        Assert.Equal(1, afterFlush!.SaveVersion);
        Assert.Contains(itemUid.ToString(), afterFlush.StateJson);
        Assert.Contains("\"Quantity\": 2", afterFlush.StateJson);
    }

    /// <summary>Scenario 3: a potion is used and the connection closes right away.</summary>
    [Fact]
    public async Task Scenario3_PotionUsed_ThenDisconnectFlush_PersistsHpAndRemainingStack() {
        using var world = new TestWorld();
        var state = State(hp: 500, bag: new[] { new PersistedInventoryItem(RedPotionId, PotionUid, null, null, 2, 0, null) });
        var session = world.JoinPlayer("hero", persistedState: state);
        var player = world.Player(session);
        Assert.Equal(500, player.Hp);

        var before = player.SaveRevision;
        world.Send(session, new ClientMessage { ConsumeItemRequest = new ConsumeItemRequest { ItemUid = PotionUid } });

        Assert.Equal(650, player.Hp); // 500 + 150 (Red Potion)
        Assert.Equal(1, Assert.Single(player.InventoryManager.BagItems, item => item.ItemUid == PotionUid).Quantity);
        Assert.True(player.SaveRevision > before, "using a potion must mark HP and inventory dirty");

        using var f = await Fixture.CreateAsync("Hero", "Aragorn");
        var coordinator = new CharacterSaveCoordinator(f.Service, f.Clock);
        var autoSave = new CharacterAutoSaveService(coordinator, ShortPolicy(), f.Clock);
        var generation = autoSave.CurrentGeneration(f.CharacterId);

        var outcome = await coordinator.SaveAuthoritativeAsync(f.AccountId, f.CharacterId, _ => world.RequestSave(session).Task);
        Assert.True(outcome.Succeeded);
        autoSave.NoteExternalSave(f.CharacterId, generation);

        var reloaded = await f.Service.LoadAsync(f.AccountId, f.CharacterId);
        Assert.NotNull(reloaded);
        Assert.Equal(650, reloaded!.State.Hp);
        Assert.Equal(1, Assert.Single(reloaded.State.BagItems!, item => item.ItemUid == PotionUid).Quantity);
    }

    /// <summary>Scenario 4: logout (manual save + disconnect flush) arrives while an auto-save is in progress.</summary>
    [Fact]
    public async Task Scenario4_LogoutDuringAutoSave_BothSerialize_NoLossAndNoDuplicate() {
        using var f = await Fixture.CreateAsync();
        var coordinator = new CharacterSaveCoordinator(f.Service, f.Clock);
        var autoSave = new CharacterAutoSaveService(coordinator, ShortPolicy(intervalSeconds: 60, debounceMs: 1000, maxDelayMs: 3000), f.Clock);
        await autoSave.ProcessDueAsync(new[] { Candidate(_ => Task.FromResult<PlayerPersistenceState?>(State(x: 0)), f.AccountId, f.CharacterId) });

        // The auto-save starts and blocks inside its capture (slow world snapshot).
        var autoCaptureGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        autoSave.MarkDirty(f.CharacterId);
        f.Clock.Advance(TimeSpan.FromSeconds(1.1));
        var autoTask = autoSave.ProcessDueAsync(new[] {
            Candidate(async _ => {
                await autoCaptureGate.Task;
                return State(x: 400, bag: new[] { new PersistedInventoryItem(RedPotionId, PotionUid, null, null, 3, 0, null) });
            }, f.AccountId, f.CharacterId),
        });

        // Logout: the client sends SaveCharacterRequest (save before logout) and then the socket closes with a disconnect flush.
        await Task.Delay(50);
        var logoutSaveTask = coordinator.HandleAsync(
            f.AccountId,
            f.CharacterId,
            Request("req-logout", sequence: 1, expectedVersion: 0),
            _ => Task.FromResult<PlayerPersistenceState?>(State(x: 400, bag: new[] { new PersistedInventoryItem(RedPotionId, PotionUid, null, null, 3, 0, null) })));
        var disconnectFlushTask = coordinator.SaveAuthoritativeAsync(
            f.AccountId,
            f.CharacterId,
            _ => Task.FromResult<PlayerPersistenceState?>(State(x: 400, bag: new[] { new PersistedInventoryItem(RedPotionId, PotionUid, null, null, 3, 0, null) })));

        autoCaptureGate.SetResult();
        var autoPass = await autoTask;
        var logoutAck = await logoutSaveTask;
        var flush = await disconnectFlushTask;

        Assert.Equal(1, autoPass.Succeeded);
        Assert.True(logoutAck.Success);
        Assert.True(flush.Succeeded);

        // Three serialized writes, versions 1,2,3 — never a skipped/duplicated version.
        Assert.Equal(3, flush.SaveVersion);
        var stored = await f.StoredAsync();
        Assert.Equal(3, stored!.SaveVersion);
        // The stack is still quantity 3 (not duplicated 6) and appears once in the stored bag.
        Assert.Contains("\"Quantity\": 3", stored.StateJson);
        Assert.DoesNotContain("\"Quantity\": 6", stored.StateJson);
        Assert.Equal(1, CountOccurrences(stored.StateJson, PotionUid.ToString()));
    }

    /// <summary>Scenario 5: the server restarts while an auto-save is due/running; the saved state survives and versions continue.</summary>
    [Fact]
    public async Task Scenario5_AutoSaveAcrossServerRestart_PersistsAndContinuesVersionHistory() {
        using var f = await Fixture.CreateAsync();
        var coordinator = new CharacterSaveCoordinator(f.Service, f.Clock);
        var autoSave = new CharacterAutoSaveService(coordinator, ShortPolicy(intervalSeconds: 30), f.Clock);
        await autoSave.ProcessDueAsync(new[] { Candidate(_ => Task.FromResult<PlayerPersistenceState?>(State(x: 0)), f.AccountId, f.CharacterId) });

        // A save due at the interval boundary lands right before the process goes away.
        f.Clock.Advance(TimeSpan.FromSeconds(30));
        var first = await autoSave.ProcessDueAsync(new[] {
            Candidate(_ => Task.FromResult<PlayerPersistenceState?>(State(x: 500, exp: 42, hp: 777)), f.AccountId, f.CharacterId),
        });
        Assert.Equal(1, first.Succeeded);

        // "Restart": new service/repository instances over the same database file, fresh clock and fresh tracker.
        var restartedClock = new ManualTimeProvider(T0.AddMinutes(5));
        var restartedRepository = f.Store.ReopenCharacters();
        var restartedService = new CharacterService(restartedRepository, restartedClock);
        var loaded = await restartedService.LoadAsync(f.AccountId, f.CharacterId);
        Assert.NotNull(loaded);
        Assert.Equal(500, loaded!.State.X);
        Assert.Equal(42, loaded.State.Exp);
        Assert.Equal(777, loaded.State.Hp);
        Assert.Equal(1, loaded.Character.SaveVersion);

        // The new process's coordinator reads version 1 from SQLite and writes version 2 (no reset to 0).
        var restartedCoordinator = new CharacterSaveCoordinator(restartedService, restartedClock);
        var restartedAutoSave = new CharacterAutoSaveService(restartedCoordinator, ShortPolicy(intervalSeconds: 30), restartedClock);
        await restartedAutoSave.ProcessDueAsync(new[] { Candidate(_ => Task.FromResult<PlayerPersistenceState?>(State(x: 500)), f.AccountId, f.CharacterId) });
        restartedClock.Advance(TimeSpan.FromSeconds(30));
        var second = await restartedAutoSave.ProcessDueAsync(new[] {
            Candidate(_ => Task.FromResult<PlayerPersistenceState?>(State(x: 501, exp: 43, hp: 777)), f.AccountId, f.CharacterId),
        });
        Assert.Equal(1, second.Succeeded);
        Assert.Equal(2, (await f.StoredAsync())!.SaveVersion);
        Assert.Contains("\"X\": 501", (await f.StoredAsync())!.StateJson);
    }

    /// <summary>Scenario 6: continuous save requests (client saves + auto-saves + duplicate request ids) never reorder, duplicate or lose data.</summary>
    [Fact]
    public async Task Scenario6_ContinuousSaveRequests_NoOutOfOrderDuplicateOrLostUpdate() {
        using var f = await Fixture.CreateAsync();
        var coordinator = new CharacterSaveCoordinator(f.Service, f.Clock);
        var autoSave = new CharacterAutoSaveService(coordinator, ShortPolicy(intervalSeconds: 60, debounceMs: 1000, maxDelayMs: 3000), f.Clock);
        await autoSave.ProcessDueAsync(new[] { Candidate(_ => Task.FromResult<PlayerPersistenceState?>(State(x: 0)), f.AccountId, f.CharacterId) });

        // A client retry storm: the same request id twice plus a newer sequence, interleaved with auto-saves.
        var first = await coordinator.HandleAsync(
            f.AccountId, f.CharacterId, Request("req-dup", sequence: 1, expectedVersion: 0),
            _ => Task.FromResult<PlayerPersistenceState?>(State(x: 10, exp: 1)));
        var duplicate = await coordinator.HandleAsync(
            f.AccountId, f.CharacterId, Request("req-dup", sequence: 1, expectedVersion: 0),
            _ => Task.FromResult<PlayerPersistenceState?>(State(x: 999, exp: 999)));
        Assert.True(first.Success);
        Assert.Equal(first.SaveVersion, duplicate.SaveVersion);
        Assert.Equal(1, duplicate.SaveVersion);
        Assert.Contains("\"X\": 10", (await f.StoredAsync())!.StateJson);

        // An older sequence arriving late is refused as stale and cannot touch the row.
        var older = await coordinator.HandleAsync(
            f.AccountId, f.CharacterId, Request("req-old", sequence: 1, expectedVersion: 1),
            _ => Task.FromResult<PlayerPersistenceState?>(State(x: 888)));
        Assert.False(older.Success);
        Assert.Equal(SaveCharacterResult.StaleVersion, older.Result);
        Assert.Equal(1, (await f.StoredAsync())!.SaveVersion);

        // A burst of auto-save dirty events with a continuously increasing X.
        for (var i = 1; i <= 6; i++) {
            var marker = 100 + i;
            autoSave.MarkDirty(f.CharacterId);
            f.Clock.Advance(TimeSpan.FromSeconds(1.1));
            var pass = await autoSave.ProcessDueAsync(new[] {
                Candidate(_ => Task.FromResult<PlayerPersistenceState?>(State(x: marker, exp: marker)), f.AccountId, f.CharacterId),
            });
            Assert.Equal(1, pass.Succeeded);
            Assert.Equal(1 + i, (await f.StoredAsync())!.SaveVersion);
        }

        var final = await f.StoredAsync();
        Assert.Equal(7, final!.SaveVersion);
        Assert.Contains("\"X\": 106", final.StateJson);

        // A delayed client save with a newer sequence but the old expected version is refused as stale, not applied.
        var late = await coordinator.HandleAsync(
            f.AccountId, f.CharacterId, Request("req-late", sequence: 2, expectedVersion: 4),
            _ => Task.FromResult<PlayerPersistenceState?>(State(x: 777)));
        Assert.False(late.Success);
        Assert.Equal(SaveCharacterResult.StaleVersion, late.Result);
        Assert.Equal(7, (await f.StoredAsync())!.SaveVersion);
        Assert.Contains("\"X\": 106", (await f.StoredAsync())!.StateJson);
    }

    // 6) World dirty triggers --------------------------------------------------------

    [Fact]
    public async Task PlayerDirtyRevisionAndNotification_FireForExperience_HpMp_AndInventoryChanges() {
        using var world = new TestWorld();
        var session = world.JoinPlayer("hero", persistedState: State(hp: 500, bag: new[] { new PersistedInventoryItem(RedPotionId, PotionUid, null, null, 2, 0, null) }));
        var player = world.Player(session);
        var start = player.SaveRevision;

        player.AddExperience(25);
        Assert.True(player.SaveRevision > start, "experience gain / level-up must mark state dirty");

        var afterExp = player.SaveRevision;
        player.ApplyDamage(50);
        Assert.True(player.SaveRevision > afterExp, "HP loss must mark state dirty");

        var afterDamage = player.SaveRevision;
        world.Send(session, new ClientMessage { ConsumeItemRequest = new ConsumeItemRequest { ItemUid = PotionUid } });
        Assert.True(player.SaveRevision > afterDamage, "consuming a potion changes HP and inventory");

        var afterPotion = player.SaveRevision;
        Assert.True(player.TrySpendMp(8));
        Assert.True(player.SaveRevision > afterPotion, "spending MP marks state dirty");

        var afterSpend = player.SaveRevision;
        Assert.True(player.RestoreMp(8) > 0);
        Assert.True(player.SaveRevision > afterSpend, "restoring MP marks state dirty");

        // The server injects the notification hook per authenticated connection; verify it is invoked with the session id.
        using var world2 = new TestWorld();
        var notified = new List<Guid>();
        var sessionId = Guid.NewGuid();
        await world2.Arena.EnqueueAsync(new PlayerConnectedMessage(
            sessionId,
            _ => { },
            _ => { },
            _ => { },
            PersistedState: State(),
            "hero2",
            () => { },
            IsGm: false,
            StateDirtyNotification: id => notified.Add(id)));
        world2.Flush();
        Assert.True(world2.Arena.TryGetPlayerBySessionId(sessionId, out var player2));
        player2.AddExperience(5);
        Assert.Contains(sessionId, notified);
    }

    [Fact]
    public async Task CaptureSnapshotMessage_ReturnsStateAndRevision() {
        using var world = new TestWorld();
        var session = world.JoinPlayer("hero", persistedState: State(hp: 500));
        var player = world.Player(session);
        player.AddExperience(12);
        player.ApplyDamage(30);

        var completion = new TaskCompletionSource<PlayerSaveSnapshot?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await world.Arena.EnqueueAsync(new CapturePlayerSaveSnapshotMessage(session.SessionId, completion));
        world.Flush();
        var snapshot = await completion.Task;
        Assert.NotNull(snapshot);
        Assert.Equal(player.SaveRevision, snapshot!.Revision);
        Assert.Equal(player.Experience, snapshot.State.Exp);
        Assert.Equal(player.Hp, snapshot.State.Hp);
    }

    private static ClientMessage AttackPacket(long monsterId) => new() {
        PlayerAttackedMonsterRequest = new PlayerAttackedMonsterRequest {
            MonsterId = monsterId,
            RangedAttack = false,
            AttackType = (int)AttackType.NoInterrupt,
        },
    };

    private static int CountOccurrences(string text, string needle) {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(needle, index, StringComparison.Ordinal)) >= 0) {
            count++;
            index += needle.Length;
        }

        return count;
    }

    /// <summary>Minimal repository whose reads throw, standing in for a locked/unavailable database during a save.</summary>
    private sealed class ThrowingCharacterRepository : ICharacterRepository {
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<int> GetSchemaVersionAsync(CancellationToken cancellationToken = default) => throw new IOException("database is locked");
        public Task<Character> CreateAsync(NewCharacter character, CancellationToken cancellationToken = default) => throw new IOException("database is locked");
        public Task<Character?> FindOwnedAsync(long accountId, string characterId, CancellationToken cancellationToken = default) => throw new IOException("database is locked");
        public Task<IReadOnlyList<Character>> ListByAccountAsync(long accountId, CancellationToken cancellationToken = default) => throw new IOException("database is locked");
        public Task<IReadOnlyList<Character>> ListAllAsync(CancellationToken cancellationToken = default) => throw new IOException("database is locked");
        public Task<Character?> SaveOwnedAsync(long accountId, string characterId, SavedCharacterState state, CancellationToken cancellationToken = default) => throw new IOException("database is locked");
        public Task<CharacterSaveWriteResult> SaveOwnedWithVersionAsync(long accountId, string characterId, SavedCharacterState state, long? expectedSaveVersion, CancellationToken cancellationToken = default) => throw new IOException("database is locked");
        public Task<Character?> FindUnclaimedAsync(string characterId, CancellationToken cancellationToken = default) => throw new IOException("database is locked");
        public Task<Character?> FindByLegacyNetworkIdAsync(string legacyNetworkId, CancellationToken cancellationToken = default) => throw new IOException("database is locked");
        public Task<Character> RegisterLegacyAsync(NewLegacyCharacter character, CancellationToken cancellationToken = default) => throw new IOException("database is locked");
    }
}

using System.Collections.Concurrent;
using Mmorpg.Network;
using Server.Characters;
using Server.Persistence;
using Server.Tests.Infrastructure;
using Server.World.Game;
using Xunit;

namespace Server.Tests.Characters;

/// <summary>
/// Phase 1-4 save ACK protocol: <see cref="CharacterSaveCoordinator"/> answers every client save request with success or
/// failure, refuses other accounts' / missing characters, dedupes repeated request ids, blocks stale versions and
/// abnormal save frequency, serializes concurrent requests, survives a dropped connection mid-save, and keeps both the
/// data and the save version across a server restart.
/// </summary>
public sealed class CharacterSaveAckTests {
    private static PlayerPersistenceState State(int x = 141, int y = 227, string name = "Aragorn") =>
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
            CharacterName: name);

    private static SaveCharacterRequest Request(string id, long sequence = 1, long expectedVersion = 0) =>
        new() { RequestId = id, ClientSequence = sequence, ExpectedVersion = expectedVersion };

    private static async Task<(TempCharacterStore Store, CharacterService Service, ManualTimeProvider Clock, long AccountId, string CharacterId)>
        SetupAsync(string username = "Hero", string characterName = "Aragorn") {
        var store = await new TempCharacterStore().InitializeAsync();
        var account = await store.AddAccountAsync(username);
        var clock = new ManualTimeProvider(AuthTestDefaults.StartUtc);
        var service = new CharacterService(store.Characters, clock);
        var created = await service.CreateAsync(account.AccountId, characterName);
        Assert.True(created.Succeeded, created.Message);
        return (store, service, clock, account.AccountId, created.Character!.CharacterId);
    }

    [Fact]
    public async Task NormalSave_ReturnsSuccessAckWithRequestIdSequenceAndVersion_AndPersistsTheState() {
        var (store, service, clock, accountId, characterId) = await SetupAsync();
        using var _ = store;
        var coordinator = new CharacterSaveCoordinator(service, clock);

        var ack = await coordinator.HandleAsync(
            accountId,
            characterId,
            Request("req-1", sequence: 7),
            _ => Task.FromResult<PlayerPersistenceState?>(State(x: 150, y: 260)));

        Assert.True(ack.Success);
        Assert.Equal(SaveCharacterResult.Ok, ack.Result);
        Assert.Equal("req-1", ack.RequestId);
        Assert.Equal(7, ack.ClientSequence);
        Assert.Equal(1, ack.SaveVersion);

        var stored = await store.Characters.FindOwnedAsync(accountId, characterId);
        Assert.NotNull(stored);
        Assert.Equal(1, stored!.SaveVersion);
        Assert.Contains("\"X\": 150", stored.StateJson);
        Assert.Contains("\"Y\": 260", stored.StateJson);
        Assert.Equal(clock.GetUtcNow(), stored.LastPlayedAtUtc);

        // The next save carries the incremented version.
        var second = await coordinator.HandleAsync(
            accountId,
            characterId,
            Request("req-2", sequence: 8, expectedVersion: 1),
            _ => Task.FromResult<PlayerPersistenceState?>(State(x: 151, y: 261)));
        Assert.True(second.Success);
        Assert.Equal(2, second.SaveVersion);
    }

    [Fact]
    public async Task FailureAck_WhenStateIsUnavailable() {
        var (store, service, clock, accountId, characterId) = await SetupAsync();
        using var _ = store;
        var coordinator = new CharacterSaveCoordinator(service, clock);

        var ack = await coordinator.HandleAsync(accountId, characterId, Request("req-null"), _ => Task.FromResult<PlayerPersistenceState?>(null));

        Assert.False(ack.Success);
        Assert.Equal(SaveCharacterResult.Failed, ack.Result);
        Assert.Equal("req-null", ack.RequestId);
        var stored = await store.Characters.FindOwnedAsync(accountId, characterId);
        Assert.Equal(0, stored!.SaveVersion);
    }

    [Fact]
    public async Task FailureAck_WhenCapturedStateIsNotStorable() {
        var (store, service, clock, accountId, characterId) = await SetupAsync();
        using var _ = store;
        var coordinator = new CharacterSaveCoordinator(service, clock);

        var ack = await coordinator.HandleAsync(
            accountId,
            characterId,
            Request("req-bad"),
            _ => Task.FromResult<PlayerPersistenceState?>(State() with { GameWorldId = "  " }));

        Assert.False(ack.Success);
        Assert.Equal(SaveCharacterResult.InvalidState, ack.Result);
        var stored = await store.Characters.FindOwnedAsync(accountId, characterId);
        Assert.Equal(0, stored!.SaveVersion);
    }

    [Fact]
    public async Task RefusesUnknownCharacter_OtherAccountsCharacter_AndUnclaimedLegacyCharacter() {
        var (store, service, clock, accountId, characterId) = await SetupAsync();
        using var _ = store;
        var other = await store.AddAccountAsync("Other");
        var legacy = await store.Characters.RegisterLegacyAsync(
            new NewLegacyCharacter("old-file", "OldHero", "oldhero", "{\"GameWorldId\":\"aresden\",\"X\": 1,\"Y\": 1}", clock.GetUtcNow()));
        var coordinator = new CharacterSaveCoordinator(service, clock);

        var unknown = await coordinator.HandleAsync(accountId, CharacterIds.NewId(), Request("req-unknown"), _ => Task.FromResult<PlayerPersistenceState?>(State()));
        var otherAccount = await coordinator.HandleAsync(other.AccountId, characterId, Request("req-other"), _ => Task.FromResult<PlayerPersistenceState?>(State()));
        var unclaimed = await coordinator.HandleAsync(accountId, legacy.CharacterId, Request("req-legacy"), _ => Task.FromResult<PlayerPersistenceState?>(State()));

        Assert.Equal(SaveCharacterResult.NotOwned, unknown.Result);
        Assert.Equal(SaveCharacterResult.NotOwned, otherAccount.Result);
        Assert.Equal(SaveCharacterResult.NotOwned, unclaimed.Result);
        Assert.False(unknown.Success || otherAccount.Success || unclaimed.Success);

        var stored = await store.Characters.FindOwnedAsync(accountId, characterId);
        Assert.Equal(0, stored!.SaveVersion);
        var legacyRow = await store.Characters.FindUnclaimedAsync(legacy.CharacterId);
        Assert.Equal(0, legacyRow!.SaveVersion);
        Assert.Contains("\"X\": 1", legacyRow.StateJson);
    }

    [Fact]
    public async Task RefusesUnauthenticatedSession_AndMalformedRequests() {
        var (store, service, clock, accountId, characterId) = await SetupAsync();
        using var _ = store;
        var coordinator = new CharacterSaveCoordinator(service, clock);

        var noAccount = await coordinator.HandleAsync(0, characterId, Request("req-a"), _ => Task.FromResult<PlayerPersistenceState?>(State()));
        var noCharacter = await coordinator.HandleAsync(accountId, "", Request("req-b"), _ => Task.FromResult<PlayerPersistenceState?>(State()));
        var blankId = await coordinator.HandleAsync(accountId, characterId, Request(""), _ => Task.FromResult<PlayerPersistenceState?>(State()));
        var longId = await coordinator.HandleAsync(accountId, characterId, Request(new string('x', 65)), _ => Task.FromResult<PlayerPersistenceState?>(State()));
        var badChars = await coordinator.HandleAsync(accountId, characterId, Request("bad id!"), _ => Task.FromResult<PlayerPersistenceState?>(State()));
        var negativeSeq = await coordinator.HandleAsync(accountId, characterId, Request("req-c", sequence: -1), _ => Task.FromResult<PlayerPersistenceState?>(State()));
        var nullRequest = await coordinator.HandleAsync(accountId, characterId, null, _ => Task.FromResult<PlayerPersistenceState?>(State()));

        Assert.Equal(SaveCharacterResult.Unauthenticated, noAccount.Result);
        Assert.Equal(SaveCharacterResult.Unauthenticated, noCharacter.Result);
        Assert.Equal(SaveCharacterResult.InvalidRequest, blankId.Result);
        Assert.Equal(SaveCharacterResult.InvalidRequest, longId.Result);
        Assert.Equal(SaveCharacterResult.InvalidRequest, badChars.Result);
        Assert.Equal(SaveCharacterResult.InvalidRequest, negativeSeq.Result);
        Assert.Equal(SaveCharacterResult.InvalidRequest, nullRequest.Result);

        var stored = await store.Characters.FindOwnedAsync(accountId, characterId);
        Assert.Equal(0, stored!.SaveVersion);
    }

    [Fact]
    public async Task DuplicateRequestId_ReturnsTheCachedAckWithoutWritingAgain() {
        var (store, service, clock, accountId, characterId) = await SetupAsync();
        using var _ = store;
        var coordinator = new CharacterSaveCoordinator(service, clock);
        var captures = 0;

        Task<PlayerPersistenceState?> Capture(CancellationToken _) {
            captures++;
            return Task.FromResult<PlayerPersistenceState?>(State(x: 100 + captures, y: 200));
        }

        var first = await coordinator.HandleAsync(accountId, characterId, Request("dup-1", sequence: 1), Capture);
        var duplicate = await coordinator.HandleAsync(accountId, characterId, Request("dup-1", sequence: 1), Capture);

        Assert.True(first.Success && duplicate.Success);
        Assert.Equal(first.SaveVersion, duplicate.SaveVersion);
        Assert.Equal(1, duplicate.SaveVersion);
        Assert.Equal(1, captures);
        var stored = await store.Characters.FindOwnedAsync(accountId, characterId);
        Assert.Equal(1, stored!.SaveVersion);
        Assert.Equal(clock.GetUtcNow(), stored.UpdatedAtUtc);
        Assert.Contains("\"X\": 101", stored.StateJson);
    }

    [Fact]
    public async Task StaleExpectedVersion_IsRefusedWithTheCurrentVersion_AndChangesNothing() {
        var (store, service, clock, accountId, characterId) = await SetupAsync();
        using var _ = store;
        var coordinator = new CharacterSaveCoordinator(service, clock);

        Assert.True((await coordinator.HandleAsync(accountId, characterId, Request("s1", 1), _ => Task.FromResult<PlayerPersistenceState?>(State(x: 10)))).Success);
        Assert.True((await coordinator.HandleAsync(accountId, characterId, Request("s2", 2, expectedVersion: 1), _ => Task.FromResult<PlayerPersistenceState?>(State(x: 20)))).Success);

        // The client still thinks version 1 is current.
        var stale = await coordinator.HandleAsync(accountId, characterId, Request("s3", 3, expectedVersion: 1), _ => Task.FromResult<PlayerPersistenceState?>(State(x: 30)));

        Assert.False(stale.Success);
        Assert.Equal(SaveCharacterResult.StaleVersion, stale.Result);
        Assert.Equal(2, stale.SaveVersion);
        var stored = await store.Characters.FindOwnedAsync(accountId, characterId);
        Assert.Equal(2, stored!.SaveVersion);
        Assert.Contains("\"X\": 20", stored.StateJson);
    }

    [Fact]
    public async Task StaleClientSequence_IsRefused_WhileNewerSequenceIsAccepted() {
        var (store, service, clock, accountId, characterId) = await SetupAsync();
        using var _ = store;
        var coordinator = new CharacterSaveCoordinator(service, clock);

        Assert.True((await coordinator.HandleAsync(accountId, characterId, Request("seq-5", 5), _ => Task.FromResult<PlayerPersistenceState?>(State()))).Success);
        var older = await coordinator.HandleAsync(accountId, characterId, Request("seq-4", 4), _ => Task.FromResult<PlayerPersistenceState?>(State()));
        var same = await coordinator.HandleAsync(accountId, characterId, Request("seq-5b", 5), _ => Task.FromResult<PlayerPersistenceState?>(State()));

        Assert.Equal(SaveCharacterResult.StaleVersion, older.Result);
        Assert.Equal(SaveCharacterResult.StaleVersion, same.Result);
        Assert.Equal(1, (await store.Characters.FindOwnedAsync(accountId, characterId))!.SaveVersion);

        var newer = await coordinator.HandleAsync(accountId, characterId, Request("seq-6", 6), _ => Task.FromResult<PlayerPersistenceState?>(State()));
        Assert.True(newer.Success);
        Assert.Equal(2, newer.SaveVersion);
    }

    [Fact]
    public async Task AbnormalSaveFrequency_IsRateLimited_ThenRecoversAfterTheWindow() {
        var (store, service, clock, accountId, characterId) = await SetupAsync();
        using var _ = store;
        var policy = new CharacterSavePolicy(MaxRequestsPerWindow: 3, Window: TimeSpan.FromSeconds(10), MaxRecentRequestIds: 16);
        var coordinator = new CharacterSaveCoordinator(service, clock, policy);

        for (var i = 1; i <= 3; i++) {
            var ok = await coordinator.HandleAsync(accountId, characterId, Request($"freq-{i}", i), _ => Task.FromResult<PlayerPersistenceState?>(State(x: i)));
            Assert.True(ok.Success, $"request {i} should be allowed");
        }

        var limited = await coordinator.HandleAsync(accountId, characterId, Request("freq-4", 4), _ => Task.FromResult<PlayerPersistenceState?>(State(x: 4)));
        Assert.False(limited.Success);
        Assert.Equal(SaveCharacterResult.RateLimited, limited.Result);
        Assert.Equal(3, limited.SaveVersion);
        Assert.Equal(3, (await store.Characters.FindOwnedAsync(accountId, characterId))!.SaveVersion);

        // A duplicate of an already-acknowledged request is still answered from cache during the limit period.
        var replay = await coordinator.HandleAsync(accountId, characterId, Request("freq-2", 2), _ => Task.FromResult<PlayerPersistenceState?>(State(x: 99)));
        Assert.True(replay.Success);
        Assert.Equal(2, replay.SaveVersion);

        clock.Advance(TimeSpan.FromSeconds(10));
        var afterWindow = await coordinator.HandleAsync(accountId, characterId, Request("freq-5", 5), _ => Task.FromResult<PlayerPersistenceState?>(State(x: 5)));
        Assert.True(afterWindow.Success);
        Assert.Equal(4, afterWindow.SaveVersion);
    }

    [Fact]
    public async Task ConcurrentSaveRequests_AreSerialized_WithConsecutiveVersionsAndNoLostUpdate() {
        var (store, service, clock, accountId, characterId) = await SetupAsync();
        using var _ = store;
        var coordinator = new CharacterSaveCoordinator(service, clock, new CharacterSavePolicy(100, TimeSpan.FromSeconds(10), 64));

        var acks = await Task.WhenAll(Enumerable.Range(1, 12).Select(i => Task.Run(() =>
            coordinator.HandleAsync(accountId, characterId, Request($"c-{i}", sequence: 0), _ => Task.FromResult<PlayerPersistenceState?>(State(x: i, y: i))))));

        Assert.All(acks, ack => Assert.True(ack.Success, ack.Message));
        var versions = acks.Select(ack => ack.SaveVersion).OrderBy(v => v).ToArray();
        Assert.Equal(Enumerable.Range(1, 12).Select(i => (long)i).ToArray(), versions);
        var stored = await store.Characters.FindOwnedAsync(accountId, characterId);
        Assert.Equal(12, stored!.SaveVersion);

        // The stored state is the one written by the last version, never an earlier snapshot overwriting it.
        var winning = acks.Single(ack => ack.SaveVersion == 12);
        var index = int.Parse(winning.RequestId.Split('-')[1]);
        Assert.Contains($"\"X\": {index}", stored.StateJson);
    }

    [Fact]
    public async Task ConcurrentRequestsWithTheSameExpectedVersion_OnlyOneWinsTheRestAreStale() {
        var (store, service, clock, accountId, characterId) = await SetupAsync();
        using var _ = store;
        var coordinator = new CharacterSaveCoordinator(service, clock, new CharacterSavePolicy(100, TimeSpan.FromSeconds(10), 64));
        Assert.True((await coordinator.HandleAsync(accountId, characterId, Request("base", 1), _ => Task.FromResult<PlayerPersistenceState?>(State()))).Success);

        var acks = await Task.WhenAll(Enumerable.Range(1, 5).Select(i => Task.Run(() =>
            coordinator.HandleAsync(accountId, characterId, Request($"race-{i}", sequence: 0, expectedVersion: 1), _ => Task.FromResult<PlayerPersistenceState?>(State(x: i))))));

        Assert.Equal(1, acks.Count(ack => ack.Success));
        Assert.Equal(4, acks.Count(ack => ack.Result == SaveCharacterResult.StaleVersion));
        Assert.All(acks.Where(ack => !ack.Success), ack => Assert.Equal(2, ack.SaveVersion));
        Assert.Equal(2, (await store.Characters.FindOwnedAsync(accountId, characterId))!.SaveVersion);
    }

    [Fact]
    public async Task ConnectionDropDuringSave_TheStartedWriteStillCompletes() {
        var (store, service, clock, accountId, characterId) = await SetupAsync();
        using var _ = store;
        var coordinator = new CharacterSaveCoordinator(service, clock);
        var captureStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCapture = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var connectionDrop = new CancellationTokenSource();

        var saving = coordinator.HandleAsync(
            accountId,
            characterId,
            Request("drop-1", 1),
            async _ => {
                captureStarted.TrySetResult();
                await releaseCapture.Task;
                return State(x: 330, y: 440);
            },
            connectionDrop.Token);

        await captureStarted.Task;
        // The socket goes away while the capture is in flight.
        connectionDrop.Cancel();
        releaseCapture.SetResult();
        var ack = await saving;

        Assert.True(ack.Success);
        Assert.Equal(1, ack.SaveVersion);
        var stored = await store.Characters.FindOwnedAsync(accountId, characterId);
        Assert.Equal(1, stored!.SaveVersion);
        Assert.Contains("\"X\": 330", stored.StateJson);
    }

    [Fact]
    public async Task SaveInFlight_WhenADisconnectAutoSaveLandsFirst_AnswersStaleAndDoesNotOverwriteNewerData() {
        var (store, service, clock, accountId, characterId) = await SetupAsync();
        using var _ = store;
        var coordinator = new CharacterSaveCoordinator(service, clock);
        var captureStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCapture = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var saving = coordinator.HandleAsync(
            accountId,
            characterId,
            Request("inflight-1", 1),
            async _ => {
                captureStarted.TrySetResult();
                await releaseCapture.Task;
                return State(x: 111, y: 111); // captured before the disconnect snapshot
            });

        await captureStarted.Task;
        // A disconnect/world-transfer auto-save writes newer data while the client save is still in flight.
        var auto = await service.SaveAsync(accountId, characterId, State(x: 999, y: 999));
        Assert.True(auto.Succeeded);
        Assert.Equal(1, auto.Character!.SaveVersion);

        releaseCapture.SetResult();
        var ack = await saving;

        Assert.False(ack.Success);
        Assert.Equal(SaveCharacterResult.StaleVersion, ack.Result);
        Assert.Equal(1, ack.SaveVersion);
        var stored = await store.Characters.FindOwnedAsync(accountId, characterId);
        Assert.Equal(1, stored!.SaveVersion);
        Assert.Contains("\"X\": 999", stored.StateJson);
    }

    [Fact]
    public async Task ServerRestart_KeepsTheSavedStateAndTheSaveVersion() {
        var (store, service, clock, accountId, characterId) = await SetupAsync();
        var coordinator = new CharacterSaveCoordinator(service, clock);
        Assert.True((await coordinator.HandleAsync(accountId, characterId, Request("r1", 1), _ => Task.FromResult<PlayerPersistenceState?>(State(x: 77, y: 88)))).Success);
        Assert.True((await coordinator.HandleAsync(accountId, characterId, Request("r2", 2, expectedVersion: 1), _ => Task.FromResult<PlayerPersistenceState?>(State(x: 78, y: 89)))).Success);

        // A restarted server opens the same file through fresh repository/service/coordinator instances.
        var reopenedStore = store.ReopenCharacters();
        var restartedService = new CharacterService(reopenedStore, clock);
        var restartedCoordinator = new CharacterSaveCoordinator(restartedService, clock);

        var loaded = await restartedService.LoadAsync(accountId, characterId);
        Assert.NotNull(loaded);
        Assert.Equal("aresden", loaded!.State.GameWorldId);
        Assert.Equal(78, loaded.State.X);
        Assert.Equal(89, loaded.State.Y);
        Assert.Equal(2, loaded.Character.SaveVersion);

        // A stale pre-restart version is still refused, and a new save continues the version sequence.
        var stale = await restartedCoordinator.HandleAsync(accountId, characterId, Request("r3", 3, expectedVersion: 1), _ => Task.FromResult<PlayerPersistenceState?>(State(x: 1)));
        Assert.Equal(SaveCharacterResult.StaleVersion, stale.Result);
        Assert.Equal(2, stale.SaveVersion);

        var next = await restartedCoordinator.HandleAsync(accountId, characterId, Request("r4", 4, expectedVersion: 2), _ => Task.FromResult<PlayerPersistenceState?>(State(x: 79, y: 90)));
        Assert.True(next.Success);
        Assert.Equal(3, next.SaveVersion);
        store.Dispose();
    }

    [Fact]
    public async Task Reconnect_ResetsThePerConnectionSequenceWatermark_ButKeepsTheAckedRequestCache() {
        var (store, service, clock, accountId, characterId) = await SetupAsync();
        using var _ = store;
        var coordinator = new CharacterSaveCoordinator(service, clock);

        var first = await coordinator.HandleAsync(accountId, characterId, Request("conn1-5", 5), _ => Task.FromResult<PlayerPersistenceState?>(State(x: 5)));
        Assert.True(first.Success);
        var rejected = await coordinator.HandleAsync(accountId, characterId, Request("conn1-6", 1), _ => Task.FromResult<PlayerPersistenceState?>(State(x: 6)));
        Assert.Equal(SaveCharacterResult.StaleVersion, rejected.Result);

        // The client reconnects; its counter starts at 1 again, and the server accepts the new connection's numbering.
        coordinator.ResetSessionSequence(characterId);
        var afterReconnect = await coordinator.HandleAsync(accountId, characterId, Request("conn2-1", 1), _ => Task.FromResult<PlayerPersistenceState?>(State(x: 7)));
        Assert.True(afterReconnect.Success, afterReconnect.Message);
        Assert.Equal(2, afterReconnect.SaveVersion);

        // A retry of a request acked on the old connection is still answered from the cache (same version).
        var replay = await coordinator.HandleAsync(accountId, characterId, Request("conn1-5", 5), _ => Task.FromResult<PlayerPersistenceState?>(State(x: 999)));
        Assert.True(replay.Success);
        Assert.Equal(1, replay.SaveVersion);
        Assert.Contains("\"X\": 7", (await store.Characters.FindOwnedAsync(accountId, characterId))!.StateJson);
    }

    [Fact]
    public async Task CharacterService_SaveWithVersion_RefusesAStaleVersionAndIncrementsOnSuccess() {
        var (store, service, clock, accountId, characterId) = await SetupAsync();
        using var _ = store;

        var first = await service.SaveWithVersionAsync(accountId, characterId, State(x: 1), expectedSaveVersion: 0);
        Assert.True(first.Succeeded);
        Assert.Equal(1, first.Character!.SaveVersion);

        var stale = await service.SaveWithVersionAsync(accountId, characterId, State(x: 2), expectedSaveVersion: 0);
        Assert.False(stale.Succeeded);
        Assert.Equal(CharacterSaveError.StaleVersion, stale.Error);
        Assert.Contains("\"X\": 1", (await store.Characters.FindOwnedAsync(accountId, characterId))!.StateJson);

        var unconditional = await service.SaveAsync(accountId, characterId, State(x: 3));
        Assert.True(unconditional.Succeeded);
        Assert.Equal(2, unconditional.Character!.SaveVersion);
    }
}

using System.Net.WebSockets;
using Mmorpg.Network;
using Server.Helpers;
using Server.Utils;
using Server.World;
using Server.World.Game;

namespace Server.Tests.Infrastructure;

/// <summary>
/// In-process game world harness: builds a real <see cref="GameWorld"/> from the repository configuration, attaches it
/// to a (not started) <see cref="WorldWorker"/> so messages can be enqueued, and drives it deterministically by calling
/// <see cref="Flush"/> and <see cref="Advance"/>. Everything that happens inside is production code; the harness only
/// replaces the WebSocket with captured callbacks.
/// </summary>
/// <remarks>
/// New tests (experience, level-up, stat allocation, …) should reuse this type: <see cref="JoinPlayer"/> for a session,
/// <see cref="Send"/> to deliver a client packet, <see cref="Advance"/> to let scheduler/combat timers run, and
/// <see cref="Arena"/>.<see cref="TestSession.Messages"/> to assert on what the server told the client.
/// </remarks>
internal sealed class TestWorld : IDisposable {
    private readonly WorldWorker worker;
    private readonly ServerTestData data;

    public TestWorld(
        ServerTestData? data = null,
        string worldId = "test-world",
        string map = "aresden",
        IReadOnlyList<GameWorldTeleportSet>? teleportLocs = null,
        IReadOnlyList<GameWorldDwellAreaConfig>? dwellAreas = null,
        IDropRandom? dropRandom = null,
        IReadOnlyDictionary<int, MonsterDropEntryConfig[]>? monsterDrops = null,
        TimeProvider? clock = null,
        ShopCatalog? shops = null,
        IReadOnlyList<GameWorldNpcPlacementConfig>? initialNpcs = null) {
        this.data = data ?? ServerTestData.Instance;
        Occupancy = this.data.CreateOccupancy(map);
        worker = new WorldWorker("test-worker", TimeSpan.FromMilliseconds(20));
        Arena = new GameWorld(
            worldId,
            map,
            music: null,
            Occupancy,
            this.data.Settings,
            this.data.MonsterCatalogBySprite,
            this.data.MonstersById,
            this.data.SpellsById,
            this.data.ItemsById,
            this.data.NpcsById,
            dwellAreas,
            teleportLocs: teleportLocs,
            monsterDrops: monsterDrops ?? this.data.MonsterDropsByMonsterId,
            dropRandom: dropRandom ?? SystemDropRandom.Shared,
            clock: clock,
            shops: shops,
            initialNpcs: initialNpcs);
        Arena.AttachToWorker(worker);
    }

    /// <summary>The world under test.</summary>
    public GameWorld Arena { get; }

    /// <summary>Map occupancy tracker shared with <see cref="Arena"/>; use it to pick free/blocked cells.</summary>
    public GameWorldOccupancyTracker Occupancy { get; }

    /// <summary>Configuration shared by every fixture.</summary>
    public ServerTestData Data => data;

    /// <summary>
    /// Cell a player is spawned at on this map when the world has no teleports, i.e. the center cell resolved to the
    /// nearest walkable cell. Portal tests place a teleport source here so a joining player stands next to it.
    /// </summary>
    public (int X, int Y) CenterSpawnCell {
        get {
            var maxRadius = Math.Max(Occupancy.SizeX, Occupancy.SizeY);
            return Location.FindNearestFreeLocation(Occupancy.IsFree, Occupancy.SizeX / 2, Occupancy.SizeY / 2, maxRadius)
                ?? throw new InvalidOperationException("Map has no free cell near its center.");
        }
    }

    /// <summary>Joins a player and returns its session handle. Pass <paramref name="persistedState"/> to simulate a stored character being loaded.</summary>
    public TestSession JoinPlayer(
        string characterName = "Tester",
        bool isGm = false,
        Guid? sessionId = null,
        PlayerPersistenceState? persistedState = null) {
        var session = new TestSession(sessionId ?? Guid.NewGuid(), characterName, isGm);
        Arena.EnqueueAsync(new PlayerConnectedMessage(
                session.SessionId,
                session.Capture,
                session.RequestDisconnect,
                session.RequestWorldChange,
                PersistedState: persistedState,
                characterName,
                session.InterruptLogoutDueToCombat,
                isGm))
            .AsTask()
            .GetAwaiter()
            .GetResult();
        Flush();
        return session;
    }

    /// <summary>Reattaches an existing session (reconnect grace) without recreating the entity.</summary>
    public void Reconnect(TestSession session, bool? isGm = null) {
        Arena.EnqueueAsync(new PlayerReconnectedMessage(
                session.SessionId,
                session.Capture,
                session.RequestDisconnect,
                session.RequestWorldChange,
                session.CharacterName,
                isGm ?? session.IsGm))
            .AsTask()
            .GetAwaiter()
            .GetResult();
        Flush();
    }

    /// <summary>Spawns a transferred-in player from another world with the given server-resolved GM authority.</summary>
    public TestSession TransferIn(string characterName, bool isGm, int? spawnX = null, int? spawnY = null) {
        var session = new TestSession(Guid.NewGuid(), characterName, isGm);
        var state = new PlayerPersistenceState(
            GameWorldId: "other-world",
            X: 0,
            Y: 0,
            MovementSpeedMs: 100,
            CastSpeedMs: 1200,
            AttackSpeedMs: 600,
            AttackRange: 3,
            Damage: 100,
            StunDuration: 500,
            AttackType: 1,
            AttackMode: false,
            RunMode: false,
            AllowDashAttack: true,
            CharacterName: characterName);
        Arena.EnqueueAsync(new TransferPlayerInMessage(
                new TransferredPlayerState(session.SessionId, state),
                spawnX,
                spawnY,
                session.Capture,
                session.RequestDisconnect,
                session.RequestWorldChange,
                session.InterruptLogoutDueToCombat,
                isGm))
            .AsTask()
            .GetAwaiter()
            .GetResult();
        Flush();
        return session;
    }

    /// <summary>Delivers one client packet for <paramref name="session"/> and processes it.</summary>
    public void Send(TestSession session, ClientMessage message) {
        Arena.EnqueueAsync(new ClientPacketMessage(session.SessionId, message))
            .AsTask()
            .GetAwaiter()
            .GetResult();
        Flush();
    }

    /// <summary>Delivers a packet without flushing, so several can be processed in one dispatch.</summary>
    public void SendQueued(TestSession session, ClientMessage message) {
        Arena.EnqueueAsync(new ClientPacketMessage(session.SessionId, message))
            .AsTask()
            .GetAwaiter()
            .GetResult();
    }

    /// <summary>Processes every queued mailbox item.</summary>
    public void Flush() => Arena.ProcessPendingMessages();

    /// <summary>Asks the world for the session's persistence snapshot (what <c>Server.cs</c> writes to <c>Chars/*.json</c>).</summary>
    public TaskCompletionSource<PlayerPersistenceState?> RequestSave(TestSession session) {
        var completion = new TaskCompletionSource<PlayerPersistenceState?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Arena.EnqueueAsync(new SavePlayerStateRequestMessage(session.SessionId, completion))
            .AsTask()
            .GetAwaiter()
            .GetResult();
        Flush();
        return completion;
    }

    /// <summary>Simulates the socket closing while the session keeps its reconnect grace.</summary>
    public void Disconnect(TestSession session, bool sessionRemainsActive = true) {
        Arena.EnqueueAsync(new PlayerDisconnectedMessage(session.SessionId, sessionRemainsActive))
            .AsTask()
            .GetAwaiter()
            .GetResult();
        Flush();
    }

    /// <summary>Simulates the periodic cleanup that drops a session whose reconnect window expired.</summary>
    public void RemoveDisconnected(TestSession session) {
        Arena.EnqueueAsync(new RemoveDisconnectedPlayerMessage(session.SessionId))
            .AsTask()
            .GetAwaiter()
            .GetResult();
        Flush();
    }

    /// <summary>Runs world ticks (scheduler + monster AI) for roughly <paramref name="milliseconds"/>.</summary>
    public void Advance(int milliseconds = 50) {
        var deadline = Environment.TickCount64 + milliseconds;
        do {
            Arena.Update(TimeSpan.FromMilliseconds(20));
            Thread.Sleep(10);
        } while (Environment.TickCount64 < deadline);
    }

    /// <summary>Repeats <see cref="Advance"/> until <paramref name="condition"/> holds or the budget runs out.</summary>
    public bool AdvanceUntil(Func<bool> condition, int timeoutMilliseconds = 3000) {
        var deadline = Environment.TickCount64 + timeoutMilliseconds;
        while (Environment.TickCount64 < deadline) {
            if (condition()) {
                return true;
            }

            Advance(25);
        }

        return condition();
    }

    /// <summary>Resolves the in-world entity for a joined session.</summary>
    public GameWorldPlayer Player(TestSession session) {
        if (!Arena.TryGetPlayerBySessionId(session.SessionId, out var player)) {
            throw new InvalidOperationException($"Session '{session.SessionId}' is not in world '{Arena.Id}'.");
        }

        return player;
    }

    /// <summary>Finds a cell that is walkable and not reserved for a teleport, scanning outward from the player.</summary>
    public (int X, int Y) FindFreeCellNear(int x, int y, int maxRadius = 20, int skipDistance = 0) {
        for (var radius = skipDistance; radius <= maxRadius; radius++) {
            for (var dy = -radius; dy <= radius; dy++) {
                for (var dx = -radius; dx <= radius; dx++) {
                    if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != radius) {
                        continue;
                    }

                    var candidateX = x + dx;
                    var candidateY = y + dy;
                    if (Occupancy.IsFreeAndNotTeleportCell(candidateX, candidateY)) {
                        return (candidateX, candidateY);
                    }
                }
            }
        }

        throw new InvalidOperationException($"No free cell within {maxRadius} cells of ({x},{y}).");
    }

    /// <summary>Finds a blocked cell (collision) on the loaded map.</summary>
    public (int X, int Y) FindBlockedCell(int nearX = 0, int nearY = 0) {
        for (var y = 0; y < Occupancy.SizeY; y++) {
            for (var x = 0; x < Occupancy.SizeX; x++) {
                if (!Occupancy.IsFree(x, y)) {
                    return (x, y);
                }
            }
        }

        throw new InvalidOperationException("Map has no blocked cells; collision tests need a map with obstacles.");
    }

    public void Dispose() => worker.Dispose();
}

/// <summary>One connected client: its session id, captured outbound traffic, and outbound side-channel hooks.</summary>
internal sealed class TestSession {
    private readonly List<ServerMessage> messages = new();
    private readonly List<string?> disconnectRequests = new();
    private readonly List<WorldTransferDestination> worldChangeRequests = new();
    private int interruptLogoutCount;

    public TestSession(Guid sessionId, string characterName, bool isGm) {
        SessionId = sessionId;
        CharacterName = characterName;
        IsGm = isGm;
    }

    public Guid SessionId { get; }
    public string CharacterName { get; }
    public bool IsGm { get; }

    /// <summary>Every <see cref="ServerMessage"/> the server sent to this session, in order.</summary>
    public IReadOnlyList<ServerMessage> Messages {
        get {
            lock (messages) {
                return messages.ToArray();
            }
        }
    }

    public IReadOnlyList<string?> DisconnectRequests => disconnectRequests.ToArray();
    public IReadOnlyList<WorldTransferDestination> WorldChangeRequests => worldChangeRequests.ToArray();
    public int InterruptLogoutCount => interruptLogoutCount;

    /// <summary>Removes everything captured so far, so a test can assert on one action at a time.</summary>
    public void ClearMessages() {
        lock (messages) {
            messages.Clear();
        }
    }

    public int CountArtefacts<T>() where T : class {
        return Messages.Count(m => FindPayload<T>(m) is not null);
    }

    public T? Single<T>() where T : class {
        return Messages.Select(FindPayload<T>).FirstOrDefault(payload => payload is not null);
    }

    public bool Has<T>() where T : class {
        return Messages.Any(m => FindPayload<T>(m) is not null);
    }

    public IEnumerable<T> All<T>() where T : class {
        return Messages.Select(FindPayload<T>).Where(payload => payload is not null)!;
    }

    /// <summary>Reads a nested protobuf payload (for example <see cref="InitialState"/>) out of a server message.</summary>
    private static T? FindPayload<T>(ServerMessage message) where T : class {
        return message.PayloadCase switch {
            ServerMessage.PayloadOneofCase.InitialState => message.InitialState as T,
            ServerMessage.PayloadOneofCase.InitialGameWorldState => message.InitialGameWorldState as T,
            ServerMessage.PayloadOneofCase.SendMessage => message.SendMessage as T,
            ServerMessage.PayloadOneofCase.ChatMessageReceived => message.ChatMessageReceived as T,
            ServerMessage.PayloadOneofCase.HpUpdated => message.HpUpdated as T,
            ServerMessage.PayloadOneofCase.PlayerTeleported => message.PlayerTeleported as T,
            ServerMessage.PayloadOneofCase.ResetPosition => message.ResetPosition as T,
            ServerMessage.PayloadOneofCase.PlayerMoved => message.PlayerMoved as T,
            ServerMessage.PayloadOneofCase.WeatherChanged => message.WeatherChanged as T,
            ServerMessage.PayloadOneofCase.ItemAddedToBag => message.ItemAddedToBag as T,
            ServerMessage.PayloadOneofCase.ItemRemovedFromBag => message.ItemRemovedFromBag as T,
            ServerMessage.PayloadOneofCase.ItemMovedInBag => message.ItemMovedInBag as T,
            ServerMessage.PayloadOneofCase.ItemEquipped => message.ItemEquipped as T,
            ServerMessage.PayloadOneofCase.ItemUnequipped => message.ItemUnequipped as T,
            ServerMessage.PayloadOneofCase.MonsterDied => message.MonsterDied as T,
            ServerMessage.PayloadOneofCase.MonstersEnteredRange => message.MonstersEnteredRange as T,
            ServerMessage.PayloadOneofCase.MonsterTakeDamage => message.MonsterTakeDamage as T,
            ServerMessage.PayloadOneofCase.NpcsEnteredRange => message.NpcsEnteredRange as T,
            ServerMessage.PayloadOneofCase.PlayerDied => message.PlayerDied as T,
            ServerMessage.PayloadOneofCase.PlayerResurrected => message.PlayerResurrected as T,
            ServerMessage.PayloadOneofCase.PlayerPickupPerformed => message.PlayerPickupPerformed as T,
            ServerMessage.PayloadOneofCase.GroundStatesEnteredRange => message.GroundStatesEnteredRange as T,
            ServerMessage.PayloadOneofCase.SpawnProtectionEnabled => message.SpawnProtectionEnabled as T,
            ServerMessage.PayloadOneofCase.SpawnProtectionDisabled => message.SpawnProtectionDisabled as T,
            ServerMessage.PayloadOneofCase.PlayerMovementStateChanged => message.PlayerMovementStateChanged as T,
            ServerMessage.PayloadOneofCase.SpellCastStarted => message.SpellCastStarted as T,
            ServerMessage.PayloadOneofCase.SpellCastCancelled => message.SpellCastCancelled as T,
            ServerMessage.PayloadOneofCase.SpellCastFailed => message.SpellCastFailed as T,
            ServerMessage.PayloadOneofCase.PlayerProgress => message.PlayerProgress as T,
            ServerMessage.PayloadOneofCase.ExpGained => message.ExpGained as T,
            ServerMessage.PayloadOneofCase.LevelUp => message.LevelUp as T,
            ServerMessage.PayloadOneofCase.AdenaUpdated => message.AdenaUpdated as T,
            ServerMessage.PayloadOneofCase.ShopOpened => message.ShopOpened as T,
            ServerMessage.PayloadOneofCase.ShopTransactionResult => message.ShopTransactionResult as T,
            _ => null,
        };
    }

    internal void Capture(ServerMessage message) {
        lock (messages) {
            messages.Add(message);
        }
    }

    internal void RequestDisconnect(string? reason) => disconnectRequests.Add(reason);

    internal void RequestWorldChange(WorldTransferDestination destination) => worldChangeRequests.Add(destination);

    internal void InterruptLogoutDueToCombat() => interruptLogoutCount++;
}

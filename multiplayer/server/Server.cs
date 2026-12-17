using System.Buffers;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Runtime;
using System.Text.Json;
using System.Threading.Channels;
using Google.Protobuf;
using Microsoft.Extensions.Hosting;
using Mmorpg.Network;
using Server;
using Server.Admin;
using Server.Auth;
using Server.Characters;
using Server.Leveling;
using Server.Security;
using Server.World;
using Server.World.Game;
using Server.World.Global;
using Server.Utils;

/// <summary>Hard cap for a single assembled inbound WebSocket binary message (anti-OOM).</summary>
const int MaxIncomingWebSocketMessageBytes = 4096;

// ASP.NET Core host: accepts WebSocket clients, authenticates once per connection, forwards gameplay
// packets to the appropriate worker-owned world via WorldRegistry, and runs background cleanup and world-transfer loops.

try {
    GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;
    Console.WriteLine($"[Server] GC configured: server={GCSettings.IsServerGC}, latency={GCSettings.LatencyMode}");
} catch (InvalidOperationException ex) {
    Console.Error.WriteLine($"[Server] Failed to enable sustained low-latency GC mode: {ex.Message}");
}

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();
var appLifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
var settings = await Config.LoadSettings();
var gcMonitor = settings.Debug.EnableGcLogs ? new GarbageCollectorMonitor() : null;
var worldRegistry = new WorldRegistry(settings, workerCount: settings.Threads.GameWorldWorkers, tickInterval: TimeSpan.FromMilliseconds(settings.GameWorld.TickInterval));
var sessionsByNetworkId = new ConcurrentDictionary<string, PlayerSession>(StringComparer.OrdinalIgnoreCase);
var sessionsByServerId = new ConcurrentDictionary<Guid, PlayerSession>();

var gameWorlds = await Config.LoadGameWorldsConfig();
var gameWorldsById = gameWorlds.ToDictionary(gameWorld => gameWorld.Id, StringComparer.Ordinal);
var worldsListMessage = NetworkManager.CreateWorldsList(gameWorlds);
var monstersConfig = await Config.LoadMonstersConfig();
var monstersListMessage = NetworkManager.CreateMonstersList(monstersConfig);
var spellsConfig = await Config.LoadSpellsConfig();
// Phase 2-1: the experience table is data (Config/Levels.json); gameplay reads it through LevelRules.
var levelsConfig = await Config.LoadLevelsConfig();
var levelTable = LevelTable.FromConfig(levelsConfig);
if (settings.Leveling is { } levelingSettings && levelingSettings.MaxLevel != levelTable.MaxLevel) {
    throw new InvalidOperationException(
        $"Settings.json leveling.maxLevel ({levelingSettings.MaxLevel}) must match Levels.json maxLevel ({levelTable.MaxLevel}).");
}
LevelRules.Configure(levelTable);
Console.WriteLine(
    $"[Server] Level curve: {levelTable.MaxLevel} levels, level 50 needs {levelTable.CumulativeTo(levelTable.MaxLevel):N0} total experience, " +
    $"kill experience rate x{settings.Leveling?.ExpRate ?? 1.0:0.##}.");
var (monsterCatalog, monstersById) = Config.BuildMonsterCatalog(monstersConfig);
var spellsById = Config.BuildSpellCatalog(spellsConfig);
Config.ValidateMonsterSpellReferences(monstersById, spellsById);
var itemsConfig = await Config.LoadItemsConfig();
var itemsById = Config.BuildItemCatalog(itemsConfig);
// Phase 2-3: monster drop tables are data too (Config/DropTables.json); every reference is checked before any world starts.
var dropTablesConfig = await Config.LoadDropTablesConfig();
var dropTablesById = Config.BuildDropTableCatalog(dropTablesConfig);
Config.ValidateMonsterDropReferences(monstersById, dropTablesById, itemsById);
var monsterDropsByMonsterId = Config.ResolveMonsterDrops(monstersById, dropTablesById);
Console.WriteLine(
    $"[Server] Monster drops: {dropTablesById.Count} tables, {monsterDropsByMonsterId.Count} monsters with loot, rate x{settings.ResolveMonsterDropRate():0.##}.");
var npcsConfig = await Config.LoadNpcsConfig();
var npcsById = Config.BuildNpcCatalog(npcsConfig);
// Phase 3-1: NPC shops are data too (Config/Shops.json); prices, NPC bindings and item ids are checked before any world starts.
var shopsConfig = await Config.LoadShopsConfig();
var shopCatalog = Config.BuildShopCatalog(shopsConfig, itemsById, npcsById);
Console.WriteLine(
    $"[Server] NPC shops: {shopCatalog.ShopsById.Count} shop(s), {shopCatalog.RowsByShopAndItem.Count} priced row(s), {shopCatalog.ShopsByNpcCatalogId.Count} NPC(s) behind a counter.");
var mapsDirectory = Path.Combine(Directory.GetCurrentDirectory(), "Config", "maps");
var charsDirectory = ResolveDirectory(settings.ResolveCharactersDirectory());
// Phase 1-1: the account store exists and its schema is applied on every boot.
var authServices = await AuthBootstrap.StartAsync(settings);
Console.WriteLine(
    $"[Server] Account store ready: '{authServices.DatabasePath}' (schema v{authServices.SchemaVersion}).");
// Phase 1-2: the character table comes up in the same file (schema v2) and every existing Chars.dev save is preserved as
// an unclaimed character. Phase 1-3: login now issues a one-time ticket over HTTP and the WebSocket handshake exchanges
// it for the account + owned character; the SQLite character store is the single source of reads and saves.
var characterServices = await CharacterBootstrap.StartAsync(
    settings,
    charsDirectory,
    log: message => Console.WriteLine($"[Server] {message}"));
var characterMigration = characterServices.Migration;
Console.WriteLine(
    $"[Server] Character store ready: schema v{characterServices.SchemaVersion}, " +
    (characterMigration is null
        ? "legacy character scan not completed."
        : $"legacy saves scanned {characterMigration.ScannedFiles}, newly unclaimed {characterMigration.Migrated}, " +
          $"already registered {characterMigration.AlreadyRegistered}, skipped {characterMigration.Skipped}" +
          (characterMigration.BackupDirectory is null ? " (no backup needed)." : $", backup '{characterMigration.BackupDirectory}'.")));
var authTickets = new AuthTicketStore(
    TimeProvider.System,
    TimeSpan.FromSeconds(settings.ResolveAuthTicketLifetimeSeconds()));
// Read-only JSON-vs-SQLite comparison for operators: reports drift without overwriting either side.
try {
    var characterAudit = await new CharacterStoreAudit(characterServices.Characters).RunAsync(charsDirectory);
    Console.WriteLine($"[Server] {characterAudit.ToLogLine()}");
    foreach (var warning in characterAudit.Warnings) {
        Console.WriteLine($"[Server] character store audit warning — {warning}");
    }
} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) {
    Console.WriteLine($"[Server] Character store audit skipped: {ex.Message}");
}
var loginAttempts = new LoginAttemptGuard(TimeProvider.System, settings.ResolveAuthLoginRateLimitPolicy());
var clientIpResolver = new ClientIpResolver(settings.ResolveAuthTrustedProxies());
var webSocketOrigins = WebSocketOriginPolicy.Create(settings.ResolveAuthAllowedOrigins());
var loginTickets = new LoginTicketService(authServices.Auth, authTickets, characterServices.Service, loginAttempts);
Console.WriteLine(
    $"[Server] Login protection: {loginAttempts.Policy.IpMaxRequests} requests/{loginAttempts.Policy.IpWindow.TotalSeconds:0}s per address, " +
    $"lockout after {loginAttempts.Policy.AccountMaxFailures} failures for {loginAttempts.Policy.AccountLockout.TotalSeconds:0}s; " +
    (clientIpResolver.HasTrustedProxies
        ? $"trusted proxies: {string.Join(", ", clientIpResolver.TrustedProxies.Select(p => $"{p.Network}/{p.PrefixLength}"))}."
        : "trusted proxies: none (X-Forwarded-For ignored)."));
Console.WriteLine($"[Server] WebSocket {webSocketOrigins.Describe()}.");
var connectionAuthenticator = new ConnectionAuthenticator(
    authTickets,
    authServices.Accounts,
    characterServices.Service,
    settings.Admin);
// Phase 1-4: client-initiated saves are answered with an ACK carrying the request id, result and stored save version.
var characterSaveCoordinator = new CharacterSaveCoordinator(characterServices.Service, TimeProvider.System);
// Phase 2-4: periodic + event-driven automatic saves share the coordinator's per-character gate and save_version guard.
var autoSavePolicy = AutoSavePolicy.FromConfig(settings.ResolveAutoSave());
var autoSave = new CharacterAutoSaveService(characterSaveCoordinator, autoSavePolicy, TimeProvider.System);
Console.WriteLine(
    $"[Server] Auto-save: " +
    (autoSavePolicy.Enabled
        ? $"enabled (interval {autoSavePolicy.Interval.TotalSeconds:0}s, event debounce {autoSavePolicy.EventDebounce.TotalMilliseconds:0}ms, max delay {autoSavePolicy.EventMaxDelay.TotalMilliseconds:0}ms, retries {autoSavePolicy.MaxRetries}, backoff {autoSavePolicy.RetryBaseDelay.TotalMilliseconds:0}-{autoSavePolicy.RetryMaxDelay.TotalMilliseconds:0}ms)."
        : "disabled (manual, logout, disconnect and shutdown saves still run)."));
Console.WriteLine($"[Server] Login tickets: single-use, {AuthTicketStore.TicketEntropyBits}-bit, lifetime {authTickets.Lifetime.TotalSeconds:0}s, in-memory only.");
var bindHost = settings.ResolveBindHost();
if (!settings.BindsToLoopbackOnly) {
    Console.WriteLine(
        $"[Server] WARNING: bindHost '{bindHost}' exposes the development server beyond this machine. " +
        "Login credentials and tickets travel over plain HTTP; put TLS in front of a non-loopback deployment.");
}
Console.WriteLine($"[Server] Listening on http://{bindHost}:{settings.Port}; characters in SQLite '{authServices.DatabasePath}', legacy JSON in '{charsDirectory}'.");
foreach (var gw in gameWorlds) {
    Config.ValidateGameWorldDwellAreas(gw, monstersById);
    WarnOnUnrewardingDwellMonsters(gw, monstersById);
    Config.ValidateGameWorldNpcPlacements(gw, npcsById);
    Config.ValidateGameWorldNpcNotOnTeleportCells(gw);
    var teleportLocs = ResolveTeleportLocs(gw, gameWorldsById);
    var occupancyTracker = Map.LoadOccupancy(
        mapsDirectory,
        gw.Map,
        teleportLocs.SelectMany(teleportLoc => teleportLoc.Locs));
    Config.ValidateGameWorldNpcBounds(gw, occupancyTracker);
    var world = worldRegistry.RegisterGameWorld(
        gw.Id,
        gw.Map,
        gw.Music,
        occupancyTracker,
        monsterCatalog,
        monstersById,
        spellsById,
        itemsById,
        npcsById,
        gw.DwellAreas,
        teleportLocs,
        gw.Npcs,
        gw.WorkerThread,
        monsterDropsByMonsterId,
        shops: shopCatalog);
    Console.WriteLine($"[Server] Loaded game world '{gw.Id}' ({gw.Name}): map {gw.Map}, size {occupancyTracker.SizeX}x{occupancyTracker.SizeY}, {occupancyTracker.OccupiedCount} blocked cells, worker thread {world.WorkerThreadId}");
}
var globalWorld = worldRegistry.RegisterGlobalWorld(new GlobalWorld("global", settings), settings.Threads.GlobalWorldWorkerThread);
Console.WriteLine($"[Server] Loaded global world 'global': worker thread {globalWorld.WorkerThreadId}");

ValueTask RouteClientPacketAsync(PlayerSession session, ClientMessage clientMessage, CancellationToken cancellationToken) {
    if (GlobalPacketRouting.ShouldRouteToGlobalWorld(clientMessage)) {
        return worldRegistry.RouteGlobalMessageAsync(
            new GlobalClientPacketMessage(session.SessionId, clientMessage),
            cancellationToken);
    }

    return worldRegistry.RouteGameWorldMessageAsync(
        GetCurrentGameWorldId(session),
        new ClientPacketMessage(session.SessionId, clientMessage),
        cancellationToken);
}

using var disconnectedPlayerCleanupCts = CancellationTokenSource.CreateLinkedTokenSource(appLifetime.ApplicationStopping);
using var worldTransferCts = CancellationTokenSource.CreateLinkedTokenSource(appLifetime.ApplicationStopping);
using var autoSaveCts = CancellationTokenSource.CreateLinkedTokenSource(appLifetime.ApplicationStopping);
var worldTransferRequests = Channel.CreateUnbounded<WorldTransferRequest>(new UnboundedChannelOptions {
    SingleReader = true,
    SingleWriter = false,
});
var disconnectedPlayerCleanupTask = RunDisconnectedPlayerCleanupLoopAsync(
    worldRegistry,
    sessionsByNetworkId,
    sessionsByServerId,
    disconnectedPlayerCleanupCts.Token);
var worldTransferTask = RunWorldTransferLoopAsync(
    worldRegistry,
    sessionsByServerId,
    worldTransferRequests.Reader,
    characterSaveCoordinator,
    autoSave,
    worldTransferCts.Token);
var autoSaveTask = RunAutoSaveLoopAsync(
    worldRegistry,
    sessionsByServerId,
    autoSave,
    TimeSpan.FromMilliseconds(Math.Max(50, settings.ResolveAutoSave().TickIntervalMs)),
    autoSaveCts.Token);
app.Lifetime.ApplicationStopping.Register(() => {
    // Stop scheduling new auto-saves first; an in-flight save finishes under the per-character gate, which the
    // shutdown flush below also takes, so the two are serialized instead of racing the same row.
    autoSaveCts.Cancel();
    // Persist before disposing the registry: workers stop processing mailboxes on dispose, so WebSocket
    // teardown can no longer route SavePlayerStateRequestMessage and would skip saves on CTRL+C / SIGTERM.
    try {
        // Run persistence on the thread pool so we await async work without sync-over-async on the host
        // stopping callback (avoids SynchronizationContext deadlocks).
        Task.Run(() => PersistAllPlayerStatesOnShutdownAsync(worldRegistry, sessionsByServerId, characterSaveCoordinator, autoSave))
            .GetAwaiter()
            .GetResult();
    } catch (Exception ex) {
        Console.Error.WriteLine($"[Server] Error persisting player state during shutdown: {ex}");
    }
    disconnectedPlayerCleanupCts.Cancel();
    worldTransferCts.Cancel();
    worldRegistry.Dispose();
    gcMonitor?.Dispose();
});

app.UseWebSockets();
AuthHttpEndpoints.UseAuthCors(app);
AuthHttpEndpoints.MapAuthEndpoints(app, loginTickets, clientIpResolver);

// Per-connection state machine: authenticate → route binary ClientMessage to GameWorld; teardown notifies world and drains send queue.
#pragma warning disable ASP0016 // async handler returns Task; analyzer misreads the delegate return type
app.Map("/ws", async context => {
    if (!context.WebSockets.IsWebSocketRequest) {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        await context.Response.WriteAsync("Expected a WebSocket request.");
        return;
    }

    // Origin check: a page on a site the operator did not list may not open the game socket.
    var origin = context.Request.Headers.Origin.ToString();
    if (webSocketOrigins.Evaluate(origin) != OriginDecision.Allowed) {
        Console.WriteLine($"[Server] WebSocket handshake refused: origin '{origin}' is not in auth.allowedOrigins.");
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await context.Response.WriteAsync("That origin may not open a game connection.");
        return;
    }

    using var webSocket = await context.WebSockets.AcceptWebSocketAsync();
    Console.WriteLine($"[Server] WebSocket opened from {context.Connection.RemoteIpAddress}:{context.Connection.RemotePort}");

    var currentGameWorldId = settings.InitialMap;
    PlayerSession? authenticatedSession = null;
    var disconnectRequested = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
    using var receiveCts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, appLifetime.ApplicationStopping);
    using var authenticationTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(receiveCts.Token);
    authenticationTimeoutCts.CancelAfter(settings.Ping.Timeout);
    using var sendCts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, appLifetime.ApplicationStopping);
    using var sendLock = new SemaphoreSlim(1, 1);
    var receiveBuffer = ArrayPool<byte>.Shared.Rent(MaxIncomingWebSocketMessageBytes);
    var messageScratch = ArrayPool<byte>.Shared.Rent(MaxIncomingWebSocketMessageBytes);
    var outgoingMessages = Channel.CreateUnbounded<ServerMessage>(new UnboundedChannelOptions {
        SingleReader = true,
        SingleWriter = false,
    });
    var disconnectCloseTask = SendServerDisconnectAsync(webSocket, sendLock, disconnectRequested.Task);
    var sendLoopTask = SendOutgoingMessagesAsync(
        webSocket,
        outgoingMessages.Reader,
        sendLock,
        settings.EnableZeroCopyProtobufTransfer,
        settings.MaxConsecutiveOutboundSendFailures,
        receiveCts,
        sendCts.Token);
    var isConnectedToGameWorld = false;

    void EnqueueOutgoingMessage(ServerMessage responseMessage) {
        outgoingMessages.Writer.TryWrite(responseMessage);
    }

    void RequestDisconnect(string? message) {
        disconnectRequested.TrySetResult(message);
    }

    void RequestWorldChange(WorldTransferDestination destination) {
        if (authenticatedSession is null || string.IsNullOrWhiteSpace(destination.WorldId)) {
            return;
        }

        worldTransferRequests.Writer.TryWrite(
            new WorldTransferRequest(
                authenticatedSession.SessionId,
                destination.WorldId,
                destination.SpawnX,
                destination.SpawnY));
    }

    EnqueueOutgoingMessage(worldsListMessage);
    EnqueueOutgoingMessage(monstersListMessage);

    try {
        while (webSocket.State == WebSocketState.Open) {
            var receiveToken = isConnectedToGameWorld ? receiveCts.Token : authenticationTimeoutCts.Token;
            var (messageType, payload) = await ReceiveMessageAsync(webSocket, receiveBuffer, messageScratch, receiveToken);
            if (messageType == WebSocketMessageType.Close) {
                await SendCloseFrameAsync(
                    WebSocketCloseStatus.NormalClosure,
                    "Closing connection",
                    webSocket,
                    sendLock,
                    receiveCts.Token);
                return;
            }

            if (messageType != WebSocketMessageType.Binary) {
                if (!isConnectedToGameWorld) {
                    RequestDisconnect("Send binary authentication message before sending other traffic.");
                    return;
                }

                continue;
            }

            ClientMessage clientMessage;
            try {
                clientMessage = ClientMessage.Parser.ParseFrom(payload.Span);
            } catch (InvalidProtocolBufferException) {
                RequestDisconnect("Failed to parse client message.");
                return;
            }

            if (!isConnectedToGameWorld) {
                if (clientMessage.PayloadCase != ClientMessage.PayloadOneofCase.AuthenticateRequest) {
                    RequestDisconnect("Authenticate before sending other messages.");
                    return;
                }

                // The handshake trusts only a one-time ticket issued by POST /auth/login and the id of a character
                // that account owns. The old client-supplied id/character name are gone from the protocol.
                var authRequest = clientMessage.AuthenticateRequest;
                var authOutcome = await connectionAuthenticator.AuthenticateAsync(
                    authRequest.Ticket,
                    authRequest.CharacterId,
                    receiveCts.Token);
                if (!authOutcome.Succeeded) {
                    Console.WriteLine(
                        $"[Server] Authentication rejected from {context.Connection.RemoteIpAddress}: " +
                        $"{authOutcome.Failure} ({authOutcome.LogDetail}).");
                    RequestDisconnect(authOutcome.Message ?? ConnectionAuthOutcome.TicketRefusedMessage);
                    return;
                }

                var initialGameWorldId = settings.SpawnToRandomMap && gameWorlds.Length > 0
                    ? gameWorlds[Random.Shared.Next(gameWorlds.Length)].Id
                    : settings.InitialMap;
                // The session key is the server-verified character id, never a client-chosen id: one character is one
                // session, and nobody can open or reattach another account's session by spelling an id differently.
                var sessionOpen = SessionAuthenticator.TryOpenSession(
                    authOutcome.CharacterId,
                    authOutcome.CharacterName,
                    initialGameWorldId,
                    webSocket,
                    authOutcome.IsGm,
                    sessionsByNetworkId,
                    sessionsByServerId,
                    DateTimeOffset.UtcNow,
                    context.Connection.RemoteIpAddress,
                    authOutcome.AccountId,
                    authOutcome.CharacterId);
                if (!sessionOpen.Succeeded) {
                    RequestDisconnect(sessionOpen.ErrorMessage);
                    return;
                }

                authenticatedSession = sessionOpen.Session;
                var isReconnect = sessionOpen.IsReconnect;
                // A new connection starts its save-request ordering counter at 1 again.
                characterSaveCoordinator.ResetSessionSequence(authOutcome.CharacterId);

                var session = authenticatedSession ?? throw new InvalidOperationException("Authenticated session was not created.");
                PlayerPersistenceState? loadedPlayerState = null;
                if (!isReconnect) {
                    // State comes from the SQLite character row the account owns (loaded inside the authenticator); the
                    // legacy JSON save directory is no longer read on login.
                    loadedPlayerState = authOutcome.State;
                    if (loadedPlayerState is not null) {
                        var (resolvedGameWorldId, resolvedPlayerState) = ResolveLoadedPlayerJoin(
                            loadedPlayerState,
                            worldRegistry,
                            gameWorldsById,
                            initialGameWorldId);
                        loadedPlayerState = resolvedPlayerState;
                        lock (session.SyncRoot) {
                            session.CurrentGameWorldId = resolvedGameWorldId;
                        }
                    }
                }

                currentGameWorldId = session.CurrentGameWorldId;
                lock (session.SyncRoot) {
                    session.SendMessage = EnqueueOutgoingMessage;
                    session.RequestDisconnect = RequestDisconnect;
                    session.RequestWorldChange = RequestWorldChange;
                }
                // The dirty callback is bound to the verified character id once; the world invokes it from its worker
                // thread when experience, loot or HP/MP change so the auto-save loop saves after a short debounce.
                var dirtyCharacterId = authOutcome.CharacterId;
                Action<Guid> stateDirtyNotification = _ => autoSave.MarkDirty(dirtyCharacterId);
                GameWorldMessage gameWorldMessage = isReconnect
                    ? new PlayerReconnectedMessage(session.SessionId, EnqueueOutgoingMessage, RequestDisconnect, RequestWorldChange, session.CharacterName, session.IsGm)
                    : new PlayerConnectedMessage(
                        session.SessionId,
                        EnqueueOutgoingMessage,
                        RequestDisconnect,
                        RequestWorldChange,
                        loadedPlayerState,
                        session.CharacterName,
                        CreateInterruptLogoutDueToCombat(session),
                        session.IsGm,
                        stateDirtyNotification);
                GlobalWorldMessage globalWorldMessage = isReconnect
                    ? new GlobalPlayerReconnectedMessage(session.SessionId, EnqueueOutgoingMessage, session.CharacterName)
                    : new GlobalPlayerConnectedMessage(session.SessionId, EnqueueOutgoingMessage, session.CharacterName);
                await worldRegistry.RouteGameWorldMessageAsync(currentGameWorldId, gameWorldMessage, receiveCts.Token);
                await worldRegistry.RouteGlobalMessageAsync(globalWorldMessage, receiveCts.Token);
                isConnectedToGameWorld = true;
                continue;
            }

            if (clientMessage.PayloadCase == ClientMessage.PayloadOneofCase.AuthenticateRequest) {
                RequestDisconnect("Authenticate may only be sent once per connection.");
                return;
            }

            if (clientMessage.PayloadCase == ClientMessage.PayloadOneofCase.LogoutRequest) {
                var waitSeconds = settings.LogoutTime;
                var logoutAllowedAt = waitSeconds > 0
                    ? DateTimeOffset.UtcNow.AddSeconds(waitSeconds).AddMilliseconds(-500)
                    : DateTimeOffset.UtcNow;
                lock (authenticatedSession!.SyncRoot) {
                    authenticatedSession.LogoutAllowedAtUtc = logoutAllowedAt;
                }
                EnqueueOutgoingMessage(new ServerMessage { LogoutResponse = new LogoutResponse { Wait = waitSeconds } });
                continue;
            }

            if (clientMessage.PayloadCase == ClientMessage.PayloadOneofCase.LogoutCancelledRequest) {
                lock (authenticatedSession!.SyncRoot) {
                    authenticatedSession.LogoutAllowedAtUtc = null;
                }
                continue;
            }

            if (clientMessage.PayloadCase == ClientMessage.PayloadOneofCase.SaveCharacterRequest) {
                // The save always targets the account and character proven at the handshake, never ids from the packet.
                long saveAccountId;
                string saveCharacterId;
                Guid saveSessionId;
                string saveWorldId;
                lock (authenticatedSession!.SyncRoot) {
                    saveAccountId = authenticatedSession.AccountId;
                    saveCharacterId = authenticatedSession.CharacterId;
                    saveSessionId = authenticatedSession.SessionId;
                    saveWorldId = authenticatedSession.CurrentGameWorldId;
                }

                // The save itself is not cancelled by a dropped connection: a write that has started completes and is
                // persisted; only the ACK is lost with the socket.
                Func<CancellationToken, Task<PlayerPersistenceState?>> captureForSaveAsync = token =>
                    CapturePlayerPersistenceStateAsync(worldRegistry, saveWorldId, saveSessionId, token);
                // A manual save covers every dirty event recorded before it started; events arriving during the save
                // bump the generation and keep the character dirty for a follow-up auto-save.
                var saveGeneration = autoSave.CurrentGeneration(saveCharacterId);
                var saveAck = await characterSaveCoordinator.HandleAsync(
                    saveAccountId,
                    saveCharacterId,
                    clientMessage.SaveCharacterRequest,
                    captureForSaveAsync,
                    CancellationToken.None);
                if (saveAck.Success) {
                    autoSave.NoteExternalSave(saveCharacterId, saveGeneration);
                } else {
                    Console.WriteLine(
                        $"[Server] Save request '{saveAck.RequestId}' for character '{saveCharacterId}' refused: {saveAck.Result}.");
                }

                EnqueueOutgoingMessage(new ServerMessage { SaveCharacterAck = saveAck });
                continue;
            }

            currentGameWorldId = GetCurrentGameWorldId(authenticatedSession!);
            await RouteClientPacketAsync(authenticatedSession!, clientMessage, receiveCts.Token);
        }
    } catch (OperationCanceledException) when (!isConnectedToGameWorld &&
        authenticationTimeoutCts.IsCancellationRequested &&
        !receiveCts.IsCancellationRequested) {
        RequestDisconnect("Authentication request not received in time.");
    } catch (OperationCanceledException) {
        // Do not close here; let finally drain the send queue first
    } catch (WebSocketException ex) when (ex.WebSocketErrorCode is WebSocketError.ConnectionClosedPrematurely
        or WebSocketError.InvalidState
        or WebSocketError.Faulted) {
        // Client closed abruptly; treat as normal disconnect, handled in finally
    } catch (WebSocketException ex) {
        Console.Error.WriteLine($"[Server] WebSocket error ({ex.WebSocketErrorCode}): {ex.Message}");
    } catch (IncomingWebSocketMessageTooLargeException) {
        Console.Error.WriteLine($"[Server] WebSocket closed: incoming message exceeded {MaxIncomingWebSocketMessageBytes} bytes.");
    } catch (Exception ex) {
        Console.Error.WriteLine($"[Server] Unexpected error: {ex}");
    } finally {
        if (authenticatedSession is not null) {
            var shouldNotifyWorld = false;
            var sessionRemainsActive = false;
            long authenticatedAccountId = 0;
            var authenticatedCharacterId = string.Empty;
            lock (authenticatedSession.SyncRoot) {
                if (ReferenceEquals(authenticatedSession.WebSocket, webSocket)) {
                    authenticatedSession.WebSocket = null;
                    authenticatedSession.SendMessage = null;
                    authenticatedSession.RequestDisconnect = null;
                    authenticatedSession.RequestWorldChange = null;
                    var now = DateTimeOffset.UtcNow;
                    var allowedAt = authenticatedSession.LogoutAllowedAtUtc;
                    if (allowedAt.HasValue && now >= allowedAt.Value) {
                        authenticatedSession.DisconnectDeadlineUtc = now;
                    } else {
                        authenticatedSession.DisconnectDeadlineUtc = now.AddSeconds(settings.Timings.DisconnectTime);
                    }
                    sessionRemainsActive = authenticatedSession.DisconnectDeadlineUtc > now;
                    authenticatedSession.LogoutAllowedAtUtc = null;
                    authenticatedSession.CleanupStarted = false;
                    currentGameWorldId = authenticatedSession.CurrentGameWorldId;
                    authenticatedAccountId = authenticatedSession.AccountId;
                    authenticatedCharacterId = authenticatedSession.CharacterId;
                    shouldNotifyWorld = true;
                }
            }

            if (shouldNotifyWorld) {
                try {
                    await worldRegistry.RouteGameWorldMessageAsync(
                        currentGameWorldId,
                        new PlayerDisconnectedMessage(authenticatedSession.SessionId, sessionRemainsActive),
                        CancellationToken.None);
                    await worldRegistry.RouteGlobalMessageAsync(
                        new GlobalPlayerDisconnectedMessage(authenticatedSession.SessionId, sessionRemainsActive),
                        CancellationToken.None);
                    await PersistSessionStateAsync(
                        characterSaveCoordinator,
                        autoSave,
                        authenticatedAccountId,
                        authenticatedCharacterId,
                        authenticatedSession.SessionId,
                        token => CapturePlayerPersistenceStateAsync(worldRegistry, currentGameWorldId, authenticatedSession.SessionId, token),
                        "disconnect");
                } catch (Exception exception) when (exception is ObjectDisposedException or KeyNotFoundException) {
                } catch (Exception ex) {
                    Console.Error.WriteLine($"[Server] Failed to persist player '{authenticatedSession.NetworkId}' on disconnect: {ex}");
                }

                // The socket is gone. Drop the per-connection account binding from the session that survives only for
                // the reconnect grace window: coming back requires a freshly issued ticket before acting for the account again.
                // Guard against a reconnect that already reattached a new socket while this save was running: only clear
                // when no new socket owns the session and the binding is still the one this connection set.
                lock (authenticatedSession.SyncRoot) {
                    if (authenticatedSession.WebSocket is null &&
                        authenticatedSession.AccountId == authenticatedAccountId &&
                        authenticatedSession.CharacterId == authenticatedCharacterId) {
                        authenticatedSession.ClearAuthentication();
                    }
                }
            }
        }

        disconnectRequested.TrySetResult(null);
        outgoingMessages.Writer.TryComplete();
        try {
            await sendLoopTask;
        } catch (OperationCanceledException) {
        }
        try {
            await disconnectCloseTask;
        } catch (OperationCanceledException) {
        }

        if (webSocket.State == WebSocketState.Open) {
            await SendCloseFrameAsync(WebSocketCloseStatus.NormalClosure, "Closing connection", webSocket, sendLock, CancellationToken.None);
        }

        Console.WriteLine($"[Server] WebSocket disconnected from {context.Connection.RemoteIpAddress}:{context.Connection.RemotePort}");
        ArrayPool<byte>.Shared.Return(messageScratch);
        ArrayPool<byte>.Shared.Return(receiveBuffer);
    }
});
#pragma warning restore ASP0016

await app.RunAsync($"http://{bindHost}:{settings.Port}");
disconnectedPlayerCleanupCts.Cancel();
worldTransferCts.Cancel();
try {
    await disconnectedPlayerCleanupTask;
} catch (OperationCanceledException) {
}
try {
    await worldTransferTask;
} catch (OperationCanceledException) {
}
try {
    await autoSaveTask;
} catch (OperationCanceledException) {
}
gcMonitor?.Dispose();


static string ResolveDirectory(string configuredPath) {
    return Path.IsPathRooted(configuredPath)
        ? Path.GetFullPath(configuredPath)
        : Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), configuredPath));
}

/// <summary>
/// Phase 2-1: a monster placed in a dwell area that rewards no experience is almost always a missing <c>exp</c> in
/// <c>Monsters.json</c>, so say so at startup instead of letting the gap pass silently.
/// </summary>
static void WarnOnUnrewardingDwellMonsters(GameWorldConfig gameWorld, IReadOnlyDictionary<int, MonsterConfig> monstersById) {
    if (gameWorld.DwellAreas is not { Length: > 0 } dwellAreas) {
        return;
    }

    var reported = new HashSet<string>(StringComparer.Ordinal);
    foreach (var dwell in dwellAreas) {
        if (!monstersById.TryGetValue(dwell.MonsterId, out var monster) || monster.Exp is int exp && exp > 0) {
            continue;
        }

        if (reported.Add(monster.Sprite)) {
            Console.WriteLine(
                $"[Server] Warning: monster '{monster.Name}' (id {monster.Id}) is placed in world '{gameWorld.Id}' but its " +
                "experience reward is 0; set exp in Monsters.json if it should reward kills.");
        }
    }
}

static GameWorldTeleportSet[] ResolveTeleportLocs(
    GameWorldConfig gameWorld,
    IReadOnlyDictionary<string, GameWorldConfig> gameWorldsById) {
    var configuredTeleportLocs = gameWorld.TeleportLocs;
    if (configuredTeleportLocs is null || configuredTeleportLocs.Length == 0) {
        return Array.Empty<GameWorldTeleportSet>();
    }

    var resolvedTeleportLocs = new GameWorldTeleportSet[configuredTeleportLocs.Length];
    for (var index = 0; index < configuredTeleportLocs.Length; index++) {
        var teleportLoc = configuredTeleportLocs[index];
        if (!gameWorldsById.TryGetValue(teleportLoc.Target.WorldId, out var targetWorld)) {
            throw new InvalidOperationException(
                $"Game world '{gameWorld.Id}' references unknown teleport target world '{teleportLoc.Target.WorldId}'.");
        }

        resolvedTeleportLocs[index] = new GameWorldTeleportSet(
            teleportLoc.Locs,
            new GameWorldTeleportTarget(
                teleportLoc.Target.WorldId,
                targetWorld.Map,
                teleportLoc.Target.Loc));
    }

    return resolvedTeleportLocs;
}

static string GetCurrentGameWorldId(PlayerSession session) {
    lock (session.SyncRoot) {
        return session.CurrentGameWorldId;
    }
}

/// <summary>
/// Persists one session's server-authoritative state through the shared <see cref="CharacterSaveCoordinator"/> gate
/// (disconnect flush, world transfer, shutdown flush). The account and character ids are the ones the authenticated
/// session carried — never anything from a client packet. A save that fails is logged with its reason and the
/// auto-save tracker is not told it succeeded, so the character stays dirty for a retry.
/// </summary>
static async Task<bool> PersistSessionStateAsync(
    CharacterSaveCoordinator coordinator,
    CharacterAutoSaveService autoSave,
    long accountId,
    string characterId,
    Guid sessionId,
    Func<CancellationToken, Task<PlayerPersistenceState?>> captureState,
    string reason) {
    if (accountId <= 0 || string.IsNullOrEmpty(characterId)) {
        Console.Error.WriteLine($"[Server] Refused to save session '{sessionId}' ({reason}): no authenticated account/character on the session.");
        return false;
    }

    var generation = autoSave.CurrentGeneration(characterId);
    try {
        var outcome = await coordinator.SaveAuthoritativeAsync(accountId, characterId, captureState, CancellationToken.None);
        if (outcome.Succeeded) {
            autoSave.NoteExternalSave(characterId, generation);
            return true;
        }

        Console.Error.WriteLine(
            $"[Server] Failed to save character '{characterId}' for account {accountId} (session '{sessionId}', {reason}): " +
            $"{outcome.Result} — {outcome.Message}");
        return false;
    } catch (Exception ex) {
        Console.Error.WriteLine(
            $"[Server] Failed to save character '{characterId}' for account {accountId} (session '{sessionId}', {reason}): {ex}");
        return false;
    }
}

static (string WorldId, PlayerPersistenceState State) ResolveLoadedPlayerJoin(
    PlayerPersistenceState loadedState,
    WorldRegistry worldRegistry,
    IReadOnlyDictionary<string, GameWorldConfig> gameWorldsById,
    string defaultWorldId) {
    ArgumentNullException.ThrowIfNull(loadedState);
    const string requestedFallbackWorldId = "aresden";

    if (gameWorldsById.ContainsKey(loadedState.GameWorldId) &&
        worldRegistry.TryGetGameWorld(loadedState.GameWorldId, out var loadedWorld) &&
        loadedWorld is not null) {
        return (loadedState.GameWorldId, loadedState);
    }

    if (gameWorldsById.TryGetValue(requestedFallbackWorldId, out var fallbackGameWorld) &&
        worldRegistry.TryGetGameWorld(requestedFallbackWorldId, out var fallbackWorld) &&
        fallbackWorld is not null) {
        var center = fallbackWorld.GetCenterSpawnHint();
        return (requestedFallbackWorldId, loadedState with {
            GameWorldId = fallbackGameWorld.Id,
            X = center.X,
            Y = center.Y,
        });
    }

    Console.Error.WriteLine(
        $"[Server] Saved world '{loadedState.GameWorldId}' was not found and fallback world '{requestedFallbackWorldId}' is unavailable. Using defaults.");
    if (gameWorldsById.TryGetValue(defaultWorldId, out var defaultGameWorld) &&
        worldRegistry.TryGetGameWorld(defaultWorldId, out var defaultWorld) &&
        defaultWorld is not null) {
        var center = defaultWorld.GetCenterSpawnHint();
        return (defaultWorldId, loadedState with {
            GameWorldId = defaultGameWorld.Id,
            X = center.X,
            Y = center.Y,
        });
    }

    return (defaultWorldId, loadedState);
}

static async Task<PlayerPersistenceState?> CapturePlayerPersistenceStateAsync(
    WorldRegistry worldRegistry,
    string gameWorldId,
    Guid sessionId,
    CancellationToken cancellationToken) {
    var completion = new TaskCompletionSource<PlayerPersistenceState?>(TaskCreationOptions.RunContinuationsAsynchronously);
    await worldRegistry.RouteGameWorldMessageAsync(
        gameWorldId,
        new SavePlayerStateRequestMessage(sessionId, completion),
        cancellationToken);
    return await completion.Task.WaitAsync(cancellationToken);
}

/// <summary>
/// Snapshots every known session while <see cref="WorldRegistry"/> is still processing mailboxes,
/// so orderly server shutdown (e.g. CTRL+C or SIGTERM) does not drop in-memory progress when websockets tear down after
/// dispose (Phase 2-4 graceful shutdown flush). Each save goes through the shared per-character gate, so it cannot race
/// an auto-save that was already in flight.
/// </summary>
static async Task PersistAllPlayerStatesOnShutdownAsync(
    WorldRegistry worldRegistry,
    ConcurrentDictionary<Guid, PlayerSession> sessionsByServerId,
    CharacterSaveCoordinator coordinator,
    CharacterAutoSaveService autoSave) {
    var saved = 0;
    var failed = 0;
    foreach (var session in sessionsByServerId.Values.ToArray()) {
        string worldId;
        Guid sessionId;
        long accountId;
        string characterId;
        lock (session.SyncRoot) {
            worldId = session.CurrentGameWorldId;
            sessionId = session.SessionId;
            accountId = session.AccountId;
            characterId = session.CharacterId;
        }

        if (accountId <= 0 || string.IsNullOrEmpty(characterId)) {
            continue;
        }

        try {
            var capturedSessionId = sessionId;
            var ok = await PersistSessionStateAsync(
                coordinator,
                autoSave,
                accountId,
                characterId,
                sessionId,
                token => CapturePlayerPersistenceStateAsync(worldRegistry, worldId, capturedSessionId, token),
                "shutdown").ConfigureAwait(false);
            if (ok) {
                saved++;
            } else {
                failed++;
            }
        } catch (Exception exception) when (exception is ObjectDisposedException or KeyNotFoundException) {
        } catch (Exception ex) {
            failed++;
            Console.Error.WriteLine($"[Server] Failed to persist character '{characterId}' on shutdown: {ex}");
        }
    }

    Console.WriteLine($"[Server] Shutdown flush: {saved} character(s) saved, {failed} failed.");
}

/// <summary>
/// Phase 2-4 auto-save loop: every <paramref name="tickInterval"/> asks the tracker whether each live authenticated
/// session is due (event debounce, periodic interval or retry backoff) and saves the world-authoritative snapshot through
/// the shared per-character gate. A failed save is logged, left dirty and retried with backoff by the tracker.
/// </summary>
static async Task RunAutoSaveLoopAsync(
    WorldRegistry worldRegistry,
    ConcurrentDictionary<Guid, PlayerSession> sessionsByServerId,
    CharacterAutoSaveService autoSave,
    TimeSpan tickInterval,
    CancellationToken cancellationToken) {
    using var timer = new PeriodicTimer(tickInterval);
    var candidates = new List<AutoSaveCandidate>();
    while (await timer.WaitForNextTickAsync(cancellationToken)) {
        try {
            candidates.Clear();
            foreach (var session in sessionsByServerId.Values.ToArray()) {
                long accountId;
                string characterId;
                string worldId;
                Guid sessionId;
                lock (session.SyncRoot) {
                    accountId = session.AccountId;
                    characterId = session.CharacterId;
                    worldId = session.CurrentGameWorldId;
                    sessionId = session.SessionId;
                    if (accountId <= 0 || string.IsNullOrEmpty(characterId) || session.WebSocket is null) {
                        continue;
                    }
                }

                // Cheap pre-filter: only capture state for sessions the tracker already says are due.
                if (autoSave.Decide(characterId).Reason == AutoSaveReason.None) {
                    continue;
                }

                var capturedWorldId = worldId;
                var capturedSessionId = sessionId;
                candidates.Add(new AutoSaveCandidate(
                    accountId,
                    characterId,
                    token => CapturePlayerPersistenceStateAsync(worldRegistry, capturedWorldId, capturedSessionId, token),
                    $"session {capturedSessionId} world '{capturedWorldId}'"));
            }

            if (candidates.Count > 0) {
                await autoSave.ProcessDueAsync(candidates, cancellationToken);
            }
        } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
            throw;
        } catch (Exception ex) {
            Console.Error.WriteLine($"[Server] Error in auto-save loop: {ex}");
        }
    }
}

/// <summary>
/// Periodically removes sessions whose disconnect deadline passed and notifies worlds via <see cref="RemoveDisconnectedPlayerMessage"/>.
/// </summary>
static async Task RunDisconnectedPlayerCleanupLoopAsync(
    WorldRegistry worldRegistry,
    ConcurrentDictionary<string, PlayerSession> sessionsByNetworkId,
    ConcurrentDictionary<Guid, PlayerSession> sessionsByServerId,
    CancellationToken cancellationToken) {
    using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
    while (await timer.WaitForNextTickAsync(cancellationToken)) {
        try {
            var currentTime = DateTimeOffset.UtcNow;
            foreach (var session in sessionsByServerId.Values) {
                var shouldRemovePlayer = false;
                string worldIdForCleanup = string.Empty;
                lock (session.SyncRoot) {
                    if (session.WebSocket is not null ||
                        !session.DisconnectDeadlineUtc.HasValue ||
                        session.DisconnectDeadlineUtc.Value > currentTime ||
                        session.CleanupStarted) {
                        continue;
                    }

                    session.CleanupStarted = true;
                    shouldRemovePlayer = true;
                    worldIdForCleanup = session.CurrentGameWorldId;
                    session.ClearAuthentication();
                }

                if (!shouldRemovePlayer) {
                    continue;
                }

                try {
                    await worldRegistry.RouteGameWorldMessageAsync(
                        worldIdForCleanup,
                        new RemoveDisconnectedPlayerMessage(session.SessionId),
                        cancellationToken);
                    await worldRegistry.RouteGlobalMessageAsync(
                        new GlobalRemoveDisconnectedPlayerMessage(session.SessionId),
                        cancellationToken);
                } catch (Exception exception) when (exception is ObjectDisposedException or KeyNotFoundException) {
                } catch (Exception ex) {
                    Console.Error.WriteLine($"[Server] Error routing remove-disconnected for session '{session.SessionId}': {ex}");
                }

                sessionsByServerId.TryRemove(session.SessionId, out _);
                sessionsByNetworkId.TryRemove(session.NetworkId, out _);
            }
        } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
            throw;
        } catch (Exception ex) {
            Console.Error.WriteLine($"[Server] Error in disconnected player cleanup loop: {ex}");
        }
    }
}

/// <summary>
/// Serializes cross-world moves: remove player from source world, capture transferable state, join target world on the same connection callbacks.
/// </summary>
static async Task RunWorldTransferLoopAsync(
    WorldRegistry worldRegistry,
    ConcurrentDictionary<Guid, PlayerSession> sessionsByServerId,
    ChannelReader<WorldTransferRequest> worldTransferRequests,
    CharacterSaveCoordinator characterSaveCoordinator,
    CharacterAutoSaveService autoSave,
    CancellationToken cancellationToken) {
    await foreach (var request in worldTransferRequests.ReadAllAsync(cancellationToken)) {
        PlayerSession? session = null;
        try {
            if (!sessionsByServerId.TryGetValue(request.SessionId, out session)) {
                continue;
            }

            string sourceWorldId;
            Action<ServerMessage>? sendMessage;
            Action<string?>? requestDisconnect;
            Action<WorldTransferDestination>? requestWorldChange;
            bool sessionIsGm;
            long accountId;
            string characterId;
            lock (session.SyncRoot) {
                if (session.IsWorldTransferPending ||
                    string.Equals(session.CurrentGameWorldId, request.TargetWorldId, StringComparison.Ordinal) ||
                    session.SendMessage is null ||
                    session.RequestDisconnect is null ||
                    session.RequestWorldChange is null ||
                    session.WebSocket is null) {
                    continue;
                }

                sourceWorldId = session.CurrentGameWorldId;
                sendMessage = session.SendMessage;
                requestDisconnect = session.RequestDisconnect;
                requestWorldChange = session.RequestWorldChange;
                sessionIsGm = session.IsGm;
                accountId = session.AccountId;
                characterId = session.CharacterId;
                session.IsWorldTransferPending = true;
            }

            if (!worldRegistry.TryGetGameWorld(request.TargetWorldId, out _)) {
                sendMessage!(new ServerMessage {
                    SendMessage = new SendMessage {
                        Message = $"World '{request.TargetWorldId}' was not found.",
                    },
                });
                lock (session.SyncRoot) {
                    session.IsWorldTransferPending = false;
                }
                continue;
            }

            var transferCompletion = new TaskCompletionSource<TransferredPlayerState?>(TaskCreationOptions.RunContinuationsAsynchronously);
            try {
                await worldRegistry.RouteGameWorldMessageAsync(
                    sourceWorldId,
                    new TransferPlayerOutMessage(request.SessionId, request.TargetWorldId, transferCompletion),
                    cancellationToken);

                var transferState = await transferCompletion.Task.WaitAsync(cancellationToken);
                if (transferState is null) {
                    continue;
                }

                lock (session.SyncRoot) {
                    session.CurrentGameWorldId = request.TargetWorldId;
                }

                var dirtyCharacterId = characterId;
                await worldRegistry.RouteGameWorldMessageAsync(
                    request.TargetWorldId,
                    new TransferPlayerInMessage(
                        transferState,
                        request.SpawnX,
                        request.SpawnY,
                        sendMessage!,
                        requestDisconnect!,
                        requestWorldChange!,
                        CreateInterruptLogoutDueToCombat(session),
                        sessionIsGm,
                        _ => autoSave.MarkDirty(dirtyCharacterId)),
                    cancellationToken);
                if (accountId > 0 && !string.IsNullOrEmpty(characterId)) {
                    var persistedCharacterId = characterId;
                    var persistedAccountId = accountId;
                    var persistedSessionId = request.SessionId;
                    var persistedWorldId = request.TargetWorldId;
                    await PersistSessionStateAsync(
                        characterSaveCoordinator,
                        autoSave,
                        persistedAccountId,
                        persistedCharacterId,
                        persistedSessionId,
                        token => CapturePlayerPersistenceStateAsync(worldRegistry, persistedWorldId, persistedSessionId, token),
                        "world-transfer");
                }
            } catch (Exception ex) when (ex is not OperationCanceledException) {
                Console.Error.WriteLine($"[Server] Failed to transfer player '{request.SessionId}' to world '{request.TargetWorldId}': {ex}");
            } finally {
                lock (session.SyncRoot) {
                    session.IsWorldTransferPending = false;
                }
            }
        } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
            throw;
        } catch (Exception ex) {
            Console.Error.WriteLine($"[Server] Unexpected error in world transfer loop for session '{request.SessionId}': {ex}");
            if (session is not null) {
                lock (session.SyncRoot) {
                    session.IsWorldTransferPending = false;
                }
            }
        }
    }
}

/// <summary>Clears <see cref="PlayerSession.LogoutAllowedAtUtc"/> and notifies the client when combat cancels a pending logout.</summary>
/// <remarks>
/// Uses <see cref="PlayerSession.SendMessage"/> at invoke time (not a captured enqueue delegate) so reconnect
/// replaces the socket while <see cref="GameWorldPlayer"/> still uses the same interrupt callback from first join.
/// </remarks>
static Action CreateInterruptLogoutDueToCombat(PlayerSession session) {
    ArgumentNullException.ThrowIfNull(session);
    return () => {
        Action<ServerMessage>? send;
        lock (session.SyncRoot) {
            if (!session.LogoutAllowedAtUtc.HasValue) {
                return;
            }

            session.LogoutAllowedAtUtc = null;
            send = session.SendMessage;
        }

        send?.Invoke(NetworkManager.CreateLogoutCancelled());
    };
}

/// <summary>Accumulates multi-frame WebSocket messages into <paramref name="messageScratch"/> when needed; total size is capped.</summary>
static async Task<(WebSocketMessageType MessageType, ReadOnlyMemory<byte> Payload)> ReceiveMessageAsync(
    WebSocket webSocket,
    byte[] receiveBuffer,
    byte[] messageScratch,
    CancellationToken cancellationToken) {
    if (receiveBuffer.Length < MaxIncomingWebSocketMessageBytes || messageScratch.Length < MaxIncomingWebSocketMessageBytes) {
        throw new InvalidOperationException("Receive buffers must be at least MaxIncomingWebSocketMessageBytes.");
    }

    var assembled = 0;
    while (true) {
        var result = await webSocket.ReceiveAsync(receiveBuffer, cancellationToken);
        if (result.MessageType == WebSocketMessageType.Close) {
            return (result.MessageType, ReadOnlyMemory<byte>.Empty);
        }

        if (result.Count > MaxIncomingWebSocketMessageBytes) {
            throw new IncomingWebSocketMessageTooLargeException();
        }

        if (assembled + result.Count > MaxIncomingWebSocketMessageBytes) {
            throw new IncomingWebSocketMessageTooLargeException();
        }

        if (result.EndOfMessage && assembled == 0) {
            return (result.MessageType, receiveBuffer.AsMemory(0, result.Count));
        }

        receiveBuffer.AsSpan(0, result.Count).CopyTo(messageScratch.AsSpan(assembled, result.Count));
        assembled += result.Count;
        if (result.EndOfMessage) {
            return (result.MessageType, messageScratch.AsMemory(0, assembled));
        }
    }
}

/// <summary>
/// When protobuf serialization disagrees with <see cref="IMessage.CalculateSize"/>, the send loop logs once and aborts the
/// connection instead of retrying (avoids log-spam from a corrupted or inconsistent in-memory message).
/// </summary>
const string ProtobufEncodeInvariantViolationMessagePrefix = "Protobuf encode invariant violated: ";

static bool IsProtobufEncodeInvariantViolation(Exception ex) =>
    ex is InvalidOperationException ioe && ioe.Message.StartsWith(ProtobufEncodeInvariantViolationMessagePrefix, StringComparison.Ordinal);

/// <summary>
/// Drains the per-connection outbound channel, encodes protobuf with pooled buffers, and sends under <paramref name="sendLock"/>.
/// </summary>
static async Task SendOutgoingMessagesAsync(
    WebSocket webSocket,
    ChannelReader<ServerMessage> outgoingMessages,
    SemaphoreSlim sendLock,
    bool enableZeroCopyProtobufTransfer,
    int maxConsecutiveSendFailures,
    CancellationTokenSource? abortConnectionOnSendCircuitBreaker,
    CancellationToken cancellationToken) {
    var consecutiveSendFailures = 0;
    while (await outgoingMessages.WaitToReadAsync(cancellationToken)) {
        while (outgoingMessages.TryRead(out var message)) {
            if (webSocket.State != WebSocketState.Open) {
                return;
            }

            try {
                var payloadSize = message.CalculateSize();
                byte[]? rentedPayload = null;
                try {
                    ReadOnlyMemory<byte> payloadMemory;
                    if (payloadSize == 0) {
                        payloadMemory = ReadOnlyMemory<byte>.Empty;
                    } else {
                        rentedPayload = ArrayPool<byte>.Shared.Rent(payloadSize);
                        if (enableZeroCopyProtobufTransfer) {
                            // Span write produces less garbage than MemoryStream + CodedOutputStream, but in benchmarks
                            // throughput is lower than the stream-based encoder. But this setting can reduce the overall ping latency due to needing less garbage collections.
                            try {
                                message.WriteTo(rentedPayload.AsSpan(0, payloadSize));
                            } catch (InvalidOperationException ex) {
                                throw new InvalidOperationException(
                                    $"{ProtobufEncodeInvariantViolationMessagePrefix}zero-copy write failed (CalculateSize was {payloadSize}).",
                                    ex);
                            }
                            payloadMemory = rentedPayload.AsMemory(0, payloadSize);
                        } else {
                            // This approach actually produces more garbage and increases Gen0 GC collections and occasional 3 digit Gen2 GC pauses,
                            // but in stress testing, this approach has slightly higher throughput (Gen0 GCs are very fast).
                            using var payloadStream = new MemoryStream(rentedPayload, 0, payloadSize, writable: true, publiclyVisible: true);
                            using (var codedOutput = new CodedOutputStream(payloadStream, leaveOpen: true)) {
                                message.WriteTo(codedOutput);
                                codedOutput.Flush();
                            }

                            if (payloadStream.Position != payloadSize) {
                                throw new InvalidOperationException(
                                    $"{ProtobufEncodeInvariantViolationMessagePrefix}encoded length {payloadStream.Position} does not match CalculateSize {payloadSize}.");
                            }

                            payloadMemory = rentedPayload.AsMemory(0, payloadSize);
                        }
                    }

                    await sendLock.WaitAsync(cancellationToken);
                    try {
                        if (webSocket.State != WebSocketState.Open) {
                            return;
                        }

                        await webSocket.SendAsync(
                            payloadMemory,
                            WebSocketMessageType.Binary,
                            true,
                            cancellationToken);
                    } finally {
                        sendLock.Release();
                    }
                } finally {
                    if (rentedPayload is not null) {
                        ArrayPool<byte>.Shared.Return(rentedPayload);
                    }
                }

                consecutiveSendFailures = 0;
            } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
                throw;
            } catch (Exception ex) when (IsProtobufEncodeInvariantViolation(ex)) {
                Console.Error.WriteLine($"[Server] Fatal protobuf encode error; closing connection: {ex}");
                abortConnectionOnSendCircuitBreaker?.Cancel();
                return;
            } catch (Exception ex) {
                consecutiveSendFailures++;
                Console.Error.WriteLine($"[Server] Error sending outbound message: {ex}");
                if (webSocket.State != WebSocketState.Open) {
                    return;
                }

                if (maxConsecutiveSendFailures > 0 && consecutiveSendFailures >= maxConsecutiveSendFailures) {
                    Console.Error.WriteLine(
                        $"[Server] Outbound send circuit breaker: {consecutiveSendFailures} consecutive failures; aborting connection.");
                    abortConnectionOnSendCircuitBreaker?.Cancel();
                    return;
                }
            }
        }
    }
}

static async Task SendServerDisconnectAsync(
    WebSocket webSocket,
    SemaphoreSlim sendLock,
    Task<string?> disconnectRequestedTask) {
    try {
        var disconnectReason = await disconnectRequestedTask;
        if (string.IsNullOrEmpty(disconnectReason)) {
            return;
        }

        await SendCloseFrameAsync(WebSocketCloseStatus.NormalClosure, disconnectReason, webSocket, sendLock, CancellationToken.None);
    } catch (Exception ex) {
        Console.Error.WriteLine($"[Server] Error sending server-initiated disconnect: {ex}");
    }
}

static async Task SendCloseFrameAsync(
    WebSocketCloseStatus closeStatus,
    string closeDescription,
    WebSocket webSocket,
    SemaphoreSlim sendLock,
    CancellationToken cancellationToken) {
    await sendLock.WaitAsync(cancellationToken);
    try {
        if (webSocket.State == WebSocketState.Open || webSocket.State == WebSocketState.CloseReceived) {
            await webSocket.CloseOutputAsync(closeStatus, closeDescription, cancellationToken);
        }
    } catch (WebSocketException ex) when (ex.WebSocketErrorCode is WebSocketError.ConnectionClosedPrematurely
        or WebSocketError.InvalidState
        or WebSocketError.Faulted) {
    } finally {
        sendLock.Release();
    }
}

/// <summary>Thrown when an assembled inbound WebSocket message exceeds <see cref="MaxIncomingWebSocketMessageBytes"/>.</summary>
sealed class IncomingWebSocketMessageTooLargeException : Exception {
    public IncomingWebSocketMessageTooLargeException() : base("Incoming WebSocket message exceeds maximum allowed size.") { }
}

/// <summary>
/// Authoritative server-side session: maps client network id to stable <see cref="SessionId"/>, holds the live socket and outbound enqueue delegate,
/// and tracks logout/reconnect/world-transfer coordination guarded by <see cref="SyncRoot"/>.
/// </summary>
public sealed class PlayerSession {
    public PlayerSession(string networkId, Guid sessionId, string currentGameWorldId, WebSocket webSocket, string characterName) {
        NetworkId = networkId;
        SessionId = sessionId;
        CurrentGameWorldId = currentGameWorldId;
        WebSocket = webSocket;
        CharacterName = characterName;
    }

    /// <summary>Per-session lock for fields mutated from the WebSocket loop and background tasks.</summary>
    public object SyncRoot { get; } = new();
    /// <summary>
    /// Server-derived stable identity key of this session, stored in canonical form. Since Phase 1-3 it is the verified
    /// <see cref="CharacterId"/> (never a client-chosen id), so one character is always one session.
    /// </summary>
    public string NetworkId { get; }
    /// <summary>
    /// Account id proven by the one-time ticket at the WebSocket handshake; 0 while the session carries no live
    /// authentication (cleared when its socket closes). Set only by <see cref="SessionAuthenticator.TryOpenSession"/> from a
    /// server-verified <see cref="ConnectionAuthOutcome"/>.
    /// </summary>
    public long AccountId { get; set; }
    /// <summary>
    /// Character row id proven to belong to <see cref="AccountId"/> at the handshake. All character loads and saves carry
    /// this id together with <see cref="AccountId"/>, so another account's row can never be read or written.
    /// </summary>
    public string CharacterId { get; set; } = string.Empty;
    /// <summary>True when the session currently carries a verified account/character binding.</summary>
    public bool IsAuthenticated => AccountId > 0 && CharacterId.Length > 0;
    /// <summary>Display name stored with the character row (never a client-supplied claim).</summary>
    public string CharacterName { get; set; }
    /// <summary>Server-generated id used in world messages and dictionaries.</summary>
    public Guid SessionId { get; }
    /// <summary>Logical world the player is joined to; updated after successful transfer-in.</summary>
    public string CurrentGameWorldId { get; set; }
    /// <summary>
    /// Remote address the session authenticated from, used by <see cref="ReconnectAddressPolicy"/> to refuse a
    /// grace-window reattach from a different network address. Updated on every accepted authenticate/reattach.
    /// </summary>
    public System.Net.IPAddress? RemoteAddress { get; set; }
    /// <summary>
    /// True when this session authenticated for an account holding GM authority (stored role or server-side allowlist).
    /// Written only by <see cref="SessionAuthenticator.TryOpenSession"/> from the server-resolved authority; read under <see cref="SyncRoot"/>.
    /// </summary>
    public bool IsGm { get; set; }
    /// <summary>
    /// Drops the per-connection account binding when the socket that proved it closes. The session object stays in the
    /// reconnect grace window but cannot load or save a character for the account until a fresh ticket is redeemed.
    /// </summary>
    public void ClearAuthentication() {
        AccountId = 0;
        CharacterId = string.Empty;
    }
    /// <summary>Active socket for this session when connected; null while in reconnect grace.</summary>
    public WebSocket? WebSocket { get; set; }
    /// <summary>Enqueues protobuf <see cref="ServerMessage"/> to the connection send loop.</summary>
    public Action<ServerMessage>? SendMessage { get; set; }
    /// <summary>Requests an orderly close with optional reason shown to the client.</summary>
    public Action<string?>? RequestDisconnect { get; set; }
    /// <summary>Queues an asynchronous world change handled by <c>RunWorldTransferLoopAsync</c>.</summary>
    public Action<WorldTransferDestination>? RequestWorldChange { get; set; }
    /// <summary>When set and in the past, session dictionaries may be purged unless still within grace.</summary>
    public DateTimeOffset? DisconnectDeadlineUtc { get; set; }
    /// <summary>Earliest UTC instant logout is allowed; cleared if logout is cancelled.</summary>
    public DateTimeOffset? LogoutAllowedAtUtc { get; set; }
    /// <summary>Prevents double cleanup when the periodic remover has already started for this session.</summary>
    public bool CleanupStarted { get; set; }
    /// <summary>True while a transfer is in flight to avoid overlapping world moves.</summary>
    public bool IsWorldTransferPending { get; set; }
}

/// <summary>Work item for the world-transfer channel: move <see cref="SessionId"/> to <see cref="TargetWorldId"/> and spawn near the authoritative target cell.</summary>
public sealed record WorldTransferRequest(Guid SessionId, string TargetWorldId, int? SpawnX, int? SpawnY);

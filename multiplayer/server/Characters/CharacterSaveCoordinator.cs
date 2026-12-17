using System.Collections.Concurrent;
using Mmorpg.Network;
using Server.World.Game;

namespace Server.Characters;

/// <summary>Limits for client-initiated character saves (Phase 1-4 save ACK protocol).</summary>
/// <param name="MaxRequestsPerWindow">New save requests one character may make inside <paramref name="Window"/>.</param>
/// <param name="Window">Sliding window for the save frequency limit.</param>
/// <param name="MaxRecentRequestIds">How many acknowledged request ids are remembered per character for duplicate detection.</param>
public sealed record CharacterSavePolicy(
    int MaxRequestsPerWindow,
    TimeSpan Window,
    int MaxRecentRequestIds) {
    /// <summary>Default save requests allowed per character per window.</summary>
    public const int DefaultMaxRequestsPerWindow = 10;

    /// <summary>Default window for the save frequency limit.</summary>
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromSeconds(10);

    /// <summary>Default number of remembered request ids per character.</summary>
    public const int DefaultMaxRecentRequestIds = 64;

    /// <summary>Defaults used by the server.</summary>
    public static CharacterSavePolicy Default { get; } = new(
        DefaultMaxRequestsPerWindow,
        DefaultWindow,
        DefaultMaxRecentRequestIds);
}

/// <summary>Result of a server-initiated save (auto-save, disconnect flush, world transfer, shutdown flush).</summary>
/// <param name="Succeeded">True only when the store confirmed the write.</param>
/// <param name="SaveVersion">Stored save version after a success, or the latest known version on a failure.</param>
/// <param name="Result">Machine-readable outcome (Ok, StaleVersion, NotOwned, InvalidState, Failed, …).</param>
/// <param name="Message">Failure text for logs; empty on success.</param>
/// <param name="Attempts">How many capture+write attempts were made (a stale-version conflict is retried with a fresh snapshot).</param>
public sealed record ServerSaveOutcome(bool Succeeded, long SaveVersion, SaveCharacterResult Result, string Message, int Attempts);

/// <summary>
/// Handles the client's <c>SaveCharacterRequest</c> packets: validates the request, stops duplicates and stale versions,
/// limits abnormal save frequency, captures the server-authoritative character state, writes it through
/// <see cref="CharacterService"/>, and returns the ACK that is sent back over the same connection.
/// </summary>
/// <remarks>
/// <para>
/// <b>The account and character are the caller's verified session values, never anything in the packet.</b> The request
/// only carries an idempotency key (<c>request_id</c>), an optional ordering counter and an optional version expectation.
/// </para>
/// <para>
/// <b>Saves for one character are serialized</b> by a per-character gate, so concurrent requests are applied in arrival
/// order and each one gets its own consecutive <c>save_version</c>. The write itself is conditional on the version just
/// read (<see cref="CharacterService.SaveWithVersionAsync"/>), so a save that lands elsewhere (world transfer, disconnect
/// or shutdown snapshot) between the read and the write makes this request answer <c>STALE_VERSION</c> instead of
/// overwriting newer data.
/// </para>
/// <para>
/// <b>Duplicates are idempotent.</b> A repeated <c>request_id</c> returns the cached ACK (same version) without writing
/// again, which lets a client retry safely after a lost response. Only successful ACKs are cached; a retry after a
/// failure is treated as a new request.
/// </para>
/// <para>
/// State is process-local: the version itself lives in SQLite (<c>characters.save_version</c>), so a restart keeps the
/// version history; only the duplicate cache, rate window and sequence watermark reset with the process.
/// </para>
/// </remarks>
public sealed class CharacterSaveCoordinator {
    /// <summary>Longest accepted request id.</summary>
    public const int MaxRequestIdLength = 64;

    private readonly CharacterService characters;
    private readonly TimeProvider clock;
    private readonly CharacterSavePolicy policy;
    private readonly ConcurrentDictionary<string, CharacterGate> gates = new(StringComparer.Ordinal);

    /// <summary>Creates the coordinator.</summary>
    /// <param name="characters">Ownership-checked character service used for the write.</param>
    /// <param name="clock">Clock for rate windows and save timestamps.</param>
    /// <param name="policy">Frequency and dedupe limits; defaults to <see cref="CharacterSavePolicy.Default"/>.</param>
    public CharacterSaveCoordinator(CharacterService characters, TimeProvider? clock = null, CharacterSavePolicy? policy = null) {
        this.characters = characters ?? throw new ArgumentNullException(nameof(characters));
        this.clock = clock ?? TimeProvider.System;
        this.policy = policy ?? CharacterSavePolicy.Default;
        if (this.policy.MaxRequestsPerWindow <= 0 || this.policy.Window <= TimeSpan.Zero) {
            throw new ArgumentOutOfRangeException(nameof(policy), "Save frequency limit and window must be positive.");
        }

        if (this.policy.MaxRecentRequestIds <= 0) {
            throw new ArgumentOutOfRangeException(nameof(policy), "Recent request id cache size must be positive.");
        }
    }

    /// <summary>Limits enforced by this coordinator.</summary>
    public CharacterSavePolicy Policy => policy;

    /// <summary>
    /// Processes one save request for the authenticated <paramref name="accountId"/> / <paramref name="characterId"/>.
    /// </summary>
    /// <param name="accountId">Account proven at the WebSocket handshake; 0 or less means unauthenticated.</param>
    /// <param name="characterId">Character proven at the WebSocket handshake.</param>
    /// <param name="request">Decoded <c>SaveCharacterRequest</c>.</param>
    /// <param name="captureState">Returns the server-authoritative state to persist, or null when it is unavailable.</param>
    /// <param name="cancellationToken">Cancels waiting for the per-character gate; the write itself is not cancelled by a dropped connection.</param>
    public async Task<SaveCharacterAck> HandleAsync(
        long accountId,
        string? characterId,
        SaveCharacterRequest? request,
        Func<CancellationToken, Task<PlayerPersistenceState?>> captureState,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(captureState);

        var requestId = request?.RequestId ?? string.Empty;
        var clientSequence = request?.ClientSequence ?? 0;

        if (accountId <= 0 || !CharacterIds.IsValidId(characterId)) {
            return Failure(requestId, clientSequence, SaveCharacterResult.Unauthenticated, 0, "An authenticated character session is required.");
        }

        if (request is null || !IsValidRequestId(requestId) || clientSequence < 0 || request.ExpectedVersion < 0) {
            return Failure(requestId, clientSequence, SaveCharacterResult.InvalidRequest, 0, "Invalid save request.");
        }

        var gate = gates.GetOrAdd(characterId!, _ => new CharacterGate());
        await gate.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try {
            var now = clock.GetUtcNow();

            // Duplicate request id: answer with the ACK already produced, without touching the store again.
            if (gate.Acknowledged.TryGetValue(requestId, out var cached)) {
                return cached;
            }

            // Abnormal save frequency: count only new requests (duplicates above are free replays).
            gate.Attempts.RemoveAll(timestamp => now - timestamp >= policy.Window);
            if (gate.Attempts.Count >= policy.MaxRequestsPerWindow) {
                return Failure(requestId, clientSequence, SaveCharacterResult.RateLimited, gate.LastKnownVersion, "Saving too often. Please try again shortly.");
            }

            gate.Attempts.Add(now);

            // Out-of-order request from the client: older sequence than one already accepted.
            if (clientSequence > 0 && clientSequence <= gate.LastAcceptedSequence) {
                return Failure(requestId, clientSequence, SaveCharacterResult.StaleVersion, gate.LastKnownVersion, CharacterMessages.StaleVersion);
            }

            var current = await characters.FindAsync(accountId, characterId, CancellationToken.None).ConfigureAwait(false);
            if (current is null) {
                return Failure(requestId, clientSequence, SaveCharacterResult.NotOwned, gate.LastKnownVersion, CharacterMessages.NotOwned);
            }

            gate.LastKnownVersion = current.SaveVersion;

            // Client-side version expectation: an older base version means the client has not seen the latest save yet.
            if (request.ExpectedVersion > 0 && current.SaveVersion != request.ExpectedVersion) {
                return Failure(requestId, clientSequence, SaveCharacterResult.StaleVersion, current.SaveVersion, CharacterMessages.StaleVersion);
            }

            PlayerPersistenceState? captured;
            try {
                // The write is not tied to the request's cancellation token: once a save has started, a dropped
                // connection must not leave it half done. Only waiting for the gate can be cancelled.
                captured = await captureState(CancellationToken.None).ConfigureAwait(false);
            } catch (Exception ex) when (ex is not OperationCanceledException) {
                Console.Error.WriteLine($"[Server] Save request '{requestId}' for character '{characterId}': capture failed: {ex.Message}");
                return Failure(requestId, clientSequence, SaveCharacterResult.Failed, current.SaveVersion, "The character state could not be read.");
            }

            if (captured is null) {
                return Failure(requestId, clientSequence, SaveCharacterResult.Failed, current.SaveVersion, "The character state is not available to save.");
            }

            // Optimistic concurrency: the write only lands if the row is still at the version we just read. An auto-save
            // that ran in between (world transfer, disconnect) wins and this request answers STALE_VERSION.
            var saved = await characters.SaveWithVersionAsync(
                accountId,
                characterId,
                captured,
                current.SaveVersion,
                CancellationToken.None).ConfigureAwait(false);
            if (!saved.Succeeded || saved.Character is null) {
                var failure = saved.Error switch {
                    CharacterSaveError.NotOwned => SaveCharacterResult.NotOwned,
                    CharacterSaveError.InvalidState => SaveCharacterResult.InvalidState,
                    CharacterSaveError.StaleVersion => SaveCharacterResult.StaleVersion,
                    _ => SaveCharacterResult.Failed,
                };
                var reportedVersion = current.SaveVersion;
                if (failure == SaveCharacterResult.StaleVersion) {
                    var latest = await characters.FindAsync(accountId, characterId, CancellationToken.None).ConfigureAwait(false);
                    reportedVersion = latest?.SaveVersion ?? reportedVersion;
                }

                return Failure(requestId, clientSequence, failure, reportedVersion, saved.Message ?? "Save failed.");
            }

            var ack = new SaveCharacterAck {
                RequestId = requestId,
                Success = true,
                SaveVersion = saved.Character.SaveVersion,
                Result = SaveCharacterResult.Ok,
                ClientSequence = clientSequence,
                Message = string.Empty,
            };
            gate.LastKnownVersion = saved.Character.SaveVersion;
            if (clientSequence > 0) {
                gate.LastAcceptedSequence = clientSequence;
            }

            gate.Remember(requestId, ack, policy.MaxRecentRequestIds);
            return ack;
        } finally {
            gate.Semaphore.Release();
        }
    }

    /// <summary>How many times a server-initiated save re-reads and re-captures after a stale-version conflict.</summary>
    public const int MaxAuthoritativeSaveAttempts = 3;

    /// <summary>
    /// Saves the server-authoritative state of one character (Phase 2-4 auto-save, disconnect/world-transfer/shutdown
    /// flush). Unlike <see cref="HandleAsync"/> this is not a client request: there is no request id, dedupe cache or
    /// frequency limit, but it runs under the same per-character gate so client and server saves are strictly
    /// serialized and each write carries the version read inside the gate (optimistic concurrency). If another process
    /// moved the row between the read and the write, the conflict is reported as <c>StaleVersion</c> and the snapshot is
    /// re-captured against the new version instead of overwriting newer data with an older snapshot.
    /// </summary>
    /// <remarks>A failed attempt never updates the cached version and is never reported as a success; the caller
    /// (auto-save loop / shutdown) decides whether to retry.</remarks>
    public async Task<ServerSaveOutcome> SaveAuthoritativeAsync(
        long accountId,
        string? characterId,
        Func<CancellationToken, Task<PlayerPersistenceState?>> captureState,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(captureState);

        if (accountId <= 0 || !CharacterIds.IsValidId(characterId)) {
            return new ServerSaveOutcome(false, 0, SaveCharacterResult.Unauthenticated, "An authenticated character session is required.", 0);
        }

        var gate = gates.GetOrAdd(characterId!, _ => new CharacterGate());
        await gate.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try {
            var lastVersion = gate.LastKnownVersion;
            var lastMessage = string.Empty;
            for (var attempt = 1; attempt <= MaxAuthoritativeSaveAttempts; attempt++) {
                var current = await characters.FindAsync(accountId, characterId, CancellationToken.None).ConfigureAwait(false);
                if (current is null) {
                    return new ServerSaveOutcome(false, lastVersion, SaveCharacterResult.NotOwned, CharacterMessages.NotOwned, attempt);
                }

                gate.LastKnownVersion = current.SaveVersion;
                lastVersion = current.SaveVersion;

                PlayerPersistenceState? captured;
                try {
                    captured = await captureState(CancellationToken.None).ConfigureAwait(false);
                } catch (Exception ex) when (ex is not OperationCanceledException) {
                    Console.Error.WriteLine(
                        $"[Server] Authoritative save for character '{characterId}': capture failed: {ex.Message}");
                    return new ServerSaveOutcome(false, lastVersion, SaveCharacterResult.Failed, "The character state could not be read.", attempt);
                }

                if (captured is null) {
                    return new ServerSaveOutcome(false, lastVersion, SaveCharacterResult.Failed, "The character state is not available to save.", attempt);
                }

                var saved = await characters.SaveWithVersionAsync(
                    accountId,
                    characterId,
                    captured,
                    current.SaveVersion,
                    CancellationToken.None).ConfigureAwait(false);
                if (saved.Succeeded && saved.Character is not null) {
                    gate.LastKnownVersion = saved.Character.SaveVersion;
                    return new ServerSaveOutcome(true, saved.Character.SaveVersion, SaveCharacterResult.Ok, string.Empty, attempt);
                }

                var failure = saved.Error switch {
                    CharacterSaveError.NotOwned => SaveCharacterResult.NotOwned,
                    CharacterSaveError.InvalidState => SaveCharacterResult.InvalidState,
                    CharacterSaveError.StaleVersion => SaveCharacterResult.StaleVersion,
                    _ => SaveCharacterResult.Failed,
                };
                lastMessage = saved.Message ?? "Save failed.";
                if (failure != SaveCharacterResult.StaleVersion) {
                    return new ServerSaveOutcome(false, lastVersion, failure, lastMessage, attempt);
                }

                // Another writer (e.g. a manual save from another connection) moved the row. Re-read the version and
                // capture a fresh snapshot next round rather than writing this now-stale snapshot over newer data.
            }

            return new ServerSaveOutcome(false, lastVersion, SaveCharacterResult.StaleVersion, lastMessage, MaxAuthoritativeSaveAttempts);
        } finally {
            gate.Semaphore.Release();
        }
    }

    /// <summary>
    /// Called when a connection has authenticated for <paramref name="characterId"/>. The client's ordering counter is
    /// per connection, so a reconnecting client starts again at 1; the accepted-sequence watermark is reset for it while
    /// the acknowledged-request cache and the version history stay intact.
    /// </summary>
    public void ResetSessionSequence(string? characterId) {
        if (CharacterIds.IsValidId(characterId) && gates.TryGetValue(characterId!, out var gate)) {
            Interlocked.Exchange(ref gate.LastAcceptedSequence, 0);
        }
    }

    /// <summary>True when <paramref name="requestId"/> is a plausible idempotency key (1..64 letters, digits, '-' or '_').</summary>
    public static bool IsValidRequestId(string? requestId) {
        if (string.IsNullOrEmpty(requestId) || requestId.Length > MaxRequestIdLength) {
            return false;
        }

        foreach (var c in requestId) {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) {
                return false;
            }
        }

        return true;
    }

    private static SaveCharacterAck Failure(string requestId, long clientSequence, SaveCharacterResult result, long saveVersion, string message) =>
        new() {
            RequestId = requestId,
            Success = false,
            SaveVersion = saveVersion,
            Result = result,
            ClientSequence = clientSequence,
            Message = message,
        };

    /// <summary>Per-character serialization gate and bounded history.</summary>
    private sealed class CharacterGate {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public Dictionary<string, SaveCharacterAck> Acknowledged { get; } = new(StringComparer.Ordinal);
        public Queue<string> AcknowledgementOrder { get; } = new();
        public List<DateTimeOffset> Attempts { get; } = new();
        public long LastAcceptedSequence;
        public long LastKnownVersion;

        public void Remember(string requestId, SaveCharacterAck ack, int capacity) {
            if (!Acknowledged.ContainsKey(requestId)) {
                AcknowledgementOrder.Enqueue(requestId);
            }

            Acknowledged[requestId] = ack;
            while (AcknowledgementOrder.Count > capacity) {
                var evicted = AcknowledgementOrder.Dequeue();
                if (!string.Equals(evicted, requestId, StringComparison.Ordinal)) {
                    Acknowledged.Remove(evicted);
                }
            }
        }
    }
}

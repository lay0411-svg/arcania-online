using Server.World.Game;

namespace Server.Characters;

/// <summary>
/// Timings and retry limits for the Phase 2-4 automatic save system, resolved from <c>Settings.json</c>
/// <c>autoSave</c>.
/// </summary>
/// <param name="Enabled">When false no event/periodic auto-save runs (manual, logout, disconnect and shutdown saves still do).</param>
/// <param name="Interval">Longest time a connected character may go without a periodic save.</param>
/// <param name="EventDebounce">Quiet time after the last dirty event before an event-triggered save runs.</param>
/// <param name="EventMaxDelay">Upper bound on how long continuous events may postpone an event-triggered save.</param>
/// <param name="RetryBaseDelay">Delay before the first retry after a failed auto-save; doubles per consecutive failure.</param>
/// <param name="RetryMaxDelay">Cap for the retry backoff.</param>
/// <param name="MaxRetries">Consecutive failures before the tracker stops retrying until a new event or the next interval.</param>
public sealed record AutoSavePolicy(
    bool Enabled,
    TimeSpan Interval,
    TimeSpan EventDebounce,
    TimeSpan EventMaxDelay,
    TimeSpan RetryBaseDelay,
    TimeSpan RetryMaxDelay,
    int MaxRetries) {
    /// <summary>Defaults matching <see cref="AutoSaveConfig"/>: 60 s interval, 1 s debounce, 5 retries with 1→30 s backoff.</summary>
    public static AutoSavePolicy Default { get; } = FromConfig(new AutoSaveConfig());

    /// <summary>Resolves a policy from the JSON <c>autoSave</c> section.</summary>
    public static AutoSavePolicy FromConfig(AutoSaveConfig config) {
        ArgumentNullException.ThrowIfNull(config);
        return new AutoSavePolicy(
            config.Enabled,
            TimeSpan.FromSeconds(Math.Max(1, config.IntervalSeconds)),
            TimeSpan.FromMilliseconds(Math.Max(0, config.EventDebounceMs)),
            TimeSpan.FromMilliseconds(Math.Max(Math.Max(0, config.EventDebounceMs), config.EventMaxDelayMs)),
            TimeSpan.FromMilliseconds(Math.Max(10, config.RetryBaseDelayMs)),
            TimeSpan.FromMilliseconds(Math.Max(Math.Max(10, config.RetryBaseDelayMs), config.RetryMaxDelayMs)),
            Math.Max(0, config.MaxRetries));
    }
}

/// <summary>Why the tracker decided a character is due for a server-side save right now.</summary>
public enum AutoSaveReason {
    /// <summary>Nothing is due.</summary>
    None,
    /// <summary>A dirty event settled (debounce elapsed or max delay reached).</summary>
    Event,
    /// <summary>The periodic interval elapsed since the last save attempt.</summary>
    Interval,
    /// <summary>A previous attempt failed and its backoff elapsed.</summary>
    Retry,
}

/// <summary>A due decision plus the dirty generation the save attempt is based on.</summary>
/// <param name="Reason">Why the save is due.</param>
/// <param name="Generation">Dirty generation at decision time; <see cref="AutoSaveTracker.MarkSucceeded"/> only clears dirty when it still matches.</param>
public sealed record AutoSaveDecision(AutoSaveReason Reason, long Generation);

/// <summary>
/// Pure scheduling state for Phase 2-4 automatic saves (no I/O, clock injected). One entry per character tracks:
/// <list type="bullet">
/// <item><b>Dirty events</b> — any persisted-state change (experience/level, item pickup/use, HP/MP change) bumps a
/// generation and records the event time. A burst coalesces into one save after <see cref="AutoSavePolicy.EventDebounce"/>,
/// and continuous events can postpone it by at most <see cref="AutoSavePolicy.EventMaxDelay"/>.</item>
/// <item><b>Periodic interval</b> — even with no events a connected character is saved once per
/// <see cref="AutoSavePolicy.Interval"/> so position and other silent changes are not lost forever.</item>
/// <item><b>Retry backoff</b> — a failed attempt schedules a retry after 1×, 2×, 4×… the base delay (capped); after
/// <see cref="AutoSavePolicy.MaxRetries"/> consecutive failures the tracker waits for a new event or the next interval.
/// A failure never clears the dirty flag.</item>
/// </list>
/// A save that started at generation G and finishes after a newer event (generation &gt; G) leaves the character dirty,
/// so the newer state is saved again instead of being considered covered.
/// </summary>
public sealed class AutoSaveTracker {
    private sealed class Entry {
        public long Generation;
        public bool Dirty;
        public DateTimeOffset DirtySince;
        public DateTimeOffset LastEventAt;
        public DateTimeOffset? LastSavedAt;
        public DateTimeOffset LastAttemptAt;
        public int ConsecutiveFailures;
        public DateTimeOffset? RetryAt;
        public string? LastError;
    }

    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
    private readonly AutoSavePolicy policy;
    private readonly TimeProvider clock;

    /// <summary>Creates a tracker with the given policy and clock (defaults to system time).</summary>
    public AutoSaveTracker(AutoSavePolicy policy, TimeProvider? clock = null) {
        this.policy = policy ?? throw new ArgumentNullException(nameof(policy));
        this.clock = clock ?? TimeProvider.System;
    }

    /// <summary>The policy this tracker enforces.</summary>
    public AutoSavePolicy Policy => policy;

    /// <summary>Records a persisted-state change for <paramref name="characterId"/> at the tracker clock's current time.</summary>
    public long MarkDirty(string characterId) => MarkDirty(characterId, clock.GetUtcNow());

    /// <summary>
    /// Records a dirty event at <paramref name="now"/>. Returns the new dirty generation. A repeat event while already
    /// dirty only extends the debounce window (bounded by the max delay). If the tracker had given up retrying, a new
    /// event starts a fresh retry cycle.
    /// </summary>
    public long MarkDirty(string characterId, DateTimeOffset now) {
        ArgumentException.ThrowIfNullOrWhiteSpace(characterId);
        var entry = GetOrCreate(characterId, now);
        if (!entry.Dirty) {
            entry.Dirty = true;
            entry.DirtySince = now;
        }

        entry.Generation++;
        entry.LastEventAt = now;
        if (entry.ConsecutiveFailures > policy.MaxRetries) {
            entry.ConsecutiveFailures = 0;
            entry.RetryAt = null;
        }

        return entry.Generation;
    }

    /// <summary>Current dirty generation (0 when the character has never been marked dirty).</summary>
    public long CurrentGeneration(string characterId) {
        return entries.TryGetValue(characterId, out var entry) ? entry.Generation : 0;
    }

    /// <summary>True when an event is waiting to be persisted.</summary>
    public bool IsDirty(string characterId) => entries.TryGetValue(characterId, out var entry) && entry.Dirty;

    /// <summary>Consecutive failed attempts since the last success.</summary>
    public int ConsecutiveFailures(string characterId) => entries.TryGetValue(characterId, out var entry) ? entry.ConsecutiveFailures : 0;

    /// <summary>When the next retry is scheduled, if one is pending.</summary>
    public DateTimeOffset? NextRetryAt(string characterId) => entries.TryGetValue(characterId, out var entry) ? entry.RetryAt : null;

    /// <summary>Last failure text recorded for the character, if any.</summary>
    public string? LastError(string characterId) => entries.TryGetValue(characterId, out var entry) ? entry.LastError : null;

    /// <summary>
    /// Decides whether <paramref name="characterId"/> should be saved at <paramref name="now"/>. A character the tracker
    /// has never seen gets an entry whose periodic baseline starts at <paramref name="now"/>, so the first periodic
    /// save happens one interval later.
    /// </summary>
    public AutoSaveDecision Decide(string characterId, DateTimeOffset now) {
        ArgumentException.ThrowIfNullOrWhiteSpace(characterId);
        if (!policy.Enabled) {
            return new AutoSaveDecision(AutoSaveReason.None, CurrentGeneration(characterId));
        }

        var entry = GetOrCreate(characterId, now);

        if (entry.RetryAt.HasValue) {
            if (entry.ConsecutiveFailures <= policy.MaxRetries) {
                if (now >= entry.RetryAt.Value) {
                    return new AutoSaveDecision(AutoSaveReason.Retry, entry.Generation);
                }

                return new AutoSaveDecision(AutoSaveReason.None, entry.Generation);
            }

            // Retries exhausted: wait for a new event (which resets the cycle) or the next periodic interval.
            entry.RetryAt = null;
        }

        if (entry.Dirty && entry.ConsecutiveFailures == 0) {
            var sinceLastEvent = now - entry.LastEventAt;
            var sinceFirstEvent = now - entry.DirtySince;
            if (sinceLastEvent >= policy.EventDebounce || sinceFirstEvent >= policy.EventMaxDelay) {
                return new AutoSaveDecision(AutoSaveReason.Event, entry.Generation);
            }
        }

        var baseline = entry.LastSavedAt ?? entry.LastAttemptAt;
        if (now - baseline >= policy.Interval && now >= entry.LastAttemptAt) {
            return new AutoSaveDecision(AutoSaveReason.Interval, entry.Generation);
        }

        return new AutoSaveDecision(AutoSaveReason.None, entry.Generation);
    }

    /// <summary>
    /// Records a successful save attempt. The dirty flag is cleared only when no newer event arrived since the attempt
    /// started (<paramref name="generation"/> equals the current generation); otherwise the newer change stays dirty
    /// for the next debounce. Always resets retry state and moves the periodic baseline to <paramref name="now"/>.
    /// </summary>
    public void MarkSucceeded(string characterId, long generation, DateTimeOffset now) {
        var entry = GetOrCreate(characterId, now);
        entry.LastSavedAt = now;
        entry.LastAttemptAt = now;
        entry.ConsecutiveFailures = 0;
        entry.RetryAt = null;
        entry.LastError = null;
        if (entry.Generation == generation) {
            entry.Dirty = false;
            entry.DirtySince = default;
        }
    }

    /// <summary>
    /// Records a failed save attempt: the dirty flag stays set, the failure count grows, and a retry is scheduled with
    /// exponential backoff (base × 2^(failures-1), capped at <see cref="AutoSavePolicy.RetryMaxDelay"/>) while within
    /// <see cref="AutoSavePolicy.MaxRetries"/>. Returns the scheduled retry time, or null when retries are exhausted.
    /// </summary>
    public DateTimeOffset? MarkFailed(string characterId, DateTimeOffset now, string error) {
        var entry = GetOrCreate(characterId, now);
        entry.LastAttemptAt = now;
        entry.ConsecutiveFailures++;
        entry.LastError = error;
        if (entry.ConsecutiveFailures > policy.MaxRetries) {
            entry.RetryAt = null;
            return null;
        }

        var exponent = Math.Min(entry.ConsecutiveFailures - 1, 20);
        var delayMs = policy.RetryBaseDelay.TotalMilliseconds * Math.Pow(2, exponent);
        var delay = TimeSpan.FromMilliseconds(Math.Min(delayMs, policy.RetryMaxDelay.TotalMilliseconds));
        entry.RetryAt = now + delay;
        return entry.RetryAt;
    }

    /// <summary>Forgets a character (for example after a permanent removal).</summary>
    public void Remove(string characterId) => entries.Remove(characterId);

    /// <summary>Number of characters the tracker currently holds state for.</summary>
    public int Count => entries.Count;

    private Entry GetOrCreate(string characterId, DateTimeOffset now) {
        if (!entries.TryGetValue(characterId, out var entry)) {
            // A new entry starts its periodic baseline at the first observation: no spurious save on join.
            entry = new Entry { LastSavedAt = now, LastAttemptAt = now - policy.Interval };
            entries[characterId] = entry;
        }

        return entry;
    }
}

/// <summary>One active character the auto-save loop may save this tick.</summary>
/// <param name="AccountId">Account that owns the character (server-verified session binding).</param>
/// <param name="CharacterId">Character row id.</param>
/// <param name="CaptureState">Captures the world-authoritative state, or null when the player is no longer in a world.</param>
/// <param name="Describe">Human-readable session/world description for logs.</param>
public sealed record AutoSaveCandidate(
    long AccountId,
    string CharacterId,
    Func<CancellationToken, Task<PlayerPersistenceState?>> CaptureState,
    string Describe = "");

/// <summary>Summary of one <see cref="CharacterAutoSaveService.ProcessDueAsync"/> pass.</summary>
public sealed record AutoSavePassResult(int Attempted, int Succeeded, int Failed);

/// <summary>Outcome of one auto-save attempt, including whether the save succeeded and whether it was a retry.</summary>
public sealed record AutoSaveAttemptResult(AutoSaveReason Reason, ServerSaveOutcome Outcome, DateTimeOffset? NextRetryAt);

/// <summary>
/// Phase 2-4 auto-save orchestration: combines <see cref="AutoSaveTracker"/> scheduling with
/// <see cref="CharacterSaveCoordinator.SaveAuthoritativeAsync"/> (the same per-character serialization gate and
/// save_version optimistic concurrency client saves use) and logs failures. Every failed attempt is recorded for retry;
/// a save is only treated as clean after the store confirmed it.
/// </summary>
public sealed class CharacterAutoSaveService {
    private readonly CharacterSaveCoordinator coordinator;
    private readonly AutoSaveTracker tracker;
    private readonly TimeProvider clock;

    /// <summary>Creates the service over the shared save coordinator.</summary>
    public CharacterAutoSaveService(CharacterSaveCoordinator coordinator, AutoSavePolicy policy, TimeProvider? clock = null) {
        this.coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        this.clock = clock ?? TimeProvider.System;
        tracker = new AutoSaveTracker(policy ?? throw new ArgumentNullException(nameof(policy)), this.clock);
    }

    /// <summary>Scheduling state (exposed for diagnostics and tests).</summary>
    public AutoSaveTracker Tracker => tracker;

    /// <summary>Records that the character's persisted state changed at the current time.</summary>
    public long MarkDirty(string characterId) => tracker.MarkDirty(characterId, clock.GetUtcNow());

    /// <summary>Current dirty generation for <paramref name="characterId"/>.</summary>
    public long CurrentGeneration(string characterId) => tracker.CurrentGeneration(characterId);

    /// <summary>Decides whether <paramref name="characterId"/> is due for a save now.</summary>
    public AutoSaveDecision Decide(string characterId) => tracker.Decide(characterId, clock.GetUtcNow());

    /// <summary>
    /// Notifies the tracker that a save performed outside the auto-save loop (manual client save, disconnect flush,
    /// world-transfer save, shutdown flush) succeeded for the generation captured before that save started.
    /// </summary>
    public void NoteExternalSave(string characterId, long generation) => tracker.MarkSucceeded(characterId, generation, clock.GetUtcNow());

    /// <summary>
    /// Saves one candidate if its decision says a save is due. Returns null when nothing was due. A failed attempt is
    /// logged and scheduled for retry; it is never counted as saved.
    /// </summary>
    public async Task<AutoSaveAttemptResult?> TrySaveDueAsync(AutoSaveCandidate candidate, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(candidate);
        var now = clock.GetUtcNow();
        var decision = tracker.Decide(candidate.CharacterId, now);
        if (decision.Reason == AutoSaveReason.None) {
            return null;
        }

        var outcome = await coordinator.SaveAuthoritativeAsync(
            candidate.AccountId,
            candidate.CharacterId,
            candidate.CaptureState,
            cancellationToken).ConfigureAwait(false);
        var finishedAt = clock.GetUtcNow();
        if (outcome.Succeeded) {
            tracker.MarkSucceeded(candidate.CharacterId, decision.Generation, finishedAt);
            Console.WriteLine(
                $"[AutoSave] Saved character '{candidate.CharacterId}' ({decision.Reason.ToLogName()}, v{outcome.SaveVersion}, attempt {outcome.Attempts}, {candidate.Describe}).");
            return new AutoSaveAttemptResult(decision.Reason, outcome, null);
        }

        var error = $"{outcome.Result}: {outcome.Message}";
        var retryAt = tracker.MarkFailed(candidate.CharacterId, finishedAt, error);
        Console.Error.WriteLine(
            $"[AutoSave] Save failed for character '{candidate.CharacterId}' ({decision.Reason.ToLogName()}, attempt {outcome.Attempts}, {candidate.Describe}): {error}. " +
            (retryAt.HasValue ? $"Retrying at {retryAt.Value:O}." : "Retries exhausted; waiting for the next event or interval."));
        return new AutoSaveAttemptResult(decision.Reason, outcome, retryAt);
    }

    /// <summary>Runs one auto-save pass over every candidate; only due characters are touched.</summary>
    public async Task<AutoSavePassResult> ProcessDueAsync(IEnumerable<AutoSaveCandidate> candidates, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(candidates);
        var attempted = 0;
        var succeeded = 0;
        var failed = 0;
        foreach (var candidate in candidates) {
            try {
                var result = await TrySaveDueAsync(candidate, cancellationToken).ConfigureAwait(false);
                if (result is null) {
                    continue;
                }

                attempted++;
                if (result.Outcome.Succeeded) {
                    succeeded++;
                } else {
                    failed++;
                }
            } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
                throw;
            } catch (Exception ex) {
                // A thrown save (e.g. SQLite unavailable) is a failure like any other: keep the character dirty and retry.
                failed++;
                var retryAt = tracker.MarkFailed(candidate.CharacterId, clock.GetUtcNow(), ex.Message);
                Console.Error.WriteLine(
                    $"[AutoSave] Save threw for character '{candidate.CharacterId}' ({candidate.Describe}): {ex.Message}. " +
                    (retryAt.HasValue ? $"Retrying at {retryAt.Value:O}." : "Retries exhausted; waiting for the next event or interval."));
            }
        }

        return new AutoSavePassResult(attempted, succeeded, failed);
    }
}

internal static class AutoSaveReasonExtensions {
    public static string ToLogName(this AutoSaveReason reason) => reason switch {
        AutoSaveReason.Event => "event",
        AutoSaveReason.Interval => "interval",
        AutoSaveReason.Retry => "retry",
        _ => "none",
    };
}

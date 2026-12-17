using Server.Characters;
using Server.Tests.Infrastructure;
using Xunit;

namespace Server.Tests.AutoSave;

/// <summary>
/// Phase 2-4 automatic save scheduling: the pure <see cref="AutoSaveTracker"/> decisions. Covers the periodic
/// interval, the event debounce + max delay, dirty-generation handling when a new event arrives mid-save, failure
/// retry backoff with exhaustion, and the disabled switch. No database or world is involved here; the database-backed
/// behaviour is in <see cref="CharacterAutoSaveTests"/>.
/// </summary>
public sealed class AutoSaveTrackerTests {
    private static readonly DateTimeOffset T0 = new(2026, 12, 17, 6, 0, 0, TimeSpan.Zero);

    private static AutoSavePolicy Policy(
        bool enabled = true,
        int intervalSeconds = 60,
        int debounceMs = 1000,
        int maxDelayMs = 5000,
        int retryBaseMs = 1000,
        int retryMaxMs = 8000,
        int maxRetries = 3) =>
        AutoSavePolicy.FromConfig(new AutoSaveConfig(
            enabled,
            intervalSeconds,
            debounceMs,
            maxDelayMs,
            TickIntervalMs: 250,
            maxRetries,
            retryBaseMs,
            retryMaxMs));

    [Fact]
    public void NewCharacter_IsNotDueUntilOneIntervalPasses() {
        var tracker = new AutoSaveTracker(Policy(intervalSeconds: 60));

        Assert.Equal(AutoSaveReason.None, tracker.Decide("char-1", T0).Reason);
        Assert.Equal(AutoSaveReason.None, tracker.Decide("char-1", T0.AddSeconds(59)).Reason);
        Assert.Equal(AutoSaveReason.Interval, tracker.Decide("char-1", T0.AddSeconds(60)).Reason);
    }

    [Fact]
    public void SuccessfulSave_MovesThePeriodicBaseline() {
        var tracker = new AutoSaveTracker(Policy(intervalSeconds: 30));
        tracker.Decide("char-1", T0); // baseline starts at T0
        var decision = tracker.Decide("char-1", T0.AddSeconds(30));
        Assert.Equal(AutoSaveReason.Interval, decision.Reason);

        tracker.MarkSucceeded("char-1", decision.Generation, T0.AddSeconds(30));

        Assert.Equal(AutoSaveReason.None, tracker.Decide("char-1", T0.AddSeconds(59)).Reason);
        Assert.Equal(AutoSaveReason.Interval, tracker.Decide("char-1", T0.AddSeconds(60)).Reason);
    }

    [Fact]
    public void DirtyEvent_IsSavedAfterTheDebounce_AndABurstCoalescesIntoOneSave() {
        var tracker = new AutoSaveTracker(Policy(intervalSeconds: 60, debounceMs: 1000, maxDelayMs: 5000));
        tracker.Decide("char-1", T0); // start the periodic baseline

        var gen1 = tracker.MarkDirty("char-1", T0.AddSeconds(1));
        var gen2 = tracker.MarkDirty("char-1", T0.AddSeconds(1.4));
        var gen3 = tracker.MarkDirty("char-1", T0.AddSeconds(1.8));
        Assert.Equal(gen2 + 1, gen3);
        Assert.True(tracker.IsDirty("char-1"));

        // Quiet time resets with each event: 1 s after the last event it is due.
        Assert.Equal(AutoSaveReason.None, tracker.Decide("char-1", T0.AddSeconds(2.5)).Reason);
        var due = tracker.Decide("char-1", T0.AddSeconds(2.9));
        Assert.Equal(AutoSaveReason.Event, due.Reason);
        Assert.Equal(gen3, due.Generation);

        tracker.MarkSucceeded("char-1", due.Generation, T0.AddSeconds(2.9));
        Assert.False(tracker.IsDirty("char-1"));

        // One save covered the whole burst; nothing else is due until the interval.
        Assert.Equal(AutoSaveReason.None, tracker.Decide("char-1", T0.AddSeconds(5)).Reason);
        Assert.Equal(AutoSaveReason.Interval, tracker.Decide("char-1", T0.AddSeconds(63)).Reason);
    }

    [Fact]
    public void ContinuousEvents_CannotPostponeTheSaveBeyondTheMaxDelay() {
        var tracker = new AutoSaveTracker(Policy(intervalSeconds: 60, debounceMs: 1000, maxDelayMs: 2500));
        tracker.Decide("char-1", T0);

        var now = T0;
        // An event every 500 ms keeps the 1 s quiet window from ever elapsing.
        for (var i = 0; i < 6; i++) {
            now = now.AddMilliseconds(500);
            tracker.MarkDirty("char-1", now);
            if (now < T0.AddSeconds(3)) {
                Assert.Equal(AutoSaveReason.None, tracker.Decide("char-1", now).Reason);
            }
        }

        // At T0+3s the first dirty event (T0+0.5s) is 2.5 s old: the max delay fires the save even though events never stopped.
        var due = tracker.Decide("char-1", T0.AddSeconds(3));
        Assert.Equal(AutoSaveReason.Event, due.Reason);
    }

    [Fact]
    public void EventArrivingDuringASave_KeepsTheCharacterDirty() {
        var tracker = new AutoSaveTracker(Policy(intervalSeconds: 60, debounceMs: 1000, maxDelayMs: 5000));
        tracker.Decide("char-1", T0);
        tracker.MarkDirty("char-1", T0.AddSeconds(1));
        var decision = tracker.Decide("char-1", T0.AddSeconds(2.1));
        Assert.Equal(AutoSaveReason.Event, decision.Reason);

        // The save finishes at T0+2.2 but a new event arrived while it was running.
        tracker.MarkDirty("char-1", T0.AddSeconds(2.15));
        tracker.MarkSucceeded("char-1", decision.Generation, T0.AddSeconds(2.2));

        Assert.True(tracker.IsDirty("char-1"));
        Assert.Equal(AutoSaveReason.None, tracker.Decide("char-1", T0.AddSeconds(3.0)).Reason);
        var next = tracker.Decide("char-1", T0.AddSeconds(3.2));
        Assert.Equal(AutoSaveReason.Event, next.Reason);
        Assert.True(next.Generation > decision.Generation);

        tracker.MarkSucceeded("char-1", next.Generation, T0.AddSeconds(3.2));
        Assert.False(tracker.IsDirty("char-1"));
    }

    [Fact]
    public void Failure_KeepsDirty_AndRetriesWithExponentialBackoffCappedAtMax() {
        var tracker = new AutoSaveTracker(Policy(intervalSeconds: 60, retryBaseMs: 1000, retryMaxMs: 4000, maxRetries: 4));
        tracker.Decide("char-1", T0);
        tracker.MarkDirty("char-1", T0.AddSeconds(1));
        var due = tracker.Decide("char-1", T0.AddSeconds(2.1));
        var attemptStart = T0.AddSeconds(2.2);

        // 1st failure: retry in 1 s, still dirty.
        var retry1 = tracker.MarkFailed("char-1", attemptStart, "db busy");
        Assert.Equal(attemptStart.AddSeconds(1), retry1);
        Assert.True(tracker.IsDirty("char-1"));
        Assert.Equal(1, tracker.ConsecutiveFailures("char-1"));
        Assert.Equal(AutoSaveReason.None, tracker.Decide("char-1", attemptStart.AddMilliseconds(999)).Reason);
        Assert.Equal(AutoSaveReason.Retry, tracker.Decide("char-1", attemptStart.AddSeconds(1)).Reason);

        // 2nd failure: 2 s; 3rd: 4 s (capped); 4th: 4 s (still capped).
        var retry2 = tracker.MarkFailed("char-1", attemptStart.AddSeconds(1), "db busy");
        Assert.Equal(attemptStart.AddSeconds(3), retry2);
        var retry3 = tracker.MarkFailed("char-1", attemptStart.AddSeconds(3), "db busy");
        Assert.Equal(attemptStart.AddSeconds(7), retry3);
        var retry4 = tracker.MarkFailed("char-1", attemptStart.AddSeconds(7), "db busy");
        Assert.Equal(attemptStart.AddSeconds(11), retry4);
        Assert.Equal(4, tracker.ConsecutiveFailures("char-1"));

        // 5th failure exceeds maxRetries (4): no more retry is scheduled; still dirty and never marked saved.
        var retry5 = tracker.MarkFailed("char-1", attemptStart.AddSeconds(11), "db down");
        Assert.Null(retry5);
        Assert.Null(tracker.NextRetryAt("char-1"));
        Assert.True(tracker.IsDirty("char-1"));
        Assert.Equal(AutoSaveReason.None, tracker.Decide("char-1", attemptStart.AddSeconds(12)).Reason);
        Assert.Equal(AutoSaveReason.None, tracker.Decide("char-1", attemptStart.AddSeconds(40)).Reason);

        // A new event restarts the retry cycle after the tracker gave up.
        tracker.MarkDirty("char-1", attemptStart.AddSeconds(12.5));
        Assert.Equal(0, tracker.ConsecutiveFailures("char-1"));
        var afterEvent = tracker.Decide("char-1", attemptStart.AddSeconds(13.6));
        Assert.Equal(AutoSaveReason.Event, afterEvent.Reason);
    }

    [Fact]
    public void RetrySuccess_ClearsFailuresAndError() {
        var tracker = new AutoSaveTracker(Policy(intervalSeconds: 60, retryBaseMs: 500, maxRetries: 3));
        tracker.Decide("char-1", T0);
        tracker.MarkDirty("char-1", T0.AddSeconds(1));
        var due = tracker.Decide("char-1", T0.AddSeconds(2.1));
        tracker.MarkFailed("char-1", T0.AddSeconds(2.2), "database is locked");

        var retry = tracker.Decide("char-1", T0.AddSeconds(2.7));
        Assert.Equal(AutoSaveReason.Retry, retry.Reason);
        tracker.MarkSucceeded("char-1", retry.Generation, T0.AddSeconds(2.75));

        Assert.False(tracker.IsDirty("char-1"));
        Assert.Equal(0, tracker.ConsecutiveFailures("char-1"));
        Assert.Null(tracker.LastError("char-1"));
        Assert.Null(tracker.NextRetryAt("char-1"));
    }

    [Fact]
    public void DirtyEventAlsoTriggersThePeriodicSaveWhenTheIntervalElapses() {
        var tracker = new AutoSaveTracker(Policy(intervalSeconds: 30, debounceMs: 5000, maxDelayMs: 10000));
        tracker.Decide("char-1", T0);
        tracker.MarkDirty("char-1", T0.AddSeconds(29));

        // The debounce has not elapsed, but the periodic interval has: a save is due either way.
        Assert.Equal(AutoSaveReason.Interval, tracker.Decide("char-1", T0.AddSeconds(30)).Reason);
    }

    [Fact]
    public void DisabledPolicy_NeverReportsDue() {
        var tracker = new AutoSaveTracker(Policy(enabled: false, intervalSeconds: 1));
        tracker.MarkDirty("char-1", T0);
        Assert.Equal(AutoSaveReason.None, tracker.Decide("char-1", T0.AddHours(1)).Reason);
        Assert.Equal(AutoSaveReason.None, tracker.Decide("char-2", T0.AddHours(1)).Reason);
    }
}

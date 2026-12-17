using System.Collections.Concurrent;

namespace Server.Auth;

/// <summary>Tunable limits for the login protection (Phase 1-4).</summary>
/// <param name="IpMaxRequests">Requests one client address may make inside one window (successes and failures alike).</param>
/// <param name="IpWindow">Length of that window.</param>
/// <param name="AccountMaxFailures">Consecutive failed credential checks that lock an account name.</param>
/// <param name="AccountLockout">How long an account name stays locked before it automatically unlocks.</param>
public sealed record LoginRateLimitPolicy(
    int IpMaxRequests,
    TimeSpan IpWindow,
    int AccountMaxFailures,
    TimeSpan AccountLockout) {
    /// <summary>Default requests per address per window.</summary>
    public const int DefaultIpMaxRequests = 20;

    /// <summary>Default window for the per-address request limit.</summary>
    public static readonly TimeSpan DefaultIpWindow = TimeSpan.FromSeconds(60);

    /// <summary>Default consecutive failures before an account name is temporarily locked.</summary>
    public const int DefaultAccountMaxFailures = 5;

    /// <summary>Default lockout duration before it lifts on its own.</summary>
    public static readonly TimeSpan DefaultAccountLockout = TimeSpan.FromMinutes(5);

    /// <summary>Defaults shipped in <c>Settings.json</c>.</summary>
    public static LoginRateLimitPolicy Default { get; } = new(
        DefaultIpMaxRequests,
        DefaultIpWindow,
        DefaultAccountMaxFailures,
        DefaultAccountLockout);
}

/// <summary>Why a login attempt was stopped before the password was even checked.</summary>
public enum LoginGateFailure {
    /// <summary>The attempt may proceed to credential checking.</summary>
    None = 0,

    /// <summary>The client address used up its request budget for this window.</summary>
    IpRateLimited = 1,

    /// <summary>The account name is temporarily locked after repeated failures.</summary>
    AccountLocked = 2,
}

/// <summary>Decision from <see cref="LoginAttemptGuard.BeginAttempt"/>.</summary>
/// <param name="Allowed">True when the caller should run the credential check.</param>
/// <param name="Failure">Which limit stopped the attempt; <see cref="LoginGateFailure.None"/> when allowed.</param>
/// <param name="RetryAfter">How long until the limit lifts; zero when allowed.</param>
public readonly record struct LoginGateDecision(bool Allowed, LoginGateFailure Failure, TimeSpan RetryAfter) {
    /// <summary>The attempt may proceed.</summary>
    public static LoginGateDecision Permit => new(true, LoginGateFailure.None, TimeSpan.Zero);
}

/// <summary>
/// In-memory login protection: a per-address request budget plus a per-account-name failure lockout that lifts on its
/// own after the configured duration.
/// </summary>
/// <remarks>
/// <para>
/// <b>Account buckets are keyed by the submitted name, whether or not an account exists.</b> A name that was never
/// registered accumulates failures and locks exactly like a real one, and while locked both answer with the same
/// generic "too many attempts" outcome — so the lockout can never be used to tell whether an account exists.
/// </para>
/// <para>
/// <b>Success resets the account's failure record</b> (<see cref="RecordSuccess"/>), while the address budget is a
/// plain request count that is only reset by time passing. Different accounts have independent buckets, and one attack
/// from many addresses still converges on the single account bucket; many names from one address still exhaust that
/// address's budget.
/// </para>
/// <para>
/// State is process-local and bounded: entries older than their window/lockout are pruned opportunistically, and when
/// the dictionaries grow past <see cref="MaxTrackedKeys"/> expired entries are swept so an attacker cannot grow memory
/// without bound. A restart clears the counters, which is acceptable for a lockout whose purpose is to slow an online
/// guessing loop.
/// </para>
/// </remarks>
public sealed class LoginAttemptGuard {
    /// <summary>Soft cap on tracked addresses/account names before expired entries are swept.</summary>
    public const int MaxTrackedKeys = 50_000;

    private readonly TimeProvider clock;
    private readonly LoginRateLimitPolicy policy;
    private readonly ConcurrentDictionary<string, IpWindow> ipWindows = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, AccountFailures> accounts = new(StringComparer.Ordinal);
    private readonly object sync = new();

    /// <summary>Creates the guard.</summary>
    /// <param name="clock">Clock used for window and lockout arithmetic; tests pass a controllable one.</param>
    /// <param name="policy">Limits to enforce; defaults to <see cref="LoginRateLimitPolicy.Default"/>.</param>
    public LoginAttemptGuard(TimeProvider? clock = null, LoginRateLimitPolicy? policy = null) {
        this.clock = clock ?? TimeProvider.System;
        this.policy = policy ?? LoginRateLimitPolicy.Default;
        if (this.policy.IpMaxRequests <= 0 || this.policy.IpWindow <= TimeSpan.Zero) {
            throw new ArgumentOutOfRangeException(nameof(policy), "IP request limit and window must be positive.");
        }

        if (this.policy.AccountMaxFailures <= 0 || this.policy.AccountLockout <= TimeSpan.Zero) {
            throw new ArgumentOutOfRangeException(nameof(policy), "Account failure limit and lockout must be positive.");
        }
    }

    /// <summary>Limits this guard enforces.</summary>
    public LoginRateLimitPolicy Policy => policy;

    /// <summary>
    /// Registers one login attempt from <paramref name="clientIp"/> for <paramref name="username"/> and answers whether
    /// the credential check may run.
    /// </summary>
    /// <remarks>
    /// The address request is counted here, atomically, so N concurrent requests cannot all slip past the address
    /// budget before any of them has finished. The account bucket only blocks once its lockout is in force; failures
    /// are counted by <see cref="RecordFailure"/> after the password check.
    /// </remarks>
    public LoginGateDecision BeginAttempt(string? clientIp, string? username) {
        var now = clock.GetUtcNow();
        var retryAfter = TimeSpan.Zero;
        var failure = LoginGateFailure.None;

        lock (sync) {
            if (ipWindows.Count > MaxTrackedKeys || accounts.Count > MaxTrackedKeys) {
                Prune(now);
            }

            if (!string.IsNullOrWhiteSpace(clientIp)) {
                var ipKey = clientIp.Trim();
                if (!ipWindows.TryGetValue(ipKey, out var window)) {
                    window = new IpWindow { WindowStartUtc = now };
                    ipWindows[ipKey] = window;
                }

                if (now - window.WindowStartUtc >= policy.IpWindow) {
                    window.WindowStartUtc = now;
                    window.Count = 0;
                }

                window.Count++;
                if (window.Count > policy.IpMaxRequests) {
                    failure = LoginGateFailure.IpRateLimited;
                    retryAfter = window.WindowStartUtc + policy.IpWindow - now;
                }
            }

            var accountKey = AccountKey(username);
            if (accountKey is not null) {
                if (accounts.TryGetValue(accountKey, out var record)) {
                    if (record.LockedUntilUtc.HasValue) {
                        if (record.LockedUntilUtc.Value > now) {
                            var remaining = record.LockedUntilUtc.Value - now;
                            if (failure == LoginGateFailure.None || remaining > retryAfter) {
                                failure = LoginGateFailure.AccountLocked;
                                retryAfter = remaining;
                            }
                        } else {
                            // Lockout elapsed: the account starts clean so one stale failure is not carried over.
                            record.LockedUntilUtc = null;
                            record.Failures = 0;
                        }
                    }
                }
            }
        }

        return failure == LoginGateFailure.None
            ? LoginGateDecision.Permit
            : new LoginGateDecision(false, failure, retryAfter);
    }

    /// <summary>Records one failed credential check for <paramref name="username"/> and locks the name at the threshold.</summary>
    /// <remarks>Unknown names are counted exactly like registered ones; see the class remarks on enumeration.</remarks>
    public void RecordFailure(string? username) {
        var accountKey = AccountKey(username);
        if (accountKey is null) {
            return;
        }

        var now = clock.GetUtcNow();
        lock (sync) {
            if (!accounts.TryGetValue(accountKey, out var record)) {
                record = new AccountFailures();
                accounts[accountKey] = record;
            }

            if (record.LockedUntilUtc.HasValue) {
                if (record.LockedUntilUtc.Value > now) {
                    return;
                }

                record.LockedUntilUtc = null;
                record.Failures = 0;
            }

            record.Failures++;
            record.LastFailureUtc = now;
            if (record.Failures >= policy.AccountMaxFailures) {
                record.LockedUntilUtc = now + policy.AccountLockout;
                record.Failures = 0;
            }
        }
    }

    /// <summary>Clears the failure record and any lockout for <paramref name="username"/> after a successful login.</summary>
    public void RecordSuccess(string? username) {
        var accountKey = AccountKey(username);
        if (accountKey is null) {
            return;
        }

        lock (sync) {
            accounts.TryRemove(accountKey, out _);
        }
    }

    /// <summary>True when <paramref name="username"/> is locked right now (for tests and diagnostics; does not count a request).</summary>
    public bool IsAccountLocked(string? username) {
        var accountKey = AccountKey(username);
        if (accountKey is null) {
            return false;
        }

        var now = clock.GetUtcNow();
        lock (sync) {
            return accounts.TryGetValue(accountKey, out var record)
                && record.LockedUntilUtc.HasValue
                && record.LockedUntilUtc.Value > now;
        }
    }

    /// <summary>Number of address buckets currently tracked.</summary>
    public int TrackedIpCount {
        get {
            lock (sync) {
                return ipWindows.Count;
            }
        }
    }

    /// <summary>Number of account buckets currently tracked.</summary>
    public int TrackedAccountCount {
        get {
            lock (sync) {
                return accounts.Count;
            }
        }
    }

    /// <summary>
    /// Bucket key for a submitted username: trimmed, Unicode-normalized, lower-cased — the same canonical form the
    /// account store looks up — so spelling variants share one failure record. Null for a blank name.
    /// </summary>
    private static string? AccountKey(string? username) {
        if (string.IsNullOrWhiteSpace(username)) {
            return null;
        }

        var trimmed = username.Trim();
        if (trimmed.Length > 64) {
            trimmed = trimmed[..64];
        }

        return AccountRules.NormalizeUsername(trimmed);
    }

    /// <summary>Drops address windows and account buckets whose limit has already elapsed.</summary>
    private void Prune(DateTimeOffset now) {
        foreach (var (key, window) in ipWindows) {
            if (now - window.WindowStartUtc >= policy.IpWindow) {
                ipWindows.TryRemove(key, out _);
            }
        }

        foreach (var (key, record) in accounts) {
            var lockElapsed = !record.LockedUntilUtc.HasValue || record.LockedUntilUtc.Value <= now;
            var failureStale = record.LockedUntilUtc.HasValue == false && now - record.LastFailureUtc >= policy.AccountLockout;
            if (lockElapsed && failureStale && record.Failures == 0) {
                accounts.TryRemove(key, out _);
            }
        }
    }

    private sealed class IpWindow {
        public DateTimeOffset WindowStartUtc;
        public int Count;
    }

    private sealed class AccountFailures {
        public int Failures;
        public DateTimeOffset? LockedUntilUtc;
        public DateTimeOffset LastFailureUtc;
    }
}

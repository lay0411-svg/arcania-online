using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace Server.Auth;

/// <summary>Result of trying to exchange a ticket for its account.</summary>
public enum TicketRedemptionStatus {
    /// <summary>The ticket existed, had not expired, and this call consumed it.</summary>
    Redeemed = 0,

    /// <summary>The ticket is unknown, malformed, or was already consumed by another call.</summary>
    Invalid = 1,

    /// <summary>The ticket was issued here but its lifetime already passed; it was removed and cannot be used.</summary>
    Expired = 2,
}

/// <summary>A freshly issued one-time ticket and the instant it stops being accepted.</summary>
/// <param name="Value">Ticket value handed to the client; only the client and this result ever see it in plaintext.</param>
/// <param name="ExpiresAtUtc">Instant (UTC) from which <see cref="Value"/> is refused.</param>
public readonly record struct IssuedTicket(string Value, DateTimeOffset ExpiresAtUtc);

/// <summary>Outcome of <see cref="AuthTicketStore.Redeem"/>.</summary>
/// <param name="Status">Whether the ticket was consumed, unknown/already used, or expired.</param>
/// <param name="AccountId">Account the ticket was issued for; 0 when <see cref="Status"/> is not <see cref="TicketRedemptionStatus.Redeemed"/>.</param>
/// <param name="ExpiresAtUtc">Expiry the ticket carried, or <see langword="default"/> for an unknown ticket.</param>
public readonly record struct TicketRedemption(TicketRedemptionStatus Status, long AccountId, DateTimeOffset ExpiresAtUtc) {
    /// <summary>True only when this call consumed the ticket and <see cref="AccountId"/> is the authenticated account.</summary>
    public bool Succeeded => Status == TicketRedemptionStatus.Redeemed;

    /// <summary>A ticket that is unknown or was already used.</summary>
    public static TicketRedemption Invalid => new(TicketRedemptionStatus.Invalid, 0, default);

    /// <summary>A ticket whose lifetime passed.</summary>
    public static TicketRedemption Expired(long accountId, DateTimeOffset expiresAtUtc) =>
        new(TicketRedemptionStatus.Expired, accountId, expiresAtUtc);
}

/// <summary>
/// In-memory store of one-time login tickets: the bridge between the HTTP login endpoint (username + password) and the
/// WebSocket handshake.
/// </summary>
/// <remarks>
/// <para>
/// <b>Tickets are not persistence.</b> Everything lives in a dictionary owned by this process, so a server restart
/// (or a second process) cannot accept a ticket issued before the restart — only a fresh login can.
/// </para>
/// <para>
/// <b>Tickets are never stored or logged in plaintext.</b> A ticket is 256 bits from
/// <see cref="RandomNumberGenerator.GetBytes(int)"/>, encoded as unpadded base64url. The dictionary is keyed by the
/// SHA-256 digest of the canonical ticket text, so a dump of this store does not hand out usable tickets, and log
/// lines only ever mention the account and the outcome.
/// </para>
/// <para>
/// <b>Redeeming is atomic and one-time.</b> <see cref="ConcurrentDictionary{TKey,TValue}.TryRemove(KeyValuePair{TKey,TValue})"/>
/// succeeds for exactly one caller; every concurrent caller that read the same entry before the removal gets
/// <see cref="TicketRedemptionStatus.Invalid"/> instead of a second success.
/// </para>
/// </remarks>
public sealed class AuthTicketStore {
    /// <summary>Entropy of one ticket in bytes (256 bits).</summary>
    public const int TicketSizeBytes = 32;

    /// <summary>Entropy of one ticket in bits.</summary>
    public const int TicketEntropyBits = TicketSizeBytes * 8;

    /// <summary>Length of the base64url text for <see cref="TicketSizeBytes"/> random bytes (no padding).</summary>
    public const int TicketTextLength = 43;

    /// <summary>Default ticket lifetime when the caller does not supply one.</summary>
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromSeconds(60);

    /// <summary>Default cap on concurrently outstanding tickets before the earliest-expiring ones are evicted.</summary>
    public const int DefaultMaxOutstanding = 10_000;

    private readonly ConcurrentDictionary<string, TicketEntry> tickets = new(StringComparer.Ordinal);
    private readonly TimeProvider clock;
    private readonly TimeSpan lifetime;
    private readonly int maxOutstanding;

    /// <summary>Creates an empty store.</summary>
    /// <param name="clock">Clock used for issue and expiry instants; defaults to <see cref="TimeProvider.System"/>.</param>
    /// <param name="lifetime">How long an issued ticket stays redeemable; must be positive. Defaults to 60 seconds.</param>
    /// <param name="maxOutstanding">Upper bound on stored tickets; the earliest-expiring entry is evicted when full.</param>
    public AuthTicketStore(TimeProvider? clock = null, TimeSpan? lifetime = null, int maxOutstanding = DefaultMaxOutstanding) {
        this.clock = clock ?? TimeProvider.System;
        this.lifetime = lifetime ?? DefaultLifetime;
        if (this.lifetime <= TimeSpan.Zero) {
            throw new ArgumentOutOfRangeException(nameof(lifetime), this.lifetime, "Ticket lifetime must be positive.");
        }

        if (maxOutstanding <= 0) {
            throw new ArgumentOutOfRangeException(nameof(maxOutstanding), maxOutstanding, "Outstanding ticket cap must be positive.");
        }

        this.maxOutstanding = maxOutstanding;
    }

    /// <summary>Lifetime applied to tickets issued by this store.</summary>
    public TimeSpan Lifetime => lifetime;

    /// <summary>Number of tickets that are still redeemable right now (expired entries are pruned first).</summary>
    public int OutstandingCount {
        get {
            PruneExpired(clock.GetUtcNow());
            return tickets.Count;
        }
    }

    /// <summary>Issues a fresh single-use ticket bound to <paramref name="accountId"/>.</summary>
    /// <param name="accountId">Account the ticket authenticates; must be a positive account id.</param>
    /// <returns>The ticket text (shown once to its owner) and its expiry instant.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="accountId"/> is not positive.</exception>
    public IssuedTicket Issue(long accountId) {
        if (accountId <= 0) {
            throw new ArgumentOutOfRangeException(nameof(accountId), accountId, "A ticket must belong to a stored account.");
        }

        var now = clock.GetUtcNow();
        PruneExpired(now);
        EnsureCapacity(now);

        for (var attempt = 0; attempt < 4; attempt++) {
            var value = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(TicketSizeBytes));
            var expiry = now.Add(lifetime);
            var entry = new TicketEntry(accountId, expiry);
            if (tickets.TryAdd(Hash(value), entry)) {
                return new IssuedTicket(value, expiry);
            }
        }

        // A 256-bit collision does not happen in practice; failing closed is still better than reusing a ticket.
        throw new InvalidOperationException("Could not allocate a unique authentication ticket.");
    }

    /// <summary>
    /// Verifies a ticket and consumes it in the same atomic step.
    /// </summary>
    /// <param name="ticket">Ticket text received from the client; null, blank, or malformed input is rejected.</param>
    /// <returns>
    /// <see cref="TicketRedemptionStatus.Redeemed"/> for exactly one caller per valid ticket; <see cref="TicketRedemptionStatus.Expired"/>
    /// when the lifetime passed; <see cref="TicketRedemptionStatus.Invalid"/> for unknown, malformed, or already-used tickets.
    /// </returns>
    public TicketRedemption Redeem(string? ticket) {
        if (!TryCanonicalize(ticket, out var canonical)) {
            return TicketRedemption.Invalid;
        }

        var key = Hash(canonical);
        if (!tickets.TryGetValue(key, out var entry)) {
            return TicketRedemption.Invalid;
        }

        var now = clock.GetUtcNow();
        if (now >= entry.ExpiresAtUtc) {
            tickets.TryRemove(new KeyValuePair<string, TicketEntry>(key, entry));
            return TicketRedemption.Expired(entry.AccountId, entry.ExpiresAtUtc);
        }

        // Atomic one-time consumption: only the caller that actually removes this exact entry wins. A competing caller
        // that read the same entry a moment earlier fails here instead of redeeming the same ticket twice.
        if (!tickets.TryRemove(new KeyValuePair<string, TicketEntry>(key, entry))) {
            return TicketRedemption.Invalid;
        }

        return new TicketRedemption(TicketRedemptionStatus.Redeemed, entry.AccountId, entry.ExpiresAtUtc);
    }

    private void PruneExpired(DateTimeOffset now) {
        foreach (var (key, entry) in tickets) {
            if (now >= entry.ExpiresAtUtc) {
                tickets.TryRemove(new KeyValuePair<string, TicketEntry>(key, entry));
            }
        }
    }

    private void EnsureCapacity(DateTimeOffset now) {
        while (tickets.Count >= maxOutstanding) {
            string? oldestKey = null;
            TicketEntry? oldest = null;
            foreach (var (key, entry) in tickets) {
                if (oldest is null || entry.ExpiresAtUtc < oldest.ExpiresAtUtc) {
                    oldest = entry;
                    oldestKey = key;
                }
            }

            if (oldest is null || oldestKey is null) {
                break;
            }

            if (!tickets.TryRemove(new KeyValuePair<string, TicketEntry>(oldestKey, oldest))) {
                // Another caller removed it; re-check the count.
                if (tickets.Count < maxOutstanding) {
                    break;
                }
            }
        }
    }

    private static bool TryCanonicalize(string? ticket, out string canonical) {
        canonical = string.Empty;
        if (string.IsNullOrEmpty(ticket) || ticket.Length != TicketTextLength) {
            return false;
        }

        Span<byte> decoded = stackalloc byte[TicketSizeBytes];
        if (!Base64Url.TryDecodeFromChars(ticket, decoded, out var written) || written != TicketSizeBytes) {
            return false;
        }

        // Only the exact canonical spelling of the random bytes matches; alternative encodings of the same bytes do not.
        canonical = Base64Url.EncodeToString(decoded);
        return string.Equals(canonical, ticket, StringComparison.Ordinal);
    }

    private static string Hash(string canonicalTicket) {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(canonicalTicket));
        return Convert.ToHexString(digest);
    }

    /// <summary>Stored form of one ticket: the account it proves, and until when. The plaintext ticket is never kept.</summary>
    private sealed class TicketEntry {
        public TicketEntry(long accountId, DateTimeOffset expiresAtUtc) {
            AccountId = accountId;
            ExpiresAtUtc = expiresAtUtc;
        }

        public long AccountId { get; }

        public DateTimeOffset ExpiresAtUtc { get; }
    }
}

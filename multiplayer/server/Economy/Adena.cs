namespace Server.Economy;

/// <summary>
/// Rules for the character currency (adena, Phase 3-1).
/// </summary>
/// <remarks>
/// Adena is one non-negative 64-bit integer per character. It is changed only on the server: the shop handler
/// (<see cref="Server.Helpers.Shop"/>) moves it as part of a purchase or a sale, and the persistence layer restores it
/// when a character loads. The client is told the balance for display only and no packet carries an amount the server
/// then trusts.
/// <para>
/// Two failure modes are closed here instead of at every call site: a balance can never go negative (a purchase first
/// checks the price against the balance), and it can never overflow (every add saturates at
/// <see cref="MaxBalance"/>, which is far above any amount the shop can charge or pay).
/// </para>
/// </remarks>
public static class Adena {
    /// <summary>
    /// Largest balance a character can hold. One quadrillion coins is unreachable through the shop (nine digits per
    /// single transaction), so this bound exists to keep arithmetic away from <see cref="long.MaxValue"/>.
    /// </summary>
    public const long MaxBalance = 1_000_000_000_000_000L;

    /// <summary>Balance a new character starts with.</summary>
    public const long StartingBalance = 0;

    /// <summary>Forces a stored or computed amount into the legal range <c>0..<see cref="MaxBalance"/></c>.</summary>
    public static long Clamp(long value) {
        if (value < 0) {
            return 0;
        }

        return value > MaxBalance ? MaxBalance : value;
    }

    /// <summary>
    /// Adds <paramref name="delta"/> to <paramref name="balance"/> without overflowing or going negative.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when the balance changed; <see langword="false"/> when the delta was zero or negative, or
    /// the balance was already at <see cref="MaxBalance"/> (in that case <paramref name="result"/> is the unchanged
    /// balance and no coins are invented).
    /// </returns>
    public static bool TryAdd(long balance, long delta, out long result) {
        balance = Clamp(balance);
        result = balance;
        if (delta <= 0 || balance >= MaxBalance) {
            return false;
        }

        // Saturate the delta first so balance + delta can never wrap around.
        var room = MaxBalance - balance;
        result = delta >= room ? MaxBalance : balance + delta;
        return true;
    }

    /// <summary>
    /// Subtracts <paramref name="cost"/> when the balance can pay it, leaving the balance untouched otherwise.
    /// </summary>
    public static bool TrySpend(long balance, long cost, out long result) {
        balance = Clamp(balance);
        result = balance;
        if (cost <= 0 || cost > balance) {
            return false;
        }

        result = balance - cost;
        return true;
    }
}

namespace Server.Tests.Infrastructure;

/// <summary>
/// A <see cref="TimeProvider"/> whose UTC now only moves when a test moves it, so account timestamps are exact instead of
/// "somewhere around now".
/// </summary>
internal sealed class ManualTimeProvider : TimeProvider {
    public ManualTimeProvider(DateTimeOffset utcNow) {
        UtcNow = utcNow;
    }

    /// <summary>Instant returned by <see cref="GetUtcNow"/>.</summary>
    public DateTimeOffset UtcNow { get; set; }

    public override DateTimeOffset GetUtcNow() => UtcNow;

    /// <summary>Moves the clock forward by <paramref name="delta"/>.</summary>
    public void Advance(TimeSpan delta) => UtcNow += delta;
}

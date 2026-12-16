using Server.Auth;

namespace Server.Tests.Infrastructure;

/// <summary>Shared constants for the auth tests: a fast (but still policy-compliant) hasher and a fixed start instant.</summary>
internal static class AuthTestDefaults {
    /// <summary>
    /// Hasher at the project's iteration floor. Production uses <see cref="Pbkdf2PasswordHasher.Default"/> (210,000);
    /// tests only need the same format and constant-time path, not the same wall-clock cost.
    /// </summary>
    public static Pbkdf2PasswordHasher Hasher { get; } = new(Pbkdf2PasswordHasher.MinimumIterations);

    /// <summary>Fixed instant used for created-at assertions.</summary>
    public static DateTimeOffset StartUtc { get; } = new(2026, 12, 17, 7, 0, 0, TimeSpan.Zero);

    /// <summary>A password that satisfies the default policy.</summary>
    public const string Password = "correct horse battery";
}

using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Server.Auth;

/// <summary>
/// PBKDF2-HMAC-SHA512 password hasher built on <see cref="Rfc2898DeriveBytes"/> from the .NET runtime (no third-party
/// crypto dependency), with a per-password random salt and a self-describing encoded hash.
/// </summary>
/// <remarks>
/// <para>
/// Encoded hash format, stored verbatim in <c>accounts.password_hash</c>:
/// </para>
/// <code>
/// $pbkdf2-sha512$v1$i=210000$&lt;base64 salt&gt;$&lt;base64 derived key&gt;
/// </code>
/// <para>
/// The algorithm, format version, iteration count, and salt all travel with the hash, so raising the cost later only
/// changes what new hashes look like: old hashes still verify against their own parameters and come back as
/// <see cref="PasswordVerificationResult.SuccessRehashNeeded"/> so the login path can upgrade them.
/// </para>
/// <para>
/// Argon2id would be the stronger default, but the only .NET implementation reachable from NuGet here
/// (<c>Konscious.Security.Cryptography.Argon2</c>) is an unmaintained third-party package. PBKDF2-HMAC-SHA512 at the
/// OWASP cost (210,000 iterations) needs nothing beyond the runtime and is what this class ships; exchanging it for an
/// Argon2id implementation later is a change to this one class, because callers only know <see cref="IPasswordHasher"/>.
/// </para>
/// </remarks>
public sealed class Pbkdf2PasswordHasher : IPasswordHasher {
    /// <summary>Algorithm identifier embedded in every encoded hash.</summary>
    public const string Algorithm = "pbkdf2-sha512";

    /// <summary>Format version embedded in every encoded hash; bump when the encoding changes.</summary>
    public const string FormatVersion = "v1";

    /// <summary>Iteration count for new hashes (OWASP's current recommendation for PBKDF2-HMAC-SHA512).</summary>
    public const int DefaultIterations = 210_000;

    /// <summary>Lowest iteration count this build accepts or produces; the project floor is 100,000.</summary>
    public const int MinimumIterations = 100_000;

    /// <summary>Upper bound accepted when reading a stored hash, so one corrupt row cannot pin a CPU for minutes.</summary>
    public const int MaximumIterations = 5_000_000;

    /// <summary>Salt length in bytes for new hashes.</summary>
    public const int SaltSizeBytes = 16;

    /// <summary>Derived key length in bytes for new hashes.</summary>
    public const int HashSizeBytes = 32;

    private readonly int iterations;

    /// <summary>Process-wide hasher used by the server unless a test supplies its own.</summary>
    public static Pbkdf2PasswordHasher Default { get; } = new();

    /// <summary>Creates a hasher that produces hashes with <paramref name="iterations"/> rounds.</summary>
    /// <param name="iterations">Iteration count; at least <see cref="MinimumIterations"/> and at most <see cref="MaximumIterations"/>.</param>
    public Pbkdf2PasswordHasher(int iterations = DefaultIterations) {
        ArgumentOutOfRangeException.ThrowIfLessThan(iterations, MinimumIterations);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(iterations, MaximumIterations);
        this.iterations = iterations;
    }

    /// <summary>Iteration count this hasher writes into new hashes.</summary>
    public int Iterations => iterations;

    /// <inheritdoc />
    public string Hash(string password) {
        ArgumentNullException.ThrowIfNull(password);
        var salt = RandomNumberGenerator.GetBytes(SaltSizeBytes);
        var derivedKey = Derive(password, salt, iterations, HashSizeBytes);
        return string.Concat(
            "$",
            Algorithm,
            "$",
            FormatVersion,
            "$i=",
            iterations.ToString(CultureInfo.InvariantCulture),
            "$",
            Convert.ToBase64String(salt),
            "$",
            Convert.ToBase64String(derivedKey));
    }

    /// <inheritdoc />
    /// <remarks>
    /// A malformed or unknown hash answers <see cref="PasswordVerificationResult.Failed"/> instead of throwing: a single
    /// bad row must not turn a login attempt into a server error, and the caller's generic "invalid credentials" reply
    /// must stay indistinguishable from a wrong password.
    /// </remarks>
    public PasswordVerificationResult Verify(string password, string? encodedHash) {
        if (password is null || string.IsNullOrEmpty(encodedHash)) {
            return PasswordVerificationResult.Failed;
        }

        if (!TryParse(encodedHash, out var salt, out var expectedKey, out var storedIterations)) {
            return PasswordVerificationResult.Failed;
        }

        var derivedKey = Derive(password, salt, storedIterations, expectedKey.Length);
        if (!CryptographicOperations.FixedTimeEquals(derivedKey, expectedKey)) {
            return PasswordVerificationResult.Failed;
        }

        return storedIterations < iterations
            ? PasswordVerificationResult.SuccessRehashNeeded
            : PasswordVerificationResult.Success;
    }

    /// <summary>Reads the algorithm/version/iteration header of an encoded hash; used by diagnostics and tests.</summary>
    /// <param name="encodedHash">Hash string to inspect.</param>
    /// <param name="iterations">Iteration count recorded in the hash.</param>
    public static bool TryReadIterations(string? encodedHash, out int iterationsFromHash) {
        iterationsFromHash = 0;
        if (!TryParseHeader(encodedHash, out var parsedIterations)) {
            return false;
        }

        iterationsFromHash = parsedIterations;
        return true;
    }

    private static byte[] Derive(string password, byte[] salt, int iterationCount, int length) {
        var passwordBytes = Encoding.UTF8.GetBytes(password);
        try {
            return Rfc2898DeriveBytes.Pbkdf2(passwordBytes, salt, iterationCount, HashAlgorithmName.SHA512, length);
        } finally {
            CryptographicOperations.ZeroMemory(passwordBytes);
        }
    }

    private static bool TryParse(string encodedHash, out byte[] salt, out byte[] expectedKey, out int storedIterations) {
        salt = Array.Empty<byte>();
        expectedKey = Array.Empty<byte>();
        storedIterations = 0;

        var parts = encodedHash.Split('$');
        // "$" + algorithm + version + "i=n" + salt + hash, so the leading empty field makes six.
        if (parts.Length != 6 || parts[0].Length != 0) {
            return false;
        }

        if (!string.Equals(parts[1], Algorithm, StringComparison.Ordinal) ||
            !string.Equals(parts[2], FormatVersion, StringComparison.Ordinal)) {
            return false;
        }

        if (!TryParseIterations(parts[3], out storedIterations)) {
            return false;
        }

        if (!TryDecodeBase64(parts[4], SaltSizeBytes, 64, out salt) ||
            !TryDecodeBase64(parts[5], HashSizeBytes, 64, out expectedKey)) {
            return false;
        }

        return true;
    }

    private static bool TryParseHeader(string? encodedHash, out int storedIterations) {
        storedIterations = 0;
        if (string.IsNullOrEmpty(encodedHash) || !encodedHash.StartsWith('$')) {
            return false;
        }

        var parts = encodedHash.Split('$');
        return parts.Length >= 4 &&
            string.Equals(parts[1], Algorithm, StringComparison.Ordinal) &&
            string.Equals(parts[2], FormatVersion, StringComparison.Ordinal) &&
            TryParseIterations(parts[3], out storedIterations);
    }

    private static bool TryParseIterations(string field, out int parsedIterations) {
        parsedIterations = 0;
        if (!field.StartsWith("i=", StringComparison.Ordinal)) {
            return false;
        }

        if (!int.TryParse(field.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out var value)) {
            return false;
        }

        if (value < MinimumIterations || value > MaximumIterations) {
            return false;
        }

        parsedIterations = value;
        return true;
    }

    private static bool TryDecodeBase64(string field, int minimumLength, int maximumLength, out byte[] bytes) {
        bytes = Array.Empty<byte>();
        byte[] decoded;
        try {
            decoded = Convert.FromBase64String(field);
        } catch (FormatException) {
            return false;
        }

        if (decoded.Length < minimumLength || decoded.Length > maximumLength) {
            return false;
        }

        bytes = decoded;
        return true;
    }
}

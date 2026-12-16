namespace Server.Auth;

/// <summary>Result of checking a password against a stored hash.</summary>
public enum PasswordVerificationResult {
    /// <summary>The password does not match (or the stored hash could not be read).</summary>
    Failed = 0,

    /// <summary>The password matches the stored hash.</summary>
    Success = 1,

    /// <summary>
    /// The password matches, but the stored hash uses a weaker cost or an older algorithm than this hasher currently
    /// produces, so the caller should store a fresh hash for the account.
    /// </summary>
    SuccessRehashNeeded = 2,
}

/// <summary>
/// Hashes and verifies account passwords.
/// </summary>
/// <remarks>
/// Implementations must never store or return the plaintext, must salt every hash with fresh random bytes, must embed
/// the algorithm identifier, format version, parameters, and salt inside the encoded string (so a single column can hold
/// hashes produced by several generations of the hasher and each one still verifies), and must compare derived keys in
/// constant time.
/// </remarks>
public interface IPasswordHasher {
    /// <summary>Encodes <paramref name="password"/> into a self-describing hash string safe to store.</summary>
    /// <param name="password">Plaintext password; only this call ever sees it.</param>
    string Hash(string password);

    /// <summary>Checks <paramref name="password"/> against an encoded hash.</summary>
    /// <param name="password">Plaintext password to check.</param>
    /// <param name="encodedHash">Value previously produced by <see cref="Hash"/>; may be malformed and must not throw.</param>
    PasswordVerificationResult Verify(string password, string? encodedHash);
}

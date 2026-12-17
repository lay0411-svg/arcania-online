namespace Server.Auth;

/// <summary>
/// Account registration and credential checking — used by the HTTP login route, which exchanges valid credentials for a
/// one-time WebSocket ticket (Phase 1-3) instead of trusting an id a client sends.
/// </summary>
/// <remarks>
/// Kept free of WebSocket, HTTP, and database types so it can be driven directly from tests and reused by whatever
/// transport Phase 1-3 adds (a pre-connect ticket endpoint). It never logs or returns a password or a hash: failures come
/// back as <see cref="RegisterResult"/> / <see cref="LoginResult"/> with a message that is safe to show a player.
/// </remarks>
public interface IAuthService {
    /// <summary>
    /// Creates a new <see cref="AccountRole.Player"/> account after validating the username and password policy.
    /// </summary>
    /// <param name="username">Username as submitted by the player; validated and canonicalized internally.</param>
    /// <param name="password">Plaintext password; only the hash is stored.</param>
    /// <returns>The new account, or the reason registration was refused.</returns>
    Task<RegisterResult> RegisterAsync(string? username, string? password, CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks credentials and, on success, records the login time on the account.
    /// </summary>
    /// <param name="username">Username as submitted (any casing/whitespace accepted).</param>
    /// <param name="password">Plaintext password to verify.</param>
    /// <returns>The authenticated account, or <see cref="LoginError.InvalidCredentials"/> for every kind of mismatch.</returns>
    Task<LoginResult> LoginAsync(string? username, string? password, CancellationToken cancellationToken = default);
}

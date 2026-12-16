namespace Server.Auth;

/// <summary>
/// Persistence shape of an account row, including the password hash and the lookup key.
/// </summary>
/// <remarks>
/// Only <see cref="Server.Persistence.IAccountRepository"/> and <see cref="AuthService"/> should handle this type:
/// it exists so <see cref="Account"/> (what sessions and, later, tickets carry) can stay free of the hash.
/// </remarks>
/// <param name="AccountId">Database primary key.</param>
/// <param name="Username">Display spelling of the username.</param>
/// <param name="UsernameNormalized">Lookup key: trimmed, Unicode-normalized (KC), invariant lower-case username.</param>
/// <param name="PasswordHash">Versioned hash string produced by <see cref="IPasswordHasher.Hash"/>; never a plaintext password.</param>
/// <param name="Role">Authority the account holds.</param>
/// <param name="CreatedAtUtc">Row creation instant (UTC).</param>
/// <param name="UpdatedAtUtc">Last time the row was written (UTC).</param>
/// <param name="LastLoginAtUtc">Most recent successful login (UTC), or <see langword="null"/>.</param>
public sealed record StoredAccount(
    long AccountId,
    string Username,
    string UsernameNormalized,
    string PasswordHash,
    AccountRole Role,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    DateTimeOffset? LastLoginAtUtc) {
    /// <summary>Projects the row onto the hash-free <see cref="Account"/> the rest of the server uses.</summary>
    public Account ToAccount() => new(AccountId, Username, Role, CreatedAtUtc, LastLoginAtUtc);
}

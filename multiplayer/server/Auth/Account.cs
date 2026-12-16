namespace Server.Auth;

/// <summary>
/// One account as the rest of the server sees it: identity, authority, and timestamps — never the password hash.
/// </summary>
/// <remarks>
/// <see cref="StoredAccount"/> is the persistence shape (it carries the hash); this type is what
/// <see cref="IAuthService"/> hands back and what a session should hold, so a hash cannot leak into a log line, a
/// client message, or a save file by accident.
/// </remarks>
/// <param name="AccountId">Database primary key; stable for the lifetime of the account.</param>
/// <param name="Username">Display spelling of the username as it was registered (trimmed, case preserved).</param>
/// <param name="Role">Authority the account holds; <see cref="AccountRole.Player"/> unless granted.</param>
/// <param name="CreatedAtUtc">Instant the account row was created.</param>
/// <param name="LastLoginAtUtc">Instant of the most recent successful login, or <see langword="null"/> if it never logged in.</param>
public sealed record Account(
    long AccountId,
    string Username,
    AccountRole Role,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? LastLoginAtUtc) {
    /// <summary>True when the account holds GM authority.</summary>
    public bool IsGm => Role == AccountRole.Gm;
}

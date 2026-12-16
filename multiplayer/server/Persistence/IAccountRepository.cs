using Server.Auth;

namespace Server.Persistence;

/// <summary>Row to insert for a new account; the repository assigns <see cref="StoredAccount.AccountId"/>.</summary>
/// <param name="Username">Display spelling of the username (already validated and normalized by <see cref="AccountRules"/>).</param>
/// <param name="UsernameNormalized">Lookup key; unique across the table.</param>
/// <param name="PasswordHash">Encoded password hash; never a plaintext password.</param>
/// <param name="Role">Authority to grant the account.</param>
/// <param name="CreatedAtUtc">Creation instant (UTC).</param>
public sealed record NewAccount(
    string Username,
    string UsernameNormalized,
    string PasswordHash,
    AccountRole Role,
    DateTimeOffset CreatedAtUtc);

/// <summary>
/// Storage contract for accounts, independent of the database engine.
/// </summary>
/// <remarks>
/// <para>
/// Phase 1-1 ships a SQLite implementation (<see cref="SqliteAccountRepository"/>). The interface is deliberately
/// async and free of SQLite types so a PostgreSQL implementation can replace it without touching
/// <see cref="AuthService"/> or, later, the session/ticket code that resolves an account.
/// </para>
/// <para>
/// The same pattern is the intended home for a future <c>ICharacterRepository</c> (Phase 1-2): characters belong to an
/// <c>account_id</c>, so the account store is the table that phase hangs off.
/// </para>
/// </remarks>
public interface IAccountRepository {
    /// <summary>
    /// Creates the schema when it is missing and leaves an existing one untouched. Safe to call on every startup and
    /// more than once; throws when the store cannot be opened or written.
    /// </summary>
    Task InitializeAsync(CancellationToken cancellationToken = default);

    /// <summary>Schema version stored in the database, after <see cref="InitializeAsync"/>.</summary>
    Task<int> GetSchemaVersionAsync(CancellationToken cancellationToken = default);

    /// <summary>Finds an account by its canonical lookup key (<see cref="AccountRules.NormalizeUsername"/>).</summary>
    /// <param name="usernameNormalized">Canonical username; matched exactly, case already folded.</param>
    /// <returns>The stored row, or <see langword="null"/> when no account owns that key.</returns>
    Task<StoredAccount?> FindByNormalizedUsernameAsync(string usernameNormalized, CancellationToken cancellationToken = default);

    /// <summary>Finds an account by primary key; the lookup Phase 1-2 uses to attach characters to their owner.</summary>
    /// <param name="accountId">Value of <see cref="StoredAccount.AccountId"/>.</param>
    Task<StoredAccount?> FindByIdAsync(long accountId, CancellationToken cancellationToken = default);

    /// <summary>Inserts a new account and returns the stored row (with its assigned id).</summary>
    /// <exception cref="DuplicateUsernameException">Another row already owns <see cref="NewAccount.UsernameNormalized"/>.</exception>
    Task<StoredAccount> CreateAsync(NewAccount account, CancellationToken cancellationToken = default);

    /// <summary>Records a successful login on the account row.</summary>
    /// <param name="accountId">Account that logged in.</param>
    /// <param name="lastLoginAtUtc">Instant of the login (UTC); also becomes the row's update instant.</param>
    Task UpdateLastLoginAsync(long accountId, DateTimeOffset lastLoginAtUtc, CancellationToken cancellationToken = default);

    /// <summary>Replaces the stored password hash (used when a verification reports a rehash is due).</summary>
    /// <param name="accountId">Account to update.</param>
    /// <param name="passwordHash">New encoded hash from <see cref="IPasswordHasher.Hash"/>.</param>
    /// <param name="updatedAtUtc">Instant of the change (UTC).</param>
    Task UpdatePasswordHashAsync(long accountId, string passwordHash, DateTimeOffset updatedAtUtc, CancellationToken cancellationToken = default);
}

/// <summary>Raised by <see cref="IAccountRepository.CreateAsync"/> when the username lookup key is already taken.</summary>
public sealed class DuplicateUsernameException : Exception {
    /// <summary>Creates the exception for <paramref name="usernameNormalized"/>.</summary>
    public DuplicateUsernameException(string usernameNormalized)
        : base($"An account already exists for username key '{usernameNormalized}'.") {
        UsernameNormalized = usernameNormalized;
    }

    /// <summary>Lookup key that collided.</summary>
    public string UsernameNormalized { get; }
}

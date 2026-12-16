using System.Globalization;
using Microsoft.Data.Sqlite;
using Server.Auth;

namespace Server.Persistence;

/// <summary>
/// SQLite implementation of <see cref="IAccountRepository"/>: one file, one <c>accounts</c> table, no shared state
/// between calls.
/// </summary>
/// <remarks>
/// <para>
/// Every call opens its own pooled connection, so the repository is safe to use from several request/worker threads and
/// needs no lock around it. <c>busyTimeout</c> makes a writer wait for a competing writer instead of failing instantly;
/// the only writers here are registration, login bookkeeping, and — since Phase 1-2 — character saves in the same file.
/// </para>
/// <para>
/// Timestamps are written as ISO-8601 round-trip strings in UTC (<c>2026-12-17T07:08:09.1234567+00:00</c>): they sort
/// correctly as text, and PostgreSQL reads the same spelling as <c>timestamptz</c> when this store moves.
/// </para>
/// </remarks>
public sealed class SqliteAccountRepository : IAccountRepository {
    /// <summary>SQLite's generic constraint error code.</summary>
    private const int SqliteConstraintError = 19;

    /// <summary>SQLite's <c>SQLITE_CONSTRAINT_UNIQUE</c> extended error code.</summary>
    private const int SqliteUniqueConstraintError = 2067;

    private const string SelectColumns =
        "account_id, username, username_normalized, password_hash, role, created_at_utc, updated_at_utc, last_login_at_utc";

    private readonly string connectionString;

    /// <summary>Opens (and, on <see cref="InitializeAsync"/>, creates) the account database at <paramref name="databasePath"/>.</summary>
    /// <param name="databasePath">File path of the SQLite database; relative paths resolve against the current directory.</param>
    public SqliteAccountRepository(string databasePath) {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);

        DatabasePath = Path.GetFullPath(databasePath);
        connectionString = SqliteStore.BuildConnectionString(DatabasePath);
    }

    /// <summary>Absolute path of the database file this repository uses.</summary>
    public string DatabasePath { get; }

    /// <inheritdoc />
    /// <remarks>
    /// The whole store schema — accounts and, since Phase 1-2, characters — is applied by <see cref="SqliteStore"/>, which
    /// only runs the steps newer than the version already recorded, so a Phase 1-1 database upgrades to version 2 in
    /// place and a second boot changes nothing.
    /// </remarks>
    public Task InitializeAsync(CancellationToken cancellationToken = default) =>
        SqliteStore.InitializeAsync(DatabasePath, cancellationToken);

    /// <inheritdoc />
    public async Task<int> GetSchemaVersionAsync(CancellationToken cancellationToken = default) {
        await using var connection = await OpenAsync(cancellationToken);
        return await SqliteStore.ReadVersionAsync(connection, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<StoredAccount?> FindByNormalizedUsernameAsync(string usernameNormalized, CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrWhiteSpace(usernameNormalized);

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {SelectColumns} FROM {AccountSchema.AccountsTable} WHERE username_normalized = $username LIMIT 1;";
        command.Parameters.AddWithValue("$username", usernameNormalized);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadAccount(reader) : null;
    }

    /// <inheritdoc />
    public async Task<StoredAccount?> FindByIdAsync(long accountId, CancellationToken cancellationToken = default) {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {SelectColumns} FROM {AccountSchema.AccountsTable} WHERE account_id = $id LIMIT 1;";
        command.Parameters.AddWithValue("$id", accountId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadAccount(reader) : null;
    }

    /// <inheritdoc />
    public async Task<StoredAccount> CreateAsync(NewAccount account, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(account);

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            INSERT INTO {AccountSchema.AccountsTable}
                (username, username_normalized, password_hash, role, created_at_utc, updated_at_utc, last_login_at_utc)
            VALUES ($username, $usernameNormalized, $passwordHash, $role, $createdAt, $updatedAt, NULL)
            RETURNING account_id;
            """;
        command.Parameters.AddWithValue("$username", account.Username);
        command.Parameters.AddWithValue("$usernameNormalized", account.UsernameNormalized);
        command.Parameters.AddWithValue("$passwordHash", account.PasswordHash);
        command.Parameters.AddWithValue("$role", account.Role.ToDbValue());
        command.Parameters.AddWithValue("$createdAt", FormatTimestamp(account.CreatedAtUtc));
        command.Parameters.AddWithValue("$updatedAt", FormatTimestamp(account.CreatedAtUtc));

        try {
            var inserted = await command.ExecuteScalarAsync(cancellationToken);
            var accountId = Convert.ToInt64(inserted, CultureInfo.InvariantCulture);
            return new StoredAccount(
                accountId,
                account.Username,
                account.UsernameNormalized,
                account.PasswordHash,
                account.Role,
                account.CreatedAtUtc,
                account.CreatedAtUtc,
                LastLoginAtUtc: null);
        } catch (SqliteException ex) when (ex.SqliteErrorCode == SqliteConstraintError && ex.SqliteExtendedErrorCode == SqliteUniqueConstraintError) {
            throw new DuplicateUsernameException(account.UsernameNormalized);
        }
    }

    /// <inheritdoc />
    public async Task UpdateLastLoginAsync(long accountId, DateTimeOffset lastLoginAtUtc, CancellationToken cancellationToken = default) {
        var timestamp = FormatTimestamp(lastLoginAtUtc);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            UPDATE {AccountSchema.AccountsTable}
               SET last_login_at_utc = $lastLogin, updated_at_utc = $lastLogin
             WHERE account_id = $id;
            """;
        command.Parameters.AddWithValue("$lastLogin", timestamp);
        command.Parameters.AddWithValue("$id", accountId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task UpdatePasswordHashAsync(long accountId, string passwordHash, DateTimeOffset updatedAtUtc, CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrWhiteSpace(passwordHash);

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            UPDATE {AccountSchema.AccountsTable}
               SET password_hash = $passwordHash, updated_at_utc = $updatedAt
             WHERE account_id = $id;
            """;
        command.Parameters.AddWithValue("$passwordHash", passwordHash);
        command.Parameters.AddWithValue("$updatedAt", FormatTimestamp(updatedAtUtc));
        command.Parameters.AddWithValue("$id", accountId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken) =>
        SqliteStore.OpenAsync(connectionString, cancellationToken);

    private static StoredAccount ReadAccount(SqliteDataReader reader) {
        var accountId = reader.GetInt64(0);
        var username = reader.GetString(1);
        var usernameNormalized = reader.GetString(2);
        var passwordHash = reader.GetString(3);
        var roleText = reader.GetString(4);
        if (!AccountRoleExtensions.TryParseDbValue(roleText, out var role)) {
            throw new InvalidOperationException(
                $"Account {accountId} has an unknown role '{roleText}'; expected '{AccountRoleExtensions.PlayerDbValue}' or '{AccountRoleExtensions.GmDbValue}'.");
        }

        return new StoredAccount(
            accountId,
            username,
            usernameNormalized,
            passwordHash,
            role,
            ParseTimestamp(reader, 5),
            ParseTimestamp(reader, 6),
            reader.IsDBNull(7) ? null : ParseTimestamp(reader, 7));
    }

    private static DateTimeOffset ParseTimestamp(SqliteDataReader reader, int ordinal) {
        var text = reader.GetString(ordinal);
        if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)) {
            throw new InvalidOperationException($"Stored timestamp '{text}' is not an ISO-8601 instant.");
        }

        return parsed.ToUniversalTime();
    }

    private static string FormatTimestamp(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
}

using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Server.Persistence;

/// <summary>
/// The pieces every SQLite repository in this store shares: one connection string shape, one way to open a connection,
/// and one place that applies <see cref="AccountSchema"/> migrations.
/// </summary>
/// <remarks>
/// Accounts and characters live in the same file and therefore in the same schema-version history. Keeping the schema
/// application here (instead of duplicating it in <see cref="SqliteAccountRepository"/> and
/// <see cref="SqliteCharacterRepository"/>) is what makes "the first repository to start migrates, the second sees the
/// result" true even if the order of startup calls changes later.
/// </remarks>
internal static class SqliteStore {
    /// <summary>
    /// How long a writer waits for a competing writer before failing. Registration, login bookkeeping, and character
    /// saves are all short writes; a long wait only hides a stuck process, so it is bounded.
    /// </summary>
    private const int BusyTimeoutSeconds = 15;

    /// <summary>Connection string for <paramref name="databasePath"/>; the file is created when it is missing.</summary>
    public static string BuildConnectionString(string databasePath) =>
        new SqliteConnectionStringBuilder {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true,
            DefaultTimeout = BusyTimeoutSeconds,
        }.ToString();

    /// <summary>Opens a connection, disposing it if opening fails so a failed attempt cannot leak a handle.</summary>
    public static async Task<SqliteConnection> OpenAsync(string connectionString, CancellationToken cancellationToken) {
        var connection = new SqliteConnection(connectionString);
        try {
            await connection.OpenAsync(cancellationToken);
            return connection;
        } catch {
            await connection.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Creates the database directory, switches the file to write-ahead logging, and applies every schema step newer
    /// than the version recorded in <c>schema_meta</c>, all inside one transaction.
    /// </summary>
    /// <param name="databasePath">Absolute or relative path of the SQLite file.</param>
    /// <param name="cancellationToken">Cancels the migration.</param>
    /// <returns>The schema version the database holds afterwards.</returns>
    /// <exception cref="SqliteException">A statement failed; the transaction is rolled back and the version stays put.</exception>
    public static async Task<int> InitializeAsync(string databasePath, CancellationToken cancellationToken) {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);

        var directory = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrEmpty(directory)) {
            Directory.CreateDirectory(directory);
        }

        await using var connection = await OpenAsync(BuildConnectionString(databasePath), cancellationToken);

        // Write-ahead logging lets a reader (a character lookup) run while a login writes; the setting is persisted in
        // the file, so this is a one-time upgrade for a fresh database and a no-op afterwards.
        await using (var pragma = connection.CreateCommand()) {
            pragma.CommandText = "PRAGMA journal_mode = WAL;";
            await pragma.ExecuteScalarAsync(cancellationToken);
        }

        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var version = await ReadVersionAsync(connection, transaction, cancellationToken);
        foreach (var migration in AccountSchema.Migrations.Where(step => step.Version > version).OrderBy(step => step.Version)) {
            foreach (var statement in migration.Statements) {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = statement;
                await command.ExecuteNonQueryAsync(cancellationToken);
            }

            await using var versionCommand = connection.CreateCommand();
            versionCommand.Transaction = transaction;
            versionCommand.CommandText = $"""
                INSERT INTO {AccountSchema.SchemaMetaTable} (key, value) VALUES ($key, $version)
                ON CONFLICT (key) DO UPDATE SET value = excluded.value;
                """;
            versionCommand.Parameters.AddWithValue("$key", AccountSchema.SchemaVersionKey);
            versionCommand.Parameters.AddWithValue("$version", migration.Version.ToString(CultureInfo.InvariantCulture));
            await versionCommand.ExecuteNonQueryAsync(cancellationToken);

            version = migration.Version;
        }

        await transaction.CommitAsync(cancellationToken);
        return version;
    }

    /// <summary>Schema version recorded in the database, or 0 when the marker row is missing or unreadable.</summary>
    public static async Task<int> ReadVersionAsync(SqliteConnection connection, CancellationToken cancellationToken) {
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT value FROM {AccountSchema.SchemaMetaTable} WHERE key = $key LIMIT 1;";
        command.Parameters.AddWithValue("$key", AccountSchema.SchemaVersionKey);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is string text && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var version)
            ? version
            : 0;
    }

    private static async Task<int> ReadVersionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken) {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT value FROM {AccountSchema.SchemaMetaTable} WHERE key = $key LIMIT 1;";
        command.Parameters.AddWithValue("$key", AccountSchema.SchemaVersionKey);

        // The meta table itself is part of the first migration, so a brand-new file answers "no such table".
        try {
            var value = await command.ExecuteScalarAsync(cancellationToken);
            return value is string text && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var version)
                ? version
                : 0;
        } catch (SqliteException ex) when (ex.SqliteErrorCode == 1) {
            return 0;
        }
    }
}

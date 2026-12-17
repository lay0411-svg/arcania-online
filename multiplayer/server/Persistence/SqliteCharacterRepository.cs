using System.Globalization;
using Microsoft.Data.Sqlite;
using Server.Characters;

namespace Server.Persistence;

/// <summary>
/// SQLite implementation of <see cref="ICharacterRepository"/>: the <c>characters</c> table in the same database file the
/// account store uses.
/// </summary>
/// <remarks>
/// <para>
/// Every call opens its own pooled connection, so the repository is safe to use from the login path, the save path, and
/// the migrator at the same time. <c>foreign_keys</c> is switched on for these connections, so a character can never name
/// an <c>account_id</c> that does not exist.
/// </para>
/// <para>
/// Attribution is enforced by the query, not by the caller: every account-scoped statement carries
/// <c>AND account_id = $accountId</c>. An id that belongs to another account, or to an unclaimed legacy row (NULL
/// account), matches nothing and the caller gets <see langword="null"/> — the same answer as an id that was never issued.
/// </para>
/// </remarks>
public sealed class SqliteCharacterRepository : ICharacterRepository {
    /// <summary>SQLite's generic constraint error code.</summary>
    private const int SqliteConstraintError = 19;

    /// <summary>SQLite's <c>SQLITE_CONSTRAINT_UNIQUE</c> extended error code.</summary>
    private const int SqliteUniqueConstraintError = 2067;

    /// <summary>SQLite's <c>SQLITE_CONSTRAINT_FOREIGNKEY</c> extended error code.</summary>
    private const int SqliteForeignKeyConstraintError = 787;

    private const string SelectColumns =
        "character_id, account_id, character_name, character_name_normalized, legacy_network_id, is_legacy_unclaimed, " +
        "state_json, created_at_utc, updated_at_utc, last_played_at_utc, save_version";

    private readonly string connectionString;

    /// <summary>Opens (and, on <see cref="InitializeAsync"/>, creates) the store at <paramref name="databasePath"/>.</summary>
    /// <param name="databasePath">File path of the SQLite database; normally the account store's <c>auth.databasePath</c>.</param>
    public SqliteCharacterRepository(string databasePath) {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);

        DatabasePath = Path.GetFullPath(databasePath);
        connectionString = SqliteStore.BuildConnectionString(DatabasePath);
    }

    /// <summary>Absolute path of the database file this repository uses.</summary>
    public string DatabasePath { get; }

    /// <inheritdoc />
    public Task InitializeAsync(CancellationToken cancellationToken = default) =>
        SqliteStore.InitializeAsync(DatabasePath, cancellationToken);

    /// <inheritdoc />
    public async Task<int> GetSchemaVersionAsync(CancellationToken cancellationToken = default) {
        await using var connection = await OpenAsync(cancellationToken);
        return await SqliteStore.ReadVersionAsync(connection, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<Character> CreateAsync(NewCharacter character, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(character);

        var characterId = CharacterIds.NewId();
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            INSERT INTO {AccountSchema.CharactersTable}
                (character_id, account_id, legacy_network_id, character_name, character_name_normalized, state_json,
                 is_legacy_unclaimed, created_at_utc, updated_at_utc, last_played_at_utc)
            VALUES
                ($id, $accountId, NULL, $name, $nameKey, $state, 0, $createdAt, $createdAt, NULL);
            """;
        command.Parameters.AddWithValue("$id", characterId);
        command.Parameters.AddWithValue("$accountId", character.AccountId);
        command.Parameters.AddWithValue("$name", character.CharacterName);
        command.Parameters.AddWithValue("$nameKey", character.CharacterNameNormalized);
        command.Parameters.AddWithValue("$state", character.StateJson);
        command.Parameters.AddWithValue("$createdAt", FormatTimestamp(character.CreatedAtUtc));

        try {
            await command.ExecuteNonQueryAsync(cancellationToken);
        } catch (SqliteException ex) when (ex.SqliteErrorCode == SqliteConstraintError && ex.SqliteExtendedErrorCode == SqliteUniqueConstraintError) {
            throw new DuplicateCharacterNameException(character.CharacterNameNormalized);
        }

        return new Character(
            characterId,
            character.AccountId,
            character.CharacterName,
            character.CharacterNameNormalized,
            LegacyNetworkId: null,
            IsLegacyUnclaimed: false,
            character.StateJson,
            character.CreatedAtUtc,
            character.CreatedAtUtc,
            LastPlayedAtUtc: null,
            SaveVersion: 0);
    }

    /// <inheritdoc />
    public async Task<Character?> FindOwnedAsync(long accountId, string characterId, CancellationToken cancellationToken = default) {
        if (accountId <= 0 || !CharacterIds.IsValidId(characterId)) {
            return null;
        }

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {SelectColumns} FROM {AccountSchema.CharactersTable}
             WHERE character_id = $id AND account_id = $accountId
             LIMIT 1;
            """;
        command.Parameters.AddWithValue("$id", characterId);
        command.Parameters.AddWithValue("$accountId", accountId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadCharacter(reader) : null;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Character>> ListByAccountAsync(long accountId, CancellationToken cancellationToken = default) {
        if (accountId <= 0) {
            return Array.Empty<Character>();
        }

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {SelectColumns} FROM {AccountSchema.CharactersTable}
             WHERE account_id = $accountId
             ORDER BY character_name_normalized;
            """;
        command.Parameters.AddWithValue("$accountId", accountId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        var characters = new List<Character>();
        while (await reader.ReadAsync(cancellationToken)) {
            characters.Add(ReadCharacter(reader));
        }

        return characters;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Character>> ListAllAsync(CancellationToken cancellationToken = default) {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {SelectColumns} FROM {AccountSchema.CharactersTable}
             ORDER BY character_id;
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        var characters = new List<Character>();
        while (await reader.ReadAsync(cancellationToken)) {
            characters.Add(ReadCharacter(reader));
        }

        return characters;
    }

    /// <inheritdoc />
    public async Task<Character?> SaveOwnedAsync(long accountId, string characterId, SavedCharacterState state, CancellationToken cancellationToken = default) {
        var result = await SaveOwnedWithVersionAsync(accountId, characterId, state, state.ExpectedSaveVersion, cancellationToken);
        return result.Saved ? result.Character : null;
    }

    /// <inheritdoc />
    public async Task<CharacterSaveWriteResult> SaveOwnedWithVersionAsync(
        long accountId,
        string characterId,
        SavedCharacterState state,
        long? expectedSaveVersion,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(state);
        if (accountId <= 0 || !CharacterIds.IsValidId(characterId)) {
            return new CharacterSaveWriteResult(CharacterSaveWriteStatus.NotOwned, null);
        }

        var timestamp = FormatTimestamp(state.SavedAtUtc);
        await using var connection = await OpenAsync(cancellationToken);
        await using (var command = connection.CreateCommand()) {
            var versionClause = expectedSaveVersion.HasValue ? " AND save_version = $expectedVersion" : string.Empty;
            command.CommandText = $"""
                UPDATE {AccountSchema.CharactersTable}
                   SET state_json = $state,
                       character_name = $name,
                       character_name_normalized = $nameKey,
                       updated_at_utc = $savedAt,
                       last_played_at_utc = $savedAt,
                       save_version = save_version + 1
                 WHERE character_id = $id AND account_id = $accountId{versionClause};
                """;
            command.Parameters.AddWithValue("$state", state.StateJson);
            command.Parameters.AddWithValue("$name", state.CharacterName);
            command.Parameters.AddWithValue("$nameKey", state.CharacterNameNormalized);
            command.Parameters.AddWithValue("$savedAt", timestamp);
            command.Parameters.AddWithValue("$id", characterId);
            command.Parameters.AddWithValue("$accountId", accountId);
            if (expectedSaveVersion.HasValue) {
                command.Parameters.AddWithValue("$expectedVersion", expectedSaveVersion.Value);
            }

            try {
                var affected = await command.ExecuteNonQueryAsync(cancellationToken);
                if (affected == 0) {
                    var current = await FindOwnedAsync(accountId, characterId, cancellationToken);
                    return current is null
                        ? new CharacterSaveWriteResult(CharacterSaveWriteStatus.NotOwned, null)
                        : new CharacterSaveWriteResult(CharacterSaveWriteStatus.StaleVersion, current);
                }
            } catch (SqliteException ex) when (ex.SqliteErrorCode == SqliteConstraintError && ex.SqliteExtendedErrorCode == SqliteUniqueConstraintError) {
                // The account already owns a character with this name; the row is untouched.
                return new CharacterSaveWriteResult(CharacterSaveWriteStatus.NameConflict, null);
            }
        }

        var saved = await FindOwnedAsync(accountId, characterId, cancellationToken);
        return saved is null
            ? new CharacterSaveWriteResult(CharacterSaveWriteStatus.NotOwned, null)
            : new CharacterSaveWriteResult(CharacterSaveWriteStatus.Saved, saved);
    }

    /// <inheritdoc />
    public async Task<Character?> FindUnclaimedAsync(string characterId, CancellationToken cancellationToken = default) {
        if (!CharacterIds.IsValidId(characterId)) {
            return null;
        }

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {SelectColumns} FROM {AccountSchema.CharactersTable}
             WHERE character_id = $id AND account_id IS NULL AND is_legacy_unclaimed = 1
             LIMIT 1;
            """;
        command.Parameters.AddWithValue("$id", characterId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadCharacter(reader) : null;
    }

    /// <inheritdoc />
    public async Task<Character?> FindByLegacyNetworkIdAsync(string legacyNetworkId, CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrWhiteSpace(legacyNetworkId);

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {SelectColumns} FROM {AccountSchema.CharactersTable}
             WHERE legacy_network_id = $legacyId
             LIMIT 1;
            """;
        command.Parameters.AddWithValue("$legacyId", legacyNetworkId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadCharacter(reader) : null;
    }

    /// <inheritdoc />
    public async Task<Character> RegisterLegacyAsync(NewLegacyCharacter character, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(character);

        var characterId = CharacterIds.NewId();
        var timestamp = FormatTimestamp(character.CreatedAtUtc);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            INSERT INTO {AccountSchema.CharactersTable}
                (character_id, account_id, legacy_network_id, character_name, character_name_normalized, state_json,
                 is_legacy_unclaimed, created_at_utc, updated_at_utc, last_played_at_utc)
            VALUES
                ($id, NULL, $legacyId, $name, $nameKey, $state, 1, $createdAt, $createdAt, NULL);
            """;
        command.Parameters.AddWithValue("$id", characterId);
        command.Parameters.AddWithValue("$legacyId", character.LegacyNetworkId);
        command.Parameters.AddWithValue("$name", character.CharacterName);
        command.Parameters.AddWithValue("$nameKey", character.CharacterNameNormalized);
        command.Parameters.AddWithValue("$state", character.StateJson);
        command.Parameters.AddWithValue("$createdAt", timestamp);

        try {
            await command.ExecuteNonQueryAsync(cancellationToken);
        } catch (SqliteException ex) when (ex.SqliteErrorCode == SqliteConstraintError && ex.SqliteExtendedErrorCode == SqliteUniqueConstraintError) {
            throw new DuplicateLegacyCharacterException(character.LegacyNetworkId);
        } catch (SqliteException ex) when (ex.SqliteErrorCode == SqliteConstraintError && ex.SqliteExtendedErrorCode == SqliteForeignKeyConstraintError) {
            throw new InvalidOperationException(
                $"Legacy character '{character.LegacyNetworkId}' cannot be registered: the row would name a missing account.", ex);
        }

        return new Character(
            characterId,
            AccountId: null,
            character.CharacterName,
            character.CharacterNameNormalized,
            character.LegacyNetworkId,
            IsLegacyUnclaimed: true,
            character.StateJson,
            character.CreatedAtUtc,
            character.CreatedAtUtc,
            LastPlayedAtUtc: null,
            SaveVersion: 0);
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken) {
        var connection = await SqliteStore.OpenAsync(connectionString, cancellationToken);
        try {
            await using var pragma = connection.CreateCommand();
            pragma.CommandText = "PRAGMA foreign_keys = ON;";
            await pragma.ExecuteNonQueryAsync(cancellationToken);
            return connection;
        } catch {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static Character ReadCharacter(SqliteDataReader reader) {
        var characterId = reader.GetString(0);
        var accountId = reader.IsDBNull(1) ? (long?)null : reader.GetInt64(1);
        var name = reader.GetString(2);
        var nameKey = reader.GetString(3);
        var legacyNetworkId = reader.IsDBNull(4) ? null : reader.GetString(4);
        var isLegacyUnclaimed = reader.GetInt64(5) != 0;
        var stateJson = reader.GetString(6);

        return new Character(
            characterId,
            accountId,
            name,
            nameKey,
            legacyNetworkId,
            isLegacyUnclaimed,
            stateJson,
            ParseTimestamp(reader, 7),
            ParseTimestamp(reader, 8),
            reader.IsDBNull(9) ? null : ParseTimestamp(reader, 9),
            reader.GetInt64(10));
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

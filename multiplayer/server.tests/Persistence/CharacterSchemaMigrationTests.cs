using Microsoft.Data.Sqlite;
using Server.Auth;
using Server.Persistence;
using Server.Tests.Infrastructure;
using Xunit;

namespace Server.Tests.Persistence;

/// <summary>
/// Schema version 2 is a real migration, not a fresh create: a Phase 1-1 database (accounts only, version 1) has to
/// upgrade in place, keep every account row, and reach version 2 exactly once no matter how often the server restarts.
/// </summary>
public sealed class CharacterSchemaMigrationTests {
    [Fact]
    public async Task APhaseOneDatabase_UpgradesToVersionTwoAndKeepsItsAccounts() {
        using var store = new TempCharacterStore();
        await CreateVersionOneDatabaseAsync(store.DatabasePath);
        var before = await ReadAccountUsernamesAsync(store.DatabasePath);

        // The character store is the first thing to start in a server that predates the character table.
        var characters = store.ReopenCharacters();
        await characters.InitializeAsync();

        Assert.Equal(AccountSchema.CharactersVersion, await characters.GetSchemaVersionAsync());
        Assert.Equal(before, await ReadAccountUsernamesAsync(store.DatabasePath));
        Assert.True(await TableExistsAsync(store.DatabasePath, AccountSchema.CharactersTable));

        // The account still logs in with the password hash it had before the upgrade.
        var account = await store.Accounts.FindByNormalizedUsernameAsync("veteran");
        Assert.NotNull(account);
        Assert.Equal(AccountSchema.CharactersVersion, await store.Accounts.GetSchemaVersionAsync());
    }

    [Fact]
    public async Task InitializingTwice_DoesNotMigrateTwiceOrLoseRows() {
        using var store = await new TempCharacterStore().InitializeAsync();
        var account = await store.AddAccountAsync("Hero");
        var character = await store.Characters.CreateAsync(
            new NewCharacter(account.AccountId, "Aragorn", "aragorn", "{\"X\":1}", AuthTestDefaults.StartUtc));

        await store.Characters.InitializeAsync();
        await store.Accounts.InitializeAsync();
        var reopened = store.ReopenCharacters();
        await reopened.InitializeAsync();

        Assert.Equal(AccountSchema.CurrentVersion, await reopened.GetSchemaVersionAsync());
        var stored = await reopened.FindOwnedAsync(account.AccountId, character.CharacterId);
        Assert.NotNull(stored);
        Assert.Equal("{\"X\":1}", stored.StateJson);
        Assert.Single(await reopened.ListByAccountAsync(account.AccountId));
    }

    [Fact]
    public async Task AMigrationFailure_LeavesTheDatabaseAtItsPreviousVersionAndKeepsTheAccounts() {
        using var store = new TempCharacterStore();
        await CreateVersionOneDatabaseAsync(store.DatabasePath);

        // A pre-existing object with the name the migration wants to create but an incompatible shape makes step 2 fail
        // at the unique index. The transaction must roll back: version stays 1 and the account is untouched.
        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = store.DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString())) {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE characters (broken TEXT NOT NULL);";
            await command.ExecuteNonQueryAsync();
        }

        var characters = store.ReopenCharacters();
        await Assert.ThrowsAnyAsync<SqliteException>(() => characters.InitializeAsync());

        Assert.Equal(AccountSchema.AccountsVersion, await ReadVersionAsync(store.DatabasePath));
        Assert.Single(await ReadAccountUsernamesAsync(store.DatabasePath));
    }

    /// <summary>Builds exactly the database a Phase 1-1 server leaves behind: accounts at version 1, no character table.</summary>
    private static async Task CreateVersionOneDatabaseAsync(string databasePath) {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString());
        await connection.OpenAsync();
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync();
        foreach (var statement in AccountSchema.AccountsStatements) {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = statement;
            await command.ExecuteNonQueryAsync();
        }

        await using (var version = connection.CreateCommand()) {
            version.Transaction = transaction;
            version.CommandText = "INSERT INTO schema_meta (key, value) VALUES ('schema_version', '1');";
            await version.ExecuteNonQueryAsync();
        }

        await using (var account = connection.CreateCommand()) {
            account.Transaction = transaction;
            account.CommandText = """
                INSERT INTO accounts (username, username_normalized, password_hash, role, created_at_utc, updated_at_utc)
                VALUES ('Veteran', 'veteran', 'test-only-hash', 'player', '2026-12-10T00:00:00.0000000+00:00', '2026-12-10T00:00:00.0000000+00:00');
                """;
            await account.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
    }

    private static async Task<int> ReadVersionAsync(string databasePath) {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM schema_meta WHERE key = 'schema_version';";
        return int.Parse((string)(await command.ExecuteScalarAsync())!);
    }

    private static async Task<IReadOnlyList<string>> ReadAccountUsernamesAsync(string databasePath) {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT username FROM accounts ORDER BY username;";
        await using var reader = await command.ExecuteReaderAsync();
        var names = new List<string>();
        while (await reader.ReadAsync()) {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    private static async Task<bool> TableExistsAsync(string databasePath, string table) {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $name;";
        command.Parameters.AddWithValue("$name", table);
        return (long)(await command.ExecuteScalarAsync())! > 0;
    }
}

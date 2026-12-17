using Microsoft.Data.Sqlite;
using Server.Persistence;
using Server.Tests.Infrastructure;
using Xunit;

namespace Server.Tests.Persistence;

/// <summary>
/// Schema version 3 adds <c>characters.save_version</c>. A Phase 1-2 database (version 2) upgrades in place, keeps every
/// row, and every existing character starts at save version 0; running the migration again does nothing.
/// </summary>
public sealed class SaveVersionMigrationTests {
    [Fact]
    public async Task AVersionTwoDatabase_UpgradesToVersionThree_AddsSaveVersionAndKeepsRows() {
        using var store = new TempCharacterStore();
        await CreateVersionTwoDatabaseAsync(store.DatabasePath);

        var characters = store.ReopenCharacters();
        await characters.InitializeAsync();

        Assert.Equal(AccountSchema.CurrentVersion, await characters.GetSchemaVersionAsync());

        var stored = await characters.FindOwnedAsync(1, "0123456789abcdef0123456789abcdef");
        Assert.NotNull(stored);
        Assert.Equal("Aragorn", stored!.Name);
        Assert.Equal("{\"GameWorldId\":\"aresden\",\"X\":10,\"Y\":20}", stored.StateJson);
        Assert.Equal(0, stored.SaveVersion);

        // Upgrading again is a no-op.
        await characters.InitializeAsync();
        Assert.Equal(AccountSchema.CurrentVersion, await characters.GetSchemaVersionAsync());
        Assert.Equal(0, (await characters.FindOwnedAsync(1, "0123456789abcdef0123456789abcdef"))!.SaveVersion);
    }

    [Fact]
    public async Task AFreshStore_GetsTheColumnAndIncrementsItOnSave() {
        using var store = await new TempCharacterStore().InitializeAsync();
        var account = await store.AddAccountAsync("Hero");
        var created = await store.Characters.CreateAsync(
            new NewCharacter(account.AccountId, "Aragorn", "aragorn", "{\"GameWorldId\":\"aresden\",\"X\":1,\"Y\":2}", AuthTestDefaults.StartUtc));
        Assert.Equal(0, created.SaveVersion);

        var saved = await store.Characters.SaveOwnedAsync(
            account.AccountId,
            created.CharacterId,
            new SavedCharacterState("{\"GameWorldId\":\"aresden\",\"X\":3,\"Y\":4}", "Aragorn", "aragorn", AuthTestDefaults.StartUtc.AddMinutes(1)));

        Assert.NotNull(saved);
        Assert.Equal(1, saved!.SaveVersion);
        Assert.Equal(1, (await store.Characters.FindOwnedAsync(account.AccountId, created.CharacterId))!.SaveVersion);
    }

    /// <summary>Builds exactly the database a Phase 1-2 server leaves behind: schema version 2, no save_version column.</summary>
    private static async Task CreateVersionTwoDatabaseAsync(string databasePath) {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString());
        await connection.OpenAsync();
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync();
        foreach (var statement in AccountSchema.AccountsStatements.Concat(AccountSchema.CharactersStatements)) {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = statement;
            await command.ExecuteNonQueryAsync();
        }

        await using (var version = connection.CreateCommand()) {
            version.Transaction = transaction;
            version.CommandText = "INSERT INTO schema_meta (key, value) VALUES ('schema_version', '2');";
            await version.ExecuteNonQueryAsync();
        }

        await using (var seed = connection.CreateCommand()) {
            seed.Transaction = transaction;
            seed.CommandText = """
                INSERT INTO accounts (account_id, username, username_normalized, password_hash, role, created_at_utc, updated_at_utc)
                VALUES (1, 'Hero', 'hero', 'test-only-hash', 'player', '2026-12-10T00:00:00.0000000+00:00', '2026-12-10T00:00:00.0000000+00:00');
                INSERT INTO characters (character_id, account_id, legacy_network_id, character_name, character_name_normalized, state_json, is_legacy_unclaimed, created_at_utc, updated_at_utc, last_played_at_utc)
                VALUES ('0123456789abcdef0123456789abcdef', 1, NULL, 'Aragorn', 'aragorn', '{"GameWorldId":"aresden","X":10,"Y":20}', 0, '2026-12-10T00:00:00.0000000+00:00', '2026-12-10T00:00:00.0000000+00:00', NULL);
                """;
            await seed.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
    }
}

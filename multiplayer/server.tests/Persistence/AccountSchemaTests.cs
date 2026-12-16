using Microsoft.Data.Sqlite;
using Server.Auth;
using Server.Persistence;
using Server.Tests.Infrastructure;
using Xunit;

namespace Server.Tests.Persistence;

/// <summary>
/// The SQLite account store: schema creation is idempotent, roles default to least privilege, every column round-trips,
/// and the unique username index — not a read-then-write check — is what keeps one account per name.
/// </summary>
public sealed class AccountSchemaTests {
    private static NewAccount NewAccountFor(string username, AccountRole role = AccountRole.Player, DateTimeOffset? createdAt = null) {
        var normalized = AccountRules.NormalizeUsername(username);
        return new NewAccount(
            username.Trim(),
            normalized,
            AuthTestDefaults.Hasher.Hash(AuthTestDefaults.Password),
            role,
            createdAt ?? AuthTestDefaults.StartUtc);
    }

    [Fact]
    public async Task Initialize_CreatesTheSchemaAndRecordsTheVersion() {
        using var database = new TempAccountDatabase();
        var repository = database.CreateRepository();

        await repository.InitializeAsync();

        Assert.Equal(AccountSchema.CurrentVersion, await repository.GetSchemaVersionAsync());
        Assert.True(File.Exists(database.DatabasePath));

        await using var connection = database.OpenRawConnection();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' ORDER BY name;";
        await using var reader = await command.ExecuteReaderAsync();
        var tables = new List<string>();
        while (await reader.ReadAsync()) {
            tables.Add(reader.GetString(0));
        }

        Assert.Contains(AccountSchema.AccountsTable, tables);
        Assert.Contains(AccountSchema.CharactersTable, tables);
        Assert.Contains(AccountSchema.SchemaMetaTable, tables);
    }

    [Fact]
    public async Task Initialize_IsIdempotentAndKeepsExistingAccounts() {
        using var database = new TempAccountDatabase();
        var repository = await database.CreateInitializedRepositoryAsync();
        var created = await repository.CreateAsync(NewAccountFor("Hero"));

        // A second boot (the same server restarting) must not drop or duplicate anything.
        await repository.InitializeAsync();
        var reopened = await database.CreateInitializedRepositoryAsync();

        Assert.Equal(AccountSchema.CurrentVersion, await reopened.GetSchemaVersionAsync());
        var found = await reopened.FindByNormalizedUsernameAsync("hero");
        Assert.NotNull(found);
        Assert.Equal(created.AccountId, found.AccountId);
    }

    [Fact]
    public async Task Schema_DefaultsTheRoleToPlayerEvenForAHandWrittenInsert() {
        using var database = new TempAccountDatabase();
        var repository = await database.CreateInitializedRepositoryAsync();

        await using (var connection = database.OpenRawConnection()) {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO accounts (username, username_normalized, password_hash, created_at_utc, updated_at_utc)
                VALUES ('Manual', 'manual', 'hash', '2026-12-17T07:00:00.0000000+00:00', '2026-12-17T07:00:00.0000000+00:00');
                """;
            await command.ExecuteNonQueryAsync();
        }

        var stored = await repository.FindByNormalizedUsernameAsync("manual");
        Assert.NotNull(stored);
        Assert.Equal(AccountRole.Player, stored.Role);
    }

    [Fact]
    public async Task Schema_RefusesAnUnknownRole() {
        using var database = new TempAccountDatabase();
        await database.CreateInitializedRepositoryAsync();

        await using var connection = database.OpenRawConnection();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO accounts (username, username_normalized, password_hash, role, created_at_utc, updated_at_utc)
            VALUES ('Boss', 'boss', 'hash', 'admin', '2026-12-17T07:00:00.0000000+00:00', '2026-12-17T07:00:00.0000000+00:00');
            """;

        var error = await Assert.ThrowsAsync<SqliteException>(() => command.ExecuteNonQueryAsync());
        Assert.Equal(19, error.SqliteErrorCode); // SQLITE_CONSTRAINT
    }

    [Fact]
    public async Task Create_ThenFind_RoundTripsEveryColumn() {
        using var database = new TempAccountDatabase();
        var repository = await database.CreateInitializedRepositoryAsync();
        var createdAt = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(9)); // stored as UTC

        var created = await repository.CreateAsync(NewAccountFor("Guild.Master", AccountRole.Gm, createdAt));

        Assert.True(created.AccountId > 0);
        Assert.Equal(createdAt.ToUniversalTime(), created.CreatedAtUtc);
        Assert.Null(created.LastLoginAtUtc);

        var found = await repository.FindByIdAsync(created.AccountId);
        Assert.NotNull(found);
        Assert.Equal(created.AccountId, found.AccountId);
        Assert.Equal("Guild.Master", found.Username);
        Assert.Equal("guild.master", found.UsernameNormalized);
        Assert.Equal(AccountRole.Gm, found.Role);
        Assert.Equal(createdAt.ToUniversalTime(), found.CreatedAtUtc);
        Assert.Equal(createdAt.ToUniversalTime(), found.UpdatedAtUtc);
        Assert.Null(found.LastLoginAtUtc);

        var byName = await repository.FindByNormalizedUsernameAsync("guild.master");
        Assert.NotNull(byName);
        Assert.Equal(created.AccountId, byName.AccountId);
        Assert.StartsWith("$pbkdf2-sha512$v1$", byName.PasswordHash);
    }

    [Fact]
    public async Task Create_RefusesASecondAccountForTheSameNormalizedUsername() {
        using var database = new TempAccountDatabase();
        var repository = await database.CreateInitializedRepositoryAsync();
        await repository.CreateAsync(NewAccountFor("Hero"));

        var error = await Assert.ThrowsAsync<DuplicateUsernameException>(
            () => repository.CreateAsync(NewAccountFor("HERO")));

        Assert.Equal("hero", error.UsernameNormalized);
    }

    [Fact]
    public async Task UpdateLastLogin_PersistsTheInstantAndTheUpdateTime() {
        using var database = new TempAccountDatabase();
        var repository = await database.CreateInitializedRepositoryAsync();
        var created = await repository.CreateAsync(NewAccountFor("Hero"));
        var loginAt = AuthTestDefaults.StartUtc.AddHours(5);

        await repository.UpdateLastLoginAsync(created.AccountId, loginAt);

        var found = await repository.FindByIdAsync(created.AccountId);
        Assert.NotNull(found);
        Assert.Equal(loginAt, found.LastLoginAtUtc);
        Assert.Equal(loginAt, found.UpdatedAtUtc);
    }

    [Fact]
    public async Task UpdatePasswordHash_ReplacesTheStoredHash() {
        using var database = new TempAccountDatabase();
        var repository = await database.CreateInitializedRepositoryAsync();
        var created = await repository.CreateAsync(NewAccountFor("Hero"));
        var replacement = AuthTestDefaults.Hasher.Hash("a different secret");

        await repository.UpdatePasswordHashAsync(created.AccountId, replacement, AuthTestDefaults.StartUtc.AddDays(1));

        var found = await repository.FindByIdAsync(created.AccountId);
        Assert.NotNull(found);
        Assert.Equal(replacement, found.PasswordHash);
        Assert.Equal(PasswordVerificationResult.Success, AuthTestDefaults.Hasher.Verify("a different secret", found.PasswordHash));
    }

    [Fact]
    public async Task Find_ReturnsNullForAnUnknownAccount() {
        using var database = new TempAccountDatabase();
        var repository = await database.CreateInitializedRepositoryAsync();

        Assert.Null(await repository.FindByNormalizedUsernameAsync("nobody"));
        Assert.Null(await repository.FindByIdAsync(987_654));
    }

    [Fact]
    public void ToAccount_LeavesThePasswordHashBehind() {
        var stored = new StoredAccount(
            7,
            "Hero",
            "hero",
            "$pbkdf2-sha512$v1$i=100000$c2FsdA==$aGFzaA==",
            AccountRole.Player,
            AuthTestDefaults.StartUtc,
            AuthTestDefaults.StartUtc,
            null);

        var account = stored.ToAccount();

        Assert.Equal(7, account.AccountId);
        Assert.Equal("Hero", account.Username);
        Assert.Equal(AccountRole.Player, account.Role);
        Assert.False(account.IsGm);
        Assert.DoesNotContain("pbkdf2", account.ToString(), StringComparison.OrdinalIgnoreCase);
    }
}

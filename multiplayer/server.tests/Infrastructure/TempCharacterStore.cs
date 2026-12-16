using Microsoft.Data.Sqlite;
using Server.Auth;
using Server.Persistence;

namespace Server.Tests.Infrastructure;

/// <summary>
/// A throwaway store database with both repositories over the same file, plus helpers to seed accounts.
/// </summary>
/// <remarks>
/// Characters and accounts share one schema, so a character test needs an account row to own anything (the character
/// table's foreign key sees to that). Wrapping <see cref="TempAccountDatabase"/> keeps the cleanup rule in one place:
/// pooled SQLite handles are cleared before the directory is removed.
/// </remarks>
internal sealed class TempCharacterStore : IDisposable {
    private readonly TempAccountDatabase database = new();

    public TempCharacterStore() {
        Accounts = new SqliteAccountRepository(DatabasePath);
        Characters = new SqliteCharacterRepository(DatabasePath);
    }

    /// <summary>Absolute path of the database file both repositories open.</summary>
    public string DatabasePath => database.DatabasePath;

    /// <summary>Directory holding the database file.</summary>
    public string DirectoryPath => database.DirectoryPath;

    /// <summary>Account repository over the shared file.</summary>
    public SqliteAccountRepository Accounts { get; }

    /// <summary>Character repository over the shared file.</summary>
    public SqliteCharacterRepository Characters { get; }

    /// <summary>Applies the schema (version 2) and returns this store for chaining.</summary>
    public async Task<TempCharacterStore> InitializeAsync() {
        await Characters.InitializeAsync();
        return this;
    }

    /// <summary>Creates a player account and returns the stored row (with its assigned id).</summary>
    /// <param name="username">Username to register; unique per test.</param>
    /// <param name="role">Role to grant; <see cref="AccountRole.Player"/> by default.</param>
    public async Task<StoredAccount> AddAccountAsync(string username, AccountRole role = AccountRole.Player) {
        await Accounts.InitializeAsync();
        return await Accounts.CreateAsync(new NewAccount(
            username.Trim(),
            AccountRules.NormalizeUsername(username),
            "test-only-hash",
            role,
            AuthTestDefaults.StartUtc));
    }

    /// <summary>A second repository instance over the same file, as a restarted server would open.</summary>
    public SqliteCharacterRepository ReopenCharacters() => new(DatabasePath);

    /// <summary>Opens a raw connection for tests that inspect the schema or write rows by hand.</summary>
    public SqliteConnection OpenRawConnection() => database.OpenRawConnection();

    public void Dispose() => database.Dispose();
}

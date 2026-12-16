using Microsoft.Data.Sqlite;
using Server.Persistence;

namespace Server.Tests.Infrastructure;

/// <summary>
/// A throwaway account database in a unique temp directory, plus the repository that opens it.
/// </summary>
/// <remarks>
/// Every auth test gets its own file so suites can run in parallel and no test can see another's accounts. Disposal
/// clears the SQLite connection pool first: pooled handles keep the file open on Linux, and deleting the directory
/// while one is held fails.
/// </remarks>
internal sealed class TempAccountDatabase : IDisposable {
    public TempAccountDatabase() {
        DirectoryPath = Path.Combine(Path.GetTempPath(), "arcania-auth-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(DirectoryPath);
        DatabasePath = Path.Combine(DirectoryPath, "accounts.test.db");
    }

    /// <summary>Unique directory holding <see cref="DatabasePath"/>.</summary>
    public string DirectoryPath { get; }

    /// <summary>Database file the repository under test opens.</summary>
    public string DatabasePath { get; }

    /// <summary>Repository over the temp file; schema is not applied until <see cref="IAccountRepository.InitializeAsync"/> runs.</summary>
    public SqliteAccountRepository CreateRepository() => new(DatabasePath);

    /// <summary>Repository whose schema has already been applied.</summary>
    public async Task<SqliteAccountRepository> CreateInitializedRepositoryAsync() {
        var repository = CreateRepository();
        await repository.InitializeAsync();
        return repository;
    }

    /// <summary>Opens a raw connection so a test can inspect or write the schema directly.</summary>
    public SqliteConnection OpenRawConnection() {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString());
        connection.Open();
        return connection;
    }

    public void Dispose() {
        SqliteConnection.ClearAllPools();
        try {
            if (Directory.Exists(DirectoryPath)) {
                Directory.Delete(DirectoryPath, recursive: true);
            }
        } catch (IOException) {
            // A lingering handle in a temp directory is not worth failing a test over.
        }
    }
}

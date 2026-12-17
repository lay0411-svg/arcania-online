using Server.Auth;
using Server.Persistence;

namespace Server.Characters;

/// <summary>What the server holds after the character store came up.</summary>
/// <param name="Characters">Character store, for lookups that carry an account id (Phase 1-3 login).</param>
/// <param name="Service">Use cases built over that store.</param>
/// <param name="SchemaVersion">Schema version read back from the database (2 once the character table exists).</param>
/// <param name="Migration">Result of scanning the JSON save directory, or <see langword="null"/> when the scan itself failed.</param>
/// <param name="MigrationError">Why the scan failed, when it did; the server keeps running either way.</param>
public sealed record CharacterServices(
    ICharacterRepository Characters,
    CharacterService Service,
    int SchemaVersion,
    LegacyMigrationReport? Migration,
    string? MigrationError);

/// <summary>
/// Brings the character store up from <c>Settings.json</c>: opens the same database the account store uses, applies schema
/// version 2, and registers any character save files that are not in the store yet.
/// </summary>
/// <remarks>
/// <para>
/// Phase 1-3 makes this store the single source of character reads and saves; the bootstrap still preserves every existing
/// JSON save as an unclaimed character (never guessing an owner). A migration failure is logged rather than fatal: the
/// game must keep working even if a legacy file is unreadable, and the audit reports what was skipped.
/// </para>
/// <para>
/// The database path is resolved exactly the way <see cref="AuthBootstrap"/> resolves it, so both halves of the store are
/// one file no matter which one starts first.
/// </para>
/// </remarks>
public static class CharacterBootstrap {
    /// <summary>Starts the character store described by <paramref name="settings"/>.</summary>
    /// <param name="settings">Server settings; the <c>auth.databasePath</c> and <c>charactersDirectory</c> fields are used.</param>
    /// <param name="charactersDirectory">Absolute directory holding the JSON character saves to preserve.</param>
    /// <param name="workingDirectory">Directory the database path resolves against; defaults to the process working directory.</param>
    /// <param name="clock">Clock for row and backup timestamps; defaults to <see cref="TimeProvider.System"/>.</param>
    /// <param name="log">Receives progress and failure lines for the server log.</param>
    /// <param name="cancellationToken">Cancels startup.</param>
    public static async Task<CharacterServices> StartAsync(
        SettingsConfig settings,
        string charactersDirectory,
        string? workingDirectory = null,
        TimeProvider? clock = null,
        Action<string>? log = null,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentException.ThrowIfNullOrWhiteSpace(charactersDirectory);

        var write = log ?? (_ => { });
        var baseDirectory = string.IsNullOrWhiteSpace(workingDirectory) ? Directory.GetCurrentDirectory() : workingDirectory;
        var databasePath = AuthBootstrap.ResolveDatabasePath(settings, baseDirectory);

        var repository = new SqliteCharacterRepository(databasePath);
        await repository.InitializeAsync(cancellationToken);
        var schemaVersion = await repository.GetSchemaVersionAsync(cancellationToken);

        var service = new CharacterService(repository, clock);
        var migrator = new LegacyCharacterMigrator(repository, clock, write);

        LegacyMigrationReport? migration = null;
        string? migrationError = null;
        try {
            migration = await migrator.MigrateAsync(charactersDirectory, cancellationToken);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException) {
            // A legacy directory that cannot be read or backed up must not stop the server: the SQLite store is the source
            // of truth, and the read-only audit reports any legacy file that could not be scanned.
            migrationError = ex.Message;
            write($"character migration skipped: {ex.Message}");
        }

        return new CharacterServices(repository, service, schemaVersion, migration, migrationError);
    }
}

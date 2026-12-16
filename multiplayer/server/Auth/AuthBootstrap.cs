using Server.Persistence;

namespace Server.Auth;

/// <summary>What the server holds after the account store came up: the repository, the auth service, and where the data lives.</summary>
/// <param name="Accounts">Account store, for lookups by id once sessions carry an <c>account_id</c> (Phase 1-2).</param>
/// <param name="Auth">Service used by the login/ticket path (Phase 1-3).</param>
/// <param name="DatabasePath">Absolute path of the account database file actually opened.</param>
/// <param name="SchemaVersion">Schema version read back from the database after initialization.</param>
public sealed record AuthServices(IAccountRepository Accounts, IAuthService Auth, string DatabasePath, int SchemaVersion);

/// <summary>
/// Brings the account store up from <c>Settings.json</c>: resolves <c>auth.databasePath</c>, opens the database, applies
/// the schema, and builds the service graph.
/// </summary>
/// <remarks>
/// This is the one place production code touches the filesystem layout of the account store, and it is a plain static
/// method (not a DI container registration) because the server wires its services by hand in <c>Server.cs</c>. Starting
/// twice is safe: <see cref="IAccountRepository.InitializeAsync"/> is idempotent and leaves existing accounts alone.
/// </remarks>
public static class AuthBootstrap {
    /// <summary>Starts the account store described by <paramref name="settings"/>.</summary>
    /// <param name="settings">Server settings; a missing or blank <c>auth</c> section falls back to the development path.</param>
    /// <param name="workingDirectory">Directory relative paths resolve against; defaults to the process working directory.</param>
    /// <param name="clock">Clock for login/creation timestamps; defaults to <see cref="TimeProvider.System"/>.</param>
    /// <param name="passwordHasher">Hasher to use; defaults to <see cref="Pbkdf2PasswordHasher.Default"/> (production cost).</param>
    public static async Task<AuthServices> StartAsync(
        SettingsConfig settings,
        string? workingDirectory = null,
        TimeProvider? clock = null,
        IPasswordHasher? passwordHasher = null,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(settings);

        var baseDirectory = string.IsNullOrWhiteSpace(workingDirectory) ? Directory.GetCurrentDirectory() : workingDirectory;
        var databasePath = ResolveDatabasePath(settings, baseDirectory);

        var repository = new SqliteAccountRepository(databasePath);
        await repository.InitializeAsync(cancellationToken);
        var schemaVersion = await repository.GetSchemaVersionAsync(cancellationToken);

        var service = new AuthService(
            repository,
            passwordHasher ?? Pbkdf2PasswordHasher.Default,
            clock ?? TimeProvider.System,
            settings.ResolveAuthPasswordMinLength());

        return new AuthServices(repository, service, databasePath, schemaVersion);
    }

    /// <summary>Absolute path of the account database for <paramref name="settings"/> under <paramref name="baseDirectory"/>.</summary>
    public static string ResolveDatabasePath(SettingsConfig settings, string baseDirectory) {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentException.ThrowIfNullOrWhiteSpace(baseDirectory);

        var configured = settings.ResolveAuthDatabasePath();
        return Path.IsPathRooted(configured)
            ? Path.GetFullPath(configured)
            : Path.GetFullPath(Path.Combine(baseDirectory, configured));
    }
}

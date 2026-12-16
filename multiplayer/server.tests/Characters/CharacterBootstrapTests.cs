using System.Text.Json;
using Server.Auth;
using Server.Characters;
using Server.Persistence;
using Server.Tests.Infrastructure;
using Xunit;

namespace Server.Tests.Characters;

/// <summary>
/// <see cref="CharacterBootstrap"/>: the startup path from <c>Settings.json</c> to a store at schema version 2 with the
/// existing JSON save files preserved — on the same database file the account store uses, safely on every restart.
/// </summary>
public sealed class CharacterBootstrapTests {
    [Fact]
    public async Task Start_CreatesTheStoreAtVersionTwoAndRegistersTheSaveDirectory() {
        using var root = new TempDirectory();
        var charactersDirectory = Path.Combine(root.Path, "Chars.dev");
        Directory.CreateDirectory(charactersDirectory);
        File.WriteAllText(
            Path.Combine(charactersDirectory, "player-1.json"),
            "{\"GameWorldId\": \"aresden\", \"X\": 149, \"Y\": 149, \"CharacterName\": \"OldHero\"}");

        var started = await CharacterBootstrap.StartAsync(
            SettingsWithAuth("Data/arcania.dev.db"),
            charactersDirectory,
            root.Path,
            new ManualTimeProvider(AuthTestDefaults.StartUtc));

        Assert.Equal(AccountSchema.CharactersVersion, started.SchemaVersion);
        Assert.True(File.Exists(Path.Combine(root.Path, "Data", "arcania.dev.db")));
        Assert.NotNull(started.Migration);
        Assert.Equal(1, started.Migration!.Migrated);
        Assert.NotNull(started.Migration.BackupDirectory);
        Assert.True(LegacyCharacterMigrator.VerifyBackup(charactersDirectory, started.Migration.BackupDirectory));

        var stored = await started.Characters.FindByLegacyNetworkIdAsync("player-1");
        Assert.NotNull(stored);
        Assert.Null(stored.AccountId);
        Assert.Equal("OldHero", stored.Name);

        // A character the store owns can be created through the same service the login path will use.
        var account = await InsertAccountAsync(started.Characters, "Hero");
        var created = await started.Service.CreateAsync(account, "Aragorn");
        Assert.True(created.Succeeded, created.Message);
    }

    [Fact]
    public async Task Start_Twice_RegistersNothingNewAndKeepsTheRows() {
        using var root = new TempDirectory();
        var charactersDirectory = Path.Combine(root.Path, "Chars.dev");
        Directory.CreateDirectory(charactersDirectory);
        File.WriteAllText(
            Path.Combine(charactersDirectory, "player-1.json"),
            "{\"GameWorldId\": \"aresden\", \"X\": 149, \"Y\": 149, \"CharacterName\": \"OldHero\"}");

        var first = await CharacterBootstrap.StartAsync(SettingsWithAuth("Data/arcania.dev.db"), charactersDirectory, root.Path, null);
        var firstRow = await first.Characters.FindByLegacyNetworkIdAsync("player-1");

        var second = await CharacterBootstrap.StartAsync(SettingsWithAuth("Data/arcania.dev.db"), charactersDirectory, root.Path, null);

        Assert.Equal(AccountSchema.CharactersVersion, second.SchemaVersion);
        Assert.NotNull(second.Migration);
        Assert.Equal(0, second.Migration!.Migrated);
        Assert.Equal(1, second.Migration.AlreadyRegistered);
        Assert.Null(second.Migration.BackupDirectory);
        var secondRow = await second.Characters.FindByLegacyNetworkIdAsync("player-1");
        Assert.NotNull(secondRow);
        Assert.Equal(firstRow!.CharacterId, secondRow.CharacterId);
        Assert.Single(Directory.GetDirectories(root.Path, "Chars.dev.backup.*"));
    }

    [Fact]
    public async Task Start_WithNoSaveDirectory_ReportsAnEmptyScanAndStillOpensTheStore() {
        using var root = new TempDirectory();

        var started = await CharacterBootstrap.StartAsync(
            SettingsWithAuth("Data/arcania.dev.db"),
            Path.Combine(root.Path, "Chars.dev"),
            root.Path,
            null);

        Assert.Equal(AccountSchema.CharactersVersion, started.SchemaVersion);
        Assert.NotNull(started.Migration);
        Assert.Equal(0, started.Migration!.ScannedFiles);
        Assert.Null(started.MigrationError);
    }

    [Fact]
    public async Task Start_UsesTheSameDatabaseAndSchemaAsTheAccountStore() {
        using var root = new TempDirectory();
        var settings = SettingsWithAuth("Data/arcania.dev.db");
        var charactersDirectory = Path.Combine(root.Path, "Chars.dev");
        Directory.CreateDirectory(charactersDirectory);

        var auth = await AuthBootstrap.StartAsync(settings, root.Path, new ManualTimeProvider(AuthTestDefaults.StartUtc), AuthTestDefaults.Hasher);
        var registered = await auth.Auth.RegisterAsync("Hero", AuthTestDefaults.Password);
        Assert.True(registered.Succeeded, registered.Message);

        var characters = await CharacterBootstrap.StartAsync(settings, charactersDirectory, root.Path, new ManualTimeProvider(AuthTestDefaults.StartUtc));

        Assert.Equal(auth.DatabasePath, ((SqliteCharacterRepository)characters.Characters).DatabasePath);
        Assert.Equal(AccountSchema.CurrentVersion, characters.SchemaVersion);
        Assert.Equal(AccountSchema.CurrentVersion, await auth.Accounts.GetSchemaVersionAsync());

        // The account registered before the character store started still logs in afterwards.
        var login = await auth.Auth.LoginAsync("Hero", AuthTestDefaults.Password);
        Assert.True(login.Succeeded, login.Message);
        var created = await characters.Service.CreateAsync(login.Account!.AccountId, "Aragorn");
        Assert.True(created.Succeeded, created.Message);
    }

    [Fact]
    public void ShippedGitignore_KeepsTheMigratorBackupsOutOfCommits() {
        // The backup folders hold copies of real character saves; they must never reach a public repository.
        var gitignore = File.ReadAllText(Path.Combine(TestRepository.Root, ".gitignore"));

        Assert.Contains("multiplayer/server/Chars.dev/", gitignore);
        Assert.Contains("multiplayer/server/Chars.dev.backup.*/", gitignore);
        Assert.Contains("multiplayer/server/Data/", gitignore);
    }

    [Fact]
    public void ShippedSettings_KeepTheCharacterStoreInsideTheIgnoredDataDirectory() {
        var settings = TestRepository.LoadConfig<SettingsConfig>("Settings.json");

        Assert.Equal("Data/arcania.dev.db", settings.ResolveAuthDatabasePath());
        Assert.Equal("Chars.dev", settings.ResolveCharactersDirectory());
    }

    /// <summary>Creates one account row directly, so a bootstrap test can own a character without running the hasher.</summary>
    private static async Task<long> InsertAccountAsync(ICharacterRepository characters, string username) {
        var databasePath = ((SqliteCharacterRepository)characters).DatabasePath;
        var accounts = new SqliteAccountRepository(databasePath);
        var stored = await accounts.CreateAsync(new NewAccount(
            username,
            AccountRules.NormalizeUsername(username),
            "test-only-hash",
            AccountRole.Player,
            AuthTestDefaults.StartUtc));
        return stored.AccountId;
    }

    private static SettingsConfig SettingsWithAuth(string databasePath) {
        var settings = JsonSerializer.Deserialize<SettingsConfig>(MinimalSettingsJson, TestRepository.JsonOptions);
        Assert.NotNull(settings);
        return settings! with { Auth = new AuthConfig(databasePath) };
    }

    /// <summary>Smallest valid <c>Settings.json</c>: everything required, an <c>auth</c> section supplied by the test.</summary>
    private const string MinimalSettingsJson = """
    {
      "port": 1337,
      "initialMap": "aresden",
      "logoutTime": 5,
      "courseCorrection": true,
      "spawnInMiddle": true,
      "spawnToRandomMap": false,
      "chatMessageMaxLength": 500,
      "threads": { "gameWorldWorkers": 1, "globalWorldWorkerThread": 0 },
      "radius": { "viewRadiusX": 18, "viewRadiusY": 11, "cameraRadiusX": 16, "cameraRadiusY": 9 },
      "timings": {
        "disconnectTime": 20, "arrowSpeed": 1000, "blizzardSpellDamageDelayMs": 200,
        "playerPickupAnimationTime": 400, "playerBowAnimationTime": 400, "spawnProtectionTime": 20,
        "knockbackTimeMs": 100, "antiHackTimingLagFactor": 0.05
      },
      "ping": { "timeout": 5000, "interval": 1000, "allowedVariance": 500, "varianceSampleSize": 20 },
      "gameWorld": { "tickInterval": 50, "incomingMessagesQueueSize": 10240, "incomingMessagesBatchSizePerDispatch": 2560 },
      "monsterDefaults": {},
      "movementSpeedViolationsChecker": {
        "verbose": false, "limit": 5, "window": 20, "segmentsPerWindow": 20, "paralysisDuration": 10, "maxPingVariance": 50
      },
      "debug": { "enableGcLogs": false, "profileMonstersAILoop": false }
    }
    """;
}

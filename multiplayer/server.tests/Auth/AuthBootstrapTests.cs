using System.Text.Json;
using Server.Auth;
using Server.Persistence;
using Server.Tests.Infrastructure;
using Xunit;

namespace Server.Tests.Auth;

/// <summary>
/// The <c>auth</c> section of <c>Settings.json</c> and <see cref="AuthBootstrap"/>: the shipped config points at a
/// development database that git ignores, a config written before the section existed still comes up, and starting the
/// store twice never loses accounts.
/// </summary>
public sealed class AuthBootstrapTests {
    [Fact]
    public void ShippedSettings_UseTheDevelopmentAccountDatabase() {
        var settings = TestRepository.LoadConfig<SettingsConfig>("Settings.json");

        Assert.NotNull(settings.Auth);
        Assert.Equal("Data/arcania.dev.db", settings.ResolveAuthDatabasePath());
        Assert.True(settings.ResolveAuthPasswordMinLength() >= AccountRules.MinPasswordLength);
    }

    [Fact]
    public void ShippedGitignore_KeepsTheAccountDatabaseOutOfCommits() {
        var gitignore = File.ReadAllText(Path.Combine(TestRepository.Root, ".gitignore"));

        Assert.Contains("multiplayer/server/Data/", gitignore);
        Assert.Contains("multiplayer/server/Chars.dev/", gitignore);
    }

    [Fact]
    public void SettingsWithoutAnAuthSection_FallBackToTheDevelopmentDefaults() {
        var settings = JsonSerializer.Deserialize<SettingsConfig>(MinimalSettingsJson, TestRepository.JsonOptions);

        Assert.NotNull(settings);
        Assert.Null(settings!.Auth);
        Assert.Equal(AuthConfig.DefaultDatabasePath, settings.ResolveAuthDatabasePath());
        Assert.Equal(AccountRules.MinPasswordLength, settings.ResolveAuthPasswordMinLength());
    }

    [Fact]
    public void BlankDatabasePath_FallsBackToTheDevelopmentDefault() {
        var settings = new AuthConfig(DatabasePath: "   ");

        Assert.Equal(AuthConfig.DefaultDatabasePath, settings.ResolveDatabasePath());
    }

    [Fact]
    public void DatabasePath_ResolvesRelativeToTheWorkingDirectoryAndKeepsAbsolutePaths() {
        var relative = SettingsWithAuth("Data/other.db");
        var absolute = SettingsWithAuth(Path.Combine(Path.GetTempPath(), "x.db"));

        Assert.Equal(
            Path.GetFullPath(Path.Combine("/srv/arcania", "Data/other.db")),
            AuthBootstrap.ResolveDatabasePath(relative, "/srv/arcania"));
        Assert.Equal(
            Path.GetFullPath(Path.Combine(Path.GetTempPath(), "x.db")),
            AuthBootstrap.ResolveDatabasePath(absolute, "/srv/arcania"));
    }

    [Fact]
    public async Task Bootstrap_CreatesTheDatabaseAtTheConfiguredPath() {
        using var root = new TempDirectory();
        var settings = SettingsWithAuth("Data/accounts.db");

        var started = await AuthBootstrap.StartAsync(settings, root.Path, new ManualTimeProvider(AuthTestDefaults.StartUtc), AuthTestDefaults.Hasher);

        Assert.Equal(Path.Combine(root.Path, "Data", "accounts.db"), started.DatabasePath);
        Assert.True(File.Exists(started.DatabasePath));
        Assert.Equal(AccountSchema.CurrentVersion, started.SchemaVersion);
        Assert.Equal(AccountSchema.CurrentVersion, await started.Accounts.GetSchemaVersionAsync());
    }

    [Fact]
    public async Task Bootstrap_CanStartTwiceOnTheSameStoreAndKeepsAccounts() {
        using var root = new TempDirectory();
        var settings = SettingsWithAuth("Data/accounts.db");

        var first = await AuthBootstrap.StartAsync(settings, root.Path, new ManualTimeProvider(AuthTestDefaults.StartUtc), AuthTestDefaults.Hasher);
        var registered = await first.Auth.RegisterAsync("Hero", AuthTestDefaults.Password);
        Assert.True(registered.Succeeded, registered.Message);

        var second = await AuthBootstrap.StartAsync(settings, root.Path, new ManualTimeProvider(AuthTestDefaults.StartUtc.AddDays(1)), AuthTestDefaults.Hasher);

        Assert.Equal(AccountSchema.CurrentVersion, second.SchemaVersion);
        var login = await second.Auth.LoginAsync("hero", AuthTestDefaults.Password);
        Assert.True(login.Succeeded, login.Message);
        Assert.Equal(AccountRole.Player, login.Account!.Role);
    }

    [Fact]
    public async Task Bootstrap_RefusesToReuseAUsernameFromAPreviousBoot() {
        using var root = new TempDirectory();
        var settings = SettingsWithAuth("Data/accounts.db");
        var first = await AuthBootstrap.StartAsync(settings, root.Path, null, AuthTestDefaults.Hasher);
        Assert.True((await first.Auth.RegisterAsync("Hero", AuthTestDefaults.Password)).Succeeded);

        var second = await AuthBootstrap.StartAsync(settings, root.Path, null, AuthTestDefaults.Hasher);

        var duplicate = await second.Auth.RegisterAsync("hero", AuthTestDefaults.Password);
        Assert.Equal(RegisterError.UsernameTaken, duplicate.Error);
    }

    [Fact]
    public void AuthConfig_DefaultMatchesTheShippedJson() {
        // If the shipped file and the code default drift apart, one of them is wrong; keep them equal so a settings file
        // without the section behaves exactly like the one in the repository.
        Assert.Equal("Data/arcania.dev.db", AuthConfig.DefaultDatabasePath);
    }

    /// <summary>The minimal settings plus an <c>auth</c> section pointing at <paramref name="databasePath"/>.</summary>
    private static SettingsConfig SettingsWithAuth(string databasePath) {
        var settings = JsonSerializer.Deserialize<SettingsConfig>(MinimalSettingsJson, TestRepository.JsonOptions);
        Assert.NotNull(settings);
        return settings! with { Auth = new AuthConfig(databasePath) };
    }

    /// <summary>Smallest valid <c>Settings.json</c>: everything required, nothing about the listener, saves, or auth.</summary>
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

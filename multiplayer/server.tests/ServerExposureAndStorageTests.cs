using System.Text.Json;
using Server.Security;
using Server.Tests.Infrastructure;
using Xunit;

namespace Server.Tests;

/// <summary>
/// The bundled dev server must not be reachable from the internet by default, and its character saves must not mix with
/// real player data. These tests read the shipped <c>Config/Settings.json</c> (what operators actually run) plus the
/// defaults <see cref="SettingsConfig"/> applies when a field is omitted, and check the save-path rules against a temp dir.
/// </summary>
public sealed class ServerExposureAndStorageTests {
    [Fact]
    public void ShippedSettings_BindToLoopbackOnly() {
        var settings = TestRepository.LoadConfig<SettingsConfig>("Settings.json");

        Assert.NotEqual("0.0.0.0", settings.BindHost.Trim());
        Assert.True(settings.BindsToLoopbackOnly, $"bindHost '{settings.BindHost}' must be loopback in the shipped config");
        Assert.Equal("127.0.0.1", settings.ResolveBindHost());
    }

    [Fact]
    public void ShippedSettings_SeparateDevelopmentCharactersAndKeepTheGmAllowlistEmpty() {
        var settings = TestRepository.LoadConfig<SettingsConfig>("Settings.json");

        Assert.Equal("Chars.dev", settings.ResolveCharactersDirectory());
        Assert.NotNull(settings.Admin);
        Assert.Empty(settings.Admin!.GmNetworkIds ?? Array.Empty<string>());
    }

    [Fact]
    public void MissingFields_DefaultToLoopbackAndDevCharacterDirectory() {
        // A Settings.json written before these fields existed (or a hand-trimmed one) must still come up local-only.
        var settings = JsonSerializer.Deserialize<SettingsConfig>(MinimalSettingsJson, TestRepository.JsonOptions);

        Assert.NotNull(settings);
        Assert.Equal("127.0.0.1", settings!.BindHost);
        Assert.True(settings.BindsToLoopbackOnly);
        Assert.Equal("Chars.dev", settings.CharactersDirectory);
    }

    [Fact]
    public void BlankValues_FallBackToSafeDefaults() {
        var settings = new SettingsConfig(
            Port: 1337,
            Timings: new TimingsConfig(20, 1000, 200, 400, 400, 20, 100, 0.05),
            Threads: new ThreadsConfig(1, 0),
            ChatMessageMaxLength: 500,
            LogoutTime: 5,
            Ping: new PingConfig(500, 5000, 1000, 20),
            GameWorld: new GameWorldRuntimeSettings(50, 10240, 2560),
            CourseCorrection: true,
            Radius: new RadiusConfig(18, 11, 16, 9),
            InitialMap: "aresden",
            SpawnToRandomMap: false,
            MovementSpeedViolationsChecker: new MovementSpeedViolationCheckConfig(false, 5, 20, 20, 10, 50),
            Debug: new DebugConfig(false, false),
            MonsterDefaults: new MonsterDefaultsConfig(),
            BindHost: "   ",
            CharactersDirectory: "  ");

        Assert.Equal("127.0.0.1", settings.ResolveBindHost());
        Assert.True(settings.BindsToLoopbackOnly);
        Assert.Equal("Chars.dev", settings.ResolveCharactersDirectory());
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("localhost", true)]
    [InlineData("::1", true)]
    [InlineData("[::1]", true)]
    [InlineData("0.0.0.0", false)]
    [InlineData("*", false)]
    [InlineData("203.0.113.5", false)]
    public void LoopbackDetection(string host, bool expected) {
        Assert.Equal(expected, SettingsConfig.HostIsLoopback(host));
    }

    [Fact]
    public void SavePath_LivesUnderTheConfiguredDirectory() {
        var root = Path.Combine(Path.GetTempPath(), "arcania-storage-tests", Guid.NewGuid().ToString("N"));
        var directory = Path.Combine(root, "Chars.dev");

        var path = PlayerIdentity.CreatePlayerSavePath(directory, "Player-1");

        Assert.NotNull(path);
        Assert.Equal(Path.Combine(directory, "player-1.json"), path);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void LegacyDifferentlyCasedSaveFile_IsResolvedInsteadOfOverwritten() {
        var directory = Path.Combine(Path.GetTempPath(), "arcania-storage-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try {
            var legacyPath = Path.Combine(directory, "Player-1.json");
            File.WriteAllText(legacyPath, "{}");

            var resolved = PlayerIdentity.ResolvePlayerSavePath(directory, " player-1 ");

            Assert.Equal(legacyPath, resolved);
        } finally {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void SavePathForNewPlayer_IsTheCanonicalPath() {
        var directory = Path.Combine(Path.GetTempPath(), "arcania-storage-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try {
            var resolved = PlayerIdentity.ResolvePlayerSavePath(directory, "Newcomer");

            Assert.Equal(Path.Combine(directory, "newcomer.json"), resolved);
        } finally {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>Smallest valid <c>Settings.json</c>: everything required, nothing about the listener or saves.</summary>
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

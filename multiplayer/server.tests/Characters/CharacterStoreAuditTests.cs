using Server.Characters;
using Server.Tests.Infrastructure;
using Xunit;

namespace Server.Tests.Characters;

/// <summary>
/// The JSON-vs-SQLite comparison procedure: it reports what is identical, what drifted, what is missing from either side,
/// and never writes to either the files or the store.
/// </summary>
public sealed class CharacterStoreAuditTests {
    private static readonly DateTimeOffset Start = AuthTestDefaults.StartUtc;

    private static async Task<(TempCharacterStore Store, TempDirectory Directory, CharacterStoreAudit Audit)> StartAsync() {
        var store = await new TempCharacterStore().InitializeAsync();
        var directory = new TempDirectory();
        return (store, directory, new CharacterStoreAudit(store.Characters));
    }

    private static string WriteSave(TempDirectory directory, string fileName, string stateJson) {
        var path = Path.Combine(directory.Path, fileName);
        File.WriteAllText(path, stateJson);
        return path;
    }

    private static string StateJson(string characterName) =>
        CharacterStateSerializer.Serialize(CharacterDefaults.CreateInitialState(characterName, "aresden"));

    private static async Task<LegacyMigrationReport> MigrateAsync(TempCharacterStore store, TempDirectory directory) {
        var migrator = new LegacyCharacterMigrator(store.Characters, new ManualTimeProvider(Start));
        return await migrator.MigrateAsync(directory.Path);
    }

    [Fact]
    public async Task AfterMigration_EveryFileIsRegisteredAndIdentical() {
        var (store, directory, audit) = await StartAsync();
        using (store)
        using (directory) {
            var json = StateJson("OldHero");
            WriteSave(directory, "olduser.json", json);
            Assert.Equal(1, (await MigrateAsync(store, directory)).Migrated);

            var report = await audit.RunAsync(directory.Path);

            Assert.True(report.Clean, report.ToLogLine());
            Assert.Equal(1, report.JsonFiles);
            Assert.Equal(1, report.Registered);
            Assert.Equal(1, report.Identical);
            Assert.Equal(0, report.Differing);
            Assert.Equal(0, report.NotRegistered);
            Assert.Equal(0, report.Skipped);
            Assert.Equal(1, report.UnclaimedRows);
            Assert.Equal(0, report.OwnedRows);
            Assert.Equal(0, report.LegacyRowsWithoutFile);
            var entry = Assert.Single(report.Entries);
            Assert.True(entry.Registered);
            Assert.Null(entry.AccountId);
            Assert.True(entry.NameMatches && entry.StateMatches);
        }
    }

    [Fact]
    public async Task AFileThatDriftedFromTheStore_IsReportedAsDiffering_AndNeitherSideIsOverwritten() {
        var (store, directory, audit) = await StartAsync();
        using (store)
        using (directory) {
            var original = StateJson("OldHero");
            var path = WriteSave(directory, "olduser.json", original);
            await MigrateAsync(store, directory);
            var changedOnDisk = StateJson("OldHero") .Replace("\"X\": -1", "\"X\": 123", StringComparison.Ordinal);
            Assert.NotEqual(original, changedOnDisk);
            File.WriteAllText(path, changedOnDisk);
            var rowBefore = await store.Characters.FindByLegacyNetworkIdAsync("olduser");

            var report = await audit.RunAsync(directory.Path);

            Assert.False(report.Clean);
            Assert.Equal(1, report.Differing);
            Assert.Equal(0, report.Identical);
            var entry = Assert.Single(report.Entries);
            Assert.True(entry.Registered);
            Assert.True(entry.NameMatches);
            Assert.False(entry.StateMatches);

            // Nothing was overwritten: the store still has the migrated text and the file still has the drifted text.
            var rowAfter = await store.Characters.FindByLegacyNetworkIdAsync("olduser");
            Assert.Equal(rowBefore!.StateJson, rowAfter!.StateJson);
            Assert.Equal(changedOnDisk, File.ReadAllText(path));
        }
    }

    [Fact]
    public async Task ANewOwnedCharacter_IsCountedAsOwned_AndNotAsALegacyRowWithoutAFile() {
        var (store, directory, audit) = await StartAsync();
        using (store)
        using (directory) {
            WriteSave(directory, "olduser.json", StateJson("OldHero"));
            await MigrateAsync(store, directory);
            var account = await store.AddAccountAsync("Hero");
            var created = await store.Characters.CreateAsync(
                new Server.Persistence.NewCharacter(account.AccountId, "NewHero", "newhero", StateJson("NewHero"), Start));
            Assert.NotNull(created.CharacterId);

            var report = await audit.RunAsync(directory.Path);

            Assert.True(report.Clean, report.ToLogLine());
            Assert.Equal(1, report.OwnedRows);
            Assert.Equal(1, report.UnclaimedRows);
            Assert.Equal(0, report.LegacyRowsWithoutFile);
        }
    }

    [Fact]
    public async Task AJsonFileAddedAfterMigration_IsReportedAsNotRegistered_AndIsNotImported() {
        var (store, directory, audit) = await StartAsync();
        using (store)
        using (directory) {
            var strayPath = WriteSave(directory, "latecomer.json", StateJson("LateHero"));

            var report = await audit.RunAsync(directory.Path);

            Assert.False(report.Clean);
            Assert.Equal(1, report.NotRegistered);
            Assert.Equal(0, report.Registered);
            var entry = Assert.Single(report.Entries);
            Assert.False(entry.Registered);
            Assert.Null(entry.CharacterId);
            Assert.Null(await store.Characters.FindByLegacyNetworkIdAsync("latecomer"));
            Assert.True(File.Exists(strayPath));
        }
    }

    [Fact]
    public async Task ALegacyRowWhoseFileDisappeared_IsReported() {
        var (store, directory, audit) = await StartAsync();
        using (store)
        using (directory) {
            var path = WriteSave(directory, "olduser.json", StateJson("OldHero"));
            await MigrateAsync(store, directory);
            File.Delete(path);

            var report = await audit.RunAsync(directory.Path);

            Assert.False(report.Clean);
            Assert.Equal(0, report.JsonFiles);
            Assert.Equal(1, report.LegacyRowsWithoutFile);
            Assert.NotNull(await store.Characters.FindByLegacyNetworkIdAsync("olduser"));
        }
    }

    [Fact]
    public async Task AnUnreadableFile_IsSkippedWithAWarning_AndLeftAlone() {
        var (store, directory, audit) = await StartAsync();
        using (store)
        using (directory) {
            var path = WriteSave(directory, "broken.json", "{ not json");

            var report = await audit.RunAsync(directory.Path);

            Assert.False(report.Clean);
            Assert.Equal(1, report.JsonFiles);
            Assert.Equal(1, report.Skipped);
            Assert.Single(report.Warnings);
            Assert.Contains("broken.json", report.Warnings[0], StringComparison.Ordinal);
            Assert.Equal("{ not json", File.ReadAllText(path));
        }
    }

    [Fact]
    public async Task AMissingCharacterDirectory_ProducesAnEmptyReport() {
        var (store, directory, audit) = await StartAsync();
        using (store)
        using (directory) {
            var missing = Path.Combine(directory.Path, "does-not-exist");

            var report = await audit.RunAsync(missing);

            Assert.True(report.Clean, report.ToLogLine());
            Assert.Equal(0, report.JsonFiles);
            Assert.Empty(report.Entries);
            Assert.False(Directory.Exists(missing));
        }
    }
}

using Server.Characters;
using Server.Tests.Infrastructure;
using Xunit;

namespace Server.Tests.Characters;

/// <summary>
/// Bringing <c>Chars.dev/*.json</c> into the character store: every field survives, the files are backed up and verified
/// before anything is written, nobody is guessed as the owner, and a second run changes nothing.
/// </summary>
public sealed class LegacyCharacterMigratorTests {
    [Fact]
    public async Task Migrate_RegistersEverySaveAsAnUnclaimedCharacterWithoutLosingAField() {
        using var workspace = new TempDirectory();
        var charactersDirectory = Path.Combine(workspace.Path, "Chars.dev");
        Directory.CreateDirectory(charactersDirectory);
        var fullSave = FullSaveJson("SavedHero", x: 149, y: 149);
        var minimalSave = "{\"GameWorldId\": \"aresden\", \"X\": 150, \"Y\": 151, \"CharacterName\": \"SavedHero2\"}";
        File.WriteAllText(Path.Combine(charactersDirectory, "ws-saved.json"), fullSave);
        File.WriteAllText(Path.Combine(charactersDirectory, "ws-saved2.json"), minimalSave);

        using var store = await new TempCharacterStore().InitializeAsync();
        var account = await store.AddAccountAsync("Hero");
        var migrator = MigratorOver(store);

        var report = await migrator.MigrateAsync(charactersDirectory);

        Assert.Equal(2, report.ScannedFiles);
        Assert.Equal(2, report.Migrated);
        Assert.Equal(0, report.Skipped);
        Assert.True(report.MigratedAnything);

        var migrated = await store.Characters.FindByLegacyNetworkIdAsync("ws-saved");
        Assert.NotNull(migrated);
        Assert.Null(migrated.AccountId);
        Assert.True(migrated.IsLegacyUnclaimed);
        Assert.Equal("SavedHero", migrated.Name);
        Assert.Equal("savedhero", migrated.NameKey);
        Assert.Equal(fullSave, migrated.StateJson);

        // Everything the old file held is still there when the state is parsed by the same code the game uses.
        Assert.True(CharacterStateSerializer.TryDeserialize(migrated.StateJson, out var state, out var error), error);
        Assert.NotNull(state);
        Assert.Equal("aresden", state.GameWorldId);
        Assert.Equal(149, state.X);
        Assert.Equal(149, state.Y);
        Assert.Equal(1, state.GenderValue);
        Assert.Equal(3, state.HairStyleIndex);
        Assert.Equal("SavedHero", state.CharacterName);
        var bagItem = Assert.Single(state.BagItems!);
        Assert.Equal(77, bagItem.ItemId);
        Assert.Equal(3, bagItem.Quantity);
        var equipped = Assert.Single(state.EquippedItems!);
        Assert.Equal("weapon", equipped.Slot);
        Assert.Equal(5_134_502_146_197_528_313L, equipped.Item.ItemUid);

        // Nobody was guessed as the owner, and no account can reach the row through an account-scoped call.
        Assert.Null(await store.Characters.FindOwnedAsync(account.AccountId, migrated.CharacterId));
        Assert.NotNull(await store.Characters.FindUnclaimedAsync(migrated.CharacterId));

        var second = await store.Characters.FindByLegacyNetworkIdAsync("ws-saved2");
        Assert.NotNull(second);
        Assert.Null(second.AccountId);
        Assert.Equal(minimalSave, second.StateJson);
    }

    [Fact]
    public async Task Migrate_BacksUpTheWholeDirectoryAndVerifiesTheCopy() {
        using var workspace = new TempDirectory();
        var charactersDirectory = Path.Combine(workspace.Path, "Chars.dev");
        Directory.CreateDirectory(charactersDirectory);
        File.WriteAllText(Path.Combine(charactersDirectory, "player-1.json"), FullSaveJson("OldHero", 10, 20));
        File.WriteAllText(Path.Combine(charactersDirectory, "player-2.json"), FullSaveJson("OldHero2", 30, 40));
        using var store = await new TempCharacterStore().InitializeAsync();

        var report = await MigratorOver(store).MigrateAsync(charactersDirectory);

        Assert.NotNull(report.BackupDirectory);
        Assert.True(Directory.Exists(report.BackupDirectory));
        Assert.StartsWith(Path.Combine(workspace.Path, "Chars.dev.backup."), report.BackupDirectory);
        Assert.True(LegacyCharacterMigrator.VerifyBackup(charactersDirectory, report.BackupDirectory));
        Assert.Equal(
            File.ReadAllText(Path.Combine(charactersDirectory, "player-1.json")),
            File.ReadAllText(Path.Combine(report.BackupDirectory, "player-1.json")));
        Assert.Equal(2, Directory.GetFiles(report.BackupDirectory, "*.json").Length);
    }

    [Fact]
    public async Task Migrate_RunningItAgainSkipsEverythingAndTakesNoSecondBackup() {
        using var workspace = new TempDirectory();
        var charactersDirectory = Path.Combine(workspace.Path, "Chars.dev");
        Directory.CreateDirectory(charactersDirectory);
        var savePath = Path.Combine(charactersDirectory, "player-1.json");
        File.WriteAllText(savePath, FullSaveJson("OldHero", 10, 20));
        using var store = await new TempCharacterStore().InitializeAsync();
        var migrator = MigratorOver(store);
        var first = await migrator.MigrateAsync(charactersDirectory);
        Assert.Equal(1, first.Migrated);
        var firstRow = await store.Characters.FindByLegacyNetworkIdAsync("player-1");
        Assert.NotNull(firstRow);

        // The file changes after the first run (the running server keeps saving to it). A second run must not overwrite
        // the stored row with either the old or the new file contents.
        File.WriteAllText(savePath, FullSaveJson("RenamedHero", 500, 600));
        var second = await migrator.MigrateAsync(charactersDirectory);

        Assert.Equal(0, second.Migrated);
        Assert.Equal(1, second.AlreadyRegistered);
        Assert.Equal(0, second.Skipped);
        Assert.Null(second.BackupDirectory);
        var secondRow = await store.Characters.FindByLegacyNetworkIdAsync("player-1");
        Assert.NotNull(secondRow);
        Assert.Equal(firstRow.CharacterId, secondRow.CharacterId);
        Assert.Equal(firstRow.StateJson, secondRow.StateJson);
        Assert.Null(secondRow.AccountId);
        Assert.Single(Directory.GetDirectories(workspace.Path, "Chars.dev.backup.*"));
    }

    [Fact]
    public async Task Migrate_SkipsFilesThatAreNotCharacterStatesAndLeavesThemAlone() {
        using var workspace = new TempDirectory();
        var charactersDirectory = Path.Combine(workspace.Path, "Chars.dev");
        Directory.CreateDirectory(charactersDirectory);
        var notACharacter = Path.Combine(charactersDirectory, "notes.json");
        File.WriteAllText(notACharacter, "{ \"this\": \"is not a character\" }");
        using var store = await new TempCharacterStore().InitializeAsync();

        var report = await MigratorOver(store).MigrateAsync(charactersDirectory);

        Assert.Equal(1, report.ScannedFiles);
        Assert.Equal(0, report.Migrated);
        Assert.Equal(1, report.Skipped);
        Assert.Null(report.BackupDirectory);
        Assert.Contains(report.Warnings, warning => warning.StartsWith("notes.json:", StringComparison.Ordinal));
        Assert.Equal("{ \"this\": \"is not a character\" }", File.ReadAllText(notACharacter));
    }

    [Fact]
    public async Task Migrate_IgnoresFilesThatAreNotJson() {
        using var workspace = new TempDirectory();
        var charactersDirectory = Path.Combine(workspace.Path, "Chars.dev");
        Directory.CreateDirectory(charactersDirectory);
        File.WriteAllText(Path.Combine(charactersDirectory, "player-1.json"), FullSaveJson("OldHero", 10, 20));
        File.WriteAllText(Path.Combine(charactersDirectory, "player-1.json.tmp"), "half-written");
        using var store = await new TempCharacterStore().InitializeAsync();

        var report = await MigratorOver(store).MigrateAsync(charactersDirectory);

        Assert.Equal(1, report.ScannedFiles);
        Assert.Equal(1, report.Migrated);
        Assert.Null(await store.Characters.FindByLegacyNetworkIdAsync("player-1.json"));
    }

    [Fact]
    public async Task Migrate_OnAMissingDirectory_DoesNothing() {
        using var workspace = new TempDirectory();
        using var store = await new TempCharacterStore().InitializeAsync();

        var report = await MigratorOver(store).MigrateAsync(Path.Combine(workspace.Path, "Chars.dev"));

        Assert.Equal(0, report.ScannedFiles);
        Assert.Equal(0, report.Migrated);
        Assert.Null(report.BackupDirectory);
    }

    [Fact]
    public async Task Migrate_KeepsOneRowWhenTwoFilesOnlyDifferInCase() {
        using var workspace = new TempDirectory();
        var charactersDirectory = Path.Combine(workspace.Path, "Chars.dev");
        Directory.CreateDirectory(charactersDirectory);
        File.WriteAllText(Path.Combine(charactersDirectory, "Player-1.json"), FullSaveJson("OldHero", 10, 20));
        File.WriteAllText(Path.Combine(charactersDirectory, "player-1.json"), FullSaveJson("OldHero", 11, 21));
        using var store = await new TempCharacterStore().InitializeAsync();

        var report = await MigratorOver(store).MigrateAsync(charactersDirectory);

        Assert.Equal(2, report.ScannedFiles);
        Assert.Equal(1, report.Migrated);
        Assert.Equal(1, report.AlreadyRegistered);
        var stored = await store.Characters.FindByLegacyNetworkIdAsync("player-1");
        Assert.NotNull(stored);
        Assert.True(CharacterStateSerializer.TryDeserialize(stored.StateJson, out var state, out _));
        Assert.Equal(10, state!.X);
    }

    [Fact]
    public async Task RestoreBackup_PutsTheOriginalSaveFilesBack() {
        using var workspace = new TempDirectory();
        var charactersDirectory = Path.Combine(workspace.Path, "Chars.dev");
        Directory.CreateDirectory(charactersDirectory);
        var savePath = Path.Combine(charactersDirectory, "player-1.json");
        var original = FullSaveJson("OldHero", 10, 20);
        File.WriteAllText(savePath, original);
        using var store = await new TempCharacterStore().InitializeAsync();
        var report = await MigratorOver(store).MigrateAsync(charactersDirectory);
        Assert.NotNull(report.BackupDirectory);

        // Something damages the live save after the migration (a bad editor, a half-written file).
        File.WriteAllText(savePath, "{\"GameWorldId\": \"aresden\"");
        Assert.False(LegacyCharacterMigrator.VerifyBackup(charactersDirectory, report.BackupDirectory));

        var restored = LegacyCharacterMigrator.RestoreBackup(report.BackupDirectory, charactersDirectory);

        Assert.Equal(1, restored.Restored);
        Assert.Equal(0, restored.Failed);
        Assert.Equal(original, File.ReadAllText(savePath));
        Assert.True(LegacyCharacterMigrator.VerifyBackup(charactersDirectory, report.BackupDirectory));

        // Restoring files does not touch the store: the unclaimed row is still there and still owned by nobody.
        var stored = await store.Characters.FindByLegacyNetworkIdAsync("player-1");
        Assert.NotNull(stored);
        Assert.Null(stored.AccountId);
    }

    [Fact]
    public void VerifyBackup_ReportsAMissingOrChangedFile() {
        using var workspace = new TempDirectory();
        var charactersDirectory = Path.Combine(workspace.Path, "Chars.dev");
        var backup = Path.Combine(workspace.Path, "Chars.dev.backup.20261217T070000Z");
        Directory.CreateDirectory(charactersDirectory);
        Directory.CreateDirectory(backup);
        File.WriteAllText(Path.Combine(charactersDirectory, "player-1.json"), "{\"X\":1}");
        File.WriteAllText(Path.Combine(backup, "player-1.json"), "{\"X\":1}");
        Assert.True(LegacyCharacterMigrator.VerifyBackup(charactersDirectory, backup));

        File.WriteAllText(Path.Combine(backup, "player-1.json"), "{\"X\":2}");
        Assert.False(LegacyCharacterMigrator.VerifyBackup(charactersDirectory, backup));

        File.WriteAllText(Path.Combine(backup, "player-1.json"), "{\"X\":1}");
        File.Delete(Path.Combine(backup, "player-1.json"));
        Assert.False(LegacyCharacterMigrator.VerifyBackup(charactersDirectory, backup));
    }

    private static LegacyCharacterMigrator MigratorOver(TempCharacterStore store) =>
        new(store.Characters, new ManualTimeProvider(AuthTestDefaults.StartUtc));

    /// <summary>The shape of a real save file (PascalCase, every field the game writes), used as migration input.</summary>
    private static string FullSaveJson(string characterName, int x, int y) => $$"""
        {
          "GameWorldId": "aresden",
          "X": {{x}},
          "Y": {{y}},
          "MovementSpeedMs": 100,
          "CastSpeedMs": 200,
          "AttackSpeedMs": 200,
          "AttackRange": 1,
          "Damage": 1,
          "StunDuration": 100,
          "AttackType": 0,
          "AttackMode": false,
          "RunMode": false,
          "AllowDashAttack": false,
          "GenderValue": 1,
          "SkinColorValue": 0,
          "HairStyleIndex": 3,
          "UnderwearColorIndex": 0,
          "FacingDirection": 1,
          "BagItems": [
            {
              "ItemId": 77,
              "ItemUid": 999,
              "BagX": 1,
              "BagY": 2,
              "Quantity": 3,
              "BagZIndex": 0,
              "EffectOverrides": null
            }
          ],
          "EquippedItems": [
            {
              "Slot": "weapon",
              "Item": {
                "ItemId": 1,
                "ItemUid": 5134502146197528313,
                "BagX": null,
                "BagY": null,
                "EffectOverrides": null
              }
            }
          ],
          "CharacterName": "{{characterName}}"
        }
        """;
}

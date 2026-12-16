using Server.Characters;
using Server.Persistence;
using Server.Tests.Infrastructure;
using Server.World.Game;
using Xunit;

namespace Server.Tests.Characters;

/// <summary>
/// The character table and <see cref="SqliteCharacterRepository"/>: ids are server-generated, a name is unique among owned
/// characters, a legacy row is unclaimed, and — the point of the phase — every account-scoped read and write puts
/// <c>account_id</c> in the query, so another account's character behaves like one that does not exist.
/// </summary>
public sealed class CharacterRepositoryTests {
    [Fact]
    public async Task Initialize_CreatesTheCharacterTableAtSchemaVersionTwo() {
        using var store = new TempCharacterStore();

        await store.Characters.InitializeAsync();

        Assert.Equal(AccountSchema.CurrentVersion, await store.Characters.GetSchemaVersionAsync());
        await using var connection = store.OpenRawConnection();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' ORDER BY name;";
        await using var reader = await command.ExecuteReaderAsync();
        var tables = new List<string>();
        while (await reader.ReadAsync()) {
            tables.Add(reader.GetString(0));
        }

        Assert.Contains(AccountSchema.CharactersTable, tables);
        Assert.Contains(AccountSchema.AccountsTable, tables);
        Assert.Contains(AccountSchema.SchemaMetaTable, tables);
    }

    [Fact]
    public async Task Create_ThenFindOwned_RoundTripsTheRow() {
        using var store = await new TempCharacterStore().InitializeAsync();
        var account = await store.AddAccountAsync("Hero");

        var created = await store.Characters.CreateAsync(NewCharacter(account.AccountId, "Aragorn", "{}", AuthTestDefaults.StartUtc));
        var found = await store.Characters.FindOwnedAsync(account.AccountId, created.CharacterId);

        Assert.NotNull(found);
        Assert.Equal(created.CharacterId, found.CharacterId);
        Assert.Equal(account.AccountId, found.AccountId);
        Assert.Equal("Aragorn", found.Name);
        Assert.Equal("aragorn", found.NameKey);
        Assert.Equal("{}", found.StateJson);
        Assert.False(found.IsLegacyUnclaimed);
        Assert.Null(found.LegacyNetworkId);
        Assert.Equal(AuthTestDefaults.StartUtc, found.CreatedAtUtc);
        Assert.Equal(AuthTestDefaults.StartUtc, found.UpdatedAtUtc);
        Assert.Null(found.LastPlayedAtUtc);
        Assert.True(found.IsOwnedBy(account.AccountId));
    }

    [Fact]
    public async Task Create_AssignsAnOpaqueDistinctIdToEveryCharacter() {
        using var store = await new TempCharacterStore().InitializeAsync();
        var account = await store.AddAccountAsync("Hero");

        var first = await store.Characters.CreateAsync(NewCharacter(account.AccountId, "One", "{}", AuthTestDefaults.StartUtc));
        var second = await store.Characters.CreateAsync(NewCharacter(account.AccountId, "Two", "{}", AuthTestDefaults.StartUtc));

        Assert.NotEqual(first.CharacterId, second.CharacterId);
        Assert.Equal(CharacterIds.IdLength, first.CharacterId.Length);
        Assert.True(CharacterIds.IsValidId(first.CharacterId));
    }

    [Fact]
    public async Task ListByAccount_ReturnsOnlyThatAccountsCharacters() {
        using var store = await new TempCharacterStore().InitializeAsync();
        var owner = await store.AddAccountAsync("Owner");
        var other = await store.AddAccountAsync("Other");
        await store.Characters.CreateAsync(NewCharacter(owner.AccountId, "Beta", "{}", AuthTestDefaults.StartUtc));
        await store.Characters.CreateAsync(NewCharacter(owner.AccountId, "Alpha", "{}", AuthTestDefaults.StartUtc));
        await store.Characters.CreateAsync(NewCharacter(other.AccountId, "Gamma", "{}", AuthTestDefaults.StartUtc));

        var owned = await store.Characters.ListByAccountAsync(owner.AccountId);

        Assert.Equal(new[] { "Alpha", "Beta" }, owned.Select(character => character.Name));
        Assert.All(owned, character => Assert.Equal(owner.AccountId, character.AccountId));
    }

    [Fact]
    public async Task FindOwned_RefusesAnotherAccountsCharacter() {
        using var store = await new TempCharacterStore().InitializeAsync();
        var owner = await store.AddAccountAsync("Owner");
        var attacker = await store.AddAccountAsync("Attacker");
        var character = await store.Characters.CreateAsync(NewCharacter(owner.AccountId, "Aragorn", "{}", AuthTestDefaults.StartUtc));

        Assert.Null(await store.Characters.FindOwnedAsync(attacker.AccountId, character.CharacterId));
        Assert.NotNull(await store.Characters.FindOwnedAsync(owner.AccountId, character.CharacterId));
    }

    [Fact]
    public async Task SaveOwned_RefusesAnotherAccountsCharacterAndLeavesTheRowUntouched() {
        using var store = await new TempCharacterStore().InitializeAsync();
        var owner = await store.AddAccountAsync("Owner");
        var attacker = await store.AddAccountAsync("Attacker");
        var character = await store.Characters.CreateAsync(NewCharacter(owner.AccountId, "Aragorn", "{\"X\":1}", AuthTestDefaults.StartUtc));

        var refused = await store.Characters.SaveOwnedAsync(
            attacker.AccountId,
            character.CharacterId,
            new SavedCharacterState("{\"X\":99}", "Aragorn", "aragorn", AuthTestDefaults.StartUtc.AddHours(1)));

        Assert.Null(refused);
        var stored = await store.Characters.FindOwnedAsync(owner.AccountId, character.CharacterId);
        Assert.NotNull(stored);
        Assert.Equal("{\"X\":1}", stored.StateJson);
        Assert.Equal(AuthTestDefaults.StartUtc, stored.UpdatedAtUtc);
        Assert.Null(stored.LastPlayedAtUtc);
    }

    [Fact]
    public async Task SaveOwned_WritesTheStateAndTheSaveTimes() {
        using var store = await new TempCharacterStore().InitializeAsync();
        var account = await store.AddAccountAsync("Hero");
        var character = await store.Characters.CreateAsync(NewCharacter(account.AccountId, "Aragorn", "{}", AuthTestDefaults.StartUtc));
        var savedAt = AuthTestDefaults.StartUtc.AddHours(3);

        var saved = await store.Characters.SaveOwnedAsync(
            account.AccountId,
            character.CharacterId,
            new SavedCharacterState("{\"X\":42}", "Aragorn", "aragorn", savedAt));

        Assert.NotNull(saved);
        Assert.Equal("{\"X\":42}", saved.StateJson);
        Assert.Equal(savedAt, saved.UpdatedAtUtc);
        Assert.Equal(savedAt, saved.LastPlayedAtUtc);
        Assert.Equal(AuthTestDefaults.StartUtc, saved.CreatedAtUtc);
        Assert.Equal(account.AccountId, saved.AccountId);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-a-character-id!")]
    [InlineData("../../etc/passwd")]
    public async Task FindOwned_RefusesAnIdThatIsNotShapedLikeOne(string characterId) {
        using var store = await new TempCharacterStore().InitializeAsync();
        var account = await store.AddAccountAsync("Hero");

        Assert.Null(await store.Characters.FindOwnedAsync(account.AccountId, characterId));
    }

    [Fact]
    public async Task FindOwned_ReturnsNullForAnUnknownCharacterId() {
        using var store = await new TempCharacterStore().InitializeAsync();
        var account = await store.AddAccountAsync("Hero");

        Assert.Null(await store.Characters.FindOwnedAsync(account.AccountId, CharacterIds.NewId()));
        Assert.Null(await store.Characters.FindOwnedAsync(987_654, CharacterIds.NewId()));
    }

    [Fact]
    public async Task Create_RefusesASecondCharacterWithTheSameName() {
        using var store = await new TempCharacterStore().InitializeAsync();
        var owner = await store.AddAccountAsync("Owner");
        var other = await store.AddAccountAsync("Other");
        await store.Characters.CreateAsync(NewCharacter(owner.AccountId, "Aragorn", "{}", AuthTestDefaults.StartUtc));

        var sameAccount = await Assert.ThrowsAsync<DuplicateCharacterNameException>(
            () => store.Characters.CreateAsync(NewCharacter(owner.AccountId, "  aragorn ", "{}", AuthTestDefaults.StartUtc)));
        Assert.Equal("aragorn", sameAccount.CharacterNameNormalized);

        // A name in the world belongs to one character, whichever account asks for it.
        await Assert.ThrowsAsync<DuplicateCharacterNameException>(
            () => store.Characters.CreateAsync(NewCharacter(other.AccountId, "ARAGORN", "{}", AuthTestDefaults.StartUtc)));
    }

    [Fact]
    public async Task Create_RefusesAnAccountThatDoesNotExist() {
        using var store = await new TempCharacterStore().InitializeAsync();

        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(
            () => store.Characters.CreateAsync(NewCharacter(4_242, "Aragorn", "{}", AuthTestDefaults.StartUtc)));
    }

    [Fact]
    public async Task RegisterLegacy_CreatesAnUnclaimedRowThatNoAccountCanReadOrSave() {
        using var store = await new TempCharacterStore().InitializeAsync();
        var account = await store.AddAccountAsync("Hero");

        var legacy = await store.Characters.RegisterLegacyAsync(
            new NewLegacyCharacter("player-1", "OldHero", "oldhero", "{\"X\":150}", AuthTestDefaults.StartUtc));

        Assert.Null(legacy.AccountId);
        Assert.True(legacy.IsLegacyUnclaimed);
        Assert.Equal("player-1", legacy.LegacyNetworkId);
        Assert.False(legacy.IsOwnedBy(account.AccountId));

        Assert.NotNull(await store.Characters.FindUnclaimedAsync(legacy.CharacterId));
        Assert.Null(await store.Characters.FindOwnedAsync(account.AccountId, legacy.CharacterId));
        Assert.Null(await store.Characters.SaveOwnedAsync(
            account.AccountId,
            legacy.CharacterId,
            new SavedCharacterState("{}", "OldHero", "oldhero", AuthTestDefaults.StartUtc)));

        var stored = await store.Characters.FindByLegacyNetworkIdAsync("player-1");
        Assert.NotNull(stored);
        Assert.Equal("{\"X\":150}", stored.StateJson);
    }

    [Fact]
    public async Task RegisterLegacy_RefusesAFilenameThatIsAlreadyRegistered() {
        using var store = await new TempCharacterStore().InitializeAsync();
        await store.Characters.RegisterLegacyAsync(new NewLegacyCharacter("player-1", "OldHero", "oldhero", "{\"X\":150}", AuthTestDefaults.StartUtc));

        var duplicate = await Assert.ThrowsAsync<DuplicateLegacyCharacterException>(
            () => store.Characters.RegisterLegacyAsync(new NewLegacyCharacter("player-1", "OldHero", "oldhero", "{\"X\":999}", AuthTestDefaults.StartUtc)));

        Assert.Equal("player-1", duplicate.LegacyNetworkId);
        var stored = await store.Characters.FindByLegacyNetworkIdAsync("player-1");
        Assert.NotNull(stored);
        Assert.Equal("{\"X\":150}", stored.StateJson);
    }

    [Fact]
    public async Task RegisterLegacy_KeepsTwoUnclaimedCharactersThatShareADisplayName() {
        using var store = await new TempCharacterStore().InitializeAsync();

        await store.Characters.RegisterLegacyAsync(new NewLegacyCharacter("ws-saved", "SavedHero", "savedhero", "{\"X\":1}", AuthTestDefaults.StartUtc));
        await store.Characters.RegisterLegacyAsync(new NewLegacyCharacter("ws-saved2", "SavedHero", "savedhero", "{\"X\":2}", AuthTestDefaults.StartUtc));

        // Two old development files may carry one name; the migration must preserve both rather than drop one.
        Assert.NotNull(await store.Characters.FindByLegacyNetworkIdAsync("ws-saved"));
        Assert.NotNull(await store.Characters.FindByLegacyNetworkIdAsync("ws-saved2"));
    }

    [Fact]
    public async Task ReopeningTheDatabase_KeepsOwnershipAndState() {
        using var store = await new TempCharacterStore().InitializeAsync();
        var owner = await store.AddAccountAsync("Owner");
        var other = await store.AddAccountAsync("Other");
        var character = await store.Characters.CreateAsync(NewCharacter(owner.AccountId, "Aragorn", "{\"X\":7}", AuthTestDefaults.StartUtc));

        // A restarted server opens the same file through a brand-new repository instance.
        var reopened = store.ReopenCharacters();
        await reopened.InitializeAsync();

        var stored = await reopened.FindOwnedAsync(owner.AccountId, character.CharacterId);
        Assert.NotNull(stored);
        Assert.Equal("{\"X\":7}", stored.StateJson);
        Assert.Null(await reopened.FindOwnedAsync(other.AccountId, character.CharacterId));
        Assert.Equal(AccountSchema.CurrentVersion, await reopened.GetSchemaVersionAsync());
    }

    private static NewCharacter NewCharacter(long accountId, string name, string stateJson, DateTimeOffset createdAt) =>
        new(accountId, name, Server.Security.PlayerIdentity.NormalizeCharacterNameKey(name), stateJson, createdAt);
}

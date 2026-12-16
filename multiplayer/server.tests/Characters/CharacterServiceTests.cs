using Server.Characters;
using Server.Tests.Infrastructure;
using Server.World.Game;
using Xunit;

namespace Server.Tests.Characters;

/// <summary>
/// <see cref="CharacterService"/>: creation goes through the name rules, a save round-trips every field of
/// <see cref="PlayerPersistenceState"/>, and an account can neither read nor write a character it does not own — the
/// refusals come back as results rather than exceptions, and they never change the stored row.
/// </summary>
public sealed class CharacterServiceTests {
    [Fact]
    public async Task Create_StoresTheInitialStateAndReturnsTheCharacter() {
        using var store = await new TempCharacterStore().InitializeAsync();
        var account = await store.AddAccountAsync("Hero");
        var service = ServiceOver(store);

        var created = await service.CreateAsync(account.AccountId, "Aragorn");

        Assert.True(created.Succeeded, created.Message);
        Assert.NotNull(created.Character);
        Assert.Equal("Aragorn", created.Character.Name);
        Assert.Equal("aragorn", created.Character.NameKey);
        Assert.Equal(account.AccountId, created.Character.AccountId);
        Assert.False(created.Character.IsLegacyUnclaimed);

        var loaded = await service.LoadAsync(account.AccountId, created.Character.CharacterId);
        Assert.NotNull(loaded);
        Assert.Equal("Aragorn", loaded.State.CharacterName);
        Assert.Equal(CharacterDefaults.InitialWorldId, loaded.State.GameWorldId);
        Assert.Equal(CharacterDefaults.NoPosition, loaded.State.X);
        Assert.Equal(CharacterDefaults.NoPosition, loaded.State.Y);
    }

    [Fact]
    public async Task Create_CanonicalizesTheNameAndRefusesAnUnusableOne() {
        using var store = await new TempCharacterStore().InitializeAsync();
        var account = await store.AddAccountAsync("Hero");
        var service = ServiceOver(store);

        var created = await service.CreateAsync(account.AccountId, "   A   ragorn  ");
        Assert.True(created.Succeeded);
        Assert.Equal("A ragorn", created.Character!.Name);

        var blank = await service.CreateAsync(account.AccountId, "   ");
        Assert.False(blank.Succeeded);
        Assert.Equal(CharacterCreateError.InvalidName, blank.Error);

        var tooLong = await service.CreateAsync(account.AccountId, new string('a', Server.Security.PlayerIdentity.MaxCharacterNameLength + 1));
        Assert.False(tooLong.Succeeded);
        Assert.Equal(CharacterCreateError.InvalidName, tooLong.Error);

        var control = await service.CreateAsync(account.AccountId, "Hero\u0000Name");
        Assert.False(control.Succeeded);
        Assert.Equal(CharacterCreateError.InvalidName, control.Error);
    }

    [Fact]
    public async Task Create_RefusesADuplicateNameWithAPlayerFacingMessage() {
        using var store = await new TempCharacterStore().InitializeAsync();
        var account = await store.AddAccountAsync("Hero");
        var other = await store.AddAccountAsync("Other");
        var service = ServiceOver(store);
        Assert.True((await service.CreateAsync(account.AccountId, "Aragorn")).Succeeded);

        var duplicate = await service.CreateAsync(other.AccountId, "ＡＲＡＧＯＲＮ");

        Assert.False(duplicate.Succeeded);
        Assert.Equal(CharacterCreateError.DuplicateName, duplicate.Error);
        Assert.Equal(CharacterMessages.NameTaken, duplicate.Message);
    }

    [Fact]
    public async Task Create_RefusesAnAccountThatCannotOwnCharacters() {
        using var store = await new TempCharacterStore().InitializeAsync();
        var service = ServiceOver(store);

        var refused = await service.CreateAsync(0, "Aragorn");

        Assert.False(refused.Succeeded);
        Assert.Equal(CharacterCreateError.InvalidAccount, refused.Error);
        Assert.Empty(await service.ListAsync(0));
    }

    [Fact]
    public async Task Save_ThenReload_KeepsEveryField() {
        using var store = await new TempCharacterStore().InitializeAsync();
        var account = await store.AddAccountAsync("Hero");
        var service = ServiceOver(store);
        var created = await service.CreateAsync(account.AccountId, "Aragorn");
        var state = FullState("Aragorn");

        var saved = await service.SaveAsync(account.AccountId, created.Character!.CharacterId, state);
        var loaded = await service.LoadAsync(account.AccountId, created.Character.CharacterId);

        Assert.True(saved.Succeeded, saved.Message);
        Assert.NotNull(loaded);
        var reloaded = loaded.State;
        Assert.Equal("aresden", reloaded.GameWorldId);
        Assert.Equal(141, reloaded.X);
        Assert.Equal(227, reloaded.Y);
        Assert.Equal(180, reloaded.MovementSpeedMs);
        Assert.Equal(900, reloaded.CastSpeedMs);
        Assert.Equal(450, reloaded.AttackSpeedMs);
        Assert.Equal(2, reloaded.AttackRange);
        Assert.Equal(120, reloaded.Damage);
        Assert.Equal(700, reloaded.StunDuration);
        Assert.Equal(1, reloaded.AttackType);
        Assert.True(reloaded.AttackMode);
        Assert.False(reloaded.RunMode);
        Assert.False(reloaded.AllowDashAttack);
        Assert.Equal(1, reloaded.GenderValue);
        Assert.Equal(2, reloaded.SkinColorValue);
        Assert.Equal(5, reloaded.HairStyleIndex);
        Assert.Equal(3, reloaded.UnderwearColorIndex);
        Assert.Equal(4, reloaded.FacingDirection);
        Assert.Equal("Aragorn", reloaded.CharacterName);

        var bagItem = Assert.Single(reloaded.BagItems!);
        Assert.Equal(42, bagItem.ItemId);
        Assert.Equal(1_234_567_890L, bagItem.ItemUid);
        Assert.Equal(3, bagItem.BagX);
        Assert.Equal(4, bagItem.BagY);
        Assert.Equal(2, bagItem.Quantity);
        Assert.Equal(1, bagItem.BagZIndex);

        var equipped = Assert.Single(reloaded.EquippedItems!);
        Assert.Equal("weapon", equipped.Slot);
        Assert.Equal(1, equipped.Item.ItemId);
        Assert.Equal(5_134_502_146_197_528_313L, equipped.Item.ItemUid);
    }

    [Fact]
    public async Task Save_CannotRenameTheStoredCharacter() {
        using var store = await new TempCharacterStore().InitializeAsync();
        var account = await store.AddAccountAsync("Hero");
        var service = ServiceOver(store);
        var created = await service.CreateAsync(account.AccountId, "Aragorn");

        var saved = await service.SaveAsync(
            account.AccountId,
            created.Character!.CharacterId,
            FullState("Aragorn") with { CharacterName = "GM Operator" });

        Assert.True(saved.Succeeded, saved.Message);
        Assert.Equal("Aragorn", saved.Character!.Name);
        var loaded = await service.LoadAsync(account.AccountId, created.Character.CharacterId);
        Assert.NotNull(loaded);
        Assert.Equal("Aragorn", loaded.State.CharacterName);
    }

    [Fact]
    public async Task Save_RefusesAnotherAccountsCharacterAndLeavesItUntouched() {
        using var store = await new TempCharacterStore().InitializeAsync();
        var owner = await store.AddAccountAsync("Owner");
        var attacker = await store.AddAccountAsync("Attacker");
        var service = ServiceOver(store);
        var created = await service.CreateAsync(owner.AccountId, "Aragorn");
        Assert.True((await service.SaveAsync(owner.AccountId, created.Character!.CharacterId, FullState("Aragorn"))).Succeeded);

        var refused = await service.SaveAsync(attacker.AccountId, created.Character.CharacterId, FullState("Aragorn") with { X = 9, Y = 9 });

        Assert.False(refused.Succeeded);
        Assert.Equal(CharacterSaveError.NotOwned, refused.Error);
        Assert.Equal(CharacterMessages.NotOwned, refused.Message);
        var loaded = await service.LoadAsync(owner.AccountId, created.Character.CharacterId);
        Assert.NotNull(loaded);
        Assert.Equal(141, loaded.State.X);
        Assert.Equal(227, loaded.State.Y);

        // The same connection through the store itself answers the same way.
        Assert.Null(await store.Characters.SaveOwnedAsync(
            attacker.AccountId,
            created.Character.CharacterId,
            new Server.Persistence.SavedCharacterState("{\"X\":0}", "Aragorn", "aragorn", AuthTestDefaults.StartUtc)));
    }

    [Fact]
    public async Task FindAndSave_RefuseACharacterThatDoesNotExist() {
        using var store = await new TempCharacterStore().InitializeAsync();
        var account = await store.AddAccountAsync("Hero");
        var service = ServiceOver(store);
        var unknownId = CharacterIds.NewId();

        Assert.Null(await service.FindAsync(account.AccountId, unknownId));
        Assert.Null(await service.LoadAsync(account.AccountId, unknownId));
        var refused = await service.SaveAsync(account.AccountId, unknownId, FullState("Aragorn"));
        Assert.False(refused.Succeeded);
        Assert.Equal(CharacterSaveError.NotOwned, refused.Error);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not an id")]
    [InlineData("../../chars/player-1")]
    public async Task Save_RefusesAnIdThatIsNotShapedLikeOne(string characterId) {
        using var store = await new TempCharacterStore().InitializeAsync();
        var account = await store.AddAccountAsync("Hero");
        var service = ServiceOver(store);

        var refused = await service.SaveAsync(account.AccountId, characterId, FullState("Aragorn"));

        Assert.False(refused.Succeeded);
        Assert.Equal(CharacterSaveError.InvalidCharacterId, refused.Error);
    }

    [Fact]
    public async Task Save_RefusesAStateWithoutAWorld() {
        using var store = await new TempCharacterStore().InitializeAsync();
        var account = await store.AddAccountAsync("Hero");
        var service = ServiceOver(store);
        var created = await service.CreateAsync(account.AccountId, "Aragorn");

        var refused = await service.SaveAsync(account.AccountId, created.Character!.CharacterId, FullState("Aragorn") with { GameWorldId = "  " });

        Assert.False(refused.Succeeded);
        Assert.Equal(CharacterSaveError.InvalidState, refused.Error);
        var loaded = await service.LoadAsync(account.AccountId, created.Character.CharacterId);
        Assert.NotNull(loaded);
        Assert.Equal(CharacterDefaults.NoPosition, loaded.State.X);
    }

    [Fact]
    public async Task ARestartedStore_KeepsOwnershipAndState() {
        using var store = await new TempCharacterStore().InitializeAsync();
        var owner = await store.AddAccountAsync("Owner");
        var attacker = await store.AddAccountAsync("Attacker");
        var service = ServiceOver(store);
        var created = await service.CreateAsync(owner.AccountId, "Aragorn");
        Assert.True((await service.SaveAsync(owner.AccountId, created.Character!.CharacterId, FullState("Aragorn"))).Succeeded);

        // Same file, new repository and service — what a server restart does.
        var reopened = store.ReopenCharacters();
        await reopened.InitializeAsync();
        var restarted = new CharacterService(reopened, new ManualTimeProvider(AuthTestDefaults.StartUtc));

        var loaded = await restarted.LoadAsync(owner.AccountId, created.Character.CharacterId);
        Assert.NotNull(loaded);
        Assert.Equal(141, loaded.State.X);
        Assert.Null(await restarted.LoadAsync(attacker.AccountId, created.Character.CharacterId));
        Assert.Single(await restarted.ListAsync(owner.AccountId));
        Assert.Empty(await restarted.ListAsync(attacker.AccountId));
    }

    [Fact]
    public async Task List_IsOrderedByNameAndScopedToTheAccount() {
        using var store = await new TempCharacterStore().InitializeAsync();
        var owner = await store.AddAccountAsync("Owner");
        var other = await store.AddAccountAsync("Other");
        var service = ServiceOver(store);
        await service.CreateAsync(owner.AccountId, "Zeta");
        await service.CreateAsync(owner.AccountId, "Alpha");
        await service.CreateAsync(other.AccountId, "Omega");

        var owned = await service.ListAsync(owner.AccountId);

        Assert.Equal(new[] { "Alpha", "Zeta" }, owned.Select(character => character.Name));
    }

    private static CharacterService ServiceOver(TempCharacterStore store) =>
        new(store.Characters, new ManualTimeProvider(AuthTestDefaults.StartUtc));

    /// <summary>A state that touches every persisted field, so a round-trip test fails if any of them is dropped.</summary>
    private static PlayerPersistenceState FullState(string characterName) => new(
        GameWorldId: "aresden",
        X: 141,
        Y: 227,
        MovementSpeedMs: 180,
        CastSpeedMs: 900,
        AttackSpeedMs: 450,
        AttackRange: 2,
        Damage: 120,
        StunDuration: 700,
        AttackType: 1,
        AttackMode: true,
        RunMode: false,
        AllowDashAttack: false,
        GenderValue: 1,
        SkinColorValue: 2,
        HairStyleIndex: 5,
        UnderwearColorIndex: 3,
        FacingDirection: 4,
        BagItems: new[] {
            new PersistedInventoryItem(42, 1_234_567_890L, 3, 4, 2, 1, null),
        },
        EquippedItems: new[] {
            new PersistedEquippedInventoryItem("weapon", new PersistedEquippedItem(1, 5_134_502_146_197_528_313L, null, null, null)),
        },
        CharacterName: characterName);
}

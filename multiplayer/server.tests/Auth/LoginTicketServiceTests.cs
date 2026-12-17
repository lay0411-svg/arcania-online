using Server.Auth;
using Server.Characters;
using Server.Tests.Infrastructure;
using Xunit;

namespace Server.Tests.Auth;

/// <summary>
/// The HTTP login path (<see cref="LoginTicketService"/>): credentials come first, and only a successful login issues a
/// one-time ticket tied to that account together with the account's own characters. A failed login issues nothing.
/// </summary>
public sealed class LoginTicketServiceTests {
    private const string Password = AuthTestDefaults.Password;

    private static async Task<Harness> StartAsync(TempCharacterStore store, ManualTimeProvider? clock = null) {
        await store.InitializeAsync();
        var time = clock ?? new ManualTimeProvider(AuthTestDefaults.StartUtc);
        var auth = new AuthService(store.Accounts, AuthTestDefaults.Hasher, time);
        var tickets = new AuthTicketStore(time, TimeSpan.FromSeconds(60));
        var characters = new CharacterService(store.Characters, time);
        var service = new LoginTicketService(auth, tickets, characters);
        return new Harness(service, auth, tickets, characters, time);
    }

    [Fact]
    public async Task Login_WithValidCredentials_IssuesAOneTimeTicketBoundToTheAccount_AndListsItsCharacters() {
        using var store = new TempCharacterStore();
        var h = await StartAsync(store);
        Assert.True((await h.Service.RegisterAsync("Hero", Password)).Succeeded);
        var account = await store.Accounts.FindByNormalizedUsernameAsync("hero");
        Assert.NotNull(account);
        var aragorn = await h.Characters.CreateAsync(account!.AccountId, "Aragorn");
        var legolas = await h.Characters.CreateAsync(account.AccountId, "Legolas");
        Assert.True(aragorn.Succeeded && legolas.Succeeded);

        var result = await h.Service.LoginAsync("  HERO ", Password);

        Assert.True(result.Succeeded, result.Message);
        Assert.Null(result.Message);
        Assert.NotNull(result.Account);
        Assert.Equal(account.AccountId, result.Account!.AccountId);
        Assert.Equal(AccountRole.Player, result.Account.Role);
        Assert.NotNull(result.Ticket);
        Assert.Equal(AuthTestDefaults.StartUtc.AddSeconds(60), result.ExpiresAtUtc);
        Assert.Equal(2, result.Characters.Count);
        Assert.Contains(result.Characters, c => c.CharacterId == aragorn.Character!.CharacterId && c.Name == "Aragorn");
        Assert.Contains(result.Characters, c => c.CharacterId == legolas.Character!.CharacterId && c.Name == "Legolas");
        Assert.Equal(1, h.Tickets.OutstandingCount);

        var redeemed = h.Tickets.Redeem(result.Ticket);
        Assert.True(redeemed.Succeeded);
        Assert.Equal(account.AccountId, redeemed.AccountId);
    }

    [Fact]
    public async Task Login_WithWrongPassword_IssuesNoTicket_AndUsesTheGenericMessage() {
        using var store = new TempCharacterStore();
        var h = await StartAsync(store);
        Assert.True((await h.Service.RegisterAsync("Hero", Password)).Succeeded);

        var result = await h.Service.LoginAsync("hero", "wrong password");

        Assert.False(result.Succeeded);
        Assert.Null(result.Ticket);
        Assert.Null(result.Account);
        Assert.Empty(result.Characters);
        Assert.Equal(AuthMessages.InvalidCredentials, result.Message);
        Assert.Equal(0, h.Tickets.OutstandingCount);
    }

    [Fact]
    public async Task Login_WithUnknownAccount_IssuesNoTicket_AndLooksExactlyLikeAWrongPassword() {
        using var store = new TempCharacterStore();
        var h = await StartAsync(store);

        var result = await h.Service.LoginAsync("nobody", Password);

        Assert.False(result.Succeeded);
        Assert.Null(result.Ticket);
        Assert.Equal(AuthMessages.InvalidCredentials, result.Message);
        Assert.Equal(0, h.Tickets.OutstandingCount);
    }

    [Fact]
    public async Task Login_ListsOnlyTheCharactersThatAccountOwns() {
        using var store = new TempCharacterStore();
        var h = await StartAsync(store);
        Assert.True((await h.Service.RegisterAsync("Hero", Password)).Succeeded);
        Assert.True((await h.Service.RegisterAsync("Other", Password)).Succeeded);
        var hero = await store.Accounts.FindByNormalizedUsernameAsync("hero");
        var other = await store.Accounts.FindByNormalizedUsernameAsync("other");
        var heroChar = await h.Characters.CreateAsync(hero!.AccountId, "Aragorn");
        var otherChar = await h.Characters.CreateAsync(other!.AccountId, "Sauron");
        Assert.True(heroChar.Succeeded && otherChar.Succeeded);

        var heroLogin = await h.Service.LoginAsync("hero", Password);
        var otherLogin = await h.Service.LoginAsync("other", Password);

        Assert.True(heroLogin.Succeeded && otherLogin.Succeeded);
        Assert.Equal(new[] { heroChar.Character!.CharacterId }, heroLogin.Characters.Select(c => c.CharacterId).ToArray());
        Assert.Equal(new[] { otherChar.Character!.CharacterId }, otherLogin.Characters.Select(c => c.CharacterId).ToArray());
    }

    [Fact]
    public async Task EachLogin_GetsItsOwnTicket_AndEachTicketWorksOnce() {
        using var store = new TempCharacterStore();
        var h = await StartAsync(store);
        Assert.True((await h.Service.RegisterAsync("Hero", Password)).Succeeded);

        var first = await h.Service.LoginAsync("hero", Password);
        var second = await h.Service.LoginAsync("hero", Password);

        Assert.True(first.Succeeded && second.Succeeded);
        Assert.NotEqual(first.Ticket, second.Ticket);
        Assert.True(h.Tickets.Redeem(first.Ticket).Succeeded);
        Assert.False(h.Tickets.Redeem(first.Ticket).Succeeded);
        Assert.True(h.Tickets.Redeem(second.Ticket).Succeeded);
    }

    [Fact]
    public async Task CreateCharacter_RequiresValidCredentials_AndThenAppearsInTheNextLogin() {
        using var store = new TempCharacterStore();
        var h = await StartAsync(store);
        Assert.True((await h.Service.RegisterAsync("Hero", Password)).Succeeded);
        var account = await store.Accounts.FindByNormalizedUsernameAsync("hero");

        var rejected = await h.Service.CreateCharacterAsync("hero", "wrong password", "Aragorn");
        Assert.False(rejected.Succeeded);
        Assert.True(rejected.Unauthorized);
        Assert.Equal(AuthMessages.InvalidCredentials, rejected.Message);
        Assert.Empty(await h.Characters.ListAsync(account!.AccountId));

        var created = await h.Service.CreateCharacterAsync("hero", Password, "  Aragorn ");
        Assert.True(created.Succeeded, created.Message);
        Assert.False(created.Unauthorized);
        Assert.Equal("Aragorn", created.Character!.Name);
        Assert.Equal(0, h.Tickets.OutstandingCount); // creating a character issued no ticket

        var login = await h.Service.LoginAsync("hero", Password);
        Assert.True(login.Succeeded);
        Assert.Equal(created.Character.CharacterId, Assert.Single(login.Characters).CharacterId);
    }

    [Fact]
    public async Task CreateCharacter_RefusesADuplicateOrInvalidName() {
        using var store = new TempCharacterStore();
        var h = await StartAsync(store);
        Assert.True((await h.Service.RegisterAsync("Hero", Password)).Succeeded);
        Assert.True((await h.Service.RegisterAsync("Other", Password)).Succeeded);
        Assert.True((await h.Service.CreateCharacterAsync("hero", Password, "Aragorn")).Succeeded);

        var duplicate = await h.Service.CreateCharacterAsync("other", Password, "aragorn");
        Assert.False(duplicate.Succeeded);
        Assert.False(duplicate.Unauthorized);
        Assert.Equal(CharacterCreateError.DuplicateName, duplicate.Error);

        var invalid = await h.Service.CreateCharacterAsync("hero", Password, "   ");
        Assert.False(invalid.Succeeded);
        Assert.Equal(CharacterCreateError.InvalidName, invalid.Error);
    }

    [Fact]
    public async Task Register_AlwaysCreatesAPlayerAccount() {
        using var store = new TempCharacterStore();
        var h = await StartAsync(store);

        var registered = await h.Service.RegisterAsync("NewHero", Password);

        Assert.True(registered.Succeeded, registered.Message);
        Assert.Equal(AccountRole.Player, registered.Account!.Role);
        Assert.False(registered.Account.IsGm);
    }

    private sealed record Harness(
        LoginTicketService Service,
        AuthService Auth,
        AuthTicketStore Tickets,
        CharacterService Characters,
        ManualTimeProvider Clock);
}

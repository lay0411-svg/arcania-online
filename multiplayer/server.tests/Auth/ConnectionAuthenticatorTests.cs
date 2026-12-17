using Server.Admin;
using Server.Auth;
using Server.Characters;
using Server.Persistence;
using Server.Tests.Infrastructure;
using Server.World.Game;
using Xunit;

namespace Server.Tests.Auth;

/// <summary>
/// The WebSocket handshake authenticator: a one-time ticket names the account, the character id must be owned by that
/// account, the stored row owns the character name, and GM authority comes from the server's account role/policy only.
/// </summary>
public sealed class ConnectionAuthenticatorTests {
    private static readonly DateTimeOffset Start = AuthTestDefaults.StartUtc;

    private sealed class Harness : IDisposable {
        public Harness(TempCharacterStore store, AdminConfig? admin = null) {
            Store = store;
            Clock = new ManualTimeProvider(Start);
            Tickets = new AuthTicketStore(Clock, TimeSpan.FromSeconds(60));
            Characters = new CharacterService(store.Characters, Clock);
            Authenticator = new ConnectionAuthenticator(Tickets, store.Accounts, Characters, admin);
        }

        public TempCharacterStore Store { get; }
        public ManualTimeProvider Clock { get; }
        public AuthTicketStore Tickets { get; }
        public CharacterService Characters { get; }
        public ConnectionAuthenticator Authenticator { get; }

        public async Task<StoredAccount> AccountAsync(string username, AccountRole role = AccountRole.Player) =>
            await Store.AddAccountAsync(username, role);

        public async Task<Character> CharacterAsync(long accountId, string name) {
            var created = await Characters.CreateAsync(accountId, name);
            Assert.True(created.Succeeded, created.Message);
            return created.Character!;
        }

        public void Dispose() => Store.Dispose();
    }

    private static async Task<Harness> StartAsync(AdminConfig? admin = null) {
        var store = await new TempCharacterStore().InitializeAsync();
        return new Harness(store, admin);
    }

    [Fact]
    public async Task ValidTicketAndOwnedCharacter_AuthenticatesAsTheTicketAccount() {
        using var h = await StartAsync();
        var account = await h.AccountAsync("Hero");
        var character = await h.CharacterAsync(account.AccountId, "Aragorn");
        var ticket = h.Tickets.Issue(account.AccountId);

        var outcome = await h.Authenticator.AuthenticateAsync(ticket.Value, character.CharacterId);

        Assert.True(outcome.Succeeded);
        Assert.Equal(ConnectionAuthFailure.None, outcome.Failure);
        Assert.Null(outcome.Message);
        Assert.Equal(account.AccountId, outcome.AccountId);
        Assert.Equal(character.CharacterId, outcome.CharacterId);
        Assert.Equal("Aragorn", outcome.CharacterName);
        Assert.NotNull(outcome.State);
        Assert.Equal("Aragorn", outcome.State!.CharacterName);
        Assert.False(outcome.IsGm);
        Assert.Equal(0, h.Tickets.OutstandingCount);

        // One-time: the same ticket cannot authenticate a second connection.
        var replay = await h.Authenticator.AuthenticateAsync(ticket.Value, character.CharacterId);
        Assert.False(replay.Succeeded);
        Assert.Equal(ConnectionAuthFailure.InvalidTicket, replay.Failure);
        Assert.Equal(0, replay.AccountId);
    }

    [Fact]
    public async Task MissingOrMalformedTicket_IsRefusedWithOneGenericMessage_WithoutConsumingAnything() {
        using var h = await StartAsync();
        var account = await h.AccountAsync("Hero");
        var character = await h.CharacterAsync(account.AccountId, "Aragorn");
        var live = h.Tickets.Issue(account.AccountId); // another account's pending ticket must stay intact

        foreach (var ticket in new string?[] { null, "", "   ", "not-a-ticket", new string('A', 43) }) {
            var outcome = await h.Authenticator.AuthenticateAsync(ticket, character.CharacterId);
            Assert.False(outcome.Succeeded);
            Assert.Equal(ConnectionAuthFailure.InvalidTicket, outcome.Failure);
            Assert.Equal(ConnectionAuthOutcome.TicketRefusedMessage, outcome.Message);
            Assert.Equal(0, outcome.AccountId);
            Assert.Null(outcome.State);
            Assert.False(outcome.IsGm);
        }

        Assert.True(h.Tickets.Redeem(live.Value).Succeeded);
    }

    [Fact]
    public async Task ExpiredTicket_IsRefused() {
        using var h = await StartAsync();
        var account = await h.AccountAsync("Hero");
        var character = await h.CharacterAsync(account.AccountId, "Aragorn");
        var ticket = h.Tickets.Issue(account.AccountId);
        h.Clock.Advance(TimeSpan.FromSeconds(60));

        var outcome = await h.Authenticator.AuthenticateAsync(ticket.Value, character.CharacterId);

        Assert.False(outcome.Succeeded);
        Assert.Equal(ConnectionAuthFailure.TicketExpired, outcome.Failure);
        Assert.Equal(ConnectionAuthOutcome.TicketRefusedMessage, outcome.Message);
        Assert.Equal(0, outcome.AccountId);
        Assert.Equal(0, h.Tickets.OutstandingCount);
    }

    [Fact]
    public async Task AnotherAccountsCharacterId_IsRefused_AndTheTicketIsSpent() {
        using var h = await StartAsync();
        var victim = await h.AccountAsync("Victim");
        var attacker = await h.AccountAsync("Attacker");
        var victimCharacter = await h.CharacterAsync(victim.AccountId, "RichHero");
        var attackerCharacter = await h.CharacterAsync(attacker.AccountId, "PoorHero");
        var attackerTicket = h.Tickets.Issue(attacker.AccountId);

        var forged = await h.Authenticator.AuthenticateAsync(attackerTicket.Value, victimCharacter.CharacterId);

        Assert.False(forged.Succeeded);
        Assert.Equal(ConnectionAuthFailure.CharacterNotOwned, forged.Failure);
        Assert.Equal(CharacterMessages.NotOwned, forged.Message);
        Assert.Equal(0, forged.AccountId);
        Assert.Null(forged.State);

        // The failed attempt consumed the ticket, so it cannot be retried against another character either.
        var retry = await h.Authenticator.AuthenticateAsync(attackerTicket.Value, attackerCharacter.CharacterId);
        Assert.False(retry.Succeeded);
        Assert.Equal(ConnectionAuthFailure.InvalidTicket, retry.Failure);

        // The victim's own character is untouched by the attempt.
        Assert.NotNull(await h.Characters.LoadAsync(victim.AccountId, victimCharacter.CharacterId));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-character-id")]
    [InlineData("../../etc/passwd")]
    [InlineData("00000000000000000000000000000000")]
    public async Task UnknownOrMalformedCharacterId_IsRefused(string? characterId) {
        using var h = await StartAsync();
        var account = await h.AccountAsync("Hero");
        await h.CharacterAsync(account.AccountId, "Aragorn");
        var ticket = h.Tickets.Issue(account.AccountId);

        var outcome = await h.Authenticator.AuthenticateAsync(ticket.Value, characterId);

        Assert.False(outcome.Succeeded);
        Assert.Equal(ConnectionAuthFailure.CharacterNotOwned, outcome.Failure);
        Assert.Equal(CharacterMessages.NotOwned, outcome.Message);
        Assert.Equal(0, outcome.AccountId);
    }

    [Fact]
    public async Task UnclaimedLegacyCharacter_IsRefusedForEveryAccount() {
        using var h = await StartAsync();
        var account = await h.AccountAsync("Hero");
        await h.CharacterAsync(account.AccountId, "OwnedHero");
        var legacyJson = CharacterStateSerializer.Serialize(CharacterDefaults.CreateInitialState("OldHero", "aresden"));
        var legacy = await h.Store.Characters.RegisterLegacyAsync(
            new NewLegacyCharacter("old-network-id", "OldHero", "oldhero", legacyJson, Start));
        var ticket = h.Tickets.Issue(account.AccountId);

        var outcome = await h.Authenticator.AuthenticateAsync(ticket.Value, legacy.CharacterId);

        Assert.False(outcome.Succeeded);
        Assert.Equal(ConnectionAuthFailure.CharacterNotOwned, outcome.Failure);
        Assert.Equal(CharacterMessages.NotOwned, outcome.Message);
        Assert.True(legacy.IsLegacyUnclaimed);
        Assert.Null((await h.Store.Characters.FindByLegacyNetworkIdAsync("old-network-id"))!.AccountId);
    }

    [Fact]
    public async Task CharacterNameStoredOnTheRow_WinsOverANameInsideTheStoredState() {
        using var h = await StartAsync();
        var account = await h.AccountAsync("Hero");
        var staleJson = CharacterStateSerializer.Serialize(CharacterDefaults.CreateInitialState("ForgedName", "aresden"));
        var row = await h.Store.Characters.CreateAsync(
            new NewCharacter(account.AccountId, "StoredName", "storedname", staleJson, Start));
        var ticket = h.Tickets.Issue(account.AccountId);

        var outcome = await h.Authenticator.AuthenticateAsync(ticket.Value, row.CharacterId);

        Assert.True(outcome.Succeeded);
        Assert.Equal("StoredName", outcome.CharacterName);
        Assert.Equal("StoredName", outcome.State!.CharacterName);
    }

    [Fact]
    public async Task AccountMissingAfterTicketIssued_IsRefused() {
        using var h = await StartAsync();
        var account = await h.AccountAsync("Hero");
        var ticket = h.Tickets.Issue(account.AccountId);
        await using (var connection = h.Store.OpenRawConnection()) {
            await using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM accounts WHERE account_id = $id;";
            command.Parameters.AddWithValue("$id", account.AccountId);
            await command.ExecuteNonQueryAsync();
        }

        var outcome = await h.Authenticator.AuthenticateAsync(ticket.Value, "00000000000000000000000000000000");

        Assert.False(outcome.Succeeded);
        Assert.Equal(ConnectionAuthFailure.AccountUnavailable, outcome.Failure);
        Assert.Equal(ConnectionAuthOutcome.TicketRefusedMessage, outcome.Message);
    }

    [Fact]
    public async Task GmRoleOnTheAccountRow_GrantsAuthority() {
        using var h = await StartAsync();
        var gmAccount = await h.AccountAsync("Operator", AccountRole.Gm);
        var gmCharacter = await h.CharacterAsync(gmAccount.AccountId, "OperatorHero");
        var ticket = h.Tickets.Issue(gmAccount.AccountId);

        var outcome = await h.Authenticator.AuthenticateAsync(ticket.Value, gmCharacter.CharacterId);

        Assert.True(outcome.Succeeded);
        Assert.True(outcome.IsGm);
        Assert.Equal(gmAccount.AccountId, outcome.AccountId);
    }

    [Fact]
    public async Task PlayerAccount_StaysNonGm_EvenWhenTheAllowlistNamesSomeoneElse() {
        using var h = await StartAsync(new AdminConfig(new[] { "gmuser" }));
        var player = await h.AccountAsync("Hero");
        var playerCharacter = await h.CharacterAsync(player.AccountId, "Aragorn");
        var ticket = h.Tickets.Issue(player.AccountId);

        var outcome = await h.Authenticator.AuthenticateAsync(ticket.Value, playerCharacter.CharacterId);

        Assert.True(outcome.Succeeded);
        Assert.False(outcome.IsGm);
    }

    [Fact]
    public async Task Allowlist_MatchesTheServerVerifiedAccountUsername() {
        using var h = await StartAsync(new AdminConfig(new[] { " GMUser " }));
        var account = await h.AccountAsync("gmuser");
        var character = await h.CharacterAsync(account.AccountId, "AllowlistedHero");
        var ticket = h.Tickets.Issue(account.AccountId);

        var outcome = await h.Authenticator.AuthenticateAsync(ticket.Value, character.CharacterId);

        Assert.True(outcome.Succeeded);
        Assert.True(outcome.IsGm);
    }

    [Fact]
    public async Task ForgedIds_CannotEscalateAPlayerIntoGm() {
        using var h = await StartAsync(new AdminConfig(new[] { "gm-1", "gmuser" }));
        var gmAccount = await h.AccountAsync("gmuser", AccountRole.Gm);
        var gmCharacter = await h.CharacterAsync(gmAccount.AccountId, "OperatorHero");
        var player = await h.AccountAsync("Hero");
        var playerCharacter = await h.CharacterAsync(player.AccountId, "Aragorn");
        var ticket = h.Tickets.Issue(player.AccountId);

        // Trying the GM's character id, the GM's username, or the legacy allowlist id as a character id all fail.
        foreach (var forgedCharacterId in new[] { gmCharacter.CharacterId, "gmuser", "gm-1" }) {
            var freshTicket = h.Tickets.Issue(player.AccountId);
            var outcome = await h.Authenticator.AuthenticateAsync(freshTicket.Value, forgedCharacterId);
            Assert.False(outcome.Succeeded);
            Assert.False(outcome.IsGm);
        }

        var outcome2 = await h.Authenticator.AuthenticateAsync(ticket.Value, playerCharacter.CharacterId);
        Assert.True(outcome2.Succeeded);
        Assert.False(outcome2.IsGm);
    }

    [Fact]
    public async Task FailureOutcomes_NeverCarryTheTicketValue() {
        using var h = await StartAsync();
        var account = await h.AccountAsync("Hero");
        var character = await h.CharacterAsync(account.AccountId, "Aragorn");
        var ticket = h.Tickets.Issue(account.AccountId);
        var other = await h.AccountAsync("Other");
        var otherCharacter = await h.CharacterAsync(other.AccountId, "Sauron");

        var wrongCharacter = await h.Authenticator.AuthenticateAsync(ticket.Value, otherCharacter.CharacterId);

        Assert.False(wrongCharacter.Succeeded);
        Assert.DoesNotContain(ticket.Value, wrongCharacter.LogDetail ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain(ticket.Value, wrongCharacter.Message ?? string.Empty, StringComparison.Ordinal);
        Assert.NotNull(character);
    }
}

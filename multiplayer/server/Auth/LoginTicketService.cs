using Server.Characters;

namespace Server.Auth;

/// <summary>A character an account owns, as listed for the client after login.</summary>
/// <param name="CharacterId">Opaque server-issued id the client sends back in the WebSocket handshake.</param>
/// <param name="Name">Display name stored with the character (the server's name, never the client's).</param>
public sealed record OwnedCharacterSummary(string CharacterId, string Name);

/// <summary>Outcome of <see cref="LoginTicketService.LoginAsync"/>.</summary>
/// <param name="Succeeded">True when the credentials matched and <paramref name="Ticket"/> was issued.</param>
/// <param name="Account">The authenticated account (hash-free); null on failure.</param>
/// <param name="Ticket">One-time WebSocket ticket (plaintext shown only here); null on failure.</param>
/// <param name="ExpiresAtUtc">Instant the ticket stops being accepted; default on failure.</param>
/// <param name="Characters">Characters the account owns, for the client to choose from.</param>
/// <param name="Message">Generic failure text safe to show a player; null on success.</param>
public sealed record LoginTicketResult(
    bool Succeeded,
    Account? Account,
    string? Ticket,
    DateTimeOffset ExpiresAtUtc,
    IReadOnlyList<OwnedCharacterSummary> Characters,
    string? Message) {
    /// <summary>Successful login with a fresh one-time ticket.</summary>
    public static LoginTicketResult Success(Account account, IssuedTicket issued, IReadOnlyList<OwnedCharacterSummary> characters) =>
        new(true, account, issued.Value, issued.ExpiresAtUtc, characters, null);

    /// <summary>Rejected login; carries the same generic message as <see cref="IAuthService.LoginAsync"/>.</summary>
    public static LoginTicketResult Failure(string? message) =>
        new(false, null, null, default, Array.Empty<OwnedCharacterSummary>(), message ?? AuthMessages.InvalidCredentials);
}

/// <summary>Outcome of <see cref="LoginTicketService.CreateCharacterAsync"/>.</summary>
/// <param name="Succeeded">True when the character was created for the authenticated account.</param>
/// <param name="Unauthorized">True when the supplied credentials did not match an account.</param>
/// <param name="Character">The created character; null on failure.</param>
/// <param name="Error">Character creation error; <see cref="CharacterCreateError.None"/> on success or when unauthorized.</param>
/// <param name="Message">Text safe to show a player; null on success.</param>
public sealed record CharacterCreationOutcome(
    bool Succeeded,
    bool Unauthorized,
    Character? Character,
    CharacterCreateError Error,
    string? Message) {
    /// <summary>Successful creation.</summary>
    public static CharacterCreationOutcome Success(Character character) =>
        new(true, false, character, CharacterCreateError.None, null);

    /// <summary>Credentials did not match; the caller must re-authenticate.</summary>
    public static CharacterCreationOutcome Rejected(string? message) =>
        new(false, true, null, CharacterCreateError.None, message ?? AuthMessages.InvalidCredentials);

    /// <summary>Authenticated, but the name was refused.</summary>
    public static CharacterCreationOutcome Failure(CharacterCreateError error, string? message) =>
        new(false, false, null, error, message);
}

/// <summary>
/// The HTTP login path: verifies a username and password through <see cref="IAuthService"/>, and only on success issues
/// a one-time WebSocket ticket tied to the account together with the account's character list.
/// </summary>
/// <remarks>
/// Kept free of ASP.NET and WebSocket types so the whole flow can be driven directly from tests; <c>Server.cs</c> is a
/// thin JSON wrapper over this class. A failed login issues no ticket and reveals nothing about whether the username
/// exists. Character creation re-checks the same credentials instead of reusing a ticket, because a ticket is consumed
/// by the handshake and must never become a reusable session token.
/// </remarks>
public sealed class LoginTicketService {
    private readonly IAuthService auth;
    private readonly AuthTicketStore tickets;
    private readonly CharacterService characters;

    /// <summary>Creates the service over the account, ticket, and character services.</summary>
    public LoginTicketService(IAuthService auth, AuthTicketStore tickets, CharacterService characters) {
        this.auth = auth ?? throw new ArgumentNullException(nameof(auth));
        this.tickets = tickets ?? throw new ArgumentNullException(nameof(tickets));
        this.characters = characters ?? throw new ArgumentNullException(nameof(characters));
    }

    /// <summary>Verifies credentials and, on success, issues a one-time ticket bound to the account.</summary>
    public async Task<LoginTicketResult> LoginAsync(string? username, string? password, CancellationToken cancellationToken = default) {
        var login = await auth.LoginAsync(username, password, cancellationToken);
        if (!login.Succeeded || login.Account is null) {
            return LoginTicketResult.Failure(login.Message);
        }

        var account = login.Account;
        var issued = tickets.Issue(account.AccountId);
        var owned = await characters.ListAsync(account.AccountId, cancellationToken);
        var summaries = owned
            .Select(character => new OwnedCharacterSummary(character.CharacterId, character.Name))
            .ToArray();
        return LoginTicketResult.Success(account, issued, summaries);
    }

    /// <summary>Registers a new player account (self-service signup can never ask for GM authority).</summary>
    public Task<RegisterResult> RegisterAsync(string? username, string? password, CancellationToken cancellationToken = default) =>
        auth.RegisterAsync(username, password, cancellationToken);

    /// <summary>
    /// Creates a character for the account whose credentials match <paramref name="username"/> and
    /// <paramref name="password"/>.
    /// </summary>
    public async Task<CharacterCreationOutcome> CreateCharacterAsync(
        string? username,
        string? password,
        string? characterName,
        CancellationToken cancellationToken = default) {
        var login = await auth.LoginAsync(username, password, cancellationToken);
        if (!login.Succeeded || login.Account is null) {
            return CharacterCreationOutcome.Rejected(login.Message);
        }

        var created = await characters.CreateAsync(login.Account.AccountId, characterName, cancellationToken: cancellationToken);
        if (!created.Succeeded || created.Character is null) {
            return CharacterCreationOutcome.Failure(created.Error, created.Message);
        }

        return CharacterCreationOutcome.Success(created.Character);
    }
}

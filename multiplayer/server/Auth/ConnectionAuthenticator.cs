using Server.Admin;
using Server.Characters;
using Server.Persistence;
using Server.World.Game;

namespace Server.Auth;

/// <summary>Why a WebSocket authentication attempt was refused (for server logs; clients get one generic message).</summary>
public enum ConnectionAuthFailure {
    /// <summary>No failure; the connection is authenticated.</summary>
    None = 0,

    /// <summary>The ticket was missing, malformed, unknown, or already used.</summary>
    InvalidTicket = 1,

    /// <summary>The ticket was genuine but its lifetime passed (or had already been consumed as expired).</summary>
    TicketExpired = 2,

    /// <summary>The account the ticket named no longer exists.</summary>
    AccountUnavailable = 3,

    /// <summary>The requested character does not exist, is unclaimed, or belongs to another account.</summary>
    CharacterNotOwned = 4,
}

/// <summary>Outcome of <see cref="ConnectionAuthenticator.AuthenticateAsync"/>.</summary>
/// <param name="Succeeded">True when the ticket was consumed and the account owns the character.</param>
/// <param name="AccountId">Authenticated account id; 0 on failure.</param>
/// <param name="CharacterId">The owned character id that was verified; empty on failure.</param>
/// <param name="CharacterName">Character name stored with the row (never a client-supplied name); empty on failure.</param>
/// <param name="State">Character state to join with, with its name pinned to <paramref name="CharacterName"/>; null on failure.</param>
/// <param name="IsGm">GM authority resolved from the account store and server-side policy.</param>
/// <param name="Failure">Reason for a refusal; <see cref="ConnectionAuthFailure.None"/> on success.</param>
/// <param name="Message">Text sent to the client before closing; null on success.</param>
public sealed record ConnectionAuthOutcome(
    bool Succeeded,
    long AccountId,
    string CharacterId,
    string CharacterName,
    PlayerPersistenceState? State,
    bool IsGm,
    ConnectionAuthFailure Failure,
    string? Message) {
    /// <summary>Generic refusal for any ticket problem; deliberately does not say why.</summary>
    public const string TicketRefusedMessage = "Authentication failed.";

    internal static ConnectionAuthOutcome Refused(ConnectionAuthFailure failure, string? message, string? logDetail = null) =>
        new(false, 0, string.Empty, string.Empty, null, false, failure, message ?? TicketRefusedMessage) { LogDetail = logDetail };

    /// <summary>Short server-side detail (never contains the ticket value).</summary>
    public string? LogDetail { get; init; }
}

/// <summary>
/// Turns a WebSocket <c>AuthenticateRequest</c> into an authenticated <c>AccountId</c> and its owned character.
/// </summary>
/// <remarks>
/// <para>
/// This is the single place the WebSocket handshake trusts anything an unauthenticated client sent: a one-time ticket
/// and a character id. The ticket is exchanged through <see cref="AuthTicketStore.Redeem"/>, which consumes it
/// atomically and returns the <see cref="Account"/> id — the account is never taken from the request. The character is
/// then loaded through <see cref="CharacterService.LoadAsync(long, string?, CancellationToken)"/>, whose query carries
/// <c>account_id = @accountId</c>, so another account's character, an unclaimed legacy character, and a made-up id all
/// answer <see langword="null"/> and are refused alike.
/// </para>
/// <para>
/// GM authority is resolved from the stored account role (and the server-side allowlist matched against the stored
/// username), never from anything the client sends.
/// </para>
/// </remarks>
public sealed class ConnectionAuthenticator {
    private readonly AuthTicketStore tickets;
    private readonly IAccountRepository accounts;
    private readonly CharacterService characters;
    private readonly AdminConfig? admin;

    /// <summary>Creates the authenticator.</summary>
    /// <param name="tickets">One-time ticket store the login endpoint issued from.</param>
    /// <param name="accounts">Account store used to re-read the account (and its role) at handshake time.</param>
    /// <param name="characters">Ownership-checked character service.</param>
    /// <param name="admin">Server-side GM policy; null grants nothing extra.</param>
    public ConnectionAuthenticator(
        AuthTicketStore tickets,
        IAccountRepository accounts,
        CharacterService characters,
        AdminConfig? admin) {
        this.tickets = tickets ?? throw new ArgumentNullException(nameof(tickets));
        this.accounts = accounts ?? throw new ArgumentNullException(nameof(accounts));
        this.characters = characters ?? throw new ArgumentNullException(nameof(characters));
        this.admin = admin;
    }

    /// <summary>Verifies and consumes <paramref name="ticket"/>, then loads <paramref name="characterId"/> for its account.</summary>
    /// <param name="ticket">Ticket text from <c>AuthenticateRequest.ticket</c>.</param>
    /// <param name="characterId">Character id from <c>AuthenticateRequest.character_id</c>.</param>
    /// <param name="cancellationToken">Cancels the account/character lookups.</param>
    public async Task<ConnectionAuthOutcome> AuthenticateAsync(
        string? ticket,
        string? characterId,
        CancellationToken cancellationToken = default) {
        var redemption = tickets.Redeem(ticket);
        switch (redemption.Status) {
            case TicketRedemptionStatus.Redeemed:
                break;
            case TicketRedemptionStatus.Expired:
                return ConnectionAuthOutcome.Refused(ConnectionAuthFailure.TicketExpired, ConnectionAuthOutcome.TicketRefusedMessage, "ticket expired");
            default:
                return ConnectionAuthOutcome.Refused(ConnectionAuthFailure.InvalidTicket, ConnectionAuthOutcome.TicketRefusedMessage, "ticket missing, unknown, or already used");
        }

        var stored = await accounts.FindByIdAsync(redemption.AccountId, cancellationToken);
        if (stored is null) {
            return ConnectionAuthOutcome.Refused(ConnectionAuthFailure.AccountUnavailable, ConnectionAuthOutcome.TicketRefusedMessage, $"account {redemption.AccountId} no longer exists");
        }

        if (!CharacterIds.IsValidId(characterId)) {
            return ConnectionAuthOutcome.Refused(ConnectionAuthFailure.CharacterNotOwned, CharacterMessages.NotOwned, "character id malformed");
        }

        var loaded = await characters.LoadAsync(stored.AccountId, characterId, cancellationToken);
        if (loaded is null) {
            return ConnectionAuthOutcome.Refused(ConnectionAuthFailure.CharacterNotOwned, CharacterMessages.NotOwned, "character missing, unclaimed, or owned by another account");
        }

        var account = stored.ToAccount();
        var isGm = GmAccess.IsGm(admin, account);
        var state = loaded.State with { CharacterName = loaded.Character.Name };
        return new ConnectionAuthOutcome(
            true,
            account.AccountId,
            loaded.Character.CharacterId,
            loaded.Character.Name,
            state,
            isGm,
            ConnectionAuthFailure.None,
            null);
    }
}

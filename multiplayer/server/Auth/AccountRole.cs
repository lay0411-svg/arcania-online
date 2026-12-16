namespace Server.Auth;

/// <summary>
/// Authority an account holds on the server. It is the account-level counterpart of the per-session
/// <c>PlayerSession.IsGm</c> flag, so later phases can resolve GM authority from the account store instead of
/// the client-supplied id allowlist in <c>admin.gmNetworkIds</c>.
/// </summary>
/// <remarks>
/// <see cref="Player"/> is deliberately the zero value: an account (or a row whose role could not be read) is a normal
/// player unless something explicitly grants more. Never add a value above <see cref="Gm"/> whose zero-value meaning
/// would be broader than <see cref="Player"/>.
/// </remarks>
public enum AccountRole {
    /// <summary>Ordinary player: no admin payloads, no GM dialogs.</summary>
    Player = 0,

    /// <summary>Game master: may use the admin-only client payloads listed in <c>GmAccess.AdminPayloadCases</c>.</summary>
    Gm = 1,
}

/// <summary>
/// Converts <see cref="AccountRole"/> to and from the text stored in the <c>accounts.role</c> column.
/// </summary>
/// <remarks>
/// The database keeps the role as text (<c>'player'</c> / <c>'gm'</c>) rather than as an enum ordinal so that adding,
/// removing, or reordering enum members can never silently change what an existing row means. The <c>CHECK</c>
/// constraint in <see cref="Server.Persistence.AccountSchema"/> keeps the column inside this vocabulary.
/// </remarks>
public static class AccountRoleExtensions {
    /// <summary>Database text for <see cref="AccountRole.Player"/>.</summary>
    public const string PlayerDbValue = "player";

    /// <summary>Database text for <see cref="AccountRole.Gm"/>.</summary>
    public const string GmDbValue = "gm";

    /// <summary>Database text for <paramref name="role"/>.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a defined role.</exception>
    public static string ToDbValue(this AccountRole role) => role switch {
        AccountRole.Player => PlayerDbValue,
        AccountRole.Gm => GmDbValue,
        _ => throw new ArgumentOutOfRangeException(nameof(role), role, "Unknown account role."),
    };

    /// <summary>Parses database text (case-insensitive, trimmed) into a role.</summary>
    /// <param name="value">Column value; <see langword="null"/> or unknown text fails.</param>
    /// <param name="role">Parsed role, or <see cref="AccountRole.Player"/> when parsing fails.</param>
    public static bool TryParseDbValue(string? value, out AccountRole role) {
        role = AccountRole.Player;
        if (string.IsNullOrWhiteSpace(value)) {
            return false;
        }

        switch (value.Trim().ToLowerInvariant()) {
            case PlayerDbValue:
                role = AccountRole.Player;
                return true;
            case GmDbValue:
                role = AccountRole.Gm;
                return true;
            default:
                return false;
        }
    }
}

namespace Server.Auth;

/// <summary>Why a registration was refused.</summary>
public enum RegisterError {
    /// <summary>No error; the account was created.</summary>
    None = 0,

    /// <summary>The username is empty, too short/long, or contains characters outside the allowed set.</summary>
    InvalidUsername = 1,

    /// <summary>The password is empty, too short, too long, or only whitespace.</summary>
    WeakPassword = 2,

    /// <summary>The username is already taken (compared case- and Unicode-insensitively).</summary>
    UsernameTaken = 3,
}

/// <summary>Outcome of <see cref="IAuthService.RegisterAsync"/>.</summary>
/// <param name="Succeeded">True when <paramref name="Account"/> holds the new account.</param>
/// <param name="Account">The created account (hash-free); null on failure.</param>
/// <param name="Error">Reason for a failure; <see cref="RegisterError.None"/> on success.</param>
/// <param name="Message">Text safe to show a player; null on success.</param>
public sealed record RegisterResult(bool Succeeded, Account? Account, RegisterError Error, string? Message) {
    /// <summary>Successful registration.</summary>
    public static RegisterResult Success(Account account) => new(true, account, RegisterError.None, null);

    /// <summary>Refused registration with the reason and a player-facing message.</summary>
    public static RegisterResult Failure(RegisterError error, string message) => new(false, null, error, message);
}

/// <summary>Why a login was refused.</summary>
public enum LoginError {
    /// <summary>No error; the credentials matched.</summary>
    None = 0,

    /// <summary>
    /// The username/password pair did not match an account. Deliberately the only failure value: whether the account
    /// exists, whether the casing of the username was right, and whether the password was merely wrong are not
    /// distinguishable to the caller (or to an attacker enumerating accounts).
    /// </summary>
    InvalidCredentials = 1,
}

/// <summary>Outcome of <see cref="IAuthService.LoginAsync"/>.</summary>
/// <param name="Succeeded">True when <paramref name="Account"/> holds the authenticated account.</param>
/// <param name="Account">The authenticated account (hash-free); null on failure.</param>
/// <param name="Error">Reason for a failure; <see cref="LoginError.None"/> on success.</param>
/// <param name="Message">Text safe to show a player; null on success.</param>
public sealed record LoginResult(bool Succeeded, Account? Account, LoginError Error, string? Message) {
    /// <summary>Successful login.</summary>
    public static LoginResult Success(Account account) => new(true, account, LoginError.None, null);

    /// <summary>The one generic failure every rejected login answers with.</summary>
    public static LoginResult InvalidCredentials() =>
        new(false, null, LoginError.InvalidCredentials, AuthMessages.InvalidCredentials);
}

/// <summary>Player-facing auth messages shared by the service and its callers (so 1-3 sends the same wording).</summary>
public static class AuthMessages {
    /// <summary>Reply for any rejected login, whatever the underlying reason.</summary>
    public const string InvalidCredentials = "Invalid username or password.";

    /// <summary>Reply when a registration collides with an existing username.</summary>
    public const string UsernameTaken = "That username is already taken.";

    /// <summary>
    /// Reply when a login or character request is stopped by rate limiting or a temporary account lockout. Deliberately
    /// the same wording for both so the answer never reveals whether the account exists.
    /// </summary>
    public const string TooManyAttempts = "Too many attempts. Please try again later.";
}

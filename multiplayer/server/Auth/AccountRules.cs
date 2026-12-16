using System.Text;

namespace Server.Auth;

/// <summary>
/// The single place that decides what a username and a password may look like, and what the canonical (lookup) form of
/// a username is.
/// </summary>
/// <remarks>
/// Registration and login both go through <see cref="TryNormalizeUsername"/>; a second normalization rule anywhere else
/// would let one person own two accounts (<c>"Admin"</c> and <c>"admin"</c>) or lock themselves out of the account they
/// registered. The rules are deliberately policy-light on the password (length only, no character-class checklist), which
/// is what NIST SP 800-63B recommends: length and a high ceiling matter, forced symbol soup does not.
/// </remarks>
public static class AccountRules {
    /// <summary>Shortest accepted username, in characters after normalization.</summary>
    public const int MinUsernameLength = 3;

    /// <summary>Longest accepted username, in characters after normalization.</summary>
    public const int MaxUsernameLength = 24;

    /// <summary>Shortest accepted password, in characters. Callers may raise this through <c>auth.passwordMinLength</c>.</summary>
    public const int MinPasswordLength = 8;

    /// <summary>
    /// Longest accepted password, in characters. Only a hash is stored, so the ceiling exists to bound the work one
    /// request can queue on the password hasher, not the column.
    /// </summary>
    public const int MaxPasswordLength = 128;

    /// <summary>
    /// Canonical lookup form of a username: trimmed, Unicode-normalized to KC, then invariant lower-case.
    /// </summary>
    /// <remarks>
    /// KC (compatibility composition) folds full-width and other compatibility forms onto their plain counterparts, so
    /// <c>"ＡＤＭＩＮ"</c> and <c>"admin"</c> cannot become two accounts that look identical in a player list; it also
    /// composes decomposed Hangul so the two ways of typing one Korean name share one account. Lower-casing is invariant
    /// so the result never depends on the server's locale.
    /// </remarks>
    public static string NormalizeUsername(string username) {
        ArgumentNullException.ThrowIfNull(username);
        return username.Trim().Normalize(NormalizationForm.FormKC).ToLowerInvariant();
    }

    /// <summary>
    /// Validates a username from an untrusted caller and returns both the spelling to store and the lookup key.
    /// </summary>
    /// <param name="raw">Username as submitted (may carry surrounding whitespace and any casing).</param>
    /// <param name="username">Spelling to store and show: trimmed and Unicode-normalized, original casing kept.</param>
    /// <param name="normalized">Lookup key from <see cref="NormalizeUsername"/>; empty when validation fails.</param>
    /// <param name="error">User-facing reason when validation fails; <see langword="null"/> on success.</param>
    public static bool TryNormalizeUsername(string? raw, out string username, out string normalized, out string? error) {
        username = string.Empty;
        normalized = string.Empty;

        if (string.IsNullOrWhiteSpace(raw)) {
            error = "Username is required.";
            return false;
        }

        if (raw.Any(char.IsControl)) {
            error = "Username contains invalid characters.";
            return false;
        }

        var trimmed = raw.Trim();
        var canonical = trimmed.Normalize(NormalizationForm.FormKC);
        if (canonical.Length < MinUsernameLength || canonical.Length > MaxUsernameLength) {
            error = $"Username must be {MinUsernameLength}-{MaxUsernameLength} characters long.";
            return false;
        }

        var hasLetterOrDigit = false;
        foreach (var c in canonical) {
            if (char.IsLetterOrDigit(c)) {
                hasLetterOrDigit = true;
                continue;
            }

            if (c is '.' or '_' or '-') {
                continue;
            }

            error = "Username may contain letters, digits, and . _ - only.";
            return false;
        }

        if (!hasLetterOrDigit) {
            error = "Username must contain at least one letter or digit.";
            return false;
        }

        username = canonical;
        normalized = canonical.ToLowerInvariant();
        error = null;
        return true;
    }

    /// <summary>
    /// Validates a password from an untrusted caller against the length policy.
    /// </summary>
    /// <param name="password">Password as submitted; leading and trailing spaces are significant and kept.</param>
    /// <param name="minimumLength">Effective minimum length (from <c>auth.passwordMinLength</c>, never below <see cref="MinPasswordLength"/>).</param>
    /// <param name="error">User-facing reason when validation fails; <see langword="null"/> on success.</param>
    public static bool TryValidatePassword(string? password, int minimumLength, out string? error) {
        var minimum = Math.Clamp(minimumLength, MinPasswordLength, MaxPasswordLength);
        if (string.IsNullOrEmpty(password)) {
            error = "Password is required.";
            return false;
        }

        if (password.Length < minimum) {
            error = $"Password must be at least {minimum} characters long.";
            return false;
        }

        if (password.Length > MaxPasswordLength) {
            error = $"Password cannot be longer than {MaxPasswordLength} characters.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(password)) {
            error = "Password cannot be only spaces.";
            return false;
        }

        error = null;
        return true;
    }
}

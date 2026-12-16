using System.Text;

namespace Server.Security;

/// <summary>
/// One place that turns the identity strings a client sends in <c>AuthenticateRequest</c> into the canonical form the
/// server keys everything on (sessions, GM allowlist, character save files).
/// </summary>
/// <remarks>
/// The bundled authentication is deliberately minimal: the client names itself. That makes the raw string unsafe to use
/// as an identity — <c>"GM-1"</c>, <c>"gm-1"</c> and <c>"  GM-1  "</c> are the same person, and using them verbatim
/// created duplicate sessions for one player and multi-case save files for one character. Everything that compares or
/// stores a network id goes through <see cref="NormalizeNetworkId"/> so one player is always one session and one file.
/// </remarks>
public static class PlayerIdentity {
    /// <summary>
    /// Maximum accepted length of the authenticate network id. Real ids (MAC address, uuid, dev names) are far shorter;
    /// the limit only keeps an attacker from pushing megabyte-sized keys into session dictionaries and file names.
    /// </summary>
    public const int MaxNetworkIdLength = 128;

    /// <summary>
    /// Canonical network id: trimmed and lower-cased with the invariant culture, so case and surrounding whitespace can
    /// never split one player into two sessions or two save files.
    /// </summary>
    public static string NormalizeNetworkId(string? networkId) {
        return string.IsNullOrEmpty(networkId) ? string.Empty : networkId.Trim().ToLowerInvariant();
    }

    /// <summary>Validates and canonicalizes an authenticate network id.</summary>
    /// <param name="raw">Value from <c>AuthenticateRequest.id</c>.</param>
    /// <param name="normalized">Canonical id to use as the session key; empty when validation fails.</param>
    /// <param name="error">Client-facing reason when validation fails; null on success.</param>
    public static bool TryNormalizeNetworkId(string? raw, out string normalized, out string? error) {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(raw)) {
            error = "Authentication id is required.";
            return false;
        }

        if (ContainsControlCharacter(raw)) {
            error = "Authentication id contains invalid characters.";
            return false;
        }

        var candidate = NormalizeNetworkId(raw);
        if (candidate.Length > MaxNetworkIdLength) {
            error = $"Authentication id cannot exceed {MaxNetworkIdLength} characters.";
            return false;
        }

        normalized = candidate;
        error = null;
        return true;
    }

    /// <summary>True when <paramref name="value"/> contains a control character (including CR/LF/NUL).</summary>
    public static bool ContainsControlCharacter(string value) {
        foreach (var c in value) {
            if (char.IsControl(c)) {
                return true;
            }
        }

        return false;
    }

    /// <summary>Collapses runs of whitespace into one space and trims the result.</summary>
    public static string CollapseWhitespace(string value) {
        ArgumentNullException.ThrowIfNull(value);
        var builder = new StringBuilder(value.Length);
        var pendingSpace = false;
        foreach (var c in value) {
            if (char.IsWhiteSpace(c)) {
                pendingSpace = builder.Length > 0;
                continue;
            }

            if (pendingSpace) {
                builder.Append(' ');
                pendingSpace = false;
            }

            builder.Append(c);
        }

        return builder.ToString();
    }

    /// <summary>
    /// Canonical save file for a network id: <c>{charactersDirectory}/{normalized id}.json</c>, or null when the id is
    /// empty or cannot be a file name (path separators, reserved characters), which the caller logs and skips.
    /// </summary>
    public static string? CreatePlayerSavePath(string charactersDirectory, string? networkId) {
        if (string.IsNullOrWhiteSpace(charactersDirectory)) {
            return null;
        }

        var normalized = NormalizeNetworkId(networkId);
        if (normalized.Length == 0 ||
            normalized.Length > MaxNetworkIdLength ||
            normalized.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            normalized.Contains(Path.DirectorySeparatorChar) ||
            normalized.Contains(Path.AltDirectorySeparatorChar)) {
            return null;
        }

        return Path.Combine(charactersDirectory, $"{normalized}.json");
    }

    /// <summary>
    /// Save file to read: the canonical path when it exists, otherwise an existing file whose name only differs in case
    /// or padding (saves written before ids were normalized), so an existing character is not replaced by an empty one.
    /// Falls back to the canonical path for new saves.
    /// </summary>
    public static string? ResolvePlayerSavePath(string charactersDirectory, string? networkId) {
        var canonicalPath = CreatePlayerSavePath(charactersDirectory, networkId);
        if (canonicalPath is null) {
            return null;
        }

        if (File.Exists(canonicalPath) || !Directory.Exists(charactersDirectory)) {
            return canonicalPath;
        }

        var canonicalFileName = Path.GetFileName(canonicalPath);
        try {
            foreach (var candidate in Directory.EnumerateFiles(charactersDirectory, "*.json")) {
                if (string.Equals(Path.GetFileName(candidate), canonicalFileName, StringComparison.OrdinalIgnoreCase)) {
                    return candidate;
                }
            }
        } catch (IOException) {
        } catch (UnauthorizedAccessException) {
        }

        return canonicalPath;
    }
}

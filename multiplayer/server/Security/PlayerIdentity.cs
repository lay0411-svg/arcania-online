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
    /// Maximum accepted length of a character display name. The stock client has no input limit, and the name is shown to
    /// other players and used in save files, so the server caps it here (20 collated characters keeps room for Korean names).
    /// </summary>
    public const int MaxCharacterNameLength = 20;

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
    /// Validates and canonicalizes a character display name from <c>AuthenticateRequest.character_name</c>: required,
    /// no control characters, whitespace collapsed, length capped by <see cref="MaxCharacterNameLength"/>.
    /// </summary>
    /// <param name="raw">Value from the authenticate request or a stored save file.</param>
    /// <param name="normalized">Canonical name to store and show; empty when validation fails.</param>
    /// <param name="error">Client-facing reason when validation fails; null on success.</param>
    public static bool TryNormalizeCharacterName(string? raw, out string normalized, out string? error) {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(raw)) {
            error = "Character name is required.";
            return false;
        }

        if (ContainsControlCharacter(raw)) {
            error = "Character name contains invalid characters.";
            return false;
        }

        var candidate = CollapseWhitespace(raw);
        if (candidate.Length == 0) {
            error = "Character name is required.";
            return false;
        }

        if (candidate.Length > MaxCharacterNameLength) {
            error = $"Character name cannot exceed {MaxCharacterNameLength} characters.";
            return false;
        }

        normalized = candidate;
        error = null;
        return true;
    }

    /// <summary>Canonical display name, or an empty string when <paramref name="raw"/> is not a usable name.</summary>
    public static string NormalizeCharacterName(string? raw) {
        return TryNormalizeCharacterName(raw, out var normalized, out _) ? normalized : string.Empty;
    }

    /// <summary>
    /// Name the server must use for a newly authenticated session: the name already stored with the character wins, so a
    /// returning client cannot rename or impersonate a saved character. A save without a usable name (older files, first
    /// login) keeps the validated client name.
    /// </summary>
    public static string ResolveStoredCharacterName(string? storedName, string? clientName) {
        var stored = NormalizeCharacterName(storedName);
        return stored.Length > 0 ? stored : NormalizeCharacterName(clientName);
    }

    /// <summary>
    /// Storage and lookup key for a character name: the canonical name folded to Unicode compatibility form (KC) and
    /// invariant lower case.
    /// </summary>
    /// <remarks>
    /// One name, one character. The fold is what stops a second character from being registered as <c>"ＡＢＣ"</c> while
    /// <c>"ABC"</c> exists — the two render identically in a player list, so a person cannot tell them apart. Empty when
    /// <paramref name="raw"/> is not a usable name.
    /// </remarks>
    public static string NormalizeCharacterNameKey(string? raw) {
        var normalized = NormalizeCharacterName(raw);
        return normalized.Length == 0 ? string.Empty : normalized.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
    }

    /// <summary>True when two display names refer to the same character (canonical form, ordinal ignore case).</summary>
    public static bool CharacterNamesEqual(string? left, string? right) {
        var normalizedLeft = NormalizeCharacterName(left);
        var normalizedRight = NormalizeCharacterName(right);
        return normalizedLeft.Length > 0 &&
            string.Equals(normalizedLeft, normalizedRight, StringComparison.OrdinalIgnoreCase);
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

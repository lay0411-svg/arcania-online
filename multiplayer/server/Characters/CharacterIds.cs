namespace Server.Characters;

/// <summary>
/// Creates and recognises <c>character_id</c> values.
/// </summary>
/// <remarks>
/// The id is a version-4 GUID rendered without dashes by the server, never by a client. It is deliberately opaque: a
/// character id is a <em>name</em> for a row, not a credential. Every read, save, and list still filters on the owning
/// account, so knowing an id that belongs to someone else gets a caller nothing (see
/// <see cref="Persistence.ICharacterRepository.FindOwnedAsync"/>).
/// </remarks>
public static class CharacterIds {
    /// <summary>Length of an id produced by <see cref="NewId"/> (a GUID in <c>"N"</c> format).</summary>
    public const int IdLength = 32;

    /// <summary>Largest accepted id length; longer input is rejected before it reaches the database.</summary>
    public const int MaxIdLength = 64;

    /// <summary>A fresh character id.</summary>
    public static string NewId() => Guid.NewGuid().ToString("N");

    /// <summary>
    /// True when <paramref name="candidate"/> is shaped like a character id: 1–<see cref="MaxIdLength"/> characters, hex
    /// digits or dashes only.
    /// </summary>
    /// <remarks>
    /// The check keeps a malformed value (an empty string, a path separator, a control character, a kilobyte of junk) out
    /// of a query it could never match. It is not a security boundary — the SQL is parameterized and the account filter
    /// does the real work.
    /// </remarks>
    public static bool IsValidId(string? candidate) {
        if (string.IsNullOrEmpty(candidate) || candidate.Length > MaxIdLength) {
            return false;
        }

        foreach (var c in candidate) {
            if (!char.IsAsciiHexDigit(c) && c != '-') {
                return false;
            }
        }

        return true;
    }
}

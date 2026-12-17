using Server.Persistence;

namespace Server.Characters;

/// <summary>Why a character could not be created.</summary>
public enum CharacterCreateError {
    /// <summary>No error; the character was created.</summary>
    None = 0,

    /// <summary>The account id is not a stored account.</summary>
    InvalidAccount = 1,

    /// <summary>The name is empty, too long, or contains characters a character name may not contain.</summary>
    InvalidName = 2,

    /// <summary>The account already owns a character with that name.</summary>
    DuplicateName = 3,
}

/// <summary>Outcome of <see cref="CharacterService.CreateAsync"/>.</summary>
/// <param name="Succeeded">True when <paramref name="Character"/> holds the new character.</param>
/// <param name="Character">The created character; null on failure.</param>
/// <param name="Error">Reason for a failure; <see cref="CharacterCreateError.None"/> on success.</param>
/// <param name="Message">Text safe to show a player; null on success.</param>
public sealed record CharacterCreateResult(bool Succeeded, Character? Character, CharacterCreateError Error, string? Message) {
    /// <summary>Successful creation.</summary>
    public static CharacterCreateResult Success(Character character) => new(true, character, CharacterCreateError.None, null);

    /// <summary>Refused creation with the reason and a player-facing message.</summary>
    public static CharacterCreateResult Failure(CharacterCreateError error, string message) => new(false, null, error, message);
}

/// <summary>Why a character save was refused.</summary>
public enum CharacterSaveError {
    /// <summary>No error; the state was written.</summary>
    None = 0,

    /// <summary>The account id is not usable (zero or negative).</summary>
    InvalidAccount = 1,

    /// <summary>The character id is not shaped like an id this store issues.</summary>
    InvalidCharacterId = 2,

    /// <summary>No such character, or it belongs to another account, or nobody owns it.</summary>
    NotOwned = 3,

    /// <summary>The state is not a character state that may be stored (missing world, impossible coordinates).</summary>
    InvalidState = 4,

    /// <summary>The row is no longer at the expected save version (an older snapshot cannot overwrite a newer one).</summary>
    StaleVersion = 5,
}

/// <summary>Outcome of <see cref="CharacterService.SaveAsync"/>.</summary>
/// <param name="Succeeded">True when the state was written.</param>
/// <param name="Character">The stored row after the write; null on failure.</param>
/// <param name="Error">Reason for a failure; <see cref="CharacterSaveError.None"/> on success.</param>
/// <param name="Message">Text safe to show a player; null on success.</param>
public sealed record CharacterSaveResult(bool Succeeded, Character? Character, CharacterSaveError Error, string? Message) {
    /// <summary>Successful save.</summary>
    public static CharacterSaveResult Success(Character character) => new(true, character, CharacterSaveError.None, null);

    /// <summary>Refused save; the stored row is unchanged.</summary>
    public static CharacterSaveResult Failure(CharacterSaveError error, string message) => new(false, null, error, message);
}

/// <summary>A character along with its parsed state, as loaded for play.</summary>
/// <param name="Character">Stored row.</param>
/// <param name="State">Parsed <c>PlayerPersistenceState</c>.</param>
public sealed record LoadedCharacter(Character Character, Server.World.Game.PlayerPersistenceState State);

/// <summary>Player-facing character messages, kept in one place so Phase 1-3 sends the same wording.</summary>
public static class CharacterMessages {
    /// <summary>Reply when a save or lookup names a character the account does not own.</summary>
    public const string NotOwned = "No such character for this account.";

    /// <summary>Reply when a character name is already taken by an existing character.</summary>
    public const string NameTaken = "That character name is already taken.";

    /// <summary>Reply when an account id cannot own characters.</summary>
    public const string InvalidAccount = "That account cannot own characters.";

    /// <summary>Reply when a character id is malformed.</summary>
    public const string InvalidCharacterId = "That character id is not valid.";

    /// <summary>Reply when a state cannot be stored.</summary>
    public const string InvalidState = "That character state cannot be saved.";

    /// <summary>Reply when a save carried an outdated version (the client should refresh and retry).</summary>
    public const string StaleVersion = "The character was saved more recently elsewhere. Refresh the version and retry.";
}

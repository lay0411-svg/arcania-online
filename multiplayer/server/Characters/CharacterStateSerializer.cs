using System.Text.Json;
using Server.World.Game;

namespace Server.Characters;

/// <summary>
/// Reads and writes the character state exactly the way the JSON save files have always been written, so a character
/// moved into the store and a character still living in <c>Chars/{networkId}.json</c> mean the same thing.
/// </summary>
/// <remarks>
/// <para>
/// The settings deliberately match <c>Server.cs</c>'s save path: indented output for character files a person can read,
/// and default (PascalCase, case-sensitive) deserialization — the property names that are already on disk. A migration
/// takes the file text verbatim, so unknown or future fields survive; anything this build knows about is parsed by the
/// same <see cref="PlayerPersistenceState"/> the game loads.
/// </para>
/// <para>
/// Deserialization of an older file relies on the record's optional parameters, which is why a save written before
/// appearance, facing, or inventory existed still loads: the missing values come back as their defaults.
/// </para>
/// </remarks>
public static class CharacterStateSerializer {
    /// <summary>Options used when writing a character state (same shape as the existing save files).</summary>
    public static JsonSerializerOptions SerializeOptions { get; } = new() { WriteIndented = true };

    /// <summary>Options used when reading a character state (the disk loader's defaults).</summary>
    public static JsonSerializerOptions DeserializeOptions { get; } = new();

    /// <summary>Serializes <paramref name="state"/> to the on-disk JSON shape.</summary>
    public static string Serialize(PlayerPersistenceState state) {
        ArgumentNullException.ThrowIfNull(state);
        return JsonSerializer.Serialize(state, SerializeOptions);
    }

    /// <summary>
    /// Parses a stored character state.
    /// </summary>
    /// <param name="json">State JSON, from the store or from a save file.</param>
    /// <param name="state">Parsed state, or <see langword="null"/> when the text is not a character state.</param>
    /// <param name="error">Why parsing failed; <see langword="null"/> on success.</param>
    public static bool TryDeserialize(string? json, out PlayerPersistenceState? state, out string? error) {
        state = null;
        error = null;
        if (string.IsNullOrWhiteSpace(json)) {
            error = "Character state is empty.";
            return false;
        }

        try {
            state = JsonSerializer.Deserialize<PlayerPersistenceState>(json, DeserializeOptions);
        } catch (JsonException ex) {
            error = $"Character state is not valid player JSON: {ex.Message}";
            return false;
        }

        if (state is null) {
            error = "Character state is empty.";
            return false;
        }

        return true;
    }
}

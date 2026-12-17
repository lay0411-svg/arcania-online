using Server.Persistence;
using Server.Security;
using Server.World.Game;

namespace Server.Characters;

/// <summary>
/// The character use cases the server needs: create a character for an account, list what an account owns, load one, and
/// save one — with ownership checked twice, once here and once in the query.
/// </summary>
/// <remarks>
/// <para>
/// Kept free of WebSocket, HTTP, and SQLite types so it can be driven directly from tests and reused by the login/ticket
/// path Phase 1-3 adds. It never trusts a name, an id, or a state a caller hands it without checking: names go through
/// <see cref="PlayerIdentity.TryNormalizeCharacterName"/>, ids through <see cref="CharacterIds.IsValidId"/>, and a save
/// only touches a row <see cref="ICharacterRepository.FindOwnedAsync"/> returned for this account.
/// </para>
/// <para>
/// <b>A save cannot rename a character.</b> Whatever <see cref="PlayerPersistenceState.CharacterName"/> the caller wrote
/// is replaced with the name already stored, which is the same rule the server applies on login: knowing a
/// character is not a licence to change who it is.
/// </para>
/// </remarks>
public sealed class CharacterService {
    /// <summary>Largest absolute coordinate a state may carry; map sizes are in the hundreds, so anything larger is a bug.</summary>
    private const int MaxCoordinate = 65_535;

    private readonly ICharacterRepository characters;
    private readonly TimeProvider clock;

    /// <summary>Creates the service over <paramref name="characters"/>.</summary>
    /// <param name="characters">Character store (SQLite today).</param>
    /// <param name="clock">Clock for creation and save instants; defaults to <see cref="TimeProvider.System"/>.</param>
    public CharacterService(ICharacterRepository characters, TimeProvider? clock = null) {
        this.characters = characters ?? throw new ArgumentNullException(nameof(characters));
        this.clock = clock ?? TimeProvider.System;
    }

    /// <summary>Creates a character owned by <paramref name="accountId"/>.</summary>
    /// <param name="accountId">Account that will own it; must exist in the account store.</param>
    /// <param name="characterName">Name as submitted; validated and canonicalized here.</param>
    /// <param name="initialGameWorldId">World the character starts in; the stock initial map when omitted.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    public async Task<CharacterCreateResult> CreateAsync(
        long accountId,
        string? characterName,
        string? initialGameWorldId = null,
        CancellationToken cancellationToken = default) {
        if (accountId <= 0) {
            return CharacterCreateResult.Failure(CharacterCreateError.InvalidAccount, CharacterMessages.InvalidAccount);
        }

        if (!PlayerIdentity.TryNormalizeCharacterName(characterName, out var name, out var nameError)) {
            return CharacterCreateResult.Failure(CharacterCreateError.InvalidName, nameError ?? CharacterMessages.InvalidState);
        }

        var worldId = string.IsNullOrWhiteSpace(initialGameWorldId) ? CharacterDefaults.InitialWorldId : initialGameWorldId.Trim();
        var state = CharacterDefaults.CreateInitialState(name, worldId);
        var now = clock.GetUtcNow();

        try {
            var created = await characters.CreateAsync(
                new NewCharacter(
                    accountId,
                    name,
                    PlayerIdentity.NormalizeCharacterNameKey(name),
                    CharacterStateSerializer.Serialize(state),
                    now),
                cancellationToken);
            return CharacterCreateResult.Success(created);
        } catch (DuplicateCharacterNameException) {
            return CharacterCreateResult.Failure(CharacterCreateError.DuplicateName, CharacterMessages.NameTaken);
        }
    }

    /// <summary>Finds a character this account owns, or <see langword="null"/> when it does not own it.</summary>
    public async Task<Character?> FindAsync(long accountId, string? characterId, CancellationToken cancellationToken = default) {
        if (accountId <= 0 || !CharacterIds.IsValidId(characterId)) {
            return null;
        }

        return await characters.FindOwnedAsync(accountId, characterId!, cancellationToken);
    }

    /// <summary>Every character this account owns.</summary>
    public async Task<IReadOnlyList<Character>> ListAsync(long accountId, CancellationToken cancellationToken = default) {
        if (accountId <= 0) {
            return Array.Empty<Character>();
        }

        return await characters.ListByAccountAsync(accountId, cancellationToken);
    }

    /// <summary>
    /// Loads a character this account owns together with its parsed state.
    /// </summary>
    /// <remarks>
    /// A stored row whose state cannot be parsed is reported as <see langword="null"/> rather than thrown: the caller
    /// (login, later) must refuse the login, and the row itself is left untouched for an operator to inspect.
    /// </remarks>
    public async Task<LoadedCharacter?> LoadAsync(long accountId, string? characterId, CancellationToken cancellationToken = default) {
        var character = await FindAsync(accountId, characterId, cancellationToken);
        if (character is null) {
            return null;
        }

        if (!CharacterStateSerializer.TryDeserialize(character.StateJson, out var state, out var error) || state is null) {
            Console.Error.WriteLine(
                $"[Characters] Stored character '{character.CharacterId}' has an unreadable state: {error}");
            return null;
        }

        return new LoadedCharacter(character, state);
    }

    /// <summary>
    /// Saves a character's state, but only for the account that owns it.
    /// </summary>
    /// <param name="accountId">Account the caller has proven it is.</param>
    /// <param name="characterId">Character id from the request.</param>
    /// <param name="state">State to store; its <c>CharacterName</c> is replaced with the stored name.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>Success with the stored row, or the reason nothing was written. Refusals never modify the row.</returns>
    public Task<CharacterSaveResult> SaveAsync(
        long accountId,
        string? characterId,
        PlayerPersistenceState state,
        CancellationToken cancellationToken = default) =>
        SaveWithVersionAsync(accountId, characterId, state, expectedSaveVersion: null, cancellationToken);

    /// <summary>
    /// Saves a character's state with an optional optimistic-concurrency check: when <paramref name="expectedSaveVersion"/>
    /// is given, the write only lands if the row is still at that version, so a stale snapshot cannot overwrite a newer
    /// save. Every successful write increments the stored <c>save_version</c>.
    /// </summary>
    public async Task<CharacterSaveResult> SaveWithVersionAsync(
        long accountId,
        string? characterId,
        PlayerPersistenceState state,
        long? expectedSaveVersion,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(state);

        if (accountId <= 0) {
            return CharacterSaveResult.Failure(CharacterSaveError.InvalidAccount, CharacterMessages.InvalidAccount);
        }

        if (!CharacterIds.IsValidId(characterId)) {
            return CharacterSaveResult.Failure(CharacterSaveError.InvalidCharacterId, CharacterMessages.InvalidCharacterId);
        }

        if (!IsStorable(state)) {
            return CharacterSaveResult.Failure(CharacterSaveError.InvalidState, CharacterMessages.InvalidState);
        }

        // First ownership check: the service only proceeds when this account is the owner.
        var owned = await characters.FindOwnedAsync(accountId, characterId!, cancellationToken);
        if (owned is null) {
            return CharacterSaveResult.Failure(CharacterSaveError.NotOwned, CharacterMessages.NotOwned);
        }

        if (expectedSaveVersion.HasValue && owned.SaveVersion != expectedSaveVersion.Value) {
            return CharacterSaveResult.Failure(CharacterSaveError.StaleVersion, CharacterMessages.StaleVersion);
        }

        var pinned = state with { CharacterName = owned.Name };
        var write = await characters.SaveOwnedWithVersionAsync(
            accountId,
            characterId!,
            new SavedCharacterState(
                CharacterStateSerializer.Serialize(pinned),
                owned.Name,
                owned.NameKey,
                clock.GetUtcNow(),
                expectedSaveVersion),
            expectedSaveVersion,
            cancellationToken);

        // Second ownership check: the UPDATE itself carried account_id, so a row that changed hands in between writes
        // nothing and answers null here.
        return write.Status switch {
            Persistence.CharacterSaveWriteStatus.Saved when write.Character is not null =>
                CharacterSaveResult.Success(write.Character),
            Persistence.CharacterSaveWriteStatus.StaleVersion =>
                CharacterSaveResult.Failure(CharacterSaveError.StaleVersion, CharacterMessages.StaleVersion),
            Persistence.CharacterSaveWriteStatus.NameConflict =>
                CharacterSaveResult.Failure(CharacterSaveError.NotOwned, CharacterMessages.NotOwned),
            _ => CharacterSaveResult.Failure(CharacterSaveError.NotOwned, CharacterMessages.NotOwned),
        };
    }

    /// <summary>True when <paramref name="state"/> carries a world and plausible coordinates.</summary>
    private static bool IsStorable(PlayerPersistenceState state) {
        if (string.IsNullOrWhiteSpace(state.GameWorldId)) {
            return false;
        }

        return Math.Abs(state.X) <= MaxCoordinate && Math.Abs(state.Y) <= MaxCoordinate;
    }
}

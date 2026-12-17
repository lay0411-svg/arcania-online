using Server.World.Game;

namespace Server.Characters;

/// <summary>
/// One stored character as the rest of the server sees it: who owns it, what it is called, and its saved state.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="AccountId"/> is <see langword="null"/> only for a character that came from a pre-account JSON save and has
/// not been claimed by anyone. Nothing in Phases 1-2 or 1-3 claims one: guessing an owner for an old file is exactly the kind of
/// decision that must be made by a person, not by a startup routine.
/// </para>
/// <para>
/// <see cref="StateJson"/> is the same JSON <c>Chars/{networkId}.json</c> has always held, so a migrated character keeps
/// every field it had — including ones this build does not know about yet.
/// </para>
/// </remarks>
/// <param name="CharacterId">Opaque server-generated id (32 hex characters); the only thing a request may name.</param>
/// <param name="AccountId">Owning account, or <see langword="null"/> for an unclaimed legacy character.</param>
/// <param name="Name">Display name, canonicalized by <see cref="Server.Security.PlayerIdentity.TryNormalizeCharacterName"/>.</param>
/// <param name="NameKey">Lookup key for the name (see <see cref="Server.Security.PlayerIdentity.NormalizeCharacterNameKey"/>).</param>
/// <param name="LegacyNetworkId">File name the character was migrated from, or <see langword="null"/>.</param>
/// <param name="IsLegacyUnclaimed">True while the character still belongs to nobody.</param>
/// <param name="StateJson">Persisted <see cref="PlayerPersistenceState"/> JSON.</param>
/// <param name="CreatedAtUtc">Row creation instant (UTC).</param>
/// <param name="UpdatedAtUtc">Last write instant (UTC).</param>
/// <param name="LastPlayedAtUtc">Last save from gameplay (UTC), or <see langword="null"/> if it was never played.</param>
/// <param name="SaveVersion">Monotonically increasing save version (schema v3); every write increments it.</param>
public sealed record Character(
    string CharacterId,
    long? AccountId,
    string Name,
    string NameKey,
    string? LegacyNetworkId,
    bool IsLegacyUnclaimed,
    string StateJson,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    DateTimeOffset? LastPlayedAtUtc,
    long SaveVersion = 0) {
    /// <summary>True when <paramref name="accountId"/> owns this character; the one ownership test callers should use.</summary>
    /// <remarks>
    /// A character that belongs to nobody (<see cref="AccountId"/> NULL) answers false for every account, so an unclaimed
    /// legacy row can never be read or overwritten through an account-scoped call by merely knowing its
    /// <see cref="CharacterId"/>.
    /// </remarks>
    public bool IsOwnedBy(long accountId) => AccountId.HasValue && AccountId.Value == accountId;
}

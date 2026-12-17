using Server.World.Game;

namespace Server.Characters;

/// <summary>
/// The state a character starts with when an account creates one.
/// </summary>
/// <remarks>
/// <para>
/// The numbers mirror the field initializers of <c>Server.World.Game.GameWorldPlayer</c> — the same values a client that
/// has never saved before receives — because Phase 1-3 will start sending a freshly created character straight into a
/// world. If those defaults change, this is the second place to change; the character service tests pin the values so the
/// drift is visible.
/// </para>
/// <para>
/// The position is deliberately outside any map (<c>-1, -1</c>): a new character has not stood anywhere yet. When it
/// enters a world, <c>Spawn.GetSpawnLocation</c> snaps an unusable coordinate to the nearest free cell, so this reads as
/// "spawn normally" rather than "start in the top-left corner".
/// </para>
/// </remarks>
public static class CharacterDefaults {
    /// <summary>World a new character starts in when the caller does not name one (the stock <c>initialMap</c>).</summary>
    public const string InitialWorldId = "aresden";

    /// <summary>Sentinel coordinate meaning "no position saved yet".</summary>
    public const int NoPosition = -1;

    /// <summary>Initial state for a character named <paramref name="characterName"/>.</summary>
    public static PlayerPersistenceState CreateInitialState(string characterName, string gameWorldId = InitialWorldId) {
        ArgumentException.ThrowIfNullOrWhiteSpace(characterName);
        ArgumentException.ThrowIfNullOrWhiteSpace(gameWorldId);

        return new PlayerPersistenceState(
            gameWorldId,
            X: NoPosition,
            Y: NoPosition,
            MovementSpeedMs: 220,
            CastSpeedMs: 1200,
            AttackSpeedMs: 600,
            AttackRange: 3,
            Damage: 100,
            StunDuration: 500,
            AttackType: (int)Server.AttackType.Stun,
            AttackMode: true,
            RunMode: true,
            AllowDashAttack: true,
            CharacterName: characterName,
            // Phase 2-1 growth: a new character is level 1 with no experience, and its attack comes from the level
            // (DamageOverride 0 = derive from level). Damage keeps the historical 100 so an older reader sees the same
            // value, but the server ignores it while the override is 0.
            Level: 1,
            Exp: 0,
            DamageOverride: 0);
    }
}

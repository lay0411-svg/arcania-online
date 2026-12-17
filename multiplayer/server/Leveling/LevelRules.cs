namespace Server.Leveling;

/// <summary>
/// The character growth curve of Phase 2-1: every derived stat is a pure function of level, and the experience table is
/// the only data that can change without a code change.
/// </summary>
/// <remarks>
/// <para>
/// Level 1 is deliberately the character the server already had before Phase 2-1 (HP 1000, MP 100, attack 100, defense 0),
/// so an existing character becomes a level 1 character instead of getting weaker, and the 392 pre-existing tests keep
/// their numbers.
/// </para>
/// <para>
/// <c>Table</c> is process-wide because combat, persistence and the world all ask the same question. <c>Server.cs</c>
/// installs the table from <c>Config/Levels.json</c> at startup; the default is the same curve computed from the design
/// formula so tests and tools see the production numbers without loading a file.
/// </para>
/// </remarks>
public static class LevelRules {
    /// <summary>Maximum level the curve is designed for.</summary>
    public const int DefaultMaxLevel = 50;

    /// <summary>Level 1 authoritative max HP.</summary>
    public const int BaseHp = 1_000;

    /// <summary>Level 1 authoritative max MP.</summary>
    public const int BaseMp = 100;

    /// <summary>Level 1 authoritative attack (matches the pre-Phase 2-1 fixed damage of 100).</summary>
    public const int BaseAttack = 100;

    /// <summary>Max HP gained per level.</summary>
    public const int HpPerLevel = 20;

    /// <summary>Max MP gained per level.</summary>
    public const int MpPerLevel = 10;

    /// <summary>Attack gained per level.</summary>
    public const int AttackPerLevel = 3;

    /// <summary>Levels per defense point: one point every five levels.</summary>
    public const int DefenseLevelStep = 5;

    /// <summary>Incoming damage reduction per defense point, in percent.</summary>
    public const int DamageReductionPercentPerDefensePoint = 2;

    /// <summary>Hard ceiling on the damage reduction percentage, whatever later systems add.</summary>
    public const int MaxDamageReductionPercent = 60;

    /// <summary>Share of max HP/MP additionally restored on level-up, in percent.</summary>
    public const int LevelUpBonusHealPercent = 10;

    private static LevelTable table = LevelTable.FromFormula(DefaultMaxLevel);

    /// <summary>The active experience table; replaced only by <see cref="Configure"/> during startup.</summary>
    public static LevelTable Table => table;

    /// <summary>Installs the table loaded from <c>Config/Levels.json</c>. Called once during server startup.</summary>
    public static void Configure(LevelTable levelTable) {
        ArgumentNullException.ThrowIfNull(levelTable);
        table = levelTable;
    }

    /// <summary>Highest reachable level in the active table.</summary>
    public static int MaxLevel => table.MaxLevel;

    /// <summary>Experience needed to advance from <paramref name="level"/>; 0 at max level.</summary>
    public static int ExpToNext(int level) => table.ExpToNext(level);

    /// <summary>Highest experience a character at <paramref name="level"/> can hold without having levelled up.</summary>
    /// <remarks>At max level the bar stops at the last requirement instead of running past it.</remarks>
    public static int MaxExperienceAt(int level) {
        var clamped = ClampLevel(level);
        return clamped >= MaxLevel ? ExpToNext(MaxLevel - 1) : Math.Max(0, ExpToNext(clamped) - 1);
    }

    /// <summary>Clamps a stored or client-derived level into 1..<see cref="MaxLevel"/>.</summary>
    public static int ClampLevel(int level) => Math.Clamp(level, 1, Math.Max(1, MaxLevel));

    /// <summary>Authoritative max HP for <paramref name="level"/>.</summary>
    public static int MaxHp(int level) => BaseHp + HpPerLevel * (ClampLevel(level) - 1);

    /// <summary>Authoritative max MP for <paramref name="level"/>.</summary>
    public static int MaxMp(int level) => BaseMp + MpPerLevel * (ClampLevel(level) - 1);

    /// <summary>Authoritative attack for <paramref name="level"/>.</summary>
    public static int Attack(int level) => BaseAttack + AttackPerLevel * (ClampLevel(level) - 1);

    /// <summary>Defense points for <paramref name="level"/> (one per five levels, 0 at level 1).</summary>
    public static int DefensePoints(int level) => ClampLevel(level) / DefenseLevelStep;

    /// <summary>Incoming damage reduction percentage for <paramref name="level"/>, capped at <see cref="MaxDamageReductionPercent"/>.</summary>
    public static int DamageReductionPercent(int level) =>
        Math.Min(MaxDamageReductionPercent, DamageReductionPercentPerDefensePoint * DefensePoints(level));

    /// <summary>
    /// Applies the level's damage reduction to an incoming hit: <c>max(1, floor(raw * (100 - percent) / 100))</c>.
    /// Returns 0 for a non-positive hit so callers keep "no damage" and "reduced to nothing" distinct.
    /// </summary>
    public static int ApplyIncomingDamageReduction(int rawDamage, int level) {
        if (rawDamage <= 0) {
            return 0;
        }

        var percent = DamageReductionPercent(level);
        if (percent <= 0) {
            return rawDamage;
        }

        var reduced = (int)((long)rawDamage * (100 - percent) / 100);
        return Math.Max(1, reduced);
    }

    /// <summary>Experience granted for a kill after the server's <c>leveling.expRate</c> multiplier.</summary>
    public static int KillExperience(int monsterExperience, double expRate) {
        if (monsterExperience <= 0) {
            return 0;
        }

        var rate = double.IsFinite(expRate) && expRate > 0 ? Math.Min(expRate, 1000) : 1.0;
        return (int)Math.Min(int.MaxValue, Math.Floor(monsterExperience * rate));
    }
}

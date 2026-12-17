namespace Server.Leveling;

/// <summary>
/// The fixed experience table a character levels through: <c>expToNext[level]</c> is the experience needed to go from
/// <c>level</c> to <c>level + 1</c>, and the last level requires none. Loaded from <c>Config/Levels.json</c> so a balance
/// change is a data edit, and computed from the same formula as a fallback for hosts (and tests) that never load the file.
/// </summary>
/// <remarks>
/// The table is immutable once built. <see cref="Server.Leveling.LevelRules.Table"/> holds the process-wide instance that
/// gameplay reads, which is why nothing may mutate a table after it has been handed out.
/// </remarks>
public sealed class LevelTable {
    private readonly int[] expToNext;

    private LevelTable(int[] expToNext) {
        this.expToNext = expToNext;
        MaxLevel = expToNext.Length - 1;
    }

    /// <summary>Highest level a character can reach; the table has one row per level from 1 to this value.</summary>
    public int MaxLevel { get; }

    /// <summary>Experience needed to advance from <paramref name="level"/>; 0 at or above <see cref="MaxLevel"/>.</summary>
    public int ExpToNext(int level) {
        if (level < 1 || level >= MaxLevel) {
            return 0;
        }

        return expToNext[level];
    }

    /// <summary>Total experience needed to reach <paramref name="level"/> from level 1 (0 for level 1).</summary>
    public int CumulativeTo(int level) {
        var target = Math.Min(level, MaxLevel);
        var total = 0L;
        for (var l = 1; l < target; l++) {
            total += expToNext[l];
        }

        return (int)Math.Min(int.MaxValue, total);
    }

    /// <summary>Row-by-row copy of the table for diagnostics and config tests (index 0 unused).</summary>
    public int[] ToArray() => (int[])expToNext.Clone();

    /// <summary>Builds a table from <c>Config/Levels.json</c>, rejecting a table gameplay could not use.</summary>
    public static LevelTable FromConfig(LevelTableConfig config) {
        ArgumentNullException.ThrowIfNull(config);
        if (config.MaxLevel < 1) {
            throw new InvalidOperationException($"Levels.json maxLevel must be at least 1 (was {config.MaxLevel}).");
        }

        if (config.ExpToNext is null || config.ExpToNext.Length != config.MaxLevel) {
            throw new InvalidOperationException(
                $"Levels.json expToNext must hold exactly maxLevel ({config.MaxLevel}) rows; it holds {config.ExpToNext?.Length ?? 0}.");
        }

        var rows = new int[config.MaxLevel + 1];
        var previous = 0;
        for (var level = 1; level <= config.MaxLevel; level++) {
            var need = config.ExpToNext[level - 1];
            if (level == config.MaxLevel) {
                if (need != 0) {
                    throw new InvalidOperationException(
                        $"Levels.json expToNext for the last level ({level}) must be 0; it is {need}.");
                }

                rows[level] = 0;
                continue;
            }

            if (need <= 0) {
                throw new InvalidOperationException($"Levels.json expToNext for level {level} must be greater than zero; it is {need}.");
            }

            if (need < previous) {
                throw new InvalidOperationException(
                    $"Levels.json expToNext must not decrease (level {level} needs {need}, level {level - 1} needs {previous}).");
            }

            previous = need;
            rows[level] = need;
        }

        return new LevelTable(rows);
    }

    /// <summary>
    /// The design formula <c>need(L) = floor(100 * L^1.6)</c> (last level 0). Kept in code so a server without
    /// <c>Levels.json</c> still runs the designed curve, and so the packaged table can be verified against it.
    /// </summary>
    public static LevelTable FromFormula(int maxLevel) {
        if (maxLevel < 1) {
            throw new ArgumentOutOfRangeException(nameof(maxLevel), "Max level must be at least 1.");
        }

        var rows = new int[maxLevel + 1];
        for (var level = 1; level < maxLevel; level++) {
            rows[level] = (int)Math.Floor(100 * Math.Pow(level, 1.6));
        }

        rows[maxLevel] = 0;
        return new LevelTable(rows);
    }
}

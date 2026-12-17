using Server.Utils;
using Server.World;
using Server.World.Game;

namespace Server.Helpers;

/// <summary>
/// Chance and quantity source for monster drops (Phase 2-3). The world owns one implementation and every drop roll goes
/// through it, so a test can pin the roll instead of hoping for a lucky seed.
/// </summary>
public interface IDropRandom {
    /// <summary>Uniform value in [0, 1); a row drops when this is below its (multiplied) chance.</summary>
    double NextChance();

    /// <summary>Uniform integer in <paramref name="minInclusive"/>..<paramref name="maxInclusive"/> (inclusive).</summary>
    int NextQuantity(int minInclusive, int maxInclusive);
}

/// <summary>Production <see cref="IDropRandom"/> backed by <see cref="Random.Shared"/>.</summary>
public sealed class SystemDropRandom : IDropRandom {
    /// <summary>Process-wide instance; the server registers it on every world.</summary>
    public static SystemDropRandom Shared { get; } = new();

    public double NextChance() => Random.Shared.NextDouble();

    public int NextQuantity(int minInclusive, int maxInclusive) {
        if (maxInclusive <= minInclusive) {
            return minInclusive;
        }

        return Random.Shared.Next(minInclusive, maxInclusive + 1);
    }
}

/// <summary>One resolved drop: the catalog item id and how many units land on the ground.</summary>
public readonly record struct MonsterDropRoll(int ItemId, int Quantity);

/// <summary>
/// Server-authoritative monster drops: rolls a dead monster's table and places the winning items on the ground.
/// </summary>
/// <remarks>
/// <para>
/// <b>One death, one roll.</b> This runs from <see cref="MonsterVisibility.BroadcastMonsterDied"/>, the single death
/// fan-out, exactly like <see cref="Progression.AwardKillExperience"/>; a monster that is already dead cannot report the
/// transition again, so a corpse can neither drop twice nor be farmed after death.
/// </para>
/// <para>
/// <b>No abnormal rewards.</b> A drop needs a player killing blow (<see cref="GameWorldMonster.KillingBlowPlayerId"/>).
/// A GM kill-all clears that credit first, and GM-summoned monsters carry <see cref="GameWorldMonster.AllowsDrops"/> =
/// <see langword="false"/>, so neither an admin wipe nor a summoned training dummy feeds loot into the world. Monsters
/// killed by other monsters have no credit either and drop nothing.
/// </para>
/// <para>
/// <b>Server-side only.</b> Neither the item, its quantity nor the roll ever comes from a client packet; the client can
/// only ask to pick up an instance the server already placed.
/// </para>
/// </remarks>
public static class MonsterDrops {
    /// <summary>
    /// Rolls every row of <paramref name="entries"/> independently. The effective chance is the row's <c>chance</c>
    /// multiplied by <paramref name="chanceMultiplier"/> and clamped to 0..1, so a settings-level rate can tune the whole
    /// table without editing each row. Quantities are clamped to 1..<paramref name="maxStackQuantity"/>.
    /// </summary>
    public static List<MonsterDropRoll> Roll(
        IReadOnlyList<MonsterDropEntryConfig>? entries,
        IDropRandom random,
        double chanceMultiplier,
        int maxStackQuantity) {
        ArgumentNullException.ThrowIfNull(random);
        var rolls = new List<MonsterDropRoll>();
        if (entries is null || entries.Count == 0) {
            return rolls;
        }

        var effectiveMaxStack = Math.Max(1, maxStackQuantity);
        foreach (var entry in entries) {
            var effectiveChance = entry.Chance * chanceMultiplier;
            if (double.IsNaN(effectiveChance) || effectiveChance <= 0) {
                continue;
            }
            if (effectiveChance > 1) {
                effectiveChance = 1;
            }

            if (random.NextChance() >= effectiveChance) {
                continue;
            }

            var min = Math.Clamp(entry.MinQuantity ?? 1, 1, effectiveMaxStack);
            var max = Math.Clamp(entry.MaxQuantity ?? min, min, effectiveMaxStack);
            var quantity = random.NextQuantity(min, max);
            quantity = Math.Clamp(quantity, 1, effectiveMaxStack);
            rolls.Add(new MonsterDropRoll(entry.ItemId, quantity));
        }

        return rolls;
    }

    /// <summary>
    /// Places <paramref name="monster"/>'s drop rows on its death cell and tells nearby viewers what changed.
    /// </summary>
    public static void AwardKillDrops(GameWorldRef wr, GameWorldMonster monster) {
        ArgumentNullException.ThrowIfNull(monster);
        if (monster.DropEntries.Count == 0 || !monster.AllowsDrops) {
            return;
        }

        // Same credit rule as experience: a kill that no player landed (GM wipe, monster-on-monster) pays no loot.
        if (monster.KillingBlowPlayerId is not long killerPlayerId || killerPlayerId == 0) {
            return;
        }

        var capacity = wr.Inventory;
        var rolls = Roll(monster.DropEntries, wr.DropRandom, wr.Settings.ResolveMonsterDropRate(), capacity.MaxStackQuantity);
        if (rolls.Count == 0) {
            return;
        }

        foreach (var roll in rolls) {
            var groundItem = new GroundItemState(
                roll.ItemId,
                CreateGroundItemUid(),
                roll.Quantity,
                effectOverrides: null,
                monster.PosX,
                monster.PosY);
            if (!wr.GroundStateTracker.TryAddDroppedItem(
                    groundItem,
                    monster.PosX,
                    monster.PosY,
                    out var previousTopItem,
                    out var addedItem,
                    out var evictedItem) ||
                addedItem is null) {
                Console.WriteLine(
                    $"[MonsterDrops] Could not place item {roll.ItemId} on ({monster.PosX},{monster.PosY}) for monster {monster.MonsterId}.");
                continue;
            }

            // A full stack evicts its oldest entry; that instance is no longer trackable, so viewers must lose it too.
            if (evictedItem is not null && !ReferenceEquals(evictedItem, previousTopItem)) {
                GroundStateVisibility.BroadcastGroundItemTopStateChanged(wr, evictedItem, null);
            }

            GroundStateVisibility.BroadcastGroundItemTopStateChanged(wr, previousTopItem, addedItem);
        }
    }

    /// <summary>Same generation rule as <see cref="InventoryManager"/> item instances: a Guid folded into an int64.</summary>
    private static long CreateGroundItemUid() {
        return BitConverter.ToInt64(Guid.NewGuid().ToByteArray(), 0);
    }
}

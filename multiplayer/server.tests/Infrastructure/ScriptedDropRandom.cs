namespace Server.Tests.Infrastructure;

/// <summary>
/// Deterministic <see cref="Server.Helpers.IDropRandom"/> for drop tests: returns the queued chances and quantities in
/// order, then keeps returning the last queued value (or 1.0 / the minimum) so an unexpected extra roll is visible as a
/// failed assertion rather than as random flakiness.
/// </summary>
internal sealed class ScriptedDropRandom : Server.Helpers.IDropRandom {
    private readonly double[] chances;
    private readonly int[] quantities;
    private int chanceIndex;
    private int quantityIndex;

    /// <summary>Always returns <paramref name="chance"/> and quantity <paramref name="quantity"/>.</summary>
    public ScriptedDropRandom(double chance, int quantity = 1)
        : this(new[] { chance }, new[] { quantity }) { }

    /// <summary>Returns <paramref name="chances"/> and <paramref name="quantities"/> in queue order.</summary>
    public ScriptedDropRandom(double[] chances, int[]? quantities = null) {
        if (chances.Length == 0) {
            throw new ArgumentException("At least one chance is required.", nameof(chances));
        }

        this.chances = chances;
        this.quantities = quantities is { Length: > 0 } ? quantities : Array.Empty<int>();
    }

    /// <summary>Number of chance rolls served so far; one per drop row evaluated.</summary>
    public int ChanceRolls => chanceIndex;

    public double NextChance() {
        var value = chances[Math.Min(chanceIndex, chances.Length - 1)];
        chanceIndex++;
        return value;
    }

    public int NextQuantity(int minInclusive, int maxInclusive) {
        if (quantities.Length == 0) {
            return minInclusive;
        }

        var value = quantities[Math.Min(quantityIndex, quantities.Length - 1)];
        quantityIndex++;
        return Math.Clamp(value, minInclusive, maxInclusive);
    }
}

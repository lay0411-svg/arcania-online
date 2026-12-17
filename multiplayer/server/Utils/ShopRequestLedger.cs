namespace Server.Utils;

/// <summary>
/// The remembered answer of one shop transaction, keyed by the client's idempotency key (<c>request_id</c>).
/// </summary>
/// <param name="RequestId">Client-generated key that was answered.</param>
/// <param name="IsSale">True for a sale, false for a purchase.</param>
/// <param name="ItemId">Catalog id of the item involved.</param>
/// <param name="ItemUid">Bag instance id for a sale; 0 for a purchase.</param>
/// <param name="Quantity">Units the original request moved.</param>
/// <param name="UnitPrice">Price per unit the original request used.</param>
/// <param name="TotalPrice">Total the original request moved.</param>
/// <param name="AdenaAfter">Balance right after the original request was applied.</param>
public sealed record ShopLedgerEntry(
    string RequestId,
    bool IsSale,
    int ItemId,
    long ItemUid,
    int Quantity,
    long UnitPrice,
    long TotalPrice,
    long AdenaAfter);

/// <summary>
/// Small per-character memory of the shop answers it has already produced (Phase 3-1).
/// </summary>
/// <remarks>
/// A shop request carries a client-generated <c>request_id</c>. The first time the world sees a key it applies the trade
/// and records the answer here; any later packet carrying the same key is answered from this record instead of being
/// applied again, so a resend (a duplicated WebSocket frame, a client retry after a lost response, a double tap) can
/// never charge adena twice or hand out a second stack.
/// <para>
/// The ledger lives on the player entity and is only touched on the world's own thread, so it needs no locking. It is
/// deliberately small and bounded: <see cref="Capacity"/> answers is far more than a client can have in flight, and the
/// oldest answer is forgotten first.
/// </para>
/// </remarks>
public sealed class ShopRequestLedger {
    /// <summary>Number of answers remembered per character.</summary>
    public const int Capacity = 64;

    private readonly Dictionary<string, ShopLedgerEntry> entries = new(StringComparer.Ordinal);
    private readonly Queue<string> insertionOrder = new();

    /// <summary>Answers currently remembered.</summary>
    public int Count => entries.Count;

    /// <summary>Looks up a previous answer for <paramref name="requestId"/>.</summary>
    public bool TryGet(string requestId, out ShopLedgerEntry entry) {
        if (string.IsNullOrWhiteSpace(requestId)) {
            entry = null!;
            return false;
        }

        return entries.TryGetValue(requestId, out entry!);
    }

    /// <summary>Records an answer, forgetting the oldest one when the ledger is full.</summary>
    public void Remember(ShopLedgerEntry entry) {
        ArgumentNullException.ThrowIfNull(entry);
        if (string.IsNullOrWhiteSpace(entry.RequestId)) {
            return;
        }

        if (entries.ContainsKey(entry.RequestId)) {
            entries[entry.RequestId] = entry;
            return;
        }

        while (entries.Count >= Capacity && insertionOrder.Count > 0) {
            var oldest = insertionOrder.Dequeue();
            entries.Remove(oldest);
        }

        entries[entry.RequestId] = entry;
        insertionOrder.Enqueue(entry.RequestId);
    }

    /// <summary>Forgets every answer (used when the character leaves the world).</summary>
    public void Clear() {
        entries.Clear();
        insertionOrder.Clear();
    }
}

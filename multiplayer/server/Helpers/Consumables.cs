using Mmorpg.Network;
using Server.Utils;
using Server.World;
using Server.World.Game;

namespace Server.Helpers;

/// <summary>
/// Authoritative consumable use for one map (Phase 2-2): turns a bagged HP/MP potion into a clamped restore and spends
/// exactly one unit of it, or refuses the request and spends nothing.
/// </summary>
/// <remarks>
/// <para>
/// The restore amounts are data (<c>Config/Items.json</c> <c>restoreHp</c> / <c>restoreMp</c>), never taken from a packet:
/// the only thing a client chooses is <em>which</em> bag entry it uses.
/// </para>
/// <para>
/// The order below is what keeps an item from being spent for nothing. Every reason to refuse is checked before the
/// inventory is touched, and the unit is taken before the healing is applied, so a request either consumes one item and
/// heals for real, or leaves both the item and HP/MP exactly as they were.
/// </para>
/// </remarks>
public static class Consumables {
    private const string MiscItemType = "misc";

    /// <summary>Consumes one bagged potion, applies its clamped restore, and tells the client the new vitals.</summary>
    public static void HandleConsumeItemRequest(GameWorldRef wr, GameWorldPlayer player, ConsumeItemRequest request) {
        ArgumentNullException.ThrowIfNull(player);
        ArgumentNullException.ThrowIfNull(request);

        var bagItem = FindBagItem(player, request.ItemUid);
        if (bagItem is null) {
            // Unknown or already-consumed uid: nothing to spend, nothing to heal.
            return;
        }

        if (!wr.ItemsById.TryGetValue(bagItem.ItemId, out var itemDef)) {
            return;
        }
        if (!string.Equals(itemDef.ItemType, MiscItemType, StringComparison.Ordinal) || itemDef.Consumable != true) {
            Console.WriteLine(
                $"[GameWorld:{wr.WorldId}] Consume refused: item {bagItem.ItemId} ({itemDef.Name}) is not a consumable; player {player.PlayerId}.");
            return;
        }

        if (player.IsDead) {
            // A potion does not revive; resurrection is its own packet with its own policy.
            Console.WriteLine(
                $"[GameWorld:{wr.WorldId}] Consume refused: player {player.PlayerId} is dead; item {bagItem.ItemId} ({itemDef.Name}) kept.");
            return;
        }

        var restoreHp = Math.Max(0, itemDef.RestoreHp ?? 0);
        var restoreMp = Math.Max(0, itemDef.RestoreMp ?? 0);
        if (restoreHp == 0 && restoreMp == 0) {
            Console.WriteLine(
                $"[GameWorld:{wr.WorldId}] Consume refused: item {bagItem.ItemId} ({itemDef.Name}) has no restoreHp/restoreMp configured; player {player.PlayerId} keeps it.");
            return;
        }

        // A potion that can only top up a gauge that is already full would be spent for nothing, so it is not spent.
        var willRestoreHp = restoreHp > 0 && !player.IsAtFullHp;
        var willRestoreMp = restoreMp > 0 && !player.IsAtFullMp;
        if (!willRestoreHp && !willRestoreMp) {
            Console.WriteLine(
                $"[GameWorld:{wr.WorldId}] Consume refused: player {player.PlayerId} is already at maximum {(restoreHp > 0 ? "HP" : "MP")}; item {bagItem.ItemId} ({itemDef.Name}) kept.");
            return;
        }

        if (!player.InventoryManager.TryConsumeItem(request.ItemUid, out var result)) {
            return;
        }

        Inventory.ApplyInventoryMutation(wr, player, result);

        var hpRestored = willRestoreHp ? player.RestoreHp(restoreHp) : 0;
        var mpRestored = willRestoreMp ? player.RestoreMp(restoreMp) : 0;
        Console.WriteLine(
            $"[GameWorld:{wr.WorldId}] Item {bagItem.ItemId} ({itemDef.Name}) consumed by player {player.PlayerId}: hp +{hpRestored} -> {player.Hp}/{player.MaxHp}, mp +{mpRestored} -> {player.Mp}/{player.MaxMp}.");

        // HpUpdated is the message the HUD's two gauges follow; PlayerProgress is the full snapshot it also trusts.
        NetworkManager.SendToPlayer(player, NetworkManager.CreateHpUpdated(player.Hp, player.MaxHp, player.Mp, player.MaxMp));
        NetworkManager.SendToPlayer(player, NetworkManager.CreatePlayerProgress(player));
    }

    /// <summary>Finds one bag entry by its server-issued uid, or null when the player does not own it any more.</summary>
    private static InventoryItemState? FindBagItem(GameWorldPlayer player, long itemUid) {
        foreach (var bagItem in player.InventoryManager.BagItems) {
            if (bagItem.ItemUid == itemUid) {
                return bagItem;
            }
        }

        return null;
    }
}

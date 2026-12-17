using System.Collections.Generic;
using Mmorpg.Network;
using Server;
using Server.Utils;
using Server.World;
using Server.World.Game;

namespace Server.Helpers;

/// <summary>
/// Phase 3-1 NPC shop: opening a shop window and moving items for adena, with server-side prices, quantities and
/// idempotent request handling.
/// </summary>
/// <remarks>
/// <para>
/// The server owns every number that matters. The client sends the NPC instance it tapped, the item id (or the bag
/// instance id for a sale) and a quantity; it never sends a price, a total or a balance. Prices come from
/// <c>Config/Shops.json</c>, the balance from <see cref="GameWorldPlayer.Adena"/>, and the bag from
/// <see cref="InventoryManager"/>, which also proves the row and quantity exist before anything is removed.
/// </para>
/// <para>
/// Atomicity: each request is validated completely first (price, balance, free bag room, ownership, equipped state), then
/// applied. A purchase debits adena and adds the items in the same handler with no chance to fail in between; if the
/// item insert somehow refused after the debit, the debit is paid back before the request is answered. A sale removes the
/// items and credits adena in the same way, and the pre-checked balance cap is what makes the credit unable to fail.
/// </para>
/// <para>
/// Duplicates: <c>request_id</c> is the idempotency key. The first packet with a key applies the trade and is remembered
/// in the character's <see cref="ShopRequestLedger"/>; a resend of that key is answered with
/// <c>SHOP_TRANSACTION_OUTCOME_DUPLICATE_REPLAYED</c> and the original numbers, without touching adena or the bag again.
/// </para>
/// </remarks>
public static class Shop {
    /// <summary>
    /// Chebyshev cells within which a player may trade with a shop NPC. The NPC is placed next to the town spawn point,
    /// so a freshly arrived character is already in range.
    /// </summary>
    public const int InteractionRangeCells = 3;

    /// <summary>Handles <c>ShopOpenRequest</c>: answers with <c>ShopOpened</c> carrying every row and the balance.</summary>
    public static void HandleShopOpenRequest(GameWorldRef wr, GameWorldPlayer player, ShopOpenRequest request) {
        ArgumentNullException.ThrowIfNull(player);
        ArgumentNullException.ThrowIfNull(request);

        if (!TryResolveShop(wr, player, request.NpcId, out var npc, out var shop, out var failure, out _)) {
            NetworkManager.SendToPlayer(player, NetworkManager.CreateSendMessage(failure));
            return;
        }

        player.OpenShop(npc.NpcId);
        var entries = new List<ShopItemEntry>();
        foreach (var row in shop.Items) {
            if (!wr.ItemsById.TryGetValue(row.ItemId, out var itemDef)) {
                continue;
            }

            var owned = player.InventoryManager.GetOwnedQuantity(row.ItemId);
            entries.Add(new ShopItemEntry {
                ItemId = row.ItemId,
                Name = itemDef.Name,
                BuyPrice = row.BuyPrice,
                SellPrice = row.SellPrice,
                OwnedQuantity = owned > int.MaxValue ? int.MaxValue : (int)owned,
            });
        }

        entries.Sort((a, b) => a.ItemId.CompareTo(b.ItemId));
        NetworkManager.SendToPlayer(
            player,
            NetworkManager.CreateShopOpened(npc.NpcId, npc.CatalogNpcId, shop.Id, shop.Name, entries, player.Adena));
    }

    /// <summary>Handles <c>ShopCloseRequest</c>: forgets the open window. A trade after this needs a fresh open.</summary>
    public static void HandleShopCloseRequest(GameWorldPlayer player, ShopCloseRequest request) {
        ArgumentNullException.ThrowIfNull(player);
        ArgumentNullException.ThrowIfNull(request);
        if (player.OpenShopNpcId == request.NpcId) {
            player.CloseShop();
        }
    }

    /// <summary>Handles <c>ShopBuyRequest</c>: debits adena and hands out the purchased units, or refuses with a reason.</summary>
    public static void HandleShopBuyRequest(GameWorldRef wr, GameWorldPlayer player, ShopBuyRequest request) {
        ArgumentNullException.ThrowIfNull(player);
        ArgumentNullException.ThrowIfNull(request);

        var requestId = request.RequestId ?? string.Empty;
        if (TryReplayDuplicate(player, requestId, out var duplicate)) {
            NetworkManager.SendToPlayer(player, NetworkManager.CreateShopTransactionResult(duplicate));
            return;
        }

        if (!IsWellFormedBuyRequest(requestId, request.Quantity, player, request.NpcId, out var envelopeOutcome, out var invalidReason)) {
            SendResult(player, BuildResult(requestId, envelopeOutcome, isSale: false, request.ItemId, 0, Math.Max(0, request.Quantity), 0, 0, player.Adena, invalidReason));
            return;
        }

        if (!TryResolveShop(wr, player, request.NpcId, out _, out var shop, out var failure, out var outOfRange)) {
            SendResult(player, BuildResult(
                requestId,
                outOfRange ? ShopTransactionOutcome.OutOfRange : ShopTransactionOutcome.ShopNotFound,
                isSale: false,
                request.ItemId,
                0,
                request.Quantity,
                0,
                0,
                player.Adena,
                failure));
            return;
        }

        if (!wr.Shops.RowsByShopAndItem.TryGetValue((shop.Id, request.ItemId), out var row) || row.BuyPrice <= 0) {
            SendResult(player, BuildResult(
                requestId,
                ShopTransactionOutcome.UnknownItem,
                isSale: false,
                request.ItemId,
                0,
                request.Quantity,
                0,
                0,
                player.Adena,
                "That item is not for sale here."));
            return;
        }

        var quantity = request.Quantity;
        var total = row.BuyPrice * quantity;
        if (total > player.Adena) {
            SendResult(player, BuildResult(
                requestId,
                ShopTransactionOutcome.InsufficientAdena,
                isSale: false,
                request.ItemId,
                0,
                quantity,
                row.BuyPrice,
                total,
                player.Adena,
                "You do not have enough adena."));
            return;
        }

        var capacity = Inventory.ToCapacity(wr.Inventory);
        if (player.InventoryManager.GetFreeRoomFor(request.ItemId, capacity) < quantity) {
            SendResult(player, BuildResult(
                requestId,
                ShopTransactionOutcome.BagFull,
                isSale: false,
                request.ItemId,
                0,
                quantity,
                row.BuyPrice,
                total,
                player.Adena,
                "Your bag is full."));
            return;
        }

        // Atomic step: the debit cannot fail after the balance check, and the insert cannot fail after the room check.
        if (!player.TrySpendAdena(total)) {
            SendResult(player, BuildResult(
                requestId,
                ShopTransactionOutcome.InternalError,
                isSale: false,
                request.ItemId,
                0,
                quantity,
                row.BuyPrice,
                total,
                player.Adena,
                "The purchase could not be completed."));
            return;
        }

        if (!player.InventoryManager.TryAddItemsForShop(request.ItemId, quantity, capacity, out var mutation)) {
            // No half-trades: give the adena back and answer with a refusal.
            player.TryAddAdena(total);
            SendResult(player, BuildResult(
                requestId,
                ShopTransactionOutcome.InternalError,
                isSale: false,
                request.ItemId,
                0,
                quantity,
                row.BuyPrice,
                total,
                player.Adena,
                "The purchase could not be completed."));
            return;
        }

        Inventory.ApplyInventoryMutation(wr, player, mutation);
        SendAdena(player);
        player.ShopLedger.Remember(new ShopLedgerEntry(requestId, false, request.ItemId, 0, quantity, row.BuyPrice, total, player.Adena));
        SendResult(player, BuildResult(
            requestId,
            ShopTransactionOutcome.Success,
            isSale: false,
            request.ItemId,
            0,
            quantity,
            row.BuyPrice,
            total,
            player.Adena,
            $"Bought {quantity} × {wr.ItemsById[request.ItemId].Name}."));
    }

    /// <summary>Handles <c>ShopSellRequest</c>: removes the sold units and credits adena, or refuses with a reason.</summary>
    public static void HandleShopSellRequest(GameWorldRef wr, GameWorldPlayer player, ShopSellRequest request) {
        ArgumentNullException.ThrowIfNull(player);
        ArgumentNullException.ThrowIfNull(request);

        var requestId = request.RequestId ?? string.Empty;
        if (TryReplayDuplicate(player, requestId, out var duplicate)) {
            NetworkManager.SendToPlayer(player, NetworkManager.CreateShopTransactionResult(duplicate));
            return;
        }

        if (!IsWellFormedSellRequest(requestId, request.Quantity, player, request.NpcId, out var envelopeOutcome, out var invalidReason)) {
            SendResult(player, BuildResult(requestId, envelopeOutcome, isSale: true, 0, request.ItemUid, Math.Max(0, request.Quantity), 0, 0, player.Adena, invalidReason));
            return;
        }

        if (!TryResolveShop(wr, player, request.NpcId, out _, out var shop, out var failure, out var outOfRange)) {
            SendResult(player, BuildResult(
                requestId,
                outOfRange ? ShopTransactionOutcome.OutOfRange : ShopTransactionOutcome.ShopNotFound,
                isSale: true,
                0,
                request.ItemUid,
                request.Quantity,
                0,
                0,
                player.Adena,
                failure));
            return;
        }

        if (IsEquipped(player, request.ItemUid)) {
            SendResult(player, BuildResult(
                requestId,
                ShopTransactionOutcome.ItemEquipped,
                isSale: true,
                0,
                request.ItemUid,
                request.Quantity,
                0,
                0,
                player.Adena,
                "Take the item off before selling it."));
            return;
        }

        InventoryItemState? bagRow = null;
        foreach (var bagged in player.InventoryManager.BagItems) {
            if (bagged.ItemUid == request.ItemUid) {
                bagRow = bagged;
                break;
            }
        }

        if (bagRow is null) {
            SendResult(player, BuildResult(
                requestId,
                ShopTransactionOutcome.ItemNotOwned,
                isSale: true,
                0,
                request.ItemUid,
                request.Quantity,
                0,
                0,
                player.Adena,
                "You do not carry that item."));
            return;
        }

        var itemId = bagRow.ItemId;
        if (!wr.Shops.RowsByShopAndItem.TryGetValue((shop.Id, itemId), out var row) || row.SellPrice <= 0) {
            SendResult(player, BuildResult(
                requestId,
                ShopTransactionOutcome.ItemNotSellable,
                isSale: true,
                itemId,
                request.ItemUid,
                request.Quantity,
                0,
                0,
                player.Adena,
                "This shop does not buy that item."));
            return;
        }

        if (bagRow.Quantity < request.Quantity) {
            SendResult(player, BuildResult(
                requestId,
                ShopTransactionOutcome.ItemNotOwned,
                isSale: true,
                itemId,
                request.ItemUid,
                request.Quantity,
                row.SellPrice,
                row.SellPrice * request.Quantity,
                player.Adena,
                "You do not have that many."));
            return;
        }

        var quantity = request.Quantity;
        var total = row.SellPrice * quantity;
        if (!Server.Economy.Adena.TryAdd(player.Adena, total, out _)) {
            // The balance is already at the cap; refusing keeps the items where they are.
            SendResult(player, BuildResult(
                requestId,
                ShopTransactionOutcome.InternalError,
                isSale: true,
                itemId,
                request.ItemUid,
                quantity,
                row.SellPrice,
                total,
                player.Adena,
                "You cannot carry more adena."));
            return;
        }

        // Atomic step: the removal was validated against the exact row and quantity, and the credit cannot fail.
        if (!player.InventoryManager.TryRemoveItemQuantityForShop(request.ItemUid, quantity, out var removedItemId, out var removedQuantity, out var mutation)) {
            SendResult(player, BuildResult(
                requestId,
                ShopTransactionOutcome.ItemNotOwned,
                isSale: true,
                itemId,
                request.ItemUid,
                quantity,
                row.SellPrice,
                total,
                player.Adena,
                "You do not carry that item."));
            return;
        }

        if (!player.TryAddAdena(total)) {
            // Compensation (unreachable after the cap check above): put the units back before answering.
            player.InventoryManager.TryAddItemsForShop(removedItemId, removedQuantity, Inventory.ToCapacity(wr.Inventory), out _);
            SendResult(player, BuildResult(
                requestId,
                ShopTransactionOutcome.InternalError,
                isSale: true,
                itemId,
                request.ItemUid,
                quantity,
                row.SellPrice,
                total,
                player.Adena,
                "The sale could not be completed."));
            return;
        }

        Inventory.ApplyInventoryMutation(wr, player, mutation);
        SendAdena(player);
        player.ShopLedger.Remember(new ShopLedgerEntry(requestId, true, itemId, request.ItemUid, quantity, row.SellPrice, total, player.Adena));
        SendResult(player, BuildResult(
            requestId,
            ShopTransactionOutcome.Success,
            isSale: true,
            itemId,
            request.ItemUid,
            quantity,
            row.SellPrice,
            total,
            player.Adena,
            $"Sold {quantity} × {wr.ItemsById[itemId].Name}."));
    }

    /// <summary>Answers a replayed idempotency key from the ledger without applying the trade again.</summary>
    private static bool TryReplayDuplicate(GameWorldPlayer player, string requestId, out ShopTransactionResult result) {
        result = null!;
        if (!player.ShopLedger.TryGet(requestId, out var previous)) {
            return false;
        }

        result = BuildResult(
            previous.RequestId,
            ShopTransactionOutcome.DuplicateReplayed,
            previous.IsSale,
            previous.ItemId,
            previous.ItemUid,
            previous.Quantity,
            previous.UnitPrice,
            previous.TotalPrice,
            player.Adena,
            "That request was already processed.");
        return true;
    }

    /// <summary>Checks the request-shape rules shared by a purchase and a sale (idempotency key, quantity, open window).</summary>
    private static bool IsWellFormedRequest(
        string requestId,
        int quantity,
        GameWorldPlayer player,
        long npcId,
        out ShopTransactionOutcome outcome,
        out string reason) {
        outcome = ShopTransactionOutcome.InvalidRequest;
        reason = string.Empty;
        if (string.IsNullOrWhiteSpace(requestId)) {
            reason = "The request carried no request id.";
            return false;
        }

        if (quantity <= 0 || quantity > Server.Config.MaxShopTransactionQuantity) {
            outcome = ShopTransactionOutcome.InvalidQuantity;
            reason = $"Quantity must be between 1 and {Server.Config.MaxShopTransactionQuantity}.";
            return false;
        }

        if (player.OpenShopNpcId != npcId) {
            reason = "Open the shop first.";
            return false;
        }

        return true;
    }

    /// <summary>Checks the parts of a purchase request that do not need the shop catalog.</summary>
    private static bool IsWellFormedBuyRequest(string requestId, int quantity, GameWorldPlayer player, long npcId, out ShopTransactionOutcome outcome, out string reason) =>
        IsWellFormedRequest(requestId, quantity, player, npcId, out outcome, out reason);

    /// <summary>Checks the parts of a sale request that do not need the shop catalog.</summary>
    private static bool IsWellFormedSellRequest(string requestId, int quantity, GameWorldPlayer player, long npcId, out ShopTransactionOutcome outcome, out string reason) =>
        IsWellFormedRequest(requestId, quantity, player, npcId, out outcome, out reason);

    /// <summary>True when the item instance is currently equipped (equipped items are never sold through the shop).</summary>
    private static bool IsEquipped(GameWorldPlayer player, long itemUid) {
        foreach (var equipped in player.InventoryManager.EquippedItems.Values) {
            if (equipped.ItemUid == itemUid) {
                return true;
            }
        }

        return false;
    }

    /// <summary>Resolves the NPC instance and the shop it opens, refusing when the player is too far away.</summary>
    private static bool TryResolveShop(
        GameWorldRef wr,
        GameWorldPlayer player,
        long npcId,
        out GameWorldNPC npc,
        out ShopConfig shop,
        out string failure,
        out bool outOfRange) {
        npc = null!;
        shop = null!;
        failure = string.Empty;
        outOfRange = false;
        if (!wr.NpcsByNpcId.TryGetValue(npcId, out var found)) {
            failure = "That shopkeeper is no longer here.";
            return false;
        }

        if (Location.GetDistance(player.PosX, player.PosY, found.PosX, found.PosY) > InteractionRangeCells) {
            failure = "Move closer to the shopkeeper.";
            outOfRange = true;
            return false;
        }

        if (!wr.Shops.ShopsByNpcCatalogId.TryGetValue(found.CatalogNpcId, out var foundShop)) {
            failure = "That NPC has nothing to trade.";
            return false;
        }

        npc = found;
        shop = foundShop;
        return true;
    }

    private static ShopTransactionResult BuildResult(
        string requestId,
        ShopTransactionOutcome outcome,
        bool isSale,
        int itemId,
        long itemUid,
        int quantity,
        long unitPrice,
        long totalPrice,
        long adena,
        string message) {
        return new ShopTransactionResult {
            RequestId = requestId,
            Outcome = outcome,
            IsSale = isSale,
            ItemId = itemId,
            ItemUid = itemUid,
            Quantity = quantity,
            UnitPrice = unitPrice,
            TotalPrice = totalPrice,
            Adena = adena,
            Message = message,
        };
    }

    private static void SendResult(GameWorldPlayer player, ShopTransactionResult result) {
        NetworkManager.SendToPlayer(player, NetworkManager.CreateShopTransactionResult(result));
    }

    private static void SendAdena(GameWorldPlayer player) {
        NetworkManager.SendToPlayer(player, NetworkManager.CreateAdenaUpdated(player.Adena));
    }
}

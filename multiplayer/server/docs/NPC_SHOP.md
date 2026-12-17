# Adena and the NPC shop (Phase 3-1)

This note describes the money system, the shop that spends it, and the files an operator edits to change either.
Everything below is implemented and covered by `server.tests/Shop/ShopTests.cs` (37 new tests) plus the browser E2E in
`mp-client/e2e/shop_e2e.js`.

## 1. Adena (money)

- One non-negative 64-bit integer per character, stored in `characters.state_json` as `PlayerPersistenceState.Adena`.
- A save written before Phase 3-1 has no `Adena` field: it loads as **0** and nothing else in that character changes.
  A hand-edited or corrupted value is clamped into `0 .. 1,000,000,000,000,000` on load (`Server/Economy/Adena.cs`).
- Only the server changes it, and only through `GameWorldPlayer.SetAdena` / `TryAddAdena` / `TrySpendAdena`, which
  cannot go negative and cannot overflow. No packet carries an amount the server accepts.
- Every change calls `MarkStateDirty()`, so the Phase 2-4 auto-save persists it exactly like experience or the bag; the
  logout / disconnect / shutdown saves and the manual `SaveCharacterRequest` path cover it the same way.
- The client sees the balance in three places: `InitialState.adena` on join, `AdenaUpdated` after every trade, and the
  HUD (`◆ 5,000`) plus the shop header.

## 2. Shop configuration: `Config/Shops.json`

```json
[
  {
    "id": "general-store",
    "name": "General Store",
    "npcCatalogIds": [0],
    "items": [
      { "itemId": 36, "buyPrice": 50, "sellPrice": 20 }
    ]
  }
]
```

| Field | Meaning |
| --- | --- |
| `id`, `name` | Stable id (logs, `ShopOpened.shop_id`) and the window title. |
| `npcCatalogIds` | NPC catalog ids from `NPCs.json` whose placed instances open this shop. One catalog id belongs to one shop. |
| `items[].itemId` | Catalog id from `Items.json`. |
| `items[].buyPrice` | Adena the player pays per unit; `0` = the shop does not sell it. |
| `items[].sellPrice` | Adena the shop pays per unit; `0` = the shop does not buy it. |

Startup validation (`Config.BuildShopCatalog`) refuses an unknown item id, an unknown NPC id, a duplicate NPC binding, a
row listed twice, a price outside `0 .. 1,000,000,000`, a row with both prices `0`, and an empty shop.

The packaged file sells the three HP potions (Red 36 / Big Red 164 / Super Red 307) and the three MP potions
(Blue 165 / Big Blue 166 / Super Blue 308). Every sell price is below its buy price, so buying and selling back can
never mint money.

## 3. Where the shopkeeper stands

`Config/GameWorlds.json`:

| World | Cell | Facing | Why there |
| --- | --- | --- | --- |
| `aresden` | (153, 147) | 6 (west) | Three cells from the town spawn cell (150, 150) — inside the interaction range the moment a character logs in. |
| `elvine` | (152, 152) | 7 (north-west) | Two cells from the Elvine spawn cell (150, 150). |

Both cells are verified walkable and outside every teleport source by
`ShopTests.TownConfig_PlacesTheShopKeeperOnAWalkableCell`. The NPC is the existing catalog entry 0 (`Shop Keeper`,
sprite `shopkpr`), so no new art is needed.

## 4. Talking to the shop: packets

| Client → server | Meaning |
| --- | --- |
| `ShopOpenRequest { npc_id }` | Player tapped the NPC instance (not the catalog id). |
| `ShopBuyRequest { npc_id, item_id, quantity, request_id }` | Buy `quantity` units. |
| `ShopSellRequest { npc_id, item_uid, quantity, request_id }` | Sell `quantity` units of one bag row. |
| `ShopCloseRequest { npc_id }` | Window closed; a later trade needs a fresh open. |

| Server → client | Meaning |
| --- | --- |
| `ShopOpened { npc_id, catalog_npc_id, shop_id, shop_name, items[], adena }` | Every priced row with name, buy/sell price and owned count. |
| `ShopTransactionResult { request_id, outcome, is_sale, item_id, item_uid, quantity, unit_price, total_price, adena, message }` | Answer to one purchase or sale. |
| `AdenaUpdated { adena }` | The new balance after a successful trade. |

## 5. Rules the server enforces

- The player must stand within `Shop.InteractionRangeCells` (3, Chebyshev) of the NPC and must have opened that NPC's
  window in this session.
- Quantity is `1 .. 9,999` (`Config.MaxShopTransactionQuantity`); a purchase must also fit the bag
  (`Settings.json inventory.maxBagSlots` / `maxStackQuantity` — existing stacks are topped up first).
- A purchase is refused with `INSUFFICIENT_ADENA` or `BAG_FULL` **before** anything moves: no adena is taken and no item
  is given.
- A sale needs a bag row the player actually holds, with at least the requested units, that is not equipped, and that
  has a `sellPrice`. The row and quantity are read from the inventory, never from the packet.
- A trade is one atomic step: validate everything, then apply. If the item insert failed after the debit, the debit is
  paid back before the answer; if the balance is already at the cap, a sale is refused and the items stay.
- `request_id` is the idempotency key: the first packet with a key is applied and remembered per character
  (`ShopRequestLedger`, 64 answers, oldest forgotten first); a resend is answered `DUPLICATE_REPLAYED` with the original
  numbers and never charges or pays twice.

## 6. Client

- `mp-client`: tapping the Shop Keeper on the map opens `ShopDialog` (Buy / Sell tabs, quantity stepper, total, owned
  counts, adena in the header). On a phone the dialog is the standard bottom sheet; the layout is verified at
  390×844 and 844×390.
- Prices, totals and balances are display only: every number the player sees after a trade comes back from
  `ShopTransactionResult` / `AdenaUpdated`.

## 7. Verifying

```sh
# unit / integration tests (existing 507 + 37 new)
dotnet test multiplayer/server.tests/Server.Tests.csproj

# browser E2E against a real server (desktop, then the two phone viewports)
P31_SCOPE=desktop sh /workspace/work/p31_browser_run.sh
P31_SCOPE=mobile  sh /workspace/work/p31_browser_run.sh
```

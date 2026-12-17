import { useMemo } from 'react';
import { useStore } from '@tanstack/react-store';
import { DraggableDialog } from './DraggableDialog';
import {
    shopStore,
    closeShop,
    requestBuy,
    requestSell,
    selectShopItem,
    selectSellItem,
    setShopQuantity,
    setShopTab,
} from '../store/ShopDialog.store';
import { inventoryDialogStore } from '../store/InventoryDialog.store';
import { appStore } from '../store/App.store';
import { playerHudStore } from '../store/PlayerHud.store';
import { Gender } from '../../Types';
import { getItemById, getItemInventorySpriteKeyWithOverrides } from '../../constants/Items';

interface ShopDialogProps {
    position: { x: number; y: number };
    zIndex?: number;
    onBringToFront?: () => void;
}

/** Quantity steps offered on the buy footer; the input still takes any number. */
const QUANTITY_STEPS = [1, 5, 10];

/**
 * Phase 3-1 NPC shop window.
 *
 * The window is a plain view of server data: prices, the balance and every accepted quantity come from
 * `ShopOpened` / `ShopTransactionResult` / `AdenaUpdated`, and the buttons only name what the player wants. The quantity
 * the player picks is previewed (unit price × quantity) before the request is sent, so a purchase is never a surprise.
 *
 * Layout: on desktop it is a draggable window next to the other dialogs; on a phone those same dialogs become bottom
 * sheets (`.mobile-sheet`), and the rows collapse so the item name, price and owned count stay readable at 390×844
 * portrait and 844×390 landscape without clipping.
 */
export function ShopDialog({ position, zIndex, onBringToFront }: ShopDialogProps) {
    const shop = useStore(shopStore, (state) => state);
    const baggedItems = useStore(inventoryDialogStore, (state) => state.baggedItems);
    const equippedItems = useStore(inventoryDialogStore, (state) => state.equippedItems);
    const playerGender = useStore(inventoryDialogStore, (state) => state.playerGender);
    const spriteFrameMap = useStore(appStore, (state) => state.spriteFrameMap);
    const hudAdena = useStore(playerHudStore, (state) => state.adena);

    const adena = Math.max(shop.adena, hudAdena);

    /** Units of one item the player carries right now, from the server-synced bag/equipment state. */
    const ownedOf = useMemo(() => {
        const counts = new Map<number, number>();
        for (const item of baggedItems) {
            counts.set(item.itemId, (counts.get(item.itemId) ?? 0) + (item.quantity ?? 1));
        }
        for (const item of Object.values(equippedItems)) {
            if (item) {
                counts.set(item.itemId, (counts.get(item.itemId) ?? 0) + 1);
            }
        }
        return counts;
    }, [baggedItems, equippedItems]);

    const itemIcon = (itemId: number): string | undefined => {
        const def = getItemById(itemId);
        if (!def) {
            return undefined;
        }
        const key = getItemInventorySpriteKeyWithOverrides(def, playerGender ?? Gender.MALE);
        return key ? spriteFrameMap.get(key) : undefined;
    };

    const buyRows = shop.items.filter((row) => row.buyPrice > 0);
    const sellRows = useMemo(() => {
        const prices = new Map(shop.items.map((row) => [row.itemId, row.sellPrice] as const));
        return baggedItems
            .map((item) => ({ item, sellPrice: prices.get(item.itemId) ?? 0 }))
            .filter((row) => row.sellPrice > 0)
            .sort((a, b) => a.item.itemId - b.item.itemId);
    }, [baggedItems, shop.items]);

    const selectedBuy = shop.items.find((row) => row.itemId === shop.selectedItemId && row.buyPrice > 0) ?? buyRows[0];
    const selectedSell = sellRows.find((row) => row.item.itemUid === shop.selectedItemUid) ?? sellRows[0];
    const sellMax = selectedSell ? selectedSell.item.quantity ?? 1 : 1;
    const quantityMax = shop.tab === 'buy' ? Math.max(1, Math.min(9999, Math.floor(adena / Math.max(1, selectedBuy?.buyPrice ?? 1)) || 1)) : sellMax;
    const quantity = Math.max(1, Math.min(shop.quantity, quantityMax, 9999));
    const unitPrice = shop.tab === 'buy' ? selectedBuy?.buyPrice ?? 0 : selectedSell?.sellPrice ?? 0;
    const totalPrice = unitPrice * quantity;
    const pending = shop.pendingRequestId !== null;
    const canBuy = !!selectedBuy && totalPrice > 0 && totalPrice <= adena && !pending;
    const canSell = !!selectedSell && quantity > 0 && quantity <= sellMax && !pending;

    const setQuantity = (value: number) => setShopQuantity(value, quantityMax);

    return (
        <DraggableDialog
            title={shop.shopName || 'Shop'}
            position={position}
            id="shop-dialog"
            zIndex={zIndex}
            onBringToFront={onBringToFront}
            onContextMenu={(e) => {
                e.preventDefault();
                closeShop();
            }}
        >
            <div className="shop-dialog" data-testid="shop-dialog">
                <div className="shop-header">
                    <span className="shop-adena" data-testid="shop-adena">
                        <span className="shop-coin" aria-hidden="true">◆</span>
                        {formatNumber(adena)} adena
                    </span>
                    <div className="shop-tabs" role="tablist" aria-label="Shop sections">
                        <button
                            type="button"
                            role="tab"
                            aria-selected={shop.tab === 'buy'}
                            className={`shop-tab${shop.tab === 'buy' ? ' shop-tab-active' : ''}`}
                            data-testid="shop-tab-buy"
                            onClick={() => setShopTab('buy')}
                        >
                            Buy
                        </button>
                        <button
                            type="button"
                            role="tab"
                            aria-selected={shop.tab === 'sell'}
                            className={`shop-tab${shop.tab === 'sell' ? ' shop-tab-active' : ''}`}
                            data-testid="shop-tab-sell"
                            onClick={() => setShopTab('sell')}
                        >
                            Sell
                        </button>
                    </div>
                </div>

                {shop.tab === 'buy' ? (
                    <ul className="shop-list" data-testid="shop-buy-list">
                        {buyRows.map((row) => {
                            const icon = itemIcon(row.itemId);
                            const selected = selectedBuy?.itemId === row.itemId;
                            return (
                                <li key={row.itemId}>
                                    <button
                                        type="button"
                                        className={`shop-row${selected ? ' shop-row-selected' : ''}`}
                                        data-testid={`shop-buy-row-${row.itemId}`}
                                        aria-pressed={selected}
                                        onClick={() => selectShopItem(row.itemId)}
                                    >
                                        <span className="shop-row-icon">
                                            {icon ? <img src={icon} alt="" draggable={false} /> : <span className="shop-row-icon-fallback">?</span>}
                                        </span>
                                        <span className="shop-row-main">
                                            <span className="shop-row-name" data-testid={`shop-buy-name-${row.itemId}`}>
                                                {row.name}
                                            </span>
                                            <span className="shop-row-meta">
                                                <span className="shop-row-price" data-testid={`shop-buy-price-${row.itemId}`}>
                                                    {formatNumber(row.buyPrice)}
                                                </span>
                                                <span className="shop-row-owned" data-testid={`shop-buy-owned-${row.itemId}`}>
                                                    owned {formatNumber(ownedOf.get(row.itemId) ?? row.ownedQuantity)}
                                                </span>
                                            </span>
                                        </span>
                                    </button>
                                </li>
                            );
                        })}
                    </ul>
                ) : (
                    <ul className="shop-list" data-testid="shop-sell-list">
                        {sellRows.length === 0 ? (
                            <li className="shop-empty" data-testid="shop-sell-empty">
                                Nothing here is worth selling.
                            </li>
                        ) : (
                            sellRows.map(({ item, sellPrice }) => {
                                const def = getItemById(item.itemId);
                                const icon = itemIcon(item.itemId);
                                const selected = selectedSell?.item.itemUid === item.itemUid;
                                return (
                                    <li key={item.itemUid}>
                                        <button
                                            type="button"
                                            className={`shop-row${selected ? ' shop-row-selected' : ''}`}
                                            data-testid={`shop-sell-row-${item.itemId}`}
                                            aria-pressed={selected}
                                            onClick={() => selectSellItem(item.itemUid)}
                                        >
                                            <span className="shop-row-icon">
                                                {icon ? <img src={icon} alt="" draggable={false} /> : <span className="shop-row-icon-fallback">?</span>}
                                            </span>
                                            <span className="shop-row-main">
                                                <span className="shop-row-name">{def?.name ?? `Item ${item.itemId}`}</span>
                                                <span className="shop-row-meta">
                                                    <span className="shop-row-price" data-testid={`shop-sell-price-${item.itemId}`}>
                                                        {formatNumber(sellPrice)}
                                                    </span>
                                                    <span className="shop-row-owned">×{formatNumber(item.quantity ?? 1)}</span>
                                                </span>
                                            </span>
                                        </button>
                                    </li>
                                );
                            })
                        )}
                    </ul>
                )}

                <div className="shop-footer">
                    <div className="shop-quantity">
                        <button
                            type="button"
                            className="shop-step"
                            data-testid="shop-quantity-decrease"
                            aria-label="Decrease quantity"
                            disabled={quantity <= 1}
                            onClick={() => setQuantity(quantity - 1)}
                        >
                            −
                        </button>
                        <input
                            type="number"
                            className="shop-quantity-input"
                            data-testid="shop-quantity"
                            aria-label="Quantity"
                            min={1}
                            max={quantityStepsMax(shop.tab, quantityMax)}
                            value={quantity}
                            onChange={(e) => setQuantity(Number(e.target.value))}
                        />
                        <button
                            type="button"
                            className="shop-step"
                            data-testid="shop-quantity-increase"
                            aria-label="Increase quantity"
                            disabled={quantity >= quantityMax}
                            onClick={() => setQuantity(quantity + 1)}
                        >
                            +
                        </button>
                        {QUANTITY_STEPS.map((step) => (
                            <button
                                key={step}
                                type="button"
                                className="shop-step shop-step-preset"
                                data-testid={`shop-quantity-${step}`}
                                disabled={quantityMax < step && shop.tab === 'sell'}
                                onClick={() => setQuantity(step)}
                            >
                                {step}
                            </button>
                        ))}
                    </div>

                    <div className="shop-total" data-testid="shop-total">
                        <span className="shop-total-label">Total</span>
                        <span className={`shop-total-value${shop.tab === 'buy' && totalPrice > adena ? ' shop-total-short' : ''}`}>
                            {formatNumber(totalPrice)}
                        </span>
                    </div>

                    <button
                        type="button"
                        className="rpg-button shop-confirm"
                        data-testid={shop.tab === 'buy' ? 'shop-buy-confirm' : 'shop-sell-confirm'}
                        disabled={shop.tab === 'buy' ? !canBuy : !canSell}
                        onClick={shop.tab === 'buy' ? requestBuy : requestSell}
                    >
                        {shop.tab === 'buy' ? 'Buy' : 'Sell'}
                    </button>
                </div>

                <div className="shop-status" data-testid="shop-status" role="status" aria-live="polite">
                    {shop.statusMessage}
                </div>
            </div>
        </DraggableDialog>
    );
}

function quantityStepsMax(tab: 'buy' | 'sell', quantityMax: number): number {
    return tab === 'sell' ? quantityMax : 9999;
}

function formatNumber(value: number): string {
    return Math.max(0, Math.round(value)).toLocaleString('en-US');
}

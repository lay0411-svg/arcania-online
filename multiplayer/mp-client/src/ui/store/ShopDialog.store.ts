import { Store } from '@tanstack/react-store';
import { EventBus } from '../../game/EventBus';
import {
    ADENA_UPDATED_RECEIVED,
    IN_UI_CLOSE_SHOP,
    IN_UI_OPEN_SHOP,
    IN_UI_SHOP_BUY,
    IN_UI_SHOP_SELL,
    PLAYER_HUD_RESET,
    SHOP_OPENED_RECEIVED,
    SHOP_TRANSACTION_RESULT_RECEIVED,
} from '../../constants/EventNames';
import type { ShopItemEventData, ShopOpenedEventData, ShopTransactionResultEventData } from '../../Types';

/** Shop transaction outcomes, mirroring `ShopTransactionOutcome` in `proto/network.proto`. */
export const ShopOutcome = {
    Unspecified: 0,
    Success: 1,
    InsufficientAdena: 2,
    BagFull: 3,
    UnknownItem: 4,
    InvalidQuantity: 5,
    ItemNotOwned: 6,
    ItemNotSellable: 7,
    ItemEquipped: 8,
    ShopNotFound: 9,
    OutOfRange: 10,
    DuplicateReplayed: 11,
    InternalError: 12,
    InvalidRequest: 13,
} as const;

export type ShopTab = 'buy' | 'sell';

export interface ShopState {
    isOpen: boolean;
    /** Server instance id of the NPC behind the open window. */
    npcId: string | null;
    catalogNpcId: number;
    shopId: string;
    shopName: string;
    items: ShopItemEventData[];
    /** The player's adena as the server last reported it. */
    adena: number;
    tab: ShopTab;
    /** Item row selected on the Buy tab. */
    selectedItemId: number | null;
    /** Bag row (instance id) selected on the Sell tab. */
    selectedItemUid: string | null;
    quantity: number;
    /**
     * The idempotency key of the request in flight. While it is set the buttons stay disabled, and a retry reuses the same
     * key, so a slow response can never turn one tap into two trades.
     */
    pendingRequestId: string | null;
    /** Last outcome the server answered with (null before the first answer). */
    lastOutcome: number | null;
    statusMessage: string;
}

const initialState: ShopState = {
    isOpen: false,
    npcId: null,
    catalogNpcId: 0,
    shopId: '',
    shopName: '',
    items: [],
    adena: 0,
    tab: 'buy',
    selectedItemId: null,
    selectedItemUid: null,
    quantity: 1,
    pendingRequestId: null,
    lastOutcome: null,
    statusMessage: '',
};

export const shopStore = new Store<ShopState>(initialState);

/** A request id for one purchase or sale; the server remembers it and refuses to apply the same key twice. */
export function createShopRequestId(): string {
    const cryptoApi = typeof globalThis !== 'undefined' ? globalThis.crypto : undefined;
    if (cryptoApi && typeof cryptoApi.randomUUID === 'function') {
        return cryptoApi.randomUUID();
    }

    // Fallback for a non-secure context: unique enough for an idempotency key, and never empty.
    return `shop-${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 12)}`;
}

/** Asks the server for the shop window of one NPC instance (the map tap path). */
export const requestOpenShop = (npcId: string): void => {
    EventBus.emit(IN_UI_OPEN_SHOP, { npcId });
};

/** Closes the window locally and tells the server, so a later trade needs a fresh open. */
export const closeShop = (): void => {
    const { isOpen, npcId } = shopStore.state;
    if (isOpen && npcId) {
        EventBus.emit(IN_UI_CLOSE_SHOP, { npcId });
    }
    shopStore.setState((state) => ({
        ...state,
        isOpen: false,
        npcId: null,
        pendingRequestId: null,
        statusMessage: '',
        lastOutcome: null,
        selectedItemUid: null,
    }));
};

export const setShopTab = (tab: ShopTab): void => {
    shopStore.setState((state) => ({
        ...state,
        tab,
        quantity: 1,
        statusMessage: '',
        selectedItemUid: tab === 'sell' ? state.selectedItemUid : null,
    }));
};

export const selectShopItem = (itemId: number): void => {
    shopStore.setState((state) => ({ ...state, tab: 'buy', selectedItemId: itemId, quantity: 1, statusMessage: '' }));
};

export const selectSellItem = (itemUid: string): void => {
    shopStore.setState((state) => ({ ...state, tab: 'sell', selectedItemUid: itemUid, quantity: 1, statusMessage: '' }));
};

/** Sets the quantity, clamped to `1..max` (the server re-checks its own bound and the stack). */
export const setShopQuantity = (quantity: number, max = Number.MAX_SAFE_INTEGER): void => {
    shopStore.setState((state) => ({
        ...state,
        quantity: Math.max(1, Math.min(max, Math.floor(Number.isFinite(quantity) ? quantity : 1))),
    }));
};

/** Emits the purchase for the selected row with a fresh idempotency key (reused while one is pending). */
export const requestBuy = (): void => {
    const state = shopStore.state;
    if (!state.isOpen || !state.npcId || state.selectedItemId === null) {
        return;
    }

    const requestId = state.pendingRequestId ?? createShopRequestId();
    shopStore.setState((current) => ({ ...current, pendingRequestId: requestId, statusMessage: 'Buying...', lastOutcome: null }));
    EventBus.emit(IN_UI_SHOP_BUY, {
        npcId: state.npcId,
        itemId: state.selectedItemId,
        quantity: state.quantity,
        requestId,
    });
};

/** Emits the sale for the selected bag row with a fresh idempotency key (reused while one is pending). */
export const requestSell = (): void => {
    const state = shopStore.state;
    if (!state.isOpen || !state.npcId || !state.selectedItemUid) {
        return;
    }

    const requestId = state.pendingRequestId ?? createShopRequestId();
    shopStore.setState((current) => ({ ...current, pendingRequestId: requestId, statusMessage: 'Selling...', lastOutcome: null }));
    EventBus.emit(IN_UI_SHOP_SELL, {
        npcId: state.npcId,
        itemUid: state.selectedItemUid,
        quantity: state.quantity,
        requestId,
    });
};

/** A new adena balance (from `AdenaUpdated` or a transaction result). */
export const setAdena = (adena: number): void => {
    shopStore.setState((state) => ({ ...state, adena: Math.max(0, Math.trunc(adena)) }));
};

EventBus.on(SHOP_OPENED_RECEIVED, (data: ShopOpenedEventData) => {
    shopStore.setState(() => ({
        ...initialState,
        isOpen: true,
        npcId: data.npcId,
        catalogNpcId: data.catalogNpcId,
        shopId: data.shopId,
        shopName: data.shopName,
        items: data.items.slice().sort((a, b) => a.itemId - b.itemId),
        adena: data.adena,
        selectedItemId: data.items.length > 0 ? data.items[0].itemId : null,
        quantity: 1,
        statusMessage: '',
    }));
});

EventBus.on(SHOP_TRANSACTION_RESULT_RECEIVED, (data: ShopTransactionResultEventData) => {
    shopStore.setState((state) => ({
        ...state,
        adena: data.adena,
        pendingRequestId: state.pendingRequestId === data.requestId ? null : state.pendingRequestId,
        lastOutcome: data.outcome,
        statusMessage: data.message,
        quantity: data.outcome === ShopOutcome.Success ? 1 : state.quantity,
    }));
});

EventBus.on(ADENA_UPDATED_RECEIVED, (data: { adena: number }) => {
    setAdena(data.adena);
});

// The session ended (logout, disconnect, world transfer): the window must not survive into the next character.
EventBus.on(PLAYER_HUD_RESET, () => {
    shopStore.setState(() => ({ ...initialState }));
});

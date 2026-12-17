import { useEffect, useMemo, useState } from 'react';
import { useStore } from '@tanstack/react-store';
import type { IRefPhaserGame } from '../../PhaserGame';
import { togglePhaserFullscreen } from '../../utils/RendererUtils';
import { toggleMapDialog } from '../store/MapDialog.store';
import { toggleServerDialog } from '../store/ServerDialog.store';
import { togglePerformanceDialog } from '../store/PerformanceDialog.store';
import { toggleChatDialog } from '../store/ChatDialog.store';
import { toggleCameraDialog } from '../store/CameraDialog.store';
import { toggleMinimapDialog, minimapDialogStore } from '../store/MinimapDialog.store';
import { toggleSoundDialog } from '../store/SoundDialog.store';
import { toggleMonsterDialog } from '../store/MonsterDialog.store';
import { toggleNPCDialog } from '../store/NPCDialog.store';
import { toggleEffectDialog } from '../store/EffectDialog.store';
import { toggleCastDialog, castDialogStore, castSpell } from '../store/CastDialog.store';
import { controlsDialogStore } from '../store/ControlsDialog.store';
import { togglePlayerDialog } from '../store/PlayerDialog.store';
import { toggleInventoryDialog, inventoryDialogStore } from '../store/InventoryDialog.store';
import { toggleItemDialog } from '../store/ItemDialog.store';
import { serverDialogStore } from '../store/ServerDialog.store';
import { playerHudStore } from '../store/PlayerHud.store';
import { getNetworkManager } from '../../utils/RegistryUtils';
import { EventBus } from '../../game/EventBus';
import { ITEM_CONSUMED_REQUESTED, OUT_UI_CHARACTER_SAVE_STATE_CHANGED } from '../../constants/EventNames';
import type { CharacterSaveState } from '../../utils/CharacterSaveManager';
import { ItemTypes, getItemById, type InventoryItem } from '../../constants/Items';

interface MobileControlsProps {
    position: { x: number; y: number };
    phaserRef: React.RefObject<IRefPhaserGame | null>;
    zIndex?: number;
    onBringToFront?: () => void;
}

interface PotionChoice {
    item: InventoryItem;
    totalQuantity: number;
    name: string;
    restore: number;
}

/**
 * Finds the first usable HP/MP potion in the bag (cheapest restore first so big potions are kept for emergencies) and
 * the total count of that potion family for the badge. Consuming goes through the same ITEM_CONSUMED_REQUESTED event
 * and server-authoritative ConsumeItemRequest the desktop context menu uses.
 */
function findPotionChoice(baggedItems: InventoryItem[], kind: 'hp' | 'mp'): PotionChoice | undefined {
    const candidates = baggedItems
        .map((item) => ({ item, def: getItemById(item.itemId) }))
        .filter(({ def }) =>
            !!def &&
            def.itemType === ItemTypes.MISC &&
            def.consumable === true &&
            ((kind === 'hp' ? def.restoreHp ?? 0 : def.restoreMp ?? 0) > 0))
        .map(({ item, def }) => ({
            item,
            name: def!.name,
            restore: (kind === 'hp' ? def!.restoreHp : def!.restoreMp) ?? 0,
        }))
        .sort((a, b) => a.restore - b.restore || a.item.itemId - b.item.itemId);

    const best = candidates[0];
    if (!best) {
        return undefined;
    }

    const totalQuantity = candidates.reduce((sum, candidate) => sum + (candidate.item.quantity ?? 1), 0);
    return { item: best.item, name: best.name, restore: best.restore, totalQuantity };
}

/**
 * Mobile (≤768px or touch) controls (Phase 2-4): replaces the tall draggable Controls window, which covered up to 68%
 * of a portrait phone. The bottom icon bar opens Bag / Spells / Map / Chat / More; the right-thumb cluster sits above
 * it with one-tap HP and MP potions and a Cast button for the selected spell. All actions reuse the existing stores and
 * events, so the server-side rules and the desktop right-click flows are unchanged.
 */
export function MobileControls({ phaserRef }: MobileControlsProps) {
    const isFullscreen = useStore(controlsDialogStore, (state) => state.isFullscreen);
    const minimapAvailable = useStore(minimapDialogStore, (state) => state.minimapAvailable);
    const logoutSecondsRemaining = useStore(controlsDialogStore, (state) => state.logoutSecondsRemaining);
    const syncWithServer = useStore(serverDialogStore, (state) => state.syncWithServer);
    const baggedItems = useStore(inventoryDialogStore, (state) => state.baggedItems);
    const spells = useStore(castDialogStore, (state) => state.spells);
    const selectedSpellId = useStore(castDialogStore, (state) => state.selectedSpellId);
    const hp = useStore(playerHudStore, (state) => state.hp);
    const maxHp = useStore(playerHudStore, (state) => state.maxHp);
    const mp = useStore(playerHudStore, (state) => state.mp);
    const maxMp = useStore(playerHudStore, (state) => state.maxMp);

    const [saveState, setSaveState] = useState<CharacterSaveState | undefined>(undefined);
    const [moreOpen, setMoreOpen] = useState(false);

    useEffect(() => {
        const game = phaserRef.current?.game;
        const networkManager = game ? getNetworkManager(game) : undefined;
        if (networkManager) {
            setSaveState(networkManager.getCharacterSaveState());
        }
        const onSaveStateChanged = (state: CharacterSaveState) => setSaveState(state);
        EventBus.on(OUT_UI_CHARACTER_SAVE_STATE_CHANGED, onSaveStateChanged);
        return () => {
            EventBus.off(OUT_UI_CHARACTER_SAVE_STATE_CHANGED, onSaveStateChanged);
        };
    }, [phaserRef]);

    const hpPotion = useMemo(() => findPotionChoice(baggedItems, 'hp'), [baggedItems]);
    const mpPotion = useMemo(() => findPotionChoice(baggedItems, 'mp'), [baggedItems]);

    const hpFull = maxHp > 0 && hp >= maxHp;
    const mpFull = maxMp > 0 && mp >= maxMp;
    const selectedSpell = spells.find((spell) => spell.id === selectedSpellId);
    const spellCost = selectedSpell?.mpCost ?? 0;
    const notEnoughMp = spellCost > 0 && maxMp > 0 && mp < spellCost;

    const handleSaveCharacter = () => {
        const game = phaserRef.current?.game;
        const networkManager = game ? getNetworkManager(game) : undefined;
        if (!networkManager) {
            return;
        }
        if (saveState?.status === 'retryable') {
            networkManager.retryCharacterSave();
        } else {
            networkManager.requestCharacterSave();
        }
    };

    const saveStatusText = (() => {
        switch (saveState?.status) {
            case 'saving':
                return 'Saving...';
            case 'saved':
                return `Saved (v${saveState.saveVersion.toString()})`;
            case 'retryable':
                return 'Save failed — retry';
            default:
                return 'Not saved yet';
        }
    })();

    const handleLogOut = () => {
        const game = phaserRef.current?.game;
        if (!game) {
            return;
        }
        const networkManager = getNetworkManager(game);
        if (!networkManager) {
            return;
        }
        if (logoutSecondsRemaining !== undefined) {
            networkManager.cancelLogout();
        } else if (!syncWithServer) {
            networkManager.disconnect();
        } else {
            networkManager.sendLogoutRequest();
        }
    };

    const useHpPotion = () => {
        if (!hpPotion) {
            return;
        }
        EventBus.emit(ITEM_CONSUMED_REQUESTED, { item: hpPotion.item });
    };

    const useMpPotion = () => {
        if (!mpPotion) {
            return;
        }
        EventBus.emit(ITEM_CONSUMED_REQUESTED, { item: mpPotion.item });
    };

    const handleCast = () => {
        if (selectedSpellId === undefined || spells.length === 0 || notEnoughMp) {
            return;
        }
        // castSpell() emits IN_UI_CAST_SPELL for the selected spell and closes the Spells sheet: the cast bar starts and
        // the next tap on the map picks the target, exactly like the Cast button in the Cast Dialog.
        castSpell();
    };

    const openFromMenu = (action: () => void) => () => {
        setMoreOpen(false);
        action();
    };

    return (
        <>
            {moreOpen && (
                <div className="mobile-more-menu" data-testid="mobile-more-menu" data-dialog-id="mobile-more-menu" role="menu">
                    <div className="mobile-more-grid">
                        <button type="button" className="mobile-more-item" onClick={openFromMenu(togglePlayerDialog)}>Player</button>
                        <button type="button" className="mobile-more-item" onClick={openFromMenu(toggleItemDialog)}>Items</button>
                        <button type="button" className="mobile-more-item" onClick={openFromMenu(toggleMonsterDialog)}>Monsters</button>
                        <button type="button" className="mobile-more-item" onClick={openFromMenu(toggleNPCDialog)}>NPCs</button>
                        <button type="button" className="mobile-more-item" onClick={openFromMenu(toggleEffectDialog)}>Effects</button>
                        <button type="button" className="mobile-more-item" onClick={openFromMenu(toggleCameraDialog)}>Camera</button>
                        <button
                            type="button"
                            className="mobile-more-item"
                            disabled={!minimapAvailable}
                            onClick={openFromMenu(toggleMinimapDialog)}
                        >
                            Minimap
                        </button>
                        <button type="button" className="mobile-more-item" onClick={openFromMenu(toggleSoundDialog)}>Sound</button>
                        <button type="button" className="mobile-more-item" onClick={openFromMenu(toggleServerDialog)}>Server</button>
                        <button type="button" className="mobile-more-item" onClick={openFromMenu(togglePerformanceDialog)}>Performance</button>
                        <button type="button" className="mobile-more-item" onClick={openFromMenu(() => togglePhaserFullscreen(phaserRef.current?.game))}>
                            {isFullscreen ? 'Exit fullscreen' : 'Fullscreen'}
                        </button>
                        <button
                            type="button"
                            className="mobile-more-item"
                            data-testid="mobile-more-save"
                            onClick={handleSaveCharacter}
                            disabled={saveState?.status === 'saving'}
                        >
                            {saveState?.status === 'retryable' ? 'Retry Save' : 'Save Character'}
                        </button>
                        <button
                            type="button"
                            className="mobile-more-item mobile-more-item-danger"
                            data-testid="mobile-more-logout"
                            onClick={openFromMenu(handleLogOut)}
                        >
                            {logoutSecondsRemaining !== undefined ? `Cancel (${logoutSecondsRemaining})` : 'Log Out'}
                        </button>
                    </div>
                    <div className="mobile-more-save-status" data-testid="mobile-save-status" data-save-status={saveState?.status ?? 'idle'}>
                        {saveStatusText}
                    </div>
                </div>
            )}

            {/* Right-thumb action cluster: potions on the left, the larger Cast button closest to the thumb. */}
            <div className="mobile-action-cluster" data-testid="mobile-action-cluster">
                <button
                    type="button"
                    className="mobile-action-button mobile-potion-button mobile-potion-hp"
                    data-testid="mobile-potion-hp"
                    aria-label={hpPotion ? `Use ${hpPotion.name}` : 'No HP potion'}
                    disabled={!hpPotion || hpFull}
                    onClick={useHpPotion}
                >
                    <span className="mobile-action-icon">❤</span>
                    <span className="mobile-action-label">HP</span>
                    <span className="mobile-action-count" data-testid="mobile-potion-hp-count">{hpPotion?.totalQuantity ?? 0}</span>
                </button>
                <button
                    type="button"
                    className="mobile-action-button mobile-potion-button mobile-potion-mp"
                    data-testid="mobile-potion-mp"
                    aria-label={mpPotion ? `Use ${mpPotion.name}` : 'No MP potion'}
                    disabled={!mpPotion || mpFull}
                    onClick={useMpPotion}
                >
                    <span className="mobile-action-icon">✦</span>
                    <span className="mobile-action-label">MP</span>
                    <span className="mobile-action-count" data-testid="mobile-potion-mp-count">{mpPotion?.totalQuantity ?? 0}</span>
                </button>
                <button
                    type="button"
                    className="mobile-action-button mobile-cast-button"
                    data-testid="mobile-cast-button"
                    aria-label={selectedSpell ? `Cast ${selectedSpell.name}` : 'Cast spell'}
                    disabled={!selectedSpell || notEnoughMp}
                    onClick={handleCast}
                >
                    <span className="mobile-action-icon">⚡</span>
                    <span className="mobile-action-label mobile-cast-label" data-testid="mobile-cast-label">
                        {selectedSpell ? selectedSpell.name : 'Cast'}
                    </span>
                    {selectedSpell && spellCost > 0 && (
                        <span className="mobile-action-count">{notEnoughMp ? 'No MP' : `${spellCost} MP`}</span>
                    )}
                </button>
            </div>

            {/* Bottom icon bar */}
            <nav className="mobile-bottom-nav" data-testid="mobile-bottom-nav" aria-label="Mobile controls">
                <button type="button" className="mobile-nav-button" data-testid="mobile-nav-bag" onClick={toggleInventoryDialog}>
                    <span className="mobile-nav-icon">🎒</span>
                    <span className="mobile-nav-label">Bag</span>
                </button>
                <button type="button" className="mobile-nav-button" data-testid="mobile-nav-spells" onClick={toggleCastDialog}>
                    <span className="mobile-nav-icon">✨</span>
                    <span className="mobile-nav-label">Spells</span>
                </button>
                <button type="button" className="mobile-nav-button" data-testid="mobile-nav-map" onClick={toggleMapDialog}>
                    <span className="mobile-nav-icon">🗺</span>
                    <span className="mobile-nav-label">Map</span>
                </button>
                <button type="button" className="mobile-nav-button" data-testid="mobile-nav-chat" onClick={toggleChatDialog}>
                    <span className="mobile-nav-icon">💬</span>
                    <span className="mobile-nav-label">Chat</span>
                </button>
                <button
                    type="button"
                    className={`mobile-nav-button${moreOpen ? ' mobile-nav-button-active' : ''}`}
                    data-testid="mobile-nav-more"
                    onClick={() => setMoreOpen((open) => !open)}
                >
                    <span className="mobile-nav-icon">☰</span>
                    <span className="mobile-nav-label">More</span>
                </button>
            </nav>
        </>
    );
}

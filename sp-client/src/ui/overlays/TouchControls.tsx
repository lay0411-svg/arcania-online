import { useRef, useState } from 'react';
import { useStore } from '@tanstack/react-store';
import { EventBus } from '../../game/EventBus';
import { IN_UI_TOUCH_ATTACK, IN_UI_TOUCH_MOVE } from '../../constants/EventNames';
import { playerDialogStore, setAttackMode, setRunMode } from '../store/PlayerDialog.store';
import { controlsDialogStore, setControlsDialogOpen } from '../store/ControlsDialog.store';
import { castDialogStore, setCastDialogOpen } from '../store/CastDialog.store';
import { inventoryDialogStore, setInventoryDialogOpen } from '../store/InventoryDialog.store';
import { mapDialogStore, setMapDialogOpen } from '../store/MapDialog.store';
import { minimapDialogStore, setMinimapDialogOpen } from '../store/MinimapDialog.store';
import { playerDialogStore as playerDialogOpenStore, setPlayerDialogOpen } from '../store/PlayerDialog.store';
import { cameraDialogStore, setCameraDialogOpen } from '../store/CameraDialog.store';
import { soundDialogStore, setSoundDialogOpen } from '../store/SoundDialog.store';
import { monsterDialogStore, setMonsterDialogOpen } from '../store/MonsterDialog.store';
import { npcDialogStore, setNPCDialogOpen } from '../store/NPCDialog.store';
import { effectDialogStore, setEffectDialogOpen } from '../store/EffectDialog.store';
import { itemDialogStore, setItemDialogOpen } from '../store/ItemDialog.store';

/**
 * Mobile touch overlay: virtual joystick (bottom-left), action/menu buttons (bottom-right),
 * and a close button that dismisses any open dialog. All controls are >= 48px touch targets.
 * Desktop keyboard/mouse input is unchanged.
 */
export function TouchControls() {
    const runMode = useStore(playerDialogStore, (state) => state.runMode);
    const attackMode = useStore(playerDialogStore, (state) => state.attackMode);
    const minimapOpen = useStore(minimapDialogStore, (state) => state.isOpen && state.minimapAvailable);

    const controlsOpen = useStore(controlsDialogStore, (s) => s.isOpen);
    const castOpen = useStore(castDialogStore, (s) => s.isOpen);
    const inventoryOpen = useStore(inventoryDialogStore, (s) => s.isOpen);
    const mapOpen = useStore(mapDialogStore, (s) => s.isOpen);
    const playerOpen = useStore(playerDialogOpenStore, (s) => s.isOpen);
    const cameraOpen = useStore(cameraDialogStore, (s) => s.isOpen);
    const soundOpen = useStore(soundDialogStore, (s) => s.isOpen);
    const monsterOpen = useStore(monsterDialogStore, (s) => s.isOpen);
    const npcOpen = useStore(npcDialogStore, (s) => s.isOpen);
    const effectOpen = useStore(effectDialogStore, (s) => s.isOpen);
    const itemOpen = useStore(itemDialogStore, (s) => s.isOpen);
    const dialogOpen = controlsOpen || castOpen || inventoryOpen || mapOpen || minimapOpen ||
        playerOpen || cameraOpen || soundOpen || monsterOpen || npcOpen || effectOpen || itemOpen;

    const closeAllDialogs = () => {
        setControlsDialogOpen(false);
        setCastDialogOpen(false);
        setInventoryDialogOpen(false);
        setMapDialogOpen(false);
        setMinimapDialogOpen(false);
        setPlayerDialogOpen(false);
        setCameraDialogOpen(false);
        setSoundDialogOpen(false);
        setMonsterDialogOpen(false);
        setNPCDialogOpen(false);
        setEffectDialogOpen(false);
        setItemDialogOpen(false);
    };

    return (
        <div className={`touch-controls ${dialogOpen ? 'touch-controls--dialog-open' : ''}`}>
            <Joystick />

            <div className="touch-actions">
                <div className="touch-actions-grid">
                    <button
                        type="button"
                        className={`touch-btn ${runMode ? 'touch-btn--active' : ''}`}
                        onClick={() => setRunMode(!runMode)}
                        aria-label={runMode ? 'Walk mode' : 'Run mode'}
                    >
                        <span className="touch-btn__icon">{runMode ? '🏃' : '🚶'}</span>
                        <span className="touch-btn__label">{runMode ? 'RUN' : 'WALK'}</span>
                    </button>
                    <button
                        type="button"
                        className={`touch-btn ${attackMode ? 'touch-btn--active' : ''}`}
                        onClick={() => setAttackMode(!attackMode)}
                        aria-label={attackMode ? 'Peace mode' : 'Attack mode'}
                    >
                        <span className="touch-btn__icon">{attackMode ? '⚔️' : '🕊️'}</span>
                        <span className="touch-btn__label">{attackMode ? 'ATK' : 'PEACE'}</span>
                    </button>
                    <button
                        type="button"
                        className="touch-btn"
                        onClick={() => setCastDialogOpen(true)}
                        aria-label="Spells"
                    >
                        <span className="touch-btn__icon">✨</span>
                        <span className="touch-btn__label">SPELL</span>
                    </button>
                    <button
                        type="button"
                        className="touch-btn"
                        onClick={() => setInventoryDialogOpen(true)}
                        aria-label="Inventory"
                    >
                        <span className="touch-btn__icon">🎒</span>
                        <span className="touch-btn__label">BAG</span>
                    </button>
                    <button
                        type="button"
                        className="touch-btn"
                        onClick={() => setMapDialogOpen(true)}
                        aria-label="Maps"
                    >
                        <span className="touch-btn__icon">🗺️</span>
                        <span className="touch-btn__label">MAP</span>
                    </button>
                    <button
                        type="button"
                        className="touch-btn"
                        onClick={() => setMinimapDialogOpen(!minimapOpen)}
                        aria-label="Minimap"
                    >
                        <span className="touch-btn__icon">🧭</span>
                        <span className="touch-btn__label">MINI</span>
                    </button>
                    <button
                        type="button"
                        className="touch-btn"
                        onClick={() => setControlsDialogOpen(true)}
                        aria-label="Menu"
                    >
                        <span className="touch-btn__icon">☰</span>
                        <span className="touch-btn__label">MENU</span>
                    </button>
                    <button
                        type="button"
                        className="touch-btn touch-btn--attack"
                        onPointerDown={(e) => {
                            e.preventDefault();
                            EventBus.emit(IN_UI_TOUCH_ATTACK);
                        }}
                        aria-label="Attack nearest monster"
                    >
                        <span className="touch-btn__icon">🗡️</span>
                        <span className="touch-btn__label">ATTACK</span>
                    </button>
                </div>
            </div>

            {dialogOpen && (
                <button
                    type="button"
                    className="touch-dialog-close"
                    onClick={closeAllDialogs}
                    aria-label="Close dialog"
                >
                    ✕
                </button>
            )}
        </div>
    );
}

function Joystick() {
    const baseRef = useRef<HTMLDivElement | null>(null);
    const pointerIdRef = useRef<number | null>(null);
    const [knob, setKnob] = useState({ x: 0, y: 0 });

    const updateFromClientPoint = (clientX: number, clientY: number) => {
        const base = baseRef.current;
        if (!base) {
            return;
        }
        const rect = base.getBoundingClientRect();
        const centerX = rect.left + rect.width / 2;
        const centerY = rect.top + rect.height / 2;
        const radius = Math.max(16, rect.width / 2 - 22);
        let dx = clientX - centerX;
        let dy = clientY - centerY;
        const length = Math.hypot(dx, dy);
        if (length > radius) {
            dx = (dx / length) * radius;
            dy = (dy / length) * radius;
        }
        setKnob({ x: dx, y: dy });
        const nx = dx / radius;
        const ny = dy / radius;
        const magnitude = Math.hypot(nx, ny);
        if (magnitude < 0.18) {
            EventBus.emit(IN_UI_TOUCH_MOVE, { active: false, dx: 0, dy: 0 });
        } else {
            EventBus.emit(IN_UI_TOUCH_MOVE, { active: true, dx: nx, dy: ny });
        }
    };

    const release = () => {
        if (pointerIdRef.current === null) {
            return;
        }
        pointerIdRef.current = null;
        setKnob({ x: 0, y: 0 });
        EventBus.emit(IN_UI_TOUCH_MOVE, { active: false, dx: 0, dy: 0 });
    };

    return (
        <div
            ref={baseRef}
            className="touch-joystick"
            role="application"
            aria-label="Movement joystick"
            onPointerDown={(e) => {
                e.preventDefault();
                pointerIdRef.current = e.pointerId;
                try {
                    e.currentTarget.setPointerCapture(e.pointerId);
                } catch {
                    // Ignore capture failures (older browsers)
                }
                updateFromClientPoint(e.clientX, e.clientY);
            }}
            onPointerMove={(e) => {
                if (pointerIdRef.current !== e.pointerId) {
                    return;
                }
                e.preventDefault();
                updateFromClientPoint(e.clientX, e.clientY);
            }}
            onPointerUp={(e) => {
                if (pointerIdRef.current === e.pointerId) {
                    release();
                }
            }}
            onPointerCancel={(e) => {
                if (pointerIdRef.current === e.pointerId) {
                    release();
                }
            }}
            onLostPointerCapture={(e) => {
                if (pointerIdRef.current === e.pointerId) {
                    release();
                }
            }}
        >
            <div className="touch-joystick__ring" />
            <div
                className="touch-joystick__knob"
                style={{ transform: `translate(${knob.x}px, ${knob.y}px)` }}
            />
        </div>
    );
}

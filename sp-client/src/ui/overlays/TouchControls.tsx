import { useCallback, useEffect, useRef, useState } from 'react';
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
import { autoCombatStore, toggleAutoCombat } from '../store/AutoCombat.store';

/**
 * Mobile touch overlay: virtual joystick (bottom-left), action/menu buttons (bottom-right),
 * and a close button that dismisses any open dialog. All controls are >= 48px touch targets.
 * Desktop keyboard/mouse input is unchanged.
 */
export function TouchControls() {
    const runMode = useStore(playerDialogStore, (state) => state.runMode);
    const attackMode = useStore(playerDialogStore, (state) => state.attackMode);
    const autoCombat = useStore(autoCombatStore, (state) => state.enabled);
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
                <button
                    type="button"
                    className={`touch-auto-btn ${autoCombat ? 'touch-auto-btn--on' : ''}`}
                    onClick={() => toggleAutoCombat()}
                    aria-pressed={autoCombat}
                    aria-label={autoCombat ? '자동 사냥 끄기' : '자동 사냥 켜기'}
                >
                    <span className="touch-auto-btn__icon">⚡</span>
                    <span className="touch-auto-btn__label">자동</span>
                    <span className="touch-auto-btn__state">{autoCombat ? 'ON' : 'OFF'}</span>
                </button>
                <div className="touch-actions-grid">
                    <button
                        type="button"
                        className={`touch-btn ${runMode ? 'touch-btn--active' : ''}`}
                        onClick={() => setRunMode(!runMode)}
                        aria-label={runMode ? '걷기 모드' : '달리기 모드'}
                    >
                        <span className="touch-btn__icon">{runMode ? '🏃' : '🚶'}</span>
                        <span className="touch-btn__label">{runMode ? '달리기' : '걷기'}</span>
                    </button>
                    <button
                        type="button"
                        className={`touch-btn ${attackMode ? 'touch-btn--active' : ''}`}
                        onClick={() => setAttackMode(!attackMode)}
                        aria-label={attackMode ? '평화 모드' : '전투 모드'}
                    >
                        <span className="touch-btn__icon">{attackMode ? '⚔️' : '🕊️'}</span>
                        <span className="touch-btn__label">{attackMode ? '전투' : '평화'}</span>
                    </button>
                    <button
                        type="button"
                        className="touch-btn"
                        onClick={() => setCastDialogOpen(true)}
                        aria-label="마법"
                    >
                        <span className="touch-btn__icon">✨</span>
                        <span className="touch-btn__label">마법</span>
                    </button>
                    <button
                        type="button"
                        className="touch-btn"
                        onClick={() => setInventoryDialogOpen(true)}
                        aria-label="가방"
                    >
                        <span className="touch-btn__icon">🎒</span>
                        <span className="touch-btn__label">가방</span>
                    </button>
                    <button
                        type="button"
                        className="touch-btn"
                        onClick={() => setMapDialogOpen(true)}
                        aria-label="지도"
                    >
                        <span className="touch-btn__icon">🗺️</span>
                        <span className="touch-btn__label">지도</span>
                    </button>
                    <button
                        type="button"
                        className="touch-btn"
                        onClick={() => setMinimapDialogOpen(!minimapOpen)}
                        aria-label="미니맵"
                    >
                        <span className="touch-btn__icon">🧭</span>
                        <span className="touch-btn__label">미니맵</span>
                    </button>
                    <button
                        type="button"
                        className="touch-btn"
                        onClick={() => setControlsDialogOpen(true)}
                        aria-label="메뉴"
                    >
                        <span className="touch-btn__icon">☰</span>
                        <span className="touch-btn__label">메뉴</span>
                    </button>
                    <button
                        type="button"
                        className="touch-btn touch-btn--attack"
                        onPointerDown={(e) => {
                            e.preventDefault();
                            EventBus.emit(IN_UI_TOUCH_ATTACK);
                        }}
                        aria-label="가장 가까운 몬스터 공격"
                    >
                        <span className="touch-btn__icon">🗡️</span>
                        <span className="touch-btn__label">공격</span>
                    </button>
                </div>
            </div>

            {dialogOpen && (
                <button
                    type="button"
                    className="touch-dialog-close"
                    onClick={closeAllDialogs}
                    aria-label="창 닫기"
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
    const touchIdRef = useRef<number | null>(null);
    const [knob, setKnob] = useState({ x: 0, y: 0 });

    const updateFromClientPoint = useCallback((clientX: number, clientY: number) => {
        const base = baseRef.current;
        if (!base) {
            return;
        }
        const rect = base.getBoundingClientRect();
        if (rect.width <= 0 || rect.height <= 0) {
            return;
        }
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
    }, []);

    const release = useCallback(() => {
        setKnob({ x: 0, y: 0 });
        EventBus.emit(IN_UI_TOUCH_MOVE, { active: false, dx: 0, dy: 0 });
    }, []);

    // Touch input is handled with native Touch Events (passive: false + preventDefault).
    // iOS Safari does not reliably honour `touch-action: none` for Pointer Events and can fire
    // `pointercancel` as soon as the finger moves, killing a React pointer-driven drag; raw touch
    // listeners with preventDefault keep the gesture away from the browser. Pointer Events are
    // kept only for mouse/pen pointers.
    useEffect(() => {
        const base = baseRef.current;
        if (!base) {
            return;
        }
        const findTrackedTouch = (list: TouchList): Touch | null => {
            const id = touchIdRef.current;
            if (id === null) {
                return null;
            }
            for (let i = 0; i < list.length; i++) {
                if (list[i].identifier === id) {
                    return list[i];
                }
            }
            return null;
        };
        const handleTouchStart = (event: TouchEvent) => {
            if (touchIdRef.current !== null) {
                return; // only the first finger controls the stick
            }
            const touch = event.changedTouches[0];
            if (!touch) {
                return;
            }
            if (event.cancelable) {
                event.preventDefault();
            }
            touchIdRef.current = touch.identifier;
            updateFromClientPoint(touch.clientX, touch.clientY);
        };
        const handleTouchMove = (event: TouchEvent) => {
            if (touchIdRef.current === null) {
                return;
            }
            const touch = findTrackedTouch(event.touches) ?? findTrackedTouch(event.changedTouches);
            if (!touch) {
                return;
            }
            if (event.cancelable) {
                event.preventDefault();
            }
            updateFromClientPoint(touch.clientX, touch.clientY);
        };
        const handleTouchEnd = (event: TouchEvent) => {
            if (touchIdRef.current === null || !findTrackedTouch(event.changedTouches)) {
                return;
            }
            if (event.cancelable) {
                event.preventDefault();
            }
            touchIdRef.current = null;
            release();
        };
        const handleTouchCancel = (event: TouchEvent) => {
            if (touchIdRef.current === null || !findTrackedTouch(event.changedTouches)) {
                return;
            }
            touchIdRef.current = null;
            release();
        };
        base.addEventListener('touchstart', handleTouchStart, { passive: false });
        // Move/end on window so dragging the finger outside the stick keeps tracking it.
        window.addEventListener('touchmove', handleTouchMove, { passive: false });
        window.addEventListener('touchend', handleTouchEnd, { passive: false });
        window.addEventListener('touchcancel', handleTouchCancel, { passive: false });
        return () => {
            base.removeEventListener('touchstart', handleTouchStart);
            window.removeEventListener('touchmove', handleTouchMove);
            window.removeEventListener('touchend', handleTouchEnd);
            window.removeEventListener('touchcancel', handleTouchCancel);
            touchIdRef.current = null;
            pointerIdRef.current = null;
        };
    }, [updateFromClientPoint, release]);

    return (
        <div
            ref={baseRef}
            className="touch-joystick"
            role="application"
            aria-label="이동 조이스틱"
            onPointerDown={(e) => {
                if (e.pointerType === 'touch') {
                    return; // handled by the native touch listeners above
                }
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
                if (e.pointerType === 'touch' || pointerIdRef.current !== e.pointerId) {
                    return;
                }
                e.preventDefault();
                updateFromClientPoint(e.clientX, e.clientY);
            }}
            onPointerUp={(e) => {
                if (e.pointerType === 'touch') {
                    return;
                }
                if (pointerIdRef.current === e.pointerId) {
                    pointerIdRef.current = null;
                    release();
                }
            }}
            onPointerCancel={(e) => {
                if (e.pointerType === 'touch') {
                    return;
                }
                if (pointerIdRef.current === e.pointerId) {
                    pointerIdRef.current = null;
                    release();
                }
            }}
            onLostPointerCapture={(e) => {
                if (e.pointerType === 'touch') {
                    return;
                }
                if (pointerIdRef.current === e.pointerId) {
                    pointerIdRef.current = null;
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

import { useEffect, useState } from 'react';
import { createPortal } from 'react-dom';
import { useStore } from '@tanstack/react-store';
import { playerHudStore } from '../store/PlayerHud.store';
import '../rpg-ui.css';

/**
 * The local character's HUD: level badge, experience bar with the exact numbers, HP and MP gauges, and a level-up
 * banner.
 *
 * Every number comes from a server snapshot (`InitialState` / `PlayerProgress`) or from a level-up message, so what the
 * player sees is what the server decided. The panel sits in the bottom-left corner, out of the way of the dialog stack
 * (top-left) and the minimap (top-right), and shrinks on narrow portrait phones (390×844) and short landscape phones
 * (844×390) so the gauges never overlap or get clipped.
 */
export function PlayerHudOverlay() {
    const hud = useStore(playerHudStore, (state) => state);
    const [portalTarget, setPortalTarget] = useState<HTMLElement | undefined>(undefined);
    const [levelUpVisible, setLevelUpVisible] = useState(false);
    const [expGainVisible, setExpGainVisible] = useState(false);

    useEffect(() => {
        const updatePortalTarget = () => {
            const fullscreenElement = document.fullscreenElement;
            setPortalTarget(fullscreenElement instanceof HTMLElement ? fullscreenElement : document.body);
        };

        updatePortalTarget();
        document.addEventListener('fullscreenchange', updatePortalTarget);
        return () => document.removeEventListener('fullscreenchange', updatePortalTarget);
    }, []);

    useEffect(() => {
        if (!hud.levelUp) {
            return undefined;
        }

        setLevelUpVisible(true);
        const timer = window.setTimeout(() => setLevelUpVisible(false), 3200);
        return () => window.clearTimeout(timer);
    }, [hud.levelUp?.id]);

    useEffect(() => {
        if (!hud.expGain) {
            return undefined;
        }

        setExpGainVisible(true);
        const timer = window.setTimeout(() => setExpGainVisible(false), 1600);
        return () => window.clearTimeout(timer);
    }, [hud.expGain?.id]);

    if (!hud.hasCharacter || !portalTarget) {
        return null;
    }

    const hpRatio = hud.maxHp > 0 ? clampRatio(hud.hp / hud.maxHp) : 0;
    const mpRatio = hud.maxMp > 0 ? clampRatio(hud.mp / hud.maxMp) : 0;
    const expRatio = hud.expNext > 0 ? clampRatio(hud.exp / hud.expNext) : 1;
    const atMaxLevel = hud.expNext <= 0;

    const hudPanel = (
        <div className="player-hud" data-testid="player-hud" aria-live="off">
            <div className="player-hud-header">
                <span className="player-hud-level" data-testid="player-hud-level">
                    Lv {hud.level}
                </span>
                <span className="player-hud-stats" data-testid="player-hud-stats">
                    ATK {hud.attack} · DEF {hud.defense}
                </span>
                <span className="player-hud-adena" data-testid="player-hud-adena" title="Adena">
                    ◆ {formatNumber(hud.adena)}
                </span>
            </div>

            <div className="player-hud-exp-row">
                <div
                    className="player-hud-bar player-hud-bar-exp"
                    role="progressbar"
                    aria-label="Experience"
                    aria-valuemin={0}
                    aria-valuemax={atMaxLevel ? hud.exp : hud.expNext}
                    aria-valuenow={atMaxLevel ? hud.exp : hud.exp}
                >
                    <div className="player-hud-bar-fill" style={{ width: `${expRatio * 100}%` }} />
                </div>
                <span className="player-hud-exp-numbers" data-testid="player-hud-exp">
                    {atMaxLevel ? `${formatNumber(hud.exp)} · MAX` : `${formatNumber(hud.exp)} / ${formatNumber(hud.expNext)}`}
                </span>
            </div>

            <div className="player-hud-vitals">
                <div className="player-hud-vital">
                    <span className="player-hud-vital-label">HP</span>
                    <div className="player-hud-bar player-hud-bar-hp" role="progressbar" aria-label="Health">
                        <div className="player-hud-bar-fill" style={{ width: `${hpRatio * 100}%` }} />
                    </div>
                    <span className="player-hud-vital-numbers" data-testid="player-hud-hp">
                        {formatNumber(hud.hp)} / {formatNumber(hud.maxHp)}
                    </span>
                </div>
                <div className="player-hud-vital">
                    <span className="player-hud-vital-label">MP</span>
                    <div className="player-hud-bar player-hud-bar-mp" role="progressbar" aria-label="Mana">
                        <div className="player-hud-bar-fill" style={{ width: `${mpRatio * 100}%` }} />
                    </div>
                    <span className="player-hud-vital-numbers" data-testid="player-hud-mp">
                        {formatNumber(hud.mp)} / {formatNumber(hud.maxMp)}
                    </span>
                </div>
            </div>

            {expGainVisible && hud.expGain ? (
                <span className="player-hud-exp-gain" data-testid="player-hud-exp-gain">
                    +{formatNumber(hud.expGain.amount)} EXP
                </span>
            ) : null}
        </div>
    );

    const levelUpBanner =
        levelUpVisible && hud.levelUp ? (
            <div className="player-hud-levelup" data-testid="player-hud-levelup" role="status">
                <span className="player-hud-levelup-title">LEVEL UP!</span>
                <span className="player-hud-levelup-detail">
                    Lv {hud.levelUp.level} · HP {formatNumber(hud.maxHp)} · MP {formatNumber(hud.maxMp)} · ATK {formatNumber(hud.attack)}
                    {hud.damageReductionPercent > 0 ? ` · DMG -${hud.damageReductionPercent}%` : ''}
                </span>
            </div>
        ) : null;

    return createPortal(
        <>
            {hudPanel}
            {levelUpBanner}
        </>,
        portalTarget,
    );
}

function clampRatio(value: number): number {
    if (!Number.isFinite(value)) {
        return 0;
    }

    return Math.max(0, Math.min(1, value));
}

function formatNumber(value: number): string {
    return Math.max(0, Math.round(value)).toLocaleString('en-US');
}

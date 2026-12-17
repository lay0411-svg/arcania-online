import { Store } from '@tanstack/react-store';
import { EventBus } from '../../game/EventBus';
import {
    ADENA_UPDATED_RECEIVED,
    EXP_GAINED_RECEIVED,
    HP_UPDATED_RECEIVED,
    LEVEL_UP_RECEIVED,
    PLAYER_HUD_RESET,
    PLAYER_PROGRESS_RECEIVED,
} from '../../constants/EventNames';
import type { ExpGainedEventData, LevelUpEventData, PlayerProgressEventData } from '../../Types';

/**
 * State of the character HUD (level, experience bar, HP/MP gauges, level-up notice).
 *
 * `hasCharacter` stays false until the server sends an authoritative growth snapshot (InitialState or PlayerProgress),
 * so the login screen and the loading screen never show a stale level. Numbers here are only ever written from server
 * messages — the client never advances a level or an experience bar on its own.
 */
export interface PlayerHudState {
    hasCharacter: boolean;
    level: number;
    exp: number;
    expNext: number;
    hp: number;
    maxHp: number;
    mp: number;
    maxMp: number;
    attack: number;
    defense: number;
    damageReductionPercent: number;
    /** Adena (money) the server says this character holds (Phase 3-1). */
    adena: number;
    /** Last experience award, shown briefly next to the bar; `id` restarts the fade for repeated awards. */
    expGain: { amount: number; id: number } | null;
    /** Newest level-up notice; `id` restarts the banner so two quick levels both animate. */
    levelUp: { level: number; id: number } | null;
}

const initialState: PlayerHudState = {
    hasCharacter: false,
    level: 1,
    exp: 0,
    expNext: 0,
    hp: 0,
    maxHp: 0,
    mp: 0,
    maxMp: 0,
    attack: 0,
    defense: 0,
    damageReductionPercent: 0,
    adena: 0,
    expGain: null,
    levelUp: null,
};

export const playerHudStore = new Store<PlayerHudState>(initialState);

let nextNoticeId = 1;

/** Replaces the HUD with a full server snapshot. */
export const setPlayerProgress = (progress: PlayerProgressEventData): void => {
    playerHudStore.setState((state) => ({
        ...state,
        hasCharacter: true,
        level: progress.level,
        exp: progress.exp,
        expNext: progress.expNext,
        hp: progress.hp,
        maxHp: progress.maxHp,
        mp: progress.mp,
        maxMp: progress.maxMp,
        attack: progress.attack,
        defense: progress.defense,
        damageReductionPercent: progress.damageReductionPercent,
    }));
};

/** Updates only the vitals, so a hit redraws the gauges without touching level or experience. */
export const setPlayerVitals = (hp: number, maxHp: number, mp?: number, maxMp?: number): void => {
    playerHudStore.setState((state) => ({
        ...state,
        hasCharacter: true,
        hp,
        maxHp,
        mp: mp ?? state.mp,
        maxMp: maxMp ?? state.maxMp,
    }));
};

/** Replaces the displayed balance with the server's authoritative adena. */
export const setPlayerAdena = (adena: number): void => {
    const safe = Number.isFinite(adena) ? Math.max(0, Math.trunc(adena)) : 0;
    playerHudStore.setState((state) => ({ ...state, adena: safe }));
};

/** Clears the HUD when the session ends, so a reconnect never shows the previous character's numbers. */
export const resetPlayerHud = (): void => {
    playerHudStore.setState(() => ({ ...initialState }));
};

EventBus.on(PLAYER_PROGRESS_RECEIVED, (progress: PlayerProgressEventData) => {
    setPlayerProgress(progress);
});

EventBus.on(HP_UPDATED_RECEIVED, (data: { hp: number; maxHp: number; mp?: number; maxMp?: number }) => {
    setPlayerVitals(data.hp, data.maxHp, data.mp, data.maxMp);
});

EventBus.on(EXP_GAINED_RECEIVED, (data: ExpGainedEventData) => {
    playerHudStore.setState((state) => ({
        ...state,
        // The bar follows the authoritative totals from the snapshot; the award itself is only a caption.
        expGain: data.amount > 0 ? { amount: data.amount, id: nextNoticeId++ } : null,
    }));
});

EventBus.on(LEVEL_UP_RECEIVED, (data: LevelUpEventData) => {
    playerHudStore.setState((state) => ({
        ...state,
        level: data.level,
        maxHp: data.maxHp,
        maxMp: data.maxMp,
        attack: data.attack,
        defense: data.defense,
        damageReductionPercent: data.damageReductionPercent,
        levelUp: { level: data.level, id: nextNoticeId++ },
    }));
});

EventBus.on(ADENA_UPDATED_RECEIVED, (data: { adena: number }) => {
    setPlayerAdena(data.adena);
});

EventBus.on(PLAYER_HUD_RESET, () => {
    resetPlayerHud();
});

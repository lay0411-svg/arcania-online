import type Phaser from 'phaser';
import { HBSpriteFile, SpriteType } from '../game/assets/HBSprite';

/**
 * Effect sprites that are deferred on low-memory (mobile) devices and fetched on demand.
 *
 * Sprites used by long-lived / referenced effects (casting circle, fire wall, poison cloud,
 * spike field, meteor, storm bringer) stay in the initial load so their Effect instances can
 * be created synchronously. The large, transient spell effects below are loaded when first
 * requested, keeping roughly 60 MB of RGBA texture memory out of the iPhone startup/map-load peak.
 */
export const DEFERRED_EFFECT_SPRITES: ReadonlySet<string> = new Set([
    'yseffect3', // ~42 MB RGBA (Abaddon effects)
    'yseffect4',
    'effect6',
    'effect7',
    'effect8',
    'effect9',
    'effect12',
]);

export function isDeferredEffectSprite(spriteName: string): boolean {
    return DEFERRED_EFFECT_SPRITES.has(spriteName);
}

type EffectAssetState = {
    loaded: Set<string>;
    inFlight: Map<string, Promise<void>>;
};

const stateByGame = new WeakMap<Phaser.Game, EffectAssetState>();

function getState(game: Phaser.Game): EffectAssetState {
    let state = stateByGame.get(game);
    if (!state) {
        state = { loaded: new Set(), inFlight: new Map() };
        stateByGame.set(game, state);
    }
    return state;
}

/** True when every sprite sheet of this effect sprite has finished loading. */
export function isEffectSpriteReady(scene: Phaser.Scene, spriteName: string): boolean {
    const state = stateByGame.get(scene.game);
    if (!state) {
        // Never deferred here — treat existing texture as ready (desktop / initial load path).
        return true;
    }
    if (state.loaded.has(spriteName)) {
        return true;
    }
    return false;
}

/**
 * Fetches and registers an effect `.spr` on demand (deduplicated per game).
 * Resolves once all sprite sheets are registered in Phaser's texture manager.
 */
export function ensureEffectSpriteLoaded(scene: Phaser.Scene, spriteName: string): Promise<void> {
    const state = getState(scene.game);
    const existing = state.inFlight.get(spriteName);
    if (existing) {
        return existing;
    }

    const textureKeyPrefix = `sprite-${spriteName}-`;
    if (state.loaded.has(spriteName) && scene.textures.exists(`${textureKeyPrefix}0`)) {
        return Promise.resolve();
    }

    const promise = (async () => {
        const url = `assets/sprites/${spriteName}.spr`;
        console.log(`[EffectAssets] Loading deferred effect sprite on demand: ${spriteName}`);
        const response = await fetch(url);
        if (!response.ok) {
            throw new Error(`Failed to fetch effect sprite ${url}: ${response.status} ${response.statusText}`);
        }
        const buffer = await response.arrayBuffer();
        const cacheKey = `sprite-${spriteName}`;
        scene.cache.binary.add(cacheKey, buffer);
        const hbFile = new HBSpriteFile(cacheKey, SpriteType.Effect, false);
        await hbFile.load(scene);
        state.loaded.add(spriteName);
        console.log(`[EffectAssets] Loaded deferred effect sprite: ${spriteName}`);
    })()
        .catch((error) => {
            state.inFlight.delete(spriteName);
            console.warn(`[EffectAssets] Failed to load deferred effect sprite ${spriteName}:`, error);
            throw error;
        });

    // Swallow unhandled rejection for fire-and-forget callers.
    promise.catch(() => undefined);
    state.inFlight.set(spriteName, promise);
    return promise;
}

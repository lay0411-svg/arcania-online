import { Store } from '@tanstack/react-store';
import { EventBus } from '../../game/EventBus';
import { OUT_SPRITE_FRAME_EXTRACTED } from '../../constants/EventNames';
import { CURSOR_POINTER } from '../../constants/SpriteKeys';

interface AppState {
    spriteFrameMap: Map<string, string>;
    cursorSpriteKey: string;
}

const initialState: AppState = {
    spriteFrameMap: new Map(),
    cursorSpriteKey: CURSOR_POINTER,
};

export const appStore = new Store<AppState>(initialState);

export const setSpriteFrame = (key: string, dataUrl: string) => {
    appStore.setState((state) => ({
        ...state,
        spriteFrameMap: new Map(state.spriteFrameMap).set(key, dataUrl),
    }));
};

export const setCursorSpriteKey = (key: string) => {
    appStore.setState((state) => ({ ...state, cursorSpriteKey: key }));
};

// Listen to sprite frame extraction events from Phaser via EventBus.
// Extraction emits hundreds of frames synchronously per sprite; queue them and flush once per
// frame so React does not copy the whole Map and re-render hundreds of times during loading.
let pendingSpriteFrames: Array<[string, string]> = [];
let spriteFrameFlushScheduled = false;

const flushSpriteFrames = () => {
    spriteFrameFlushScheduled = false;
    if (pendingSpriteFrames.length === 0) {
        return;
    }
    const batch = pendingSpriteFrames;
    pendingSpriteFrames = [];
    appStore.setState((state) => {
        const nextMap = new Map(state.spriteFrameMap);
        for (const [key, dataUrl] of batch) {
            nextMap.set(key, dataUrl);
        }
        return { ...state, spriteFrameMap: nextMap };
    });
};

EventBus.on(OUT_SPRITE_FRAME_EXTRACTED, (key: string, dataUrl: string) => {
    pendingSpriteFrames.push([key, dataUrl]);
    if (spriteFrameFlushScheduled) {
        return;
    }
    spriteFrameFlushScheduled = true;
    if (typeof window !== 'undefined' && typeof window.requestAnimationFrame === 'function') {
        window.requestAnimationFrame(flushSpriteFrames);
    } else {
        setTimeout(flushSpriteFrames, 0);
    }
});

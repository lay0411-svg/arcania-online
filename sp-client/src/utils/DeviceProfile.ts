/**
 * Device capability helpers used to pick a mobile-safe render/memory profile.
 *
 * iOS Safari has tight WebGL texture memory budgets and can terminate a tab
 * ("a problem repeatedly occurred") when a page allocates hundreds of MB of
 * textures. These helpers identify phones/tablets and cap the heaviest values
 * (texture atlas size, canvas backing DPR) so the client stays within budget.
 */

/** Maximum texture dimension we allow on mobile GPUs (classic iOS WebGL limit is 4096px). */
export const MOBILE_MAX_TEXTURE_SIZE = 4096;

/** Overlay canvas backing-store DPR cap (device pixel ratio 3 on iPhones is wasteful for a sparse overlay). */
export const MOBILE_MAX_OVERLAY_DPR = 1.5;
export const DESKTOP_MAX_OVERLAY_DPR = 2;

/** Atlas page size used when packing used map object frames on mobile. */
export const MOBILE_MAP_ATLAS_PAGE_SIZE = 2048;

export function isIOSDevice(): boolean {
    if (typeof navigator === 'undefined') {
        return false;
    }
    const ua = navigator.userAgent || '';
    const platform = navigator.platform || '';
    const iOSUa = /iPad|iPhone|iPod/.test(ua);
    // iPadOS 13+ reports a desktop Mac user agent but has touch points.
    const iPadDesktopUa = platform === 'MacIntel' && (navigator.maxTouchPoints ?? 0) > 1;
    return iOSUa || iPadDesktopUa;
}

export function isAndroidDevice(): boolean {
    if (typeof navigator === 'undefined') {
        return false;
    }
    return /Android/i.test(navigator.userAgent || '');
}

export function isTouchDevice(): boolean {
    if (typeof window === 'undefined') {
        return false;
    }
    const maxTouchPoints = navigator.maxTouchPoints ?? 0;
    const coarse = typeof window.matchMedia === 'function' && window.matchMedia('(pointer: coarse)').matches;
    return maxTouchPoints > 0 || 'ontouchstart' in window || coarse;
}

export function isMobileDevice(): boolean {
    if (typeof window === 'undefined') {
        return false;
    }
    if (isIOSDevice() || isAndroidDevice()) {
        return true;
    }
    // Other touch phones/tablets: coarse pointer on a small viewport.
    const coarse = typeof window.matchMedia === 'function' && window.matchMedia('(pointer: coarse)').matches;
    const smallViewport = Math.min(window.innerWidth || 0, window.innerHeight || 0) <= 820;
    return coarse && smallViewport;
}

/**
 * True when the client should avoid loading every sprite/tile texture eagerly.
 * Currently all iOS/Android phones and tablets plus explicit low-memory devices.
 */
export function isLowMemoryProfile(): boolean {
    if (isMobileDevice()) {
        return true;
    }
    const deviceMemory = (navigator as Navigator & { deviceMemory?: number }).deviceMemory;
    return typeof deviceMemory === 'number' && deviceMemory > 0 && deviceMemory <= 2;
}

export function getOverlayDpr(): number {
    const dpr = (typeof window !== 'undefined' && window.devicePixelRatio) || 1;
    const cap = isMobileDevice() ? MOBILE_MAX_OVERLAY_DPR : DESKTOP_MAX_OVERLAY_DPR;
    return Math.max(1, Math.min(dpr, cap));
}

let cachedTextureSizeLimit: number | undefined;

/**
 * Maximum allowed texture width/height for this device. Queries WebGL MAX_TEXTURE_SIZE once
 * and caps it to 4096 on mobile so oversized .spr sheets are downscaled before upload.
 */
export function getTextureSizeLimit(): number {
    if (cachedTextureSizeLimit !== undefined) {
        return cachedTextureSizeLimit;
    }

    let glLimit = 4096;
    try {
        const canvas = document.createElement('canvas');
        const gl = (canvas.getContext('webgl2') ||
            canvas.getContext('webgl') ||
            canvas.getContext('experimental-webgl')) as WebGLRenderingContext | null;
        if (gl) {
            const max = gl.getParameter(gl.MAX_TEXTURE_SIZE);
            if (typeof max === 'number' && max > 0) {
                glLimit = max;
            }
            const loseContext = gl.getExtension('WEBGL_lose_context');
            loseContext?.loseContext();
        }
    } catch (error) {
        console.warn('[DeviceProfile] Failed to query MAX_TEXTURE_SIZE, using 4096 fallback:', error);
    }

    if (isMobileDevice()) {
        cachedTextureSizeLimit = Math.min(glLimit, MOBILE_MAX_TEXTURE_SIZE);
    } else {
        cachedTextureSizeLimit = glLimit;
    }
    return cachedTextureSizeLimit;
}

/** Test-only hook to re-read the texture limit (e.g. if the WebGL context changed). */
export function resetTextureSizeLimitCache(): void {
    cachedTextureSizeLimit = undefined;
}

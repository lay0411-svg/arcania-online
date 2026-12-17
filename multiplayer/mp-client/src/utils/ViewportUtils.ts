/**
 * Viewport helpers for the Phase 2-4 mobile layout.
 *
 * A "mobile" viewport is anything at or below 768 CSS pixels wide (portrait phones, small tablets) or any coarse-pointer
 * device (touch phones in landscape such as 844×390, where width alone would not match). Desktop mouse viewports never
 * match, so the PC layout and its right-click controls stay exactly as before.
 */

/** Media query that selects the mobile icon-bar layout and the fitted game canvas. */
export const MOBILE_VIEWPORT_MEDIA_QUERY = '(max-width: 768px), (pointer: coarse)';

/** True when the current viewport should use the mobile controls. */
export function isMobileViewport(): boolean {
    if (typeof window === 'undefined' || typeof window.matchMedia !== 'function') {
        return false;
    }

    return window.matchMedia(MOBILE_VIEWPORT_MEDIA_QUERY).matches;
}

/**
 * Subscribes to mobile/desktop switches (resize, orientation change, pointer type change). Calls the listener
 * immediately with the current value and returns an unsubscribe function.
 */
export function subscribeMobileViewport(listener: (isMobile: boolean) => void): () => void {
    if (typeof window === 'undefined' || typeof window.matchMedia !== 'function') {
        listener(false);
        return () => undefined;
    }

    const mediaQuery = window.matchMedia(MOBILE_VIEWPORT_MEDIA_QUERY);
    const handleChange = () => listener(mediaQuery.matches);
    handleChange();
    mediaQuery.addEventListener?.('change', handleChange);
    window.addEventListener('resize', handleChange);
    window.addEventListener('orientationchange', handleChange);
    return () => {
        mediaQuery.removeEventListener?.('change', handleChange);
        window.removeEventListener('resize', handleChange);
        window.removeEventListener('orientationchange', handleChange);
    };
}

/**
 * Scale that fits the 1024×576 game canvas completely inside the viewport without cropping (letterbox). Used as the
 * canvas CSS size on mobile in both portrait (390×844 → a centered 390×219 band) and landscape (844×390 → 693×390).
 */
export function computeContainScale(
    viewportWidth: number,
    viewportHeight: number,
    baseWidth: number,
    baseHeight: number,
): number {
    if (!Number.isFinite(viewportWidth) || !Number.isFinite(viewportHeight) || viewportWidth <= 0 || viewportHeight <= 0) {
        return 1;
    }

    if (baseWidth <= 0 || baseHeight <= 0) {
        return 1;
    }

    return Math.max(0.1, Math.min(2, Math.min(viewportWidth / baseWidth, viewportHeight / baseHeight)));
}

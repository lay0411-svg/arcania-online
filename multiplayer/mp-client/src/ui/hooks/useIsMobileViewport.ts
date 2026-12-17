import { useEffect, useState } from 'react';
import { isMobileViewport, subscribeMobileViewport } from '../../utils/ViewportUtils';

/** Reactive `isMobileViewport()`: updates on resize/orientation change and keeps the `mobile-ui` root class in sync. */
export function useIsMobileViewport(): boolean {
    const [isMobile, setIsMobile] = useState<boolean>(() => isMobileViewport());

    useEffect(() => {
        const unsubscribe = subscribeMobileViewport((mobile) => {
            document.documentElement.classList.toggle('mobile-ui', mobile);
            setIsMobile(mobile);
        });
        return unsubscribe;
    }, []);

    return isMobile;
}

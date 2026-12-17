import React from 'react';
import ReactDOM from 'react-dom/client';
import App from './App.tsx';

// Mobile/iOS Safari: block pinch-zoom, double-tap zoom and rubber-band page scrolling while
// still allowing scrolling inside dialog content areas.
function installMobileTouchGuards(): void {
    const isScrollableTarget = (target: EventTarget | null): boolean => {
        if (!(target instanceof Element)) {
            return false;
        }
        return !!target.closest('.draggable-dialog-content, .about-dialog-scroll, input[type="range"], select');
    };

    document.addEventListener('gesturestart', (event) => event.preventDefault(), { passive: false });
    document.addEventListener('gesturechange', (event) => event.preventDefault(), { passive: false });
    document.addEventListener('gestureend', (event) => event.preventDefault(), { passive: false });
    document.addEventListener('dblclick', (event) => event.preventDefault(), { passive: false });
    document.addEventListener(
        'touchmove',
        (event) => {
            if (event.touches.length > 1) {
                event.preventDefault();
                return;
            }
            if (!isScrollableTarget(event.target)) {
                event.preventDefault();
            }
        },
        { passive: false }
    );
}

installMobileTouchGuards();

ReactDOM.createRoot(document.getElementById('root')!).render(
    <React.StrictMode>
        <App />
    </React.StrictMode>,
)

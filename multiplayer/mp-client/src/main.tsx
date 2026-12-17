import React from 'react';
import ReactDOM from 'react-dom/client';
import App from './App.tsx';
import { isMobileViewport } from './utils/ViewportUtils';

// Set before the first paint so the mobile icon-bar layout and fitted canvas apply without a desktop flash.
if (typeof document !== 'undefined') {
    document.documentElement.classList.toggle('mobile-ui', isMobileViewport());
}

ReactDOM.createRoot(document.getElementById('root')!).render(
    <React.StrictMode>
        <App />
    </React.StrictMode>,
)

import { forwardRef, useEffect, useLayoutEffect, useRef, useState } from 'react';
import StartGame from './game/main';
import { EventBus } from './game/EventBus';
import { CURRENT_SCENE_READY } from './constants/EventNames';
import { NativeOverlayCanvas } from './ui/overlays/NativeOverlayCanvas';
import { applyGameWindowSizePercent } from './utils/RendererUtils';
import { getGameWindowSizePercent } from './ui/store/CameraDialog.store';

export interface IRefPhaserGame
{
    game: Phaser.Game | null;
    scene: Phaser.Scene | null;
}

interface IProps
{
    currentActiveScene?: (scene_instance: Phaser.Scene) => void
}

export const PhaserGame = forwardRef<IRefPhaserGame, IProps>(function PhaserGame({ currentActiveScene }, ref)
{
    const game = useRef<Phaser.Game | null>(null);
    const [contextLost, setContextLost] = useState(false);
    const [rendererError, setRendererError] = useState<string | undefined>(undefined);

    useLayoutEffect(() =>
    {
        let canvas: HTMLCanvasElement | undefined;
        const handleContextLost = (event: Event) =>
        {
            // Prevent default so the browser may restore the context; show a recovery notice.
            event.preventDefault();
            console.warn('[PhaserGame] WebGL context lost (GPU memory pressure / app backgrounded)');
            setContextLost(true);
        };
        const handleContextRestored = () =>
        {
            // Textures were uploaded from closed ImageBitmaps, so re-create textures cleanly.
            console.warn('[PhaserGame] WebGL context restored - reloading page');
            window.location.reload();
        };

        if (game.current === null)
        {
            try
            {
                game.current = StartGame("game-container");
                applyGameWindowSizePercent(getGameWindowSizePercent(), game.current);

                canvas = game.current.canvas;
                canvas.addEventListener('webglcontextlost', handleContextLost, false);
                canvas.addEventListener('webglcontextrestored', handleContextRestored, false);
                setRendererError(undefined);
                setContextLost(false);

                if (typeof ref === 'function')
                {
                    ref({ game: game.current, scene: null });
                } else if (ref)
                {
                    ref.current = { game: game.current, scene: null };
                }
            }
            catch (error)
            {
                console.error('[PhaserGame] Failed to start Phaser (WebGL unavailable):', error);
                setRendererError(error instanceof Error ? error.message : String(error));
            }
        }

        return () =>
        {
            if (canvas)
            {
                canvas.removeEventListener('webglcontextlost', handleContextLost, false);
                canvas.removeEventListener('webglcontextrestored', handleContextRestored, false);
            }
            if (game.current)
            {
                game.current.destroy(true);
                if (game.current !== null)
                {
                    game.current = null;
                }
            }
        }
    }, [ref]);

    // Handle window focus/blur to mute/unmute audio when browser window becomes inactive
    useEffect(() => {
        let savedVolume = 1.0;
        let fadeInterval: number | undefined;
        let fadeTimeout: number | undefined;

        const handleWindowBlur = () => {
            if (!game.current) {
                return;
            }
            
            console.log('[PhaserGame] Browser window lost focus, muting all audio');
            // Clear any pending fade operations
            if (fadeInterval !== undefined) {
                clearInterval(fadeInterval);
                fadeInterval = undefined;
            }
            if (fadeTimeout !== undefined) {
                clearTimeout(fadeTimeout);
                fadeTimeout = undefined;
            }
            
            // Save current volume and mute immediately
            savedVolume = game.current.sound.volume;
            game.current.sound.volume = 0;
        };

        const handleWindowFocus = () => {
            if (!game.current) {
                return;
            }
            
            console.log('[PhaserGame] Browser window gained focus, will fade in audio after 1 second');
            
            // Wait 1 second before starting fade-in
            fadeTimeout = window.setTimeout(() => {
                if (!game.current) {
                    return;
                }
                
                console.log('[PhaserGame] Starting audio fade-in');
                // Ensure volume starts at 0
                game.current.sound.volume = 0;
                
                // Gradually fade in over 300ms (30 steps of 10ms each)
                const steps = 30;
                const stepDuration = 10;
                let currentStep = 0;
                
                fadeInterval = window.setInterval(() => {
                    currentStep++;
                    if (game.current && currentStep <= steps) {
                        const progress = currentStep / steps;
                        game.current.sound.volume = savedVolume * progress;
                    }
                    
                    if (currentStep >= steps) {
                        if (fadeInterval !== undefined) {
                            clearInterval(fadeInterval);
                            fadeInterval = undefined;
                        }
                        console.log('[PhaserGame] Audio fade-in complete');
                    }
                }, stepDuration);
                
                fadeTimeout = undefined;
            }, 1000);
        };

        // Listen for window focus/blur events (detects when entire browser window becomes inactive)
        window.addEventListener('blur', handleWindowBlur);
        window.addEventListener('focus', handleWindowFocus);
        console.log('[PhaserGame] Window focus/blur listeners set up');

        return () => {
            window.removeEventListener('blur', handleWindowBlur);
            window.removeEventListener('focus', handleWindowFocus);
            if (fadeInterval !== undefined) {
                clearInterval(fadeInterval);
            }
            if (fadeTimeout !== undefined) {
                clearTimeout(fadeTimeout);
            }
            console.log('[PhaserGame] Window focus/blur listeners removed');
        };
    }, []);

    useEffect(() =>
    {
        EventBus.on(CURRENT_SCENE_READY, (scene_instance: Phaser.Scene) =>
        {
            if (currentActiveScene && typeof currentActiveScene === 'function')
            {

                currentActiveScene(scene_instance);

            }

            if (typeof ref === 'function')
            {
                ref({ game: game.current, scene: scene_instance });
            } else if (ref)
            {
                ref.current = { game: game.current, scene: scene_instance };
            }
            
        });
        return () =>
        {
            EventBus.off(CURRENT_SCENE_READY);
        }
    }, [currentActiveScene, ref]);

    return (
        <div id="game-wrapper">
            <div id="game-container"></div>
            <NativeOverlayCanvas gameRef={game} />
            {contextLost && (
                <div className="renderer-fallback" role="alert">
                    <p>Graphics context was lost while the phone was busy.</p>
                    <button type="button" className="button" onClick={() => window.location.reload()}>
                        Reload game
                    </button>
                </div>
            )}
            {rendererError && (
                <div className="renderer-fallback" role="alert">
                    <p>WebGL could not be started on this browser.</p>
                    <p className="renderer-fallback__detail">{rendererError}</p>
                </div>
            )}
        </div>
    );

});

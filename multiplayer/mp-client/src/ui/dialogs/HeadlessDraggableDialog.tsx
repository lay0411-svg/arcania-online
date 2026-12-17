import { CSSProperties, useEffect, useState, useRef, useCallback, ReactNode } from 'react';
import { createPortal } from 'react-dom';
import { useDraggable } from '@dnd-kit/core';
import { CSS } from '@dnd-kit/utilities';
import { useFullscreenPortalTarget } from '../hooks/utils';
import { useIsMobileViewport } from '../hooks/useIsMobileViewport';

export interface BaseDraggableDialogProps {
    children: ReactNode;
    position: { x: number; y: number };
    id?: string;
    onContextMenu?: (e: React.MouseEvent) => void;
    disableDrag?: boolean;
    zIndex?: number;
    onBringToFront?: () => void;
    className?: string;
    cursor?: string;
    renderHeader?: (listeners: any, attributes: any, isDragging: boolean) => ReactNode;
}

export function BaseDraggableDialog({ 
    children, 
    position, 
    id = 'draggable-dialog', 
    onContextMenu, 
    disableDrag = false, 
    zIndex = 10000, 
    onBringToFront,
    className = 'draggable-dialog',
    cursor: customCursor,
    renderHeader
}: BaseDraggableDialogProps) {
    const portalTarget = useFullscreenPortalTarget();
    const dialogRef = useRef<HTMLDivElement | null>(null);
    const [maxHeight, setMaxHeight] = useState<number | undefined>(undefined);
    const isMobile = useIsMobileViewport();
    
    const { attributes, listeners, setNodeRef, transform, isDragging } = useDraggable({
        id,
        disabled: isMobile,
    });
    
    // Combine refs
    const setRefs = useCallback((node: HTMLDivElement | null) => {
        dialogRef.current = node;
        setNodeRef(node);
    }, [setNodeRef]);

    // Calculate max height based on viewport (desktop only; on mobile the bottom-sheet CSS owns the size)
    useEffect(() => {
        if (isMobile) {
            setMaxHeight(undefined);
            return undefined;
        }
        const calculateMaxHeight = () => {
            const viewportHeight = window.innerHeight;
            // Account for transform if dialog is being dragged
            const currentTop = transform ? position.y + transform.y : position.y;
            const padding = 20; // Padding from viewport edges
            const calculatedMaxHeight = viewportHeight - currentTop - padding;
            setMaxHeight(Math.max(200, calculatedMaxHeight)); // Minimum height of 200px
        };

        calculateMaxHeight();
        window.addEventListener('resize', calculateMaxHeight);
        return () => {
            window.removeEventListener('resize', calculateMaxHeight);
        };
    }, [position.y, transform, isMobile]);

    const defaultCursor = isDragging ? 'grabbing' : (disableDrag ? 'default' : 'grab');
    const cursor = customCursor ?? defaultCursor;

    // On mobile dialogs become bottom sheets anchored by CSS (`.mobile-sheet`), so the desktop fixed coordinates and
    // drag transform are not applied inline. Desktop keeps the exact draggable coordinates as before.
    const style: CSSProperties = isMobile
        ? {
            position: 'fixed',
            zIndex: zIndex,
            cursor: cursor,
            display: 'flex',
            flexDirection: 'column',
        }
        : {
            position: 'fixed',
            left: `${position.x}px`,
            top: `${position.y}px`,
            transform: transform ? CSS.Translate.toString(transform) : undefined,
            zIndex: zIndex,
            cursor: cursor,
            maxHeight: maxHeight ? `${maxHeight}px` : undefined,
            display: 'flex',
            flexDirection: 'column',
        };

    // If renderHeader is provided, drag listeners go on header only, not on main div
    // Otherwise, drag listeners go on main div (for headless dialogs)
    const shouldApplyDragToMainDiv = !renderHeader && !disableDrag && !isMobile;
    const dragListeners = shouldApplyDragToMainDiv ? listeners : {};
    const dragAttributes = shouldApplyDragToMainDiv ? attributes : {};

    const dialog = (
        <div
            ref={setRefs}
            style={style}
            className={`${className}${isMobile ? ' mobile-sheet' : ''}`}
            data-dialog-id={id}
            data-dialog-width={dialogRef.current?.offsetWidth}
            data-dialog-height={dialogRef.current?.offsetHeight}
            onContextMenu={onContextMenu}
            onMouseDown={onBringToFront}
            {...dragListeners}
            {...dragAttributes}
        >
            {renderHeader && renderHeader(listeners, attributes, isDragging)}
            {isMobile && onContextMenu && (
                <button
                    type="button"
                    className="mobile-sheet-close"
                    aria-label="Close dialog"
                    data-testid="mobile-sheet-close"
                    onPointerDown={(e) => e.stopPropagation()}
                    onClick={(e) => {
                        e.stopPropagation();
                        // Dialogs already close on right-click; on a touch screen the visible ✕ replays that same
                        // context-menu close path so every dialog closes the same way.
                        dialogRef.current?.dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true }));
                    }}
                >
                    ✕
                </button>
            )}
            <div className="draggable-dialog-content">
                {children}
            </div>
        </div>
    );

    return portalTarget ? createPortal(dialog, portalTarget) : null;
}

interface HeadlessDraggableDialogProps {
    children: ReactNode;
    position: { x: number; y: number };
    id?: string;
    onContextMenu?: (e: React.MouseEvent) => void;
    disableDrag?: boolean;
    zIndex?: number;
    onBringToFront?: () => void;
}

export function HeadlessDraggableDialog(props: HeadlessDraggableDialogProps) {
    return (
        <BaseDraggableDialog
            {...props}
            id={props.id ?? 'headless-draggable-dialog'}
            className="draggable-dialog headless-draggable-dialog"
        />
    );
}

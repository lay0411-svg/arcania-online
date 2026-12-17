import { useStore } from '@tanstack/react-store';
import { DraggableDialog } from './DraggableDialog';
import { RpgButton } from '../components/RpgButton';
import { castDialogStore, setSelectedSpellId, castSpell, setCastDialogOpen } from '../store/CastDialog.store';
import { playerHudStore } from '../store/PlayerHud.store';

interface CastDialogProps {
    position: { x: number; y: number };
    zIndex?: number;
    onBringToFront?: () => void;
}

export function CastDialog({
    position,
    zIndex,
    onBringToFront,
}: CastDialogProps) {
    const spells = useStore(castDialogStore, (state) => state.spells);
    const selectedSpellId = useStore(castDialogStore, (state) => state.selectedSpellId);
    // MP shown here is the server's last snapshot (InitialState / HpUpdated / PlayerProgress), never a local estimate.
    const mp = useStore(playerHudStore, (state) => state.mp);
    const maxMp = useStore(playerHudStore, (state) => state.maxMp);

    const selectedSpell = spells.find((spell) => spell.id === selectedSpellId);
    const mpCost = selectedSpell?.mpCost ?? 0;
    const notEnoughMp = mpCost > 0 && maxMp > 0 && mp < mpCost;

    const handleCast = () => {
        castSpell();
    };

    return (
        <DraggableDialog
            title="Cast Spell"
            position={position}
            id="cast-dialog"
            zIndex={zIndex}
            onBringToFront={onBringToFront}
            onContextMenu={(e) => {
                e.preventDefault();
                setCastDialogOpen(false);
            }}
        >
            <div style={{ display: 'flex', flexDirection: 'column', minHeight: 100 }}>
                <div style={{ marginBottom: '8px' }}>
                    <div className="rpg-section-title" style={{ marginBottom: '3px' }}>Spell</div>
                    <select
                        id="spell-select"
                        className="rpg-select"
                        value={selectedSpellId ?? ''}
                        onChange={(e) => setSelectedSpellId(Number(e.target.value))}
                        style={{ width: '100%' }}
                        disabled={spells.length === 0}
                    >
                        {spells.length === 0 ? (
                            <option value="">No spells available</option>
                        ) : spells.map((spell) => (
                            <option key={spell.id} value={spell.id}>
                                {spell.mpCost ? `${spell.name} (${spell.mpCost} MP)` : spell.name}
                            </option>
                        ))}
                    </select>
                </div>
                <div className="cast-dialog-mp" data-testid="cast-dialog-mp">
                    <span className="rpg-stat-label">MP:</span>
                    <span
                        className="rpg-stat-value"
                        data-testid="cast-dialog-mp-value"
                        style={{ color: notEnoughMp ? '#df5d2c' : undefined }}
                    >
                        {mpCost > 0 ? `${mpCost} / ${mp} of ${maxMp}` : `${mp} / ${maxMp}`}
                    </span>
                </div>
                {notEnoughMp && (
                    <div className="cast-dialog-warning" data-testid="cast-dialog-not-enough-mp">
                        Not enough MP for this spell.
                    </div>
                )}
                <div style={{ display: 'flex', justifyContent: 'center', marginTop: '8px', flexDirection: 'column', gap: '8px' }}>
                    <RpgButton
                        onClick={handleCast}
                        disabled={spells.length === 0 || selectedSpellId === undefined || notEnoughMp}
                        style={{
                            padding: '8px 24px',
                            fontSize: '14px',
                            minWidth: '100px',
                        }}
                    >
                        Cast
                    </RpgButton>
                </div>
            </div>
        </DraggableDialog>
    );
}

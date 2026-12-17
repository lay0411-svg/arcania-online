import { useStore } from '@tanstack/react-store';
import { DraggableDialog } from './DraggableDialog';
import { RpgButton } from '../components/RpgButton';
import {
    npcDialogStore,
    setSelectedNPC,
    setSelectedDirection,
    summonNPC,
    setNPCDialogOpen,
} from '../store/NPCDialog.store';
import { getAllNPCOptions } from '../../constants/NPCs';
import { Direction, toDirection } from '../../utils/CoordinateUtils';
import { EventBus } from '../../game/EventBus';
import { IN_UI_KILL_ALL_NPCS } from '../../constants/EventNames';

interface NPCDialogProps {
    position: { x: number; y: number };
    zIndex?: number;
    onBringToFront?: () => void;
}

const NPC_OPTIONS = getAllNPCOptions().sort((a, b) => a.label.localeCompare(b.label));

const DIRECTION_OPTIONS = [
    { label: '북', value: Direction.North },
    { label: '북동', value: Direction.NorthEast },
    { label: '동', value: Direction.East },
    { label: '남동', value: Direction.SouthEast },
    { label: '남', value: Direction.South },
    { label: '남서', value: Direction.SouthWest },
    { label: '서', value: Direction.West },
    { label: '북서', value: Direction.NorthWest },
];

export function NPCDialog({
    position,
    zIndex,
    onBringToFront,
}: NPCDialogProps) {
    const selectedNPC = useStore(npcDialogStore, (state) => state.selectedNPC);
    const selectedDirection = useStore(npcDialogStore, (state) => state.selectedDirection);

    const handleSummon = () => {
        summonNPC();
    };

    const handleKillAll = () => {
        EventBus.emit(IN_UI_KILL_ALL_NPCS);
    };

    return (
        <DraggableDialog
            title="NPC 소환"
            position={position}
            id="npc-dialog"
            zIndex={zIndex}
            onBringToFront={onBringToFront}
            onContextMenu={(e) => {
                e.preventDefault();
                setNPCDialogOpen(false);
            }}
        >
            <div style={{ display: 'flex', flexDirection: 'column', minHeight: 220, flex: 1 }}>
                <div style={{ display: 'flex', flexDirection: 'column', flex: 1, minHeight: 0 }}>
                    <div style={{ marginBottom: '3px' }}>
                        <div className="rpg-section-title" style={{ marginBottom: '3px' }}>
                            NPC
                        </div>
                        <select
                            id="npc-select"
                            className="rpg-select"
                            value={selectedNPC}
                            onChange={(e) => setSelectedNPC(e.target.value)}
                            style={{ width: '100%' }}
                        >
                            {NPC_OPTIONS.map((option) => (
                                <option key={option.value} value={option.value}>
                                    {option.label}
                                </option>
                            ))}
                        </select>
                    </div>
                    <div style={{ marginBottom: '3px' }}>
                        <div className="rpg-section-title" style={{ marginBottom: '3px' }}>
                            방향
                        </div>
                        <select
                            id="npc-direction-select"
                            className="rpg-select"
                            value={selectedDirection}
                            onChange={(e) => setSelectedDirection(toDirection(Number(e.target.value)))}
                            style={{ width: '100%' }}
                        >
                            {DIRECTION_OPTIONS.map((option) => (
                                <option key={option.value} value={option.value}>
                                    {option.label}
                                </option>
                            ))}
                        </select>
                    </div>
                </div>
                <div
                    style={{
                        display: 'flex',
                        justifyContent: 'center',
                        gap: '12px',
                        marginTop: '12px',
                        flexShrink: 0,
                    }}
                >
                    <RpgButton
                        onClick={handleSummon}
                        style={{
                            padding: '8px 24px',
                            fontSize: '14px',
                            minWidth: '100px',
                        }}
                    >
                        소환
                    </RpgButton>
                    <RpgButton
                        onClick={handleKillAll}
                        style={{
                            padding: '8px 24px',
                            fontSize: '14px',
                            minWidth: '100px',
                        }}
                    >
                        모두 제거
                    </RpgButton>
                </div>
            </div>
        </DraggableDialog>
    );
}

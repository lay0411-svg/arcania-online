import { useStore } from '@tanstack/react-store';
import { DraggableDialog } from './DraggableDialog';
import { RpgButton } from '../components/RpgButton';
import { EventBus } from '../../game/EventBus';
import type { IRefPhaserGame } from '../../PhaserGame';
import { IN_UI_REQUEST_PLAYER_LOGOUT } from '../../constants/EventNames';
import { resetMapDialogToDefaults, toggleMapDialog, setMapDialogOpen } from '../store/MapDialog.store';
import { toggleCameraDialog, setCameraDialogOpen } from '../store/CameraDialog.store';
import { toggleMinimapDialog, setMinimapDialogOpen, minimapDialogStore } from '../store/MinimapDialog.store';
import { toggleSoundDialog, setSoundDialogOpen } from '../store/SoundDialog.store';
import { toggleMonsterDialog, setMonsterDialogOpen } from '../store/MonsterDialog.store';
import { toggleNPCDialog, setNPCDialogOpen } from '../store/NPCDialog.store';
import { toggleEffectDialog, setEffectDialogOpen } from '../store/EffectDialog.store';
import { toggleCastDialog, setCastDialogOpen } from '../store/CastDialog.store';
import { controlsDialogStore, setControlsDialogOpen } from '../store/ControlsDialog.store';
import { togglePlayerDialog, setPlayerDialogOpen } from '../store/PlayerDialog.store';
import { toggleInventoryDialog, setInventoryDialogOpen } from '../store/InventoryDialog.store';
import { toggleItemDialog, setItemDialogOpen } from '../store/ItemDialog.store';
import { togglePhaserFullscreen } from '../../utils/RendererUtils';
interface ControlsDialogProps {
    position: { x: number; y: number };
    phaserRef: React.RefObject<IRefPhaserGame | null>;
    zIndex?: number;
    onBringToFront?: () => void;
}

export function ControlsDialog({
    position,
    phaserRef,
    zIndex,
    onBringToFront,
}: ControlsDialogProps) {
    const isFullscreen = useStore(controlsDialogStore, (state) => state.isFullscreen);
    const minimapAvailable = useStore(minimapDialogStore, (state) => state.minimapAvailable);

    const toggleFullscreen = () => {
        togglePhaserFullscreen(phaserRef.current?.game);
    };

    const handleLogOut = () => {
        resetMapDialogToDefaults();
        // Close all dialogs
        setMapDialogOpen(false);
        setCameraDialogOpen(false);
        setMinimapDialogOpen(false);
        setSoundDialogOpen(false);
        setMonsterDialogOpen(false);
        setNPCDialogOpen(false);
        setEffectDialogOpen(false);
        setCastDialogOpen(false);
        setPlayerDialogOpen(false);
        setInventoryDialogOpen(false);
        setItemDialogOpen(false);
        setControlsDialogOpen(false);
        // Emit logout request to Phaser
        EventBus.emit(IN_UI_REQUEST_PLAYER_LOGOUT);
    };

    return (
        <DraggableDialog title="메뉴" position={position} id="main-dialog" zIndex={zIndex} onBringToFront={onBringToFront}>
            <div>
                <RpgButton onClick={toggleFullscreen}>
                    {isFullscreen ? '전체 화면 종료' : '전체 화면'}
                </RpgButton>
            </div>
            <div>
                <RpgButton onClick={togglePlayerDialog}>
                    캐릭터
                </RpgButton>
            </div>
            <div>
                <RpgButton onClick={toggleItemDialog}>
                    아이템
                </RpgButton>
            </div>
            <div>
                <RpgButton onClick={toggleInventoryDialog}>
                    가방
                </RpgButton>
            </div>
            <div>
                <RpgButton onClick={toggleMonsterDialog}>
                    몬스터
                </RpgButton>
            </div>
            <div>
                <RpgButton onClick={toggleNPCDialog}>
                    NPC
                </RpgButton>
            </div>
            <div>
                <RpgButton onClick={toggleEffectDialog}>
                    이펙트
                </RpgButton>
            </div>
            <div>
                <RpgButton onClick={toggleCastDialog}>
                    마법
                </RpgButton>
            </div>
            <div>
                <RpgButton onClick={toggleMapDialog}>
                    지도
                </RpgButton>
            </div>
            <div>
                <RpgButton onClick={toggleCameraDialog}>
                    카메라
                </RpgButton>
            </div>
            <div>
                <RpgButton onClick={toggleMinimapDialog} disabled={!minimapAvailable}>
                    미니맵
                </RpgButton>
            </div>
            <div>
                <RpgButton onClick={toggleSoundDialog}>
                    사운드
                </RpgButton>
            </div>
            <div>
                <RpgButton onClick={handleLogOut}>
                    로그아웃
                </RpgButton>
            </div>
            {/* {spriteFrameMap.get('sprite-mmantle04-6-0') && (
                <div style={{ marginTop: '20px', display: 'flex', justifyContent: 'center' }}>
                    <img 
                        src={spriteFrameMap.get('sprite-mmantle04-6-0')} 
                        alt="Mmantle04 Animation 6 Frame 0"
                        style={{ 
                            imageRendering: 'pixelated',
                            maxWidth: '100%',
                            height: 'auto'
                        }}
                    />
                </div>
            )} */}
        </DraggableDialog>
    );
}

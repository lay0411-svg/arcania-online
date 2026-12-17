import { DraggableDialog } from './DraggableDialog';
import { RpgCheckbox } from '../components/RpgCheckbox';
import { RpgButton } from '../components/RpgButton';
import { useStore } from '@tanstack/react-store';
import { 
    mapDialogStore,
    setRenderMapTiles,
    setRenderMapObjects,
    setDebugMode,
    setShowNonMovableCells,
    setShowTeleportCells,
    setShowWaterCells,
    setShowFarmableCells,
    setDisplayGrid,
    setDisplayLargeItems,
    setWeather,
    resetMapDialogToDefaults,
    type WeatherMode
} from '../store/MapDialog.store';
import { controlsDialogStore, setSelectedMap } from '../store/ControlsDialog.store';
import { getAllMapOptions } from '../../constants/Maps';

interface MapDialogProps {
    position: { x: number; y: number };
    onClose: () => void;
    zIndex?: number;
    onBringToFront?: () => void;
}

export function MapDialog({
    position,
    onClose,
    zIndex,
    onBringToFront,
}: MapDialogProps) {
    const selectedMap = useStore(controlsDialogStore, (state) => state.selectedMap);
    const renderMapTiles = useStore(mapDialogStore, (state) => state.renderMapTiles);
    const renderMapObjects = useStore(mapDialogStore, (state) => state.renderMapObjects);
    const debugMode = useStore(mapDialogStore, (state) => state.debugMode);
    const showNonMovableCells = useStore(mapDialogStore, (state) => state.showNonMovableCells);
    const showTeleportCells = useStore(mapDialogStore, (state) => state.showTeleportCells);
    const showWaterCells = useStore(mapDialogStore, (state) => state.showWaterCells);
    const showFarmableCells = useStore(mapDialogStore, (state) => state.showFarmableCells);
    const displayGrid = useStore(mapDialogStore, (state) => state.displayGrid);
    const displayLargeItems = useStore(mapDialogStore, (state) => state.displayLargeItems);
    const weather = useStore(mapDialogStore, (state) => state.weather);

    const weatherOptions: { value: WeatherMode; label: string }[] = [
        { value: 'dry', label: '맑음' },
        { value: 'rain-light', label: '약한 비' },
        { value: 'rain-medium', label: '보통 비' },
        { value: 'rain-heavy', label: '강한 비' },
        { value: 'snow-light', label: '약한 눈' },
        { value: 'snow-medium', label: '보통 눈' },
        { value: 'snow-heavy', label: '강한 눈' },
    ];

    return (
        <DraggableDialog 
            title="지도" 
            position={position} 
            id="map-dialog"
            zIndex={zIndex}
            onBringToFront={onBringToFront}
            onContextMenu={(e) => {
                e.preventDefault();
                onClose();
            }}
        >
            <div style={{ marginBottom: '8px' }}>
                <select
                    id="map-select"
                    className="rpg-select"
                    value={selectedMap}
                    onChange={(e) => setSelectedMap(e.target.value, false)}
                    style={{ width: '100%' }}
                >
                    {getAllMapOptions().map((option) => (
                        <option key={option.value} value={option.value}>
                            {option.label}
                        </option>
                    ))}
                </select>
            </div>
            <RpgButton
                onClick={() => {
                    resetMapDialogToDefaults();
                    setSelectedMap(selectedMap);
                }}
                style={{ 
                    width: '100%',
                    padding: '8px 12px',
                    fontSize: '14px',
                    marginBottom: '12px',
                }}
            >
                맵 불러오기
            </RpgButton>

            <RpgCheckbox
                id="render-map-tiles"
                label="맵 타일 표시"
                checked={renderMapTiles}
                onCheckedChange={setRenderMapTiles}
            />
            
            <RpgCheckbox
                id="render-map-objects"
                label="고정 맵 오브젝트 표시"
                checked={renderMapObjects}
                onCheckedChange={setRenderMapObjects}
            />
            
            <RpgCheckbox
                id="display-sprites-info"
                label="스프라이트 정보 표시"
                checked={debugMode}
                onCheckedChange={setDebugMode}
            />
            
            <RpgCheckbox
                id="non-movable-cells"
                label="이동 불가 칸 표시"
                checked={showNonMovableCells}
                onCheckedChange={setShowNonMovableCells}
            />
            
            <RpgCheckbox
                id="teleport-cells"
                label="순간이동 칸 표시"
                checked={showTeleportCells}
                onCheckedChange={setShowTeleportCells}
            />
            
            <RpgCheckbox
                id="water-cells"
                label="물 칸 표시"
                checked={showWaterCells}
                onCheckedChange={setShowWaterCells}
            />
            
            <RpgCheckbox
                id="farmable-cells"
                label="경작 칸 표시"
                checked={showFarmableCells}
                onCheckedChange={setShowFarmableCells}
            />
            
            <RpgCheckbox
                id="display-grid"
                label="격자 표시"
                checked={displayGrid}
                onCheckedChange={setDisplayGrid}
            />
            
            <RpgCheckbox
                id="display-large-items"
                label="큰 아이템 표시"
                checked={displayLargeItems}
                onCheckedChange={setDisplayLargeItems}
            />

            <div style={{ marginTop: '12px', marginBottom: '8px' }}>
                <label htmlFor="weather-select" style={{ display: 'block', marginBottom: '4px', fontSize: '14px' }}>날씨</label>
                <select
                    id="weather-select"
                    className="rpg-select"
                    value={weather}
                    onChange={(e) => setWeather(e.target.value as WeatherMode)}
                    style={{ width: '100%' }}
                >
                    {weatherOptions.map((option) => (
                        <option key={option.value} value={option.value}>
                            {option.label}
                        </option>
                    ))}
                </select>
            </div>
        </DraggableDialog>
    );
}

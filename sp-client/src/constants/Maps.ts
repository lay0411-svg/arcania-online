import { getMapAssets, Minimap } from './Assets';

/**
 * Map data structure with display name, filename, and optional music.
 */
export interface MapData {
    mapName: string;
    mapFile: string;
    music?: string; // Optional music file name (e.g., 'default.mp3')
    minimap?: Minimap;
}

/**
 * Korean display names for the map picker, keyed by map file.
 * The internal file names, keys and map data keep their English identifiers.
 */
const MAP_DISPLAY_NAMES_KO: Record<string, string> = {
    'aresden.amd': '아레스덴',
    'elvine.amd': '엘바인',
    'middleland.amd': '미들랜드',
    '2ndmiddle.amd': '프로미스랜드',
    'druncncity.amd': '드런스니안 시티',
    'arebrk11.amd': '병영 1-1',
    'arebrk12.amd': '병영 1-2',
    'arebrk21.amd': '병영 2-1',
    'arebrk22.amd': '병영 2-2',
    'arefarm.amd': '아레스덴 농장',
    'arejail.amd': '감옥',
    'aresdend1.amd': '아레스덴 던전 1',
    'areuni.amd': '아레스덴 정원',
    'elvfarm.amd': '엘바인 농장',
    'elvined1.amd': '엘바인 던전 1',
    'elvuni.amd': '엘바인 정원',
    'middled1n.amd': '미들랜드 던전 북부',
    'middled1x.amd': '미들랜드 던전',
    'abaddon.amd': '아바돈',
    'inferniaA.amd': '인페르니아 A',
    'inferniaB.amd': '인페르니아 B',
    'icebound.amd': '아이스바운드',
    'procella.amd': '프로셀라',
    'toh1.amd': '지옥의 탑 1',
    'toh2.amd': '지옥의 탑 2',
    'toh3.amd': '지옥의 탑 3',
    'fightzone1.amd': '투기장 1',
    'fightzone4.amd': '투기장 4',
    'fightzone5.amd': '투기장 5',
    'fightzone6.amd': '투기장 6',
    'fightzone7.amd': '투기장 7',
    'fightzone8.amd': '투기장 8',
    'huntzone1.amd': '사냥터 1',
    'huntzone2.amd': '사냥터 2',
    'huntzone3.amd': '사냥터 3',
    'huntzone4.amd': '사냥터 4',
    'dglv2.amd': '던전 2층',
    'dglv3.amd': '던전 3층',
    'dglv4.amd': '던전 4층',
    'bsmith_1.amd': '대장간',
    'gshop_1.amd': '상점',
    'wrhus_1.amd': '창고',
    'gldhall_1.amd': '길드 회관',
    'cmdhall_1.amd': '지휘부',
    'cityhall_1.amd': '시청',
    'cath_1.amd': '대성당',
    'wzdtwr_1.amd': '감시탑',
    'bisle.amd': '블리딩 아일랜드',
    'btfield.amd': '전장',
    'godh.amd': '신의 헬데니안',
    'HRampart.amd': '헬데니안 성벽',
    'maze.amd': '미로',
    'resurr1.amd': '부활 지역',
    'default.amd': '여행자 구역',
    'hbsh6.amd': 'HB 슬리피 할로우 6 (비공식)',
};

/**
 * Get map names derived from the unified Assets collection
 */
export function getMapNames(): MapData[] {
    return getMapAssets().map(asset => ({
        mapName: asset.mapName || asset.fileName.replace('.amd', ''),
        mapFile: asset.fileName,
        music: asset.music,
        minimap: asset.minimap ?? Minimap.ON_DEMAND_GENERATED,
    }));
}

/**
 * Get map data for a given filename.
 * 
 * @param filename - The map filename (e.g., 'aresden.amd')
 * @returns The map data or undefined if not found
 */
export function getMapData(filename: string): MapData | undefined {
    return getMapNames().find(map => map.mapFile === filename);
}

/**
 * Get music file name for a map file.
 * 
 * @param filename - The map filename (e.g., 'aresden.amd')
 * @returns The music file name or 'default.mp3' if not specified
 */
export function getMapMusic(filename: string): string {
    const mapData = getMapData(filename);
    return mapData?.music || 'default.mp3';
}

/**
 * Get all available map filenames sorted by display name.
 */
export function getAllMapOptions(): Array<{ label: string; value: string }> {
    return getMapNames()
        .map(map => ({ label: MAP_DISPLAY_NAMES_KO[map.mapFile] ?? map.mapName, value: map.mapFile }))
        .sort((a, b) => a.label.localeCompare(b.label, 'ko'));
}

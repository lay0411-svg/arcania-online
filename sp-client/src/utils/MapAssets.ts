import type Phaser from 'phaser';
import type { Scene } from 'phaser';

import { LOAD_MAP_ASSETS_ON_DEMAND } from '../Config';
import { ASSETS, AssetType, type AssetData } from '../constants/Assets';
import { NATIVE_OVERLAY_MAP_LOADING_SHOWN } from '../constants/EventNames';
import { EventBus } from '../game/EventBus';
import {
    HBSpriteFile,
    decodeSpriteImageFromPng,
    parseHBSpriteBuffer,
    type HBSpriteFrame,
    type ParsedHBSpriteSheet,
} from '../game/assets/HBSprite';
import { HBMap, TILE_SIZE, type MapTilesetLayoutTile } from '../game/assets/HBMap';
import type { MapObjectAtlasMap } from '../game/objects/GameAsset';
import type { PivotFrame } from '../Types';
import { getTextureSizeLimit, isLowMemoryProfile, MOBILE_MAP_ATLAS_PAGE_SIZE } from './DeviceProfile';
import { setMap } from './RegistryUtils';
import { isTreeSpriteIndex } from './SpriteUtils';

const tilePackLoadPromisesByScene = new WeakMap<Scene, Map<string, Promise<void>>>();
const tilePackShutdownHookRegistered = new WeakSet<Scene>();

function getTilePackPromises(scene: Scene): Map<string, Promise<void>> {
    let m = tilePackLoadPromisesByScene.get(scene);
    if (!m) {
        m = new Map();
        tilePackLoadPromisesByScene.set(scene, m);
    }
    if (!tilePackShutdownHookRegistered.has(scene)) {
        tilePackShutdownHookRegistered.add(scene);
        scene.events.once('shutdown', () => {
            m!.clear();
            tilePackShutdownHookRegistered.delete(scene);
        });
    }
    return m;
}

/** True when map `.amd` and tile `.spr` packs load lazily at GameWorld start. */
export function shouldLoadMapAssetsOnDemand(): boolean {
    return LOAD_MAP_ASSETS_ON_DEMAND;
}

/**
 * Forgets loaded tile pack promises so textures released by the mobile memory profile can be
 * fetched and rebuilt again (e.g. on map switch or re-enabling map tile rendering).
 */
export function clearTilePackCache(scene: Scene): void {
    getTilePackPromises(scene).clear();
}

/** Fetches any tile pack textures required by the map that are not currently loaded. */
export async function ensureMapTilePacksLoaded(scene: Scene, hbMap: HBMap): Promise<void> {
    const tileAssets = resolveTileSpriteAssets(collectRequiredTileIndices(hbMap));
    await Promise.all(tileAssets.map((a) => loadTileSpritePackOnce(scene, a)));
}

function getMapAssetByFileName(mapFileName: string): AssetData {
    const asset = ASSETS.find(
        (a) => a.assetType === AssetType.MAP && a.fileName === mapFileName,
    );
    if (!asset) {
        throw new Error(`[MapAssets] Unknown map file: ${mapFileName}`);
    }
    return asset;
}

const sortedTileSpriteAssets: AssetData[] = ASSETS.filter(
    (a) => a.assetType === AssetType.TILE_SPRITE,
).sort((a, b) => (a.tileStartIndex ?? 0) - (b.tileStartIndex ?? 0));

function getTileSpriteAssetForIndex(index: number): AssetData {
    let chosen: AssetData | undefined;
    for (const a of sortedTileSpriteAssets) {
        const start = a.tileStartIndex ?? 0;
        if (start <= index) {
            chosen = a;
        } else {
            break;
        }
    }
    if (!chosen) {
        throw new Error(`[MapAssets] No tile sprite pack covers global tile index ${index}`);
    }
    return chosen;
}

/**
 * Ground and map-object sprite indices referenced by the parsed map, plus derived indices.
 * Tree shadows use `map-tile-(treeIndex + 50)` (GameAsset tree shadow); those textures are not
 * stored in the .amd and must be pulled in with `treeshadows.spr`.
 */
export function collectRequiredTileIndices(hbMap: HBMap): Set<number> {
    const indices = new Set<number>();
    for (let y = 0; y < hbMap.sizeY; y++) {
        for (let x = 0; x < hbMap.sizeX; x++) {
            const tile = hbMap.tiles[y][x];
            if (tile.sprite >= 0) {
                indices.add(tile.sprite);
            }
            if (tile.objectSprite > 0) {
                indices.add(tile.objectSprite);
            }
        }
    }
    for (const idx of indices) {
        if (isTreeSpriteIndex(idx)) {
            indices.add(idx + 50);
        }
    }
    return indices;
}

export function resolveTileSpriteAssets(indices: Set<number>): AssetData[] {
    const byKey = new Map<string, AssetData>();
    for (const idx of indices) {
        const asset = getTileSpriteAssetForIndex(idx);
        byKey.set(asset.key, asset);
    }
    return [...byKey.values()];
}

async function loadTileSpritePackOnce(scene: Scene, asset: AssetData): Promise<void> {
    const promises = getTilePackPromises(scene);
    const existing = promises.get(asset.key);
    if (existing) {
        return existing;
    }

    const start = asset.tileStartIndex ?? 0;
    if (scene.textures.exists(`map-tile-${start}`)) {
        return Promise.resolve();
    }

    const promise = (async () => {
        if (!asset.spriteType) {
            throw new Error(`[MapAssets] Tile asset ${asset.key} is missing spriteType`);
        }
        const response = await fetch(`assets/sprites/${asset.fileName}`);
        if (!response.ok) {
            throw new Error(
                `[MapAssets] Failed to fetch tile sprite ${asset.fileName}: ${response.status} ${response.statusText}`,
            );
        }
        const arrayBuffer = await response.arrayBuffer();
        scene.cache.binary.add(asset.key, arrayBuffer);
        const hbFile = new HBSpriteFile(
            asset.key,
            asset.spriteType,
            asset.exportFramesAsDataUrls || false,
            asset.tileStartIndex,
        );
        await hbFile.load(scene);
    })().catch((error) => {
        promises.delete(asset.key);
        throw error;
    });

    promises.set(asset.key, promise);
    return promise;
}

/** True when mobile map loading should stream tile packs straight into the tileset/atlas canvases. */
export function usesStreamingMobileMapBuilder(): boolean {
    return LOAD_MAP_ASSETS_ON_DEMAND && isLowMemoryProfile();
}

function emitMapStreamProgress(current: number, total: number, fileName: string): void {
    const text = `Loading map (${current}/${total})...`;
    console.log(`[MapAssets] ${text} ${fileName}`);
    EventBus.emit(NATIVE_OVERLAY_MAP_LOADING_SHOWN, { text });
}

const yieldToMainThread = (): Promise<void> => new Promise((resolve) => setTimeout(resolve, 0));

interface StreamingAtlasPlacement {
    key: string;
    x: number;
    y: number;
    w: number;
    h: number;
    pivot: PivotFrame;
}

interface StreamingAtlasRect {
    x: number;
    y: number;
    w: number;
    h: number;
}

interface StreamingAtlasPage {
    canvas: HTMLCanvasElement;
    ctx: CanvasRenderingContext2D;
    usedWidth: number;
    usedHeight: number;
    /** MaxRects free space list (starts as the whole page, split as frames are placed). */
    freeRects: StreamingAtlasRect[];
    placements: StreamingAtlasPlacement[];
}

function findBestAtlasRect(page: StreamingAtlasPage, w: number, h: number): StreamingAtlasRect | undefined {
    // Top-left (row-first) placement keeps each page's bounding box tight for cropping, while the
    // MaxRects free list lets later frames fill gaps left by earlier rows.
    let best: StreamingAtlasRect | undefined;
    let bestY = Infinity;
    let bestX = Infinity;
    for (const rect of page.freeRects) {
        if (rect.w < w || rect.h < h) {
            continue;
        }
        if (rect.y < bestY || (rect.y === bestY && rect.x < bestX)) {
            best = rect;
            bestY = rect.y;
            bestX = rect.x;
        }
    }
    return best;
}

function splitAtlasFreeRects(page: StreamingAtlasPage, used: StreamingAtlasRect): void {
    const next: StreamingAtlasRect[] = [];
    for (const rect of page.freeRects) {
        const intersects =
            used.x < rect.x + rect.w &&
            used.x + used.w > rect.x &&
            used.y < rect.y + rect.h &&
            used.y + used.h > rect.y;
        if (!intersects) {
            next.push(rect);
            continue;
        }
        if (used.x > rect.x) {
            next.push({ x: rect.x, y: rect.y, w: used.x - rect.x, h: rect.h });
        }
        if (used.x + used.w < rect.x + rect.w) {
            next.push({ x: used.x + used.w, y: rect.y, w: rect.x + rect.w - (used.x + used.w), h: rect.h });
        }
        if (used.y > rect.y) {
            next.push({ x: rect.x, y: rect.y, w: rect.w, h: used.y - rect.y });
        }
        if (used.y + used.h < rect.y + rect.h) {
            next.push({ x: rect.x, y: used.y + used.h, w: rect.w, h: rect.y + rect.h - (used.y + used.h) });
        }
    }
    // Drop free rects contained in another (keep it small and deterministic).
    page.freeRects = next.filter((rect, i) => {
        for (let j = 0; j < next.length; j++) {
            if (i === j) {
                continue;
            }
            const other = next[j];
            const contained =
                rect.x >= other.x &&
                rect.y >= other.y &&
                rect.x + rect.w <= other.x + other.w &&
                rect.y + rect.h <= other.y + other.h;
            if (!contained) {
                continue;
            }
            const identical =
                rect.x === other.x && rect.y === other.y && rect.w === other.w && rect.h === other.h;
            if (!identical || j < i) {
                return false;
            }
        }
        return true;
    });
}

/**
 * Low-memory (mobile) map texture builder.
 *
 * Instead of registering all 19+ tile `.spr` packs (267 sheets, ~212 MB RGBA for aresden) as Phaser
 * textures at once, it fetches one pack at a time, decodes one sheet at a time, and draws the needed
 * ground tiles straight into the compact tileset canvas while packing the map's object frames into
 * 2048px atlas canvases. Each decoded sheet and pack buffer is released before the next one starts,
 * so the tile-pack working set stays around a few MB instead of hundreds of MB.
 *
 * The resulting textures match what HBMap.renderMapTiles / buildMapObjectAtlas use on desktop:
 * `{fileName}-tileset` plus `map-atlas-{fileName}-{n}` pages registered in the object atlas map.
 */
export async function buildMobileMapTexturesStreaming(
    scene: Scene,
    hbMap: HBMap,
    options: { buildObjects?: boolean } = {},
): Promise<void> {
    const buildObjects = options.buildObjects !== false;
    const startedAt = performance.now();
    const layout = hbMap.getTilesetLayout();

    // Final tileset canvas texture (HBMap.renderMapTiles reuses it when the texture already exists).
    let tilesetTexture: Phaser.Textures.CanvasTexture;
    if (scene.textures.exists(layout.tilesetKey)) {
        tilesetTexture = scene.textures.get(layout.tilesetKey) as Phaser.Textures.CanvasTexture;
    } else {
        const created = scene.textures.createCanvas(layout.tilesetKey, layout.width, layout.height);
        if (!created) {
            throw new Error(`[MapAssets] Failed to create tileset texture ${layout.tilesetKey}`);
        }
        tilesetTexture = created;
    }
    const tilesetSource = tilesetTexture.getSourceImage();
    if (!(tilesetSource instanceof HTMLCanvasElement)) {
        throw new Error('[MapAssets] Tileset texture source is not a canvas');
    }
    const tilesetCtx = tilesetSource.getContext('2d');
    if (!tilesetCtx) {
        throw new Error('[MapAssets] Failed to get canvas context for tileset');
    }
    tilesetCtx.imageSmoothingEnabled = false;

    // Ground tile frames needed per sprite index (sprite = tile pack start index + sheet index).
    const groundBySprite = new Map<number, MapTilesetLayoutTile[]>();
    for (const tile of layout.tiles) {
        let list = groundBySprite.get(tile.sprite);
        if (!list) {
            list = [];
            groundBySprite.set(tile.sprite, list);
        }
        list.push(tile);
    }

    // Object frames needed per sprite index: frameIndex -> atlas map key (`${sprite}-${frameIndex}`).
    const objectBySprite = new Map<number, Map<number, string>>();
    if (buildObjects) {
        for (const pair of hbMap.collectObjectAtlasPairs()) {
            let frames = objectBySprite.get(pair.sprite);
            if (!frames) {
                frames = new Map<number, string>();
                objectBySprite.set(pair.sprite, frames);
            }
            frames.set(pair.frameIndex, pair.key);
        }
    }

    const requiredSprites = new Set<number>();
    for (const sprite of groundBySprite.keys()) {
        requiredSprites.add(sprite);
    }
    for (const sprite of objectBySprite.keys()) {
        requiredSprites.add(sprite);
    }

    const tileAssets = resolveTileSpriteAssets(requiredSprites).sort(
        (a, b) => (a.tileStartIndex ?? 0) - (b.tileStartIndex ?? 0),
    );

    // --- Atlas page state (built incrementally as packs stream in) ---
    const pageSize = Math.min(MOBILE_MAP_ATLAS_PAGE_SIZE, getTextureSizeLimit());
    const atlasMap: MapObjectAtlasMap = new Map();
    const atlasTextureKeys: string[] = [];
    const atlasPageSizes: string[] = [];
    let atlasPageCounter = 0;
    let atlasTextureBytes = 0;
    let peakAtlasBuildPageBytes = 0;
    let currentPage: StreamingAtlasPage | undefined;

    const createAtlasPage = (): StreamingAtlasPage => {
        const canvas = document.createElement('canvas');
        canvas.width = pageSize;
        canvas.height = pageSize;
        peakAtlasBuildPageBytes = Math.max(peakAtlasBuildPageBytes, pageSize * pageSize * 4);
        const ctx = canvas.getContext('2d', { alpha: true });
        if (!ctx) {
            canvas.width = 0;
            canvas.height = 0;
            throw new Error('[MapAssets] Failed to create atlas canvas context');
        }
        ctx.imageSmoothingEnabled = false;
        return {
            canvas,
            ctx,
            usedWidth: 0,
            usedHeight: 0,
            freeRects: [{ x: 0, y: 0, w: pageSize, h: pageSize }],
            placements: [],
        };
    };

    const finalizeAtlasPage = (page: StreamingAtlasPage): void => {
        const width = Math.max(1, page.usedWidth);
        const height = Math.max(1, page.usedHeight);
        const cropped = document.createElement('canvas');
        cropped.width = width;
        cropped.height = height;
        const croppedCtx = cropped.getContext('2d', { alpha: true });
        if (!croppedCtx) {
            throw new Error('[MapAssets] Failed to create atlas crop context');
        }
        croppedCtx.imageSmoothingEnabled = false;
        croppedCtx.drawImage(page.canvas, 0, 0, width, height, 0, 0, width, height);
        // Release the full-size working canvas right away (bitmap.close() equivalent for canvases).
        page.canvas.width = 0;
        page.canvas.height = 0;

        const atlasKey = `map-atlas-${hbMap.fileName}-${atlasPageCounter++}`;
        const atlasTexture = scene.textures.addCanvas(atlasKey, cropped);
        if (!atlasTexture) {
            console.warn(`[MapAssets] Failed to add atlas canvas texture ${atlasKey}`);
            cropped.width = 0;
            cropped.height = 0;
            return;
        }
        const pivots: PivotFrame[] = [];
        page.placements.forEach((placement, localIndex) => {
            atlasTexture.add(String(localIndex), 0, placement.x, placement.y, placement.w, placement.h);
            pivots[localIndex] = placement.pivot;
            atlasMap.set(placement.key, { textureKey: atlasKey, frameIndex: localIndex });
        });
        scene.registry.set(`pivots-${atlasKey}`, { spriteSheetPivots: [pivots] });
        atlasTexture.refresh();
        atlasTextureKeys.push(atlasKey);
        atlasTextureBytes += width * height * 4;
        atlasPageSizes.push(`${width}x${height}`);
    };

    const placeObjectFrame = (key: string, frame: HBSpriteFrame, source: CanvasImageSource): void => {
        const w = frame.width;
        const h = frame.height;
        if (w <= 0 || h <= 0) {
            return;
        }
        if (w > pageSize || h > pageSize) {
            console.warn(`[MapAssets] Atlas: frame ${key} (${w}x${h}) exceeds atlas page size ${pageSize}; skipped`);
            return;
        }
        if (!currentPage) {
            currentPage = createAtlasPage();
        }
        let slot = findBestAtlasRect(currentPage, w, h);
        if (!slot) {
            finalizeAtlasPage(currentPage);
            currentPage = createAtlasPage();
            slot = findBestAtlasRect(currentPage, w, h);
        }
        if (!slot) {
            console.warn(`[MapAssets] Atlas: no space for frame ${key} (${w}x${h}); skipped`);
            return;
        }
        const x = slot.x;
        const y = slot.y;
        try {
            currentPage.ctx.drawImage(source, frame.x, frame.y, w, h, x, y, w, h);
        } catch (error) {
            console.warn(`[MapAssets] Atlas draw failed for frame ${key}:`, error);
            return;
        }
        splitAtlasFreeRects(currentPage, { x, y, w, h });
        currentPage.placements.push({
            key,
            x,
            y,
            w,
            h,
            pivot: { pivotX: frame.pivotX, pivotY: frame.pivotY, width: w, height: h },
        });
        currentPage.usedWidth = Math.max(currentPage.usedWidth, x + w);
        currentPage.usedHeight = Math.max(currentPage.usedHeight, y + h);
    };

    // --- Stream tile packs one by one ---
    let peakDecodedSheetBytes = 0;
    let peakPackBufferBytes = 0;
    let drawnTiles = 0;
    let missingTileFrames = 0;
    const totalPacks = tileAssets.length;

    for (let assetIndex = 0; assetIndex < totalPacks; assetIndex++) {
        const asset = tileAssets[assetIndex];
        emitMapStreamProgress(assetIndex + 1, totalPacks, asset.fileName);

        const url = `assets/sprites/${asset.fileName}`;
        const response = await fetch(url);
        if (!response.ok) {
            throw new Error(
                `[MapAssets] Failed to fetch tile sprite ${asset.fileName}: ${response.status} ${response.statusText}`,
            );
        }
        const buffer = await response.arrayBuffer();
        peakPackBufferBytes = Math.max(peakPackBufferBytes, buffer.byteLength);

        const sheets: Array<ParsedHBSpriteSheet | undefined> = parseHBSpriteBuffer(
            buffer,
            asset.key,
            asset.tileStartIndex,
        );
        const startIndex = asset.tileStartIndex ?? 0;

        try {
            for (let sheetIndex = 0; sheetIndex < sheets.length; sheetIndex++) {
                const spriteIndex = startIndex + sheetIndex;
                const groundTiles = groundBySprite.get(spriteIndex);
                const objectFrames = buildObjects ? objectBySprite.get(spriteIndex) : undefined;
                const sheet = sheets[sheetIndex];
                if (!sheet || ((!groundTiles || groundTiles.length === 0) && (!objectFrames || objectFrames.size === 0))) {
                    // Not used by this map: skip decoding the PNG entirely.
                    sheets[sheetIndex] = undefined;
                    continue;
                }

                const decoded = await decodeSpriteImageFromPng(sheet.imageData, false);
                peakDecodedSheetBytes = Math.max(peakDecodedSheetBytes, decoded.width * decoded.height * 4);
                try {
                    if (groundTiles && groundTiles.length > 0) {
                        for (const tile of groundTiles) {
                            const frame = sheet.frames[tile.spriteFrame];
                            if (!frame || frame.width <= 0 || frame.height <= 0) {
                                missingTileFrames++;
                                continue;
                            }
                            try {
                                tilesetCtx.drawImage(
                                    decoded.source,
                                    frame.x,
                                    frame.y,
                                    frame.width,
                                    frame.height,
                                    tile.destX,
                                    tile.destY,
                                    TILE_SIZE,
                                    TILE_SIZE,
                                );
                                drawnTiles++;
                            } catch (error) {
                                console.warn(
                                    `[MapAssets] Failed to draw tile ${tile.sprite}-${tile.spriteFrame} to tileset:`,
                                    error,
                                );
                            }
                        }
                    }

                    if (objectFrames && objectFrames.size > 0) {
                        const framesToPlace = Array.from(objectFrames.entries())
                            .map(([frameIndex, key]) => ({ key, frame: sheet.frames[frameIndex] }))
                            .filter((item): item is { key: string; frame: HBSpriteFrame } =>
                                !!item.frame && item.frame.width > 0 && item.frame.height > 0)
                            .sort((a, b) => (b.frame.height - a.frame.height) || (b.frame.width - a.frame.width));
                        for (const item of framesToPlace) {
                            placeObjectFrame(item.key, item.frame, decoded.source);
                        }
                    }
                } finally {
                    // Free the decoded ImageBitmap / canvas before decoding the next sheet.
                    decoded.close();
                }
                // Drop this sheet's PNG byte view too.
                sheets[sheetIndex] = undefined;
            }
        } finally {
            sheets.length = 0;
        }
        // `buffer` leaves scope with this iteration; yield so the loading overlay can repaint.
        await yieldToMainThread();
    }

    if (currentPage) {
        finalizeAtlasPage(currentPage);
        currentPage = undefined;
    }
    tilesetTexture.refresh();

    if (buildObjects) {
        hbMap.adoptObjectAtlas(scene, atlasTextureKeys, atlasMap);
    }

    const tilesetBytes = layout.width * layout.height * 4;
    console.log(
        `[MapAssets] Streamed mobile map textures for ${hbMap.fileName}: ${totalPacks} tile pack(s) one at a time, ` +
        `${drawnTiles}/${layout.tiles.length} tiles -> tileset ${layout.width}x${layout.height} (${(tilesetBytes / 1048576).toFixed(1)} MB RGBA)` +
        (buildObjects
            ? `, ${atlasMap.size} object frames in ${atlasTextureKeys.length} page(s) [${atlasPageSizes.join(', ')}] (${(atlasTextureBytes / 1048576).toFixed(1)} MB RGBA)`
            : '') +
        ` | peak working memory: pack buffer ${(peakPackBufferBytes / 1048576).toFixed(2)} MB, ` +
        `decoded sheet ${(peakDecodedSheetBytes / 1048576).toFixed(2)} MB, atlas build page ${(peakAtlasBuildPageBytes / 1048576).toFixed(1)} MB` +
        (missingTileFrames > 0 ? `, ${missingTileFrames} missing tile frame(s)` : '') +
        ` | ${(performance.now() - startedAt).toFixed(1)}ms`,
    );
}

/**
 * Mobile "Render map tiles" toggle recovery: rebuilds only the tileset canvas after destroyMapTiles()
 * removed it, streaming the tile packs again instead of registering them as Phaser textures.
 */
export async function rebuildMobileMapTilesStreaming(scene: Scene, hbMap: HBMap): Promise<void> {
    const layout = hbMap.getTilesetLayout();
    if (scene.textures.exists(layout.tilesetKey)) {
        return;
    }
    await buildMobileMapTexturesStreaming(scene, hbMap, { buildObjects: false });
}

/**
 * Fetches the map binary, parses it, loads only required tile `.spr` packs, and registers the map on the scene.
 */
export async function prepareMapForGameWorld(scene: Scene, mapFileName: string): Promise<HBMap> {
    const startedAt = performance.now();
    const mapAsset = getMapAssetByFileName(mapFileName);
    const mapKey = mapAsset.key;

    const response = await fetch(`assets/maps/${mapFileName}`);
    if (!response.ok) {
        throw new Error(
            `[MapAssets] Failed to fetch map ${mapFileName}: ${response.status} ${response.statusText}`,
        );
    }
    const buffer = await response.arrayBuffer();

    const map = new HBMap(mapKey);
    map.loadFromBuffer(buffer);

    // A new map load starts from a clean tile-pack promise cache (previous map's textures may have
    // been released by the mobile memory profile).
    clearTilePackCache(scene);
    const tileAssets = resolveTileSpriteAssets(collectRequiredTileIndices(map));

    if (usesStreamingMobileMapBuilder()) {
        // Mobile: never register the tile packs as Phaser textures. Stream each pack into the
        // tileset/atlas canvases and release it before fetching the next one.
        await buildMobileMapTexturesStreaming(scene, map);
        setMap(scene, mapKey, map);
        const elapsedMs = performance.now() - startedAt;
        console.log(
            `[MapAssets] On-demand map ready: ${mapFileName} (${tileAssets.length} tile pack(s) streamed, ${map.sizeX}x${map.sizeY}) in ${elapsedMs.toFixed(2)}ms`,
        );
        return map;
    }

    await Promise.all(tileAssets.map((a) => loadTileSpritePackOnce(scene, a)));

    setMap(scene, mapKey, map);
    const elapsedMs = performance.now() - startedAt;
    console.log(
        `[MapAssets] On-demand map ready: ${mapFileName} (${tileAssets.length} tile pack(s), ${map.sizeX}x${map.sizeY}) in ${elapsedMs.toFixed(2)}ms`,
    );
    return map;
}

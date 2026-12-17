/**
 * Phase 3-1 browser E2E: the NPC shop (adena, buying, selling) in the built mp-client against a real server.
 *
 * P1  account + three characters (desktop / portrait / landscape) prepared; the desktop character is seeded into
 *     Aresden next to the Shop Keeper with 5,000 adena and a 3-unit Red Potion stack.
 * P2  the client loads and enters the world.
 * P3  the Shop Keeper is found by probing the NPC hover overlay, so the test clicks the real sprite and not a guess.
 * P4  clicking the NPC opens the shop window: six priced rows and the server's adena balance.
 * P5  buying 3 Big Red Potions charges 3 × unit price, the owned count follows and the status line confirms it.
 * P6  selling 2 Red Potions credits 2 × sell price and leaves the rest of the stack in the bag.
 * P7  Save Character answers with an ACK and SQLite stores the new balance and the two stacks.
 * P8  after a reload and a fresh login the HUD shows the saved balance (server-restored, not client-cached).
 * P9  iPhone 13 portrait (390×844): tapping the NPC opens the shop and every control stays inside the viewport.
 * P10 iPhone 13 landscape (844×390): the same window still fits and the buy button stays tappable.
 *
 * Environment: CLIENT_URL, SERVER_URL, EVIDENCE_DIR, E2E_DATABASE, P31_MODULE_DIR.
 */
const fs = require('fs');
const path = require('path');
const { execFileSync } = require('child_process');

const MODULE_DIR = process.env.P31_MODULE_DIR || '/workspace/work/pwtest';
const { chromium, devices } = require(path.join(MODULE_DIR, 'node_modules', 'playwright'));

const BASE = process.env.CLIENT_URL || 'http://127.0.0.1:8080/';
const SERVER = process.env.SERVER_URL || 'http://127.0.0.1:1337';
const EVIDENCE = process.env.EVIDENCE_DIR || '/workspace/work/p31-browser-evidence';
const PASSWORD = 'P31-Browser-Pass!';
const runTag = String(Date.now()).slice(-6);
const SCOPE = (process.env.P31_SCOPE || 'desktop').toLowerCase();
const username = process.env.P31_USERNAME || `p31${SCOPE.slice(0, 2)}${runTag}`;
const desktopCharacter = process.env.P31_CHARACTER || `S3${runTag}`;
const portraitCharacter = `P3${runTag}`;
const landscapeCharacter = `L3${runTag}`;

// The Shop Keeper placement from Config/GameWorlds.json (aresden) and the spawn cell the server resolves.
const SHOP_NPC_CELL = { x: 153, y: 147 };
// One cell diagonally next to the Shop Keeper, so the character is in range the moment it logs in.
const SPAWN_CELL = { x: 152, y: 148 };
const STARTING_ADENA = 5000;
const RED_POTION = 36;
const BIG_RED_POTION = 164;
const RED_UID = '7300001';
const TILE_SIZE = 32;
const GAME_WIDTH = 1024;
const GAME_HEIGHT = 576;

const results = [];
function check(step, ok, detail) {
    results.push({ step, ok, detail: detail === undefined ? '' : String(detail).slice(0, 1200) });
    console.log(`${ok ? 'PASS' : 'FAIL'} ${step}${detail ? ' :: ' + String(detail).slice(0, 700) : ''}`);
}

async function httpPost(pathname, body) {
    const response = await fetch(SERVER + pathname, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(body),
    });
    let payload = {};
    try { payload = await response.json(); } catch { payload = {}; }
    return { status: response.status, body: payload };
}

async function prepareAccount() {
    const registered = await httpPost('/auth/register', { username, password: PASSWORD });
    if (registered.status !== 201 && registered.status !== 409) {
        throw new Error(`register failed: ${registered.status} ${JSON.stringify(registered.body)}`);
    }
    const login = await httpPost('/auth/login', { username, password: PASSWORD });
    const existing = new Map((login.body.characters || []).map((c) => [c.name.toLowerCase(), c]));
    const characters = {};
    const wanted = SCOPE === 'mobile' ? [portraitCharacter, landscapeCharacter] : [desktopCharacter];
    for (const name of wanted) {
        let character = existing.get(name.toLowerCase());
        if (!character) {
            const created = await httpPost('/auth/characters', { username, password: PASSWORD, characterName: name });
            if (created.status !== 201) {
                throw new Error(`character create failed for ${name}: ${created.status} ${JSON.stringify(created.body)}`);
            }
            character = { characterId: created.body.characterId, name: created.body.name };
        }
        characters[name] = character;
    }
    return characters;
}

/** Seeds position, adena and a potion stack in the throwaway E2E database (the character is offline here). */
function seedCharacter(characterId, characterName, adena) {
    if (!process.env.E2E_DATABASE) {
        return 'skipped (no E2E_DATABASE)';
    }
    const script = `
import json, os, sqlite3, sys
db = os.environ['E2E_DATABASE']
character_id, adena, x, y, world, red_uid, name = sys.argv[1], int(sys.argv[2]), int(sys.argv[3]), int(sys.argv[4]), sys.argv[5], int(sys.argv[6]), sys.argv[7]
con = sqlite3.connect(db, timeout=10)
row = con.execute('SELECT state_json FROM characters WHERE character_id = ?', (character_id,)).fetchone()
state = json.loads(row[0])
state['GameWorldId'] = world
state['X'] = x
state['Y'] = y
state['Hp'] = 500
state['Adena'] = adena
state['CharacterName'] = name
state['BagItems'] = [
    {"ItemId": 36, "ItemUid": red_uid, "BagX": 45, "BagY": 45, "Quantity": 3, "BagZIndex": 0, "EffectOverrides": None},
]
con.execute('UPDATE characters SET state_json = ? WHERE character_id = ?', (json.dumps(state, indent=2), character_id))
con.commit(); con.close()
print('seeded')
`;
    return execFileSync('python3', ['-c', script, characterId, String(adena), String(SPAWN_CELL.x), String(SPAWN_CELL.y), 'aresden', RED_UID, characterName], { encoding: 'utf8' }).trim();
}

/** Reads the stored balance and bag rows straight out of SQLite. */
function storedCharacter(characterId) {
    if (!process.env.E2E_DATABASE) {
        return 'skipped (no E2E_DATABASE)';
    }
    const script = `
import json, os, sqlite3, sys
db = os.environ['E2E_DATABASE']
con = sqlite3.connect(db, timeout=10)
row = con.execute('SELECT state_json FROM characters WHERE character_id = ?', (sys.argv[1],)).fetchone()
con.close()
state = json.loads(row[0])
rows = [(item['ItemId'], item.get('Quantity', 1)) for item in (state.get('BagItems') or [])]
print(json.dumps({'adena': state.get('Adena'), 'rows': rows}))
`;
    return execFileSync('python3', ['-c', script, characterId], { encoding: 'utf8' }).trim();
}

async function fillConnectDialog(page, characterName) {
    await page.waitForSelector('input[type=password]', { timeout: 180000 });
    const fields = page.locator('input');
    await fields.nth(0).fill(username);
    await fields.nth(1).fill(PASSWORD);
    await fields.nth(2).fill(characterName);
    await fields.nth(3).fill('127.0.0.1');
    await fields.nth(4).fill('1337');
    await page.locator('button', { hasText: 'Connect' }).first().evaluate((el) => el.click());
}

async function waitForWorld(page) {
    for (let i = 0; i < 240; i++) {
        const ready = await page.evaluate(() => {
            const canvas = document.querySelector('canvas');
            const overlay = document.querySelector('.native-overlay-loading, [data-testid=loading-overlay]');
            return !!canvas && !overlay;
        });
        if (ready) {
            await page.waitForTimeout(1800);
            return true;
        }
        await page.waitForTimeout(500);
    }
    return false;
}

async function loginAndEnterWorld(page, characterName) {
    await page.goto(BASE, { waitUntil: 'load', timeout: 120000 });
    const loginButton = page.locator('.native-overlay-login-button');
    if (await loginButton.count()) {
        await loginButton.first().click().catch(() => {});
    }
    await fillConnectDialog(page, characterName);
    return waitForWorld(page);
}

const textOf = async (page, selector) =>
    ((await page.locator(selector).first().textContent().catch(() => '')) || '').trim();

async function canvasBox(page) {
    const box = await page.locator('canvas').first().boundingBox().catch(() => null);
    return box ? { x: box.x, y: box.y, width: box.width, height: box.height } : null;
}

/** Reads the NPC hover overlay (name + "NPC" label) — the client's own hit test for the sprite under the cursor. */
async function hoveredNpcName(page) {
    return page.evaluate(() => {
        const boxes = Array.from(document.querySelectorAll('div')).filter(
            (node) => node.style && node.style.zIndex === '20001' && (node.textContent || '').includes('NPC'),
        );
        const box = boxes[boxes.length - 1];
        if (!box) {
            return null;
        }
        const name = (box.querySelector('span')?.textContent || '').trim();
        return name || null;
    });
}

/**
 * Finds the Shop Keeper sprite on the canvas by hovering candidate points derived from the seeded spawn cell, then
 * confirms the hover overlay names it. Hovering never moves the character, so a miss costs nothing.
 */
async function findShopNpc(page) {
    const box = await canvasBox(page);
    if (!box) {
        return null;
    }
    const scaleX = box.width / GAME_WIDTH;
    const scaleY = box.height / GAME_HEIGHT;
    const expectedX = box.x + (GAME_WIDTH / 2 + (SHOP_NPC_CELL.x - SPAWN_CELL.x) * TILE_SIZE) * scaleX;
    const expectedY = box.y + (GAME_HEIGHT / 2 + (SHOP_NPC_CELL.y - SPAWN_CELL.y) * TILE_SIZE) * scaleY;

    // Spiral outward from the expected sprite position: the camera rounds its scroll, so the sprite is usually within
    // one or two tiles of the computed point. Hovering is free (the character never moves), so a short scan is cheap.
    const offsets = [{ dx: 0, dy: 0 }];
    for (const radius of [8, 16, 24]) {
        for (const dy of [-radius, -radius - 8, -radius - 16, -radius - 24, -radius - 32]) {
            offsets.push({ dx: 0, dy });
            offsets.push({ dx: -radius, dy });
            offsets.push({ dx: radius, dy });
        }
        offsets.push({ dx: -radius, dy: 8 });
        offsets.push({ dx: radius, dy: 8 });
    }

    for (const offset of offsets) {
        const x = Math.round(expectedX + offset.dx * scaleX);
        const y = Math.round(expectedY + offset.dy * scaleY);
        if (x < box.x + 2 || y < box.y + 2 || x > box.x + box.width - 2 || y > box.y + box.height - 2) {
            continue;
        }
        await page.mouse.move(x, y);
        await page.waitForTimeout(70);
        const name = await hoveredNpcName(page);
        if (name && /shop/i.test(name)) {
            return { x, y, name, expected: { x: Math.round(expectedX), y: Math.round(expectedY) } };
        }
    }

    return null;
}

async function openShop(page, mobile) {
    // A server notice (for example a refusal from an earlier tap) would sit over the map; dismiss it first.
    if (await page.getByRole('button', { name: 'OK', exact: true }).count()) {
        await page.getByRole('button', { name: 'OK', exact: true }).first().evaluate((el) => el.click()).catch(() => {});
        await page.waitForTimeout(300);
    }
    const target = await findShopNpc(page);
    if (!target) {
        return { opened: false, reason: 'shop NPC not found by hover probe' };
    }

    // A mis-click on the map would walk the character away, so every attempt first re-hovers to keep the camera still
    // and confirms the pointer is still on the sprite.
    const attempts = [
        { x: target.x, y: target.y },
        { x: target.x, y: target.y + 16 },
        { x: target.x, y: target.y - 16 },
    ];
    for (const point of attempts) {
        await page.mouse.move(point.x, point.y);
        await page.waitForTimeout(280);
        const name = await hoveredNpcName(page);
        if (!name || !/shop/i.test(name)) {
            continue;
        }
        if (mobile) {
            await page.touchscreen.tap(point.x, point.y);
        } else {
            await page.mouse.down();
            await page.waitForTimeout(150);
            await page.mouse.up();
        }
        for (let i = 0; i < 12; i++) {
            if (await page.locator('[data-testid=shop-dialog]').count()) {
                return { opened: true, target, point };
            }
            await page.waitForTimeout(200);
        }
    }
    return { opened: false, target, reason: 'shop dialog never appeared' };
}


/** Taps the centre of an element with a real touch event (mobile) or a mouse click (desktop). */
async function tapElement(page, selector, mobile) {
    const target = page.locator(selector).first();
    let box = null;
    try {
        box = await target.boundingBox({ timeout: 8000 });
    } catch (error) {
        const state = await page.evaluate((sel) => {
            const el = document.querySelector(sel);
            return {
                present: !!el,
                bodyHas: (document.body.innerText || '').includes('Shop'),
                shopDialog: !!document.querySelector('[data-testid=shop-dialog]'),
                visible: el ? el.getBoundingClientRect().height > 0 : false,
                url: location.href,
            };
        }, selector).catch((e) => ({ evaluateFailed: String(e).slice(0, 200) }));
        await page.screenshot({ path: `/workspace/work/p31-tap-fail-${Date.now()}.png` }).catch(() => {});
        throw new Error(`no box for ${selector}: ${String(error).slice(0, 120)} state=${JSON.stringify(state)}`);
    }
    if (!box) {
        throw new Error(`no box for ${selector}`);
    }
    const x = box.x + box.width / 2;
    const y = box.y + box.height / 2;
    if (mobile) {
        await page.touchscreen.tap(x, y);
    } else {
        await page.mouse.click(x, y);
    }
    await page.waitForTimeout(150);
}

/** Sets the quantity like a player: the + stepper on a phone (no keyboard), the field on a desktop. */
async function setQuantity(page, selector, quantity, mobile) {
    if (mobile) {
        for (let guard = 0; guard < 20; guard++) {
            const current = Number(await page.locator(selector).first().inputValue().catch(() => '1'));
            if (current >= quantity) {
                return;
            }
            await tapElement(page, '[data-testid=shop-quantity-increase]', true);
        }
        return;
    }
    await tapElement(page, selector, mobile);
    await page.keyboard.press('Control+A').catch(() => {});
    await page.keyboard.type(String(quantity));
    await page.locator(selector).first().dispatchEvent('change');
    await page.waitForTimeout(150);
}

/** Keeps the window open across a slow frame: a phone that closed it needs one more tap, exactly like a player. */
async function ensureShopOpen(page, mobile) {
    if (await page.locator('[data-testid=shop-dialog]').count()) {
        return { reopened: false };
    }
    const retry = await openShop(page, mobile);
    return { reopened: true, retry, open: await page.locator('[data-testid=shop-dialog]').count() };
}

async function buy(page, itemId, quantity, mobile = false) {
    await tapElement(page, '[data-testid=shop-tab-buy]', mobile);
    await tapElement(page, `[data-testid=shop-buy-row-${itemId}]`, mobile);
    await setQuantity(page, '[data-testid=shop-quantity]', quantity, mobile);
    const total = await textOf(page, '[data-testid=shop-total]');
    await tapElement(page, '[data-testid=shop-buy-confirm]', mobile);
    await page.waitForTimeout(900);
    return { total, status: await textOf(page, '[data-testid=shop-status]'), adena: await textOf(page, '[data-testid=shop-adena]') };
}

async function sell(page, itemId, quantity, mobile = false) {
    await tapElement(page, '[data-testid=shop-tab-sell]', mobile);
    await tapElement(page, `[data-testid=shop-sell-row-${itemId}]`, mobile);
    const unitPrice = (await textOf(page, `[data-testid=shop-sell-price-${itemId}]`)).replace(/[^0-9]/g, '');
    await setQuantity(page, '[data-testid=shop-quantity]', quantity, mobile);
    const total = await textOf(page, '[data-testid=shop-total]');
    await tapElement(page, '[data-testid=shop-sell-confirm]', mobile);
    await page.waitForTimeout(900);
    return { unitPrice, total, status: await textOf(page, '[data-testid=shop-status]'), adena: await textOf(page, '[data-testid=shop-adena]') };
}

async function saveCharacter(page) {
    const moreButton = page.locator('[data-testid=character-save-button]');
    if (!(await moreButton.count())) {
        // Mobile: Save lives in the "More" sheet.
        const more = page.locator('[data-testid=mobile-nav-more]');
        if (await more.count()) {
            await more.first().click();
            await page.waitForTimeout(400);
        }
    }
    const target = page.locator('[data-testid=character-save-button], [data-testid=mobile-more-save]').first();
    if (await target.count()) {
        await target.click({ force: true }).catch(() => {});
    }
    let status = '';
    for (let i = 0; i < 40; i++) {
        await page.waitForTimeout(250);
        status = (await textOf(page, '[data-testid=mobile-save-status]')) || (await textOf(page, '[data-testid=character-save-status]'));
        if (/Saved \(v\d+\)/.test(status)) break;
    }
    return status;
}

/** True when every element of the shop window is fully inside the viewport (no clipping at the edges). */
async function shopFitsViewport(page, width, height) {
    return page.evaluate(({ width, height }) => {
        const dialog = document.querySelector('[data-testid=shop-dialog]');
        if (!dialog) return { fits: false, reason: 'no dialog' };
        const rect = dialog.getBoundingClientRect();
        const ids = ['shop-adena', 'shop-tab-buy', 'shop-tab-sell', 'shop-quantity', 'shop-total', 'shop-buy-confirm', 'shop-status'];
        const boxes = {};
        let fits = rect.left >= -1 && rect.top >= -1 && rect.right <= width + 1 && rect.bottom <= height + 1;
        for (const id of ids) {
            const el = document.querySelector(`[data-testid=${id}]`);
            const box = el ? el.getBoundingClientRect() : null;
            boxes[id] = box ? { l: Math.round(box.left), t: Math.round(box.top), r: Math.round(box.right), b: Math.round(box.bottom) } : null;
            if (!box || box.width <= 0 || box.height <= 0) {
                fits = false;
            } else if (box.left < -1 || box.top < -1 || box.right > width + 1 || box.bottom > height + 1) {
                fits = false;
            }
        }
        return { fits, rect: { l: Math.round(rect.left), t: Math.round(rect.top), r: Math.round(rect.right), b: Math.round(rect.bottom) }, boxes };
    }, { width, height });
}

async function main() {
    fs.mkdirSync(EVIDENCE, { recursive: true });
    check('P0 context', true, `${username} / ${desktopCharacter},${portraitCharacter},${landscapeCharacter}`);

    const browser = await chromium.launch({
        args: [
            '--no-sandbox',
            '--disable-dev-shm-usage',
            '--use-gl=angle',
            '--use-angle=swiftshader',
            '--enable-webgl',
            '--ignore-gpu-blocklist',
            '--enable-unsafe-swiftshader',
        ],
    });
    const logs = [];
    try {
        const characters = await prepareAccount();
        const seeded = Object.entries(characters)
            .map(([name, character]) => seedCharacter(character.characterId, name, STARTING_ADENA))
            .join(', ');
        check('P1 account and character(s) prepared next to the Shop Keeper with 5,000 adena', Object.keys(characters).length > 0, `${JSON.stringify(characters)} ${seeded} scope=${SCOPE}`);

        if (SCOPE === 'desktop') {
        // ---- Desktop: buy, sell, save, reload ------------------------------------------------
        const context = await browser.newContext({ viewport: { width: 1280, height: 800 }, locale: 'en-US' });
        const page = await context.newPage();
        page.on('console', (m) => { logs.push(`[${m.type()}] ${m.text().slice(0, 240)}`); globalThis.__p31Logs = logs; });
        page.on('pageerror', (e) => logs.push(`[pageerror] ${e.message.slice(0, 240)}`));

        const worldReady = await loginAndEnterWorld(page, desktopCharacter);
        await page.screenshot({ path: path.join(EVIDENCE, 'p31-01-world.png') });
        check('P2 the client enters the world', worldReady, `ready=${worldReady}`);

        const hudAdena = await textOf(page, '[data-testid=player-hud-adena]');
        check('P3 the HUD shows the server-side adena balance', hudAdena.includes('5,000'), `hud=${hudAdena}`);

        const opened = await openShop(page, false);
        await page.screenshot({ path: path.join(EVIDENCE, 'p31-02-shop-open.png') });
        const rowCount = await page.locator('[data-testid=shop-buy-list] [data-testid^=shop-buy-row-]').count();
        const shopAdena = await textOf(page, '[data-testid=shop-adena]');
        check(
            'P4 clicking the Shop Keeper opens a shop window with six priced rows and the balance',
            opened.opened && rowCount === 6 && shopAdena.includes('5,000'),
            `opened=${JSON.stringify(opened)} rows=${rowCount} adena=${shopAdena}`,
        );

        const bigRedPrice = (await textOf(page, `[data-testid=shop-buy-price-${BIG_RED_POTION}]`)).replace(/[^0-9]/g, '');
        const purchase = await buy(page, BIG_RED_POTION, 3);
        const expectedTotal = Number(bigRedPrice) * 3;
        const ownedAfterBuy = await textOf(page, `[data-testid=shop-buy-owned-${BIG_RED_POTION}]`);
        await page.screenshot({ path: path.join(EVIDENCE, 'p31-03-after-buy.png') });
        check(
            'P5 buying 3 Big Red Potions charges the shown total and the owned count follows',
            /Bought 3/.test(purchase.status)
                && purchase.adena.includes(String(STARTING_ADENA - expectedTotal).replace(/\B(?=(\d{3})+(?!\d))/g, ','))
                && ownedAfterBuy.includes('3'),
            `unit=${bigRedPrice} total=${purchase.total} status=${purchase.status} adena=${purchase.adena} owned=${ownedAfterBuy}`,
        );

        const sale = await sell(page, RED_POTION, 2);
        const redSellPrice = Number(sale.unitPrice);
        const expectedAdena = STARTING_ADENA - expectedTotal + redSellPrice * 2;
        await page.screenshot({ path: path.join(EVIDENCE, 'p31-04-after-sell.png') });
        check(
            'P6 selling 2 Red Potions credits the sell price and keeps the rest of the stack',
            /Sold 2/.test(sale.status) && sale.adena.includes(String(expectedAdena).replace(/\B(?=(\d{3})+(?!\d))/g, ',')),
            `sellPrice=${redSellPrice} total=${sale.total} status=${sale.status} adena=${sale.adena} expected=${expectedAdena}`,
        );

        const saveStatus = await saveCharacter(page);
        const stored = storedCharacter(characters[desktopCharacter].characterId);
        let storedState = {};
        try { storedState = JSON.parse(stored); } catch { storedState = {}; }
        const storedRows = storedState.rows || [];
        const redRow = storedRows.find((row) => row[0] === RED_POTION);
        const bigRedRow = storedRows.find((row) => row[0] === BIG_RED_POTION);
        check(
            'P7 Save Character succeeds and SQLite holds the new balance and both stacks',
            /Saved \(v\d+\)/.test(saveStatus)
                && storedState.adena === expectedAdena
                && redRow && redRow[1] === 1
                && bigRedRow && bigRedRow[1] === 3,
            `status=${saveStatus} stored=${stored}`,
        );

        // A fresh tab for the reload: this sandbox's software renderer crashes when the same tab reloads the whole
        // game a second time (GPU memory), and a new page is exactly what a returning player gets anyway.
        await page.close();
        const reloadedPage = await context.newPage();
        reloadedPage.on('pageerror', (e) => logs.push(`[reload] ${e.message.slice(0, 240)}`));
        await reloadedPage.goto(BASE, { waitUntil: 'load', timeout: 120000 });
        const loginButton = reloadedPage.locator('.native-overlay-login-button');
        if (await loginButton.count()) {
            await loginButton.first().click().catch(() => {});
        }
        await fillConnectDialog(reloadedPage, desktopCharacter);
        const reloadedReady = await waitForWorld(reloadedPage);
        const reloadedAdena = await textOf(reloadedPage, '[data-testid=player-hud-adena]');
        await reloadedPage.screenshot({ path: path.join(EVIDENCE, 'p31-05-after-reload.png') });
        check(
            'P8 after a reload the HUD shows the saved balance (restored by the server)',
            reloadedReady && reloadedAdena.includes(String(expectedAdena).replace(/\B(?=(\d{3})+(?!\d))/g, ',')),
            `ready=${reloadedReady} adena=${reloadedAdena} expected=${expectedAdena}`,
        );
        await context.close();
        }

        if (SCOPE === 'mobile') {
        // ---- Mobile portrait 390×844 ---------------------------------------------------------
        const portrait = await browser.newContext({ ...devices['iPhone 13'], locale: 'en-US' });
        const portraitPage = await portrait.newPage();
        portraitPage.on('pageerror', (e) => logs.push(`[portrait] ${e.message.slice(0, 240)}`));
        await portraitPage.setViewportSize({ width: 390, height: 844 });
        const portraitReady = await loginAndEnterWorld(portraitPage, portraitCharacter);
        const portraitOpen = await openShop(portraitPage, true);
        await portraitPage.waitForTimeout(500);
        const portraitStillOpen = await ensureShopOpen(portraitPage, true);
        const portraitFit = await shopFitsViewport(portraitPage, 390, 844);
        await portraitPage.screenshot({ path: path.join(EVIDENCE, 'p31-06-portrait-390x844.png') });
        check(
            'P9 portrait 390×844: tapping the Shop Keeper opens a window that fits without clipping',
            portraitReady && portraitOpen.opened && portraitFit.fits,
            `ready=${portraitReady} open=${JSON.stringify(portraitOpen)} fit=${JSON.stringify(portraitFit)} stillOpen=${JSON.stringify(portraitStillOpen)}`,
        );

        const portraitBuyOpen = await ensureShopOpen(portraitPage, true);
        const portraitTouchBuy = portraitBuyOpen.open || portraitOpen.opened ? await buy(portraitPage, RED_POTION, 2, true) : null;
        await portraitPage.screenshot({ path: path.join(EVIDENCE, 'p31-07-portrait-after-buy.png') });
        check(
            'P9b portrait: the same touch UI buys (server accepts the request from a phone viewport)',
            !!portraitTouchBuy && /Bought 2/.test(portraitTouchBuy.status),
            `buy=${JSON.stringify(portraitTouchBuy)}`,
        );
        await portrait.close();

        // ---- Mobile landscape 844×390 --------------------------------------------------------
        const landscape = await browser.newContext({ ...devices['iPhone 13 landscape'], locale: 'en-US' });
        const landscapePage = await landscape.newPage();
        landscapePage.on('pageerror', (e) => logs.push(`[landscape] ${e.message.slice(0, 240)}`));
        await landscapePage.setViewportSize({ width: 844, height: 390 });
        const landscapeReady = await loginAndEnterWorld(landscapePage, landscapeCharacter);
        const landscapeOpen = await openShop(landscapePage, true);
        await landscapePage.waitForTimeout(500);
        const landscapeStillOpen = await ensureShopOpen(landscapePage, true);
        const landscapeFit = await shopFitsViewport(landscapePage, 844, 390);
        await landscapePage.screenshot({ path: path.join(EVIDENCE, 'p31-08-landscape-844x390.png') });
        check(
            'P10 landscape 844×390: the shop window still fits and the buy control stays reachable',
            landscapeReady && landscapeOpen.opened && landscapeFit.fits,
            `ready=${landscapeReady} open=${JSON.stringify(landscapeOpen)} fit=${JSON.stringify(landscapeFit)} stillOpen=${JSON.stringify(landscapeStillOpen)}`,
        );
        await landscape.close();
        }

        fs.writeFileSync(path.join(EVIDENCE, `console-${SCOPE}.log`), logs.join('\n'));
    } finally {
        await browser.close();
    }

    const failed = results.filter((result) => !result.ok);
    fs.writeFileSync(path.join(EVIDENCE, 'browser-e2e.json'), JSON.stringify(results, null, 2));
    fs.writeFileSync(path.join(EVIDENCE, `browser-e2e-${SCOPE}.json`), JSON.stringify(results, null, 2));
    console.log(`\n${results.length - failed.length}/${results.length} browser checks passed`);
    if (failed.length) {
        console.log('FAILED: ' + failed.map((result) => result.step).join(', '));
    }
    process.exitCode = failed.length ? 1 : 0;
}

main().catch((error) => {
    check('run completed without exception', false, `${error && error.stack ? error.stack.slice(0, 1200) : error} || logs=${(globalThis.__p31Logs || []).slice(-12).join(' | ')}`);
    fs.mkdirSync(EVIDENCE, { recursive: true });
    fs.writeFileSync(path.join(EVIDENCE, 'browser-e2e.json'), JSON.stringify(results, null, 2));
    process.exitCode = 1;
});

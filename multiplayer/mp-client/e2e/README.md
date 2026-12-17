# Browser E2E for the Phase 1-4 client

`browser_e2e.js` runs the built `mp-client` against a real server in headless Chromium:

- desktop: load the client → Connect dialog (username/password/character name/host/port) → login + one-time ticket →
  world rendered → click-to-move → chat message shown → **Save Character** and the `Saved (vN)` ACK label → a fresh
  page reconnecting to the same character.
- mobile: iPhone 13 emulation (touch) login, portrait render, landscape rotation.

The script registers the test accounts over HTTP because the client only logs in (there is no sign-up screen).

```sh
CLIENT_URL=http://127.0.0.1:8080/ \
SERVER_URL=http://127.0.0.1:1337 \
EVIDENCE_DIR=/tmp/arcania-browser-e2e \
E2E_DATABASE=/path/to/server/Data/arcania.dev.db \
node e2e/browser_e2e.js
```

`E2E_DATABASE` is used only to place the throwaway test character inside the Aresden monster area (so the world has
monsters in view); leave it unset to skip that step. Screenshots and a JSON result file are written to `EVIDENCE_DIR`.

A real iPhone/Safari device is **not** covered by this script — the mobile section is an emulated viewport and touch
input only.

## Phase 3-1: NPC shop (`shop_e2e.js`)

Runs the built client against a real server and checks adena, buying and selling through the Shop Keeper:

- desktop: the HUD balance → tap the Shop Keeper → six priced rows → buy 3 Big Red Potions (total shown before the
  request) → sell 2 Red Potions → Save Character → SQLite holds the new balance and both stacks → reload and the HUD
  shows the restored balance.
- mobile: iPhone 13 portrait **390×844** and landscape **844×390** — tap to open, every control inside the viewport
  (no clipping), and a real touch purchase from the portrait viewport.

```sh
P31_SCOPE=desktop sh /workspace/work/p31_browser_run.sh   # server + static client + desktop checks
P31_SCOPE=mobile  sh /workspace/work/p31_browser_run.sh   # portrait + landscape checks
```

Screenshots and `browser-e2e.json` land in `EVIDENCE_DIR`. The desktop run seeds its character one cell from the shop
NPC with 5,000 adena and a 3-unit Red Potion stack; the mobile run does the same for its two characters.

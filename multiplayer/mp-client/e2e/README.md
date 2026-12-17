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

# Live E2E for the Phase 1-4 server

`live_e2e.py` drives the 14-step scenario over HTTP + WebSocket against a real server process (registration, ticket,
handshake, character create/select, enter world, move, jump step, monster attack, chat, save request, save ACK,
duplicate/stale save handling, logout, reconnect and data restore) and additionally checks the Phase 1-4 security
surface: per-address rate limit (429 + `Retry-After`), account lockout, WebSocket Origin refusal (403), consumed ticket
refusal and the unauthenticated-packet close.

```sh
# from the server working directory (holds Data/ and Chars.dev/), with the built server already listening
SERVER_DIR=. PYDEPS=/path/to/python/packages python3 tools/e2e/live_e2e.py
```

The script needs `websockets` on `PYDEPS` and opens the SQLite file read-only; the only write is placing the throwaway
test character inside the Aresden monster area so step 9 has monsters in range.

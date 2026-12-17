# Operations security: HTTPS/WSS, origins, sessions and account recovery (Phase 1-4, step 5)

This document records what the repository actually deploys today, what was implemented for Phase 1-4, and what remains
infrastructure work that **cannot** be done from the code or verified in this environment. Nothing here claims a
production HTTPS deployment exists.

## 1. Current deployment structure (investigated)

| Piece | Where it lives | State |
| --- | --- | --- |
| Game server (`multiplayer/server`) | ASP.NET Core, `http://{bindHost}:{port}` | `bindHost` default `127.0.0.1`, `port` 1337 — loopback only, plain HTTP |
| Browser client (`multiplayer/mp-client`) | built to static files, published on the `gh-pages` branch (`https://lay0411-svg.github.io/arcania-online/`) | HTTPS via GitHub Pages (GitHub's certificate) |
| Domain owned by the project | none in the repository | no DNS entry, no certificate, no reverse proxy config |
| Reverse proxy / load balancer | none in the repository | not present |
| `master` / `gh-pages` | untouched by Phase 1-4 | unchanged |

Consequences:

- The published client is HTTPS, so a browser refuses to open a plain `ws://` socket from it (mixed content). A
  real deployment therefore **must** expose the server over `wss://` behind TLS.
- No domain or certificate exists, so the repository cannot contain a working TLS configuration. No placeholder domain
  or self-signed certificate was added; the exact infrastructure steps are listed in §3.

## 2. What this phase implemented

### 2.1 Configuration split (`Config/Settings.json`, `auth` section)

```json
"auth": {
  "databasePath": "Data/arcania.dev.db",
  "passwordMinLength": 8,
  "ticketLifetimeSeconds": 60,
  "trustedProxies": [],
  "allowedOrigins": ["http://127.0.0.1:8080", "http://localhost:8080", "https://lay0411-svg.github.io"],
  "loginRateLimit": { "ipMaxRequests": 20, "ipWindowSeconds": 60, "accountMaxFailures": 5, "accountLockSeconds": 300 }
}
```

- **Local development mode** is the shipped default: `bindHost` `127.0.0.1`, no trusted proxy, origins limited to the
  two local dev origins plus the published client. Starting the server without a proxy keeps it off the network
  (`[Server] WARNING: bindHost … exposes the development server` is printed when it is not loopback).
- **Proxy mode** is opted into by setting `bindHost` to the address the proxy connects to and listing the proxy in
  `auth.trustedProxies` (for example `["127.0.0.1"]` for an nginx on the same host, or `10.0.0.0/8` for a container
  network). Only then is `X-Forwarded-For` honoured, and only for rate-limit attribution.
- `auth.allowedOrigins` is validated at startup: a malformed entry stops the server instead of silently disabling or
  broadening the check.

### 2.2 WebSocket Origin validation (`server/Security/WebSocketOriginPolicy.cs`)

- `/ws` checks the handshake's `Origin` header before accepting the socket; a page on another site gets **403** and
  nothing is upgraded. The refusal is logged with the offending origin.
- A handshake without `Origin` (non-browser client: live tests, desktop wrappers, bots) is allowed — browsers always send
  it and a web page cannot omit it.
- Comparison is exact scheme + host + port, case-insensitive, trailing slash ignored; `*` is rejected as an entry.
- An empty list disables the check; the startup log then says `WebSocket origin check disabled`.
- Covered by `server.tests/Security/WebSocketOriginPolicyTests.cs` (10 cases).

### 2.3 Session and reconnect behaviour (verified, not changed)

Existing Phase 1-3 policy, re-checked and tested in this phase:

| Rule | Implementation | Test |
| --- | --- | --- |
| Second live connection for one character is refused (no forced logout of the first) | `SessionAuthenticator.TryOpenSession` | `SessionAuthenticatorTests.SecondLiveConnection_IsRejected`, `SessionOwnershipBindingTests.SecondLiveConnectionForTheSameCharacter_IsRefused` |
| Reconnect inside the grace window reattaches the same session | same | `InsideGraceWindow_ReconnectReusesSession` |
| Reconnect after the window is refused and marked for cleanup | same | `ExpiredGraceWindow_IsRejectedAndMarkedForCleanup` |
| Reconnect from another address cannot hijack the session | `ReconnectAddressPolicy` | `ReconnectHijackTests` (7 cases) |
| Reconnect from another account / another character is refused | `SessionAuthenticator.TryOpenSession` binding checks | `SessionOwnershipBindingTests` |
| Abnormal close: socket dropped, state saved, account binding cleared, grace window kept | `Server.cs` `finally` block + `RunDisconnectedPlayerCleanupLoopAsync` | live E2E (§5), `CharacterSaveAckTests.ConnectionDropDuringSave_TheStartedWriteStillCompletes` |
| Unauthenticated socket may only send `AuthenticateRequest`; anything else closes it | `Server.cs` receive loop | live E2E |
| Ticket reuse is refused (single use, process memory only) | `AuthTicketStore.Redeem` | `AuthTicketStoreTests` |
| Login ticket expires (60 s default, clamped 5..300) | `AuthTicketStore` | `AuthTicketStoreTests`, live E2E with `ticketLifetimeSeconds` shortened |

The Phase 1-4 additions (login rate limit, save ACK) do not weaken any of the above: a refused handshake still closes
the socket, a rate-limited login issues no ticket, and a save never reads ids from the packet.

### 2.4 Remaining security risks

1. **No TLS in this repository.** Until the server is behind HTTPS, credentials and tickets travel in clear text on any
   non-loopback binding. The server warns at startup when `bindHost` is not loopback.
2. **`/auth/*` has open CORS (`Access-Control-Allow-Origin: *`).** The routes carry no cookies and use no ambient
   authority (a ticket must be presented in the socket handshake), so a hostile page can only *attempt* logins —
   which the rate limit and lockout now bound. Tightening CORS to `auth.allowedOrigins` is possible but would not add
   real protection without cookies; noted rather than changed.
3. **No HSTS / security headers** — those belong to the proxy/TLS terminator (§3).
4. **Rate limiting and lockout are process-local**: a restart clears counters, and several server instances behind a
   load balancer each keep their own. If the deployment scales out, the counters must move to a shared store.
5. **No certificate pinning / bot protection / WAF**; a determined attacker can still consume connection slots.
6. **Password recovery is not implemented** (see §4) — a lost password currently means a lost account.
7. **Account email/phone are not stored**, so no out-of-band verification or notification is possible yet.

## 3. Infrastructure work required for a real HTTPS/WSS deployment

These steps need a domain and a host; they are **not** done and nothing in the repository pretends otherwise.

1. **DNS**: point a name (for example `game.example.com`) at the server host.
2. **TLS certificate**: obtain one for that name (Let's Encrypt via `certbot`, or the hosting provider's managed
   certificate). Renewal must be automated (`certbot renew` timer).
3. **Reverse proxy in front of Kestrel** (nginx example):

```nginx
server {
    listen 443 ssl http2;
    server_name game.example.com;

    ssl_certificate     /etc/letsencrypt/live/game.example.com/fullchain.pem;
    ssl_certificate_key /etc/letsencrypt/live/game.example.com/privkey.pem;
    ssl_protocols TLSv1.2 TLSv1.3;

    add_header Strict-Transport-Security "max-age=31536000; includeSubDomains" always;

    location /auth/ {
        proxy_pass http://127.0.0.1:1337;
        proxy_set_header Host $host;
        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto https;
    }

    location /ws {
        proxy_pass http://127.0.0.1:1337;
        proxy_http_version 1.1;
        proxy_set_header Upgrade $http_upgrade;
        proxy_set_header Connection "upgrade";
        proxy_set_header Host $host;
        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
        proxy_read_timeout 3600s;   # game sockets are long-lived; the server pings every 1 s
        proxy_send_timeout 3600s;
    }
}

server {
    listen 80;
    server_name game.example.com;
    return 301 https://$host$request_uri;
}
```

4. **Server settings for proxy mode**:

```json
"bindHost": "127.0.0.1",
"auth": { "trustedProxies": ["127.0.0.1"], "allowedOrigins": ["https://lay0411-svg.github.io"] }
```

   Keep `bindHost` loopback so only the proxy reaches Kestrel; the proxy is trusted for `X-Forwarded-For` only.
5. **Client**: `AuthClient` and `NetworkManager` currently use `http://` and `ws://`. Pointing them at an HTTPS host
   requires scheme selection by page protocol (`https:` → `https://` + `wss://`). This is a code change that has no
   effect until such a host exists; it was **not** applied blindly to avoid breaking the loopback dev flow.
6. **Verify after deployment**: `curl -I https://…` (HSTS header), a `wss://` handshake from the published page, and a
   handshake from a disallowed origin returning 403.

## 4. Password recovery design (not implemented — no verification channel exists)

Current account structure (`accounts` table, schema v3):

| Column | Present | Usable for recovery? |
| --- | --- | --- |
| `account_id` | yes | identity only |
| `username` / `username_normalized` | yes | login identifier; not a contact channel |
| `password_hash` | yes | PBKDF2-SHA512 |
| `role` | yes | authority |
| `created_at_utc`, `updated_at_utc`, `last_login_at_utc` | yes | bookkeeping |
| **email** | **no column** | — |
| **phone number** | **no column** | — |
| email/phone verification record | none | — |

Because the schema stores no verified contact channel, **no self-service reset can be built honestly**: any
"recovery" would have to trust something the user types (an unverified address), which is exactly how accounts get
stolen. Per the brief, no recovery flow, no security question and no "secret" was invented. The design below is the
proposal for a later phase.

### 4.1 Proposed design (when a contact channel is added)

1. **Schema (v4)**: `account_contacts (account_id, kind ['email'|'phone'], value_normalized, verified_at_utc,
   verification_token_hash, verification_expires_utc)` — one row per channel, unique on `(kind, value_normalized)`.
2. **Enrollment**: an authenticated user adds an address/number; the server sends a one-time code (6 digits, 10 min,
   stored as a hash, attempt-limited) through an out-of-band provider (SMTP / SMS). Only a verified row can be used for
   recovery.
3. **Reset request**: `POST /auth/password-reset/request` with a username. Response is **always** the same generic
   message (no account enumeration). If a verified channel exists, a single-use token (256-bit, 15 min, stored hashed,
   one row per request) is sent to it.
4. **Reset completion**: `POST /auth/password-reset/complete` with token + new password. The token is atomically
   consumed (same pattern as `AuthTicketStore.Redeem`), the password is validated by `AccountRules`, the hash is
   replaced, **all outstanding login tickets for the account are dropped**, and `last_login_at_utc` is left alone.
5. **Abuse limits**: reuse the login guard (per-address request budget) plus a per-account cap of 3 reset requests per
   hour; every request is logged without the token or address.
6. **Notifications**: on a successful reset, notify the old channel "your password was changed" — the only defence if an
   attacker controls the mailbox.
7. **Operational fallback**: until (1)–(6) exist, password recovery is a manual operator action (identity check plus
   direct hash replacement with an audit log entry), which is why it must not be automated in app code.

Adding the `account_contacts` table and the reset endpoints is a separate phase; nothing in this phase writes an email,
phone number or recovery answer anywhere.

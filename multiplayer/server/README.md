# Multiplayer Server

An authoritative multiplayer game server written in **C# / .NET 10**, designed as a base to build MMORPG projects on top of. It runs the full game simulation (movement, combat, spells, inventory, monster AI, NPCs, world transfers, chat) on the server and synchronises every connected client over **WebSockets** using **Protobuf** binary messages.

The matching browser client lives in [`multiplayer/mp-client`](../mp-client). See **[`mp-client/README.md`](../mp-client/README.md)** for how to run it, protobuf codegen, and how it differs from single-player.

---

## Tech Stack

| Technology | Purpose |
|------------|---------|
| [C# / .NET 10](https://dotnet.microsoft.com/) | Server runtime and language |
| [ASP.NET Core WebSockets](https://learn.microsoft.com/aspnet/core/fundamentals/websockets) | Transport |
| [Google.Protobuf](https://protobuf.dev/) | Wire format (shared `.proto` schemas in [`multiplayer/proto`](../proto)) |

Communication between client and server runs over a single **WebSocket** connection per player. Every game message is a length-delimited **protobuf** `ClientMessage` / `ServerMessage` payload. The only HTTP routes are three small JSON endpoints for the account handshake (`POST /auth/register`, `POST /auth/login`, `POST /auth/characters`) described under Phase 1-3 below. See [`CLIENT_SERVER_SYNC.md`](../docs/CLIENT_SERVER_SYNC.md) for the message catalogue and the prediction / authority split.

---

## Prerequisites

- [.NET SDK 10](https://dotnet.microsoft.com/download) (the project targets `net10.0`)

---

## Quick Start

```bash
cd multiplayer/server
dotnet run
```

The server binds `bindHost`:`port` from [`Config/Settings.json`](./Config/Settings.json) — both default to a local-only setup (`127.0.0.1:1337`), so a dev server is **not** reachable from the internet. Point the multiplayer client (it defaults to `localhost`) at it, sign in with an account username/password, and connect. To expose it deliberately (a container, a private LAN test), set `bindHost` to `0.0.0.0`; the server logs a warning when the listener is not loopback-only, because the login endpoint sends credentials and tickets over plain HTTP — put TLS in front of any real deployment.

---

## Server Configuration

All runtime behaviour — port, world layout, tick rate, view radii, anti-cheat tolerances, monster defaults, thread pinning, ping policy — is driven from JSON files in [`Config/`](./Config):

- `Settings.json` — engine-wide knobs (listener `port`/`bindHost`, `charactersDirectory`, `auth` account store, timing, anti-cheat)
- `GameWorlds.json` — map list and per-world worker pinning
- `Monsters.json`, `NPCs.json`, `Items.json`, `Spells.json` — content catalogs

See [`SERVER_CONFIGURATION.md`](../docs/SERVER_CONFIGURATION.md) for the exhaustive reference on every field and how it is validated at startup.

---

## Features

The server implements a complete MMORPG gameplay loop with authoritative simulation and the usual MMO safety nets:

- **Grid-based authoritative movement** with client-side prediction + server reconciliation ([`MOVEMENT_SYSTEM.md`](../docs/MOVEMENT_SYSTEM.md)).
- **Server-authoritative visibility tracking** — per-player "in range" sets for players, monsters, NPCs, ground effects, and ground items, updated on every tile step ([`SERVER_VISIBILITY_TRACKING.md`](../docs/SERVER_VISIBILITY_TRACKING.md)).
- **Combat** — melee, bow, ranged, PvP, PvM, MvM with stun/knockback/interrupt semantics ([`COMBAT_SYSTEM.md`](../docs/COMBAT_SYSTEM.md)).
- **Spells and ground effects** — cast start/commit phases, AoE, directional AoE, ticking ground effects ([`SPELL_CASTING_SYSTEM.md`](../docs/SPELL_CASTING_SYSTEM.md)).
- **Inventory, equipment, ground loot** — bag state, drop/pickup, per-cell ground stacks ([`INVENTORY_AND_ITEMS_SYSTEM.md`](../docs/INVENTORY_AND_ITEMS_SYSTEM.md)).
- **Monster AI** — wander, chase, allegiance pairing, damage aggro, stunlock, spell casts, ranged attacks ([`SERVER_MONSTER_AI.md`](../docs/SERVER_MONSTER_AI.md)).
- **Multiple maps with world transfer** — each map runs as its own single-threaded actor, with a dedicated `GlobalWorld` for cross-map features like chat ([`SERVER_THREADING_AND_PACKET_FLOW.md`](../docs/SERVER_THREADING_AND_PACKET_FLOW.md)).

### Anti-hack guards (timing-based)

The server never trusts the client for gameplay-affecting state. Client packets go through timing and positional validation before they can mutate the world:

- **Movement cadence** — the interval between `RequestMovement` packets is compared against the server's view of the player's movement speed (plus `antiHackTimingLagFactor` tolerance for jitter). Repeated violations apply server-forced paralysis and a chat warning.
- **Anti-teleport** — the reported `cur` cell must be within `maxCellsJumpDistance` of the server cell, and the destination must be exactly one Chebyshev step from the **server** cell (not from a stale client `cur`). Stale / duplicate packets are dropped.
- **Spell cast timing** — `SpellCastRequest` is rejected if it arrives too early vs `castSpeedMs` + observed ping variance (`SpellCastFailed` is sent back).
- **Combat range** — attack packets are validated against server positions and server-held attack range; out-of-range hits are dropped silently.
- **Ping liveness** — missed ping intervals or excessive RTT variance (`ping.allowedVariance` over `ping.varianceSampleSize` samples) disconnect the player.

See [`CLIENT_SERVER_SYNC.md`](../docs/CLIENT_SERVER_SYNC.md) for the full guard table and how to intentionally desync a client via **Sync with server** to exercise every guard path.

### Admin (GM) authority

The multiplayer client ships developer dialogs that rewrite the local player's combat numbers, teleport anywhere, create items, summon monsters/NPCs, wipe the map, occupy cells, and change the weather. A modified client can send any packet, so the **server** decides who may use them:

- **GM authority comes from the server's account record** (Phase 1-3): an account whose `accounts.role` is `'gm'` is a GM. `Config/Settings.json` → `admin.gmNetworkIds` is still honoured as server-side policy, but it is now matched against the stored **account username** — nothing the client sends can name an allowlist entry. **Both are empty/player by default, so nobody is a GM.**
- At the WebSocket handshake the flag is resolved once in [`Admin/GmAccess.cs`](./Admin/GmAccess.cs) from the account the ticket proved, put on `PlayerSession.IsGm`, carried into the world as `GameWorldPlayer.IsGm`, and never settable from a packet. Reconnects re-resolve it; a world transfer carries it (`TransferPlayerInMessage.IsGm`).
- `GameWorld.HandleClientPacket` checks `GmAccess.RequiresAdmin` **before** dispatching, so the handler never runs for a non-GM player: the packet is logged (`Rejected admin packet … from non-GM player …`) and dropped, with one `SendMessage` notice per connection.

Admin-only payloads: `ChangePlayerAttackDamage`, `ChangePlayerAttackRange`, `ChangePlayerAttackSpeed`, `ChangePlayerAttackStunDuration`, `ChangePlayerCastSpeed`, `ChangePlayerMovementSpeed`, `PlayerTeleportRequested`, `CreateItemRequest`, `SummonMonsterRequested`, `KillAllMonstersRequested`, `SummonNpcRequest`, `KillAllNpcsRequest`, `MakeServerCellOccupiedRequest`, `WeatherChangeRequest`.

Everything else stays available to normal players: movement, run/walk and attack modes, attack type / dash-attack preferences, appearance, bag + equipment + drop/pickup, spell casts, melee and ranged attacks, resurrection, chat, ping, logout, and portal travel (`WorldChangeRequest`, which is different from the GM free-teleport packet).

### Accounts (Phase 1-1)

The server owns an **account store** and, since Phase 1-3, the WebSocket handshake authenticates against it with a one-time ticket. See Phase 1-3 below for the handshake.

- **Where** — `Config/Settings.json` → `auth.databasePath`, default `Data/arcania.dev.db`. Like `Chars.dev`, that path is in `.gitignore`, so development accounts (and any real ones) never become part of a commit. The schema is applied on every boot, idempotently and in one transaction.
- **Schema** — `accounts` (`account_id`, `username`, `username_normalized` **unique**, `password_hash`, `role` `'player'`/`'gm'` with a `CHECK` and a `'player'` default, `created_at_utc`, `updated_at_utc`, `last_login_at_utc`) plus `schema_meta`, which stores `schema_version` (currently `2`; version 1 was the account table alone, version 2 adds the character table described below). Columns are the portable subset a PostgreSQL move keeps; timestamps are ISO-8601 UTC strings.
- **Password storage** — PBKDF2-HMAC-SHA512 from the .NET runtime, 210,000 iterations, a fresh 16-byte random salt per password, a 32-byte key, and `CryptographicOperations.FixedTimeEquals` for comparison. The stored string is self-describing — `$pbkdf2-sha512$v1$i=210000$<salt>$<key>` — so the cost can be raised later without invalidating existing hashes; a successful login that verifies an older-cost hash rehashes it in place. Argon2id was considered and rejected for now: the only reachable .NET package is unmaintained, and callers only see `IPasswordHasher`, so swapping it later touches one class.
- **Service** — `Auth/IAuthService` (`RegisterAsync`, `LoginAsync`) over `Persistence/IAccountRepository`; the SQLite implementation is one class behind that interface. Characters hang off the same store through `account_id` (see below). Registration always creates a `Player`: a self-service signup cannot ask for GM authority, which Phase 1-4 will grant server-side.
- **Usernames** are trimmed, Unicode-normalized (KC), and compared case-insensitively — `Hero`, `hero`, and `ＨＥＲＯ` are one account, and the unique index settles registration races rather than a read-then-write check.
- **Failed logins** are indistinguishable: unknown account, wrong password, and an unparseable username all return `Invalid username or password.`, and a login with no stored hash to check still verifies against a throwaway hash so response timing does not reveal which usernames exist.

### Characters (Phase 1-2)

Characters live in the same database as accounts and belong to an account. Since Phase 1-3 this store is the single source of truth for loading and saving characters.

- **Schema (version 2)** — `characters`: `character_id` (opaque server-generated GUID in text, primary key), `account_id` (NULL only while a migrated legacy character is unclaimed; foreign key to `accounts`), `legacy_network_id` (**unique**, the save file it came from), `character_name`, `character_name_normalized`, `state_json`, `is_legacy_unclaimed`, `created_at_utc`, `updated_at_utc`, `last_played_at_utc`. A `CHECK` keeps `account_id` NULL exactly when `is_legacy_unclaimed = 1`. An existing Phase 1-1 database upgrades in place: the migration runs as one transaction, records `schema_version = 2`, and leaves every account row untouched.
- **Ownership is in the query.** `Persistence/ICharacterRepository` (`FindOwnedAsync`, `ListByAccountAsync`, `SaveOwnedAsync`, `CreateAsync`, `FindUnclaimedAsync`, `FindByLegacyNetworkIdAsync`, `RegisterLegacyAsync`) puts `account_id = @accountId` in every account-scoped statement, so another account's character id — or an unclaimed one — answers exactly like an id that was never issued. `Characters/CharacterService` checks ownership again before saving, and the `UPDATE` carries `account_id` a second time. A client id or a character name is never used as proof of ownership.
- **A save cannot rename a character.** Whatever `CharacterName` a caller puts in the state is replaced with the stored name, the same rule the JSON path already applies on login.
- **Names** are canonicalized like usernames (`PlayerIdentity.TryNormalizeCharacterName`, then a KC + lower-case key) and a name is unique among owned characters; two *unclaimed* legacy files may share one, because a migration must not drop data to satisfy a constraint that did not exist when they were written.
- **Legacy saves are preserved, not adopted.** `Characters/LegacyCharacterMigrator` runs at boot, copies the whole `charactersDirectory` to `Chars.dev.backup.<UTC timestamp>` and verifies every copy by SHA-256 **before** writing anything, then registers each `*.json` as an unclaimed row (`account_id` NULL). It never guesses an owner. Running it again skips what is already registered, so a character saved since the last run is never rolled back to an older snapshot, and no second backup is taken. Failures are logged, not fatal.
- **Recovery** — `LegacyCharacterMigrator.RestoreBackup(backupDirectory, charactersDirectory)` copies the backup over the live files and verifies each copy by SHA-256; it changes no database row, so a restored file keeps pointing at the same unclaimed character.
- **Legacy files are no longer read or written by the game** since Phase 1-3: they stay on disk (with the migrator's backup) for recovery and reference only.

### Accounts, tickets, and the WebSocket handshake (Phase 1-3)

The handshake no longer trusts anything the client says about who it is. `AuthenticateRequest.id` and `AuthenticateRequest.character_name` were removed from the protocol (`reserved 1, 2`) and replaced by a one-time ticket and an owned character id.

1. **HTTP login** — `POST /auth/login` with `{ "username", "password" }`. Credentials are checked by `Auth/IAuthService`. Only on success does `Auth/LoginTicketService` ask `Auth/AuthTicketStore` for a ticket and return `{ ticket, expiresAtUtc, accountId, username, role, characters: [{ characterId, name }] }`. A failed login returns `401` with the same generic message and issues no ticket. `POST /auth/register` creates a `player` account. `POST /auth/characters` re-verifies the same credentials and creates a character for that account (a ticket is single-use for the handshake and is never reused as a session token).
2. **Ticket** — 256 bits from `RandomNumberGenerator.GetBytes(32)`, unpadded base64url (43 chars), bound to `AccountId`, lifetime `auth.ticketLifetimeSeconds` (default 60 s, 5–300). The store is a process-local `ConcurrentDictionary` keyed by the SHA-256 digest of the ticket, so the plaintext is never stored or logged, and an **in-memory store means a server restart invalidates every earlier ticket**. `Redeem` checks expiry and consumes the entry with an atomic `TryRemove(KeyValuePair)` so concurrent attempts on one ticket have exactly one winner; a reused, unknown, malformed, or expired ticket is refused.
3. **WebSocket handshake** — the client sends `AuthenticateRequest { ticket, character_id }`. `Auth/ConnectionAuthenticator` redeems the ticket (getting the account id), re-reads the account row, loads the character through `CharacterService.LoadAsync(accountId, characterId)` — whose query carries `account_id = @accountId`, so another account's character, an unclaimed legacy character, or a made-up id all fail with `No such character for this account.` — and pins the character name to the stored row (a name inside `state_json` cannot rename it). The ticket is spent even when the character check fails. An unauthenticated socket can send nothing but `AuthenticateRequest`; anything else disconnects it, and a second `AuthenticateRequest` on an authenticated socket disconnects it too.
4. **Session binding** — the session key is the server-verified `character_id` (never a client id). `PlayerSession` carries `AccountId`, `CharacterId`, `IsGm`, and `CharacterName` (from the row). On socket close the account/character binding is cleared from the grace-window session, so coming back requires a fresh ticket; a reattach must present the same account and character and comes only from the authenticating address.
5. **Character ownership and saves** — reads and saves go through `CharacterService` with the session's `AccountId` + `CharacterId`. `SavePlayerStateAsync` returns/logs the `CharacterSaveResult`; a refusal or exception is logged, never reported as success. The current protocol has no client-initiated save message: saves happen server-side on socket close, world transfer, and orderly shutdown. Legacy JSON files are never deleted or overwritten.
6. **JSON vs SQLite audit** — `Characters/CharacterStoreAudit` runs read-only at startup and compares every JSON file in `charactersDirectory` with its row (registered, identical, drifted, unregistered, skipped, legacy rows without a file). It never resolves a conflict by overwriting; drift is reported for an operator.
7. **Not in this phase — claiming a legacy (unclaimed) character.** An unclaimed row (`account_id` NULL) is refused for every account. Attaching one to an owner needs a separate proof-of-ownership design (there is no per-character secret or verified contact in the current system); no guessing is done at login or startup.

HTTP response details: `201` register/character created, `400` invalid username/password/character name, `409` username or character name taken, `401` invalid credentials. CORS is open (`Access-Control-Allow-Origin: *`) because the browser client is served from another origin and the API uses no cookies.

### Login protection, save ACK, origins and operations (Phase 1-4)

- **Login rate limiting and lockout** — `Auth/LoginAttemptGuard` keeps a per-address request budget (`auth.loginRateLimit.ipMaxRequests` per `ipWindowSeconds`, all attempts counted atomically) and a per-account-name failure lockout (`accountMaxFailures`, `accountLockSeconds`, lifting automatically). A successful login clears that account's failures. Both limits answer with the same `429` + `Retry-After` and the same message, whether or not the account exists, so the limit cannot be used to enumerate accounts. The client address is the socket peer unless it is a configured `auth.trustedProxies` entry, in which case `X-Forwarded-For` is walked right-to-left past trusted hops (`Auth/ClientIpResolver`).
- **Character save ACK** — `ClientMessage.save_character_request` (`request_id`, `client_sequence`, `expected_version`) is answered with `ServerMessage.save_character_ack` (`request_id`, `success`, `save_version`, `result`, `client_sequence`, `message`). `Characters/CharacterSaveCoordinator` validates the request, replays a cached ACK for a repeated `request_id` (no second write), enforces a sliding-window save limit, refuses older client sequences, checks `expected_version`, captures the server-authoritative state, and writes it conditionally on the version just read — an auto-save that lands first (disconnect, world transfer) wins and the request answers `STALE_VERSION`. Saves for one character are serialized, and a write that has started completes even if the connection drops. Schema version 3 adds `characters.save_version`, incremented by every save, so versions survive a restart.
- **The client only marks saved on a success ACK.** `mp-client` `CharacterSaveManager` tracks `idle/saving/saved/retryable`; a failure or a dropped connection leaves it retryable and a stale-version ACK refreshes the expected version for the retry. The Controls dialog has a **Save Character** button and a status label; logging out requests a save first.
- **WebSocket Origin validation** — `/ws` refuses the upgrade (`403`) for a page whose `Origin` is not in `auth.allowedOrigins`; a handshake without `Origin` (non-browser client) is allowed, and an empty list disables the check with a loud startup log.
- **Operations** — see [`docs/OPERATIONS_SECURITY.md`](./docs/OPERATIONS_SECURITY.md) for the investigated deployment (loopback Kestrel, gh-pages client, no domain/certificate), the dev-vs-proxy configuration split, an nginx TLS/HSTS reverse-proxy sample, the session/reconnect rules with their tests, the remaining risks, and the password-recovery design (the `accounts` table has no email/phone/verification column, so no reset flow was invented).
- **Legacy JSON vs SQLite drift** — [`docs/CHARACTER_STORE_RECONCILIATION.md`](./docs/CHARACTER_STORE_RECONCILIATION.md) records the `ws-saved` / `ws-tester` investigation (field-level differences, hashes, timestamps) and a backup-first manual reconciliation procedure; `tools/character_store_diff.py` reproduces the comparison read-only.
- **Live E2E** — `tools/e2e/live_e2e.py` drives the 14-step scenario plus the security surface against a running server; `mp-client/e2e/browser_e2e.js` does the same through the built client in headless Chromium (desktop and iPhone-13 emulation).

### Character growth: level, experience, HP/MP, defense (Phase 2-1)

- **Level 1 is the character the server already had** — HP 1000, MP 100, attack 100, defense 0 — so every existing save becomes a level-1 character instead of getting weaker. Growth per level: max HP +20, max MP +10, attack +3, defense `floor(level / 5)` points where each point is 2% incoming damage reduction (capped at 60%), up to level 50 (HP 1980 / MP 590 / attack 247 / 10 points = 20%).
- **Experience is data, growth is a pure function** — `Config/Levels.json` holds the fixed table `need(L) = floor(100 * L^1.6)` (level 1→2 = 100, level 50 reached at 979,397 total, last row 0); `Leveling/LevelRules` derives every stat from the level. `settings.leveling.maxLevel` must match the table and `settings.leveling.expRate` multiplies monster experience (1.0 live, 10–100 for verification).
- **Monster experience lives in `Monsters.json`** (`exp`, fallback `monsterDefaults.exp`) next to the tier HP and damage; the 12 monsters actually placed in a world (`aresden`, `elvine`, `promiseland`) reward 10…1,207 experience with the designed HP/damage. A dwell monster whose reward is 0 logs a startup warning.
- **Experience is granted exactly once, from the death hook** — every player-sourced hit records the attacker on the monster (`GameWorldMonster.RecordPlayerDamageCredit`), and `MonsterVisibility.BroadcastMonsterDied` — the single death fan-out, reached only on the transition to 0 HP — pays the credited player through `Helpers/Progression`. GM `killAllMonsters` and GM summons carry no reward, so neither pays out.
- **The server decides every number** — `GameWorldPlayer.AddExperience` applies level-ups (a single area kill can cross several), raises max HP/MP by the growth step, carries that increase into the current values, adds the 10% level-up heal, and stops at level 50 with experience capped. No client packet carries a level or experience value; stat packets stay GM-only.
- **Incoming damage** — the target's level reduction is applied in one place for monster melee, monster spells, player attacks and ground effects, so the number the client shows equals the HP actually lost (minimum 1).
- **Persistence** — `PlayerPersistenceState` gains `Level`, `Exp`, `Hp`, `Mp` and `DamageOverride` at the end with defaults, so saves written before Phase 2-1 still load (level 1, full HP/MP, and a legacy `Damage` of 100 becomes "derive attack from level" while any other value stays a GM override). `DamageOverride` 0 means "from level"; a GM slider value above 0 is kept.
- **Wire and client** — `InitialState` carries level/exp/exp_next/mp/max_mp/defense/damage_reduction_percent, `HpUpdated` carries mp/max_mp, and the server sends `PlayerProgress` (full snapshot), `ExpGained` and `LevelUp` (one per level, with that level's stats). `mp-client` renders the HUD (level badge, experience bar with numbers, HP and MP gauges, level-up banner) from those snapshots only, and shrinks to a slim bottom bar on 390×844 and 844×390 screens.

### Combat resources: spell MP and HP/MP potions (Phase 2-2)

- **Every spell has a price in `Spells.json`** (`mpCost`): 8 for Energy Bolt up to 60 for Mass Blizzard, 30 for Invisibility and 35 for Berserk. `Config.BuildSpellCatalog` rejects a negative or absurd value at startup, and `InitialState` passes the number to the client for display only.
- **MP is spent by the server, once, at the moment the cast succeeds** (`Casting.HandleSpellCastRequest`): after the pending spell, the cast-bar timing and the camera-range checks pass, and before any effect is resolved. Every refusal (no pending spell, cast bar not finished, unknown spell, target out of range, not enough MP) returns earlier, so a refused cast never costs mana. The pending spell is cleared at the same point, which is what makes a replayed or duplicated `SpellCastRequest` fail without a second charge.
- **Not enough MP is told, not guessed** — `HandleSpellCastStartRequest` refuses before the cast bar starts (no animation, no invisibility break) with `SpellCastFailed { reason: NOT_ENOUGH_MP }`; the client shows "Not enough MP!" and disables the Cast button while its last server snapshot is below the price. No packet from a client carries an MP value.
- **The new MP reaches the HUD immediately** as `HpUpdated` (mp/max_mp) right after the deduction.
- **Potions are data too** (`Items.json` `restoreHp` / `restoreMp`): Red 150 / Big Red 400 / Super Red 800, Blue 40 / Big Blue 100 / Super Blue 200. `Config.BuildItemCatalog` rejects a restore on anything that is not a consumable misc item, and `InitialState` sends the amounts so the inventory tooltip can show them.
- **One unit is spent only when it does something** (`Helpers/Consumables`): a dead character, an unknown uid, a non-consumable, an item with no restore configured (the stamina potions and food have no modelled effect yet) and a potion whose gauge is already full are all refused with the item kept. Healing is clamped at max HP/MP, never revives, and a successful use sends the inventory delta plus `HpUpdated` and `PlayerProgress`.
- **Kill rewards stay single-owner** — the credited attacker is the last player-sourced hit (melee, spell or ground-effect tick). With several attackers the killing blow takes the whole reward and the others get nothing; party play and contribution sharing do not exist yet.

### Monster loot and ground-item pickup (Phase 2-3)

- **Loot is data, grouped by tier** — `Config/DropTables.json` holds four shared tables (`minion`, `veteran`, `elite`, `boss`) and every monster in `Monsters.json` names one with `dropTable` (or carries its own `drops` rows). A row is `{ itemId, chance (0–1), minQuantity, maxQuantity }` and the six potions are spread across the tiers: Red/Blue from minions, Big Red/Big Blue from veterans, Super Red/Super Blue from elites and bosses. `Config.BuildDropTableCatalog`, `ValidateMonsterDropReferences` and `ResolveMonsterDrops` reject an unknown item or table, a chance outside 0–1, an inverted or oversized quantity range, and a monster that defines both `drops` and `dropTable` — the server refuses to start instead of silently dropping nothing. `monsterDefaults.dropRate` multiplies every chance (1.0 designed, 0 disables loot) and `inventory` sets the bag and pickup rules.
- **The roll is server-authoritative and injectable** — `Helpers/MonsterDrops.Roll` takes an `IDropRandom` (production: `SystemDropRandom`, tests: a scripted one), rolls each row independently and clamps the quantity to the stack limit. No client packet carries an item id, a quantity or a chance; `createItemRequest` stays GM-only.
- **One death, one roll** — `MonsterDrops.AwardKillDrops` runs from `MonsterVisibility.BroadcastMonsterDied`, the same single fan-out that pays experience, which only reports the transition to 0 HP once. A corpse cannot be farmed and a kill cannot pay twice.
- **No abnormal rewards** — a drop needs a player killing blow (`GameWorldMonster.KillingBlowPlayerId`). GM-summoned monsters carry `AllowsDrops = false`, and GM `killAllMonsters` calls `SuppressRewards()` first, so an admin wipe pays neither experience nor loot even for a monster a player had already damaged. Monsters killed by other monsters have no credit and drop nothing.
- **Pickup is validated step by step** — `PlayerItemPickupRequested` now carries the cell and the ground instance id (`player_item_pickup_requested.x/y/item_uid`; omitting them means "the top item on my own cell", the old behaviour). `GameWorld.HandlePlayerItemPickupRequested` checks, in order: alive → cell in bounds → cell within `inventory.pickupRangeCells` (default 1) → the cell still holds an item → the named instance is still the top item there → the bag can take it (`inventory.maxBagSlots`, `inventory.maxStackQuantity`). Nothing is removed from the ground until all of that passes, so a refusal (with a `SendMessage` notice for a full bag or an item out of reach) leaves the item exactly where it was.
- **One winner, no double pay, no lost loot** — the world runs on one worker thread and the take is a single remove-then-add keyed on the item's unique instance id, so a second request in the same dispatch or a replayed packet finds nothing to take. If the bag add somehow failed after the removal the item is put back, so a failed pickup can never delete it. The removal is broadcast with `GroundStatesLeftRange` (and the next stack entry with `GroundStatesEnteredRange`) right after the inventory delta.
- **Client** — `mp-client` renders dropped stacks from the existing ground-state packets. Clicking a ground item walks the player to it and takes it on arrival (the server re-checks the cell and the instance); the HUD/inventory update from the server's `ItemAddedToBag` delta, and the item is persisted with the rest of the bag on the next save.

## Tests

The xUnit suite lives in [`multiplayer/server.tests`](../server.tests) and drives the real server types in-process (no socket required):

```bash
dotnet test multiplayer/server.tests
```

| File | Covers |
|------|--------|
| `GmAccessTests` | which payloads require GM, allowlist matching (case/whitespace), default-deny settings |
| `GmPacketSecurityTests` | every admin packet from a non-GM player leaves player/world state untouched, while a GM's identical packet applies |
| `GameplayRegressionTests` | join + initial state, movement and collision, monster combat and death, spell cast, items (create/equip/unequip/drop/pickup), chat, save round-trip, reconnect, disconnect cleanup |
| `SessionAuthenticatorTests` | session creation, duplicate connection, reconnect grace window, GM resolution on authenticate |
| `Auth/AccountRulesTests`, `Auth/PasswordHasherTests` | username/password policy, canonical username form, hash format and fresh salt, malformed-hash handling, rehash signal |
| `Auth/AuthServiceTests` | register/login against a real SQLite file, duplicate and case/Unicode variants, generic failure message, last-login stamping, rehash on login |
| `Persistence/AccountSchemaTests` | schema creation and idempotency, role default and `CHECK`, unique username index, column round-trip |
| `Auth/AuthBootstrapTests` | `auth` settings defaults, gitignore of the database, path resolution, repeated startup keeps accounts |
| `Persistence/CharacterSchemaMigrationTests` | Phase 1-1 database upgrades to version 2 in place, repeated startup, a failed migration rolls back and keeps the accounts |
| `Characters/CharacterRepositoryTests` | id generation, name uniqueness among owned characters, another account's character refused for read and save with the row unchanged, unclaimed legacy rows unreachable by any account, duplicate legacy registration refused, ownership survives reopening the file |
| `Characters/CharacterServiceTests` | create/find/list/save use cases, every persisted field round-trips, a save cannot rename, refusals leave the stored row untouched, ownership survives a restart |
| `Characters/LegacyCharacterMigratorTests` | every field of a real save file survives, verified backup before writing, idempotent re-run does not overwrite, non-character and non-JSON files skipped, case-variant file names collapse to one row, restore from backup |
| `Characters/CharacterBootstrapTests` | startup creates schema v2, migration runs on the save directory, second start registers nothing new, same database file as the account store |
| `Auth/AuthTicketStoreTests` | 256-bit ticket format/entropy, account binding, single use, expiry boundary, missing/unknown/malformed rejected, 64-way concurrent redemption has one winner, restart forgets tickets, capacity eviction, digest-only storage |
| `Auth/LoginTicketServiceTests` | login issues a ticket only on valid credentials, lists only owned characters, wrong password/unknown user issue nothing, character creation requires credentials, register is always Player |
| `Auth/ConnectionAuthenticatorTests` | ticket + owned character succeeds, replay/expired/malformed refused generically, another account's character refused (and the ticket spent), unclaimed/unknown character refused, stored row name wins, missing account refused, GM from role or username allowlist only, forged ids cannot escalate, no ticket in outcomes |
| `SessionOwnershipBindingTests` | session stores account/character binding, clear on close, reattach requires same account/character, one live session per character |
| `Characters/CharacterStoreAuditTests` | JSON-vs-SQLite audit reports identical/drifted/unregistered/skipped/missing-file rows and never writes either side |
| `Leveling/CharacterGrowthTests` | level-1 baseline, experience and multi-level-ups, level-up growth and bonus heal, max-level ceiling, clamped abnormal stored values, kill experience paid once, damage reduction, save/reload, legacy-save migration, cross-account isolation, and the packaged level table versus the design formula |
| `Combat/CombatResourceTests` | packaged spell prices and potion restores, catalog validation, MP spent once at a successful cast, every refusal that must cost nothing, no client packet that can set HP/MP, potion heal/clamp/one-unit rules and their refusals, level attack and defense as they land on the wire, kill reward to the killing blow only with two attackers, potion and mana state across save/reload |
| `Drops/MonsterDropTests` | drop tables resolve for every configured monster and reject bad chances, broken quantity ranges, unknown items/tables and double configuration; the roll is per row with the rate multiplier and stack clamp; a kill drops its table on the death cell exactly once; GM summons and GM wipes drop nothing; pickup takes the exact instance, refuses out-of-range/dead/full-bag requests while keeping the item, merges stacks, has one winner under concurrency, ignores replayed packets and wrong instance ids, survives save/reload without duplication, and a picked-up potion still heals |

`Infrastructure/TestWorld` builds a real `GameWorld` from the repository configuration with captured outbound callbacks, so new tests (experience, level-up, stat allocation) only need `JoinPlayer` / `Send` / `Advance`.

### Anti-disconnect measures

Network blips are expected in a real MMO, not treated as the player logging out. When a session drops, the `PlayerSession` stays alive and the avatar **remains active in the game world** for `timings.disconnectTime` seconds (configurable). During this grace window:

- The player's entity keeps its grid occupancy and visibility membership so other players still see them.
- A fresh WebSocket connection that authenticates as the same session **reattaches** to the existing in-world character — no respawn, no re-entry, no state loss. Reattaching requires a fresh login ticket for the same account and character.
- The server still **snapshots persisted character data** when the socket closes (and on world transfer / orderly shutdown), now into the SQLite character store (`characters.state_json`) for the owning account. The grace window affects **whether the avatar stays in the world** for others, not whether the row is updated.
- A reattach is only accepted **from the address the session authenticated from**, and it must present the **same account and character**; a different address or a different character is refused and leaves the grace window untouched for the real client.

Only when the grace window elapses is the character fully removed from the world.

This mechanism doubles as an **anti-combat-logging** measure. A player who pulls the plug to escape a sticky situation — low HP in PvP, surrounded by monsters, mid-stunlock — does not vanish from the world. Their character stays on the map in a **vulnerable state** for the full grace window and can still be hit, killed, and looted exactly as if they were online. That makes an unauthorised disconnect **more harmful than staying logged in**, and removes the incentive to rage-quit out of bad fights.

### Bump prevention (course correction)

When two players race to the same destination cell, the naive approach is to bounce the loser back to their previous cell — which feels jarring and creates visible "pops". Instead, with `courseCorrection: true` (see [`Config/Settings.json`](./Config/Settings.json)), the server attempts to **slide the player into an adjacent free cell** in the same general direction and sends back a `PositionCorrected` packet. The step still happens, just sideways, which keeps movement fluid when two actors contest the same tile.

If no adjacent slot is free, the server falls back to a full `ResetPosition`.

Course correction is **best-effort**, not a guarantee. When ping is unusually high or the client's movement speed is very fast, the client can predict itself several cells past where a sideways slide would still look coherent — by the time the `RequestMovement` arrives, the client is already too far ahead for an adjacent-cell correction to resolve the divergence. In those cases the server falls back to a full `ResetPosition` to snap the client back to authoritative state before the desync grows further. The alternative (accepting an ever-growing drift) would compound into much larger position rubber-banding later, so the occasional reset is preferred.

---

## Authentication and persistence

The account handshake (Phase 1-3) is real, server-side authentication: username/password → one-time 256-bit ticket → account/character-bound session, with characters stored in SQLite and ownership checked on every read and save. What remains **not ready for a production internet deployment** is the transport (plain HTTP for the login endpoint, plain `ws://`), the loopback-default bind host, and the absence of email verification / password recovery / legacy-character claim. See the Phase 1-3 section above for the exact guarantees and limits; put TLS in front of the server and keep `bindHost` on loopback until then.

---

## Performance

Considerable care has been taken to keep the server **low-latency** and **high-throughput**, especially under the sustained allocation pressure typical of MMORPG tick loops:

- **Reduced heap pressure → fewer stop-the-world pauses.** Hot paths (packet dispatch, visibility diffs, movement, monster AI, protobuf encode/decode) reuse per-world scratch containers, rent buffers from `ArrayPool<byte>.Shared`, iterate via struct enumerators instead of boxed `IEnumerator`, and avoid LINQ entirely. Gen0 collections stay small, Gen2 promotion stays rare, and GC pauses do not translate into tick-time spikes. The runtime is configured with `GCLatencyMode.SustainedLowLatency` on startup.
- **Single-threaded worlds, multi-threaded server.** Each `GameWorld` (map) is a single-consumer actor — one worker thread owns its state and drains its bounded mailbox, which eliminates locks inside gameplay logic. At the same time, **multiple worlds can be distributed across multiple worker threads** (`threads.gameWorldWorkers` in `Settings.json`, with optional per-world pinning in `GameWorlds.json`), so modern multi-core CPUs are fully utilised. Worlds can be pinned to workers or load-balanced round-robin.
- **Bounded mailboxes with backpressure.** Incoming channels (`gameWorld.incomingMessagesQueueSize`) apply backpressure to producers instead of growing unbounded in memory. Mailbox batching (`incomingMessagesBatchSizePerDispatch`) prevents a flood of packets from starving sibling worlds on the same worker.
- **Zero-copy protobuf send path.** `enableZeroCopyProtobufTransfer` switches outbound encoding to `WriteTo(Span<byte>)` on a rented buffer, cutting temporary allocations on the send loop at the cost of a small throughput dip vs the `MemoryStream`/`CodedOutputStream` path — an explicit latency-vs-throughput trade-off.
- **Spatial grids, not `O(total players)` scans.** Visibility, chase, and broadcast operations all run against `PlayersSpatialGrid`, `MonstersSpatialGrid`, `NpcsSpatialGrid`, and `GroundStateTracker` — work scales with local density, not world size.
- **Prebuilt static wire messages.** Messages whose content is identical for every client (e.g. worlds list, monsters catalog) are serialised once at startup and reused, not rebuilt per connection.

For the full list of optimisations and where they live in the codebase, see [`SERVER_PERFORMANCE_OPTIMIZATIONS.md`](../docs/SERVER_PERFORMANCE_OPTIMIZATIONS.md).

---

## Stress Testing

Two sample stress-test reports are included. Both were run on an **Apple M1 MacBook Pro** with the server configured to spread simulated players uniformly across maps and within each map:

- [`Config/Settings.json`](./Config/Settings.json) `spawnInMiddle: false` — spawn search starts at a random tile instead of the map centre
- [`Config/Settings.json`](./Config/Settings.json) `spawnToRandomMap: true` — new clients are assigned a random world from the registered maps

The maps used were **Aresden**, **Elvine**, and **Promiseland**, each with their configured monster pits populated so the simulation matches a real server setup (AI ticks, visibility fan-out, ground effects, etc.).

Load is generated by [`tools/client-simulator.ts`](../../tools/client-simulator.ts), which spawns simulated WebSocket clients that authenticate, walk around, and ping the server just like real clients. Simulated clients are the most **expensive** load to drive because the server has to recompute visibility rectangles on every single tile step for every client (per [`SERVER_VISIBILITY_TRACKING.md`](../docs/SERVER_VISIBILITY_TRACKING.md)). The simulator runs until one of the simulated clients gets disconnected by the server — that point marks where the server can no longer sustain all connected clients and serves as the reported capacity.

Example command used for the reports below (run from [`tools/`](../../tools); see [`tools/README.md`](../../tools/README.md)):

```bash
pnpm run client-simulator --clients 5000 --minInterval 300 --maxInterval 400 --rampUpTime 60
```

### Report 1 — multi-threaded worlds, stream-based protobuf send

[`StressTestReport1.html`](../StressTestReport1.html)

- Each game world pinned to a **separate worker thread**
- `enableZeroCopyProtobufTransfer: false` (stream-based protobuf encode)
- **Sustained ~4 000 concurrent clients at ~10 000 req/s**

### Report 2 — single-threaded worlds, zero-copy protobuf send

[`StressTestReport2.html`](../StressTestReport2.html)

- All game worlds pinned to the **same worker thread**
- `enableZeroCopyProtobufTransfer: true` (span-based zero-copy encode)
- **Sustained ~3 500 concurrent clients** until server instability was observed

Both configurations are viable; the numbers illustrate the latency-vs-throughput trade-off exposed by `enableZeroCopyProtobufTransfer` and how much headroom you gain by spreading worlds across cores.

---

## Documentation

In-depth design docs live under [`multiplayer/docs/`](../docs):

| Document | Topic |
|----------|-------|
| [`SERVER_CONFIGURATION.md`](../docs/SERVER_CONFIGURATION.md) | Every field in every config file, validation rules, and defaults |
| [`SERVER_THREADING_AND_PACKET_FLOW.md`](../docs/SERVER_THREADING_AND_PACKET_FLOW.md) | Worker threads, world mailboxes, inbound/outbound packet flow |
| [`SERVER_PERFORMANCE_OPTIMIZATIONS.md`](../docs/SERVER_PERFORMANCE_OPTIMIZATIONS.md) | Allocation avoidance, GC tuning, hot-path patterns |
| [`SERVER_VISIBILITY_TRACKING.md`](../docs/SERVER_VISIBILITY_TRACKING.md) | Per-player "in range" sets, spatial grids, enter/leave broadcasts |
| [`CLIENT_SERVER_SYNC.md`](../docs/CLIENT_SERVER_SYNC.md) | Message catalogue, prediction vs authority, anti-hack guards |
| [`MOVEMENT_SYSTEM.md`](../docs/MOVEMENT_SYSTEM.md) | Grid movement, prediction, reconciliation, course correction |
| [`COMBAT_SYSTEM.md`](../docs/COMBAT_SYSTEM.md) | Melee, bow, ranged, PvP, PvM, MvM, stun/knockback/interrupt |
| [`SPELL_CASTING_SYSTEM.md`](../docs/SPELL_CASTING_SYSTEM.md) | Cast phases, AoE shapes, ground effects, cast-timing guards |
| [`INVENTORY_AND_ITEMS_SYSTEM.md`](../docs/INVENTORY_AND_ITEMS_SYSTEM.md) | Bag/equipment sync, drop/pickup, ground stacks |
| [`SERVER_MONSTER_AI.md`](../docs/SERVER_MONSTER_AI.md) | Monster state machine, chase/wander, allegiance, damage aggro |
| [`AUTHORIZATION_AND_STORAGE.md`](../docs/AUTHORIZATION_AND_STORAGE.md) | Demo auth handshake, `networkId`, `Chars/` JSON persistence, production caveats |

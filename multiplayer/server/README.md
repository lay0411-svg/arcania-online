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

Communication between client and server runs over a single **WebSocket** connection per player. Every message is a length-delimited **protobuf** `ClientMessage` / `ServerMessage` payload — no JSON, no REST. See [`CLIENT_SERVER_SYNC.md`](../docs/CLIENT_SERVER_SYNC.md) for the full message catalogue and the prediction / authority split.

---

## Prerequisites

- [.NET SDK 10](https://dotnet.microsoft.com/download) (the project targets `net10.0`)

---

## Quick Start

```bash
cd multiplayer/server
dotnet run
```

The server binds `bindHost`:`port` from [`Config/Settings.json`](./Config/Settings.json) — both default to a local-only setup (`127.0.0.1:1337`), so a dev server is **not** reachable from the internet. Point the multiplayer client (it defaults to `localhost`) at it and connect. To expose it deliberately (a container, a private LAN test), set `bindHost` to `0.0.0.0`; the server logs a warning when the listener is not loopback-only, because the bundled authentication trusts a client-supplied id.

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

- `Config/Settings.json` → `admin.gmNetworkIds` lists the client identities (the `id` field of `AuthenticateRequest`, persisted in the browser client's `localStorage` under `gameState.networkId`) that hold GM authority. **The list is empty by default, meaning nobody is a GM**; add your own id to use the developer dialogs.
- At authenticate the flag is resolved once in [`Admin/GmAccess.cs`](./Admin/GmAccess.cs) onto `PlayerSession.IsGm`, carried into the world as `GameWorldPlayer.IsGm`, and never settable from a packet. Reconnects re-resolve it; a world transfer carries it (`TransferPlayerInMessage.IsGm`).
- `GameWorld.HandleClientPacket` checks `GmAccess.RequiresAdmin` **before** dispatching, so the handler never runs for a non-GM player: the packet is logged (`Rejected admin packet … from non-GM player …`) and dropped, with one `SendMessage` notice per connection.

Admin-only payloads: `ChangePlayerAttackDamage`, `ChangePlayerAttackRange`, `ChangePlayerAttackSpeed`, `ChangePlayerAttackStunDuration`, `ChangePlayerCastSpeed`, `ChangePlayerMovementSpeed`, `PlayerTeleportRequested`, `CreateItemRequest`, `SummonMonsterRequested`, `KillAllMonstersRequested`, `SummonNpcRequest`, `KillAllNpcsRequest`, `MakeServerCellOccupiedRequest`, `WeatherChangeRequest`.

Everything else stays available to normal players: movement, run/walk and attack modes, attack type / dash-attack preferences, appearance, bag + equipment + drop/pickup, spell casts, melee and ranged attacks, resurrection, chat, ping, logout, and portal travel (`WorldChangeRequest`, which is different from the GM free-teleport packet).

### Accounts (Phase 1-1)

The server now owns an **account store**. The WebSocket handshake still trusts the id the client sends — Phase 1-3 moves it onto these accounts — so nothing a player does today changes; what exists now is the identity layer the later phases build on.

- **Where** — `Config/Settings.json` → `auth.databasePath`, default `Data/arcania.dev.db`. Like `Chars.dev`, that path is in `.gitignore`, so development accounts (and any real ones) never become part of a commit. The schema is applied on every boot, idempotently and in one transaction.
- **Schema** — `accounts` (`account_id`, `username`, `username_normalized` **unique**, `password_hash`, `role` `'player'`/`'gm'` with a `CHECK` and a `'player'` default, `created_at_utc`, `updated_at_utc`, `last_login_at_utc`) plus `schema_meta`, which stores `schema_version` (currently `2`; version 1 was the account table alone, version 2 adds the character table described below). Columns are the portable subset a PostgreSQL move keeps; timestamps are ISO-8601 UTC strings.
- **Password storage** — PBKDF2-HMAC-SHA512 from the .NET runtime, 210,000 iterations, a fresh 16-byte random salt per password, a 32-byte key, and `CryptographicOperations.FixedTimeEquals` for comparison. The stored string is self-describing — `$pbkdf2-sha512$v1$i=210000$<salt>$<key>` — so the cost can be raised later without invalidating existing hashes; a successful login that verifies an older-cost hash rehashes it in place. Argon2id was considered and rejected for now: the only reachable .NET package is unmaintained, and callers only see `IPasswordHasher`, so swapping it later touches one class.
- **Service** — `Auth/IAuthService` (`RegisterAsync`, `LoginAsync`) over `Persistence/IAccountRepository`; the SQLite implementation is one class behind that interface. Characters hang off the same store through `account_id` (see below). Registration always creates a `Player`: a self-service signup cannot ask for GM authority, which Phase 1-4 will grant server-side.
- **Usernames** are trimmed, Unicode-normalized (KC), and compared case-insensitively — `Hero`, `hero`, and `ＨＥＲＯ` are one account, and the unique index settles registration races rather than a read-then-write check.
- **Failed logins** are indistinguishable: unknown account, wrong password, and an unparseable username all return `Invalid username or password.`, and a login with no stored hash to check still verifies against a throwaway hash so response timing does not reveal which usernames exist.

### Characters (Phase 1-2)

Characters now live in the same database as accounts, and a character belongs to an account — but **login still runs on the client-supplied id until Phase 1-3**, so the game itself behaves exactly as before. What this phase adds is the structure the ownership switch will stand on.

- **Schema (version 2)** — `characters`: `character_id` (opaque server-generated GUID in text, primary key), `account_id` (NULL only while a migrated legacy character is unclaimed; foreign key to `accounts`), `legacy_network_id` (**unique**, the save file it came from), `character_name`, `character_name_normalized`, `state_json`, `is_legacy_unclaimed`, `created_at_utc`, `updated_at_utc`, `last_played_at_utc`. A `CHECK` keeps `account_id` NULL exactly when `is_legacy_unclaimed = 1`. An existing Phase 1-1 database upgrades in place: the migration runs as one transaction, records `schema_version = 2`, and leaves every account row untouched.
- **Ownership is in the query.** `Persistence/ICharacterRepository` (`FindOwnedAsync`, `ListByAccountAsync`, `SaveOwnedAsync`, `CreateAsync`, `FindUnclaimedAsync`, `FindByLegacyNetworkIdAsync`, `RegisterLegacyAsync`) puts `account_id = @accountId` in every account-scoped statement, so another account's character id — or an unclaimed one — answers exactly like an id that was never issued. `Characters/CharacterService` checks ownership again before saving, and the `UPDATE` carries `account_id` a second time. A client id or a character name is never used as proof of ownership.
- **A save cannot rename a character.** Whatever `CharacterName` a caller puts in the state is replaced with the stored name, the same rule the JSON path already applies on login.
- **Names** are canonicalized like usernames (`PlayerIdentity.TryNormalizeCharacterName`, then a KC + lower-case key) and a name is unique among owned characters; two *unclaimed* legacy files may share one, because a migration must not drop data to satisfy a constraint that did not exist when they were written.
- **Legacy saves are preserved, not adopted.** `Characters/LegacyCharacterMigrator` runs at boot, copies the whole `charactersDirectory` to `Chars.dev.backup.<UTC timestamp>` and verifies every copy by SHA-256 **before** writing anything, then registers each `*.json` as an unclaimed row (`account_id` NULL). It never guesses an owner. Running it again skips what is already registered, so a character saved since the last run is never rolled back to an older snapshot, and no second backup is taken. `Migrate_Skips…` style failures are logged, not fatal: the JSON path is still the source of truth in this phase.
- **Recovery** — `LegacyCharacterMigrator.RestoreBackup(backupDirectory, charactersDirectory)` copies the backup over the live files and verifies each copy by SHA-256; it changes no database row, so a restored file keeps pointing at the same unclaimed character.
- **Not in this phase** — WebSocket tickets, a login/ticket endpoint, moving the handshake off `AuthenticateRequest.Id`, and claiming an unclaimed character for an account. Those are Phase 1-3, and the server still authenticates, loads, and saves exactly as it did before this phase.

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

`Infrastructure/TestWorld` builds a real `GameWorld` from the repository configuration with captured outbound callbacks, so new tests (experience, level-up, stat allocation) only need `JoinPlayer` / `Send` / `Advance`.

### Anti-disconnect measures

Network blips are expected in a real MMO, not treated as the player logging out. When a session drops, the `PlayerSession` stays alive and the avatar **remains active in the game world** for `timings.disconnectTime` seconds (configurable). During this grace window:

- The player's entity keeps its grid occupancy and visibility membership so other players still see them.
- A fresh WebSocket connection that authenticates as the same session **reattaches** to the existing in-world character — no respawn, no re-entry, no state loss.
- The server still **snapshots persisted character data to disk** when the socket closes (and on world transfer / orderly shutdown); see [`AUTHORIZATION_AND_STORAGE.md`](../docs/AUTHORIZATION_AND_STORAGE.md). The grace window affects **whether the avatar stays in the world** for others, not whether JSON under the configured `charactersDirectory` is updated.
- A reattach is only accepted **from the address the session authenticated from**, and it must present the **same character name**; a different address or a different name is refused and leaves the grace window untouched for the real client. This is a temporary guard for the id-only handshake — see the limits in `Security/ReconnectAddressPolicy.cs`.

Only when the grace window elapses is the character fully removed from the world.

This mechanism doubles as an **anti-combat-logging** measure. A player who pulls the plug to escape a sticky situation — low HP in PvP, surrounded by monsters, mid-stunlock — does not vanish from the world. Their character stays on the map in a **vulnerable state** for the full grace window and can still be hit, killed, and looted exactly as if they were online. That makes an unauthorised disconnect **more harmful than staying logged in**, and removes the incentive to rage-quit out of bad fights.

### Bump prevention (course correction)

When two players race to the same destination cell, the naive approach is to bounce the loser back to their previous cell — which feels jarring and creates visible "pops". Instead, with `courseCorrection: true` (see [`Config/Settings.json`](./Config/Settings.json)), the server attempts to **slide the player into an adjacent free cell** in the same general direction and sends back a `PositionCorrected` packet. The step still happens, just sideways, which keeps movement fluid when two actors contest the same tile.

If no adjacent slot is free, the server falls back to a full `ResetPosition`.

Course correction is **best-effort**, not a guarantee. When ping is unusually high or the client's movement speed is very fast, the client can predict itself several cells past where a sideways slide would still look coherent — by the time the `RequestMovement` arrives, the client is already too far ahead for an adjacent-cell correction to resolve the divergence. In those cases the server falls back to a full `ResetPosition` to snap the client back to authoritative state before the desync grows further. The alternative (accepting an ever-growing drift) would compound into much larger position rubber-banding later, so the occasional reset is preferred.

---

## Authentication and persistence

The bundled authentication and player-data storage is **intentionally bare-minimum** and is **not suitable for real-world deployment**. See **[`AUTHORIZATION_AND_STORAGE.md`](../docs/AUTHORIZATION_AND_STORAGE.md)** for how the WebSocket handshake, client `networkId`, and `charsDirectory/*.json` saves work today, and why you should swap in a robust identity and persistence layer for production.

In short, the stock server trusts a client-supplied id string and writes one JSON file per player under `charactersDirectory` (default `Chars.dev`, so development characters stay apart from real player data) — enough for demos and local dev, not enough for real users. These concerns are left **at the discretion of the implementor** (accounts, tokens, OAuth, databases, backups, etc.).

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

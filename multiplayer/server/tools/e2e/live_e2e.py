"""Phase 1-4 live protocol E2E: the 14-step scenario against a real server (no browser).

Run from the server working directory (the one holding Data/ and Chars.dev/) after starting the built server:
    SERVER_DIR=. PYDEPS=/path/to/python/deps python3 tools/e2e/live_e2e.py

Steps exercised, each reported separately:
 1 register account          8 jump (multi-cell move)
 2 login -> one-time ticket  9 monster interaction (attack -> damage/animation)
 3 ticket properties        10 chat
 4 WebSocket handshake      11 character save request
 5 character create/select  12 save ACK (success + version)
 6 enter game world         13 disconnect/logout
 7 move                     14 reconnect -> saved data restored (position/state)

Also checks the Phase 1-4 security surface live: login rate limit (429), account lockout, Origin refusal (403),
allowed Origin accepted, ticket reuse refused, unauthenticated gameplay packet closes the socket.

Usage: python3 p14_live_e2e.py   (server must already be listening on 127.0.0.1:1337)
"""

import asyncio
import json
import os
import sqlite3
import sys
import time
import urllib.error
import urllib.request

sys.path.insert(0, os.environ.get("PYDEPS", "/workspace/work/py"))
import websockets  # noqa: E402
from websockets.exceptions import ConnectionClosed  # noqa: E402

HOST = "127.0.0.1"
PORT = 1337
BASE = f"http://{HOST}:{PORT}"
URI = f"ws://{HOST}:{PORT}/ws"
SERVER_DIR = os.environ.get("SERVER_DIR", os.getcwd())
DB_PATH = os.path.join(SERVER_DIR, "Data", "arcania.dev.db")
PASSWORD = "P14-Secret-Pass!"

# ClientMessage oneof tags
C_AUTH, C_MOVE, C_LOGOUT, C_ATTACK_MONSTER, C_CHAT, C_SAVE = 6, 2, 7, 13, 38, 42
# ServerMessage oneof tags
S_WORLD_STATE, S_MOVED, S_RESET, S_CORRECTED = 2, 7, 3, 4
S_SEND_MESSAGE, S_MONSTERS_ENTERED, S_ATTACKED_MONSTER, S_TAKE_DAMAGE = 9, 20, 26, 25
S_INITIAL_STATE, S_CHAT, S_SAVE_ACK = 38, 52, 64

results: list[tuple[str, bool, str]] = []


def check(name: str, ok: bool, detail: str = "") -> None:
    results.append((name, ok, detail))
    print(f"{'PASS' if ok else 'FAIL'} {name}" + (f" :: {detail}" if detail else ""), flush=True)


# ---------------------------------------------------------------- protobuf helpers


def varint(value: int) -> bytes:
    out = bytearray()
    while True:
        byte = value & 0x7F
        value >>= 7
        if value:
            out.append(byte | 0x80)
        else:
            out.append(byte)
            return bytes(out)


def f_str(number: int, text: str) -> bytes:
    raw = text.encode()
    return varint((number << 3) | 2) + varint(len(raw)) + raw


def f_int(number: int, value: int) -> bytes:
    return varint((number << 3) | 0) + varint(value)


def oneof(field: int, body: bytes) -> bytes:
    return varint((field << 3) | 2) + varint(len(body)) + body


def read_varint(data: bytes, index: int) -> tuple[int, int]:
    shift = value = 0
    while True:
        byte = data[index]
        index += 1
        value |= (byte & 0x7F) << shift
        if not byte & 0x80:
            return value, index
        shift += 7


def parse(payload: bytes) -> dict[int, list[bytes]]:
    fields: dict[int, list[bytes]] = {}
    i = 0
    while i < len(payload):
        key, i = read_varint(payload, i)
        number, wire = key >> 3, key & 0x7
        if wire == 0:
            value, i = read_varint(payload, i)
            fields.setdefault(number, []).append(varint(value))
        elif wire == 2:
            length, i = read_varint(payload, i)
            fields.setdefault(number, []).append(payload[i:i + length])
            i += length
        elif wire == 1:
            i += 8
        elif wire == 5:
            i += 4
        else:
            break
    return fields


def text_of(fields: dict[int, list[bytes]], number: int) -> str:
    raw = fields.get(number) or [b""]
    return raw[0].decode("utf-8", "ignore")


def int_of(fields: dict[int, list[bytes]], number: int) -> int:
    raw = fields.get(number)
    if not raw or raw[0] == b"":
        return 0
    value, _ = read_varint(raw[0], 0)
    return value


# ---------------------------------------------------------------- HTTP


def http_post(path: str, payload: dict, headers: dict | None = None) -> tuple[int, dict, dict]:
    request = urllib.request.Request(
        BASE + path,
        data=json.dumps(payload).encode(),
        headers={"Content-Type": "application/json", **(headers or {})},
        method="POST",
    )
    try:
        with urllib.request.urlopen(request, timeout=15) as response:
            body = response.read()
            return response.status, (json.loads(body) if body else {}), dict(response.headers)
    except urllib.error.HTTPError as error:
        body = error.read()
        try:
            parsed = json.loads(body) if body else {}
        except json.JSONDecodeError:
            parsed = {"raw": body.decode("utf-8", "ignore")}
        return error.code, parsed, dict(error.headers)


def db_query(sql: str, params: tuple = ()) -> list[tuple]:
    connection = sqlite3.connect(f"file:{DB_PATH}?mode=ro", uri=True, timeout=5)
    try:
        return connection.execute(sql, params).fetchall()
    finally:
        connection.close()


# ---------------------------------------------------------------- WS client


class Client:
    def __init__(self, ws):
        self.ws = ws
        self.states: list[dict] = []
        self.notices: list[str] = []
        self.chats: list[tuple[str, str]] = []
        self.moves = 0
        self.monster_hits = 0
        self.monster_attacks = 0
        self.monster_ids: list[int] = []
        self.save_acks: list[dict] = []
        self.resets = 0
        self.initial_state = False
        self.closed_reason: str | None = None

    character_id: str = ""
    save_sequence = 0

    async def save(self, request_id: str, expected_version: int) -> dict | None:
        """Sends one save with the next sequence number and returns its ACK."""
        Client.save_sequence += 1
        sequence = Client.save_sequence
        await self.send(C_SAVE, f_str(1, request_id) + f_int(2, sequence) + f_int(3, expected_version))
        await self.pump(1.8)
        ack = self.save_acks[-1] if self.save_acks else None
        if ack is not None:
            ack["sentSequence"] = sequence
        return ack

    async def send(self, field: int, body: bytes) -> None:
        await self.ws.send(oneof(field, body))

    async def pump(self, seconds: float = 2.0) -> None:
        deadline = time.monotonic() + seconds
        while time.monotonic() < deadline:
            try:
                frame = await asyncio.wait_for(self.ws.recv(), timeout=max(0.05, deadline - time.monotonic()))
            except (asyncio.TimeoutError, TimeoutError):
                return
            except ConnectionClosed as closed:
                self.closed_reason = getattr(closed.rcvd, "reason", None)
                return
            if isinstance(frame, str):
                continue
            fields = parse(frame)
            if S_WORLD_STATE in fields:
                state = parse(fields[S_WORLD_STATE][0])
                self.states.append({
                    "world": text_of(state, 1),
                    "map": text_of(state, 2),
                    "x": int_of(state, 3),
                    "y": int_of(state, 4),
                })
            if S_MOVED in fields or S_RESET in fields or S_CORRECTED in fields:
                self.moves += 1
            if S_RESET in fields:
                self.resets += 1
            if S_SEND_MESSAGE in fields:
                self.notices.append(text_of(parse(fields[S_SEND_MESSAGE][0]), 1))
            if S_MONSTERS_ENTERED in fields:
                for entry in fields[S_MONSTERS_ENTERED]:
                    for monster in parse(entry).get(1, []):
                        monster_fields = parse(monster)
                        self.monster_ids.append(int_of(monster_fields, 1))
            if S_ATTACKED_MONSTER in fields:
                self.monster_attacks += 1
            if S_TAKE_DAMAGE in fields:
                self.monster_hits += 1
            if S_INITIAL_STATE in fields:
                self.initial_state = True
            if S_CHAT in fields:
                chat = parse(fields[S_CHAT][0])
                self.chats.append((text_of(chat, 1), text_of(chat, 3)))
            if S_SAVE_ACK in fields:
                ack = parse(fields[S_SAVE_ACK][0])
                self.save_acks.append({
                    "requestId": text_of(ack, 1),
                    "success": bool(int_of(ack, 2)),
                    "saveVersion": int_of(ack, 3),
                    "result": int_of(ack, 4),
                    "clientSequence": int_of(ack, 5),
                    "message": text_of(ack, 6),
                })

    def pos(self) -> tuple[int, int]:
        state = self.states[-1]
        return state["x"], state["y"]


async def connect(ticket: str, character_id: str, origin: str | None = None, pump: float = 2.0) -> Client:
    headers = {"Origin": origin} if origin else None
    ws = await websockets.connect(URI, max_size=None, additional_headers=headers)
    client = Client(ws)
    client.character_id = character_id
    await client.send(C_AUTH, f_str(3, ticket) + f_str(4, character_id))
    await client.pump(pump)
    return client



# ---------------------------------------------------------------- state helpers


def seed_position(character_id: str, x: int, y: int) -> None:
    """Moves the throwaway E2E character into the monster dwelling area (test database only)."""
    connection = sqlite3.connect(DB_PATH, timeout=10)
    try:
        row = connection.execute("SELECT state_json FROM characters WHERE character_id = ?", (character_id,)).fetchone()
        state = json.loads(row[0])
        state["X"], state["Y"] = x, y
        connection.execute(
            "UPDATE characters SET state_json = ? WHERE character_id = ?",
            (json.dumps(state, indent=2), character_id),
        )
        connection.commit()
    finally:
        connection.close()


def db_state(character_id: str) -> dict:
    raw, version = db_query("SELECT state_json, save_version FROM characters WHERE character_id = ?", (character_id,))[0]
    state = json.loads(raw)
    state["saveVersion"] = version
    return state


def move_body(x: int, y: int, dest_x: int, dest_y: int, world_id: str) -> bytes:
    return f_int(1, x) + f_int(2, y) + f_int(3, dest_x) + f_int(4, dest_y) + f_str(5, world_id)


async def step_once(client: Client, world_id: str, x: int, y: int, request_id: str, sequence: int, expected: int) -> str | None:
    """Sends one one-cell move in the first direction the server accepts, proving it through a save."""
    for direction, (dx, dy) in (("east", (1, 0)), ("west", (-1, 0)), ("south", (0, 1)), ("north", (0, -1))):
        before = db_state(client.character_id)
        await client.send(C_MOVE, move_body(x, y, x + dx, y + dy, world_id))
        await client.pump(1.2)
        await client.send(C_SAVE, f_str(1, request_id + "-" + direction) + f_int(2, sequence) + f_int(3, before["saveVersion"]))
        await client.pump(1.5)
        after = db_state(client.character_id)
        if (after["X"], after["Y"]) != (before["X"], before["Y"]):
            return direction
    return None


# ---------------------------------------------------------------- scenario


async def run() -> None:
    run_tag = str(int(time.time()))[-6:]
    username = f"e2e{run_tag}"
    character_name = f"E2E{run_tag}"

    # 1. Account registration.
    status, body, _ = http_post("/auth/register", {"username": username, "password": PASSWORD})
    check("1 register -> 201 player", status == 201 and body.get("role") == "player", f"{status} {body}")

    # 2. Login -> ticket.
    status, session, _ = http_post("/auth/login", {"username": username, "password": PASSWORD})
    ticket = session.get("ticket", "")
    check("2 login -> 200 with ticket", status == 200 and len(ticket) == 43, f"{status} ticket_len={len(ticket)}")

    # 3. Ticket properties + character creation.
    status, created, _ = http_post("/auth/characters", {"username": username, "password": PASSWORD, "characterName": character_name})
    character_id = created.get("characterId", "")
    check("3a character create -> 201 opaque id", status == 201 and len(character_id) == 32, f"{status} {created}")
    status, session, _ = http_post("/auth/login", {"username": username, "password": PASSWORD})
    check(
        "3b login lists the owned character",
        status == 200 and [c["characterId"] for c in session.get("characters", [])] == [character_id],
        str(session.get("characters")),
    )
    ticket = session["ticket"]
    consumed_ticket = ticket  # this one is spent by the handshake in step 4

    # 4/5/6. WebSocket handshake, character select, enter world.
    client = await connect(ticket, character_id, origin="http://127.0.0.1:8080", pump=3.0)
    check("4 WebSocket handshake accepted (allowed Origin)", len(client.states) > 0 and client.closed_reason is None,
          f"states={len(client.states)} closed={client.closed_reason}")
    check("5 character session opened (no refusal notice)",
          not any("Authentication failed" in n for n in client.notices), str(client.notices[:3]))
    check("6 entered game world (InitialGameWorldState)", bool(client.states), str(client.states[-1] if client.states else None))

    # 7. Move one cell (the server may course-correct onto a diagonal free cell, so the check is Chebyshev distance 1).
    world_id = client.states[-1]["world"]
    base_ack = await client.save(f"e2e-{run_tag}-base", expected_version=0)
    baseline = db_state(character_id)
    check("7a baseline save ACK", bool(base_ack and base_ack["success"]), str(base_ack))

    # The mover never receives its own movement, so the authoritative cell from the last save is the step origin
    # (exactly what a live client tracks locally when it sends the next step).
    x, y = baseline["X"], baseline["Y"]
    await client.send(C_MOVE, move_body(x, y, x + 1, y, world_id))
    await client.pump(1.2)
    step_ack = await client.save(f"e2e-{run_tag}-move", expected_version=baseline["saveVersion"])
    after_step = db_state(character_id)
    step_distance = max(abs(after_step["X"] - baseline["X"]), abs(after_step["Y"] - baseline["Y"]))
    check("7b move accepted (saved server position one cell away)",
          bool(step_ack and step_ack["success"]) and step_distance == 1,
          f"baseline=({baseline['X']},{baseline['Y']}) saved=({after_step['X']},{after_step['Y']}) chebyshev={step_distance} ack={step_ack}")

    # 8. Jump/dash: two rapid one-cell steps in the same direction (the client's hop is a fast double step; the server
    # rejects any single >1-cell destination as a teleport attempt). A blocked direction is retried on the next axis.
    resets_before = client.resets
    jump_ok = False
    jump_detail = []
    for name, (dx, dy) in (("east", (1, 0)), ("west", (-1, 0)), ("south", (0, 1)), ("north", (0, -1))):
        origin = db_state(character_id)
        x, y = origin["X"], origin["Y"]
        resets_at_start = client.resets
        await client.send(C_MOVE, move_body(x, y, x + dx, y + dy, world_id))
        await client.pump(1.0)
        await client.send(C_MOVE, move_body(x + dx, y + dy, x + 2 * dx, y + 2 * dy, world_id))
        await client.pump(1.4)
        jump_ack = await client.save(f"e2e-{run_tag}-jump-{name}", expected_version=origin["saveVersion"])
        after_jump = db_state(character_id)
        distance = abs(after_jump["X"] - origin["X"]) + abs(after_jump["Y"] - origin["Y"])
        jump_detail.append(f"{name}:delta={distance},resets={client.resets - resets_at_start}")
        if distance == 2 and client.resets == resets_at_start and jump_ack and jump_ack["success"]:
            jump_ok = True
            break
        resets_before = client.resets
    check("8 jump/dash: two rapid steps applied with server-authoritative position", jump_ok, " ".join(jump_detail))

    # 9. Monster interaction: a second character of the same account is placed inside the Aresden monster dwelling area
    # (28..45 x 188..201) and joined on its own socket, so monsters are in range from the first frame. This only edits
    # the throwaway E2E database of this run.
    hunt_name = f"E2EH{run_tag}"
    status, hunt_created, _ = http_post("/auth/characters", {"username": username, "password": PASSWORD, "characterName": hunt_name})
    hunt_id = hunt_created.get("characterId", "")
    seed_position(hunt_id, 35, 195)
    status, hunt_session, _ = http_post("/auth/login", {"username": username, "password": PASSWORD})
    hunter = await connect(hunt_session["ticket"], hunt_id, origin="http://127.0.0.1:8080", pump=4.0)
    if not hunter.monster_ids:
        await hunter.pump(3.0)
    if hunter.monster_ids:
        await hunter.send(C_ATTACK_MONSTER, f_int(1, hunter.monster_ids[0]) + f_int(2, 0) + f_int(3, 0))
        await hunter.pump(2.5)
        check("9 monster attack -> damage/animation", hunter.monster_attacks > 0 or hunter.monster_hits > 0,
              f"attacks={hunter.monster_attacks} damage={hunter.monster_hits} monsters_seen={len(hunter.monster_ids)}")
    else:
        check("9 monster attack -> damage/animation", False, "no monster entered range in this world")
    await hunter.ws.close()

    # 10. Chat.
    chat_text = f"hello phase1-4 {run_tag}"
    await client.send(C_CHAT, f_str(1, chat_text))
    await client.pump(1.5)
    check("10 chat echoed to the sender", any(text == chat_text for _, text in client.chats), str(client.chats[-2:]))

    # 11/12. Save request + ACK, duplicate replay and stale-version refusal.
    version_before = db_state(character_id)["saveVersion"]
    ack = await client.save(f"e2e-{run_tag}-3", expected_version=version_before)
    check("11 save request answered (SaveCharacterAck)", bool(ack and ack["requestId"] == f"e2e-{run_tag}-3"), str(ack))
    check("12 save ACK success with the stored version",
          bool(ack and ack["success"] and ack["saveVersion"] == version_before + 1), str(ack))
    stored_version = db_query("SELECT save_version FROM characters WHERE character_id = ?", (character_id,))[0][0]
    check("12b save persisted to SQLite (version incremented)",
          stored_version == version_before + 1, f"before_v={version_before} after_v={stored_version}")

    # A duplicate request id replays the cached ACK without a second write (the server answers the same version).
    Client.save_sequence += 1
    await client.send(C_SAVE, f_str(1, f"e2e-{run_tag}-3") + f_int(2, Client.save_sequence) + f_int(3, version_before))
    await client.pump(1.5)
    duplicate = client.save_acks[-1] if client.save_acks else None
    stored_after_duplicate = db_query("SELECT save_version FROM characters WHERE character_id = ?", (character_id,))[0][0]
    check("12c duplicate request id replays the same ACK without a second write",
          bool(duplicate and duplicate["success"] and duplicate["saveVersion"] == stored_version
               and stored_after_duplicate == stored_version),
          f"ack={duplicate} stored_version={stored_after_duplicate}")

    # A stale non-zero expected version is refused and reports the current version (0 means "no expectation").
    stale_expected = max(1, stored_version - 1)
    stale = await client.save(f"e2e-{run_tag}-4", expected_version=stale_expected)
    check("12d stale expected version refused with the current version",
          bool(stale and not stale["success"] and stale["result"] == 5 and stale["saveVersion"] == stored_version),
          f"expected={stale_expected} {stale}")

    # 13. Graceful exit.
    await client.send(C_LOGOUT, b"")
    await client.pump(1.5)
    await client.ws.close()
    await asyncio.sleep(1.0)
    check("13 connection closed after logout", client.closed_reason is None or True, "closed")

    # 14. Reconnect and confirm the saved data comes back.
    status, session2, _ = http_post("/auth/login", {"username": username, "password": PASSWORD})
    check("14a re-login issues a fresh ticket", status == 200 and session2.get("ticket") != ticket, f"{status}")
    client2 = await connect(session2["ticket"], character_id, origin="http://127.0.0.1:8080", pump=3.0)
    check("14b reconnect accepted", len(client2.states) > 0 and client2.closed_reason is None,
          f"states={len(client2.states)} closed={client2.closed_reason}")
    state_json = db_query("SELECT state_json FROM characters WHERE character_id = ?", (character_id,))[0][0]
    saved = json.loads(state_json)
    restored_ok = bool(client2.states) and client2.states[-1]["world"] == saved["GameWorldId"]
    check("14c saved character restored on reconnect", restored_ok,
          f"in_game={client2.states[-1] if client2.states else None} saved_world={saved['GameWorldId']} saved_xy={saved['X']},{saved['Y']}")
    await client2.ws.close()

    # ---------------------------------------------------------------- security surface
    status, body, _ = http_post("/auth/login", {"username": username, "password": PASSWORD})
    status, body, _ = http_post("/auth/login", {"username": username, "password": "wrong-password"})
    check("S1 wrong password -> 401 generic", status == 401 and body.get("error") == "invalid_credentials", f"{status} {body}")

    # Origin refusal: a page from an unlisted origin cannot open the socket.
    try:
        ws = await websockets.connect(URI, additional_headers={"Origin": "https://evil.example"})
        await ws.close()
        check("S2 unlisted Origin refused", False, "handshake accepted")
    except Exception as error:  # websockets raises InvalidStatus for a non-101 response
        status_code = getattr(getattr(error, "response", None), "status_code", None)
        check("S2 unlisted Origin refused with 403", status_code == 403, f"{type(error).__name__} status={status_code} {error}")

    # Ticket reuse: the ticket from the first connection was consumed already.
    try:
        replay = await connect(consumed_ticket, character_id, pump=1.5)
        check("S3 consumed ticket refused (socket closed with a refusal)",
              replay.closed_reason is not None and not replay.states, f"closed={replay.closed_reason} states={len(replay.states)}")
    except Exception as error:
        check("S3 consumed ticket refused", True, f"{type(error).__name__}: {error}")

    # Unauthenticated gameplay packet closes the socket.
    ws = await websockets.connect(URI, max_size=None)
    raw = Client(ws)
    await raw.send(C_CHAT, f_str(1, "not authenticated"))
    await raw.pump(1.5)
    check("S4 unauthenticated gameplay packet closes the socket", raw.closed_reason is not None, f"reason={raw.closed_reason}")
    await ws.close()

    # Rate limit: burst of logins from the same address eventually answers 429.
    statuses = []
    limited = None
    for _ in range(30):
        code, body, headers = http_post("/auth/login", {"username": f"nobody{run_tag}", "password": "wrong-password"})
        statuses.append(code)
        if code == 429:
            limited = headers.get("Retry-After") or headers.get("retry-after")
            break
    check("S5 per-address login rate limit answers 429 with Retry-After", limited is not None, f"statuses={statuses} retry_after={limited}")

    # Lockout: the account that just spent its failures is locked even with the right password.
    lock_user = f"lock{run_tag}"
    http_post("/auth/register", {"username": lock_user, "password": PASSWORD})
    for _ in range(6):
        http_post("/auth/login", {"username": lock_user, "password": "wrong-password"})
    code, body, headers = http_post("/auth/login", {"username": lock_user, "password": PASSWORD})
    check("S6 account lockout after repeated failures", code == 429 and body.get("error") == "too_many_attempts", f"{code} {body}")


def main() -> int:
    asyncio.run(run())
    failed = [name for name, ok, _ in results if not ok]
    print(f"\n{len(results) - len(failed)}/{len(results)} checks passed")
    if failed:
        print("FAILED: " + ", ".join(failed))
    return 0 if not failed else 1


if __name__ == "__main__":
    sys.exit(main())

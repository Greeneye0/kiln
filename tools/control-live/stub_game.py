#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""A stand-in game for the control port's container run (tools/control-live/run.sh): what `kilnctl run` starts in the
Docker image, playing Kiln.Admin's KAP/1 side (docs/kiln/launcher/admin-protocol.md) on the container's loopback.

- endpoint.json and admin-token in <server>/kiln/data/kiln-admin (kiln-manage's admin::discover::live_admin_dir_in);
- the handshake: hello{nonce} -> auth{cnonce, mac} -> ready{mac, ops, topics, limits, restart};
- KAP's port as Kiln.Admin's port 0 picks it: the query port's number, then +1000 ... +9000, never KILN_CONTROL_PORT
  (mods/Kiln.Admin/AdminMod.cs PortCandidates; the real rule is checked against the real Kiln.Admin in the lab run);
- `bye{reason: shutdown}` to every client on SIGINT/SIGTERM, then exit 0; `server_restart` answers, then `bye{restart}`
  and exit 75 (the manager starts the game again);
- what the run needs to check: `<state>/stub-game/env.json` (the control variables it was given: the port, never a
  password, by name or by value), `starts.jsonl` (one line per start), `ops.jsonl` (every request, args included).

Frames are KAP/1's: a 4-byte little-endian length, then UTF-8 JSON.
"""
import hashlib
import hmac
import json
import os
import secrets
import signal
import socket
import struct
import sys
import threading
import time

SERVER = os.environ.get("SERVER_DIR", "/data/server")
STATE = os.path.join(os.environ.get("STATE_DIR", "/data/state"), "stub-game")
ADMIN = os.path.join(SERVER, "kiln", "data", "kiln-admin")
OPS = ["ping", "echo", "slow", "players", "server_info", "broadcast", "command_run", "server_restart", "server_restart_cancel"]
TOPICS = ["state", "log"]
# Kiln.Admin's own limits (admin::protocol: MAX_SERVER_FRAME, MAX_CLIENT_FRAME, MAX_INFLIGHT, PING_INTERVAL_S, IDLE_TIMEOUT_S)
LIMITS = {"maxFrame": 16 * 1024 * 1024, "maxClientFrame": 1024 * 1024, "inflight": 64, "pingS": 15, "idleS": 45}

lock = threading.Lock()
conns: list[socket.socket] = []
stopping = threading.Event()


def now() -> str:
    return time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime())


def append(name: str, doc: dict) -> None:
    with open(os.path.join(STATE, name), "a", encoding="utf-8") as f:
        f.write(json.dumps(doc) + "\n")


def game_log(line: str) -> None:
    os.makedirs(os.path.join(SERVER, "logs"), exist_ok=True)
    with open(os.path.join(SERVER, "logs", "enshrouded_server.log"), "a", encoding="utf-8") as f:
        f.write(f"[{now()}] {line}\n")


def kiln_log(line: str) -> None:
    os.makedirs(os.path.join(SERVER, "kiln", "logs"), exist_ok=True)
    with open(os.path.join(SERVER, "kiln", "logs", "kiln.log"), "a", encoding="utf-8") as f:
        f.write(f"{now()} [INFO] [Kiln.Admin] {line}\n")


def write_private(path: str, text: str) -> None:
    tmp = path + ".tmp"
    fd = os.open(tmp, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
    with os.fdopen(fd, "w", encoding="utf-8") as f:
        f.write(text)
    os.replace(tmp, path)


def query_port() -> int:
    try:
        with open(os.path.join(SERVER, "enshrouded_server.json"), encoding="utf-8") as f:
            return int(json.load(f)["queryPort"])
    except (OSError, ValueError, KeyError):
        return 15637


def control_port() -> int | None:
    v = (os.environ.get("KILN_CONTROL_PORT") or "").strip()
    return int(v) if v.isdigit() and 0 < int(v) < 65536 else None


def control_password_in_env() -> bool | None:
    """Whether any variable of the game's environment holds the control port's password (None: no password file to
    compare with). The game's account can read that file (section 8: the account is the boundary); the image still
    keeps the password out of the game's environment, and this never records the value."""
    try:
        with open(os.path.join(os.environ.get("STATE_DIR", "/data/state"), "control-password.txt"), encoding="utf-8") as f:
            pw = f.read().strip()
    except OSError:
        return None
    if not pw:
        return None
    return any(pw in v for v in os.environ.values())


def frame(doc: dict) -> bytes:
    body = json.dumps(doc).encode("utf-8")
    return struct.pack("<I", len(body)) + body


def read_exact(s: socket.socket, n: int) -> bytes | None:
    buf = b""
    while len(buf) < n:
        try:
            got = s.recv(n - len(buf))
        except OSError:
            return None
        if not got:
            return None
        buf += got
    return buf


def read_frame(s: socket.socket) -> dict | None:
    head = read_exact(s, 4)
    if head is None:
        return None
    (n,) = struct.unpack("<I", head)
    if n > 16 * 1024 * 1024:
        return None
    body = read_exact(s, n)
    if body is None:
        return None
    try:
        return json.loads(body)
    except ValueError:
        return None


def mac(token: bytes, label: str, nonce: str, cnonce: str) -> str:
    return hmac.new(token, f"{label}\n{nonce}\n{cnonce}".encode(), hashlib.sha256).hexdigest()


def bye_all(reason: str) -> None:
    with lock:
        for c in conns:
            try:
                c.sendall(frame({"t": "bye", "reason": reason}))
                c.shutdown(socket.SHUT_RDWR)
            except OSError:
                pass


def end(reason: str, code: int, endpoint: str) -> None:
    if stopping.is_set():
        return
    stopping.set()
    game_log(f"stopping ({reason})")
    bye_all(reason)
    try:
        os.remove(endpoint)
    except OSError:
        pass
    game_log("saved; exit")
    append("stops.jsonl", {"at": now(), "reason": reason, "code": code})
    os._exit(code)


def serve(conn: socket.socket, token: bytes, endpoint: str) -> None:
    send_lock = threading.Lock()

    def send(doc: dict) -> None:
        with send_lock:
            try:
                conn.sendall(frame(doc))
            except OSError:
                pass

    nonce = secrets.token_hex(32)
    send({"t": "hello", "proto": "kap/1", "auth": ["hmac-sha256"], "nonce": nonce, "kiln": "0.2.0-dev.33.3", "admin": "stub",
          "server": {"id": "stub-1", "name": "Stub Isle"}})
    auth = read_frame(conn)
    if not auth or auth.get("t") != "auth":
        conn.close()
        return
    cnonce = str(auth.get("cnonce", ""))
    if not hmac.compare_digest(str(auth.get("mac", "")), mac(token, "kap1-auth", nonce, cnonce)):
        send({"t": "error", "code": "auth_failed", "message": "bad mac"})
        conn.close()
        return
    send({"t": "ready", "mac": mac(token, "kap1-ready", nonce, cnonce), "ops": OPS, "topics": TOPICS, "limits": LIMITS,
          "restart": {"supported": "supported", "via": "docker", "code": 75}, "session": secrets.token_hex(8)})
    with lock:
        conns.append(conn)
    append("handshakes.jsonl", {"at": now(), "client": auth.get("client")})
    subs: set[str] = set()
    seq = iter(range(1, 1 << 62))

    def push_state() -> None:
        send({"t": "push", "topic": "state", "seq": next(seq), "data": {"world": "running", "players": 0, "at": now()}})

    def pusher() -> None:
        while not stopping.is_set():
            time.sleep(2)
            if "state" in subs:
                push_state()

    threading.Thread(target=pusher, daemon=True).start()
    while True:
        f = read_frame(conn)
        if f is None:
            break
        t, rid, op, args = f.get("t"), f.get("id"), f.get("op"), f.get("args") or {}
        if t == "ping":
            send({"t": "pong", "id": rid, "ts": f.get("ts")})
            continue
        if t in ("sub", "unsub"):
            topic = f.get("topic")
            if topic not in TOPICS:
                send({"t": "res", "id": rid, "ok": False, "op": t, "code": "unknown_topic", "error": f"no topic {topic}"})
                continue
            (subs.add if t == "sub" else subs.discard)(topic)
            send({"t": "res", "id": rid, "ok": True, "op": t, "data": {}})
            if t == "sub" and topic == "state":
                push_state()
            continue
        if t == "bye":
            break
        if t != "req":
            continue
        append("ops.jsonl", {"at": now(), "op": op, "args": args})
        if op == "ping":
            send({"t": "res", "id": rid, "ok": True, "op": op, "data": {"pong": True}})
        elif op in ("echo", "command_run", "broadcast"):
            send({"t": "res", "id": rid, "ok": True, "op": op, "data": {"op": op, "args": args}})
        elif op == "slow":
            def later(rid=rid, args=args) -> None:
                time.sleep(min(int(args.get("ms", 0)), 60000) / 1000)
                send({"t": "res", "id": rid, "ok": True, "op": "slow", "data": {"args": args}})
            threading.Thread(target=later, daemon=True).start()
        elif op == "players":
            send({"t": "res", "id": rid, "ok": True, "op": op, "data": {"players": []}})
        elif op == "server_info":
            send({"t": "res", "id": rid, "ok": True, "op": op, "data": {"name": "Stub Isle", "pid": os.getpid()}})
        elif op == "server_restart":
            secs = max(0, min(int(args.get("seconds", 0) or 0), 5))
            send({"t": "res", "id": rid, "ok": True, "op": op, "data": {"scheduled": True, "seconds": secs}})
            game_log(f"restart asked by {args.get('by')!r} in {secs} s")

            def restart_later(secs=secs) -> None:
                time.sleep(secs)
                end("restart", 75, endpoint)
            threading.Thread(target=restart_later, daemon=True).start()
        else:
            send({"t": "res", "id": rid, "ok": False, "op": op, "code": "unknown_op", "error": f"no op {op}"})
    with lock:
        if conn in conns:
            conns.remove(conn)
    conn.close()


def main() -> int:
    os.makedirs(STATE, exist_ok=True)
    os.makedirs(ADMIN, exist_ok=True)
    write_private(os.path.join(STATE, "pid"), str(os.getpid()))
    cport = control_port()
    write_private(os.path.join(STATE, "env.json"), json.dumps({
        "KILN_CONTROL_PORT": os.environ.get("KILN_CONTROL_PORT"),
        # never the value: whether the game saw any control secret at all
        "controlSecretSeen": any(k.startswith("KILN_CONTROL_PASSWORD") or k.startswith("KILN_CONTROL_TLS_KEY") for k in os.environ),
        "controlPasswordInEnv": control_password_in_env(),
        "argv": sys.argv[1:],
    }))
    q = query_port()
    candidates = [q + i * 1000 for i in range(10) if q + i * 1000 != cport]
    if cport is not None and len(candidates) < 10:
        kiln_log(f"KAP/1 leaves port {cport} to the control port (KILN_CONTROL_PORT)")
    lsock = None
    for p in candidates:
        s = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        try:
            s.bind(("127.0.0.1", p))
            s.listen(64)
            lsock = s
            break
        except OSError:
            s.close()
    if lsock is None:
        game_log("no KAP port free")
        return 1
    port = lsock.getsockname()[1]
    token = secrets.token_bytes(32)
    write_private(os.path.join(ADMIN, "admin-token"), token.hex())
    endpoint = os.path.join(ADMIN, "endpoint.json")
    write_private(endpoint, json.dumps({"format": 1, "protocol": "kap/1", "host": "127.0.0.1", "port": port, "pid": os.getpid(),
                                        "started": now(), "kiln": "0.2.0-dev.33.3", "admin": "stub",
                                        "server": {"id": "stub-1", "name": "Stub Isle"}}))
    append("starts.jsonl", {"at": now(), "pid": os.getpid(), "kapPort": port, "queryPort": q, "controlPort": cport})
    kiln_log(f"KAP/1 listening on 127.0.0.1:{port}")
    game_log("[Session] 'HostOnline' (up)!")
    game_log("LoadEcsScene to Run")
    for sig in (signal.SIGINT, signal.SIGTERM):
        signal.signal(sig, lambda *_: end("shutdown", 0, endpoint))
    while not stopping.is_set():
        try:
            c, _ = lsock.accept()
        except OSError:
            continue
        threading.Thread(target=serve, args=(c, token, endpoint), daemon=True).start()
    return 0


if __name__ == "__main__":
    sys.exit(main())

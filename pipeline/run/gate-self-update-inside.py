#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Inside the container of `gate-self-update.py launcher`, which has no network: a player's launcher of the last release finds the new one, which is
published here only, at its real addresses, and updates itself and the game's Kiln. The only thing done to it is what a player does: "Update".

    gate-self-update-inside.py          as root: the addresses, their certificate, the server, and then the player's part
    gate-self-update-inside.py press    as the player, in the launcher's session: presses the button, through the accessibility bus

    /release   the new release        /last      Launcher.AppImage, kilnctl and runtime.zip of the last one
    /player    the player's folders   /out       launcher.log, screens and facts.json, what was seen
What it means is said by gate-self-update.py."""
import glob
import hashlib
import http.client
import http.server
import json
import os
import re
import shutil
import ssl
import subprocess
import sys
import threading
import time
from urllib.parse import urlsplit

HOSTS = ("frostdev.io", "github.com")
# Kiln's releases on GitHub: where they are, and where they were. The launcher that updates itself here may be older than the move, and GitHub answers at both.
GITHUB = ("https://github.com/Kiln-Team/kiln/releases/", "https://github.com/frostdev-ops/kiln/releases/")
GAME = "/player/steam/steamapps/common/Enshrouded"
LOG = "/player/data/logs/launcher.log"
BUTTON = "Update"
SETTINGS = {"updateCheck": True, "savesKeep": 7}
PATIENCE = 120   # s for one thing that the launcher does by itself. It has seconds of its own to do most of them; a machine that packs a release meanwhile is slow, and a
                 # wait costs nothing where it does it


def feeds(root, channel, pin):
    """{address: file} of what is published: the manifests where launchers look for them, and the files that they name."""
    out = {f"https://frostdev.io/kiln/updates/{d}/latest.json": f"{root}/updates/frostdev.io/{d}/latest.json" for d in os.listdir(f"{root}/updates/frostdev.io")}
    for at in GITHUB:
        out[at + ("latest/download/latest.json" if channel == "stable" else f"download/updates-{channel}/latest.json")] = f"{root}/updates/github/latest.json"
    have = {os.path.basename(p): p for d in ("linux", "windows") for p in glob.glob(f"{root}/{d}/*")}
    for f in list(out.values()):
        with open(f, encoding="utf-8") as text:
            for p in json.load(text)["platforms"].values():
                if (name := os.path.basename(urlsplit(p["url"]).path)) in have:
                    out[p["url"]] = have[name]
    for artifact in (pin["pack"], pin["zip"]):
        for url in artifact["urls"]:
            out[url] = f"{root}/runtime/{artifact['name']}"
    return out


def download(url):
    """Wire for the test entry point only. No proxies, redirects, external addresses or remote roots."""
    with open("/last/pin.json", encoding="utf-8") as f:
        pin = json.load(f)
    parsed = urlsplit(url)
    if parsed.hostname not in HOSTS or url not in pin["pack"]["urls"]:
        return 1  # a fallback to the zip must not hide a broken pack
    try:
        conn = http.client.HTTPSConnection(parsed.hostname, timeout=30, context=ssl.create_default_context(cafile="/run/ca.pem"))
        conn.request("GET", parsed.path)
        reply = conn.getresponse()
        if reply.status != 200:
            return 1
        with open("/player/download-test/received", "wb") as copy:
            while part := reply.read(1 << 20):
                copy.write(part)
                sys.stdout.buffer.write(part)
        return 0
    except OSError:
        return 1  # the GitHub lab deliberately has no frostdev.io


def publish(files, asked):
    """The server for all of these addresses. asked: every request comes in here, with its answer."""
    class Handler(http.server.BaseHTTPRequestHandler):
        protocol_version = "HTTP/1.1"

        def do_GET(self):
            url = f"https://{self.headers.get('Host', '')}{urlsplit(self.path).path}"
            path = files.get(url)
            asked.append([round(time.time(), 1), url, 200 if path else 404])
            self.send_response(200 if path else 404)
            size = os.path.getsize(path) if path else 0
            self.send_header("Content-Length", str(size))
            self.end_headers()
            if path and self.command == "GET":
                with open(path, "rb") as f:
                    shutil.copyfileobj(f, self.wfile, 1 << 20)
        do_HEAD = do_GET

        def log_message(self, *_):
            pass
    server = http.server.ThreadingHTTPServer(("127.0.0.1", 443), Handler)
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    context.load_cert_chain("/run/site.pem", "/run/site.key")
    server.socket = context.wrap_socket(server.socket, server_side=True, do_handshake_on_connect=False)
    threading.Thread(target=server.serve_forever, daemon=True).start()


def certificates():
    """A certificate for the addresses, from an authority that only this container trusts."""
    names = ",".join(f"DNS:{h}" for h in HOSTS)
    for cmd in (["req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "2", "-subj", "/CN=Lab", "-keyout", "/run/ca.key", "-out", "/run/ca.pem",
                 "-addext", "basicConstraints=critical,CA:TRUE", "-addext", "keyUsage=critical,keyCertSign"],
                ["req", "-newkey", "rsa:2048", "-nodes", "-subj", f"/CN={HOSTS[0]}", "-keyout", "/run/site.key", "-out", "/run/site.csr"]):
        subprocess.run(["openssl", *cmd], check=True, capture_output=True)
    with open("/run/ext", "w", encoding="ascii") as f:
        f.write(f"subjectAltName={names}\nextendedKeyUsage=serverAuth\nbasicConstraints=critical,CA:FALSE\n")
    subprocess.run(["openssl", "x509", "-req", "-in", "/run/site.csr", "-CA", "/run/ca.pem", "-CAkey", "/run/ca.key", "-CAcreateserial", "-days", "2",
                    "-extfile", "/run/ext", "-out", "/run/site.pem"], check=True, capture_output=True)
    with open("/run/ca.pem", encoding="ascii") as f, open("/etc/ssl/certs/ca-certificates.crt", "a", encoding="ascii") as to:
        to.write(f.read())


def put(path, text):
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "w", encoding="utf-8") as f:
        f.write(text)


def said(path=LOG):
    try:
        with open(path, encoding="utf-8", errors="replace") as f:
            return f.read()
    except FileNotFoundError:
        return ""


def until(pattern, seconds, alive=lambda: True):
    """Waits until the launcher's log has a line like this. False: it did not come in time, or the launcher is gone."""
    end = time.monotonic() + seconds
    while time.monotonic() < end:
        if re.search(pattern, said()):
            return True
        if not alive():
            return bool(re.search(pattern, said()))
        time.sleep(0.25)
    return False


def sha256(path):
    with open(path, "rb") as f:
        return hashlib.file_digest(f, "sha256").hexdigest() if hasattr(hashlib, "file_digest") else hashlib.sha256(f.read()).hexdigest()


def receipt():
    try:
        with open(f"{GAME}/kiln/.install.json", encoding="utf-8") as f:
            return json.load(f)["runtime"]["version"]
    except (OSError, ValueError, KeyError) as e:
        return f"unreadable: {e!r}"


def main():
    new, channel, source = os.environ["NEW"], os.environ["CHANNEL"], os.environ["SOURCE"]
    uid, gid = int(os.environ["OWNER_UID"]), int(os.environ["OWNER_GID"])
    subprocess.run(f"getent group {gid} >/dev/null || groupadd -g {gid} player; useradd -m -o -u {uid} -g {gid} player; install -d -o {uid} -g {gid} -m 700 /run/player",
                   shell=True, check=True)
    down = "frostdev.io" if source == "github" else ""   # nobody listens at 127.0.0.2
    with open("/etc/hosts", "a", encoding="ascii") as f:
        f.writelines(f"{'127.0.0.2' if h == down else '127.0.0.1'} {h}\n" for h in HOSTS)
    certificates()
    asked = []
    with open("/last/pin.json", encoding="utf-8") as f:
        pin = json.load(f)
    publish(feeds("/release", channel, pin), asked)

    # the player: a game with the last release in it, the launcher of the last release, settings of their own
    env = {"PATH": "/usr/bin:/bin", "HOME": "/home/player", "LANG": "C.UTF-8", "TMPDIR": "/player/tmp", "XDG_RUNTIME_DIR": "/run/player", "KILN_DATA_DIR": "/player/data",
           "KILN_STEAM_ROOTS": "/player/steam", "KILN_LAUNCHER_NO_WEBGL": "1", "KILN_LAUNCH_DRY_RUN": "1", "LIBGL_ALWAYS_SOFTWARE": "1", "GALLIUM_DRIVER": "llvmpipe",
           "SSL_CERT_FILE": "/etc/ssl/certs/ca-certificates.crt", "GDK_BACKEND": "x11", "DISPLAY": ":99", "APPIMAGE_EXTRACT_AND_RUN": "1", "RUST_BACKTRACE": "1"}
    player = dict(user=uid, group=gid, extra_groups=[], env=env, cwd="/player")
    app = "/player/Kiln.AppImage"
    shutil.copy("/last/Launcher.AppImage", app)
    put(f"{GAME}/enshrouded.exe", "a stand-in for the game\n")
    put("/player/steam/steamapps/libraryfolders.vdf", '"libraryfolders"\n{\n\t"0"\n\t{\n\t\t"path"\t\t"/player/steam"\n\t\t"apps"\n\t\t{\n\t\t\t"1203620"\t\t"1"\n\t\t}\n\t}\n}\n')
    put("/player/steam/steamapps/appmanifest_1203620.acf",
        '"AppState"\n{\n\t"appid"\t\t"1203620"\n\t"name"\t\t"Enshrouded"\n\t"StateFlags"\t\t"4"\n\t"installdir"\t\t"Enshrouded"\n\t"buildid"\t\t"1"\n}\n')
    put("/player/data/settings.json", json.dumps({**SETTINGS, "updateChannel": channel}))
    os.makedirs("/player/tmp", exist_ok=True)
    subprocess.run(["chown", "-R", f"{uid}:{gid}", "/player"], check=True)
    os.chmod(app, 0o755)
    r = subprocess.run(["/last/kilnctl", "bundle", "install", "/last/runtime.zip", "--dir", GAME, "--real"], capture_output=True, text=True, **player)
    print(r.stdout + r.stderr, flush=True)
    facts = dict(game_before=receipt(), game_install=r.returncode, new=new, source=source)

    # Production rejects local IPs and private roots. Exercise the same launcher library on an empty
    # folder over a lab-only transport, then let the actual signed program resume from the received pack.
    test = {**player, "env": {**env, "KILN_DATA_DIR": "/player/download-test"}}
    fetch = subprocess.run(["/last/gate-runtime", new], timeout=PATIENCE * 2, **test)
    url = pin["pack"]["urls"][int(source == "github")]
    received = "/player/download-test/received"
    facts["runtime_url"] = url
    facts["download"] = (fetch.returncode == 0 and any(u == url and code == 200 for _, u, code in asked)
                         and os.path.isfile(received) and sha256(received) == pin["pack"]["sha256"])

    os.makedirs("/run/screen", exist_ok=True)
    x = subprocess.Popen(["Xvfb", ":99", "-screen", "0", "1600x1000x24", "-fbdir", "/run/screen", "-nolisten", "tcp"], stderr=subprocess.DEVNULL)
    for _ in range(100):
        if subprocess.run(["xwininfo", "-root"], env=env, capture_output=True).returncode == 0:
            break
        time.sleep(0.2)
    else:
        facts["trouble"] = "no display"

    def screen(name):
        try:
            shutil.copy("/run/screen/Xvfb_screen0", f"/out/{name}.xwd")
        except OSError as e:
            print(f"no picture {name}: {e}", flush=True)
    # one session for the launcher, the one that follows it, and whoever presses the button
    session = subprocess.Popen(["dbus-run-session", "--", "bash", "-c", 'echo "$DBUS_SESSION_BUS_ADDRESS" >/player/bus; /player/Kiln.AppImage; echo "the launcher ended: $?"; exec sleep 600'],
                               stdout=open("/out/output.log", "w", encoding="utf-8"), stderr=subprocess.STDOUT, start_new_session=True, **player)
    began = time.monotonic()

    def alive():
        return session.poll() is None
    try:
        n = re.escape(new)
        facts["started"] = until(r"Kiln Launcher \S+ \(pid \d+", PATIENCE, alive)
        facts["offered"] = facts["started"] and until(rf"automatic check \([a-z]+\): \S+ offers {n}\b", PATIENCE, alive)
        screen("1-offer")
        if facts["offered"]:
            if facts["download"]:
                stage = f"/player/data/runtime/.download/{pin['pack']['sha256'][:16]}"
                subprocess.run(["mkdir", "-p", stage], check=True, **player)
                subprocess.run(["mv", received, f"{stage}/{pin['pack']['name']}"], check=True, **player)
            with open("/player/bus", encoding="ascii") as f:
                env["DBUS_SESSION_BUS_ADDRESS"] = f.read().strip()
            p = subprocess.run([sys.executable, "-I", os.path.abspath(__file__), "press"], capture_output=True, text=True, timeout=PATIENCE + 60, **player)
            print(p.stdout + p.stderr, flush=True)
            facts["pressed"], facts["buttons"] = p.returncode == 0, p.stdout.strip().splitlines()[-1:]
        if facts.get("pressed"):
            facts["heard"] = until("update: install requested", 5, alive)
            until(rf"{n} from \S+ is in place|task: update_install\S* failed", PATIENCE, alive)   # a launcher that says no does not try again by itself
            facts["in_place"] = until(rf"{n} from \S+ is in place", 0.5, alive)
            screen("2-in-place")
            facts["file"] = sha256(app)
            facts["restarted"] = facts["in_place"] and until(rf"restarting into {n}\b", PATIENCE, alive)
            facts["runs"] = facts["restarted"] and until(rf"Kiln Launcher {n} \(pid \d+", PATIENCE)
            facts["updated"] = facts["runs"] and until(rf"updated from \S+ to {n}\b", 30)
            end = time.monotonic() + PATIENCE
            while facts["updated"] and receipt() == facts["game_before"] and time.monotonic() < end:
                time.sleep(0.5)
            until(r"runtime_install-\S+ done", 10 if facts["updated"] else 0)
            screen("3-updated")
    except subprocess.TimeoutExpired as e:
        facts["trouble"] = f"{e.cmd[-1]} did not end"
    finally:
        os.killpg(session.pid, 15)
        x.kill()
    facts["game_after"] = receipt()
    try:
        with open("/player/data/settings.json", encoding="utf-8") as f:
            facts["settings"] = json.load(f)
    except (OSError, ValueError) as e:
        facts["settings"] = {"unreadable": repr(e)}
    facts.update(asked=asked, seconds=round(time.monotonic() - began, 1), log=said().splitlines()[-400:])
    if os.path.exists(LOG):
        shutil.copy(LOG, "/out/launcher.log")
    with open("/out/facts.json", "w", encoding="utf-8") as f:
        json.dump(facts, f)
    subprocess.run(["chown", "-R", f"{uid}:{gid}", "/out", "/player"], check=True)


def press():
    """Looks for a button with exactly this name in every program of the session, for as long as PATIENCE, and presses it until the log says that it was heard."""
    import gi
    gi.require_version("Atspi", "2.0")
    from gi.repository import Atspi
    Atspi.init()
    seen, end = [], time.monotonic() + PATIENCE

    def buttons(node, depth=0):
        if node is None or depth > 60:
            return
        try:
            if node.get_role() == Atspi.Role.PUSH_BUTTON:
                yield node
            for i in range(node.get_child_count()):
                yield from buttons(node.get_child_at_index(i), depth + 1)
        except Exception:  # GLib.Error: that part of the page is gone meanwhile
            return
    while time.monotonic() < end:
        found = list(buttons(Atspi.get_desktop(0)))
        seen = sorted({b.get_name() or "?" for b in found})
        for b in found:
            if b.get_name() == BUTTON and b.get_action_iface() is not None:
                b.do_action(0)
                for _ in range(20):
                    if "update: install requested" in said():
                        print(json.dumps(["pressed", BUTTON]))
                        return 0
                    time.sleep(0.1)
        time.sleep(0.5)
    print(json.dumps(seen))
    return 1


if __name__ == "__main__":
    if sys.argv[1:2] == ["download"]:
        sys.exit(download(sys.argv[2]))
    sys.exit(press() if sys.argv[1:] == ["press"] else main())

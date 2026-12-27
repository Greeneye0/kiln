#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The packages of the launcher's pages, from bun.lock, without the network in the step that uses them.

    bun-packages.py fetch LOCK         (a step of kind "fetch") bun.tar: every package of a bun.lock that Linux x64 installs, each
                                       checked against the lock's integrity. As fetch.py does it for npm; `fetch.py update` knows it too
    bun-packages.py install DIR TAR    `bun install --frozen-lockfile` in DIR, from that tar. bun itself lays out node_modules and
                                       compares each package with the lock again; it is told that npm's registry is on this machine"""
import base64
import http.server
import json
import os
import re
import subprocess
import sys
import tarfile
import threading

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from fetch import all_of, pack, stop, text_of  # noqa: E402


def fits(meta):
    """bun writes "os": "linux" or a list, "!win32" for all but one, "none" for a package that nothing installs."""
    for key, mine in (("os", "linux"), ("cpu", "x64")):
        said = meta.get(key)
        said = [said] if isinstance(said, str) else said or []
        if said and mine not in said and not (all(x.startswith("!") for x in said) and f"!{mine}" not in said):
            return False
    return True


def packages(text, where):
    """{path in the registry: (hash kind, hex)} for the text of a bun.lock (JSON with commas before closing brackets)."""
    out = {}
    lock = json.loads(re.sub(r",(\s*[}\]])", r"\1", text))
    for key, row in lock["packages"].items():
        name, _, version = row[0].rpartition("@")
        if "@workspace:" in row[0]:
            continue
        if len(row) != 4 or row[1] or not re.fullmatch(r"\d[0-9A-Za-z.+-]*", version) or not re.match(r"sha(256|384|512)-", row[3]):
            stop(f"{where}: {key} is {row[0]} from {row[1] if len(row) > 1 else '?'!r}: only npm's registry with an integrity is taken")
        if fits(row[2]):
            kind, _, sum_ = row[3].partition("-")
            out[f"{name}/-/{name.rpartition('/')[2]}-{version}.tgz"] = (kind, base64.b64decode(sum_).hex())
    return out


def fetch(where):
    rows = packages(text_of(where).decode(), where)
    pack(f"{os.environ['PIPE_OUT']}/bun.tar", all_of([(path, f"https://registry.npmjs.org/{path}", *sum_) for path, sum_ in rows.items()]))


def install(to, tar):
    with tarfile.open(tar) as t:
        files = {"/" + m.name: t.extractfile(m).read() for m in t}
    missing = []

    class Registry(http.server.BaseHTTPRequestHandler):
        protocol_version = "HTTP/1.1"

        def do_GET(self):
            path = self.path.replace("%2f", "/").replace("%2F", "/").replace("%40", "@")
            data = files.get(path)
            if data is None:
                missing.append(path)
            self.send_response(404 if data is None else 200)
            self.send_header("Content-Length", str(len(data or b"")))
            self.end_headers()
            self.wfile.write(data or b"")

        def log_message(self, *a):
            pass

    server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Registry)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    env = {**os.environ, "BUN_CONFIG_REGISTRY": f"http://127.0.0.1:{server.server_port}/", "BUN_INSTALL_CACHE_DIR": f"{os.environ['HOME']}/.bun-cache"}
    code = subprocess.run(["bun", "install", "--frozen-lockfile", "--no-progress"], cwd=to, env=env).returncode
    server.shutdown()
    if missing:
        print("bun-packages: bun asked for what bun.tar does not hold: " + ", ".join(sorted(set(missing))[:10])
              + "\n  bun.lock has changed since: pipeline/run/fetch.py update fetch-launcher-bun", file=sys.stderr)
    return code or bool(missing)


if __name__ == "__main__":
    if len(sys.argv) == 3 and sys.argv[1] == "fetch":
        fetch(sys.argv[2])
    elif len(sys.argv) == 4 and sys.argv[1] == "install":
        sys.exit(install(*sys.argv[2:]))
    else:
        sys.exit(__doc__)

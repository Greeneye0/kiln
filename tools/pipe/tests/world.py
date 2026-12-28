# SPDX-License-Identifier: MIT
"""A made-up outside world for the publish steps, all of it in one temporary folder: a web server (a folder, reached through a stand-in
for ssh and over HTTP on this machine), git remotes, a site, GitHub (a stand-in for gh with the real one's habits), Nexus and a Docker registry
(the mocks that nexus.py's and oci_push.py's own tests use). Nothing here can reach a real host: the stand-ins refuse every other name.

Every call to the outside is two moments, before it takes effect and after it did but before the caller hears of it. A test can stop
time at any of them and kill the step there."""
import copy
import hashlib
import http.server
import importlib.util
import json
import os
import re
import shutil
import subprocess
import sys
import threading
import time
import types
import urllib.parse
from pathlib import Path

from tests.made_up import GIT, PIPE, release_steps

import execute
import formats
import graph as graphs
import keys

KILN = os.path.dirname(os.path.dirname(PIPE))
OLDER, OLD, V, API = "1.2.0-dev.4.0", "1.2.0-dev.4.1", "1.2.0-dev.4.2", "0.2.7"
STABLE = "1.1.0"   # is out in the stable channel, in a world that has one
HOST, GITHUB = "test-host", "example/kiln"
BANNER = "Fewer surprises."


def module(name, path):
    spec = importlib.util.spec_from_file_location(name, path)
    m = importlib.util.module_from_spec(spec)
    sys.modules[name] = m
    spec.loader.exec_module(m)
    return m


sys.path[:0] = [f"{KILN}/docker/server/tests", f"{KILN}/docker/server/scripts"]
nexus_tests = module("nexus_tests", f"{KILN}/tools/release/test_nexus.py")
oci_tests = module("oci_tests", f"{KILN}/docker/server/tests/test_oci_push.py")
KEY, MOD, KINDS = nexus_tests.KEY, nexus_tests.MOD, nexus_tests.nexus.KINDS

PAGE = f"""[quote]
[center][size=5][b]Kiln {OLD} is out[/b][/size][/center]
[b][color=#F9C74F]New in 4.1[/color][/b] An older thing.
[b][color=#F9C74F]Mod authors[/color][/b] Mod API [b]0.2.6[/b] (use the 4.1 SDK).
[url=https://example.invalid/tag/v{OLD}]What's new in 4.1[/url] [url=https://example.invalid/notes/dev-4-1]notes[/url]
[/quote]
Kiln is a mod framework. It said so in 4.1 too."""

MOMENT = r'''
moment() {
  exec 7<>"/dev/tcp/127.0.0.1/$(cat "$world/port")"
  printf 'GET /_moment/%s/%s HTTP/1.0\r\n\r\n' "$1" "$2" >&7
  cat <&7 >/dev/null; exec 7>&-
}
'''
SSH = r'''#!/bin/bash
world=@WORLD@
@MOMENT@
while [[ $1 == -* ]]; do case $1 in -o|-l) shift 2;; *) shift;; esac; done
host=$1; shift
[[ $host == test-host ]] || { echo "stand-in for ssh: $host is not the test host" >&2; exit 255; }
[[ ! -e $world/ssh-down ]] || { echo "ssh: connect to host $host port 22: Connection timed out" >&2; exit 255; }
printf '%s\n' "$*" >>"$world/log/ssh"
moment ssh before
bash -c "$*"; rc=$?
moment ssh after
exit $rc
'''
GIT_ = r'''#!/bin/bash
world=@WORLD@
@MOMENT@
if [[ " $* " == *" push "* ]]; then
  printf '%s\n' "$*" >>"$world/log/push"
  moment push before
  @GIT@ "$@"; rc=$?
  moment push after
  exit $rc
fi
exec @GIT@ "$@"
'''
CURL = r'''#!/bin/bash
args=()
for a; do
  case $a in
    https://github.com/@GITHUB@/releases/download/v*/kiln-runtime-*)
      a="http://127.0.0.1:$(cat @WORLD@/port)/_github/${a#*/releases/download/}" ;;
    *://127.0.0.1:*) ;;
    *://*) echo "stand-in for curl: $a is not on this machine" >&2; exit 6 ;;
  esac
  args+=("$a")
done
exec @CURL@ "${args[@]}"
'''
GH = r'''#!/usr/bin/env -S python3 -I -S
"""Behaves like gh with a repository's releases: drafts have no tag yet, two of one tag can exist, an upload that was cut off stays there as
"starter", and a release that is published makes its tag at its target, which must be a commit GitHub has."""
import fcntl, hashlib, json, os, re, shutil, socket, subprocess, sys
WORLD, REPO = "@WORLD@", "@GITHUB@"
HERE = f"{WORLD}/github"
argv = sys.argv[1:]
with open(f"{WORLD}/log/gh", "a") as f:
    f.write(json.dumps(argv) + "\n")

def moment(name, when):
    s = socket.create_connection(("127.0.0.1", int(open(f"{WORLD}/port").read())))
    s.sendall(f"GET /_moment/{name}/{when} HTTP/1.0\r\n\r\n".encode())
    while s.recv(4096): pass

def die(text, code=1):
    print(text, file=sys.stderr); sys.exit(code)

def load():
    return json.load(open(f"{HERE}/state.json"))

def save(d):
    json.dump(d, open(f"{HERE}/state.new", "w"), indent=1); os.replace(f"{HERE}/state.new", f"{HERE}/state.json")

def git(*a):
    return subprocess.run(["@GIT@", "-C", f"{WORLD}/remote/kiln.git", *a], capture_output=True, text=True)

def show(r):
    return {**r, "html_url": f"https://github.invalid/{REPO}/releases/tag/" + (r["tag_name"] if not r["draft"] else f"untagged-{r['id']:020x}"),
            "assets": [{k: a[k] for k in ("name", "state", "digest", "size")} for a in r["assets"]]}

if os.path.exists(f"{WORLD}/gh-down"):
    die("error connecting to api.github.com")
lock = os.open(f"{HERE}/lock", os.O_CREAT | os.O_RDWR); fcntl.flock(lock, fcntl.LOCK_EX)
if argv[0] == "api":
    m = re.fullmatch(rf"repos/{REPO}/releases\?per_page=(\d+)&page=(\d+)", argv[1])
    if m:
        n, p = int(m[1]), int(m[2])
        print(json.dumps([show(r) for r in reversed(load()["releases"])][n * (p - 1):n * p])); sys.exit()
    m = re.fullmatch(rf"repos/{REPO}/releases/(latest|tags/(.+))", argv[1])
    if m:
        out = [r for r in load()["releases"] if not r["draft"] and (r["tag_name"] == m[2] if m[2] else not r["prerelease"])]
        r = next((r for r in out if r["id"] == load().get("latest")), out[-1] if out else None)
        if not r: print('{"message":"Not Found","status":"404"}'); die("gh: Not Found (HTTP 404)")
        print(json.dumps(show(r))); sys.exit()
    if argv[1] == f"repos/{REPO}":
        print(json.dumps({"full_name": REPO, "permissions": {"push": not os.path.exists(f"{WORLD}/gh-reads-only")}})); sys.exit()
    m = re.fullmatch(rf"repos/{REPO}/git/ref/tags/(.+)", argv[1])
    if m:
        r = git("rev-parse", "-q", "--verify", f"refs/tags/{m[1]}^{{commit}}")
        if r.returncode: print('{"message":"Not Found","status":"404"}'); die("gh: Not Found (HTTP 404)")
        print(json.dumps({"ref": f"refs/tags/{m[1]}", "object": {"sha": r.stdout.strip(), "type": "commit"}})); sys.exit()
    die(f"stand-in for gh: api {argv[1]} is unknown")
assert argv[0] == "release", argv
what, a, o, words = argv[1], argv[2:], {}, []
while a:
    x = a.pop(0)
    if x in ("--repo", "--target", "--title", "--notes", "--notes-file", "--pattern", "--output"): o[x[2:]] = a.pop(0)
    elif x.startswith("--"): k, eq, v = x[2:].partition("="); o[k] = v != "false"
    else: words.append(x)
assert o.get("repo") == REPO, o
tag, files, d = words[0], words[1:], load()
r = next((r for r in d["releases"] if r["tag_name"] == tag), None)
if what != "create" and r is None: die("release not found")

def upload(path):
    global d, r
    name, data = os.path.basename(path), open(path, "rb").read()
    if any(x["name"] == name for x in r["assets"]):
        if not o.get("clobber"): die(f"asset under the same name already exists: [{name}]")
        r["assets"] = [x for x in r["assets"] if x["name"] != name]
    x = {"name": name, "state": "starter", "digest": None, "size": 0}
    r["assets"].append(x); save(d)
    moment("gh-asset", "before")
    os.makedirs(f"{HERE}/assets/{r['id']}", exist_ok=True)
    open(f"{HERE}/assets/{r['id']}/.{name}.new", "wb").write(data)
    os.replace(f"{HERE}/assets/{r['id']}/.{name}.new", f"{HERE}/assets/{r['id']}/{name}")   # somebody may read it right now
    x.update(state="uploaded", digest="sha256:" + hashlib.sha256(data).hexdigest(), size=len(data)); save(d)

def publish():
    if git("rev-parse", "-q", "--verify", f"refs/tags/{tag}").returncode:
        if git("cat-file", "-e", r["target_commitish"] + "^{commit}").returncode: die("HTTP 422: Validation Failed: target_commitish is invalid")
        git("update-ref", f"refs/tags/{tag}", r["target_commitish"])
    if tag not in d["tags_made"]:  # also when an earlier call was killed right between the two
        d["tags_made"].append(tag)
    r["draft"] = False

if what == "download":
    p = f"{HERE}/assets/{r['id']}/{o['pattern']}"
    if not os.path.exists(p): die("no assets match the file pattern")
    shutil.copyfile(p, o["output"]); sys.exit()
moment("gh", "before")
if what == "create":
    r = {"id": d["next"], "tag_name": tag, "name": o.get("title", ""), "draft": bool(o.get("draft")), "prerelease": bool(o.get("prerelease")), "target_commitish": o["target"],
         "body": o.get("notes") if "notes" in o else open(o["notes-file"]).read(), "assets": []}
    d["next"] += 1; d["releases"].append(r)
    if not r["draft"]: publish()
    for f in files: upload(f)
elif what == "edit":
    for k, to in (("target", "target_commitish"), ("title", "name")):
        if k in o: r[to] = o[k]
    if "notes-file" in o: r["body"] = open(o["notes-file"]).read()
    if "prerelease" in o: r["prerelease"] = o["prerelease"]
    if o.get("draft") is False: publish()
    elif o.get("draft"): r["draft"] = True
    if o.get("latest"):
        if r["draft"] or r["prerelease"]: die("HTTP 422: Validation Failed: a draft or a pre-release cannot be the latest release")
        d["latest"] = r["id"]
elif what == "upload":
    for f in files: upload(f)
elif what == "delete-asset":
    r["assets"] = [x for x in r["assets"] if x["name"] != words[1]]
else: die(f"stand-in for gh: release {what} is unknown")
save(d)
moment("gh", "after")
'''


def run(*argv, cwd=None, env=None):
    r = subprocess.run(argv, cwd=cwd, capture_output=True, text=True, env={**os.environ, **GIT, **(env or {})})
    if r.returncode:
        raise AssertionError(f"{' '.join(map(str, argv))[:200]} ended {r.returncode}:\n{r.stdout[-1500:]}{r.stderr[-1500:]}")
    return r.stdout.strip()


def put(path, data="", mode=0o644):
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "wb") as f:
        f.write(data if isinstance(data, bytes) else data.encode())
    os.chmod(path, mode)


def read(path):
    with open(path, encoding="utf-8") as f:
        return f.read()


class World:
    """World(folder) makes everything as it is before a release; World(folder, like=other.keep(…)) is a copy with servers of its own.
    v and channels: the release that is made in it. stable: one is out in the stable channel already."""

    def __init__(self, base, like=None, v=V, channels=("dev", "beta"), stable=False, sdk_site=False):
        self.base = os.path.realpath(base)
        self.v, self.channels, self.stable = (like.v, like.channels, like.stable) if like else (v, tuple(channels), stable)
        self.sdk_site = like.sdk_site if like else sdk_site
        self.plain, self.build_id = self.v.partition("-beta.")[0], self.v.replace("-beta.", "+beta.")
        self.kiln, self.web, self.release, self.state = (f"{self.base}/{x}" for x in ("kiln", "web", "release", "state"))
        self.receipt = ""
        self._lock, self.moments, self.kill_at, self.dead = threading.Lock(), [], 0, threading.Event()
        self.stop = threading.Event()
        self.nexus, self.registry = nexus_tests.Mock(), oci_tests.MockRegistryState()
        self._servers = [self._serve(self._web_handler()), self._serve(self._nexus_handler())]
        self._registry = oci_tests.MockRegistryServer(self.registry)
        self._registry_moments()
        self._registry.__enter__()
        self.port, self.nexus_port = (s.server_address[1] for s in self._servers)
        self._graph = None
        self.late, self._shown = 0, {}   # after a POST the Nexus page still shows what was there before, for so many seconds
        if like is None:
            os.makedirs(f"{self.base}/log")
            self._outside()
            self._checkout()
            self._folders()
            self._sites()
            self._tools()
        else:
            self.take(like)

    def close(self):
        for s in self._servers:
            s.shutdown()
            s.server_close()
        self._registry.__exit__()

    # ------------------------------------------------------------ servers

    @staticmethod
    def _serve(handler):
        s = http.server.ThreadingHTTPServer(("127.0.0.1", 0), handler)
        s.daemon_threads = True
        threading.Thread(target=s.serve_forever, kwargs={"poll_interval": 0.05}, daemon=True).start()
        return s

    def moment(self, name, when):
        """False: time stopped here and the step is dead."""
        with self._lock:
            self.moments.append(f"{name} {when}")
            here = len(self.moments) == self.kill_at
        if here:
            self.stop.set()
            self.dead.wait(20)
        return not here

    def _web_handler(world):
        class Handler(http.server.BaseHTTPRequestHandler):
            def log_message(self, *a):
                pass

            def do_HEAD(self):
                self.do_GET()

            def do_GET(self):
                path = urllib.parse.unquote(self.path.split("?")[0])
                if path.startswith("/_moment/"):
                    if world.moment(*path.split("/")[2:]):
                        self.answer(b"")
                    return
                if path == "/health":
                    data = json.dumps({"ok": True, "kiln": read(f"{world.web}/mcp/program").strip(),
                                       "bundle": os.readlink(f"{world.web}/mcp/current.zip").removeprefix("kiln-mcp-data-").removesuffix(".zip")}).encode()
                    return self.answer(data)
                try:
                    file = f"{world.web}{path}"
                    if path.startswith("/_github/"):
                        _, _, tag, name = path.split("/")
                        for r in world.releases(tag):
                            if not r["draft"]:
                                file = f"{world.base}/github/assets/{r['id']}/{name}"
                    with open(file, "rb") as f:
                        self.answer(f.read())
                except (FileNotFoundError, IsADirectoryError):
                    self.answer(b"", 404)

            def answer(self, data, code=200):
                self.send_response(code)
                self.send_header("Content-Length", str(len(data)))
                self.end_headers()
                try:
                    if self.command == "GET":
                        self.wfile.write(data)
                except (BrokenPipeError, ConnectionResetError):
                    pass  # the step that asked was killed
        return Handler

    def _nexus_handler(world):
        base = nexus_tests.handler_for(world.nexus, "")

        class Handler(base):
            def _handle(self):
                mock = world.nexus
                self.__class__.base = f"http://127.0.0.1:{world.nexus_port}"
                self.acts = self.command != "GET"
                if self.acts and not world.moment(f"nexus-{self.command}", "before"):
                    self.close_connection = True
                    return None
                if world.late and self.command == "POST" and (self.path == "/mod-files" or self.path.endswith(("/versions", "/changelogs"))):
                    world._shown = {k: (time.monotonic() + world.late, copy.deepcopy(getattr(mock, k))) for k in ("files", "changelogs")}
                shown = world._shown.get(self.path.rpartition("/")[2]) if self.command == "GET" else None
                if shown and time.monotonic() < shown[0]:
                    what = self.path.rpartition("/")[2]
                    now = getattr(mock, what)
                    setattr(mock, what, shown[1])
                    try:
                        return self._answer(mock)
                    finally:
                        setattr(mock, what, now)
                return self._answer(mock)

            def _answer(self, mock):
                if self.command == "GET" and self.headers.get("apikey") == KEY:
                    if self.path == f"/mods/{MOD}":  # the site keeps line breaks as "<br />" before each line
                        return self._send(200, {"data": {"id": MOD, "name": "Kiln", "version": "1.0", "status": "published",
                                                         "description": mock.description.replace("\n", "<br />\n")}})
                    if self.path == f"/mods/{MOD}/changelogs":
                        rows = [{"id": str(i), "version": c["version"], "entries": [x for x in c["changelog"].split("\n") if x.strip()]} for i, c in enumerate(mock.changelogs, 1)]
                        return self._send(200, {"data": rows})
                return base._handle(self)

            def _send(self, code, obj=None, headers=None):
                if self.acts and not world.moment(f"nexus-{self.command}", "after"):
                    self.close_connection = True
                    return
                if obj:  # the mock was made before its server's port was known
                    obj = json.loads(json.dumps(obj).replace('"/storage/', f'"{self.base}/storage/'))
                base._send(self, code, obj, headers)
            do_GET = do_POST = do_PUT = do_PATCH = _handle
        return Handler

    def _registry_moments(world):
        handler = world._registry._httpd.RequestHandlerClass
        old_handle, old_send = handler._handle, handler._send

        def _handle(self):
            self.acts = self.command in ("PUT", "POST", "PATCH")
            if self.acts and not world.moment(f"registry-{self.command}", "before"):
                self.close_connection = True
                return
            path = self.path.split("?")[0]
            if "/manifests/" in path and self.command in ("GET", "HEAD") and world.registry.check_auth(self.headers):
                repo, ref = path.removeprefix("/v2/").rsplit("/manifests/", 1)
                found = world.registry.manifests.get((repo, urllib.parse.unquote(ref)))
                if found:
                    return self._send(200, found[1], {"Content-Type": found[0], "Docker-Content-Digest": oci_tests._sha256_digest(found[1])})
                return self._send(404, b'{"errors":[{"code":"MANIFEST_UNKNOWN"}]}')
            old_handle(self)

        def _send(self, *a, **k):
            if self.acts and not world.moment(f"registry-{self.command}", "after"):
                self.close_connection = True
                return
            old_send(self, *a, **k)
        handler._handle, handler._send = _handle, _send

    # ------------------------------------------------------------ what is there before a release

    def _outside(self):
        for name in ("kiln", "site", "public"):
            run("git", "init", "-q", "--bare", "-b", "main", f"{self.base}/remote/{name}.git")
        for v in (OLDER, OLD, *([STABLE] if self.stable else [])):
            put(f"{self.web}/downloads/{v}/sdk/api/index.html", v)
            put(f"{self.web}/downloads/{v}/linux/launcher", v)
        for ch, v in self.out().items():
            put(f"{self.web}/updates/{ch}/latest.json", json.dumps(self.old_manifest(v, f"https://test.example.invalid/downloads/{v}/linux/launcher"), indent=1) + "\n")
        put(f"{self.web}/status/feed.json", json.dumps({"format": 1, "updatedAt": "2026-12-01T00:00:00Z", "poll": {"minSeconds": 60, "maxSeconds": 180}, "announcements": [],
            "latest": {ch: {"version": OLD, "publishedAt": "2026-12-01T00:00:00Z", "summary": None, "notesUrl": None} for ch in ("dev", "beta")}}, indent=2) + "\n")
        os.symlink(f"downloads/{OLD}/sdk/api", f"{self.web}/api")
        put(f"{self.web}/mcp/kiln-mcp-data-{OLD}.zip", "old")
        put(f"{self.web}/mcp/program", OLD)
        os.symlink(f"kiln-mcp-data-{OLD}.zip", f"{self.web}/mcp/current.zip")
        put(f"{self.base}/registry.env", f"REGISTRY_PUSH_USER={self.registry.expected_user}\nREGISTRY_PUSH_TOKEN={self.registry.expected_password}\n", 0o600)
        put(f"{self.base}/nexus.env", f"NEXUS_API_KEY={KEY}\n", 0o600)
        old = json.dumps({"schemaVersion": 2, "mediaType": "application/vnd.oci.image.manifest.v1+json", "config": {"digest": "sha256:0"}, "layers": []}).encode()
        for tag in ("dev", "latest", OLD, *(["stable"] if self.stable else [])):
            self.registry.manifests["kiln/server", tag] = ("application/vnd.oci.image.manifest.v1+json", old)
        self.registry.manifests["kiln/server", oci_tests._sha256_digest(old)] = ("application/vnd.oci.image.manifest.v1+json", old)
        self.registry.blobs["sha256:0"] = b""
        self.old_image = oci_tests._sha256_digest(old)
        self.nexus.description = PAGE
        self.nexus.polls_before_available = 0
        self.nexus.files = [{"id": f"F{i}", "name": KINDS[k][1], "versions": 5} for i, k in enumerate(("launcher-linux", "launcher-windows", "sdk"), 1)]

    def out(self):
        """{channel: the version that is out in it before this release}"""
        return {"dev": OLD, "beta": OLD, **({"stable": STABLE} if self.stable else {})}

    @staticmethod
    def old_manifest(v, url):
        return {"version": v, "platforms": {"linux-x86_64": {"url": url, "size": len(v), "sha256": "0" * 64, "signature": "old"}}}

    def _checkout(self):
        """The parts of Kiln's own repository that publishing reads: the real scripts, and small made-up sources."""
        put(f"{self.kiln}/pipeline/steps.toml", release_steps())
        for p in ("pipeline/checks/publish.toml", "pipeline/run/api-baseline.py", "pipeline/run/last-release.py", "pipeline/run/fetch.py", "docker/server/scripts/oci_push.py", "launcher/src-tauri/tauri.conf.json", "tools/pipe/release.py",
                  "tools/pipe/formats.py", "tools/release/nexus.py", "tools/release/roadmap.py", "tools/release/github-draft.sh", "tools/status/feed.py", "tools/docs-site/latest.py",
                  *(str(p.relative_to(KILN)) for g in ("pipeline/run/*.sh", "tools/release/templates/*", "tools/release/lib/*.py", "tools/release/lib/*.sh") for p in Path(KILN).glob(g))):
            os.makedirs(os.path.dirname(f"{self.kiln}/{p}"), exist_ok=True)
            shutil.copy(f"{KILN}/{p}", f"{self.kiln}/{p}")
            os.chmod(f"{self.kiln}/{p}", os.stat(f"{KILN}/{p}").st_mode | 0o200)  # in a step they are read only
        for name in ("check-sums", "check-deb", "check-bundle", "check-cli", "check-glibc", "gate-lab"):  # they have tests of their own, and need a real build
            put(f"{self.kiln}/pipeline/run/{name}.sh", "#!/bin/sh\necho looked\n", 0o755)
        path = f"{self.kiln}/pipeline/run/check-updates.sh"   # all of it but the signatures: nobody can sign here
        put(path, "".join(line for line in read(path).splitlines(True) if "release.py verify" not in line), 0o755)
        put(f"{self.kiln}/pipeline/run/pc-signed.sh", "#!/bin/sh\ncat $PIPE_IN/relay/signed.jsonl\n", 0o755)
        put(f"{self.kiln}/pipeline/run/pc-scan.sh", '#!/bin/sh\n[ -n "$KILN_SECRET_FILES" ] && [ -n "$KILN_SECRET_SET" ] || exit 1\nIFS=:\nfor f in $KILN_SECRET_FILES; do ! sed "s/^[A-Z_]*=//" "$f" | grep -rqFf - "$PIPE_IN/release" || exit 1; done\n', 0o755)
        put(f"{self.kiln}/pipeline/checks/release.toml", """schema = 1
[target.release-checks]
why = "what a finished folder must pass"
steps = ["check-sums", "check-cli", "check-each"]
[check.check-each]
discover = ["release:runtime/*.zip"]
run = "pipeline/run/check-cli.sh"
env = ["KILN_NEXUS_ENABLED"]
why = "each zip"
[target.release-gate]
why = "the labs"
steps = ["gate-lab"]
[check.gate-ready]
kind = "lab"
run = "pipeline/run/gate-lab.sh"
why = "the machine has the game"
[check.gate-lab]
kind = "lab"
run = "pipeline/run/gate-lab.sh"
src = ["release:runtime/*.zip"]
deps = ["gate-ready"]
why = "a real server"
[target.pc-checks]
why = "what only the machine that signs can look at"
steps = ["check-sums", "pc-signed", "pc-scan"]
[check.pc-signed]
run = "pipeline/run/pc-signed.sh"
src = ["relay:signed.jsonl", "release:**"]
why = "every signed file is one that was signed here"
[check.pc-scan]
run = "pipeline/run/pc-scan.sh"
src = ["release:**"]
env = ["KILN_BUILD_HOME", "KILN_SECRET_FILES", "KILN_SECRET_SET"]
why = "no secret in any file"
""")
        put(f"{self.kiln}/tools/mcp-host/deploy.sh", "#!/bin/sh\n", 0o755)
        put(f"{self.kiln}/pipeline/checks/api.toml", re.search(r"(?s)^schema = 1\n.*?(?=^\[step\.apicompat-tool)", read(f"{KILN}/pipeline/checks/api.toml"), re.M)[0])
        feature = {"title": "A thing", "text": "It works.", "area": "core", "kind": "fix"}
        put(f"{self.kiln}/tools/release/roadmap/roadmap.json", json.dumps({
            "released": [{"version": OLD, "date": "2026-12-01", "title": "Old", "summary": "Old.", "patch": True, "features": [feature]}],
            "upcoming": [{"version": self.v, "status": "next", "title": "New", "summary": "New.", "patch": self.v == V, "features": [feature]}], "later": [], "milestones": []}, indent=2,
            ensure_ascii=False) + "\n")
        for path, line in (("managed/Kiln.Api/Mods.cs", f'    public const string ApiVersion = "{API}";'), ("managed/Kiln.Api/PublicAPI.Shipped.txt", f'const Kiln.Mods.ApiVersion = "{API}" -> string!'),
                           ("managed/Kiln.Sdk/Sdk/Kiln.Version.props", f"<KilnModApiVersion>{API}</KilnModApiVersion>"), ("crates/kiln-manage/src/profile.rs", f'pub const KILN_API: &str = "{API}";')):
            put(f"{self.kiln}/{path}", line + "\n")
        put(f"{self.kiln}/managed/api-history.tsv", "kind\tproject\tentry\trelease\tmod_api\nmanaged\tKiln.Api\tKiln.Mods\t<=0.2.0-dev.26\t<=0.2.1\n")
        self.git("init", "-q", "-b", "main")
        self.git("remote", "add", "origin", "../remote/kiln.git")
        self.commit("what was built")
        self.build = self.git("rev-parse", "HEAD")
        self.git("push", "-q", "origin", "main")
        refs = f"{self.kiln}/agent/skills/kiln-modding/references"
        named = OLD if self.v != self.plain else self.v   # a test build is announced nowhere
        put(f"{refs}/versions.md", f"**Current:** Kiln {named}, mod API {API}, MDK packs {named}.\n\n| Kiln | API |\n|---|---|\n| {named.split('-')[-1]} | {API} |\n")
        put(f"{refs}/setup.md", f'full MDK pack version: `{named}` for this release, the matching SDK (`{API}`)\n<Project Sdk="Kiln.Sdk/{named}">\n')
        put(f"{refs}/api-index/INDEX.md", f"# The API\n- This copy is the release form for mod API {API} (`api_index.py --release-api {API}`).\n- More.\n")
        put(f"{self.kiln}/docs/kiln/release-notes/{self.v}.md", f"# Kiln {self.v}\n\nFewer surprises than before.\n\n- One thing works.\n- Another thing works.\n")
        self.data(**({"sdk_site": True} if self.sdk_site else {}))
        self.commit(f"{self.v}: notes, roadmap, the skill's row")
        self.top = self.git("rev-parse", "HEAD")

    def data(self, hold="", accept="", **more):
        fields, files = {"headline": "Fewer surprises", "unchecked": "a made-up release", **more}, [] if self.v != self.plain else list(KINDS)
        put(f"{self.kiln}/docs/kiln/release-notes/{self.v}.toml", f'schema = 1\nversion = "{self.v}"\napi = "{API}"\nchannels = {json.dumps(list(self.channels))}\n' +
            "".join(f"{k} = {json.dumps(v)}\n" for k, v in fields.items() if v is not None) + f'hold = "{hold}"\n\n[nexus]\nbanner = "{BANNER if files else ""}"\nfiles = {json.dumps(files)}\n'
            f'\n[[sign_off]]\nname = "the labs"\nfile = "hold-check.txt"\nmust_say = ["OK by", "{{commit}}"]\n{accept}')

    def sign(self, build=None):
        """The person's file that this release waits for."""
        put(f"{self.state}/{self.v}/hold-check.txt", f"OK by somebody. Build commit {(build or self.build)[:10]}, labs read.\n")

    def _folders(self):
        d = nexus_tests.NexusTests.release(types.SimpleNamespace(tmp=self.base), self.plain, server=True)
        os.rename(d, self.release)
        if self.v != self.plain:   # a test build: its launchers carry its number, everything else the version's
            shutil.rmtree(f"{self.release}/nexus")
            for p in Path(self.release).glob("*/kiln-launcher_*"):
                p.rename(str(p).replace(f"_{self.plain}_", f"_{self.v}_"))
            put(f"{self.release}/RELEASE-NOTES.md", f"# Kiln {self.v}\n\nA test build.\n")
        put(f"{self.release}/README.txt", f"Kiln {self.v}\nBuilt 2026-12-25 from commit {self.build[:7]} ({self.channels[0]} channel).\n")
        put(f"{self.release}/THIRD-PARTY-NOTICES.txt", "notices\n")
        put(f"{self.release}/sdk/Kiln.Api.{self.plain}.nupkg", nexus_tests.zip_bytes({"Kiln.Api.nuspec": f"<id>Kiln.Api</id><version>{self.plain}</version>".encode()}))
        if self.sdk_site:
            for path in Path(self.release, "sdk").glob("*.nupkg"):
                path.unlink()
            stamp = self.build_id.replace("+", "+date.git.").encode()
            put(f"{self.base}/private-words.txt", "Zorblat\n")
            put(f"{self.release}/runtime/kiln-runtime-{self.plain}.zip", nexus_tests.zip_bytes({"kiln-runtime.json": json.dumps({"version": stamp.decode()}).encode()}))
            for pid, files in {
                "Kiln.Api": {"ref/net10.0/Kiln.Api.dll": b"\x0aKiln.Build" + bytes([len(stamp)]) + stamp},
                "Kiln.Sdk": {"Sdk/Kiln.Version.props": f"<KilnSdkVersion>{self.v}</KilnSdkVersion>".encode()},
                "Kiln.Templates": {".template.config/template.json": json.dumps({"symbols": {"kilnSdkVersion": {"defaultValue": self.v}}}).encode()},
            }.items():
                spec = f"<package><metadata><id>{pid}</id><version>{self.v}</version><authors>test</authors><description>test</description></metadata></package>"
                put(f"{self.release}/sdk/{pid}.{self.v}.nupkg", nexus_tests.zip_bytes({f"{pid}.nuspec": spec.encode(), **files}))
        put(f"{self.release}/runtime/kiln-runtime-{self.plain}.tar.zst", os.urandom(300))   # what the direct launchers download (since 1.0)
        put(f"{self.release}/samples/hello.txt", "hello\n")
        put(f"{self.release}/sdk/kiln-vscode.vsix", os.urandom(200))
        put(f"{self.release}/source/third-party-source.tar.xz", "source\n")
        put(f"{self.release}/sdk/kiln-mcp-data-{self.plain}.zip", nexus_tests.zip_bytes({"a.md": b"a"}))
        def manifest(address, flat, where):
            files = {k: next(Path(self.release).glob(p)) for k, p in (("linux-x86_64", "linux/*.AppImage"), ("windows-x86_64", "windows/*.exe"))}
            return json.dumps({"version": self.build_id, "notes": "Kiln, a small release", "pub_date": "2026-12-25T06:00:00Z", "where": where,
                               **({"kiln": {"beta": self.v.rpartition(".")[2]}} if self.v != self.plain else {}), "platforms": {
                k: {"url": f"{address}/{p.name if flat else p.relative_to(self.release)}", "size": p.stat().st_size, "sha256": hashlib.sha256(p.read_bytes()).hexdigest(),
                    "signature": read(f"{p}.sig")} for k, p in files.items()}}, indent=1)
        put(f"{self.release}/updates/github/latest.json", manifest(f"https://github.com/{GITHUB}/releases/download/v{self.v}", True, "github"))
        for ch in self.channels:
            put(f"{self.release}/updates/frostdev.io/{ch}/latest.json", manifest(f"https://test.example.invalid/downloads/{self.v}", False, ch))
        run("python3", "-I", f"{KILN}/tools/release/lib/release.py", "sums", self.release)
        put(f"{self.base}/relay/signed.jsonl", "{}\n")
        put(f"{self.base}/relay/updater.pub", "a public key\n")
        put(f"{self.base}/secret.key", "a made-up secret\n")
        put(f"{self.base}/symbols/linux/kilnctl.debug", os.urandom(3000))
        put(f"{self.base}/symbols/windows/kiln.pdb", os.urandom(2000))
        os.makedirs(f"{self.base}/image")
        oci_tests.make_oci_layout_tar(Path(f"{self.base}/image/image.tar"), layer_blobs=[os.urandom(500), os.urandom(700)])
        run("bash", "-c", f"sha256sum image.tar >image.tar.sha256; (cd ../release/runtime && sha256sum kilnctl kiln-runtime-{self.plain}.zip) >inputs.sha256; "
            f"(echo {self.plain}; cat inputs.sha256) >image-check.txt", cwd=f"{self.base}/image")

    def _sites(self):
        for name in ("site", "public"):
            d = f"{self.base}/{name}"
            put(f"{d}/src/lib/kilnRoadmap.ts", "// the roadmap page\n")
            put(f"{d}/src/data/kilnRoadmap.json", "{}\n")
            put(f"{d}/content/notes/{OLD}.md", "old notes\n")
            put(f"{d}/{'plans/secret-plan.md' if name == 'site' else 'README.md'}", f"{name}\n")
            run("git", "init", "-q", "-b", "main", d)
            run("git", "-C", d, "remote", "add", "origin", f"../remote/{name}.git")
            run("git", "-C", d, "add", "-A")
            run("git", "-C", d, "commit", "-q", "-m", f"{name}: first")
            run("git", "-C", d, "push", "-q", "origin", "main")
        self.site0 = run("git", "-C", f"{self.base}/site", "rev-parse", "HEAD")
        put(f"{self.base}/live/releases/{self.site0}/.ok")
        os.symlink(f"releases/{self.site0}", f"{self.base}/live/current")

    def _tools(self):
        real = {"@GIT@": shutil.which("git"), "@CURL@": shutil.which("curl"), "@MOMENT@": MOMENT, "@WORLD@": self.base, "@GITHUB@": GITHUB}
        for name, text in (("ssh", SSH), ("git", GIT_), ("curl", CURL), ("gh", GH)):
            for k, v in real.items():
                text = text.replace(k, v)
            put(f"{self.base}/bin/{name}", text, 0o755)
        for name in ("7z", "unsquashfs", "objdump"):  # asked for by the checks that _checkout replaces
            put(f"{self.base}/bin/{name}", "#!/bin/sh\nexit 9\n", 0o755)
        put(f"{self.base}/port", str(self.port))
        if not os.path.exists(f"{self.base}/github/state.json"):
            put(f"{self.base}/github/state.json", '{"next": 1, "releases": [], "tags_made": []}')
            for ch, v in self.out().items():
                path = f"{self.base}/old/{ch}/latest.json"
                put(path, json.dumps(self.old_manifest(v, f"https://github.com/{GITHUB}/releases/download/v{v}/launcher")))
                self.gh("release", "create", *([f"v{v}"] if ch == "stable" else [f"updates-{ch}", "--prerelease"]), "--repo", GITHUB, "--target", self.build, "--title", ch, "--notes", ch, path)
            run("git", "-C", f"{self.base}/remote/kiln.git", "update-ref", f"refs/tags/v{OLD}", self.build)
        os.makedirs(f"{self.base}/home", exist_ok=True)
        self.private()

    def private(self, leave_out=(), **more):
        """Writes the private file. more: {"words__banned": [...]} changes one value."""
        b, live = self.base, f"{self.base}/live"
        values = {
            "state": self.state, "home": f"{b}/home", "author": "Release Bot <release@example.invalid>", "standing_go": "patches",
            "kiln.repo": self.kiln, "kiln.remote": "origin", "kiln.main": "main", "kiln.branch": "release/{version}", "kiln.github": GITHUB,
            "build.start": "exit 1", "build.to": f"{b}/built", "build.runs": [f"{b}/runs-of-the-door"], "build.check": "check-elsewhere $CHECK --for $VERSION", "secrets.files": [f"{b}/secret.key"],
            "host.name": HOST, "host.root": self.web, "host.web": f"http://127.0.0.1:{self.port}", "host.rsync": ["--no-motd"],
            "host.tidy": f"mkdir -p {b}/archive && for d in {OLDER}; do test ! -e {self.web}/downloads/$d || mv {self.web}/downloads/$d {b}/archive/; done",
            "host.tidy_left": f"command ls {self.web}/downloads | grep -x {OLDER} || true",
            "site.repo": f"{b}/site", "site.remote": "origin", "site.main": "main", "site.pages": "https://frostdev.io/kiln", "site.live": f"basename $(readlink {live}/current)",
            "site.staged": f"test -e {live}/releases/$1/.ok", "site.update": ['cp "$NOTES" "content/notes/$VERSION.md"', "mkdir -p content/skill && cp -r \"$KILN\"/agent/skills/. content/skill/"],
            "site.build": "cp -a content src \"$DIST/\"", "site.stage": f"rsync -a -e ssh \"$DIST/\" {HOST}:{live}/releases/$REV/ && ssh {HOST} touch {live}/releases/$REV/.ok",
            "site.activate": f"ssh {HOST} \"ln -sfn releases/$REV {live}/new && mv -T {live}/new {live}/current\"", "site.files": ["^src/data/", "^content/"],
            "site.may_differ": ["^src/data/"], "public.repo": f"{b}/public", "public.remote": "origin", "public.main": "main", "public.files": ["^src/data/", "^content/"],
            "public.unlisted": ["hidden-page-[0-9]+"], "registry.image": "registry.invalid/kiln/server", "registry.url": self._registry.base_url, "registry.env": f"{b}/registry.env",
            "nexus.api": f"http://127.0.0.1:{self.nexus_port}", "nexus.mod": MOD, "nexus.page": "https://mods.example.invalid/1", "nexus.env": f"{b}/nexus.env", "nexus.state": f"{b}/nexus-state.json",
            "mcp.deploy": f"test -f \"$RELEASE\"/README.txt && basename \"$RELEASE\"/sdk/kiln-mcp-data-*.zip .zip | sed s/kiln-mcp-data-// | ssh {HOST} \"cat >{self.web}/mcp/program\"", "mcp.health": f"http://127.0.0.1:{self.port}/health",
            "words.beta_sdk": f"{b}/private-words.txt",
            "symbols.to": f"{b}/kept-symbols", "words.attribution": ["^made-with: "], "words.banned": [r"\bdarn\b"], "words.unpublished": ["Secret Mod"],
            **{k.replace("__", "."): v for k, v in more.items()}}
        tables = {}
        for k, v in values.items():
            if k not in leave_out:
                table, _, name = k.rpartition(".")
                tables.setdefault(table, []).append(f"{name} = {json.dumps(v)}")
        put(f"{self.base}/private.toml", "schema = 1\n" + "\n".join(("" if t == "" else f"\n[{t}]\n") + "\n".join(rows) for t, rows in sorted(tables.items())) + "\n", 0o600)

    # ------------------------------------------------------------ for the tests

    def env(self, **more):
        env = {k: v for k, v in os.environ.items() if not k.startswith(("PIPE_", "GIT_", "KILN_"))}
        return {**env, **GIT, "PATH": f"{self.base}/bin:{env['PATH']}", "KILN_RELEASE_PRIVATE": f"{self.base}/private.toml", "PIPE_STORE": f"{self.base}/store",
                "PIPE_RUNS": f"{self.base}/runs", "PIPE_MACHINE": "box", "PIPE_CLASS": "test", "PIPE_SCOPES": "none",
                "PIPE_RAM_GB": "16", **more}   # not what the machine has free just now: made-up steps use next to nothing

    def git(self, *args):
        return run(shutil.which("git"), "-C", self.kiln, *args)

    def commit(self, message):
        self.git("add", "-A")
        self.git("commit", "-q", "-m", message)

    def gh(self, *args):
        return run(f"{self.base}/bin/gh", *args)

    def pipe(self, *args, **env):
        # Only against a hang. 110 s was too short for a whole made-up "go" on a machine that also built a release (0.2.0-dev.33.42).
        r = subprocess.run([sys.executable, f"{PIPE}/pipe", *args], cwd=self.kiln, env=self.env(**env), text=True, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=400)
        return types.SimpleNamespace(code=r.returncode, out=r.stdout)

    def inputs(self):
        return [x for k in ("release", "image", "symbols", "relay") for x in ("--input", f"{k}={self.base}/{k}")]

    def check_whole(self, want=0, targets=("release-gate", "release-checks")):
        """What a release folder needs before anything else: a green run of all its labs, and one of all of release-checks (want: how that one ends)."""
        for t in targets:
            r = self.pipe("run", t, "--input", f"release={self.release}")
            if r.code != (want if t == targets[-1] else 0):
                raise AssertionError(f"pipe run {t} ended {r.code}, not {want}:\n{r.out}")
        return r

    def prepare(self, want=0, checked=True):
        if checked:
            self.check_whole()
        r = self.pipe("run", f"release:{self.v}", *self.inputs())
        if r.code != want:
            raise AssertionError(f"pipe run release:{self.v} ended {r.code}, not {want}:\n{r.out}\n{self.red_logs()}")
        if want == 0:
            self.receipt = r.out.rsplit("--receipt ", 1)[1].split()[0]
            self.sign()
        return r

    def go(self, *args, want=0, receipt=None):
        r = self.pipe("go", self.v, "--receipt", receipt or self.receipt, *args)
        if want is not None and r.code != want:
            raise AssertionError(f"pipe go ended {r.code}, not {want}:\n{r.out}\n{self.red_logs()}")
        return r

    def red_logs(self):
        """What the red steps of the newest run printed."""
        d = json.loads(self.pipe("status", "--json").out or "{}")
        return "\n".join(f"--- {s['step']}\n{self.pipe('log', s['step']).out[-1500:]}" for s in d.get("steps", []) if s.get("verdict") not in ("PASS", None))

    def status(self):
        return json.loads(self.pipe("status", self.v, "--json").out)

    def releases(self, tag):
        return [r for r in json.loads(read(f"{self.base}/github/state.json"))["releases"] if r["tag_name"] == tag]

    def tag(self, tag):
        r = subprocess.run([shutil.which("git"), "-C", f"{self.base}/remote/kiln.git", "rev-parse", "-q", "--verify", f"refs/tags/{tag}"], capture_output=True, text=True)
        return r.stdout.strip()

    def remote(self, name, ref="main"):
        return run(shutil.which("git"), "-C", f"{self.base}/remote/{name}.git", "rev-parse", ref)

    def manifests(self):
        """{channel: version} as a launcher sees them, web server and GitHub."""
        out = {}
        for ch in self.out():
            out[f"web-{ch}"] = json.loads(read(f"{self.web}/updates/{ch}/latest.json"))["version"]
            r = json.loads(self.gh("api", f"repos/{GITHUB}/releases/latest")) if ch == "stable" else self.releases(f"updates-{ch}")[0]
            out[f"github-{ch}"] = json.loads(read(f"{self.base}/github/assets/{r['id']}/latest.json"))["version"]
        return out

    def image(self, tag):
        found = self.registry.manifests.get(("kiln/server", tag))
        return found and oci_tests._sha256_digest(found[1])

    # ------------------------------------------------------------ copies, for many tries of one step

    IN_MEMORY = ("nexus", "registry")
    PLACES = ("private.toml", "port", "bin/ssh", "bin/git", "bin/gh", "bin/curl")

    def keep(self, folder):
        """Everything as it is now, in a folder outside this world."""
        shutil.rmtree(folder, ignore_errors=True)
        run("cp", "-a", self.base, folder)
        memory = {k: {n: copy.deepcopy(v) for n, v in vars(getattr(self, k)).items() if n != "lock"} for k in self.IN_MEMORY}
        return types.SimpleNamespace(folder=folder, was=self.base, memory=memory, site0=self.site0, build=self.build, top=self.top, receipt=self.receipt, old_image=self.old_image,
                                     v=self.v, channels=self.channels, stable=self.stable, sdk_site=self.sdk_site)

    def take(self, kept):
        """This world becomes a copy of what keep() gave, with its own folder and servers."""
        run("rm", "-rf", self.base)
        run("cp", "-a", kept.folder, self.base)
        for k in self.IN_MEMORY:
            for n, v in kept.memory[k].items():
                setattr(getattr(self, k), n, copy.deepcopy(v))
        self.site0, self.build, self.top, self.receipt, self.old_image = kept.site0, kept.build, kept.top, kept.receipt, kept.old_image
        for p in [*self.PLACES, *(str(x.relative_to(self.base)) for g in ("state/*/*/inputs.json", "state/*/ledger.jsonl") for x in Path(self.base).glob(g))]:
            if os.path.exists(f"{self.base}/{p}"):
                put(f"{self.base}/{p}", read(f"{self.base}/{p}").replace(kept.was, self.base), os.stat(f"{self.base}/{p}").st_mode & 0o777)
        put(f"{self.base}/port", str(self.port))
        self.private()

    # ------------------------------------------------------------ one step without an engine around it

    def graph(self):
        if self._graph is None:
            folders = {k: keys.Folder(k, f"{self.base}/in/{k}") for k in ("release", "image", "symbols", "relay", "receipt")}
            tree = keys.Tree.of(self.kiln, f"{self.base}.tree")
            self._graph = graphs.load(tree, folders)
        return self._graph

    def lay_in(self):
        """in/ as the steps see their folders, once the receipt is there."""
        shutil.rmtree(f"{self.base}/in", ignore_errors=True)
        os.makedirs(f"{self.base}/in")
        for k in ("release", "image", "symbols", "relay"):
            run("cp", "-al", f"{self.base}/{k}", f"{self.base}/in/{k}")
        run("cp", "-a", f"{self.state}/{self.v}/{self.receipt[:12]}/in", f"{self.base}/in/receipt")

    def step(self, step, kill_at=0, kill_after=0.0):
        """Runs a step and its verify as the engine does. kill_at: at that moment; kill_after: after so many seconds.
        Returns (verdict, what it printed, seconds)."""
        self.moments, self.kill_at = [], kill_at
        self.stop, self.dead = threading.Event(), threading.Event()
        work = f"{self.base}/work"
        shutil.rmtree(work, ignore_errors=True)
        os.makedirs(f"{work}/out")
        os.makedirs(f"{self.base}/dep", exist_ok=True)
        view = execute.View(src=self.kiln, dep=f"{self.base}/dep", inputs=f"{self.base}/in")
        env = {"PATH": self.env()["PATH"], "LANG": "C.UTF-8", "TZ": "UTC", "PIPE_STEP": step.name, "PIPE_CORES": "2", "KILN_RELEASE_PRIVATE": f"{self.base}/private.toml"}
        timer = threading.Timer(kill_after, self.stop.set) if kill_after else None
        began = time.monotonic()
        if timer:
            timer.start()
        try:
            for i, argv in enumerate((step.run, step.verify)):
                if not argv:
                    continue
                for d in ("tmp", "home"):
                    shutil.rmtree(f"{work}/{d}", ignore_errors=True)
                    os.makedirs(f"{work}/{d}")
                limits = execute.Limits(cores=2, ram_gb=2, limit_s=60, env=dict(env), log=f"{work}/log.{i}", caches={}, tmp=f"{work}/tmp", home=f"{work}/home",
                                        report=f"{work}/report.json", stop=self.stop, net=False)
                put(f"{work}/log.{i}")
                ended = execute.run_step(types.SimpleNamespace(run=argv, name=step.name, entry=step.entry), view, f"{work}/out", limits)
                if ended.why != "exit" or ended.exit != 0:
                    break
        finally:
            self.dead.set()
            self.kill_at = 0
            if timer:
                timer.cancel()
        wall = time.monotonic() - began
        verdict, message = execute.judge(ended, formats.read_report(f"{work}/report.json") if ended.why == "exit" else {}, limits)
        if verdict == "PASS" and step.out:
            shutil.rmtree(f"{self.base}/dep/{step.name}", ignore_errors=True)
            run("cp", "-a", f"{work}/out", f"{self.base}/dep/{step.name}")
        said = "".join(read(f"{work}/log.{i}") for i in (0, 1) if os.path.exists(f"{work}/log.{i}"))
        return verdict, f"{message}\n{said}", wall

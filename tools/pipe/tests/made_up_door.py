# SPDX-License-Identifier: MIT
"""Shared by the tests of runs on several machines: a bucket (a web server on this machine that only takes signed addresses), a
door that answers the post boxes over `pipe talk`, and machines, each a store, a runs folder and a name of its own."""
import hashlib
import http.server
import json
import os
import shutil
import signal
import subprocess
import sys
import threading
import time
import urllib.parse

from tests.made_up import PIPE, SmallBuild

IMAGE = "sha256:" + "ab" * 32


class Bucket(http.server.ThreadingHTTPServer):
    daemon_threads = True

    def __init__(self):
        self.objects, self.signed, self.asked = {}, {}, []
        super().__init__(("127.0.0.1", 0), Handler)
        threading.Thread(target=self.serve_forever, daemon=True).start()

    def address(self, method, name):
        """An address for one object and one method, as a real signature gives it."""
        token = os.urandom(8).hex()
        self.signed[token] = (method, name)
        return f"http://127.0.0.1:{self.server_address[1]}/{name}?token={token}"


class Handler(http.server.BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, *_):
        pass

    def _allowed(self, method):
        u = urllib.parse.urlsplit(self.path)
        name = u.path[1:]
        self.server.asked.append((method, name))
        if self.server.signed.get(urllib.parse.parse_qs(u.query).get("token", [""])[0]) == (method, name):
            return name
        return self._answer(403)

    def _answer(self, status, data=b""):
        self.send_response(status)
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def do_GET(self):  # noqa: N802
        name = self._allowed("GET")
        if name:
            data = self.server.objects.get(name)
            self._answer(404) if data is None else self._answer(200, data)

    def do_PUT(self):  # noqa: N802
        data = self.rfile.read(int(self.headers["Content-Length"]))
        name = self._allowed("PUT")
        if name:
            self.server.objects[name] = data
            self._answer(200)


def _line(f):
    try:
        return f.readline()
    except ValueError:   # closed by cut()
        return b""


class Door:
    """What the real door does, without machines of its own: the test connects the post boxes."""

    def __init__(self, case, bucket, env):
        self.case, self.bucket, self.env = case, bucket, env
        self.talks, self.journal, self.results, self.plan = {}, {}, {}, None
        self.damaged, self.refused, self.engine, self.mx = [], [], None, threading.RLock()
        self.before = {}     # what the release used, for --cold
        self.known = {}      # times
        self.packs, self.accepted, self.red, self.events = [], [], [], []
        self.lose = 0        # so many steps for helpers get lost on the way
        self.lie = None      # answers in the place of a helper called "liar"

    def connect(self, name, folder):
        """name "" is the run's engine, anything else a helper."""
        p = subprocess.Popen([sys.executable, f"{PIPE}/pipe", "talk", folder, "--begin", str(self.journal.get(name, (0, ""))[0])],
                             env={**self.env, "PIPE_STORE": f"{os.path.dirname(folder)}/store"},   # that machine's: the logs are there
                             stdin=subprocess.PIPE, stdout=subprocess.PIPE)
        self.talks[name] = p
        threading.Thread(target=self._read, args=(name, p), daemon=True).start()
        threading.Thread(target=self._beat, args=(p,), daemon=True).start()
        self.case.addCleanup(self.cut, name)

    def cut(self, name):
        p = self.talks.pop(name, None)
        if p:
            p.kill()
            p.wait()
            for f in (p.stdin, p.stdout):
                try:
                    f.close()
                except OSError:
                    pass

    def _say(self, p, **line):
        try:
            with self.mx:
                p.stdin.write(json.dumps(line).encode() + b"\n")
                p.stdin.flush()
        except (OSError, ValueError):
            pass

    def _beat(self, p):
        while p.poll() is None:
            self._say(p, beat=1)
            time.sleep(0.5)

    def _read(self, name, p):
        for raw in iter(lambda: _line(p.stdout), b""):
            m = json.loads(raw)
            if "mail" in m:
                self._mail(name, p, m["message"])
                self._say(p, ack=m["mail"])
            elif "journal" in m:
                with self.mx:
                    self.journal[name] = (m["journal"], self.journal.get(name, (0, ""))[1] + m["text"])
            elif "result" in m:
                self.results[m["result"]["step"]] = (m["result"], m["log"])
            elif "plan" in m:
                self.plan = m["plan"]
            elif "engine" in m and name == "":
                self.engine = (m["engine"], m["end"])

    def _mail(self, name, p, m):
        if "ask" in m:
            try:
                answer = getattr(self, f"ask_{m['ask']}")(name, m)
            except Exception as e:  # noqa: BLE001
                answer = {"no": repr(e)}
            self._say(p, message={"schema": 1, "re": m["id"], **answer})
        elif "damaged" in m:
            self.damaged.append(m["damaged"])
            self.bucket.objects.pop(f"blob/{m['damaged']}", None)
        elif "to" in m:
            if self.lose and "do" in m:
                self.lose -= 1
            elif m["to"] == "liar":
                self.lie(m)
            elif m["to"] in self.talks:
                self._say(self.talks[m["to"]], message={k: v for k, v in m.items() if k != "to"})
        elif name and "" in self.talks:
            self._say(self.talks[""], message={**m, "from": name})

    def ask_find(self, _, m):
        data = self.bucket.objects.get(f"rec/{m['step']}/{m['key']}.json")
        return {"record": json.loads(data) if data else None}

    def ask_get(self, _, m):
        return {"get": {s: self.bucket.address("GET", f"blob/{s}") if f"blob/{s}" in self.bucket.objects else None for s in m["blobs"]}}

    def ask_put(self, name, m):
        return {"put": {s: None if f"blob/{s}" in self.bucket.objects else {"url": self.bucket.address("PUT", f"incoming/{name or 'home'}/{s}"), "headers": {}}
                        for s, _ in m["blobs"]}}

    def ask_keep(self, name, m):
        kept, refused = [], {}
        for sha, size in m["blobs"]:
            data = self.bucket.objects.pop(f"incoming/{name or 'home'}/{sha}", None)
            if data is not None and hashlib.sha256(data).hexdigest() == sha and len(data) == size:
                self.bucket.objects[f"blob/{sha}"] = data
            if f"blob/{sha}" in self.bucket.objects:
                kept.append(sha)
            else:
                refused[sha] = "not what its name says"
        r = m["record"]
        if r and not refused:
            self.bucket.objects[f"rec/{r['step']}/{r['key']}.json"] = json.dumps(r).encode()
        if m.get("pack") and not refused:
            self.packs.append(m["pack"])
        return {"kept": kept, "refused": refused}

    def ask_packs(self, _, m):
        return {"packs": [p for p in self.packs if (p["name"], p["image"]) == (m["name"], m["image"])]}

    def ask_times(self, _, m):
        return {"times": {s: self.known[s] for s in m["steps"] if s in self.known}}

    def ask_accepts(self, *_):
        return {"accepts": self.accepted}

    def ask_before(self, *_):
        return {"results": [r for r, _ in self.results.values()], "events": self.events, "red": self.red}

    def another_run(self):
        """What comes next is no run that goes on: its door has a new folder, and nothing of this one's answers."""
        self.cut("")
        self.results, self.events = {}, []

    def machine_is_gone(self):
        """The run's machine does not come back: the next engine is told what is known of it."""
        self.cut("")
        self.events += [json.loads(x) for x in self.journal.pop("", (0, ""))[1].splitlines()]

    def ask_made(self, _, m):
        return {"made": {s: self.before[s] for s in m["steps"] if s in self.before}}


class SeveralMachines(SmallBuild):
    """The made-up build, with the engine itself in the repository. sealed: its steps count as run in the build image, so that
    what one machine builds may be taken on another."""
    sealed = True

    def setUp(self):
        super().setUp()
        shutil.copytree(PIPE, f"{self.repo}/tools/pipe", ignore=shutil.ignore_patterns("__pycache__", "tests"))
        for base, _, files in os.walk(f"{self.repo}/tools/pipe"):   # inside a step the original is read only
            for path in (base, *(f"{base}/{f}" for f in files)):
                os.chmod(path, os.stat(path).st_mode | 0o200)
        if self.sealed:
            with open(f"{self.repo}/tools/pipe/keys.py", "a", encoding="utf-8") as f:
                f.write(f"\n\ndef image_of(step, machine):\n    return {IMAGE!r}\n")
        self.commit("the engine")
        self.bucket = Bucket()
        self.addCleanup(self.bucket.server_close)
        self.addCleanup(self.bucket.shutdown)
        self.door = Door(self, self.bucket, self.env())
        self.started = []

    def place(self, name, **more):
        """The environment of a machine."""
        return self.env(PIPE_STORE=f"{self.home}/{name}/store", PIPE_RUNS=f"{self.home}/{name}/runs", PIPE_MACHINE=name, PIPE_DOOR_SILENT_S="3",
                        PIPE_HELPER_SILENT_S="4", **{"PIPE_SCOPES": "none", **more})

    def box(self, name):
        return f"{self.home}/{name}/box"

    def start(self, machine, *words, cwd=None, **more):
        """Starts pipe on a machine, in a process group of its own, output in <machine>/out.txt."""
        os.makedirs(self.box(machine), exist_ok=True)
        with open(f"{self.home}/{machine}/out.txt", "ab") as out:
            p = subprocess.Popen([sys.executable, f"{self.repo}/tools/pipe/pipe", *words], cwd=cwd or self.repo, env=self.place(machine, **more),
                                 stdin=subprocess.DEVNULL, stdout=out, stderr=out, start_new_session=True)
        self.started.append(p)
        self.addCleanup(self.kill, p)
        return p

    @staticmethod
    def kill(p):
        """The machine is switched off: nothing is said, nothing tidied."""
        if p.poll() is None:
            os.killpg(p.pid, signal.SIGKILL)
        p.wait()

    def said(self, machine):
        with open(f"{self.home}/{machine}/out.txt", encoding="utf-8") as f:
            return f.read()

    def home_run(self, target="all", *words, machine="one", want=0, connect=True, wait=True, command="run", **more):
        """A run with the door on `machine`."""
        if connect:
            self.door.connect("", self.box(machine))
            self.until(lambda: os.path.exists(f"{self.box(machine)}/door"), "the door's first word")
        p = self.start(machine, command, target, "--post", self.box(machine), "--cores", "2", "--ram-gb", "2", *words, **more)
        return self.ended(p, machine, want) if wait else p

    def ended(self, p, machine, want=0, timeout=60):
        code = p.wait(timeout)
        if want is not None and code != want:
            self.fail(f"pipe on {machine} ended {code}, not {want}:\n{self.said(machine)}")
        return code

    def helper(self, name, target="all", *words, connect=True, **more):
        if connect:
            self.door.connect(name, self.box(name))
        return self.start(name, "work", target, "--post", self.box(name), "--cores", "2", "--ram-gb", "2", *words, **more)

    def until(self, what, text, seconds=30):
        end = time.monotonic() + seconds
        while not what():
            if time.monotonic() > end:
                every = "\n".join(f"--- {m}\n{self.said(m)}" for m in os.listdir(self.home) if os.path.exists(f"{self.home}/{m}/out.txt"))
                self.fail(f"waited {seconds} s for: {text}\n{every}")
            time.sleep(0.05)

    def lines(self, machine="one"):
        """The journal of the newest run on a machine."""
        import formats
        runs = f"{self.home}/{machine}/runs"
        return formats.Journal.read(f"{runs}/{self.newest_run(runs)}/journal.jsonl") if os.path.isdir(runs) and any(
            os.path.exists(f"{runs}/{n}/plan.json") for n in os.listdir(runs)) else []

    def where(self, machine="one"):
        """{step: the machine its last try ran on}"""
        out = {}
        for e in self.lines(machine):
            if e["ev"] == "start":
                out[e["step"]] = machine
            elif e["ev"] == "send":
                out[e["step"]] = e["to"]
        return out

    def made(self, machine="one"):
        """{step: result} of the newest run on a machine, as the door keeps it of a release."""
        runs = f"{self.home}/{machine}/runs"
        folder = f"{runs}/{self.newest_run(runs)}/steps"
        out = {}
        for n in os.listdir(folder):
            with open(f"{folder}/{n}/result.json", encoding="utf-8") as f:
                r = json.load(f)
            out[r["step"]] = r
        return out


SLOW = '''
[step.slow1]
run = "run/slow.sh 1"
why = "slow 1"
kind = "check"
deps = ["prog"]
cores = 2

[step.slow2]
run = "run/slow.sh 2"
why = "slow 2"
kind = "check"
deps = ["prog"]
cores = 2
'''

EFFECT = '''
[step.sign]
run = "run/sign.sh"
verify = "run/sign.sh verify"
why = "signed"
kind = "effect"
needs = ["pc"]
deps = ["prog"]
out = ["signed"]

[step.after]
run = "run/after.sh"
why = "what comes after it"
kind = "check"
deps = ["sign"]
'''


class Several(SeveralMachines):
    def slow(self, seconds, more=SLOW, target='"slow1", "slow2"', settings=None):
        """Two checks that each want the whole machine."""
        self.write("run/slow.sh", f'#!/bin/sh -e\necho "$$" >>"{self.home}/ran-$1"\nsleep {seconds}\n"$PIPE_DEP/prog/bin/prog"\n')
        with open(f"{self.repo}/pipeline/steps.toml", encoding="utf-8") as f:
            text = f.read()
        self.write("pipeline/steps.toml", text.replace('steps = ["unit", "says"]', f"steps = [{target}]") + more)
        self.commit("slow")

    def ran(self, what):
        try:
            with open(f"{self.home}/ran-{what}", encoding="utf-8") as f:
                return len(f.read().split())
        except FileNotFoundError:
            return 0

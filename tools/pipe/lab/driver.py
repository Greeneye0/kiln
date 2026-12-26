# SPDX-License-Identifier: MIT
"""An old lab driver, unchanged, as a step: a program that starts and stops the lab's server itself, talks to it, and prints what it checked.

    [[step]]                                                  [[fact]]
    do = "old_driver"                                         id = "what the driver checks"
    run = ["python3", "{here}/old_driver.py", "--fast"]       expect = "driver()"
    within_s = 900

{here} is the scenario's folder. The program runs at the root of the repository and finds the server through the variables of the old labs:

    KILN_LAB_DIR  the server's folder    KILN_LAB_PORT, KILN_LAB_QUERY_PORT, KILN_LAB_NAME    KILN_LAB_OUT  a folder whose files are kept with the evidence
    KILN_LAB_CTL  a command, also `labctl` on the PATH: start, stop, restart, status, pid. It asks this runner, which holds the server.
    beside KILN_LAB_DIR, by KILN_LAB_NAME, NAME.pfx (the server's WINEPREFIX) and NAME.wine.log; in it, once the server has ended, kiln/state/exit-code.txt

Every line "PASS what" or "FAIL what" that it prints is a fact, whatever stands before it as a time and a name ("12:00:01 PASS …", "  props: FAIL …").
`driver()` holds when there was one, none was a FAIL, and the program ended with 0. A driver that names no facts proves nothing: UNSURE, whatever it ended with.

Its server's folder is its own: files are copies, since a driver writes where it likes, and mods that it brings are not strange. A driver may end the
server itself, also with a signal. One that crashed is another thing: the driver may step over it with the next `stop` or `start`, but the run is not
green any more (UNSURE, with the exit code).
"""
import json
import os
from pathlib import Path
import re
import secrets
import select
import shutil
import socket
import struct
import subprocess
import sys
import time

from . import seen
from .play import Broken, Machine, NotDone, ServerGone, Tail

CTL = """#!{python} -I
import socket, sys
s = socket.socket(socket.AF_UNIX)
try:
    s.connect("\\0{door}")
    s.sendall((sys.argv[1] if len(sys.argv) > 1 else "").encode() + b"\\n")
    text, _, code = b"".join(iter(lambda: s.recv(65536), b"")).decode().rpartition("\\0")
except OSError:
    text, code = "", ""
if not code:
    sys.exit("labctl: the lab is over, nobody holds its server any more")
print(text, end="", flush=True)
sys.exit(int(code))
"""
OPS = ("start", "stop", "restart", "status", "pid")
SAYS = re.compile(r"\s*(?:\d\d:\d\d:\d\d(?:\.\d+)? +|\d+(?:\.\d+)?s? +)?(?:\[(?!PASS|FAIL)[\w:.-]+\] )?(?:[\w.-]+: )?\[?(PASS|FAIL)(?:ED)?\b\]?[: ]+(\S.*)")
ENDS = re.compile(r"\bRESULT:? \d+ passed, (\d+) failed\b(.*)|\bdone:? pass=\d+ fail=(\d+)\b")
WORDS = 200  # of a line, as the name of a fact
TAIL = 25    # lines of each log, when a server did not come up
CLEARED_S = 45.0  # the longest that a keeper takes to clear away what a server left (keeper.py: wineserver, what does not go by itself, what is stuck)
ENDED = (0, *(c for s in (2, 9, 15) for c in (-s, 128 + s)))  # exit codes of a server that ended, or that somebody ended: Ctrl-C, kill -9, kill


# ---- what it said ---------------------------------------------------------------------------------------------------------------

def checks(text):
    """[(what, whether it held)] of what a driver printed."""
    return [(m[2][:WORDS], m[1] == "PASS") for line in text.splitlines() if (m := SAYS.match(line))]


def facts(record):
    """What the drivers of a run saw, as seen.Facts."""
    out, ended = seen.Facts(), [e for e in record.events if e["event"] == "driver.ended"]
    if not ended:
        out.fact("no driver came to its end", None)
    if ended and not record.start:
        out.fact("no server ever ran", None)
    for e in ended:
        try:
            text = (record.folder / e["file"]).read_text(encoding="utf-8", errors="replace")
        except OSError:
            out.fact(f"{e['file']} is not there", None)
            continue
        got = checks(text)
        for what, held in got:
            out.fact(what, held)
        if not got:
            out.fact(f"the driver ended with {e['code']} and names no facts: it prints no line that begins with PASS or FAIL", None)
        bad, said = sum(not held for _, held in got), [m for line in text.splitlines() if (m := ENDS.search(line))]
        if not bad and any(int(m[1] or m[3] or 0) for m in said):
            out.fact(f"at its end the driver says that something failed: {said[-1][0].strip()[:WORDS]}", False)
        elif said and (cut := re.search(r"stopped (?:early|in)\b.*", said[-1][2] or "")):
            out.fact(f"the driver {cut[0][:WORDS]}", None)
        if e["code"] and got and not bad:
            out.fact(f"the driver ended with {e['code']} and does not say what failed", None)
    return out


# ---- while it runs --------------------------------------------------------------------------------------------------------------

class Ask:
    """What `pipe lab drive` was asked for besides the driver itself. name: what the driver and its lines call the lab. deploy: the command that lays
    Kiln out in the server's folder, {lab}, instead of a runtime part. out: a folder that gets the logs and the driver's files, as the old labs laid them.
    link: a path that leads to the server's folder while it is there, and with .pfx and .wine.log behind it to its Wine prefix and output: where scripts look for a lab by its name."""

    def __init__(self, name, deploy=(), save=None, out=None, wait_log="", fail_log="", wait_s=180.0, cwd=None, link=None):
        self.name, self.deploy, self.save, self.out, self.cwd, self.link = name, list(deploy), save, out and Path(out), cwd, link
        self.wait_log, self.fail_log, self.wait_s = wait_log, fail_log, wait_s

    def links(self, bench):
        return [(Path(f"{self.link}{end}"), to) for end, to in (("", bench.folder), (".pfx", bench.prefix), (".wine.log", bench.evidence / "server-output.txt"))] if self.link else []

    def show(self, bench):
        for path, to in self.links(bench):
            if path.is_symlink():  # of a lab whose runner was killed
                path.unlink()
            path.parent.mkdir(parents=True, exist_ok=True)
            path.symlink_to(to)

    def hide(self, bench):
        for path, to in self.links(bench):
            if path.is_symlink() and os.readlink(path) == str(to):
                path.unlink()

    def collect(self, bench):
        """Before the server's folder goes."""
        self.out.mkdir(parents=True, exist_ok=True)
        for rel in ("kiln/logs", "kiln/state"):
            if (bench.folder / rel).is_dir():
                shutil.copytree(bench.folder / rel, self.out / rel, dirs_exist_ok=True)
        for path, rel in ((bench.folder / "logs/enshrouded_server.log", "logs/enshrouded_server.log"), (bench.evidence / "server-output.txt", "wine.log")):
            if path.is_file():
                (self.out / rel).parent.mkdir(exist_ok=True)
                shutil.copy2(path, self.out / rel)
        if (bench.evidence / "driver").is_dir():
            shutil.copytree(bench.evidence / "driver", self.out, dirs_exist_ok=True)


def theirs():
    """The environment for a program that knows nothing of this runner and the engine around it."""
    return {k: v for k, v in os.environ.items() if k != "DISPLAY" and (k == "PIPE_MARK" or not k.startswith("PIPE_"))}


def pid_of(bench):
    """The game's own process, or None. Wine starts it, and it has its name only after a moment."""
    if not bench.keeper or bench.keeper.ended():
        return None
    from . import keeper  # Linux has what it imports, and old drivers run only there
    return min((p for p, name in keeper.below(bench.keeper.p.pid).items() if name == keeper.SERVER), default=bench.keeper.pid)


class Driver:
    """A driver's run. Its words about the server come through a socket without a file, whose name nobody can guess, from processes of this user only."""

    def __init__(self, lab):
        self.lab, self.bench, self.ask = lab, lab.bench, lab.bench.ask
        n = 1 + sum(e["event"] == "driver.ended" for e in lab.record.events)
        self.file, self.own = f"driver-{n}.txt", lab.record.folder / "driver"
        self.own.mkdir(exist_ok=True)
        self.name = self.ask.name if self.ask else lab.scenario.id
        self.machine = f"{at} lab: " if (at := os.environ.get("KILN_LAB_MACHINE")) else "lab: "
        self.tail, self.waiting, self.fault, self.unclean = Tail(lab.record.folder / self.file), [], None, ""

    def run(self, command, within_s, start):
        """Runs it to its end, with start on a server that runs. Raises NotDone when it takes too long, and what the machine did wrong meanwhile."""
        if start and not pid_of(self.bench):
            self.begin()
        if self.ask and self.ask.wait_log and self.wait_log():
            return self.ended(1, ran=False)
        if not command:
            return self.ended(0, ran=False, more="" if self.ask and self.ask.wait_log else f"PASS {self.name} came up\n")
        lab, end = self.lab, time.monotonic() + within_s
        with socket.socket(socket.AF_UNIX) as self.door:
            door = f"kiln-lab-{secrets.token_hex(16)}"
            self.door.bind("\0" + door)
            self.door.listen(16)
            ctl = self.bench.folder.parent / "bin/labctl"
            ctl.parent.mkdir(exist_ok=True)
            ctl.write_text(CTL.format(python=sys.executable, door=door), encoding="utf-8")
            ctl.chmod(0o755)
            words = [w.replace("{here}", str(lab.scenario.folder)) for w in command]
            its = self.bench.hold(words, self.ask and self.ask.cwd or lab.repo, self.env(ctl), lab.record.folder / self.file, grace_s=5.0)
            if its.pid is None:
                raise Broken(f"the driver could not be started: {its.end.get('why')}")
            lab.aside = self.look
            try:
                while (over := its.ended()) is None:
                    self.look(0.05)
                    while self.waiting:
                        self.answer(*self.waiting.pop(0))
                    lab.read()
                    lab.heed()
                    if time.monotonic() > end:
                        raise NotDone(f"the driver did not end within {within_s:g} s")
            finally:
                lab.aside = None
                its.tell("kill")
                for c, _ in self.waiting:
                    c.close()
                self.look()
        if over["how"] == "lost":
            raise Machine(over["why"])
        return self.ended(over["ended"])

    def ended(self, code, more="", ran=True):
        if more:
            with open(self.tail.path, "a", encoding="utf-8") as f:
                f.write(more)
        self.bench.unclean = self.bench.unclean or self.unclean
        self.lab.event("driver.ended", code=code, file=self.file, ran=ran, fault=str(self.fault) if self.fault else None)
        if self.fault:  # what it could not know: then its facts are not about Kiln
            raise self.fault
        return dict(code=code)

    def env(self, ctl):
        b, (query, port) = self.bench, self.bench.ports
        out = {**theirs(), **b.wine_env()}
        return {**out, "PATH": f"{ctl.parent}:{b.parted.wine.files / 'bin'}:{out.get('PATH', os.defpath)}", "KILN_LAB_DIR": str(b.folder), "KILN_LAB_NAME": self.name,
                "KILN_LAB_PORT": str(port), "KILN_LAB_QUERY_PORT": str(query), "KILN_LAB_OUT": str(self.own), "KILN_LAB_CTL": str(ctl)}

    def look(self, seconds=0.0):
        """Passes on what the driver printed, and takes what it asks about the server. What can be told at once is, also while a server starts."""
        if self.door.fileno() >= 0 and select.select([self.door], [], [], seconds)[0]:
            c, _ = self.door.accept()
            c.settimeout(5)
            uid = struct.unpack("3i", c.getsockopt(socket.SOL_SOCKET, socket.SO_PEERCRED, 12))[1]
            word = b""
            try:
                while uid == os.getuid() and not word.endswith(b"\n") and (got := c.recv(100)):
                    word += got
            except OSError:
                pass
            op = word.decode(errors="replace").strip()
            if uid != os.getuid():
                c.close()
            elif op in ("pid", "status"):
                self.answer(c, op)
            else:
                self.waiting.append((c, op))
        for line in self.tail.new():
            self.bench.out_line(line)

    def answer(self, c, op):
        text, code = getattr(self, op)() if op in OPS else ("", 2)
        with c:
            try:
                c.sendall(f"{text}{'' if not text or text.endswith(chr(10)) else chr(10)}\0{code}".encode())
            except OSError:  # it did not wait for the answer
                pass

    # ---- what a driver may ask, in the words of the old labs ----
    def died(self):
        """The server's exit code is in its file, for whoever waits for it, before the last of the server is cleared away and its keeper says that it ended."""
        return bool(self.bench.keeper) and (self.bench.folder / "kiln/state/exit-code.txt").is_file()

    def ended_by_itself(self):
        """Whether the server ended before it was asked to. When it died just now, this waits until nothing of it is left: else a start would find it running."""
        b, end = self.bench, time.monotonic() + CLEARED_S
        while b.keeper and not b.keeper.ended() and self.died() and time.monotonic() < end:
            self.lab.heed()
            time.sleep(0.02)
        return bool(b.keeper and b.keeper.ended())

    def pid(self):
        return (str(p) if not self.died() and (p := pid_of(self.bench)) else ""), 0

    def status(self):
        return f"lab {self.name}: " + (f"running pid {p}" if (p := self.pid()[0]) else "stopped"), 0

    def begin(self):
        """A start. What is said about it is printed when the runner itself wanted it."""
        b, lab, began = self.bench, self.lab, time.monotonic()
        if b.keeper:
            self.over()
        try:
            b.start(lab)
        except ServerGone:
            b.out_line(self.machine + self.did_not_start(began))
            raise
        b.out_line(self.machine + self.up())

    def start(self):
        b, lab, began = self.bench, self.lab, time.monotonic()
        if self.ended_by_itself():
            self.over()
        if b.keeper:
            return f"{self.machine}{self.name} runs already (pid {pid_of(b)})", 0
        try:
            b.start(lab)
        except ServerGone:
            return self.machine + self.did_not_start(began), 1
        except (Machine, Broken, NotDone) as exc:
            self.fault = self.fault or exc
            b.stop(lab, "kill")
            return f"{self.machine}{self.name} did not start: {exc}", 3 if isinstance(exc, Machine) else 1
        return self.machine + self.up(), 0

    def over(self):
        """Clears away a server that ended before it was asked to. A crash is noted: the driver may not even have seen it."""
        b = self.bench
        end = b.keeper.ended()
        if end["how"] == "lost":
            self.fault = self.fault or Machine(end["why"])
        elif end["ended"] not in ENDED:
            self.unclean = self.unclean or f"the server ended by itself with code {end['ended']} while the driver ran, so it crashed"
        b.stop(self.lab, "kill")

    def up(self):
        return f"{self.name} UP after {self.lab.record.health['starts'][-1]['up_s']:.1f}s (pid {pid_of(self.bench)})"

    def did_not_start(self, began):
        """Says how, with the end of the logs, and clears away what is left."""
        b = self.bench
        said = f"{self.name} exited during boot after {time.monotonic() - began:.1f}s" if b.keeper and b.keeper.ended() else \
            f"{self.name} timed out waiting for LoadEcsScene to Run after {b.room.start_s:.0f}s"
        for name, path in (("proxy.log", b.folder / "kiln/logs/proxy.log"), ("kiln.log tail", b.folder / "kiln/logs/kiln.log"), ("wine.log tail", b.evidence / "server-output.txt")):
            if path.is_file():
                said += "\n" + "\n".join([f"--- {name} ---", *path.read_text(encoding="utf-8", errors="replace").splitlines()[-TAIL:]])
        b.stop(self.lab, "kill")
        return said

    def stop(self):
        b, said = self.bench, ""
        if self.ended_by_itself():
            self.over()
        elif b.keeper:
            try:
                b.stop(self.lab, "stop")
            except ServerGone:  # just now, by itself: it is over either way
                pass
            except Machine as exc:
                self.fault, said = self.fault or exc, self.machine + str(exc)
            if b.unclean:
                self.unclean, said = self.unclean or b.unclean, said or self.machine + b.unclean
        return said, 0

    def restart(self):
        said, _ = self.stop()
        text, code = self.start()
        return "\n".join(x for x in (said, text) if x), code

    # ---- without a driver: a line of the log, as `--wait-log` and `--fail-log` ask ----
    def wait_log(self):
        """1 when the log says what it must not, or does not say in time what it must."""
        ask, lab, end = self.ask, self.lab, time.monotonic() + self.ask.wait_s
        want, bad = (re.compile(x) if x else None for x in (ask.wait_log, ask.fail_log))
        while True:
            gone = not self.bench.keeper or self.bench.keeper.ended()
            lab.read()
            text = lab.tails["kiln"].text if lab.tails else ""
            if bad and bad.search(text):
                return self.waited(f"matched --fail-log /{ask.fail_log}/", f"FAIL kiln.log does not say /{ask.fail_log}/", 1)
            if want.search(text):
                return self.waited(f"matched --wait-log /{ask.wait_log}/" + (" (after server exit)" if gone else ""), f"PASS kiln.log says /{ask.wait_log}/", 0)
            if gone or time.monotonic() > end:
                return self.waited("server exited before --wait-log matched" if gone else f"timeout ({ask.wait_s:g}s) waiting for --wait-log /{ask.wait_log}/",
                                   f"FAIL kiln.log says /{ask.wait_log}/", 1)
            lab.heed()
            time.sleep(0.1)

    def waited(self, words, fact, code):
        self.bench.out_line(self.machine + words)
        with open(self.tail.path, "a", encoding="utf-8") as f:
            f.write(fact + "\n")
        return code


def run(lab, command, within_s, start=True):
    return Driver(lab).run(command, within_s, start)


def told(result):
    """What came of `pipe lab drive`, for a program: the verdict, how often the server came up, and of the driver its own exit code (None: it did not get to
    its end; without a driver, or when the log said no before it: 0 or 1, and ran is false), what it checked, and what the machine did wrong meanwhile."""
    home, starts = Path(result["evidence"]), result["health"].get("starts", [])
    ended = [e for e in json.loads((home / "record.json").read_text(encoding="utf-8"))["events"] if e["event"] == "driver.ended"]
    files = sorted(home.glob("driver-*.txt"))
    return dict(verdict=result["verdict"], message=result["message"], exit=result["exit"], evidence=str(home), tried=len(starts), up=sum("up_s" in x for x in starts),
                driver=ended[-1]["code"] if ended else None, ran=bool(ended and ended[-1]["ran"]), fault=ended[-1]["fault"] if ended else None,
                facts=[dict(what=w, ok=ok) for f in files for w, ok in checks(f.read_text(encoding="utf-8", errors="replace"))])


# ---- `pipe lab drive`: the same, for a caller that has a lab of the old kind ---------------------------------------------------------------

def scenario_text(name, command, start, limit_s):
    """A scenario with this one step, and its id."""
    id = re.sub(r"[^a-z0-9.-]+", "-", name.lower()).strip("-.") or "driver"
    q = json.dumps
    return id, f'''schema  = 1
id      = {q(id)}
about   = "An old driver"
level   = "server"
touches = []
limit_s = {limit_s:g}
[server]
new  = true
mods = []
[[step]]
do = "old_driver"
run = {q(command)}
within_s = {limit_s:g}
start = {q(start)}
[[fact]]
id = "what the driver checks"
expect = "driver()"
'''


def deploy(bench, say, heed):
    """Runs the command that lays Kiln out in the server's folder."""
    ask = bench.ask
    words = [w.replace("{lab}", str(bench.folder)) for w in ask.deploy]
    file = bench.evidence / "deploy.txt"
    with open(file, "wb") as out:
        p = subprocess.Popen(words, cwd=ask.cwd, stdin=subprocess.DEVNULL, stdout=out, stderr=out, start_new_session=True,
                             env={**theirs(), "KILN_LAB_DIR": str(bench.folder)})  # by that variable it is found and ended, should this runner be killed
        try:
            while p.poll() is None:
                heed()
                time.sleep(0.05)
        finally:
            if p.poll() is None:
                os.killpg(p.pid, 9)
                p.wait()
    for line in file.read_text(encoding="utf-8", errors="replace").splitlines():
        say(line)
    if p.returncode:
        raise Broken(f"{Path(words[0]).name} failed (rc={p.returncode})")

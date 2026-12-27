# SPDX-License-Identifier: MIT
"""This machine, and the folder of one run: which run a command goes on with, its journal, its results, who accepted what."""
import fcntl
import getpass
import hashlib
import json
import os
import re
import shlex
import shutil
import socket
import subprocess
import time

import formats
import slices
from formats import PLAN_SCHEMA, PipeError, canonical, write_atomic
from store import free_bytes, least_free

GB = 1 << 30
KEEP_RUNS, KEEP_DAYS = 20, 14
WORK = ("work", "src", "views", "whole", "in", "made", "cache")   # what a run needs only while an engine is at work in it
RESERVED = ("pc", "game-server", "windows", "mac")   # never guessed from a program on PATH


class Machine:
    """What pipe may use here. On a machine that others use too that is the share of the job it was started in: PIPE_CORES and PIPE_RAM_GB (a
    pipe that is itself a step), else CMAKE_BUILD_PARALLEL_LEVEL and the limits of the control group."""

    def __init__(self, cores=None, ram_gb=None, has=()):
        env = os.environ
        self.name = env.get("PIPE_MACHINE") or socket.gethostname()
        have = len(os.sched_getaffinity(0))
        share = [int(env[k]) for k in ("PIPE_CORES", "CMAKE_BUILD_PARALLEL_LEVEL") if re.fullmatch("[1-9][0-9]*", env.get(k, ""))][:1]
        self.cores = cores or max(1, min(have, _group_cores(), *share))
        self.ram_gb = ram_gb or float(env.get("PIPE_RAM_GB") or max(1, int(self.free_gb() * 0.9)))
        if slices.inside():   # what was promised to this run may be more than all jobs of this machine get together
            self.ram_gb = min(self.ram_gb, round(_group_most() / GB - 0.005, 2))
        self.cls = env.get("PIPE_CLASS") or f"{have}c{round(self._mem('MemTotal') / GB)}g"
        self.has = set(has)
        self._offers = {}

    @staticmethod
    def _mem(field):
        with open("/proc/meminfo", encoding="ascii") as f:
            for line in f:
                if line.startswith(field + ":"):
                    return int(line.split()[1]) * 1024
        return 0

    def free_gb(self):
        return self.memory()[0]

    def memory(self):
        """(available GB, under pressure). Inspect every finite cgroup limit. Without one use the host's available fraction."""
        available = self._mem("MemAvailable")
        free, pressed = _group_memory()
        if free == float("inf"):
            pressed = available * 10 < self._mem("MemTotal")
        return min(available, free) / GB, pressed

    def offers(self, tag):
        if tag not in self._offers:
            self._offers[tag] = tag in self.has or (tag not in RESERVED and shutil.which(tag) is not None)
        return self._offers[tag]


def _groups():
    """The folders of the control groups this process is in, innermost first (in a container the outermost is its root)."""
    try:
        with open("/proc/self/cgroup", encoding="utf-8") as f:
            path = next((line[3:].strip() for line in f if line.startswith("0::")), "")
    except OSError:
        return []
    out = []
    while path.strip("/"):
        out.append(f"/sys/fs/cgroup{path}")
        path = path.rpartition("/")[0]
    return [*out, "/sys/fs/cgroup"]


def _group_text(folder, name):
    try:
        with open(f"{folder}/{name}", encoding="ascii") as f:
            return f.read()
    except (OSError, ValueError):
        return ""


def _group_memory():
    """Bytes until the tightest memory limit of these groups; what is only file cache counts as free."""
    free, pressed = float("inf"), False
    for g in _groups():
        most, used = _group_text(g, "memory.max").strip(), _group_text(g, "memory.current").strip()
        if most.isdigit() and used.isdigit():
            cache = sum(int(line.split()[1]) for line in _group_text(g, "memory.stat").splitlines() if line.startswith(("inactive_file ", "active_file ")))
            left = max(0, int(most) - int(used) + cache)
            free = min(free, left)
            pressed |= left * 10 < int(most)
    return free, pressed


def _group_most():
    """Bytes that the tightest memory limit of these groups allows, whoever uses them."""
    return min([float("inf"), *(int(x) for x in (_group_text(g, "memory.max").strip() for g in _groups()) if x.isdigit())])


def limits_reached():
    """How often one of these groups was at its own memory limit so far. A container beside this process in its slice is below the same ones."""
    return sum(int(line.split()[1]) for g in _groups() for line in _group_text(g, "memory.events.local").splitlines() if line.startswith("oom "))


def _group_cores():
    cores = [1 << 20]
    for g in _groups():
        quota, _, period = _group_text(g, "cpu.max").strip().partition(" ")
        if quota.isdigit() and period.isdigit():
            cores.append(max(1, round(int(quota) / int(period))))
    return min(cores)


class Run:
    """~/kiln-runs/<name>/: plan.json, journal.jsonl, accept.jsonl, steps/<step>/{result.json,log.txt,tries.json}"""

    def __init__(self, path):
        self.path = path
        self.name = os.path.basename(path)
        self.journal_path = f"{path}/journal.jsonl"
        self.alive_path = f"{path}/alive"
        self.journal = None
        self.lock = None
        self.mark = hashlib.sha256(os.path.realpath(path).encode()).hexdigest()[:16]
        self.earlier = None   # the run before this one, whose passed checks count here too when their keys are the same (Runs.open)
        self._accepted = {}
        self._again = None
        self.read_accepts()

    # ------------------------------------------------------------ what is in it

    def plan(self):
        try:
            with open(f"{self.path}/plan.json", encoding="utf-8") as f:
                p = json.load(f)
        except (OSError, ValueError) as e:
            raise PipeError(f"{self.path}/plan.json cannot be read ({e}): the run was never begun") from None
        if p.get("schema") != PLAN_SCHEMA:
            raise PipeError(f"{self.path}/plan.json has format {p.get('schema')!r}, this pipe knows {PLAN_SCHEMA}: use the pipe that wrote it")
        return p

    def write_plan(self, plan):
        write_atomic(f"{self.path}/plan.json", _json({**plan, "run": self.name}))

    def events(self):
        return formats.Journal.read(self.journal_path)

    def folder(self, step):
        return f"{self.path}/steps/{step.replace('/', '~')}"

    def result(self, step):
        try:
            with open(f"{self.folder(step)}/result.json", "rb") as f:
                return formats.check_result(json.loads(f.read()))
        except (FileNotFoundError, ValueError, PipeError):
            return None

    def keep(self, r):
        folder = self.folder(r["step"])
        os.makedirs(folder, exist_ok=True)
        write_atomic(f"{folder}/result.json", json.dumps(r, ensure_ascii=False, indent=1).encode() + b"\n")

    def new_log(self, step):
        """An empty steps/<step>/log.txt for the next try. The one before is a link to its copy in the store: it is not written over."""
        path = f"{self.folder(step)}/log.txt"
        os.makedirs(self.folder(step), exist_ok=True)
        if os.path.lexists(path):
            os.unlink(path)
        with open(path, "xb"):
            return path

    # ---- a step's tries before its last one, while it has no result: an engine that goes on with this run must know of a red one

    def keep_tries(self, step, key, tries):
        os.makedirs(self.folder(step), exist_ok=True)
        write_atomic(f"{self.folder(step)}/tries.json", _json({"schema": PLAN_SCHEMA, "key": key, "tries": tries}))

    def red_tries(self, step, key):
        """The answers (PASS, FAIL) kept for this key, if a red one is among them."""
        try:
            with open(f"{self.folder(step)}/tries.json", "rb") as f:
                d = json.loads(f.read())
        except (FileNotFoundError, ValueError):
            return []
        tries = [t for t in d["tries"] if t["verdict"] in ("PASS", "FAIL")] if d.get("schema") == PLAN_SCHEMA and d["key"] == key else []
        return tries if any(t["verdict"] == "FAIL" for t in tries) else []

    def forget_tries(self, step):
        try:
            os.unlink(f"{self.folder(step)}/tries.json")
        except FileNotFoundError:
            pass

    def learn_before(self, results, events, store, fetch):
        """What this run found on a machine that is gone, told by the door. A red step stays red, a red try still counts, an effect that
        happened is not done again, and a check that passed there has its answer: it ran in this very run, on the same key. Builds come from the
        shared store. fetch: brings the outputs of an effect or a check."""
        ended = {e["step"]: e["key"] for e in self.events() if e["ev"] == "end" and e["verdict"] not in ("INFRA", "STOPPED")}
        kinds = {s["step"]: s["kind"] for s in self.plan()["steps"]}
        for r in results:
            r = formats.check_result(r)
            if r["step"] not in kinds or ended.get(r["step"]) == r["key"] or r["verdict"] in ("INFRA", "STOPPED"):
                continue
            if r["verdict"] == "PASS":
                if kinds[r["step"]] not in ("effect", "check", "lab") or r["reused_from"] or not fetch({o["sha256"]: o["size"] for o in r["outputs"]}):
                    continue
            else:   # what a red step left lies on the machine that is gone
                r = {**r, "outputs": [], "digest": formats.outputs_digest([])}
            self.keep(r)
            self.journal.write("end", step=r["step"], key=r["key"], verdict=r["verdict"], wall_s=0.0, message=f"as it was on {r['machine']}")
        tries, begun = {}, {}
        for e in events:
            step = e.get("step")
            if e.get("ev") == "start":
                begun[step] = e
                if tries.get(step, {}).get("key") != e["key"]:
                    tries.pop(step, None)
            elif e.get("ev") == "again" and step in begun and e["verdict"] in ("PASS", "FAIL"):
                b = begun[step]
                tries.setdefault(step, {"key": b["key"], "tries": []})["tries"].append(
                    {"verdict": e["verdict"], "exit": None, "began": b["t"], "wall_s": 0.0, "cpu_s": 0.0, "peak_mb": 0, "ram_gb": b["ram_gb"], "view": b["view"],
                     "message": e["message"], "log": None, "outputs": [], "report": {}, "why": "exit"})
            elif e.get("ev") == "end" and e["verdict"] not in ("INFRA", "STOPPED"):
                tries.pop(step, None)
        for step, t in tries.items():
            if step in kinds and step not in ended and formats.SHA256.fullmatch(t["key"]) and not self.red_tries(step, t["key"]):
                self.keep_tries(step, t["key"], t["tries"])

    def read_accepts(self):
        try:
            with open(f"{self.path}/accept.jsonl", "rb") as f:
                lines = f.read().splitlines()
        except FileNotFoundError:
            return
        for line in lines:
            try:
                a = json.loads(line)
                self._accepted[a["step"], a["key"]] = a
            except (ValueError, KeyError):
                continue

    def accepted(self, step, key):
        return self._accepted.get((step, key))

    def accept(self, step, reason, by=""):
        r = self.result(step)
        if r is None:
            raise PipeError(f"{step} has no result in run {self.name}: pipe status shows its steps")
        if r["verdict"] != "UNSURE":
            raise PipeError(f"{step} is {r['verdict']}, and only UNSURE can be accepted: " +
                            {"PASS": "there is nothing to accept", "FAIL": "mend what it found, or the check"}.get(r["verdict"], "mend that first"))
        return self.note_accept(step, r["key"], reason, by or _person())

    def note_accept(self, step, key, reason, by):
        return self.learn({"schema": PLAN_SCHEMA, "t": formats.now(), "step": step, "key": key, "reason": reason, "by": by})

    def learn(self, a):
        """Notes what a person accepted, here or on the machine they sit at."""
        step, reason, by = a["step"], a["reason"], a["by"]
        self.read_accepts()
        if (step, a["key"]) in self._accepted:
            return a
        with open(f"{self.path}/accept.jsonl", "ab") as f:
            f.write(canonical(a) + b"\n")
            f.flush()
            os.fsync(f.fileno())
        j = formats.Journal(self.journal_path)
        j.write("accept", step=step, key=a["key"], reason=reason, by=by)
        j.close()
        self.read_accepts()
        return a

    def again(self, step):
        p = self.plan()
        if self._again is None:
            self._again = "".join(f" --input {shlex.quote(f'{k}={v}')}" for k, v in sorted(p["inputs"].items()))
            self._again += "".join(f" --has {shlex.quote(x)}" for x in p.get("has", []))
        if p["target"].startswith("fix:"):
            return f"pipe fix {step.removesuffix('.fix')}{self._again}"
        return f"pipe {'check' if p['target'].startswith('check:') else 'run'} {step}{self._again}"

    def disk_low(self):
        least, have = least_free(self.path), free_bytes(self.path)
        return f"the disk of {self.path} has {have / 1e9:.1f} GB free, under the {least / 1e9:.1f} GB kept free. Make room" if have < least else ""

    # ------------------------------------------------------------ who works on it

    def take(self):
        """The lock that says an engine is at work here. False if another one is."""
        fd = os.open(f"{self.path}/lock", os.O_RDWR | os.O_CREAT, 0o644)
        try:
            fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            os.close(fd)
            return False
        self.lock = fd
        return True

    def steps_ended(self, wait_s):
        """Waits until nothing holds the file that a step's watcher holds as long as something of the step lives. False if that takes too long."""
        fd, until = os.open(self.alive_path, os.O_RDWR | os.O_CREAT, 0o644), time.monotonic() + wait_s
        try:
            while True:
                try:
                    fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
                    return True
                except BlockingIOError:
                    if time.monotonic() > until:
                        return False
                    time.sleep(0.02)
        finally:
            os.close(fd)

    def clear_work(self):
        import execute
        for d in WORK:
            execute.make_away(f"{self.path}/{d}")

    def alive(self):
        """Is an engine at work here?"""
        try:
            fd = os.open(f"{self.path}/lock", os.O_RDONLY)
        except FileNotFoundError:
            return False
        try:
            fcntl.flock(fd, fcntl.LOCK_SH | fcntl.LOCK_NB)
            return False
        except BlockingIOError:
            return True
        finally:
            os.close(fd)

    def done(self):
        """The last `done` line if nothing began after it, else None."""
        last = next((e for e in reversed(self.events()) if e["ev"] in ("begin", "done")), None)
        return last if last and last["ev"] == "done" else None


class Runs:
    def __init__(self, root):
        self.root = os.path.abspath(os.path.expanduser(root))

    def all(self):
        """Newest first."""
        found = []
        for name in os.listdir(self.root) if os.path.isdir(self.root) else ():
            try:
                found.append((os.stat(f"{self.root}/{name}/plan.json").st_mtime_ns, name))
            except (FileNotFoundError, NotADirectoryError):
                continue  # never begun, tidied away just now, or not a run
        return [Run(f"{self.root}/{name}") for _, name in sorted(found, reverse=True)]

    def find(self, name=None):
        runs = self.all()
        if not runs:
            raise PipeError(f"no run in {self.root} yet: start one with pipe run TARGET")
        if name is None:
            return runs[0]
        hits = [r for r in runs if r.name == name] or [r for r in runs if r.name.startswith(name)]
        if len(hits) != 1:
            raise PipeError(f"{'no run is' if not hits else 'several runs are'} called {name!r}. The newest: {', '.join(r.name for r in runs[:5])}")
        return hits[0]

    def open(self, target, identity, plan):
        """(Run, state): "new", "resumed", or "busy" when another engine runs the same thing now. The same command goes on with its
        last run unless that one gave an answer. Beside a build (--stages) the new run knows that one as `earlier`: a build that is mended and
        goes on makes most of its files again as they were."""
        os.makedirs(self.root, exist_ok=True)
        ident = hashlib.sha256(canonical(identity)).hexdigest()[:8]
        # short: a step's paths are in it, and some names made from a path have a limit (a socket 107 characters, a mutex of .NET 255)
        base = re.sub(r"[^A-Za-z0-9_.-]", "-", target)[:30] + f"-{ident}"
        guard = os.open(f"{self.root}/.lock", os.O_RDWR | os.O_CREAT, 0o644)
        try:
            fcntl.flock(guard, fcntl.LOCK_EX)
            same = [r for r in self.all() if re.fullmatch(re.escape(base) + r"-\d+", r.name)]
            last = max(same, key=lambda r: int(r.name.rpartition("-")[2]), default=None)  # by number: a clock may have been set back
            if last:
                if not last.take():
                    return last, "busy"
                done = last.done()
                if done is None or done["verdict"] in ("STOPPED", "INFRA") or (done["verdict"] == "UNSURE" and last._accepted):
                    last.write_plan(plan)
                    last.journal = formats.Journal(last.journal_path)
                    return last, "resumed"
                os.close(last.lock)
            n = 1 + (int(last.name.rpartition("-")[2]) if last else 0)
            run = Run(f"{self.root}/{base}-{n}")
            os.makedirs(f"{run.path}/steps", exist_ok=True)  # it is there without a plan if an engine was killed right here
            run.take()
            run.write_plan(plan)
            run.journal = formats.Journal(run.journal_path)
            run.earlier = last if "stages" in plan else None
            return run, "new"
        finally:
            os.close(guard)

    def tidy(self):
        """Old runs go: more than 14 days old and not among the newest 20. Their results stay in the store. And of every run that no engine
        works on, the source and input copies that a killed engine left."""
        import execute
        for i, r in enumerate(self.all()):
            try:
                old = i >= KEEP_RUNS and time.time() - os.stat(f"{r.path}/plan.json").st_mtime > KEEP_DAYS * 86400
                if not old and not any(os.path.lexists(f"{r.path}/{d}") for d in WORK) or not r.take():
                    continue
                try:
                    if not r.steps_ended(wait_s=0):
                        continue
                    if old:
                        execute.make_away(r.path)
                    else:
                        r.clear_work()
                finally:
                    os.close(r.lock)
            except (OSError, PipeError):
                continue  # somebody else's tidying, or something to look at another day


def _json(v):
    return json.dumps(v, ensure_ascii=False, indent=1).encode() + b"\n"


def _person():
    r = subprocess.run(["git", "config", "user.name"], capture_output=True, text=True)
    return r.stdout.strip() or getpass.getuser()


def folders_of(given):
    """["release=/some/folder"] -> {"release": "/some/folder"}"""
    out = {}
    for g in given:
        name, eq, path = g.partition("=")
        if not eq or not name or not path:
            raise PipeError(f"--input {g}: must be NAME=DIR")
        if name in out:
            raise PipeError(f"--input {name} is given twice")
        out[name] = path
    return out
